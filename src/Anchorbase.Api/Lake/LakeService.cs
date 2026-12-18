using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Gold;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using Anchorbase.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Lake;

public sealed record LakePart(string File, long FromSeq, long ToSeq, long Rows, string Sha256, string PrevHash, string LastHash, DateTime At);

public sealed record LakeSnapshot(string File, long AsOfSeq, long Rows, string Sha256, DateTime At);

public sealed record LakeDataset(string Dataset, long LastSeq, string LastHash, int Parts, long Rows, DateTime UpdatedAt, string Location);

public sealed record LakeStatus(string Region, string Root, IReadOnlyList<LakeDataset> Datasets);

public sealed record LakeVerify(bool Valid, int Parts, long Rows, long ToSeq, string ToHash, IReadOnlyList<string> Problems);

/// <summary>
/// The lake: Parquet copies of a project's layers in the region's storage, for analytics tools (DuckDB, Spark, Fabric,
/// Databricks) to read without touching the live database.
/// <list type="bullet">
/// <item>bronze/audit: the audit log, appended in parts. Each part's first entry links to the previous part's last
/// hash, and a sidecar records the part's SHA-256, so <see cref="VerifyAuditAsync"/> can prove the copy is the chain.</item>
/// <item>silver/{table}: snapshots of each table's current rows, typed.</item>
/// <item>gold/{view}: snapshots of each gold table, with the audit position it was built to.</item>
/// </list>
/// </summary>
public sealed class LakeService(AnchorDb db, IBlobStore blobs, ProjectWriter writer, GoldService gold, IOptions<AnchorOptions> options)
{
    public const string AuditDataset = "bronze/audit";

    public static string Root(string projectId) => $"lake/{projectId}";

    private static readonly LakeColumn[] AuditColumns =
    [
        new("project_id", LakeType.String), new("seq", LakeType.Long), new("at", LakeType.Timestamp), new("at_iso", LakeType.String),
        new("actor_id", LakeType.String), new("actor_name", LakeType.String), new("actor_kind", LakeType.String), new("action", LakeType.String),
        new("collection", LakeType.String), new("record_id", LakeType.String), new("before_json", LakeType.String), new("after_json", LakeType.String),
        new("detail", LakeType.String), new("prev_hash", LakeType.String), new("hash", LakeType.String),
        // Added with audit format 1 (hashes over digests, so data can be erased); parts written before have none.
        new("format", LakeType.Long, Optional: true), new("before_digest", LakeType.String, Optional: true), new("after_digest", LakeType.String, Optional: true),
    ];

    // ---------------------------------------------------------------- Bronze: the audit log

