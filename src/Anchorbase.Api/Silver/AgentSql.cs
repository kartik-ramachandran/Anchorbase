using System.Globalization;
using System.Security.Cryptography;
using System.Text;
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
/// SQL for agents (and people with custom grants), held to their grants by PostgreSQL itself rather than by reading
/// their SQL. Each key gets a login role of its own that can read one schema of views and nothing else: a view per
/// table the key may read, named like the silver table, with fields it may not see left out, masked fields showing
/// "•••", and its row filter in the view's WHERE. The views are security barriers, so a clever WHERE cannot see past
/// the filter. Queries only: an agent's changes go through submit_change, where they can be held for approval.
/// </summary>
public sealed class AgentSql(AnchorDb db, SilverService silver, IDataProtectionProvider protection, ReadLog reads)
{
    private const string Purpose = "Anchorbase.AgentSql";
    private static readonly SemaphoreSlim Building = new(1, 1);

    public async Task<SilverService.SqlResult> QueryAsync(Principal who, string projectId, string sql, int maxRows, CancellationToken ct)
    {
        var creds = await silver.CredentialsAsync(projectId, ct); // Silver on, and SQL allowed on this server.
        var role = await EnsureAsync(who, projectId, creds.Schema, ct);
        var connection = new NpgsqlConnectionStringBuilder(creds.ConnectionString)
        {
            Username = role.Role, Password = protection.CreateProtector(Purpose).Unprotect(role.PasswordProtected),
            SearchPath = $"{role.Role},public", MaxPoolSize = 3,
        };
        var result = await SilverService.RunReadAsync(connection.ConnectionString, sql, Math.Clamp(maxRows, 1, 5000), ct);
        reads.Record(who, projectId, "sql", "sql", [sql.Length > 120 ? sql[..120] + "…" : sql]);
        return result;
    }

    /// <summary>The tables (silver names) this key's SQL can see, with the columns it sees: for the studio and agents.</summary>
    public async Task<IReadOnlyList<object>> TablesAsync(Principal who, string projectId, CancellationToken ct) =>
        (await ViewsAsync(who, projectId, "s", ct)).Select(v => (object)new { table = v.Name, collection = v.Collection, columns = v.Columns }).ToList();

    private sealed record View(string Name, string Collection, IReadOnlyList<string> Columns, string Sql);

    private async Task<List<View>> ViewsAsync(Principal who, string projectId, string silverSchema, CancellationToken ct)
    {
        var views = new List<View>();
        foreach (var def in await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).OrderBy(c => c.Name).ToListAsync(ct))
        {
            if (def.Name.StartsWith('~') || !who.CanRead(def.Name)) continue;
            var fields = Json.Read<List<FieldDef>>(def.FieldsJson);
            var columns = new List<string> { "_id", "_version", "_updated_at" };
            var select = new List<string> { "\"_id\"", "\"_version\"", "\"_updated_at\"" };
            foreach (var f in fields)
            {
                switch (FieldAccess.SightOf(who, def.Name, f.Name))
                {
                    case FieldAccess.Sight.Full:
                        select.Add(SilverService.Quote(f.Name));
                        columns.Add(f.Name);
                        break;
                    case FieldAccess.Sight.Masked:
                        select.Add($"'{FieldAccess.MaskValue}'::text AS {SilverService.Quote(f.Name)}");
                        columns.Add(f.Name);
                        break;
                }
            }

            string where;
            try
            {
                where = FieldAccess.RowFilter(who, def.Name) is { } filter ? " WHERE " + Condition(filter, fields.ToDictionary(f => f.Name)) : "";
            }
            catch (ApiError)
            {
                continue; // A row filter this can't express in SQL: leave the table out rather than show too much.
            }

            var name = SilverService.TableFor(def.Name);
            views.Add(new View(name, def.Name, columns,
                $"CREATE VIEW {{schema}}.{SilverService.Quote(name)} WITH (security_barrier) AS SELECT {string.Join(", ", select)} FROM {SilverService.Quote(silverSchema)}.{SilverService.Quote(name)}{where};"));
        }

