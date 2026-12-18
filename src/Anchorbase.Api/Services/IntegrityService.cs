using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>A row that does not match the audit log, and how.</summary>
public sealed record RowProblem(string Collection, string Id, string Problem);

/// <summary>Rows compared with the audit log. <see cref="More"/>: the check stopped at its limit of problems, so there may be others.</summary>
public sealed record RowCheck(bool Valid, long Checked, IReadOnlyList<RowProblem> Problems, bool More);

/// <summary>The audit chain, then every row against it. Rows is null when the chain itself is broken, as there is nothing to compare with.</summary>
public sealed record IntegrityResult(bool Valid, long Entries, string Head, long? BrokenAtSeq, string? Problem, RowCheck? Rows, int Erased = 0, int ErasedUnchecked = 0);

/// <summary>
/// Checks that a project is what its audit log says it is. First the log against itself (each entry's hash covers the
/// one before it), then the rows against the log: a row edited, added, deleted or rolled back straight in the database,
/// around Anchorbase, has no audit entry to account for it.
/// <para>
/// A direct edit is not hidden by a later, legitimate change to the same row: that change's "before" does not match
/// what the log last recorded. It stays a problem until someone sets the edited fields through Anchorbase (or deletes
/// the row), which puts their decision on the record.
/// </para>
/// <para>
/// This finds changes made around Anchorbase. Someone with full control of the database who also recomputes every hash
/// could still rebuild a whole chain that agrees with itself; keep the head hash, or the lake's copy of the log,
/// somewhere they cannot reach to rule that out.
/// </para>
/// </summary>
public sealed class IntegrityService(AnchorDb db)
{
    private const int MaxProblems = 100;

    /// <summary>A field renamed or dropped: rows are rewritten for these without an audit entry each.</summary>
    private sealed record FieldEvent(long Seq, string From, string? To);

    private sealed class RowState
    {
        public long Seq;

        /// <summary>Of the row's data as last recorded; null when the last entry deleted it.</summary>
        public UInt128? Hash;

        /// <summary>
        /// Set when a change's "before" may not be what the log last recorded: the entries to go through one by one,
        /// starting with the last one known good (0 when the log had no live row).
        /// </summary>
        public List<long>? Recheck;
    }

    private sealed class TableState
    {
        public readonly Dictionary<string, RowState> Rows = new(StringComparer.Ordinal);
        public readonly List<FieldEvent> Events = [];
    }

