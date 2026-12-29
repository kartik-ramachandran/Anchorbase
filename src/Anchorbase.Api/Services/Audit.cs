using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>
/// The tamper-evident audit chain. Each entry's hash covers the previous entry's hash and every
/// field of its own, so editing or deleting any entry breaks every hash after it.
/// </summary>
public static class AuditChain
{
    public static readonly string Genesis = new('0', 64);

    /// <summary>The format new entries are written in: see <see cref="AuditEntry.Format"/>.</summary>
    public const int CurrentFormat = 1;

    /// <summary>SHA-256 of an entry's before or after JSON, as format 1 hashes it; empty for none.</summary>
    public static string Digest(string? json) =>
        json is null ? "" : Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(json)));

    /// <summary>The data side of a format 1 entry: the digest kept at erasure, or the digest of the JSON still there.</summary>
    private static string Side(string? json, string? erasedDigest) => erasedDigest ?? Digest(json);

    public static string Hash(AuditEntry e)
    {
        var sb = new StringBuilder();
        var (before, after) = e.Format >= 1
            ? ("sha256:" + Side(e.BeforeJson, e.BeforeDigest), "sha256:" + Side(e.AfterJson, e.AfterDigest))
            : (e.BeforeJson ?? "", e.AfterJson ?? "");
        // Length-prefixed, so no field value can be crafted to look like a field boundary.
        foreach (var field in new[]
                 {
                     e.PrevHash, e.ProjectId, e.Seq.ToString(CultureInfo.InvariantCulture), Clock.Format(e.At),
                     e.ActorId, e.ActorName, e.ActorKind, e.Action, e.Collection ?? "", e.RecordId ?? "",
                     before, after, e.Detail ?? "",
                 })
        {
            sb.Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field).Append('|');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// Erased: entries whose data was erased (on request, with an erasure on record). ErasedUnchecked: those of them
    /// written before format 1, whose own contents can no longer be checked; their place in the chain still is.
    /// </summary>
    public sealed record VerifyResult(bool Valid, long Entries, string Head, long? BrokenAtSeq, string? Problem, int Erased = 0, int ErasedUnchecked = 0);

    /// <summary>Walks the chain in order and reports the first entry that does not match.</summary>
    public static VerifyResult Verify(IEnumerable<AuditEntry> ordered, Project project)
    {
        var walker = new Walker();
        foreach (var e in ordered)
        {
            if (!walker.Add(e)) break;
        }

        return walker.Finish(project);
    }

    /// <summary>Checks a chain one entry at a time, so it need not all be in memory.</summary>
    public sealed class Walker(long fromSeq = 0, string? fromHash = null)
    {
        private string _prev = fromHash ?? Genesis;
        private long _count = fromSeq;
        private VerifyResult? _broken;
        private readonly List<long> _erased = [];
        private readonly HashSet<long> _erasureOnRecord = [];
        private int _unchecked;

        /// <summary>Takes the next entry. False when it does not fit, after which there is no point going on.</summary>
        public bool Add(AuditEntry e)
        {
            _count++;
            // An entry erased before format 1 cannot be rehashed (its data is gone); its link to the chain still is checked.
            var legacyErased = e.ErasedAt is not null && e.Format < 1;
            var problem = e.Seq != _count ? $"Sequence gap: expected {_count}, found {e.Seq}."
                : e.PrevHash != _prev ? "Entry does not link to the previous entry's hash."
                : e.ErasedAt is null && (e.BeforeDigest is not null || e.AfterDigest is not null) ? "Entry has digests in place of data but was never erased."
                : !legacyErased && Hash(e) != e.Hash ? "Entry's contents do not match its hash."
                : null;
            if (problem is not null)
            {
                _broken = new(false, _count, _prev, e.Seq, problem);
                return false;
            }

            if (e.ErasedAt is not null)
            {
                _erased.Add(e.Seq);
                if (legacyErased) _unchecked++;
            }

            if (e.Action == "record.erased") _erasureOnRecord.UnionWith(ErasedSeqs(e.AfterJson));
            _prev = e.Hash;
            return true;
        }

        public VerifyResult Finish(Project project)
        {
            if (_broken is not null) return _broken;
            if (_prev != project.LastAuditHash || _count != project.LastSeq)
                return new(false, _count, _prev, null, "Chain ends before the project's recorded head: entries are missing.");
            // Data may only disappear from the log through an erasure that is itself in the log.
            if (_erased.FirstOrDefault(s => !_erasureOnRecord.Contains(s)) is var missing and > 0)
                return new(false, _count, _prev, missing, $"Entry {missing} had its data removed, but no erasure of it is on record.", _erased.Count, _unchecked);
            return new(true, _count, _prev, null, null, _erased.Count, _unchecked);
        }

        private static IEnumerable<long> ErasedSeqs(string? json)
        {
            if (json is null) return [];
            try { return (System.Text.Json.Nodes.JsonNode.Parse(json)?["seqs"] as System.Text.Json.Nodes.JsonArray ?? []).Select(n => n!.GetValue<long>()).ToList(); }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or InvalidOperationException or FormatException) { return []; }
        }
    }
}

