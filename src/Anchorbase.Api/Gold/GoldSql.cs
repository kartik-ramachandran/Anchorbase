using System.Data.Common;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Anchorbase.Api.Gold;

/// <summary>
/// Gold's heavy lifting on PostgreSQL: grouping millions of rows happens in the database, and only the groups come
/// back. Used for a gold table's first build (from the rows as they stand), for working out a min or max again when it
/// leaves its group, and for checking a table against the audit chain. SQLite (development) does the same in memory.
/// </summary>
public sealed partial class GoldService
{
    /// <summary>The live rows of a table, as JSONB.</summary>
    private const string LiveRowsSql =
        """SELECT "DataJson" FROM "Records" WHERE "ProjectId" = @r0 AND "Collection" = @r1 AND NOT "Deleted" """;

    /// <summary>Each row's last state in the audit chain up to a sequence number: the table rebuilt from the chain alone.</summary>
    private const string ChainRowsSql =
        """
        SELECT d FROM (
          SELECT DISTINCT ON ("RecordId") CAST("AfterJson" AS jsonb) AS d
          FROM "AuditEntries"
          WHERE "ProjectId" = @r0 AND "Collection" = @r1 AND "Seq" <= @r2 AND "Action" LIKE 'record.%'
          ORDER BY "RecordId", "Seq" DESC) AS states
        WHERE d IS NOT NULL
        """;

    private static string Lit(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>
    /// Groups the rows a query returns (one JSONB column) by the definition, in PostgreSQL. With <paramref name="only"/>,
    /// just those groups. Buckets are grouped by their raw value and cut to day, month or year here, with the same rule
    /// as incremental updates use.
    /// </summary>
    private static async Task<Dictionary<string, (JsonObject Key, Totals Totals)>> AggregateSqlAsync(
        AnchorDb db, GoldDefinition d, string rowsSql, object[] rowsArgs, CancellationToken ct, IReadOnlyCollection<JsonObject>? only = null)
    {
        var groupBy = d.GroupBy ?? [];
        var select = new List<string>();
        for (var i = 0; i < groupBy.Count; i++) select.Add($"NULLIF(src.d -> {Lit(groupBy[i])}, 'null'::jsonb)::text AS k{i}");
        if (d.Bucket is { } bucket) select.Add($"src.d ->> {Lit(bucket.Field)} AS b");
        select.Add("count(*) AS n");
        var measures = d.Measures.Select((m, j) => (m, j)).Where(x => x.m.Field is not null).ToList();
        foreach (var (m, j) in measures)
        {
            var f = Lit(m.Field!);
            var number = $"CASE WHEN jsonb_typeof(src.d -> {f}) = 'number' THEN (src.d ->> {f})::numeric END";
            var text = $"CASE WHEN jsonb_typeof(src.d -> {f}) = 'string' THEN src.d ->> {f} END";
            select.Add($"count(NULLIF(src.d -> {f}, 'null'::jsonb)) AS c{j}");
            select.Add($"sum({number}) AS s{j}");
            select.Add($"min({number}) AS mn{j}, max({number}) AS mx{j}");
            select.Add($"min({text} COLLATE \"C\") AS tmn{j}, max({text} COLLATE \"C\") AS tmx{j}");
        }

        var where = new List<string>();
        var args = new List<(string Name, object? Value)>();
        for (var i = 0; i < rowsArgs.Length; i++) args.Add(($"r{i}", rowsArgs[i]));
        foreach (var (field, wanted) in d.Where ?? [])
        {
            if (wanted is null) where.Add($"(src.d -> {Lit(field)} IS NULL OR src.d -> {Lit(field)} = 'null'::jsonb)");
            else
            {
                args.Add(($"w{args.Count}", wanted.ToJsonString()));
                where.Add($"src.d -> {Lit(field)} = CAST(@{args[^1].Name} AS jsonb)");
            }
        }

        if (only is { Count: > 0 } && groupBy.Count > 0)
        {
            var any = new List<string>();
            foreach (var key in only)
            {
                var all = new List<string>();
                foreach (var g in groupBy)
                {
                    args.Add(($"x{args.Count}", key[g]?.ToJsonString()));
                    all.Add($"NULLIF(src.d -> {Lit(g)}, 'null'::jsonb) IS NOT DISTINCT FROM CAST(@{args[^1].Name} AS jsonb)");
                }

                any.Add("(" + string.Join(" AND ", all) + ")");
            }

            where.Add("(" + string.Join(" OR ", any) + ")");
        }

        var keyColumns = groupBy.Count + (d.Bucket is null ? 0 : 1);
        var sql = new StringBuilder("SELECT ").AppendJoin(", ", select).Append(" FROM (").Append(rowsSql).Append(") AS src(d)");
        if (where.Count > 0) sql.Append(" WHERE ").AppendJoin(" AND ", where);
        if (keyColumns > 0) sql.Append(" GROUP BY ").AppendJoin(", ", Enumerable.Range(1, keyColumns));

        var conn = db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql.ToString();
        cmd.CommandTimeout = 0; // Millions of rows: as long as it takes.
        cmd.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        foreach (var (name, value) in args)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = name;
            p.Value = value ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        var groups = new Dictionary<string, (JsonObject Key, Totals Totals)>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            string? Text(string column) => reader[column] is string s ? s : null;
            decimal? Dec(string column) => reader[column] is decimal v ? v : null;

            var key = new JsonObject();
            for (var i = 0; i < groupBy.Count; i++) key[groupBy[i]] = Text($"k{i}") is { } json ? JsonNode.Parse(json) : null;
            if (d.Bucket is { } b) key[BucketColumn(b)] = Text("b") is { } raw ? Cut(raw, b.Grain) : null;

            var t = new Totals { N = Convert.ToInt64(reader["n"], System.Globalization.CultureInfo.InvariantCulture) };
            foreach (var m in d.Measures) t.M[m.Name] = new MeasureTotals();
            foreach (var (m, j) in measures)
            {
                var mt = t.M[m.Name];
                mt.C = Convert.ToInt64(reader[$"c{j}"], System.Globalization.CultureInfo.InvariantCulture);
                mt.S = Dec($"s{j}") ?? 0;
                mt.Min = Dec($"mn{j}") is { } mn ? JsonValue.Create(mn) : Text($"tmn{j}") is { } tmn ? JsonValue.Create(tmn) : null;
                mt.Max = Dec($"mx{j}") is { } mx ? JsonValue.Create(mx) : Text($"tmx{j}") is { } tmx ? JsonValue.Create(tmx) : null;
            }

            // Buckets cut to the same day, month or year meet here.
            var hash = KeyHash(key);
            groups[hash] = groups.TryGetValue(hash, out var existing) ? (existing.Key, Merge(existing.Totals, t)) : (key, t);
        }

        return groups;
    }