    /// <summary>
    /// The quick check: only the entries written since a checked point (sequence number and the hash it had then). The
    /// point itself must still carry that hash; every entry after it must link and hash. Rows are not looked at.
    /// </summary>
    public async Task<IntegrityResult> CheckSinceAsync(string projectId, long fromSeq, string fromHash, CancellationToken ct)
    {
        await using var tx = await SnapshotAsync(ct);
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, ct);
        if (fromSeq > 0)
        {
            var at = await db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.Seq == fromSeq).Select(e => e.Hash).FirstOrDefaultAsync(ct);
            if (at != fromHash)
                return new(false, fromSeq, fromHash, fromSeq, at is null ? $"Entry {fromSeq}, checked before, is gone." : $"Entry {fromSeq} has changed since it was last checked.", null);
        }

        var walker = new AuditChain.Walker(fromSeq, fromSeq > 0 ? fromHash : null);
        await foreach (var e in db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.Seq > fromSeq).OrderBy(e => e.Seq).AsAsyncEnumerable().WithCancellation(ct))
            if (!walker.Add(e)) break;
        var chain = walker.Finish(project);
        return new(chain.Valid, chain.Entries, chain.Head, chain.BrokenAtSeq, chain.Problem, null, chain.Erased, chain.ErasedUnchecked);
    }

    public async Task<IntegrityResult> CheckAsync(string projectId, CancellationToken ct)
    {
        // One snapshot, so writes arriving during the check are not mistaken for tampering.
        await using var tx = await SnapshotAsync(ct);
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, ct);

        var walker = new AuditChain.Walker();
        var tables = new Dictionary<string, TableState>(StringComparer.Ordinal);
        await foreach (var e in db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId).OrderBy(e => e.Seq).AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!walker.Add(e)) break;
            Track(tables, e);
        }

        var chain = walker.Finish(project);
        if (!chain.Valid) return new(false, chain.Entries, chain.Head, chain.BrokenAtSeq, chain.Problem, null, chain.Erased, chain.ErasedUnchecked);

        var rows = await CheckRowsAsync(projectId, tables, ct);
        return new(rows.Valid, chain.Entries, chain.Head, null, rows.Valid ? null : Summary(rows), rows, chain.Erased, chain.ErasedUnchecked);
    }

    private static string Summary(RowCheck rows)
    {
        var n = rows.Problems.Count;
        return (rows.More ? $"At least {n} rows do" : n == 1 ? "1 row does" : $"{n} rows do") + " not match the audit log.";
    }

    private async Task<IAsyncDisposable> SnapshotAsync(CancellationToken ct)
    {
        if (db.Database.IsNpgsql()) return await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        // SQLite: a deferred transaction reads one snapshot without holding up writers.
        await db.Database.OpenConnectionAsync(ct);
        var tx = ((SqliteConnection)db.Database.GetDbConnection()).BeginTransaction(deferred: true);
        await db.Database.UseTransactionAsync(tx, ct);
        return new SqliteSnapshot(db, tx);
    }

    /// <summary>Lets go of the snapshot so the same context can be used again afterwards (EF keeps an enlisted transaction otherwise).</summary>
    private sealed class SqliteSnapshot(AnchorDb db, SqliteTransaction tx) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await db.Database.UseTransactionAsync(null);
            await tx.DisposeAsync();
            await db.Database.CloseConnectionAsync();
        }
    }

    // ---------------------------------------------------------------- What the log says each row should be

    private static TableState Table(Dictionary<string, TableState> tables, string name)
    {
        if (!tables.TryGetValue(name, out var t)) tables[name] = t = new TableState();
        return t;
    }

    private static void Track(Dictionary<string, TableState> tables, AuditEntry e)
    {
        if (e.Collection is null) return;
        switch (e.Action)
        {
            case "record.created" or "record.updated" or "record.deleted":
                TrackRow(Table(tables, e.Collection), e);
                break;

            // Erased on request: the row is gone, and its earlier entries no longer say what it was.
            case "record.erased" when e.RecordId is not null:
                Table(tables, e.Collection).Rows.Remove(e.RecordId);
                break;

            case "collection.renamed" or "collection.restored" when Text(e.BeforeJson, "name") is { } from && Text(e.AfterJson, "name") is { } to:
                if (tables.Remove(from, out var moved)) tables[to] = moved;
                break;

            // A dropped table's rows wait under another name until it is restored or deleted for good (older drops deleted them at once).
            case "collection.dropped" when Text(e.AfterJson, "name") is { } kept:
                if (tables.Remove(e.Collection, out var dropped)) tables[kept] = dropped;
                break;

            case "collection.dropped" or "collection.purged":
                tables.Remove(e.Collection);
                break;

            case "field.changed" when Text(e.BeforeJson, "name") is { } old && Text(e.AfterJson, "name") is { } now && old != now:
                Table(tables, e.Collection).Events.Add(new FieldEvent(e.Seq, old, now));
                break;

            case "field.dropped" when e.RecordId is not null:
                Table(tables, e.Collection).Events.Add(new FieldEvent(e.Seq, e.RecordId, null));
                break;
        }
    }

    private static void TrackRow(TableState table, AuditEntry e)
    {
        var id = e.RecordId!;
        if (!table.Rows.TryGetValue(id, out var row)) table.Rows[id] = row = new RowState();

        if (row.Recheck is not null)
        {
            row.Recheck.Add(e.Seq);
        }
        else
        {
            // Fields renamed or dropped since rewrote the row, so its hash no longer says anything: look properly.
            var rewritten = row.Hash is not null && table.Events.Count > 0 && table.Events[^1].Seq > row.Seq;
            if (rewritten || Hash(e.BeforeJson) != row.Hash) row.Recheck = [row.Hash is null ? 0 : row.Seq, e.Seq];
        }

        row.Seq = e.Seq;
        row.Hash = Hash(e.AfterJson);
    }

    private static string? Text(string? json, string name)
    {
        if (json is null) return null;
        try { return JsonNode.Parse(json) is JsonObject o && o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null; }
        catch (JsonException) { return null; }
    }

    // ---------------------------------------------------------------- What each row is

    private async Task<RowCheck> CheckRowsAsync(string projectId, Dictionary<string, TableState> tables, CancellationToken ct)
    {
        var problems = new Dictionary<(string Collection, string Id), RowProblem>();
        long count = 0;
        var seen = new HashSet<RowState>(ReferenceEqualityComparer.Instance);
        var all = true;

        var rows =
            from r in db.Records.AsNoTracking().Where(r => r.ProjectId == projectId)
            join e in db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId) on r.Seq equals e.Seq into entries
            from e in entries.DefaultIfEmpty()
            select new { r.Collection, r.Id, r.DataJson, r.Seq, r.Deleted, Recorded = e == null ? null : e.AfterJson };

        await foreach (var r in rows.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (!r.Deleted) count++;
            var table = tables.GetValueOrDefault(r.Collection);
            var state = table?.Rows.GetValueOrDefault(r.Id);
            if (state is not null) seen.Add(state);

            if (Problem(table, state, r.DataJson, r.Seq, r.Deleted, r.Recorded) is not { } problem) continue;
            problems[(r.Collection, r.Id)] = new RowProblem(r.Collection, r.Id, problem);
            if (problems.Count < MaxProblems) continue;
            all = false;
            break;
        }

        if (all)
        {
            // Rows the log says are there, and are not.
            foreach (var (name, table) in tables)
            {
                foreach (var (id, state) in table.Rows)
                {
                    if (state.Hash is null || seen.Contains(state)) continue;
                    problems[(name, id)] = new RowProblem(name, id, "The row is missing: it was deleted outside Anchorbase.");
                    if (problems.Count < MaxProblems) continue;
                    all = false;
                    break;
                }

                if (!all) break;
            }
        }

        // Rows changed outside Anchorbase, then changed again through it.
        foreach (var (name, table) in tables)
        {
            foreach (var (id, state) in table.Rows)
            {
                if (!all) break;
                if (state.Recheck is null || problems.ContainsKey((name, id))) continue;
                if (await OpenEditAsync(projectId, table, state.Recheck, ct) is not { } problem) continue;
                problems[(name, id)] = new RowProblem(name, id, problem);
                if (problems.Count >= MaxProblems) all = false;
            }
        }

        return new RowCheck(problems.Count == 0, count, [.. problems.Values], !all);
    }

    /// <summary>What is wrong with one row as it stands, or null.</summary>
    private static string? Problem(TableState? table, RowState? state, string? data, long seq, bool deleted, string? recorded)
    {
        if (state is null) return "The row was added outside Anchorbase: the audit log has no entry for it.";
        if (state.Hash is null) return deleted ? null : "The row is there, but the audit log says it was deleted.";
        if (deleted) return "The row is marked deleted, but the audit log has no entry deleting it.";

        // Its sequence number names the entry it came from; that must be the row's last.
        if (seq != state.Seq) return $"The row is as entry #{seq} left it, but its last recorded change is entry #{state.Seq}.";

        var expected = Expected(recorded, table!.Events, seq, long.MaxValue);
        var actual = Parse(data);
        if (expected is null || actual is null) return "The row's data cannot be read.";
        var differences = Differences(expected, actual);
        return differences.Count == 0 ? null
            : string.Join(" ", differences.Select(f => $"{f} is {Show(actual, f)}, but the audit log says {Show(expected, f)}."));
    }

    /// <summary>
    /// Goes through a row's recorded changes, comparing what each found with what the one before left. Returns the fields
    /// someone edited in between, unless they have been set through Anchorbase since.
    /// </summary>
    private async Task<string?> OpenEditAsync(string projectId, TableState table, List<long> seqs, CancellationToken ct)
    {
        var entries = new Dictionary<long, (string? Before, string? After)>();
        foreach (var chunk in seqs.Chunk(500))
        {
            await foreach (var e in db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && chunk.Contains(e.Seq))
                               .Select(e => new { e.Seq, e.BeforeJson, e.AfterJson }).AsAsyncEnumerable().WithCancellation(ct))
                entries[e.Seq] = (e.BeforeJson, e.AfterJson);
        }

        var open = new Dictionary<string, long>(StringComparer.Ordinal); // Field -> the entry that found it edited.
        for (var i = 1; i < seqs.Count; i++)
        {
            var (last, seq) = (seqs[i - 1], seqs[i]);
            foreach (var ev in table.Events.Where(ev => ev.Seq > last && ev.Seq < seq))
            {
                if (open.Remove(ev.From, out var at) && ev.To is not null) open[ev.To] = at;
            }

            var recorded = last == 0 ? null : Expected(entries[last].After, table.Events, last, seq);
            var found = Parse(entries[seq].Before);
            var left = Parse(entries[seq].After);
            foreach (var f in Differences(recorded ?? [], found ?? [])) open[f] = seq;

            if (left is null) open.Clear(); // Deleted: nothing of it is left.
            else foreach (var f in Differences(found ?? [], left)) open.Remove(f); // Set through Anchorbase.
        }

        return open.Count == 0 ? null
            : string.Join(" ", open.OrderBy(o => o.Value).Select(o => $"{o.Key} was changed outside Anchorbase before entry #{o.Value}, and has not been set since."));
    }

    /// <summary>A row's data as an entry recorded it, after the field renames and drops between two entries.</summary>
    private static JsonObject? Expected(string? recorded, List<FieldEvent> events, long after, long before)
    {
        if (Parse(recorded) is not { } data) return null;
        foreach (var ev in events)
        {
            if (ev.Seq <= after || ev.Seq >= before || !data.ContainsKey(ev.From)) continue;
            data.Remove(ev.From, out var value);
            if (ev.To is not null) data[ev.To] = value;
        }

        return data;
    }

    private static JsonObject? Parse(string? json)
    {
        if (json is null) return null;
        try { return JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static List<string> Differences(JsonObject a, JsonObject b) =>
        [.. a.Select(f => f.Key).Union(b.Select(f => f.Key))
            .Where(k => a.ContainsKey(k) != b.ContainsKey(k) || !JsonNode.DeepEquals(a[k], b[k]))];

    private static string Show(JsonObject data, string field)
    {
        if (!data.TryGetPropertyValue(field, out var value)) return "missing";
        var text = value?.ToJsonString() ?? "null";
        return text.Length <= 80 ? text : text[..80] + "…";
    }

    // ---------------------------------------------------------------- JSON, whatever way it is written

    /// <summary>
    /// The same for two JSON documents that mean the same thing: PostgreSQL's jsonb reorders fields and rewrites
    /// numbers, so the text it gives back is not the text it was given.
    /// </summary>
    private static UInt128? Hash(string? json)
    {
        if (json is null) return null;
        var sb = new StringBuilder();
        using var doc = JsonDocument.Parse(json);
        Canonical(doc.RootElement, sb);
        return System.Buffers.Binary.BinaryPrimitives.ReadUInt128LittleEndian(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    private static void Canonical(JsonElement e, StringBuilder sb)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                foreach (var p in e.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    sb.Append(p.Name.Length).Append(':').Append(p.Name);
                    Canonical(p.Value, sb);
                }

                sb.Append('}');
                break;

            case JsonValueKind.Array:
                sb.Append('[');
                foreach (var item in e.EnumerateArray()) Canonical(item, sb);
                sb.Append(']');
                break;

            case JsonValueKind.String:
                var s = e.GetString()!;
                sb.Append('"').Append(s.Length).Append(':').Append(s);
                break;

            case JsonValueKind.Number:
                sb.Append('#').Append(Number(e.GetRawText())).Append(';');
                break;

            default:
                sb.Append(e.ValueKind).Append(';');
                break;
        }
    }

    /// <summary>A number as its digits and a power of ten, so 1.50, 1.5 and 15e-1 are one number, exactly.</summary>
    private static string Number(string raw)
    {
        var negative = raw[0] == '-';
        var text = negative ? raw[1..] : raw;
        var exponent = 0L;
        if (text.IndexOfAny(['e', 'E']) is var at and >= 0)
        {
            exponent = long.Parse(text[(at + 1)..], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
            text = text[..at];
        }

        if (text.IndexOf('.') is var dot and >= 0)
        {
            exponent -= text.Length - dot - 1;
            text = text.Remove(dot, 1);
        }

        text = text.TrimStart('0');
        var digits = text.TrimEnd('0');
        if (digits.Length == 0) return "0";
        return $"{(negative ? "-" : "")}{digits}e{exponent + text.Length - digits.Length}";
    }
}
