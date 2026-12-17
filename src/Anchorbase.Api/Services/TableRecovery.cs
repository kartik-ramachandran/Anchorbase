using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>A dropped table whose rows are gone from the database but can be rebuilt from the audit log.</summary>
public sealed record RecoverableTableDto(long Id, string Table, int Fields, long? Rows, string DroppedBy, DateTime DroppedAt, DateTime? DeletedAt, bool NameTaken);

/// <summary>What a recovery rebuilt, and anything it had to leave out.</summary>
public sealed record RecoveredTableDto(CollectionDto Table, long Rows, IReadOnlyList<string> Notes);

/// <summary>
/// Rebuilds dropped tables from the audit log. Every row change is recorded with the row as it was after it, so a table
/// can be brought back as it stood when it was dropped, even when its rows were deleted for good: dropped before tables
/// were kept to restore, or kept and then deleted when their time was up. The rebuild replays the table's history
/// (renames of the table and of its fields, dropped fields, its description and indexes), then writes each row again as a
/// new, audited change, so the audit check stays whole.
/// </summary>
public sealed partial class TableRecovery(AnchorDb db, ProjectWriter writer, AdminService admin)
{
    private const int Batch = 1000;

    private static readonly string[] TableEvents = ["collection.created", "collection.renamed", "collection.dropped", "collection.restored", "collection.purged"];

    private static readonly string[] History =
        ["record.created", "record.updated", "record.deleted", "field.changed", "field.dropped", "collection.changed", "collection.renamed", "index.created", "index.dropped"];

    private sealed record Segment(string Name, long From, long To);

    private static void RequireOwner(Principal p)
    {
        if (!p.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can recover tables.");
    }

    private static string? Text(string? json, string name)
    {
        if (json is null) return null;
        try { return JsonNode.Parse(json) is JsonObject o && o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null; }
        catch (JsonException) { return null; }
    }

    private static long? Number(string? json, string name)
    {
        if (json is null) return null;
        try { return JsonNode.Parse(json) is JsonObject o && o[name] is JsonValue v && v.TryGetValue(out long n) ? n : null; }
        catch (JsonException) { return null; }
    }

    private Task<List<AuditEntry>> TableEventsAsync(string projectId, CancellationToken ct) =>
        db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && TableEvents.Contains(e.Action)).OrderBy(e => e.Seq).ToListAsync(ct);

    /// <summary>Dropped tables whose rows are gone and that have not been recovered yet, newest first.</summary>
    public async Task<IReadOnlyList<RecoverableTableDto>> ListAsync(Principal owner, string projectId, CancellationToken ct)
    {
        RequireOwner(owner);
        var events = await TableEventsAsync(projectId, ct);
        var purged = events.Where(e => e.Action == "collection.purged" && e.Collection is not null).ToDictionary(e => e.Collection!, e => e.At);
        var recovered = events.Where(e => e.Action == "collection.created").Select(e => Number(e.BeforeJson, "recoveredFrom")).OfType<long>().ToHashSet();
        var names = (await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).Select(c => c.Name).ToListAsync(ct)).ToHashSet();

        var list = new List<RecoverableTableDto>();
        foreach (var d in events.Where(e => e.Action == "collection.dropped" && e.Collection is not null && !recovered.Contains(e.Seq)))
        {
            // A table still waiting to be restored is restored, not recovered.
            DateTime? deleted = Text(d.AfterJson, "name") is { } bin ? purged.TryGetValue(bin, out var at) ? at : null : d.At;
            if (deleted is null) continue;
            list.Add(new RecoverableTableDto(d.Seq, d.Collection!, FieldsOf(d).Count, RowsOf(d.Detail), d.ActorName, d.At, deleted, names.Contains(d.Collection!)));
        }

