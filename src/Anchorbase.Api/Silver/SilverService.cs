using System.Data.Common;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Anchorbase.Api.Silver;

/// <summary>
/// The silver layer: every table of a project as a real, typed PostgreSQL table (text, numeric, bigint, boolean, date,
/// timestamptz, jsonb) in a schema of the project's own. Each write updates it in the same transaction as the row and
/// its audit entry, so silver never lags or drifts. Deleted rows leave silver (their history stays in the audit log).
/// A login role that can only read the schema answers the SQL endpoint and can be handed to BI tools.
/// </summary>
public sealed class SilverService(AnchorDb db, ProjectWriter writer, IDataProtectionProvider protection, ILogger<SilverService> log)
{
    private const string Purpose = "Anchorbase.SilverPassword";

    /// <summary>System columns, ahead of the table's own fields. Field names never start with an underscore.</summary>
    public static readonly (string Name, string Type)[] SystemColumns =
    [
        ("_id", "text"), ("_version", "bigint"), ("_seq", "bigint"), ("_updated_at", "timestamptz"), ("_updated_by", "text"),
    ];

    public static string SchemaFor(string projectId) => "silver_" + Clean(projectId.StartsWith("prj_", StringComparison.Ordinal) ? projectId[4..] : projectId);

    /// <summary>
    /// Roles belong to the whole PostgreSQL server, not one database: the name carries the database too, so two
    /// regions (or two installs) on one server never share a role for the same project.
    /// </summary>
    public static string RoleFor(string schema, string database) => $"{schema}_{Keys.Hash(database)[..8]}_r";

    /// <summary>sales.orders becomes sales__orders. Long names keep a hash so two never share a name.</summary>
    public static string TableFor(string collection)
    {
        var name = collection.Replace(".", "__", StringComparison.Ordinal);
        return name.Length <= 63 ? name : name[..50] + "_" + Keys.Hash(collection)[..12];
    }

