using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Realtime;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Vectors;

/// <summary>
/// The embeddings pipeline. For every vector field with embedFrom, it fills in the vector of each existing row, then
/// follows the audit log: when a row's source text changes, it embeds the new text and writes the vector back through
/// the normal write path, as the "embeddings" principal, so every vector is in the audit log like any other change.
/// A vector is only written if the row still has the text it was made from; a row that changed meanwhile gets the
/// next one. Failures (a provider down) are recorded and retried; nothing is skipped.
/// </summary>
public sealed class EmbeddingWorker(IServiceScopeFactory scopes, ProjectDatabases databases, ChangeNotifier notifier, IOptions<AnchorOptions> options, ILogger<EmbeddingWorker> log)
    : BackgroundService
{
    public const string ActorId = "system:embeddings";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = options.Value.Embeddings.WorkerSeconds;
        if (seconds <= 0) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var changed = notifier.AnySignal();
            var busy = false;
            try
            {
                busy = await RunOnceAsync(stoppingToken, _sweep.Next(forceFull: busy)) > 0;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Embedding pass failed");
            }

            try
            {
                if (!busy) await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken));
                await Task.Delay(TimeSpan.FromMilliseconds(300), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass over every embedded field in this region. Returns how many vectors it wrote.</summary>
    private readonly Sweep _sweep = new(Sweep.Default);

    public async Task<int> RunOnceAsync(CancellationToken ct, DateTime? changedSince = null)
    {
        // Each project's database in turn (or those changed since): which projects have fields to embed, then each in a scope of its own.
        var region = options.Value.Region;
        var projects = new List<string>();
        Func<Func<AnchorDb, Task>, Task> each = changedSince is { } since
            ? work => databases.ForEachChangedAsync(notifier, since, work, ct)
            : work => databases.ForEachAsync(work, ct);
        await each(async db => projects.AddRange(await (from c in db.Collections.AsNoTracking()
                                                                          join p in db.Projects.AsNoTracking() on c.ProjectId equals p.Id
                                                                          where p.MovedAt == null && p.Region == region && c.FieldsJson.Contains("\"embedFrom\"")
                                                                          select c.ProjectId).Distinct().ToListAsync(ct)));
        var total = 0;
        foreach (var projectId in projects.Distinct())
        {
            using var scope = scopes.CreateProjectScope(projectId);
            total += await RunProjectAsync(scope.ServiceProvider, projectId, ct);
        }

        return total;
    }

    private async Task<int> RunProjectAsync(IServiceProvider sp, string projectId, CancellationToken ct)
    {
        var embedder = EmbedderFactory.Create(sp);
        if (embedder is null) return 0;
        var db = sp.GetRequiredService<AnchorDb>();
        var region = options.Value.Region;

        var defs = await (from c in db.Collections.AsNoTracking()
                          join p in db.Projects.AsNoTracking() on c.ProjectId equals p.Id
                          where c.ProjectId == projectId && p.MovedAt == null && p.Region == region && c.FieldsJson.Contains("\"embedFrom\"")
                          select new { c, p.LastSeq }).ToListAsync(ct);
        var written = 0;
        foreach (var x in defs)
        {
            foreach (var field in Json.Read<List<FieldDef>>(x.c.FieldsJson).Where(f => f.Type == "vector" && f.EmbedFrom is { Length: > 0 }))
            {
                var state = await db.Embeddings.SingleOrDefaultAsync(s => s.ProjectId == x.c.ProjectId && s.Collection == x.c.Name && s.Field == field.Name, ct);
                if (state is null)
                {
                    // New: fill in the rows there are now, then follow changes from here on.
                    state = new EmbeddingState
                    {
                        ProjectId = x.c.ProjectId, Collection = x.c.Name, Field = field.Name, LastSeq = x.LastSeq, BackfillAfterSeq = 0,
                        BackfillUntilSeq = x.LastSeq, UpdatedAt = Clock.Now(),
                    };
                    db.Embeddings.Add(state);
                    await db.SaveChangesAsync(ct);
                }

                try
                {
                    written += state.BackfillAfterSeq is not null
                        ? await BackfillAsync(sp, db, embedder, x.c, field, state, ct)
                        : await FollowAsync(sp, db, embedder, x.c, field, state, ct);
                    state.LastError = null;
                }
                catch (Exception e) when (e is ApiError or HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
                {
                    state.LastError = e.Message;
                    log.LogWarning("Embedding {Table}.{Field} in {Project} failed: {Error}", x.c.Name, field.Name, x.c.ProjectId, e.Message);
                }

                state.UpdatedAt = Clock.Now();
                await db.SaveChangesAsync(ct);
            }
        }

        return written;
    }

    /// <summary>The text a vector is made from: its source fields, labelled, one per line.</summary>
    public static string SourceText(FieldDef field, JsonObject? data)
    {
        if (data is null) return "";
        var parts = field.EmbedFrom!.Select(f => data[f] is { } v && v.GetValueKind() == System.Text.Json.JsonValueKind.String ? v.GetValue<string>() : null)
            .Where(v => !string.IsNullOrWhiteSpace(v)).ToList();
        return string.Join("\n", parts);
    }

    private async Task<int> BackfillAsync(IServiceProvider sp, AnchorDb db, IEmbedder embedder, CollectionDef def, FieldDef field, EmbeddingState state, CancellationToken ct)
    {
        var batch = Math.Max(1, options.Value.Embeddings.BatchSize);
        var page = await db.Records.AsNoTracking()
            .Where(r => r.ProjectId == def.ProjectId && r.Collection == def.Name && !r.Deleted && r.Seq > state.BackfillAfterSeq && r.Seq <= state.BackfillUntilSeq)
            .OrderBy(r => r.Seq).Take(batch).ToListAsync(ct);
        if (page.Count == 0)
        {
            state.BackfillAfterSeq = null;
            return 0;
        }

        var todo = page.Select(r => (Row: r, Data: JsonNode.Parse(r.DataJson!)!.AsObject()))
            .Where(x => x.Data[field.Name] is null && SourceText(field, x.Data).Length > 0)
            .Select(x => (x.Row.Id, Text: SourceText(field, x.Data))).ToList();
        var written = await EmbedAndWriteAsync(sp, db, embedder, def, field, todo, ct);
        state.BackfillAfterSeq = page[^1].Seq;
        state.Embedded += written;
        return written;
    }

    private async Task<int> FollowAsync(IServiceProvider sp, AnchorDb db, IEmbedder embedder, CollectionDef def, FieldDef field, EmbeddingState state, CancellationToken ct)
    {
        var head = await db.Projects.AsNoTracking().Where(p => p.Id == def.ProjectId).Select(p => p.LastSeq).SingleAsync(ct);
        if (state.LastSeq >= head) return 0;
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == def.ProjectId && e.Collection == def.Name && e.Seq > state.LastSeq && e.Seq <= head
                        && (e.Action == "record.created" || e.Action == "record.updated"))
            .OrderBy(e => e.Seq).Take(500).Select(e => new { e.Seq, e.RecordId, e.BeforeJson, e.AfterJson }).ToListAsync(ct);

        // The latest text of each row whose source changed.
        var todo = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var e in entries)
        {
            var after = SourceText(field, Json.Parse(e.AfterJson) as JsonObject);
            var before = SourceText(field, Json.Parse(e.BeforeJson) as JsonObject);
            if (after.Length > 0 && (after != before || (Json.Parse(e.AfterJson) as JsonObject)?[field.Name] is null)) todo[e.RecordId!] = after;
        }

        var written = 0;
        foreach (var chunk in todo.Select(kv => (kv.Key, kv.Value)).Chunk(Math.Max(1, options.Value.Embeddings.BatchSize)))
            written += await EmbedAndWriteAsync(sp, db, embedder, def, field, [.. chunk], ct);

        state.LastSeq = entries.Count == 500 ? entries[^1].Seq : head;
        state.Embedded += written;
        return written;
    }

    private async Task<int> EmbedAndWriteAsync(IServiceProvider sp, AnchorDb db, IEmbedder embedder, CollectionDef def, FieldDef field,
        IReadOnlyList<(string Id, string Text)> items, CancellationToken ct)
    {
        if (items.Count == 0) return 0;
        var vectors = await embedder.EmbedAsync(items.Select(i => i.Text).ToList(), field.Dimensions!.Value, ct);
        // Writes get a scope of their own: a write starts by clearing its context, which must not drop this pass's state.
        using var writeScope = scopes.CreateProjectScope(def.ProjectId);
        var records = writeScope.ServiceProvider.GetRequiredService<RecordService>();
        var principal = new Principal(ActorId, "embeddings", PrincipalKind.Owner, def.ProjectId, []);
        var ids = items.Select(i => i.Id).ToList();
        var current = await db.Records.AsNoTracking().Where(r => r.ProjectId == def.ProjectId && r.Collection == def.Name && ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);

        // Written together, so the project's writer commits them as one group.
        var writes = items.Select((item, i) =>
        {
            if (!current.TryGetValue(item.Id, out var row) || row.Deleted) return Task.FromResult(false);
            if (SourceText(field, JsonNode.Parse(row.DataJson!)!.AsObject()) != item.Text) return Task.FromResult(false); // Changed since: a later pass embeds it.
            var data = new JsonObject { [field.Name] = new JsonArray(vectors[i].Select(v => (JsonNode)JsonValue.Create((double)v)).ToArray()) };
            return records.SubmitAsync(principal, def.ProjectId,
                    new ChangeRequest(def.Name, "update", item.Id, data, row.Version, $"embedding of {string.Join(", ", field.EmbedFrom!)} ({embedder.Name})"), ct)
                .ContinueWith(t =>
                {
                    if (t.IsFaulted) log.LogWarning(t.Exception, "Writing an embedding for {Id} failed", item.Id);
                    return t.IsCompletedSuccessfully && t.Result is WriteOutcome.Applied;
                }, ct);
        }).ToList();
        return (await Task.WhenAll(writes)).Count(ok => ok);
    }
}