/// <summary>
/// Silver rows waiting to be written: for each table, the last state of each row (null: deleted). Written as one
/// statement per table each way, however many rows.
/// </summary>
public sealed class SilverBuffer
{
    private sealed class Table(string upsertSql, string deleteSql)
    {
        public string UpsertSql { get; } = upsertSql;
        public string DeleteSql { get; } = deleteSql;
        public Dictionary<string, System.Text.Json.Nodes.JsonObject?> Rows { get; } = new(StringComparer.Ordinal);
    }

    private readonly Dictionary<string, Table> _tables = new(StringComparer.Ordinal);

    public bool IsEmpty => _tables.Count == 0;

    public void Add(string table, string upsertSql, string deleteSql, string id, System.Text.Json.Nodes.JsonObject? row)
    {
        if (!_tables.TryGetValue(table, out var t)) _tables[table] = t = new Table(upsertSql, deleteSql);
        t.Rows[id] = row;
    }

    public void MergeFrom(SilverBuffer other)
    {
        foreach (var (name, t) in other._tables)
            foreach (var (id, row) in t.Rows) Add(name, t.UpsertSql, t.DeleteSql, id, row);
        other._tables.Clear();
    }

    /// <summary>The statements for everything waiting; the buffer is then empty.</summary>
    public List<(string Sql, object?[] Args)> TakeStatements()
    {
        var statements = new List<(string, object?[])>();
        foreach (var t in _tables.Values)
        {
            var upserts = t.Rows.Values.OfType<System.Text.Json.Nodes.JsonObject>().ToArray();
            if (upserts.Length > 0) statements.Add((t.UpsertSql, [new System.Text.Json.Nodes.JsonArray(upserts).ToJsonString()]));
            var deletes = t.Rows.Where(r => r.Value is null).Select(r => r.Key).ToArray();
            if (deletes.Length > 0) statements.Add((t.DeleteSql, [deletes]));
        }

        _tables.Clear();
        return statements;
    }

    /// <summary>Writes everything waiting (plus <paramref name="also"/>, in the same round trip).</summary>
    public async Task FlushAsync(AnchorDb db, CancellationToken ct, (string Sql, object?[] Args)? also = null)
    {
        var statements = TakeStatements();
        if (also is { } extra) statements.Add(extra);
        if (statements.Count == 0) return;
        var sql = new StringBuilder();
        var args = new List<object?>();
        foreach (var (text, values) in statements)
        {
            var offset = args.Count;
            sql.Append(System.Text.RegularExpressions.Regex.Replace(text, @"\{(\d+)\}",
                m => "{" + (offset + int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture) + "}"));
            args.AddRange(values);
        }

        await db.Database.ExecuteSqlRawAsync(sql.ToString(), args!, ct);
    }
}