    private static string Clean(string s) => new(s.ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_').ToArray());

    public static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    /// <summary>
    /// Turns on the pgvector extension if it is not on yet. Needs it installed on the server and allowed (on Azure,
    /// list "vector" in azure.extensions). Without it, vector fields are kept as JSON in silver and searched in memory.
    /// </summary>
    public static async Task<bool> EnsurePgVectorAsync(AnchorDb db, ILogger log)
    {
        if (!db.Database.IsNpgsql()) return false;
        try
        {
            await db.Database.ExecuteSqlRawAsync("CREATE EXTENSION IF NOT EXISTS vector");
            return true;
        }
        catch (PostgresException e)
        {
            log.LogWarning("pgvector is not available ({Message}); vector search runs in memory, and silver keeps vectors as JSON", e.MessageText);
            return false;
        }
    }

    public static string Literal(string value) => "'" + value.Replace("'", "''", StringComparison.Ordinal) + "'";

    /// <summary>A field's silver column type; vectors are pgvector columns of their size.</summary>
    public static string SqlType(FieldDef f) => f.Type != "vector" ? SqlType(f.Type)
        : Vectors.VectorService.PgVectorReady ? $"vector({f.Dimensions ?? 0})" : "jsonb";

    public static string SqlType(string fieldType) => fieldType switch
    {
        "number" => "numeric",
        "integer" => "bigint",
        "boolean" => "boolean",
        "date" => "date",
        "datetime" => "timestamptz",
        "json" => "jsonb",
        _ => "text",
    };

    private static string Qualified(string schema, string collection) => $"{Quote(schema)}.{Quote(TableFor(collection))}";

    public static string CreateTableSql(string schema, CollectionDef def)
    {
        var fields = Json.Read<List<FieldDef>>(def.FieldsJson);
        var columns = SystemColumns.Select(c => $"{Quote(c.Name)} {c.Type}{(c.Name == "_id" ? " PRIMARY KEY" : " NOT NULL")}")
            .Concat(fields.Select(f => $"{Quote(f.Name)} {SqlType(f)}"));
        var table = Qualified(schema, def.Name);
        var sql = new StringBuilder($"CREATE TABLE IF NOT EXISTS {table} ({string.Join(", ", columns)});");
        var comment = $"Anchorbase table {def.Name}" + (def.Description is null ? "" : $": {def.Description}");
        // Braces would read as parameter markers when this runs alongside parameterised statements.
        comment = comment.Replace("'", "''", StringComparison.Ordinal).Replace("{", "(", StringComparison.Ordinal).Replace("}", ")", StringComparison.Ordinal);
        sql.Append($"COMMENT ON TABLE {table} IS '{comment}';");
        // References are what people join on; give them an index.
        foreach (var f in fields.Where(f => f.References is not null))
            sql.Append($"CREATE INDEX IF NOT EXISTS {Quote(("ix_" + TableFor(def.Name) + "_" + f.Name) is { Length: <= 63 } n ? n : "ix_" + Keys.Hash(def.Name + f.Name)[..20])} ON {table} ({Quote(f.Name)});");
        return sql.ToString();
    }

    /// <summary>A field index as a typed index on the silver table (name: the index's name plus _s).</summary>
    public static string CreateIndexSql(string schema, string collection, IndexDef index, bool concurrently, bool vector = false) =>
        $"CREATE INDEX {(concurrently ? "CONCURRENTLY " : "")}IF NOT EXISTS {Quote(index.Name + "_s")} ON {Qualified(schema, collection)} " +
        (vector ? $"USING hnsw ({Quote(index.Fields[0])} vector_cosine_ops);" : $"({string.Join(", ", index.Fields.Select(Quote))});");

    public static string DropIndexSql(string schema, string indexName) =>
        $"DROP INDEX CONCURRENTLY IF EXISTS {Quote(schema)}.{Quote(indexName + "_s")};";

    private static string UpsertSql(string schema, CollectionDef def, string recordsetArg)
    {
        var fields = Json.Read<List<FieldDef>>(def.FieldsJson);
        var names = SystemColumns.Select(c => c.Name).Where(n => n != "_id").Concat(fields.Select(f => f.Name)).Select(Quote).ToList();
        var table = Qualified(schema, def.Name);
        return $"INSERT INTO {table} SELECT * FROM jsonb_populate_recordset(NULL::{table}, CAST({recordsetArg} AS jsonb)) " +
               $"ON CONFLICT (\"_id\") DO UPDATE SET ({string.Join(", ", names)}) = ROW({string.Join(", ", names.Select(n => "EXCLUDED." + n))});";
    }

    /// <summary>One row as silver sees it: typed values (dates and times in one ISO form) and the system columns.</summary>
    public static JsonObject RowFor(IReadOnlyList<FieldDef> fields, string id, long version, long seq, DateTime updatedAt, string updatedBy, JsonObject data)
    {
        var row = new JsonObject
        {
            ["_id"] = id, ["_version"] = version, ["_seq"] = seq, ["_updated_at"] = Clock.Format(updatedAt), ["_updated_by"] = updatedBy,
        };
        foreach (var f in fields)
        {
            if (data[f.Name] is not { } value) continue;
            row[f.Name] = f.Type switch
            {
                // Validated already, but in several accepted forms: one unambiguous form for PostgreSQL.
                "datetime" when value.GetValueKind() == JsonValueKind.String
                    && DateTimeOffset.TryParse(value.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at)
                    => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
                _ => value.DeepClone(),
            };
        }

        return row;
    }

    // ---------------------------------------------------------------- Inside a write

    /// <summary>Queues the silver change for a row: runs in the same transaction, just before the write is saved.</summary>
    public static void OnRowChanged(WriteScope scope, CollectionDef def, RecordRow row, JsonObject? data = null)
    {
        if (scope.Project.SilverSchema is not { } schema) return;
        var table = Qualified(schema, def.Name);
        var upsert = UpsertSql(schema, def, "{0}");
        var delete = $"DELETE FROM {table} WHERE \"_id\" = ANY({{0}});";
        if (row.Deleted || row.DataJson is null)
        {
            scope.SilverRow(table, upsert, delete, row.Id, null);
            return;
        }

        var fields = scope.FieldsOf(def);
        data ??= JsonNode.Parse(row.DataJson)!.AsObject();
        scope.SilverRow(table, upsert, delete, row.Id, RowFor(fields, row.Id, row.Version, row.Seq, row.UpdatedAt, row.UpdatedBy, data));
    }

    public static void OnTableCreated(WriteScope scope, CollectionDef def)
    {
        if (scope.Project.SilverSchema is { } schema) scope.Sql(CreateTableSql(schema, def));
    }

    // ---------------------------------------------------------------- Turning silver on and off

    public sealed record SilverStatus(bool Enabled, string? Schema, bool SqlAccess, IReadOnlyList<SilverTable> Tables);

    public sealed record SilverTable(string Table, string SqlName, IReadOnlyList<SilverColumn> Columns);

    public sealed record SilverColumn(string Name, string Type);

    public async Task<SilverStatus> StatusAsync(string projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, ct);
        var defs = await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).OrderBy(c => c.Name).ToListAsync(ct);
        var tables = defs.Select(d => new SilverTable(d.Name, TableFor(d.Name),
            SystemColumns.Select(c => new SilverColumn(c.Name, c.Type))
                .Concat(Json.Read<List<FieldDef>>(d.FieldsJson).Select(f => new SilverColumn(f.Name, SqlType(f)))).ToList())).ToList();
        return new SilverStatus(project.SilverSchema is not null, project.SilverSchema, project.SilverRole is not null, tables);
    }

    /// <summary>
    /// Builds the project's silver schema from its current rows and keeps it in step from then on. Runs under the
    /// project's write lock, so no write lands half in, half out. PostgreSQL only; does nothing on SQLite.
    /// </summary>
    public async Task<bool> EnableAsync(string projectId, CancellationToken ct, Actor? by = null)
    {
        if (!db.Database.IsNpgsql()) return false;
        var schema = SchemaFor(projectId);

        var enabled = await writer.WriteAsync(projectId, async scope =>
        {
            if (scope.Project.SilverSchema is not null) return false;
            var defs = await scope.Db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).ToListAsync(ct);
#pragma warning disable EF1002, EF1003 // Not injectable: names are validated and quoted, and no values are in the SQL.
            await scope.Db.Database.ExecuteSqlRawAsync($"CREATE SCHEMA IF NOT EXISTS {Quote(schema)};", ct);
#pragma warning restore EF1002, EF1003
            foreach (var def in defs)
            {
                await scope.Db.Database.ExecuteSqlRawAsync(CreateTableSql(schema, def), ct);
                await BackfillAsync(scope.Db, schema, def, ct);
                // The table's field indexes, as typed indexes on silver, so SQL filters are as fast as the REST API's.
                var vectors = Json.Read<List<FieldDef>>(def.FieldsJson).Where(f => f.Type == "vector").Select(f => f.Name).ToHashSet();
                foreach (var index in string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson))
                {
                    var vector = index.Fields.Any(vectors.Contains);
                    if (vector && !Vectors.VectorService.PgVectorReady) continue;
                    await scope.Db.Database.ExecuteSqlRawAsync(CreateIndexSql(schema, def.Name, index, concurrently: false, vector), ct);
                }
            }

            scope.Project.SilverSchema = schema;
            if (by is not null) scope.Audit(by, "silver.enabled", detail: $"schema {schema}, {defs.Count} tables");
            else scope.MarkChanged();
            return true;
        }, ct);

        if (enabled) await CreateReaderAsync(projectId, schema, ct);
        return enabled;
    }

    /// <summary>Builds one table's silver copy again from its rows (a restored table), under the project's write lock.</summary>
    public async Task RefillTableAsync(string projectId, string table, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql()) return;
        await writer.WriteAsync(projectId, async scope =>
        {
            if (scope.Project.SilverSchema is not { } schema) return false;
            var def = await scope.Db.Collections.AsNoTracking().SingleOrDefaultAsync(c => c.ProjectId == projectId && c.Name == table, ct);
            if (def is null) return false;
#pragma warning disable EF1002, EF1003 // Not injectable: names are validated and quoted, and no values are in the SQL.
            await scope.Db.Database.ExecuteSqlRawAsync($"DROP TABLE IF EXISTS {Qualified(schema, table)};", ct);
#pragma warning restore EF1002, EF1003
            await scope.Db.Database.ExecuteSqlRawAsync(CreateTableSql(schema, def), ct);
            await BackfillAsync(scope.Db, schema, def, ct);
            scope.MarkChanged();
            return true;
        }, ct);
    }

    private static async Task BackfillAsync(AnchorDb db, string schema, CollectionDef def, CancellationToken ct)
    {
        var fields = Json.Read<List<FieldDef>>(def.FieldsJson);

        // Without date-time fields, every value already has the one form PostgreSQL reads: copy in a single statement,
        // inside the database. Date-times are accepted in several forms, so those tables go through the app in pages.
        if (fields.All(f => f.Type != "datetime"))
        {
            var table = Qualified(schema, def.Name);
            var previous = db.Database.GetCommandTimeout();
            db.Database.SetCommandTimeout(0); // Millions of rows: as long as it takes.
            try
            {
#pragma warning disable EF1002, EF1003 // Not injectable: names are validated and quoted, and no values are in the SQL.
                await db.Database.ExecuteSqlRawAsync(
                    $"INSERT INTO {table} SELECT (jsonb_populate_record(NULL::{table}, r.\"DataJson\" || jsonb_build_object(" +
                    "'_id', r.\"Id\", '_version', r.\"Version\", '_seq', r.\"Seq\", '_updated_at', r.\"UpdatedAt\", '_updated_by', r.\"UpdatedBy\"))).* " +
                    "FROM \"Records\" r WHERE r.\"ProjectId\" = {0} AND r.\"Collection\" = {1} AND NOT r.\"Deleted\" " +
                    "ON CONFLICT (\"_id\") DO NOTHING",
                    [def.ProjectId, def.Name], ct);
                await db.Database.ExecuteSqlRawAsync($"ANALYZE {table}", ct);
#pragma warning restore EF1002, EF1003
            }
            finally
            {
                db.Database.SetCommandTimeout(previous);
            }

            return;
        }

        var sql = UpsertSql(schema, def, "{0}");
        long after = 0;
        while (true)
        {
            var page = await db.Records.AsNoTracking()
                .Where(r => r.ProjectId == def.ProjectId && r.Collection == def.Name && !r.Deleted && r.Seq > after)
                .OrderBy(r => r.Seq).Take(2000).ToListAsync(ct);
            if (page.Count == 0) return;
            var rows = new JsonArray(page.Select(r => (JsonNode)RowFor(fields, r.Id, r.Version, r.Seq, r.UpdatedAt, r.UpdatedBy,
                JsonNode.Parse(r.DataJson!)!.AsObject())).ToArray());
            await db.Database.ExecuteSqlRawAsync(sql, [rows.ToJsonString()], ct);
            after = page[^1].Seq;
        }
    }

    /// <summary>
    /// A login role that can read the silver schema and nothing else: no other schema's tables, no writes. Needs the
    /// application's database user to be allowed to create roles; without that, silver works but SQL access is off.
    /// </summary>
    private async Task CreateReaderAsync(string projectId, string schema, CancellationToken ct)
    {
        var role = RoleFor(schema, new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString()).Database ?? "");
        var password = Keys.New()[3..];
        try
        {
            await using var conn = new NpgsqlConnection(db.Database.GetConnectionString());
            await conn.OpenAsync(ct);
            var q = Quote(role);
            var s = Quote(schema);
            await using var cmd = new NpgsqlCommand(
                $"""
                DO $$ BEGIN
                  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{role}') THEN
                    CREATE ROLE {q} LOGIN NOINHERIT PASSWORD '{password}';
                  ELSE
                    ALTER ROLE {q} LOGIN PASSWORD '{password}';
                  END IF;
                END $$;
                ALTER ROLE {q} SET default_transaction_read_only = on;
                ALTER ROLE {q} SET statement_timeout = '15s';
                ALTER ROLE {q} SET search_path = {s}, public;
                DO $$ BEGIN EXECUTE format('GRANT CONNECT ON DATABASE %I TO {q}', current_database()); END $$;
                GRANT USAGE ON SCHEMA {s} TO {q};
                GRANT SELECT ON ALL TABLES IN SCHEMA {s} TO {q};
                ALTER DEFAULT PRIVILEGES IN SCHEMA {s} GRANT SELECT ON TABLES TO {q};
                """, conn);
            await cmd.ExecuteNonQueryAsync(ct);
        }
        catch (PostgresException e)
        {
            log.LogWarning(e, "Could not create the silver reader role for {Project}; SQL access stays off", projectId);
            return;
        }

        var sealedPassword = protection.CreateProtector(Purpose).Protect(password);
        await db.Projects.Where(p => p.Id == projectId)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.SilverRole, role).SetProperty(p => p.SilverPasswordProtected, sealedPassword), ct);
    }

    /// <summary>
    /// Turns silver off for a project that does not need SQL or BI: writes stop updating a typed copy (a 500-row push was
    /// about 10% faster when measured), and the schema and its login are dropped. Vector search then runs in memory. Turning it on again rebuilds it.
    /// </summary>
    public async Task<bool> DisableAsync(string projectId, Actor by, CancellationToken ct)
    {
        Project? before = null;
        var disabled = await writer.WriteAsync(projectId, scope =>
        {
            if (scope.Project.SilverSchema is null) return Task.FromResult(false);
            before = new Project { Id = projectId, SilverSchema = scope.Project.SilverSchema, SilverRole = scope.Project.SilverRole };
            scope.Project.SilverSchema = scope.Project.SilverRole = scope.Project.SilverPasswordProtected = null;
            scope.Audit(by, "silver.disabled", detail: $"schema {before.SilverSchema} dropped");
            return Task.FromResult(true);
        }, ct);
        if (disabled) await DropAsync(before!, ct);
        return disabled;
    }

    /// <summary>Removes the project's silver schema and reader role (after a move to another region).</summary>
    public async Task DropAsync(Project project, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql() || project.SilverSchema is null) return;
        await using var conn = new NpgsqlConnection(db.Database.GetConnectionString());
        await conn.OpenAsync(ct);
        var sql = $"DROP SCHEMA IF EXISTS {Quote(project.SilverSchema)} CASCADE;";
        // Each agent's own reader and its views go too (AgentSql).
        foreach (var agent in await db.AgentSqlRoles.Where(r => r.ProjectId == project.Id).Select(r => r.Role).ToListAsync(ct))
            sql += $"DROP SCHEMA IF EXISTS {Quote(agent)} CASCADE; DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{agent}') THEN EXECUTE 'DROP OWNED BY {Quote(agent).Replace("'", "''")}'; EXECUTE 'DROP ROLE {Quote(agent).Replace("'", "''")}'; END IF; END $$;";
        await db.AgentSqlRoles.Where(r => r.ProjectId == project.Id).ExecuteDeleteAsync(ct);
        if (project.SilverRole is { } role)
            sql += $"DO $$ BEGIN IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{role}') THEN EXECUTE 'DROP OWNED BY {Quote(role).Replace("'", "''")}'; EXECUTE 'DROP ROLE {Quote(role).Replace("'", "''")}'; END IF; END $$;";
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    // ---------------------------------------------------------------- Reading silver with SQL

    public sealed record SqlResult(IReadOnlyList<SilverColumn> Columns, IReadOnlyList<object?[]> Rows, bool Truncated, int Ms);

    public sealed record Credentials(string Host, int Port, string Database, string Username, string Password, string Schema, string ConnectionString);

    public async Task<Credentials> CredentialsAsync(string projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, ct);
        if (project.SilverSchema is null) throw new ApiError(409, "silver_off", "Silver is off for this project. Turn it on first.");
        if (project.SilverRole is null || project.SilverPasswordProtected is null)
            throw new ApiError(501, "sql_unavailable", "This server's database user may not create roles, so silver has no SQL access. Grant it CREATEROLE and turn silver on again.");
        var password = protection.CreateProtector(Purpose).Unprotect(project.SilverPasswordProtected);
        var app = new NpgsqlConnectionStringBuilder(db.Database.GetConnectionString());
        var mine = new NpgsqlConnectionStringBuilder
        {
            Host = app.Host, Port = app.Port, Database = app.Database, Username = project.SilverRole, Password = password,
            // public holds extension types and operators (pgvector); the role has no rights on any table there.
            SearchPath = $"{project.SilverSchema},public", MaxPoolSize = 5,
        };
        return new Credentials(app.Host ?? "", app.Port, app.Database ?? "", project.SilverRole, password, project.SilverSchema, mine.ConnectionString);
    }

    /// <summary>Runs read-only SQL as the project's reader role: it can see this project's silver tables and nothing else.</summary>
    public async Task<SqlResult> QueryAsync(string projectId, string sql, int maxRows, CancellationToken ct, bool unlimited = false)
    {
        if (string.IsNullOrWhiteSpace(sql)) throw new ApiError(422, "invalid", "Send a query.");
        var creds = await CredentialsAsync(projectId, ct);
        return await RunReadAsync(creds.ConnectionString, sql, Math.Clamp(maxRows, 1, unlimited ? 100_000 : 5000), ct);
    }

    /// <summary>Runs one read-only statement on a connection (a reader role's), up to <paramref name="maxRows"/> rows.</summary>
    public static async Task<SqlResult> RunReadAsync(string connectionString, string sql, int maxRows, CancellationToken ct)
    {
        var started = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            await using var conn = new NpgsqlConnection(connectionString);
            await conn.OpenAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
            await using var cmd = new NpgsqlCommand(sql, conn, tx) { CommandTimeout = 20 };
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            var columns = Enumerable.Range(0, reader.FieldCount).Select(i => new SilverColumn(reader.GetName(i), reader.GetDataTypeName(i))).ToList();
            var rows = new List<object?[]>();
            var truncated = false;
            while (await reader.ReadAsync(ct))
            {
                if (rows.Count == maxRows)
                {
                    truncated = true;
                    break;
                }

                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++) row[i] = await reader.IsDBNullAsync(i, ct) ? null : ToJsonValue(reader.GetValue(i));
                rows.Add(row);
            }

            return new SqlResult(columns, rows, truncated, (int)started.ElapsedMilliseconds);
        }
        catch (PostgresException e)
        {
            throw new ApiError(400, "sql_error", e.MessageText + (e.Position > 0 ? $" (at character {e.Position})" : ""));
        }
    }

    private static object? ToJsonValue(object value) => value switch
    {
        DateTime d => Clock.Format(d),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal or long or int or short or bool or double or float or string => value,
        _ => value.ToString(),
    };

    /// <summary>For tests and diagnostics: a stable fingerprint of a silver table's contents.</summary>
    internal static string Fingerprint(IEnumerable<string> rows) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', rows.Order(StringComparer.Ordinal)))));
}