    private static Totals Merge(Totals a, Totals b)
    {
        a.N += b.N;
        foreach (var (name, mb) in b.M)
        {
            if (!a.M.TryGetValue(name, out var ma)) { a.M[name] = mb; continue; }
            ma.C += mb.C;
            ma.S += mb.S;
            if (mb.Min is not null && (ma.Min is null || Compare(mb.Min, ma.Min) < 0)) ma.Min = mb.Min;
            if (mb.Max is not null && (ma.Max is null || Compare(mb.Max, ma.Max) > 0)) ma.Max = mb.Max;
        }

        return a;
    }

    // ---------------------------------------------------------------- Joins

    /// <summary>
    /// A joined row's fields under the join's name ('customer.region'), and its id as 'customer.id', to merge into the
    /// source row: SQL over the source row src0.d and the joined row's JSONB <paramref name="j"/>.
    /// </summary>
    private static string JoinedFields(GoldJoin join, string j) =>
        $"COALESCE((SELECT jsonb_object_agg({Lit(join.Field + ".")} || e.key, e.value) FROM jsonb_each({j}) AS e), '{{}}'::jsonb)"
        + $" || jsonb_build_object({Lit(join.Field + ".id")}, CASE WHEN {j} IS NULL THEN NULL ELSE src0.d ->> {Lit(join.Field)} END)";

    /// <summary>The live rows of the source with each joined table's row merged in, as JSONB.</summary>
    private static string LiveJoinedSql(GoldDefinition d)
    {
        var sql = new StringBuilder("SELECT src0.d");
        for (var i = 0; i < d.Joins!.Count; i++) sql.Append(" || ").Append(JoinedFields(d.Joins[i], $"j{i}.\"DataJson\""));
        sql.Append(" FROM (SELECT \"DataJson\" AS d FROM \"Records\" WHERE \"ProjectId\" = @r0 AND \"Collection\" = @r1 AND NOT \"Deleted\") AS src0");
        for (var i = 0; i < d.Joins.Count; i++)
            sql.Append($" LEFT JOIN \"Records\" AS j{i} ON j{i}.\"ProjectId\" = @r0 AND j{i}.\"Collection\" = {Lit(d.Joins[i].Table)} AND NOT j{i}.\"Deleted\" AND j{i}.\"Id\" = src0.d ->> {Lit(d.Joins[i].Field)}");
        return sql.ToString();
    }