/// <summary>One project's write in progress. Hands out sequence numbers and appends audit entries.</summary>
/// <summary>What the writes of one group commit share: settings read once for all of them.</summary>
public sealed class WriteGroup
{
    /// <summary>The project's governance settings, read by the first write that needs them; dropped when a write changes them.</summary>
    public ProjectGovernance? Governance { get; set; }
}

public sealed class WriteScope(AnchorDb db, Project project, Dictionary<string, CollectionDef>? tables = null, WriteGroup? group = null)
{
    public AnchorDb Db { get; } = db;
    public Project Project { get; } = project;
    public bool Changed { get; private set; }

    private ProjectGovernance? _governance;

    /// <summary>The project's governance settings, read once per write.</summary>
    public async Task<ProjectGovernance> GovernanceAsync(CancellationToken ct)
    {
        if (_governance is not null) return _governance;
        _governance = group?.Governance ?? await Governance.LoadAsync(Db, Project.Id, ct);
        if (group is not null) group.Governance = _governance;
        return _governance;
    }

    /// <summary>Table definitions already read in this group of writes: each is looked up once, not once per write.</summary>
    private readonly Dictionary<string, CollectionDef> _tables = tables ?? new(StringComparer.Ordinal);

    // ---- Rows read ahead for a group of changes, so each change does not cost a round trip of its own.

    private readonly Dictionary<(string Table, string Id), RecordRow?> _rows = new();
    private readonly Dictionary<string, HashSet<string>> _liveIds = new(StringComparer.Ordinal);

    /// <summary>Loads (tracked) the rows these ids name, in one query; ids with no row are remembered as missing.</summary>
    public async Task PrefetchRowsAsync(string table, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        var wanted = ids.Where(id => !_rows.ContainsKey((table, id))).Distinct().ToList();
        if (wanted.Count == 0) return;
        foreach (var chunk in wanted.Chunk(1000))
        {
            var found = await Db.Records.Where(r => r.ProjectId == Project.Id && r.Collection == table && chunk.Contains(r.Id)).ToListAsync(ct);
            foreach (var id in chunk) _rows[(table, id)] = null;
            foreach (var r in found) _rows[(table, r.Id)] = r;
        }
    }

    /// <summary>A row read ahead (or known to be missing). False when it was not read ahead.</summary>
    public bool TryGetPrefetched(string table, string id, out RecordRow? row) => _rows.TryGetValue((table, id), out row);