        return views;
    }

    /// <summary>The key's role and views, made or rebuilt if its grants or the tables changed since.</summary>
    private async Task<AgentSqlRole> EnsureAsync(Principal who, string projectId, string silverSchema, CancellationToken ct)
    {
        var views = await ViewsAsync(who, projectId, silverSchema, ct);
        var fingerprint = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", views.Select(v => v.Sql)))));
        var existing = await db.AgentSqlRoles.AsNoTracking().SingleOrDefaultAsync(r => r.ProjectId == projectId && r.KeyId == who.KeyId, ct);
        if (existing?.Fingerprint == fingerprint) return existing;

        await Building.WaitAsync(ct);
        try
        {
            var app = db.Database.GetConnectionString()!;
            var database = new NpgsqlConnectionStringBuilder(app).Database ?? "";
            var role = existing?.Role ?? "ab_k_" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{database}/{projectId}/{who.KeyId}")))[..24];
            var password = existing is null ? Keys.New()[3..] : protection.CreateProtector(Purpose).Unprotect(existing.PasswordProtected);
            var q = SilverService.Quote(role);
            var script = new StringBuilder($"""
                DO $$ BEGIN
                  IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{role}') THEN
                    CREATE ROLE {q} LOGIN NOINHERIT CONNECTION LIMIT 4 PASSWORD '{password}';
                  ELSE
                    ALTER ROLE {q} LOGIN PASSWORD '{password}';
                  END IF;
                END $$;
                ALTER ROLE {q} SET default_transaction_read_only = on;
                ALTER ROLE {q} SET statement_timeout = '10s';
                ALTER ROLE {q} SET search_path = {q}, public;
                DO $$ BEGIN EXECUTE format('GRANT CONNECT ON DATABASE %I TO {q}', current_database()); END $$;
                DROP SCHEMA IF EXISTS {q} CASCADE;
                CREATE SCHEMA {q};
                """);
            foreach (var v in views) script.AppendLine(v.Sql.Replace("{schema}", q, StringComparison.Ordinal));
            script.AppendLine($"GRANT USAGE ON SCHEMA {q} TO {q};");
            script.AppendLine($"GRANT SELECT ON ALL TABLES IN SCHEMA {q} TO {q};");

            await using (var conn = new NpgsqlConnection(app))
            {
                await conn.OpenAsync(ct);
                await using var tx = await conn.BeginTransactionAsync(ct);
                await using (var cmd = new NpgsqlCommand(script.ToString(), conn, tx)) await cmd.ExecuteNonQueryAsync(ct);
                await tx.CommitAsync(ct);
            }

            var row = await db.AgentSqlRoles.SingleOrDefaultAsync(r => r.ProjectId == projectId && r.KeyId == who.KeyId, ct);
            if (row is null) db.AgentSqlRoles.Add(row = new AgentSqlRole { ProjectId = projectId, KeyId = who.KeyId, Role = role });
            row.PasswordProtected = protection.CreateProtector(Purpose).Protect(password);
            row.Fingerprint = fingerprint;
            row.BuiltAt = Clock.Now();
            await db.SaveChangesAsync(ct);
            return row;
        }
        catch (PostgresException e)
        {
            throw new ApiError(501, "sql_unavailable", $"Could not set up this key's SQL reader: {e.MessageText}. The server's database user needs CREATEROLE.");
        }
        finally
        {
            Building.Release();
        }
    }

    // ---------------------------------------------------------------- A grant's row filter, as SQL

    private static string Condition(Filter f, IReadOnlyDictionary<string, FieldDef> fields) => f switch
    {
        Filter.And a => "(" + string.Join(" AND ", a.Items.Select(i => Condition(i, fields))) + ")",
        Filter.Or o => "(" + string.Join(" OR ", o.Items.Select(i => Condition(i, fields))) + ")",
        Filter.Not n => "NOT (" + Condition(n.Inner, fields) + ")",
        Filter.Is i => $"{Column(i.Field, fields)} IS {(i.IsNull ? "" : "NOT ")}NULL",
        Filter.In i => $"{Column(i.Field, fields)} IN ({string.Join(", ", i.Values.Select(v => Literal(v, i.Field, fields)))})",
        Filter.Compare c when c.Value is null => $"{Column(c.Field, fields)} IS {(c.Op == "neq" ? "NOT " : "")}NULL",
        Filter.Compare c => $"{Column(c.Field, fields)} {Operator(c.Op)} {Literal(c.Value, c.Field, fields, c.Op is "like" or "ilike")}",
        _ => throw new ApiError(422, "invalid", "This row filter cannot be used in SQL."),
    };

    private static string Column(string field, IReadOnlyDictionary<string, FieldDef> fields) =>
        field is "id" or "_id" ? "\"_id\"" : fields.ContainsKey(field) ? SilverService.Quote(field) : throw new ApiError(422, "invalid", $"No field '{field}'.");

    private static string Operator(string op) => op switch
    {
        "eq" => "=", "neq" => "<>", "gt" => ">", "gte" => ">=", "lt" => "<", "lte" => "<=", "like" => "LIKE", "ilike" => "ILIKE",
        _ => throw new ApiError(422, "invalid", $"The operator '{op}' cannot be used in SQL."),
    };

    private static string Literal(object? value, string field, IReadOnlyDictionary<string, FieldDef> fields, bool text = false)
    {
        var s = value switch
        {
            null => null,
            bool b => b ? "true" : "false",
            IFormattable n => n.ToString(null, CultureInfo.InvariantCulture),
            System.Text.Json.Nodes.JsonNode node => node.ToJsonString().Trim('"'),
            _ => value.ToString(),
        };
        if (s is null) return "NULL";
        var quoted = "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";
        if (text || field is "id" or "_id" || !fields.TryGetValue(field, out var f)) return quoted;
        return $"{quoted}::{SilverService.SqlType(f)}";
    }
}
