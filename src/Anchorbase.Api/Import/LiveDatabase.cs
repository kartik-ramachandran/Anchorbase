using System.Data.Common;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using MySqlConnector;
using Npgsql;

namespace Anchorbase.Api.Import;

/// <summary>
/// Reads tables, columns, primary keys and rows from a running database: PostgreSQL, SQL Server, MySQL/MariaDB or
/// SQLite. Read-only: it runs only catalogue queries and SELECTs. The connection string is used once and never stored.
/// </summary>
public static class LiveDatabase
{
    public static readonly string[] Engines = ["postgresql", "sqlserver", "mysql", "sqlite"];

    public static async Task<List<SourceTable>> ReadAsync(
        string engine, string connectionString, string? schema, int rowLimit, AnchorOptions options, CancellationToken ct)
    {
        engine = engine?.Trim().ToLowerInvariant() ?? "";
        if (!Engines.Contains(engine)) throw new ApiError(422, "invalid", $"Engine must be one of: {string.Join(", ", Engines)}.");
        if (string.IsNullOrWhiteSpace(connectionString)) throw new ApiError(422, "invalid", "A connection string is needed.");

        await using var conn = await OpenAsync(engine, connectionString, options, ct);
        schema = string.IsNullOrWhiteSpace(schema) ? null : schema.Trim();

        var tables = await ListTablesAsync(conn, engine, schema, ct);
        if (tables.Count > 200) throw new ApiError(422, "too_many_tables", $"That has {tables.Count} tables; import at most 200 at a time (pick a schema).");

        var result = new List<SourceTable>();
        foreach (var (tableSchema, name) in tables)
        {
            var table = new SourceTable(name);
            await ReadColumnsAsync(conn, engine, tableSchema, table, ct);
            await ReadRowsAsync(conn, engine, tableSchema, table, rowLimit, ct);
            result.Add(table);
        }

        return result;
    }

    private static async Task<DbConnection> OpenAsync(string engine, string cs, AnchorOptions options, CancellationToken ct)
    {
        DbConnection conn;
        string? host;
        try
        {
            switch (engine)
            {
                case "postgresql":
                    var pg = new NpgsqlConnectionStringBuilder(cs) { Timeout = 15, CommandTimeout = 120 };
                    host = pg.Host;
                    conn = new NpgsqlConnection(pg.ConnectionString);
                    break;
                case "sqlserver":
                    var ss = new SqlConnectionStringBuilder(cs) { ConnectTimeout = 15, ApplicationIntent = ApplicationIntent.ReadOnly };
                    host = ss.DataSource.Replace("tcp:", "", StringComparison.OrdinalIgnoreCase).Split(',', '\\')[0];
                    conn = new SqlConnection(ss.ConnectionString);
                    break;
                case "mysql":
                    var my = new MySqlConnectionStringBuilder(cs) { ConnectionTimeout = 15 };
                    host = my.Server.Split(',')[0];
                    conn = new MySqlConnection(my.ConnectionString);
                    break;
                default:
                    // A SQLite "connection" is a file on this server's disk: only where the deployment allows local targets.
                    if (!options.AllowPrivateNetworkTargets)
                        throw new ApiError(422, "invalid", "This deployment does not read SQLite files from its own disk. Export it as a .sql script instead.");
                    var lite = new SqliteConnectionStringBuilder(cs) { Mode = SqliteOpenMode.ReadOnly };
                    if (!File.Exists(lite.DataSource)) throw new ApiError(422, "invalid", "No SQLite file at that path.");
                    host = null;
                    conn = new SqliteConnection(lite.ConnectionString);
                    break;
            }
        }
        catch (ArgumentException e)
        {
            throw new ApiError(422, "invalid", $"That connection string could not be read: {e.Message}");
        }

        if (host is not null && !options.AllowPrivateNetworkTargets)
            await NetworkGuard.CheckAsync($"https://{host}/", options, ct);

        try
        {
            await conn.OpenAsync(ct);
        }
        catch (Exception e) when (e is DbException or InvalidOperationException or TimeoutException or System.Net.Sockets.SocketException)
        {
            await conn.DisposeAsync();
            throw new ApiError(422, "cannot_connect", $"Could not connect: {e.Message}");
        }

        return conn;
    }