    /// <summary>Learns, in one query, which of these ids are live rows of a table (for checking references).</summary>
    public async Task PrefetchLiveIdsAsync(string table, IReadOnlyCollection<string> ids, CancellationToken ct)
    {
        if (!_liveIds.TryGetValue(table, out var known)) _liveIds[table] = known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in ids.Distinct().Chunk(1000))
        {
            var live = await Db.Records.AsNoTracking().Where(r => r.ProjectId == Project.Id && r.Collection == table && chunk.Contains(r.Id) && !r.Deleted)
                .Select(r => r.Id).ToListAsync(ct);
            known.UnionWith(live);
            _checkedIds.UnionWith(chunk.Select(id => (table, id)));
        }
    }

    private readonly HashSet<(string, string)> _checkedIds = new();

    /// <summary>A row this write will add (or delete) before the changes after it: references to it count from then on.</summary>
    public void WillBeLive(string table, string id, bool live) => _planned[(table, id)] = live;

    /// <summary>Whether a row will be there once the changes planned so far in this write apply; null when none touches it.</summary>
    public bool? PlannedLive(string table, string id) => _planned.TryGetValue((table, id), out var live) ? live : null;

    private readonly Dictionary<(string, string), bool> _planned = new();

    /// <summary>Pending proposals by the rows they depend on, read once per write (see Basis.DependentsAsync).</summary>
    internal Dictionary<(string Table, string Id), HashSet<string>>? PendingOn { get; set; }

    /// <summary>Whether a reference target is a live row, if it was read ahead; null when it was not.</summary>
    public bool? KnownLive(string table, string id) =>
        _checkedIds.Contains((table, id)) ? _liveIds.TryGetValue(table, out var s) && s.Contains(id) : null;

    private readonly Dictionary<string, List<FieldDef>> _fields = new(StringComparer.Ordinal);

    /// <summary>A table's fields, parsed once per write rather than once per row.</summary>
    public List<FieldDef> FieldsOf(CollectionDef def)
    {
        if (!_fields.TryGetValue(def.FieldsJson, out var fields)) _fields[def.FieldsJson] = fields = Json.Read<List<FieldDef>>(def.FieldsJson);
        return fields;
    }

    /// <summary>After a change to a table's definition: later writes in this group read it afresh.</summary>
    public void ForgetTables() => _tables.Clear();

    public async Task<CollectionDef?> TableAsync(string name, CancellationToken ct)
    {
        if (_tables.TryGetValue(name, out var known)) return known;
        var found = await RecordService.FindCollectionAsync(Db, Project.Id, name, ct);
        if (found is not null) _tables[name] = found; // Only found tables: one created later in the group is still seen.
        return found;
    }

    private readonly List<(string Sql, object?[] Args)> _statements = [];

    /// <summary>
    /// SQL to run in the same transaction as this write, just before it is saved (silver tables). Parameters are
    /// written {0}, {1}… within each statement.
    /// </summary>
    public void Sql(string sql, params object?[] args) => _statements.Add((sql, args));

    /// <summary>For a write that changes state without an audit entry of its own (a gold table catching up).</summary>
    public void MarkChanged() => Changed = true;

    private readonly SilverBuffer _silver = new();

    /// <summary>
    /// A row's new state for a silver table (null when it was deleted). Every row a write changes in one table goes in
    /// one statement, rather than one statement per row. <paramref name="upsertSql"/> takes the rows as a JSON array in
    /// {0}; <paramref name="deleteSql"/> takes the ids as an array in {0}.
    /// </summary>
    public void SilverRow(string table, string upsertSql, string deleteSql, string id, System.Text.Json.Nodes.JsonObject? row) =>
        _silver.Add(table, upsertSql, deleteSql, id, row);

    /// <summary>
    /// Runs this write's queued SQL. With <paramref name="deferSilver"/> (a group of writes sharing a transaction), this
    /// write's silver rows wait in that buffer and go to the database together with the whole group's, once, before the
    /// commit; otherwise they go now. Silver rows already waiting are written first if this write changes a table.
    /// </summary>
    public async Task FlushSqlAsync(CancellationToken ct, SilverBuffer? deferSilver = null)
    {
        if (deferSilver is not null && _statements.Count > 0) await deferSilver.FlushAsync(Db, ct); // Rows before table changes.
        if (deferSilver is null) _statements.AddRange(_silver.TakeStatements());
        if (Db.Database.IsNpgsql()) await CopyNewRowsAsync(ct);
        if (_statements.Count == 0) return;
        var sql = new StringBuilder();
        var args = new List<object?>();
        foreach (var (text, values) in _statements)
        {
            var offset = args.Count;
            sql.Append(System.Text.RegularExpressions.Regex.Replace(text, @"\{(\d+)\}",
                m => "{" + (offset + int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture)).ToString(CultureInfo.InvariantCulture) + "}"));
            args.AddRange(values);
        }

        _statements.Clear();
        await Db.Database.ExecuteSqlRawAsync(sql.ToString(), args!, ct);
    }

    /// <summary>After the write saved: its silver rows join the group's, to be written with them.</summary>
    public void DeferSilverTo(SilverBuffer group) => group.MergeFrom(_silver);

    /// <summary>A write that adds at least this many rows and audit entries loads them with COPY.</summary>
    private const int CopyThreshold = 64;

    /// <summary>
    /// New rows and audit entries, loaded with PostgreSQL's binary COPY instead of one INSERT each: the same rows, in the
    /// same transaction (so they commit or roll back with everything else), at a fraction of the cost. Changed rows and
    /// everything else still go through EF Core.
    /// </summary>
    private async Task CopyNewRowsAsync(CancellationToken ct)
    {
        var rows = Db.ChangeTracker.Entries<RecordRow>().Where(e => e.State == EntityState.Added).ToList();
        var audits = Db.ChangeTracker.Entries<AuditEntry>().Where(e => e.State == EntityState.Added).ToList();
        if (rows.Count + audits.Count < CopyThreshold) return;

        var conn = (Npgsql.NpgsqlConnection)Db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        if (audits.Count > 0)
        {
            await using var copy = await conn.BeginBinaryImportAsync(
                "COPY \"AuditEntries\" (\"ProjectId\", \"Seq\", \"At\", \"ActorId\", \"ActorName\", \"ActorKind\", \"Action\", \"Collection\", " +
                "\"RecordId\", \"BeforeJson\", \"AfterJson\", \"Detail\", \"PrevHash\", \"Hash\", \"Format\") FROM STDIN (FORMAT BINARY)", ct);
            foreach (var e in audits.Select(x => x.Entity).OrderBy(x => x.Seq))
            {
                await copy.StartRowAsync(ct);
                await copy.WriteAsync(e.ProjectId, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Seq, NpgsqlTypes.NpgsqlDbType.Bigint, ct);
                await copy.WriteAsync(DateTime.SpecifyKind(e.At, DateTimeKind.Utc), NpgsqlTypes.NpgsqlDbType.TimestampTz, ct);
                await copy.WriteAsync(e.ActorId, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.ActorName, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.ActorKind, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Action, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await WriteTextAsync(copy, e.Collection, ct);
                await WriteTextAsync(copy, e.RecordId, ct);
                await WriteTextAsync(copy, e.BeforeJson, ct);
                await WriteTextAsync(copy, e.AfterJson, ct);
                await WriteTextAsync(copy, e.Detail, ct);
                await copy.WriteAsync(e.PrevHash, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Hash, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await copy.WriteAsync(e.Format, NpgsqlTypes.NpgsqlDbType.Integer, ct);
            }

            await copy.CompleteAsync(ct);
        }

        if (rows.Count > 0)
        {
            await using var copy = await conn.BeginBinaryImportAsync(
                "COPY \"Records\" (\"ProjectId\", \"Collection\", \"Id\", \"DataJson\", \"Version\", \"Seq\", \"Deleted\", \"UpdatedAt\", \"UpdatedBy\") FROM STDIN (FORMAT BINARY)", ct);
            foreach (var r in rows.Select(x => x.Entity))
            {
                await copy.StartRowAsync(ct);
                await copy.WriteAsync(r.ProjectId, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.Collection, NpgsqlTypes.NpgsqlDbType.Text, ct);
                await copy.WriteAsync(r.Id, NpgsqlTypes.NpgsqlDbType.Text, ct);
                if (r.DataJson is null) await copy.WriteNullAsync(ct);
                else await copy.WriteAsync(r.DataJson, NpgsqlTypes.NpgsqlDbType.Jsonb, ct);
                await copy.WriteAsync(r.Version, NpgsqlTypes.NpgsqlDbType.Bigint, ct);
                await copy.WriteAsync(r.Seq, NpgsqlTypes.NpgsqlDbType.Bigint, ct);
                await copy.WriteAsync(r.Deleted, NpgsqlTypes.NpgsqlDbType.Boolean, ct);
                await copy.WriteAsync(DateTime.SpecifyKind(r.UpdatedAt, DateTimeKind.Utc), NpgsqlTypes.NpgsqlDbType.TimestampTz, ct);
                await copy.WriteAsync(r.UpdatedBy, NpgsqlTypes.NpgsqlDbType.Text, ct);
            }

            await copy.CompleteAsync(ct);
        }

        // Already in the database (in this transaction): EF Core must not insert them again.
        foreach (var e in rows) e.State = EntityState.Unchanged;
        foreach (var e in audits) e.State = EntityState.Unchanged;
    }

    private static async Task WriteTextAsync(Npgsql.NpgsqlBinaryImporter copy, string? value, CancellationToken ct)
    {
        if (value is null) await copy.WriteNullAsync(ct);
        else await copy.WriteAsync(value, NpgsqlTypes.NpgsqlDbType.Text, ct);
    }

    public AuditEntry Audit(
        Actor actor, string action, string? collection = null, string? recordId = null,
        string? before = null, string? after = null, string? detail = null)
    {
        var entry = new AuditEntry
        {
            ProjectId = Project.Id,
            Seq = Project.LastSeq + 1,
            At = Clock.Now(),
            ActorId = actor.Id,
            ActorName = actor.Name,
            ActorKind = actor.Kind,
            Action = action,
            Collection = collection,
            RecordId = recordId,
            BeforeJson = before,
            AfterJson = after,
            Detail = detail,
            PrevHash = string.IsNullOrEmpty(Project.LastAuditHash) ? AuditChain.Genesis : Project.LastAuditHash,
            Format = AuditChain.CurrentFormat,
        };
        entry.Hash = AuditChain.Hash(entry);

        Project.LastSeq = entry.Seq;
        Project.LastAuditHash = entry.Hash;
        Db.AuditEntries.Add(entry);
        Changed = true;
        Infrastructure.Telemetry.AuditEntries.Add(1, new("action", action), new("actor", actor.Kind));
        return entry;
    }
}

/// <summary>
/// Runs a change against one project with the project row as its lock. If another writer got
/// there first, the save fails on the concurrency stamp and the whole change is re-run from fresh
/// state, so sequence numbers and the audit chain stay linear.
/// </summary>
public sealed class ProjectWriter(AnchorDb db, ILogger<ProjectWriter> log, Realtime.ChangeNotifier notifier, WriteBatcher batcher)
{
    private const int MaxAttempts = 6;

    /// <summary>
    /// SQLite has no row lock to queue on, so writes to one project take turns in this process (SQLite is one server).
    /// Without it, a bulk load racing the embedding and gold workers ran out of retries, and writes sharing one
    /// context (several submitted at once from one scope) used it from two threads at the same time.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> SqliteTurns = new();

    public async Task<T> WriteAsync<T>(string projectId, Func<WriteScope, Task<T>> work, CancellationToken ct)
    {
        using var activity = Infrastructure.Telemetry.Source.StartActivity("project.write");
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        try { return await WriteCoreAsync(projectId, work, ct); }
        finally { Infrastructure.Telemetry.WriteDuration.Record(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds); }
    }

    private async Task<T> WriteCoreAsync<T>(string projectId, Func<WriteScope, Task<T>> work, CancellationToken ct)
    {
        if (db.Database.IsNpgsql()) return await batcher.EnqueueAsync(projectId, work, ct);

        // Keyed by the database file as well: two servers in one process (tests of regions) hold the same project apart.
        var key = $"{db.Database.GetConnectionString()}|{projectId}";
        if (InsideSqliteWrite.Value == key)
            throw new InvalidOperationException("A write to a project cannot start another write to the same project.");
        var turn = SqliteTurns.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        await turn.WaitAsync(ct);
        try
        {
            InsideSqliteWrite.Value = key;
            return await WriteSqliteAsync(projectId, work, ct);
        }
        finally
        {
            InsideSqliteWrite.Value = null;
            turn.Release();
        }
    }

    private static readonly AsyncLocal<string?> InsideSqliteWrite = new();

    private async Task<T> WriteSqliteAsync<T>(string projectId, Func<WriteScope, Task<T>> work, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            db.ChangeTracker.Clear();
            var project = await db.Projects.SingleOrDefaultAsync(p => p.Id == projectId, ct)
                ?? throw new ApiError(404, "not_found", "No such project.");

            var scope = new WriteScope(db, project);
            var result = await work(scope);
            if (!scope.Changed)
            {
                db.ChangeTracker.Clear();
                return result;
            }

            project.ConcurrencyStamp = Guid.NewGuid();
            try
            {
                await scope.FlushSqlAsync(ct);
                await db.SaveChangesAsync(ct);
                notifier.Notify(projectId); // Wake realtime streams and webhook delivery.
                return result;
            }
            catch (DbUpdateException ex) when (attempt < MaxAttempts)
            {
                log.LogDebug(ex, "Write to {Project} lost a race (attempt {Attempt}); retrying", projectId, attempt);
                await Task.Delay(Random.Shared.Next(5, 20 * attempt), ct);
            }
        }
    }

}

