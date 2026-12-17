using System.Data.Common;
using System.Text.Json;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Anchorbase.Api.Data;

/// <summary>
/// On PostgreSQL, rows and audit entries are partitioned by project: every project has its own physical tables
/// (Records_&lt;project&gt;, AuditEntries_&lt;project&gt;) with their own indexes. A write touches only its project's
/// tables, so one project's millions of rows never slow another's writes, and dropping a project drops two tables.
/// The code still reads and writes "Records" and "AuditEntries"; PostgreSQL routes each statement to the project's
/// partition. SQLite (development) keeps single tables.
/// </summary>
public static class Partitions
{
    /// <summary>Projects with more rows than this stay in the table they were in when partitioning began.</summary>
    public const long MoveLimit = 200_000;

    public const string LegacyRows = "Records_legacy", LegacyAudit = "AuditEntries_legacy";

    private static string Clean(string projectId)
    {
        var s = new string(projectId.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_').ToArray());
        return s.Length <= 48 ? s : s[..36] + "_" + Keys.Hash(projectId)[..10];
    }

    public static string RowsTable(string projectId) => "Records_" + Clean(projectId);

    public static string AuditTable(string projectId) => "AuditEntries_" + Clean(projectId);

    private static string Lit(string v) => "'" + v.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>A project's own partition: made as a plain table, then attached (which does not block other projects' writes).</summary>
    private static string CreateSql(string parent, string table, string projectId) =>
        $"""
        DO $$ BEGIN
          IF NOT EXISTS (SELECT 1 FROM pg_class WHERE relname = {Lit(table)} AND relnamespace = 'public'::regnamespace) THEN
            EXECUTE 'CREATE TABLE "{table}" (LIKE "{parent}" INCLUDING DEFAULTS)';
          END IF;
          IF NOT EXISTS (SELECT 1 FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid WHERE c.relname = {Lit(table)}) THEN
            EXECUTE 'ALTER TABLE "{parent}" ATTACH PARTITION "{table}" FOR VALUES IN (' || quote_literal({Lit(projectId)}) || ')';
          END IF;
        END $$;
        """;

    public static async Task<bool> PartitionedAsync(DbConnection conn, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT relkind::text FROM pg_class WHERE relname = 'Records' AND relnamespace = 'public'::regnamespace";
        return await cmd.ExecuteScalarAsync(ct) as string == "p";
    }