    private static async Task<List<(string? Schema, string Name)>> ListTablesAsync(DbConnection conn, string engine, string? schema, CancellationToken ct)
    {
        var sql = engine switch
        {
            "postgresql" => "SELECT table_schema, table_name FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND table_schema = @schema ORDER BY table_name",
            "sqlserver" => "SELECT TABLE_SCHEMA, TABLE_NAME FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_TYPE = 'BASE TABLE' AND TABLE_SCHEMA = @schema ORDER BY TABLE_NAME",
            "mysql" => "SELECT table_schema, table_name FROM information_schema.tables WHERE table_type = 'BASE TABLE' AND table_schema = COALESCE(@schema, DATABASE()) ORDER BY table_name",
            _ => "SELECT NULL, name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name",
        };
        var defaultSchema = engine switch { "postgresql" => "public", "sqlserver" => "dbo", _ => null };
        var list = new List<(string?, string)>();
        await using var cmd = Command(conn, sql, ("@schema", schema ?? defaultSchema));
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
            list.Add((reader.IsDBNull(0) ? null : reader.GetString(0), reader.GetString(1)));
        return list;
    }

    private static async Task ReadColumnsAsync(DbConnection conn, string engine, string? schema, SourceTable table, CancellationToken ct)
    {
        if (engine == "sqlite")
        {
            await using var cmd = Command(conn, $"PRAGMA table_info({Quote(engine, table.Name)})");
            await using var r = await cmd.ExecuteReaderAsync(ct);
            var pk = new SortedDictionary<long, string>();
            while (await r.ReadAsync(ct))
            {
                var name = r.GetString(1);
                table.Columns.Add(new SourceColumn(name, r.IsDBNull(2) ? "" : r.GetString(2), r.GetInt64(3) == 0));
                if (r.GetInt64(5) > 0) pk[r.GetInt64(5)] = name;
            }

            table.PrimaryKey.AddRange(pk.Values);
            await r.DisposeAsync();

            // PRAGMA foreign_key_list: id, seq, table, from, to, …
            await using var fk = Command(conn, $"PRAGMA foreign_key_list({Quote(engine, table.Name)})");
            await using var fr = await fk.ExecuteReaderAsync(ct);
            var lite = new List<(long Id, string Target, string From)>();
            while (await fr.ReadAsync(ct)) lite.Add((fr.GetInt64(0), fr.GetString(2), fr.GetString(3)));
            foreach (var g in lite.GroupBy(x => x.Id))
            {
                if (g.Count() == 1 && table.Column(g.First().From) is { } col) col.References = g.First().Target;
            }

            return;
        }

        var columnsSql = engine == "postgresql"
            // udt_name gives enum type names and array element types; data_type says USER-DEFINED / ARRAY for those.
            ? "SELECT column_name, CASE WHEN data_type IN ('USER-DEFINED','ARRAY') THEN udt_name ELSE data_type END, is_nullable FROM information_schema.columns WHERE table_schema = @schema AND table_name = @table ORDER BY ordinal_position"
            : engine == "mysql"
                ? "SELECT column_name, column_type, is_nullable FROM information_schema.columns WHERE table_schema = @schema AND table_name = @table ORDER BY ordinal_position"
                : "SELECT COLUMN_NAME, DATA_TYPE, IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_SCHEMA = @schema AND TABLE_NAME = @table ORDER BY ORDINAL_POSITION";
        await using (var cmd = Command(conn, columnsSql, ("@schema", schema), ("@table", table.Name)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct))
            {
                var type = r.GetValue(1)?.ToString() ?? "";
                if (engine == "postgresql" && type.StartsWith('_')) type = type[1..] + "[]";
                var col = new SourceColumn(r.GetString(0), type, string.Equals(r.GetValue(2)?.ToString(), "YES", StringComparison.OrdinalIgnoreCase));
                if (engine == "mysql" && type.StartsWith("enum(", StringComparison.OrdinalIgnoreCase))
                {
                    col.Values = type[5..^1].Split(',').Select(v => v.Trim().Trim('\'').Replace("''", "'")).ToList();
                    col.Type = "varchar";
                }

                table.Columns.Add(col);
            }
        }

        if (engine == "postgresql")
        {
            // Enum types: their labels become allowed values.
            foreach (var col in table.Columns.Where(c => !c.Type.Contains(' ') && TypeMap.FromSql(c.Type) == "string" && c.Type is not ("text" or "uuid")))
            {
                await using var cmd = Command(conn,
                    "SELECT e.enumlabel FROM pg_enum e JOIN pg_type t ON t.oid = e.enumtypid WHERE t.typname = @type ORDER BY e.enumsortorder",
                    ("@type", col.Type));
                await using var r = await cmd.ExecuteReaderAsync(ct);
                var values = new List<string>();
                while (await r.ReadAsync(ct)) values.Add(r.GetString(0));
                if (values.Count > 0) col.Values = values;
            }
        }