/// <summary>
/// Group commit for PostgreSQL. Writes to one project are queued and applied by one worker, in order, many to a
/// transaction: the project row is locked once, each write runs under its own savepoint (so one failing write
/// does not undo the others), and the whole group pays for a single commit. The audit chain stays strictly linear,
/// but throughput no longer stops at one disk flush per write. Writes to different projects run in parallel.
/// </summary>
public sealed class WriteBatcher(IServiceScopeFactory scopes, Realtime.ChangeNotifier notifier, Realtime.ClusterBus bus, Data.ProjectDatabases databases, ILogger<WriteBatcher> log)
{
    private const int MaxBatch = 256;

    private interface IItem
    {
        CancellationToken Token { get; }
        Task<(bool Changed, Exception? Error)> RunAsync(WriteScope scope);
        void Complete();
        void Fail(Exception e);
    }

    private sealed class Item<T>(Func<WriteScope, Task<T>> work, CancellationToken token) : IItem
    {
        private readonly TaskCompletionSource<T> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private T? _result;
        public Task<T> Task => _done.Task;
        public CancellationToken Token { get; } = token;

        public async Task<(bool, Exception?)> RunAsync(WriteScope scope)
        {
            try
            {
                _result = await work(scope);
                return (scope.Changed, null);
            }
            catch (Exception e)
            {
                return (false, e);
            }
        }