    /// <summary>Makes the project's partitions if they do not exist yet. Does nothing on SQLite or before partitioning.</summary>
    public static async Task EnsureAsync(AnchorDb db, string projectId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        await using var conn = new NpgsqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        if (!await PartitionedAsync(conn, ct)) return;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await using var cmd = new NpgsqlCommand(CreateSql("Records", RowsTable(projectId), projectId) + CreateSql("AuditEntries", AuditTable(projectId), projectId), conn);
                await cmd.ExecuteNonQueryAsync(ct);
                return;
            }
            catch (PostgresException e) when (attempt < 3 && e.SqlState is "42P07" or "42P17" or "40P01")
            {
                await Task.Delay(50 * attempt, ct); // Another server made it at the same moment.
            }
        }
    }

    /// <summary>On start: every project held here has its partitions.</summary>
    public static async Task EnsureAllAsync(AnchorDb db, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        var ids = await db.Projects.AsNoTracking().Where(p => p.MovedAt == null).Select(p => p.Id).ToListAsync(ct);
        await using var conn = new NpgsqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        if (!await PartitionedAsync(conn, ct)) return;
        var have = new HashSet<string>(StringComparer.Ordinal);
        await using (var cmd = new NpgsqlCommand("SELECT c.relname FROM pg_inherits i JOIN pg_class c ON c.oid = i.inhrelid JOIN pg_class p ON p.oid = i.inhparent WHERE p.relname IN ('Records', 'AuditEntries')", conn))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) have.Add(r.GetString(0));
        var legacy = await LegacyProjectsAsync(conn, ct);
        foreach (var id in ids.Where(id => !legacy.Contains(id) && (!have.Contains(RowsTable(id)) || !have.Contains(AuditTable(id)))))
            await EnsureAsync(db, id, ct);
    }

    /// <summary>Projects still kept in the legacy partition (their rows were too many to move when partitioning began).</summary>
    private static async Task<HashSet<string>> LegacyProjectsAsync(NpgsqlConnection conn, CancellationToken ct)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        await using var cmd = new NpgsqlCommand(
            $"SELECT pg_get_expr(c.relpartbound, c.oid) FROM pg_class c WHERE c.relname IN ('{LegacyRows}', '{LegacyAudit}') AND c.relispartition", conn);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(r.GetString(0), "'((?:[^']|'')*)'"))
                result.Add(m.Groups[1].Value.Replace("''", "'", StringComparison.Ordinal));
        return result;
    }

    /// <summary>The physical table that holds a project's rows: its own partition, the legacy partition, or the single table.</summary>
    public static async Task<string> RowsTableAsync(AnchorDb db, string projectId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return "Records";
        await using var conn = new NpgsqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        foreach (var candidate in new[] { RowsTable(projectId), LegacyRows })
        {
            await using var cmd = new NpgsqlCommand("SELECT 1 FROM pg_class WHERE relname = @n AND relnamespace = 'public'::regnamespace AND relispartition", conn);
            cmd.Parameters.AddWithValue("n", candidate);
            if (await cmd.ExecuteScalarAsync(ct) is not null) return candidate;
        }

        return "Records";
    }

    /// <summary>Detaches and drops a project's own partitions (after its rows are gone). The legacy partition is never dropped.</summary>
    public static async Task DropAsync(AnchorDb db, string projectId, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        await using var conn = new NpgsqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        foreach (var (parent, table) in new[] { ("Records", RowsTable(projectId)), ("AuditEntries", AuditTable(projectId)) })
        {
            await using var check = new NpgsqlCommand("SELECT 1 FROM pg_class WHERE relname = @n AND relnamespace = 'public'::regnamespace", conn);
            check.Parameters.AddWithValue("n", table);
            if (await check.ExecuteScalarAsync(ct) is null) continue;
            // CONCURRENTLY: other projects keep reading and writing while it goes.
            await using (var detach = new NpgsqlCommand($"ALTER TABLE \"{parent}\" DETACH PARTITION \"{table}\" CONCURRENTLY", conn)) await detach.ExecuteNonQueryAsync(ct);
            await using (var drop = new NpgsqlCommand($"DROP TABLE IF EXISTS \"{table}\"", conn)) await drop.ExecuteNonQueryAsync(ct);
        }
    }

    // ---------------------------------------------------------------- The one-time migration

    /// <summary>
    /// Turns the single rows and audit tables into tables partitioned by project. Projects up to <see cref="MoveLimit"/>
    /// rows move into partitions of their own (with their field indexes); bigger ones stay in the table they were in,
    /// which becomes the legacy partition for just those projects, so no huge copy runs at start. One transaction.
    /// </summary>
    public static void Migrate(DbConnection conn, long moveLimit = MoveLimit)
    {
        using var tx = conn.BeginTransaction();
        void Exec(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.CommandTimeout = 0;
            cmd.ExecuteNonQuery();
        }

        List<(string, long)> Counts(string sql)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = sql;
            cmd.CommandTimeout = 0;
            using var r = cmd.ExecuteReader();
            var list = new List<(string, long)>();
            while (r.Read()) list.Add((r.GetString(0), r.GetInt64(1)));
            return list;
        }

        string? Kind(string table)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT relkind::text FROM pg_class WHERE relname = {Lit(table)} AND relnamespace = 'public'::regnamespace";
            return cmd.ExecuteScalar() as string;
        }

        if (Kind("Records") != "r" || Kind("AuditEntries") != "r")
        {
            tx.Rollback();
            return;
        }

        var projects = Counts("""SELECT "Id", 0::bigint FROM "Projects" WHERE "MovedAt" IS NULL""").Select(p => p.Item1).ToList();
        var indexes = Counts("""SELECT "ProjectId" || chr(31) || "Name" || chr(31) || "FieldsJson" || chr(31) || COALESCE("IndexesJson", '[]'), 0::bigint FROM "Collections" """)
            .Select(x => x.Item1.Split('\u001f')).ToList();

        foreach (var (parent, legacy, pk, pkCols, others) in new[]
                 {
                     ("Records", LegacyRows, "PK_Records", "\"ProjectId\", \"Collection\", \"Id\"",
                         new[] { ("IX_Records_ProjectId_Seq", "\"ProjectId\", \"Seq\"") }),
                     ("AuditEntries", LegacyAudit, "PK_AuditEntries", "\"ProjectId\", \"Seq\"",
                         new[] { ("IX_AuditEntries_ProjectId_Collection_RecordId", "\"ProjectId\", \"Collection\", \"RecordId\"") }),
                 })
        {
            var counts = Counts($"""SELECT "ProjectId", count(*) FROM "{parent}" GROUP BY 1""").ToDictionary(x => x.Item1, x => x.Item2);
            var keep = counts.Where(c => c.Value > moveLimit).Select(c => c.Key).ToList();
            var move = projects.Concat(counts.Keys).Distinct().Where(id => !keep.Contains(id)).ToList();

            Exec($"""ALTER TABLE "{parent}" RENAME TO "{legacy}" """);
            Exec($"""ALTER INDEX "{pk}" RENAME TO "{pk}_legacy" """);
            foreach (var (name, _) in others) Exec($"""ALTER INDEX IF EXISTS "{name}" RENAME TO "{name}_legacy" """);
            Exec($"""CREATE TABLE "{parent}" (LIKE "{legacy}" INCLUDING DEFAULTS) PARTITION BY LIST ("ProjectId")""");
            Exec($"""ALTER TABLE "{parent}" ADD CONSTRAINT "{pk}" PRIMARY KEY ({pkCols})""");
            foreach (var (name, cols) in others) Exec($"""CREATE INDEX "{name}" ON "{parent}" ({cols})""");

            foreach (var id in move)
            {
                var table = parent == "Records" ? RowsTable(id) : AuditTable(id);
                Exec(CreateSql(parent, table, id));
                if (counts.GetValueOrDefault(id) > 0)
                    Exec($"""INSERT INTO "{table}" SELECT * FROM "{legacy}" WHERE "ProjectId" = {Lit(id)}""");

                // A moved project's field indexes go with its rows.
                if (parent != "Records") continue;
                foreach (var parts in indexes.Where(x => x[0] == id))
                {
                    var vectors = JsonSerializer.Deserialize<List<FieldDef>>(parts[2], Json.Web)!.Where(f => f.Type == "vector").Select(f => f.Name).ToHashSet();
                    foreach (var index in JsonSerializer.Deserialize<List<Services.IndexDef>>(parts[3], Json.Web)!.Where(i => !i.Fields.Any(vectors.Contains)))
                    {
                        Exec($"""DROP INDEX IF EXISTS "{index.Name}" """);
                        Exec(Services.AdminService.FieldIndexSql(table, id, parts[1], index.Name, index.Fields, concurrently: false));
                    }
                }
            }

            if (keep.Count == 0)
            {
                Exec($"""DROP TABLE "{legacy}" """);
            }
            else
            {
                Exec($"""DELETE FROM "{legacy}" WHERE NOT ("ProjectId" = ANY(ARRAY[{string.Join(", ", keep.Select(Lit))}]))""");
                Exec($"""ALTER TABLE "{parent}" ATTACH PARTITION "{legacy}" FOR VALUES IN ({string.Join(", ", keep.Select(Lit))})""");
            }
        }

        tx.Commit();
    }
}
