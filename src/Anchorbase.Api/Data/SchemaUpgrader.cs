using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Data;

/// <summary>
/// Versioned schema migrations. Each database keeps a list of the migrations it has run (<c>__AnchorbaseMigrations</c>);
/// on start, the ones it has not run yet are applied in order and recorded. On PostgreSQL the whole upgrade holds an
/// advisory lock, so several servers starting at once against one database never run a migration twice.
/// After the numbered steps, any table or index the model has and the database lacks is created, so new tables need
/// no hand-written step; changes to existing tables (new columns, type changes) do.
/// </summary>
public static class SchemaUpgrader
{
    public sealed record Migration(int Version, string Name, Action<DbConnection, bool> Up);

    /// <summary>The regional data plane (<see cref="AnchorDb"/>).</summary>
    public static readonly Migration[] Regional =
    [
        new(1, "organisation on projects, index definitions, JSONB rows", (c, pg) =>
        {
            AddColumn(c, pg, "Projects", "OrganizationId", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Collections", "IndexesJson", "text NULL", "TEXT NULL");
            // Records' data became JSONB on PostgreSQL (for indexed filters). Convert older text columns in place.
            if (pg && Scalar(c, """SELECT data_type FROM information_schema.columns WHERE table_name = 'Records' AND column_name = 'DataJson'""") is "text")
                Execute(c, """ALTER TABLE "Records" ALTER COLUMN "DataJson" TYPE jsonb USING "DataJson"::jsonb;""");
            // An earlier build indexed all record data with GIN; field indexes replace it.
            if (pg) Execute(c, """DROP INDEX IF EXISTS "IX_Records_DataJson";""");
        }),
        new(2, "silver schemas, moves between regions, webhook leases", (c, pg) =>
        {
            AddColumn(c, pg, "Projects", "SilverSchema", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Projects", "SilverRole", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Projects", "SilverPasswordProtected", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Projects", "MovedAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "Webhooks", "LeaseOwner", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Webhooks", "LeaseUntil", "timestamp with time zone NULL", "TEXT NULL");
        }),
        new(3, "tables keep their former names when renamed", (c, pg) =>
            AddColumn(c, pg, "Collections", "FormerNames", "text NULL", "TEXT NULL")),
        new(4, "rows and audit entries partitioned by project", (c, pg) =>
        {
            if (pg) Partitions.Migrate(c);
        }),
        new(5, "functions triggered by a topic", (c, pg) =>
            AddColumn(c, pg, "Functions", "Topic", "text NULL", "TEXT NULL")),
        new(6, "jobs: retries, missed runs, job time limits, concurrency", (c, pg) =>
        {
            AddColumn(c, pg, "Functions", "Retries", "integer NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0");
            AddColumn(c, pg, "Functions", "MissedRuns", "text NOT NULL DEFAULT 'once'", "TEXT NOT NULL DEFAULT 'once'");
            AddColumn(c, pg, "Functions", "JobTimeoutSeconds", "integer NOT NULL DEFAULT 300", "INTEGER NOT NULL DEFAULT 300");
            AddColumn(c, pg, "Functions", "Concurrency", "integer NOT NULL DEFAULT 5", "INTEGER NOT NULL DEFAULT 5");
        }),
        new(7, "websites allowed to call a project from the browser (CORS)", (c, pg) =>
            AddColumn(c, pg, "AppAuthConfigs", "AllowedOriginsJson", "text NOT NULL DEFAULT '[]'", "TEXT NOT NULL DEFAULT '[]'")),
        new(8, "governance: policies, two-person approvals, change sets, expiry; key expiry, pausing and budgets", (c, pg) =>
        {
            AddColumn(c, pg, "Proposals", "RequiredApprovals", "integer NOT NULL DEFAULT 1", "INTEGER NOT NULL DEFAULT 1");
            AddColumn(c, pg, "Proposals", "ApprovalsJson", "text NOT NULL DEFAULT '[]'", "TEXT NOT NULL DEFAULT '[]'");
            AddColumn(c, pg, "Proposals", "Policy", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Proposals", "ChangeSetId", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Proposals", "ExpiresAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "Proposals", "NotifiedAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "Proposals", "RemindedAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "ApiKeys", "ExpiresAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "ApiKeys", "PausedAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "ApiKeys", "PausedReason", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "ApiKeys", "WritesPerDay", "integer NULL", "INTEGER NULL");
            AddColumn(c, pg, "ApiKeys", "LastUsedAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "ApiKeys", "RotatedFrom", "text NULL", "TEXT NULL");
        }),
        new(9, "audit entries hashed over digests (erasure); quicker checks; app-user policies, claims and storage rules; TypeScript functions; preview branches", (c, pg) =>
        {
            AddColumn(c, pg, "AuditEntries", "Format", "integer NOT NULL DEFAULT 0", "INTEGER NOT NULL DEFAULT 0");
            AddColumn(c, pg, "AuditEntries", "BeforeDigest", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "AuditEntries", "AfterDigest", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "AuditEntries", "ErasedAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "Governance", "LastFullVerifiedAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "Governance", "FullVerifyEveryDays", "integer NOT NULL DEFAULT 7", "INTEGER NOT NULL DEFAULT 7");
            AddColumn(c, pg, "AppAuthConfigs", "StorageRulesJson", "text NOT NULL DEFAULT '[]'", "TEXT NOT NULL DEFAULT '[]'");
            AddColumn(c, pg, "AppUsers", "ClaimsJson", "text NOT NULL DEFAULT '{}'", "TEXT NOT NULL DEFAULT '{}'");
            AddColumn(c, pg, "Functions", "Language", "text NOT NULL DEFAULT 'javascript'", "TEXT NOT NULL DEFAULT 'javascript'");
            AddColumn(c, pg, "Functions", "Compiled", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Projects", "BranchOf", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Projects", "BranchName", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Governance", "LastBackupAt", "timestamp with time zone NULL", "TEXT NULL");
        }),
        new(11, "app users sign in by phone", (c, pg) =>
        {
            AddColumn(c, pg, "AppAuthConfigs", "PhoneSignIn", "boolean NOT NULL DEFAULT false", "INTEGER NOT NULL DEFAULT 0");
            AddColumn(c, pg, "AppUsers", "Phone", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "AppUsers", "PhoneConfirmedAt", "timestamp with time zone NULL", "TEXT NULL");
        }),
        new(12, "files keep the Cache-Control they were uploaded with (resumable uploads)", (c, pg) =>
            AddColumn(c, pg, "Files", "CacheControl", "text NULL", "TEXT NULL")),
        new(13, "proposals remember the rows they point at and what a delete takes with it", (c, pg) =>
            AddColumn(c, pg, "Proposals", "BasisJson", "text NULL", "TEXT NULL")),
    ];

    /// <summary>The global control plane (<see cref="ControlDb"/>). Its tables so far are all created from the model.</summary>
    public static readonly Migration[] Control =
    [
        new(1, "SSO domains proved with a DNS record; studio sign-in with a second factor", (c, pg) =>
        {
            AddColumn(c, pg, "Organizations", "SsoVerifiedDomains", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Organizations", "SsoDomainToken", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Users", "MfaSecretProtected", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Users", "MfaPendingProtected", "text NULL", "TEXT NULL");
        }),
        new(2, "organisations: allowed regions and quotas", (c, pg) =>
        {
            AddColumn(c, pg, "Organizations", "AllowedRegions", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Organizations", "MaxProjects", "integer NULL", "INTEGER NULL");
            AddColumn(c, pg, "Organizations", "MaxRowsPerProject", "bigint NULL", "INTEGER NULL");
            AddColumn(c, pg, "Organizations", "MaxStorageBytesPerProject", "bigint NULL", "INTEGER NULL");
        }),
        new(3, "single sign-on over SAML 2.0", (c, pg) =>
        {
            AddColumn(c, pg, "Organizations", "SsoProtocol", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Organizations", "SamlEntityId", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Organizations", "SamlSsoUrl", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Organizations", "SamlCertificates", "text NULL", "TEXT NULL");
            AddColumn(c, pg, "Organizations", "SamlMetadataUrl", "text NULL", "TEXT NULL");
        }),
        new(4, "people suspended by the platform admin", (c, pg) =>
        {
            AddColumn(c, pg, "Users", "SuspendedAt", "timestamp with time zone NULL", "TEXT NULL");
            AddColumn(c, pg, "Users", "SuspendedReason", "text NULL", "TEXT NULL");
        }),
    ];

    private const long LockId = 0x416e63686f72; // "Anchor"

    public static IReadOnlyList<string> Upgrade(DbContext db, string scope, IReadOnlyList<Migration> steps)
    {
        db.Database.EnsureCreated();
        var postgres = db.Database.IsNpgsql();

        var script = db.Database.GenerateCreateScript()
            .Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ", StringComparison.Ordinal)
            .Replace("CREATE UNIQUE INDEX ", "CREATE UNIQUE INDEX IF NOT EXISTS ", StringComparison.Ordinal)
            .Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ", StringComparison.Ordinal);

        var applied = new List<string>();
        var conn = db.Database.GetDbConnection();
        var opened = conn.State != System.Data.ConnectionState.Open;
        if (opened) conn.Open();
        try
        {
            if (postgres) Execute(conn, $"SELECT pg_advisory_lock({LockId})");
            try
            {
                Execute(conn, postgres
                    ? """CREATE TABLE IF NOT EXISTS "__AnchorbaseMigrations" ("Scope" text NOT NULL, "Version" integer NOT NULL, "Name" text NOT NULL, "AppliedAt" timestamp with time zone NOT NULL, PRIMARY KEY ("Scope", "Version"));"""
                    : """CREATE TABLE IF NOT EXISTS "__AnchorbaseMigrations" ("Scope" TEXT NOT NULL, "Version" INTEGER NOT NULL, "Name" TEXT NOT NULL, "AppliedAt" TEXT NOT NULL, PRIMARY KEY ("Scope", "Version"));""");

                var done = new HashSet<int>();
                using (var cmd = conn.CreateCommand())
                {
                    cmd.CommandText = """SELECT "Version" FROM "__AnchorbaseMigrations" WHERE "Scope" = @s""";
                    var p = cmd.CreateParameter();
                    p.ParameterName = "@s";
                    p.Value = scope;
                    cmd.Parameters.Add(p);
                    using var r = cmd.ExecuteReader();
                    while (r.Read()) done.Add(r.GetInt32(0));
                }

                // Columns first, so the indexes in the create script that use them can be created.
                foreach (var step in steps.OrderBy(s => s.Version).Where(s => !done.Contains(s.Version)))
                {
                    step.Up(conn, postgres);
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = """INSERT INTO "__AnchorbaseMigrations" ("Scope", "Version", "Name", "AppliedAt") VALUES (@s, @v, @n, @a)""";
                    foreach (var (name, value) in new (string, object)[] { ("@s", scope), ("@v", step.Version), ("@n", step.Name), ("@a", postgres ? DateTime.UtcNow : DateTime.UtcNow.ToString("O")) })
                    {
                        var p = cmd.CreateParameter();
                        p.ParameterName = name;
                        p.Value = value;
                        cmd.Parameters.Add(p);
                    }

                    cmd.ExecuteNonQuery();
                    applied.Add($"{scope} {step.Version}: {step.Name}");
                }

                Execute(conn, script);
            }
            finally
            {
                if (postgres) Execute(conn, $"SELECT pg_advisory_unlock({LockId})");
            }
        }
        finally
        {
            if (opened) conn.Close();
        }

        return applied;
    }

    /// <summary>Adds a column if the table exists and lacks it. A table that does not exist yet is created whole later.</summary>
    private static void AddColumn(DbConnection conn, bool postgres, string table, string column, string pgType, string sqliteType)
    {
        if (postgres)
            Execute(conn, $"ALTER TABLE IF EXISTS \"{table}\" ADD COLUMN IF NOT EXISTS \"{column}\" {pgType};");
        else if (TableExists(conn, table) && !SqliteHasColumn(conn, table, column))
            Execute(conn, $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {sqliteType};");
    }

    internal static void Execute(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0; // Converting or indexing a large table can take minutes.
        cmd.ExecuteNonQuery();
    }

    private static string? Scalar(DbConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.CommandTimeout = 0;
        return cmd.ExecuteScalar()?.ToString();
    }

    private static bool TableExists(DbConnection conn, string table)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{table.Replace("'", "''")}'";
        return Convert.ToInt64(cmd.ExecuteScalar()) > 0;
    }

    private static bool SqliteHasColumn(DbConnection conn, string table, string column)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
        using var r = cmd.ExecuteReader();
        while (r.Read())
        {
            if (string.Equals(r.GetString(1), column, StringComparison.OrdinalIgnoreCase)) return true;
        }

        return false;
    }
}