        public void Complete() => _done.TrySetResult(_result!);
        public void Fail(Exception e) => _done.TrySetException(e);
    }

    private sealed class Queue
    {
        public readonly System.Collections.Concurrent.ConcurrentQueue<IItem> Items = new();
        public int Running;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Queue> _queues = new();

    /// <summary>Set while a worker runs a write, to catch a write that waits on another write to the same project (a deadlock).</summary>
    private static readonly AsyncLocal<string?> InsideProject = new();

    public Task<T> EnqueueAsync<T>(string projectId, Func<WriteScope, Task<T>> work, CancellationToken ct)
    {
        if (InsideProject.Value == projectId)
            throw new InvalidOperationException("A write to a project cannot start another write to the same project.");

        var item = new Item<T>(work, ct);
        var queue = _queues.GetOrAdd(projectId, _ => new Queue());
        queue.Items.Enqueue(item);
        if (Interlocked.CompareExchange(ref queue.Running, 1, 0) == 0)
            _ = Task.Run(() => DrainAsync(projectId, queue));
        return item.Task;
    }

    private async Task DrainAsync(string projectId, Queue queue)
    {
        while (true)
        {
            var batch = new List<IItem>(MaxBatch);
            while (batch.Count < MaxBatch && queue.Items.TryDequeue(out var next)) batch.Add(next);

            if (batch.Count > 0)
            {
                try
                {
                    await RunBatchAsync(projectId, batch);
                }
                catch (Exception e)
                {
                    log.LogError(e, "Write batch for {Project} failed", projectId);
                    foreach (var item in batch) item.Fail(e);
                }
            }

            // Stop, unless something arrived between the last dequeue and now.
            Interlocked.Exchange(ref queue.Running, 0);
            if (queue.Items.IsEmpty || Interlocked.CompareExchange(ref queue.Running, 1, 0) != 0) return;
        }
    }