        var pkSql = engine == "sqlserver"
            ? "SELECT k.COLUMN_NAME FROM INFORMATION_SCHEMA.TABLE_CONSTRAINTS c JOIN INFORMATION_SCHEMA.KEY_COLUMN_USAGE k ON k.CONSTRAINT_NAME = c.CONSTRAINT_NAME AND k.TABLE_SCHEMA = c.TABLE_SCHEMA AND k.TABLE_NAME = c.TABLE_NAME WHERE c.CONSTRAINT_TYPE = 'PRIMARY KEY' AND c.TABLE_SCHEMA = @schema AND c.TABLE_NAME = @table ORDER BY k.ORDINAL_POSITION"
            : "SELECT k.column_name FROM information_schema.table_constraints c JOIN information_schema.key_column_usage k ON k.constraint_name = c.constraint_name AND k.table_schema = c.table_schema AND k.table_name = c.table_name WHERE c.constraint_type = 'PRIMARY KEY' AND c.table_schema = @schema AND c.table_name = @table ORDER BY k.ordinal_position";
        await using (var cmd = Command(conn, pkSql, ("@schema", schema), ("@table", table.Name)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct)) table.PrimaryKey.Add(r.GetString(0));
        }

        // Foreign keys: column → referenced table. Single-column keys become references; others stay plain values.
        var fkSql = engine switch
        {
            "mysql" => "SELECT k.constraint_name, k.column_name, k.referenced_table_name FROM information_schema.key_column_usage k WHERE k.table_schema = @schema AND k.table_name = @table AND k.referenced_table_name IS NOT NULL",
            "sqlserver" => "SELECT fk.name, c.name, t.name FROM sys.foreign_key_columns fc JOIN sys.foreign_keys fk ON fk.object_id = fc.constraint_object_id JOIN sys.columns c ON c.object_id = fc.parent_object_id AND c.column_id = fc.parent_column_id JOIN sys.tables t ON t.object_id = fc.referenced_object_id JOIN sys.tables p ON p.object_id = fc.parent_object_id JOIN sys.schemas s ON s.schema_id = p.schema_id WHERE s.name = @schema AND p.name = @table",
            _ => "SELECT tc.constraint_name, kcu.column_name, ccu.table_name FROM information_schema.table_constraints tc JOIN information_schema.key_column_usage kcu ON kcu.constraint_name = tc.constraint_name AND kcu.table_schema = tc.table_schema JOIN information_schema.constraint_column_usage ccu ON ccu.constraint_name = tc.constraint_name AND ccu.table_schema = tc.table_schema WHERE tc.constraint_type = 'FOREIGN KEY' AND tc.table_schema = @schema AND tc.table_name = @table",
        };
        var keys = new List<(string Constraint, string Column, string Target)>();
        await using (var cmd = Command(conn, fkSql, ("@schema", schema), ("@table", table.Name)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
        {
            while (await r.ReadAsync(ct)) keys.Add((r.GetString(0), r.GetString(1), r.GetString(2)));
        }

        foreach (var group in keys.GroupBy(k => k.Constraint))
        {
            if (group.Count() == 1 && table.Column(group.First().Column) is { } col) col.References = group.First().Target;
            else table.Warnings.Add("foreign keys");
        }
    }

    private static async Task ReadRowsAsync(DbConnection conn, string engine, string? schema, SourceTable table, int rowLimit, CancellationToken ct)
    {
        var name = schema is null ? Quote(engine, table.Name) : $"{Quote(engine, schema)}.{Quote(engine, table.Name)}";
        await using (var count = Command(conn, $"SELECT COUNT(*) FROM {name}"))
            table.TotalRows = Convert.ToInt64(await count.ExecuteScalarAsync(ct));

        var columns = string.Join(", ", table.Columns.Select(c => Quote(engine, c.Name)));
        var sql = engine == "sqlserver"
            ? $"SELECT TOP ({rowLimit}) {columns} FROM {name}"
            : $"SELECT {columns} FROM {name} LIMIT {rowLimit}";
        await using var cmd = Command(conn, sql);
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var row = new object?[table.Columns.Count];
            for (var i = 0; i < row.Length; i++)
            {
                try { row[i] = r.IsDBNull(i) ? null : r.GetValue(i); }
                catch (Exception e) when (e is InvalidCastException or OverflowException or NotSupportedException) { row[i] = r.GetString(i); }
            }

            table.Rows.Add(row);
        }
    }

    private static string Quote(string engine, string name) => engine switch
    {
        "sqlserver" => $"[{name.Replace("]", "]]", StringComparison.Ordinal)}]",
        "mysql" => $"`{name.Replace("`", "``", StringComparison.Ordinal)}`",
        _ => $"\"{name.Replace("\"", "\"\"", StringComparison.Ordinal)}\"",
    };

    private static DbCommand Command(DbConnection conn, string sql, params (string Name, object? Value)[] args)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 120;
        foreach (var (n, v) in args)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = n;
            p.Value = v ?? DBNull.Value;
            cmd.Parameters.Add(p);
        }

        return cmd;
    }
}