    /// <summary>
    /// Appends every audit entry not yet in the lake, in parts. Safe to run on several servers at once: a part is only
    /// counted by the server whose update moves the export position on, and a part's name is fixed by its range.
    /// </summary>
    public async Task<LakeDataset> ExportAuditAsync(string projectId, CancellationToken ct)
    {
        var prefix = $"{Root(projectId)}/{AuditDataset}/";
        if (!await db.LakeExports.AnyAsync(x => x.ProjectId == projectId && x.Dataset == AuditDataset, ct))
        {
            try
            {
                db.LakeExports.Add(new LakeExport { ProjectId = projectId, Dataset = AuditDataset, LastHash = AuditChain.Genesis, UpdatedAt = Clock.Now() });
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                db.ChangeTracker.Clear(); // Another server made it first.
            }
        }

        var head = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.LastSeq).SingleAsync(ct);
        while (true)
        {
            var state = await db.LakeExports.AsNoTracking().SingleAsync(x => x.ProjectId == projectId && x.Dataset == AuditDataset, ct);
            if (state.LastSeq >= head) return Dataset(state);
            var entries = await db.AuditEntries.AsNoTracking()
                .Where(e => e.ProjectId == projectId && e.Seq > state.LastSeq && e.Seq <= head)
                .OrderBy(e => e.Seq).Take(Math.Max(1, options.Value.Lake.MaxRowsPerPart)).ToListAsync(ct);
            if (entries.Count == 0) return Dataset(state);
            if (entries[0].PrevHash != state.LastHash)
                throw new ApiError(409, "chain_broken", $"Audit entry {entries[0].Seq} does not link to the last exported entry; check the chain with /audit/verify.");

            var rows = entries.Select(e => new object?[]
            {
                e.ProjectId, e.Seq, e.At, Clock.Format(e.At), e.ActorId, e.ActorName, e.ActorKind, e.Action, e.Collection, e.RecordId,
                e.BeforeJson, e.AfterJson, e.Detail, e.PrevHash, e.Hash, (long)e.Format, e.BeforeDigest, e.AfterDigest,
            }).ToList();
            var bytes = await ParquetTable.WriteAsync(AuditColumns, rows, ct, new Dictionary<string, string>
            {
                ["anchorbase.project"] = projectId, ["anchorbase.region"] = options.Value.Region,
                ["anchorbase.prev_hash"] = entries[0].PrevHash, ["anchorbase.last_hash"] = entries[^1].Hash,
            });
            var name = $"part-{entries[0].Seq:D12}-{entries[^1].Seq:D12}";
            var part = new LakePart($"{name}.parquet", entries[0].Seq, entries[^1].Seq, entries.Count,
                Convert.ToHexStringLower(SHA256.HashData(bytes)), entries[0].PrevHash, entries[^1].Hash, Clock.Now());
            using (var content = new MemoryStream(bytes)) await blobs.WriteAsync(prefix + part.File, content, "application/vnd.apache.parquet", ct);
            using (var sidecar = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Json.Write(part))))
                await blobs.WriteAsync(prefix + name + ".json", sidecar, "application/json", ct);

            var moved = await db.LakeExports
                .Where(x => x.ProjectId == projectId && x.Dataset == AuditDataset && x.LastSeq == state.LastSeq)
                .ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.LastSeq, part.ToSeq).SetProperty(x => x.LastHash, part.LastHash)
                    .SetProperty(x => x.Parts, x => x.Parts + 1).SetProperty(x => x.Rows, x => x.Rows + part.Rows)
                    .SetProperty(x => x.UpdatedAt, Clock.Now()), ct);
            if (moved == 0) continue; // Another server exported the same range; carry on from where it got to.
            await WriteManifestAsync(projectId, ct);
        }
    }

    /// <summary>The manifest lists every part, read from their sidecars: rebuilt whole each time, so it never misses one.</summary>
    private async Task WriteManifestAsync(string projectId, CancellationToken ct)
    {
        var parts = await PartsAsync(projectId, ct);
        var manifest = new
        {
            dataset = AuditDataset, project = projectId, region = options.Value.Region, format = "parquet",
            columns = AuditColumns.Select(c => new { c.Name, type = c.Type.ToString().ToLowerInvariant() }),
            head = parts.Count == 0 ? null : new { seq = parts[^1].ToSeq, hash = parts[^1].LastHash },
            parts,
        };
        using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Json.Write(manifest)));
        await blobs.WriteAsync($"{Root(projectId)}/{AuditDataset}/_manifest.json", content, "application/json", ct);
    }

    private async Task<List<LakePart>> PartsAsync(string projectId, CancellationToken ct)
    {
        var parts = new List<LakePart>();
        await foreach (var key in blobs.ListAsync($"{Root(projectId)}/{AuditDataset}/", ct))
        {
            if (!key.EndsWith(".json", StringComparison.Ordinal) || !key.Contains("/part-", StringComparison.Ordinal)) continue;
            await using var stream = await blobs.OpenReadAsync(key, ct);
            parts.Add(System.Text.Json.JsonSerializer.Deserialize<LakePart>(stream, Json.Web)!);
        }

        return parts.OrderBy(p => p.FromSeq).ToList();
    }

    /// <summary>
    /// Reads every part back: its bytes match the recorded SHA-256, every entry's hash is recomputed from its fields,
    /// each entry links to the one before (across parts too), and the last hash is the live chain's entry at that point.
    /// </summary>
    public async Task<LakeVerify> VerifyAuditAsync(string projectId, CancellationToken ct)
    {
        var problems = new List<string>();
        var parts = await PartsAsync(projectId, ct);
        var prev = AuditChain.Genesis;
        long expected = 1, rows = 0;
        var wanted = AuditColumns.Where(c => c.Name != "at").ToList();
        foreach (var part in parts)
        {
            await using var stream = await blobs.OpenReadAsync($"{Root(projectId)}/{AuditDataset}/{part.File}", ct);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer, ct);
            if (Convert.ToHexStringLower(SHA256.HashData(buffer.ToArray())) != part.Sha256)
            {
                problems.Add($"{part.File} does not match its recorded SHA-256.");
                break;
            }

            buffer.Position = 0;
            var (n, cols) = await ParquetTable.ReadAsync(buffer, wanted, ct);
            for (var i = 0; i < n; i++)
            {
                string? S(string c) => (string?)cols[c][i];
                var e = new AuditEntry
                {
                    ProjectId = S("project_id")!, Seq = (long)cols["seq"][i]!,
                    At = DateTime.ParseExact(S("at_iso")!, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal),
                    ActorId = S("actor_id")!, ActorName = S("actor_name")!, ActorKind = S("actor_kind")!, Action = S("action")!,
                    Collection = S("collection"), RecordId = S("record_id"), BeforeJson = S("before_json"), AfterJson = S("after_json"),
                    Detail = S("detail"), PrevHash = S("prev_hash")!, Hash = S("hash")!,
                    Format = cols["format"][i] is long f ? (int)f : 0, BeforeDigest = S("before_digest"), AfterDigest = S("after_digest"),
                };
                if (e.Seq != expected) problems.Add($"{part.File}: expected entry {expected}, found {e.Seq}.");
                else if (e.PrevHash != prev) problems.Add($"{part.File}: entry {e.Seq} does not link to the entry before it.");
                else if (AuditChain.Hash(e) != e.Hash) problems.Add($"{part.File}: entry {e.Seq} does not match its hash.");
                if (problems.Count > 0) break;
                prev = e.Hash;
                expected++;
                rows++;
            }

            if (problems.Count > 0) break;
        }

        var toSeq = expected - 1;
        if (problems.Count == 0 && toSeq > 0
            && !await db.AuditEntries.AnyAsync(e => e.ProjectId == projectId && e.Seq == toSeq && e.Hash == prev, ct))
            problems.Add($"The lake ends at entry {toSeq} with a hash the live audit log does not hold.");
        return new LakeVerify(problems.Count == 0, parts.Count, rows, toSeq, prev, problems);
    }

    // ---------------------------------------------------------------- Silver and gold snapshots

    private static LakeType TypeOf(string fieldType) => fieldType switch
    {
        "integer" => LakeType.Long,
        "number" => LakeType.Double,
        "boolean" => LakeType.Bool,
        _ => LakeType.String, // Dates stay ISO text, which every reader parses; json stays JSON text.
    };

    /// <summary>
    /// A snapshot of every table that changed since its last one, as one point in time. On PostgreSQL it reads a
    /// repeatable-read snapshot (writes carry on meanwhile) and streams rows to a temporary file in row groups, so a table
    /// of millions of rows never sits in memory. On SQLite (one server, small data) it holds the write lock instead.
    /// </summary>
    public async Task<IReadOnlyList<LakeDataset>> ExportSilverAsync(string projectId, CancellationToken ct)
    {
        var defs = await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).OrderBy(c => c.Name).ToListAsync(ct);
        var done = new List<LakeDataset>();
        foreach (var def in defs)
        {
            LakeDataset? snapshot;
            if (db.Database.IsNpgsql())
            {
                await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
                var p = await db.Projects.AsNoTracking().Where(x => x.Id == projectId).Select(x => new { x.LastSeq, x.LastAuditHash }).SingleAsync(ct);
                snapshot = await SnapshotTableAsync(db, projectId, def, p.LastSeq, p.LastAuditHash, ct);
                await tx.CommitAsync(ct);
                if (snapshot is not null) await db.SaveChangesAsync(ct);
            }
            else
            {
                snapshot = await writer.WriteAsync(projectId, async scope =>
                {
                    var written = await SnapshotTableAsync(scope.Db, projectId, def, scope.Project.LastSeq, scope.Project.LastAuditHash, ct);
                    if (written is not null) scope.MarkChanged(); // Saved with the write, under the same lock.
                    return written;
                }, ct);
            }

            if (snapshot is not null) done.Add(snapshot);
        }

        return done;
    }

    private async Task<LakeDataset?> SnapshotTableAsync(AnchorDb ctx, string projectId, CollectionDef def, long head, string headHash, CancellationToken ct)
    {
        var dataset = $"silver/{Silver.SilverService.TableFor(def.Name)}";
        var state = await ctx.LakeExports.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Dataset == dataset, ct);
        var latest = await ctx.Records.Where(r => r.ProjectId == projectId && r.Collection == def.Name && r.Seq <= head).MaxAsync(r => (long?)r.Seq, ct) ?? 0;
        if (state is not null && state.LastSeq >= latest) return null;

        var fields = Json.Read<List<FieldDef>>(def.FieldsJson);
        var columns = new List<LakeColumn>
        {
            new("_id", LakeType.String), new("_version", LakeType.Long), new("_seq", LakeType.Long),
            new("_updated_at", LakeType.Timestamp), new("_updated_by", LakeType.String),
        };
        columns.AddRange(fields.Select(f => new LakeColumn(f.Name, TypeOf(f.Type))));

        async IAsyncEnumerable<IReadOnlyList<object?[]>> Batches()
        {
            var batch = new List<object?[]>(RowGroupSize);
            await foreach (var r in ctx.Records.AsNoTracking()
                               .Where(r => r.ProjectId == projectId && r.Collection == def.Name && !r.Deleted && r.Seq <= head)
                               .Select(r => new { r.Id, r.Version, r.Seq, r.UpdatedAt, r.UpdatedBy, r.DataJson })
                               .AsAsyncEnumerable().WithCancellation(ct))
            {
                var data = JsonNode.Parse(r.DataJson!)!.AsObject();
                batch.Add([r.Id, r.Version, r.Seq, r.UpdatedAt, r.UpdatedBy, .. fields.Select(f => Value(data[f.Name], TypeOf(f.Type)))]);
                if (batch.Count == RowGroupSize)
                {
                    yield return batch;
                    batch = new List<object?[]>(RowGroupSize);
                }
            }

            yield return batch;
        }

        var temp = Path.Combine(Path.GetTempPath(), $"anchorbase-lake-{Guid.NewGuid():N}.parquet");
        try
        {
            long rows;
            await using (var file = File.Create(temp))
            {
                rows = await ParquetTable.WriteAsync(columns, Batches(), file, ct, new Dictionary<string, string>
                {
                    ["anchorbase.project"] = projectId, ["anchorbase.dataset"] = dataset,
                    ["anchorbase.as_of_seq"] = head.ToString(CultureInfo.InvariantCulture), ["anchorbase.as_of_hash"] = headHash,
                });
            }

            string sha;
            await using (var read = File.OpenRead(temp)) sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(read, ct));
            await using (var read = File.OpenRead(temp))
                return await RecordSnapshotAsync(ctx, projectId, dataset, read, sha, rows, head, headHash, ct);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    private const int RowGroupSize = 100_000;

    public async Task<IReadOnlyList<LakeDataset>> ExportGoldAsync(string projectId, CancellationToken ct)
    {
        var views = await db.GoldViews.AsNoTracking().Where(v => v.ProjectId == projectId).OrderBy(v => v.Name).ToListAsync(ct);
        var fields = (await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).ToListAsync(ct))
            .ToDictionary(c => c.Name, c => Json.Read<List<FieldDef>>(c.FieldsJson).ToDictionary(f => f.Name));
        var done = new List<LakeDataset>();
        foreach (var v in views)
        {
            var built = await gold.RefreshAsync(projectId, v.Name, ct);
            var dataset = $"gold/{v.Name}";
            var state = await db.LakeExports.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Dataset == dataset, ct);
            if (state is not null && state.LastSeq >= built.BuiltToSeq) continue;

            var d = built.Definition;
            var source = fields.GetValueOrDefault(d.Source) ?? [];
            var columns = new List<LakeColumn>();
            columns.AddRange((d.GroupBy ?? []).Select(g => new LakeColumn(g, source.TryGetValue(g, out var f) ? TypeOf(f.Type) : LakeType.String)));
            if (d.Bucket is { } b) columns.Add(new LakeColumn($"{b.Field}_{b.Grain}", LakeType.String));
            columns.AddRange(d.Measures.Select(m => new LakeColumn(m.Name, m.Op switch
            {
                "count" => LakeType.Long,
                "sum" or "avg" => LakeType.Double,
                _ => m.Field is not null && source.TryGetValue(m.Field, out var f) && f.Type is "number" or "integer" ? LakeType.Double : LakeType.String,
            })));

            var data = await db.GoldRows.AsNoTracking().Where(r => r.ProjectId == projectId && r.View == v.Name).Select(r => r.DataJson).ToListAsync(ct);
            var rows = data.Select(j => JsonNode.Parse(j)!.AsObject()).Select(o => columns.Select(c => Value(o[c.Name], c.Type)).ToArray()).ToList();
            done.Add(await WriteSnapshotAsync(db, projectId, dataset, columns, rows, built.BuiltToSeq, built.BuiltToHash, ct));
            await db.SaveChangesAsync(ct);
        }

        return done;
    }

    private static object? Value(JsonNode? node, LakeType type)
    {
        if (node is null) return null;
        return type switch
        {
            LakeType.Long => node.GetValue<long>(),
            LakeType.Double => (double)node.GetValue<decimal>(),
            LakeType.Bool => node.GetValue<bool>(),
            _ => node.GetValueKind() == System.Text.Json.JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString(),
        };
    }

    private async Task<LakeDataset> WriteSnapshotAsync(AnchorDb context, string projectId, string dataset, IReadOnlyList<LakeColumn> columns,
        IReadOnlyList<object?[]> rows, long asOfSeq, string asOfHash, CancellationToken ct)
    {
        var bytes = await ParquetTable.WriteAsync(columns, rows, ct, new Dictionary<string, string>
        {
            ["anchorbase.project"] = projectId, ["anchorbase.dataset"] = dataset,
            ["anchorbase.as_of_seq"] = asOfSeq.ToString(CultureInfo.InvariantCulture), ["anchorbase.as_of_hash"] = asOfHash,
        });
        using var content = new MemoryStream(bytes);
        return await RecordSnapshotAsync(context, projectId, dataset, content, Convert.ToHexStringLower(SHA256.HashData(bytes)), rows.Count, asOfSeq, asOfHash, ct);
    }

    /// <summary>Stores a snapshot file, its _latest.json, and the dataset's export position (saved by the caller).</summary>
    private async Task<LakeDataset> RecordSnapshotAsync(AnchorDb context, string projectId, string dataset, Stream content, string sha, long rows,
        long asOfSeq, string asOfHash, CancellationToken ct)
    {
        var file = $"snapshot-{asOfSeq:D12}.parquet";
        await blobs.WriteAsync($"{Root(projectId)}/{dataset}/{file}", content, "application/vnd.apache.parquet", ct);
        var snap = new LakeSnapshot(file, asOfSeq, rows, sha, Clock.Now());
        using (var latest = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(Json.Write(new { dataset, project = projectId, asOfHash, latest = snap }))))
            await blobs.WriteAsync($"{Root(projectId)}/{dataset}/_latest.json", latest, "application/json", ct);

        var state = await context.LakeExports.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Dataset == dataset, ct);
        if (state is null)
        {
            state = new LakeExport { ProjectId = projectId, Dataset = dataset };
            context.LakeExports.Add(state);
        }

        state.LastSeq = asOfSeq;
        state.LastHash = asOfHash;
        state.Parts += 1;
        state.Rows = rows;
        state.UpdatedAt = Clock.Now();
        return Dataset(state);
    }

    // ---------------------------------------------------------------- Reading the lake

    private LakeDataset Dataset(LakeExport x) =>
        new(x.Dataset, x.LastSeq, x.LastHash, x.Parts, x.Rows, x.UpdatedAt, blobs.Describe($"{Root(x.ProjectId)}/{x.Dataset}"));

    public async Task<LakeStatus> StatusAsync(string projectId, CancellationToken ct) =>
        new(options.Value.Region, blobs.Describe(Root(projectId)),
            (await db.LakeExports.AsNoTracking().Where(x => x.ProjectId == projectId).OrderBy(x => x.Dataset).ToListAsync(ct)).Select(Dataset).ToList());

    public async Task<IReadOnlyList<string>> FilesAsync(string projectId, CancellationToken ct)
    {
        var files = new List<string>();
        await foreach (var key in blobs.ListAsync(Root(projectId) + "/", ct)) files.Add(key[(Root(projectId).Length + 1)..]);
        return files;
    }

    public async Task<Stream> OpenAsync(string projectId, string path, CancellationToken ct)
    {
        path = StorageService.CheckPath(path);
        var key = $"{Root(projectId)}/{path}";
        if (!await blobs.ExistsAsync(key, ct)) throw new ApiError(404, "not_found", $"No file '{path}' in the lake.");
        return await blobs.OpenReadAsync(key, ct);
    }

    /// <summary>Deletes everything a project has in this region's lake (after it moves away).</summary>
    public async Task DeleteAllAsync(string projectId, CancellationToken ct)
    {
        var keys = new List<string>();
        await foreach (var key in blobs.ListAsync(Root(projectId) + "/", ct)) keys.Add(key);
        foreach (var key in keys) await blobs.DeleteAsync(key, ct);
        await db.LakeExports.Where(x => x.ProjectId == projectId).ExecuteDeleteAsync(ct);
    }
}

/// <summary>Exports every project's new audit entries to the lake on a timer (Anchorbase:Lake:ExportSeconds; 0 is off).</summary>
public sealed class LakeExporter(IServiceScopeFactory scopes, ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<LakeExporter> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = options.Value.Lake.ExportSeconds;
        if (seconds <= 0) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var region = options.Value.Region;
                await databases.ForEachAsync(async db =>
                {
                    var behind = await (from p in db.Projects.AsNoTracking()
                                        where p.MovedAt == null && p.Region == region && p.LastSeq > 0
                                        join x in db.LakeExports.AsNoTracking().Where(x => x.Dataset == LakeService.AuditDataset) on p.Id equals x.ProjectId into done
                                        from x in done.DefaultIfEmpty()
                                        where x == null || x.LastSeq < p.LastSeq
                                        select p.Id).ToListAsync(stoppingToken);
                    foreach (var id in behind)
                    {
                        using var scope = scopes.CreateProjectScope(id);
                        await scope.ServiceProvider.GetRequiredService<LakeService>().ExportAuditAsync(id, stoppingToken);
                    }
                }, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Lake export pass failed");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }
}