    private async Task RunBatchAsync(string projectId, List<IItem> batch)
    {
        using var services = scopes.CreateProjectScope(projectId);
        var db = services.ServiceProvider.GetRequiredService<AnchorDb>();
        // Other servers listen on the home database: a project with a database of its own tells them after it commits.
        var ownDatabase = databases.ConnectionFor(projectId) != databases.Home;
        // EF would wrap every save in its own savepoint (two extra round trips). Failures are handled for the whole
        // group below, so they are not needed.
        db.Database.AutoSavepointsEnabled = false;
        await using var tx = await db.Database.BeginTransactionAsync();

        async Task<Project> LockAsync() =>
            await db.Projects.FromSqlInterpolated($"SELECT * FROM \"Projects\" WHERE \"Id\" = {projectId} FOR UPDATE").SingleOrDefaultAsync()
            ?? throw new ApiError(404, "not_found", "No such project.");

        var project = await LockAsync();
        var outcomes = new List<(IItem Item, Exception? Error)>(batch.Count);
        var anyChange = false;
        var silver = new SilverBuffer(); // The group's silver rows, written once before the commit.
        var tables = new Dictionary<string, CollectionDef>(StringComparer.Ordinal);
        var group = new WriteGroup(); // Governance read once for the group, not once per write.
        InsideProject.Value = projectId;
        try
        {
            for (var i = 0; i < batch.Count; i++)
            {
                var item = batch[i];
                if (item.Token.IsCancellationRequested)
                {
                    outcomes.Add((item, new OperationCanceledException(item.Token)));
                    continue;
                }

                var scope = new WriteScope(db, project, tables, group);
                var (changed, error) = await item.RunAsync(scope);
                // A write that changed the settings: the writes after it read them afresh.
                if (db.ChangeTracker.Entries<ProjectGovernance>().Any(e => e.State is EntityState.Added or EntityState.Modified)) group.Governance = null;
                Exception? databaseError = error is System.Data.Common.DbException or DbUpdateException ? error : null;
                if (error is null && changed)
                {
                    try
                    {
                        project.ConcurrencyStamp = Guid.NewGuid();
                        await scope.FlushSqlAsync(CancellationToken.None, silver);
                        await db.SaveChangesAsync();
                        scope.DeferSilverTo(silver);
                        anyChange = true;
                    }
                    catch (Exception e) when (e is DbUpdateException or System.Data.Common.DbException)
                    {
                        databaseError = error = e;
                    }
                }

                if (databaseError is not null)
                {
                    // PostgreSQL has abandoned the transaction. Undo the whole group, fail this write, and run the
                    // others again in a new transaction. Rare: invalid writes are refused before they reach the database.
                    await tx.RollbackAsync();
                    InsideProject.Value = null;
                    item.Fail(databaseError);
                    var rest = outcomes.Where(o => o.Error is null).Select(o => o.Item).Concat(batch.Skip(i + 1)).ToList(); // Same order as they came.
                    foreach (var (failed, e) in outcomes.Where(o => o.Error is not null)) failed.Fail(e!);
                    if (rest.Count > 0) await RunBatchAsync(projectId, rest);
                    return;
                }

                // Each write starts clean, never from another write's leftovers. A write that failed in its own checks
                // (or changed nothing) has only made reads, so its half-built changes are simply dropped.
                db.ChangeTracker.Clear();
                if (error is null && changed) db.Projects.Attach(project);
                else project = await LockAsync();
                outcomes.Add((item, error));
            }
        }
        finally
        {
            InsideProject.Value = null;
        }

        if (anyChange)
        {
            // The group's silver rows, and the word to other servers sharing this database (NOTIFY is transactional:
            // it goes out only on commit), in one round trip.
            await silver.FlushAsync(db, CancellationToken.None, bus.Enabled && !ownDatabase
                ? ("SELECT pg_notify({0}, {1});", [Realtime.ClusterBus.ChannelName, Realtime.ClusterBus.ChangePayload(projectId, bus.InstanceId)])
                : null);
            await tx.CommitAsync();
            if (bus.Enabled && ownDatabase) await bus.PublishAsync(new Realtime.ClusterBus.Message("c", projectId, bus.InstanceId));
        }
        else
        {
            await tx.RollbackAsync();
        }

        foreach (var (item, error) in outcomes)
        {
            if (error is null) item.Complete();
            else item.Fail(error);
        }

        if (anyChange) notifier.Notify(projectId);
    }
}