        return list.OrderByDescending(x => x.DroppedAt).ToList();
    }

    private static List<FieldDef> FieldsOf(AuditEntry drop)
    {
        try { return string.IsNullOrEmpty(drop.BeforeJson) ? [] : Json.Read<List<FieldDef>>(drop.BeforeJson); }
        catch (JsonException) { return []; }
    }

    [GeneratedRegex(@"^([\d,]+) rows")]
    private static partial Regex RowCount();

    private static long? RowsOf(string? detail) =>
        detail is not null && RowCount().Match(detail) is { Success: true } m && long.TryParse(m.Groups[1].Value.Replace(",", ""), out var n) ? n : null;

    [GeneratedRegex(@"^(\S+) on (.+)$")]
    private static partial Regex IndexDetail();

    [GeneratedRegex(@"^from pack (\S+)$")]
    private static partial Regex PackDetail();

    /// <summary>Rebuilds the table dropped at audit entry <paramref name="dropSeq"/>, under its old name unless one is given.</summary>
    public async Task<RecoveredTableDto> RecoverAsync(Principal owner, string projectId, long dropSeq, string? name, CancellationToken ct)
    {
        RequireOwner(owner);
        var events = await TableEventsAsync(projectId, ct);
        var drop = events.FirstOrDefault(e => e.Seq == dropSeq && e.Action == "collection.dropped" && e.Collection is not null)
                   ?? throw new ApiError(404, "not_found", "No dropped table at that point in the audit log.");
        if ((await ListAsync(owner, projectId, ct)).All(x => x.Id != dropSeq))
            throw new ApiError(409, "not_recoverable", $"'{drop.Collection}' was recovered already, or is still waiting under Dropped tables to be restored.");

        var to = string.IsNullOrWhiteSpace(name) ? drop.Collection! : name.Trim();
        if (!SchemaValidator.IsCollectionName(to))
            throw new ApiError(422, "invalid", "Table names are lower snake_case, optionally in a schema: orders or sales.orders.");
        if (await RecordService.FindCollectionAsync(db, projectId, to, ct) is not null)
            throw new ApiError(409, "exists", $"A table named '{to}' exists now. Recover this one under another name.");

        // The table's names over its life, newest first: walk back from the drop through renames, restores and the
        // waits in between, to where it was created (or to an older table of the same name that ended before it).
        var segments = new List<Segment>();
        var current = drop.Collection!;
        var upTo = drop.Seq;
        string? pack = null;
        long start = 0;
        foreach (var e in events.Where(e => e.Seq < drop.Seq).OrderByDescending(e => e.Seq))
        {
            var after = Text(e.AfterJson, "name");
            if (e.Action is "collection.renamed" or "collection.restored" && after == current && Text(e.BeforeJson, "name") is { } before)
            {
                segments.Add(new Segment(current, e.Seq, upTo));
                (current, upTo) = (before, e.Seq);
            }
            else if (e.Action == "collection.dropped" && after is not null && after == current)
            {
                segments.Add(new Segment(current, e.Seq, upTo));
                (current, upTo) = (e.Collection!, e.Seq);
            }
            else if ((e.Collection == current && e.Action is "collection.created" or "collection.dropped" or "collection.purged")
                     || (e.Action is "collection.renamed" && Text(e.BeforeJson, "name") == current)) // An older table of that name was renamed away.
            {
                if (e.Action == "collection.created" && e.Detail is not null && PackDetail().Match(e.Detail) is { Success: true } m) pack = m.Groups[1].Value;
                start = e.Seq;
                break;
            }
        }

        segments.Add(new Segment(current, start, upTo));
        var names = segments.Select(s => s.Name).Distinct().ToList();

        // Replay its history: rows as last recorded, with field renames and drops applied, its description and indexes.
        var rows = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        var indexes = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        string? description = null;
        var history = db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.Seq > start && e.Seq < drop.Seq && e.Collection != null && names.Contains(e.Collection) && History.Contains(e.Action))
            .OrderBy(e => e.Seq);
        await foreach (var e in history.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!segments.Any(s => s.Name == e.Collection && e.Seq >= s.From && e.Seq < s.To)) continue; // Another table of that name.
            switch (e.Action)
            {
                case "record.created" or "record.updated" when e.RecordId is not null && e.AfterJson is not null:
                    if (JsonNode.Parse(e.AfterJson) is JsonObject data) rows[e.RecordId] = data;
                    break;
                case "record.deleted" when e.RecordId is not null:
                    rows.Remove(e.RecordId);
                    break;
                case "field.changed" when Text(e.BeforeJson, "name") is { } old && Text(e.AfterJson, "name") is { } now && old != now:
                    foreach (var row in rows.Values)
                    {
                        if (!row.Remove(old, out var value)) continue;
                        row[now] = value;
                    }
                    break;
                case "field.dropped" when e.RecordId is not null:
                    foreach (var row in rows.Values) row.Remove(e.RecordId);
                    break;
                case "collection.changed" when e.Detail == "description":
                    description = Text(e.AfterJson, "description");
                    break;
                case "collection.renamed" or "collection.restored" when e.AfterJson?.Contains("\"description\"") == true:
                    description = Text(e.AfterJson, "description");
                    break;
                case "index.created" when e.Detail is not null && IndexDetail().Match(e.Detail) is { Success: true } m:
                    indexes[m.Groups[1].Value] = m.Groups[2].Value.Split(", ").ToList();
                    break;
                case "index.dropped" when e.Detail is not null && IndexDetail().Match(e.Detail) is { Success: true } m:
                    indexes.Remove(m.Groups[1].Value);
                    break;
            }
        }

        // Newer drops record the description and pack themselves.
        if (drop.AfterJson?.Contains("\"description\"") == true) description = Text(drop.AfterJson, "description");
        pack = Text(drop.AfterJson, "pack") ?? pack;

        // Its fields as they were at the drop. A reference to a table that no longer exists is kept as a plain field.
        var notes = new List<string>();
        var fields = new List<FieldDef>();
        foreach (var f in FieldsOf(drop))
        {
            if (f.References is null) { fields.Add(f); continue; }
            if (f.References == drop.Collection) { fields.Add(f with { References = to }); continue; }
            if (await RecordService.FindCollectionAsync(db, projectId, f.References, ct) is not null) { fields.Add(f); continue; }
            fields.Add(f with { References = null });
            notes.Add($"'{f.Name}' referred to '{f.References}', which no longer exists; it is kept as a plain {f.Type} field.");
        }

        if (fields.Count == 0) throw new ApiError(409, "not_recoverable", $"The audit log has no field list for '{drop.Collection}'.");

        // Written back in batches, each row a new, audited change that says where it came from.
        var via = $"recovered from the audit log: {drop.Collection} as dropped at entry #{drop.Seq}";
        var pending = rows.OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
        CollectionDef? def = null;
        for (var i = 0; i == 0 || i < pending.Count; i += Batch)
        {
            var first = i == 0;
            var slice = pending.Skip(i).Take(Batch).ToList();
            await writer.WriteAsync(projectId, async scope =>
            {
                if (first)
                {
                    if (await RecordService.FindCollectionAsync(scope.Db, projectId, to, ct) is not null)
                        throw new ApiError(409, "exists", $"A table named '{to}' exists now. Recover this one under another name.");
                    def = new CollectionDef
                    {
                        ProjectId = projectId, Name = to, Description = description, FieldsJson = Json.Write(fields), Pack = pack,
                        IndexesJson = "[]", CreatedAt = Clock.Now(),
                        FormerNames = to == drop.Collection ? null : drop.Collection,
                    };
                    scope.Db.Collections.Add(def);
                    Silver.SilverService.OnTableCreated(scope, def);
                    scope.ForgetTables();
                    scope.Audit(owner.Actor, "collection.created", to, before: Json.Write(new { recoveredFrom = drop.Seq }), after: def.FieldsJson,
                        detail: $"recovered from the audit log: {drop.Collection}, dropped {drop.At:d MMM yyyy HH:mm} UTC by {drop.ActorName}, {rows.Count:N0} rows" +
                                (to != drop.Collection ? $", as {to}" : ""));
                }

                foreach (var (id, data) in slice)
                    RecordService.Apply(scope, owner.Actor, def!, "create", new RecordService.Plan(id, null, data), via);
                return true;
            }, ct);
        }

        var known = fields.Select(f => f.Name).ToHashSet();
        foreach (var wanted in indexes.Values.Where(f => f.All(known.Contains)).DistinctBy(f => string.Join(',', f)))
        {
            try { await admin.CreateIndexAsync(owner, projectId, to, wanted, ct); }
            catch (ApiError e) { notes.Add($"The index on {string.Join(", ", wanted)} was not rebuilt: {e.Message}"); }
        }

        var dto = (await admin.ListCollectionsAsync(owner, projectId, ct)).Single(c => c.Name == to);
        return new RecoveredTableDto(dto, rows.Count, notes);
    }
}