    /// <summary>The same from the audit chain alone, up to a sequence number: each table's rows as they then stood.</summary>
    private static string ChainJoinedSql(GoldDefinition d)
    {
        var tables = string.Join(", ", d.Joins!.Select(j => Lit(j.Table)).Append(Lit(d.Source)).Distinct());
        var sql = new StringBuilder(
            "WITH st AS (SELECT DISTINCT ON (\"Collection\", \"RecordId\") \"Collection\" AS c, \"RecordId\" AS id, CAST(\"AfterJson\" AS jsonb) AS d " +
            $"FROM \"AuditEntries\" WHERE \"ProjectId\" = @r0 AND \"Collection\" IN ({tables}) AND \"Seq\" <= @r2 AND \"Action\" LIKE 'record.%' " +
            "ORDER BY \"Collection\", \"RecordId\", \"Seq\" DESC) SELECT src0.d");
        for (var i = 0; i < d.Joins!.Count; i++) sql.Append(" || ").Append(JoinedFields(d.Joins[i], $"j{i}.d"));
        sql.Append(" FROM st AS src0");
        for (var i = 0; i < d.Joins.Count; i++)
            sql.Append($" LEFT JOIN st AS j{i} ON j{i}.c = {Lit(d.Joins[i].Table)} AND j{i}.d IS NOT NULL AND j{i}.id = src0.d ->> {Lit(d.Joins[i].Field)}");
        sql.Append(" WHERE src0.c = @r1 AND src0.d IS NOT NULL");
        return sql.ToString();
    }

    /// <summary>Source rows with their joined rows merged in, in memory (SQLite).</summary>
    private static IEnumerable<JsonObject> Joined(GoldDefinition d, IEnumerable<JsonObject> rows, IReadOnlyDictionary<string, Dictionary<string, JsonObject>> tables)
    {
        foreach (var row in rows)
        {
            if (d.Joins is not { Count: > 0 })
            {
                yield return row;
                continue;
            }

            var merged = (JsonObject)row.DeepClone();
            foreach (var j in d.Joins)
            {
                var id = row[j.Field] is JsonValue v && v.TryGetValue<string>(out var s) ? s : row[j.Field]?.ToJsonString();
                if (id is null || !tables[j.Table].TryGetValue(id, out var other)) continue;
                foreach (var (k, value) in other) merged[$"{j.Field}.{k}"] = value?.DeepClone();
                merged[$"{j.Field}.id"] = id;
            }

            yield return merged;
        }
    }

    private static JsonObject RowOf(string json) => JsonNode.Parse(json)!.AsObject();

    // ---------------------------------------------------------------- Groups

    /// <summary>The live rows' groups, worked out wherever the database can do it best.</summary>
    private static async Task<Dictionary<string, (JsonObject Key, Totals Totals)>> LiveGroupsAsync(
        AnchorDb db, string projectId, GoldDefinition d, CancellationToken ct, IReadOnlyCollection<JsonObject>? only = null)
    {
        var joined = d.Joins is { Count: > 0 };
        if (db.Database.IsNpgsql()) return await AggregateSqlAsync(db, d, joined ? LiveJoinedSql(d) : LiveRowsSql, [projectId, d.Source], ct, only);
        var live = await db.Records.AsNoTracking().Where(r => r.ProjectId == projectId && r.Collection == d.Source && !r.Deleted)
            .Select(r => r.DataJson!).ToListAsync(ct);
        if (!joined) return Aggregate(d, live.Select(RowOf));
        var names = d.Joins!.Select(j => j.Table).Distinct().ToList();
        var others = (await db.Records.AsNoTracking().Where(r => r.ProjectId == projectId && names.Contains(r.Collection) && !r.Deleted)
                .Select(r => new { r.Collection, r.Id, r.DataJson }).ToListAsync(ct))
            .GroupBy(r => r.Collection).ToDictionary(g => g.Key, g => g.ToDictionary(r => r.Id, r => RowOf(r.DataJson!)));
        foreach (var n in names) others.TryAdd(n, []);
        return Aggregate(d, Joined(d, live.Select(RowOf), others));
    }

    /// <summary>The groups the audit chain alone gives, up to a sequence number.</summary>
    private static async Task<Dictionary<string, (JsonObject Key, Totals Totals)>> ChainGroupsAsync(
        AnchorDb db, string projectId, GoldDefinition d, long upTo, CancellationToken ct)
    {
        var joined = d.Joins is { Count: > 0 };
        if (db.Database.IsNpgsql()) return await AggregateSqlAsync(db, d, joined ? ChainJoinedSql(d) : ChainRowsSql, [projectId, d.Source, upTo], ct);
        var tables = (d.Joins ?? []).Select(j => j.Table).Append(d.Source).Distinct().ToList();
        var states = tables.ToDictionary(t => t, _ => new Dictionary<string, string?>(StringComparer.Ordinal));
        await foreach (var e in db.AuditEntries.AsNoTracking()
                           .Where(e => e.ProjectId == projectId && tables.Contains(e.Collection!) && e.Seq <= upTo && e.Action.StartsWith("record."))
                           .OrderBy(e => e.Seq).Select(e => new { e.Collection, e.RecordId, e.AfterJson }).AsAsyncEnumerable().WithCancellation(ct))
            states[e.Collection!][e.RecordId!] = e.AfterJson;
        var others = tables.ToDictionary(t => t, t => states[t].Where(kv => kv.Value is not null).ToDictionary(kv => kv.Key, kv => RowOf(kv.Value!)));
        return Aggregate(d, Joined(d, states[d.Source].Values.OfType<string>().Select(RowOf), others));
    }
}
