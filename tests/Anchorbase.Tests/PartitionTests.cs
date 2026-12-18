using System.Net;
using System.Net.Http.Json;
using Anchorbase.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Anchorbase.Tests;

/// <summary>Rows and audit entries partitioned by project (PostgreSQL only).</summary>
public sealed class PartitionTests(TestHost host) : IClassFixture<TestHost>
{
    private static string Scalar(NpgsqlConnection conn, string sql)
    {
        using var cmd = new NpgsqlCommand(sql, conn);
        return cmd.ExecuteScalar()?.ToString() ?? "";
    }

    [Fact]
    public async Task Each_project_writes_to_its_own_tables_and_takes_them_with_it_when_deleted()
    {
        if (!TestHost.OnPostgres) return;
        var p = await host.CreateProjectAsync("Own tables");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "notes", fields = new object[] { new { name = "title", type = "string" } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/records", new { id = "n1", data = new { title = "Hello" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/indexes", new { fields = new[] { "title" } })).EnsureSuccessStatusCode();

        // The project's own database, with its own tables in it.
        var own = new NpgsqlConnectionStringBuilder(host.Services.GetRequiredService<ProjectDatabases>().ConnectionFor(p.Id));
        Assert.NotEqual(new NpgsqlConnectionStringBuilder(host.ConnectionString).Database, own.Database);
        await using (var conn = new NpgsqlConnection(own.ConnectionString))
        {
            await conn.OpenAsync();
            Assert.Equal("1", Scalar(conn, $"SELECT count(*) FROM \"{Partitions.RowsTable(p.Id)}\""));
            Assert.NotEqual("0", Scalar(conn, $"SELECT count(*) FROM \"{Partitions.AuditTable(p.Id)}\""));
            Assert.Equal(Partitions.RowsTable(p.Id), Scalar(conn, $"SELECT tablename FROM pg_indexes WHERE indexdef LIKE '%title%' AND tablename LIKE 'Records_%'"));
        }

        // Deleted, the whole database goes.
        Assert.Equal(HttpStatusCode.NoContent, (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}?confirm=Own%20tables")).StatusCode);
        await using var home = new NpgsqlConnection(host.ConnectionString);
        await home.OpenAsync();
        Assert.Equal("", Scalar(home, $"SELECT datname FROM pg_database WHERE datname = '{own.Database}'"));
    }

    [Fact]
    public async Task An_existing_database_is_split_by_project_and_big_projects_stay_put()
    {
        if (!TestHost.OnPostgres) return;
        // A database in the old layout: one rows table, one audit table, three projects (one of them "big").
        var name = $"ab_part_{Guid.NewGuid():N}";
        var cs = host.ConnectionString.Replace(host.ConnectionString.Split("Database=")[1].Split(';')[0], name);
        var options = new DbContextOptionsBuilder<AnchorDb>().UseNpgsql(cs).Options;
        await using (var db = new AnchorDb(options))
        {
            await db.Database.EnsureCreatedAsync();
        }

        await using (var setup = new NpgsqlConnection(cs))
        {
            await setup.OpenAsync();
            await using var seed = new NpgsqlCommand("""
                INSERT INTO "Projects" ("Id", "Name", "Region", "CreatedAt", "LastSeq", "LastAuditHash", "ConcurrencyStamp")
                SELECT id, id, 'nz-north', now(), 0, '', gen_random_uuid() FROM unnest(ARRAY['prj_small', 'prj_big', 'prj_empty']) id;
                INSERT INTO "Collections" ("ProjectId", "Name", "FieldsJson", "IndexesJson", "CreatedAt")
                VALUES ('prj_small', 'notes', '[{"name":"title","type":"string"}]', '[{"name":"ix_small_title","fields":["title"],"createdAt":"2026-01-01T00:00:00Z"}]', now());
                INSERT INTO "Records" ("ProjectId", "Collection", "Id", "DataJson", "Version", "Seq", "Deleted", "UpdatedAt", "UpdatedBy")
                SELECT 'prj_small', 'notes', 's' || g, jsonb_build_object('title', 'small ' || g), 1, g, false, now(), 'x' FROM generate_series(1, 3) g
                UNION ALL
                SELECT 'prj_big', 'notes', 'b' || g, jsonb_build_object('title', 'big ' || g), 1, g, false, now(), 'x' FROM generate_series(1, 20) g;
                INSERT INTO "AuditEntries" ("ProjectId", "Seq", "At", "ActorId", "ActorName", "ActorKind", "Action", "PrevHash", "Hash", "Format")
                SELECT 'prj_small', g, now(), 'a', 'a', 'owner', 'record.created', '', '', 0 FROM generate_series(1, 3) g;
                CREATE INDEX ix_small_title ON "Records" (("DataJson" ->> 'title'), "Seq") WHERE "ProjectId" = 'prj_small';
                """, setup);
            await seed.ExecuteNonQueryAsync();
        }

        try
        {
            await using var conn = new NpgsqlConnection(cs);
            await conn.OpenAsync();
            Partitions.Migrate(conn, moveLimit: 5);

            Assert.Equal("p", Scalar(conn, "SELECT relkind FROM pg_class WHERE relname = 'Records'"));
            Assert.Equal("3", Scalar(conn, $"SELECT count(*) FROM \"{Partitions.RowsTable("prj_small")}\""));
            Assert.Equal("20", Scalar(conn, $"SELECT count(*) FROM \"{Partitions.LegacyRows}\"")); // Too big to move: stays where it was.
            Assert.Equal("23", Scalar(conn, "SELECT count(*) FROM \"Records\""));
            Assert.Equal("3", Scalar(conn, $"SELECT count(*) FROM \"{Partitions.AuditTable("prj_small")}\""));
            Assert.Equal("", Scalar(conn, $"SELECT relname FROM pg_class WHERE relname = '{Partitions.LegacyAudit}'")); // Nothing big there: dropped.
            Assert.Equal(Partitions.RowsTable("prj_small"), Scalar(conn, "SELECT tablename FROM pg_indexes WHERE indexname = 'ix_small_title'"));
            Assert.Equal("0", Scalar(conn, $"SELECT count(*) FROM \"{Partitions.RowsTable("prj_empty")}\""));
            // New rows go to the right place, and an unknown project cannot write at all.
            Assert.Equal("1", Scalar(conn, """INSERT INTO "Records" VALUES ('prj_big', 'notes', 'b99', '{}', 1, 99, false, now(), 'x') RETURNING 1"""));
            Assert.Equal("21", Scalar(conn, $"SELECT count(*) FROM \"{Partitions.LegacyRows}\""));
            Assert.Throws<PostgresException>(() => Scalar(conn, """INSERT INTO "Records" VALUES ('prj_nobody', 'notes', 'x', '{}', 1, 1, false, now(), 'x')"""));
        }
        finally
        {
            await using (var own = new NpgsqlConnection(cs)) NpgsqlConnection.ClearPool(own); // This database's pool only.
            await using var admin = new NpgsqlConnection(cs.Replace($"Database={name}", "Database=postgres"));
            await admin.OpenAsync();
            await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }
}
