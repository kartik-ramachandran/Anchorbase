using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Npgsql;

namespace Anchorbase.Tests;

/// <summary>An organisation's limits, database servers for projects of their own, and a database that knows its region.</summary>
public sealed class CapacityTests
{
    private static TestHost Host()
    {
        var host = new TestHost();
        host.Settings["Anchorbase:Regions:nz-north"] = "http://nz.test";
        host.Settings["Anchorbase:Regions:au-east"] = "http://au.test";
        return host;
    }

    [Fact]
    public async Task An_organisations_limits_hold_its_projects_rows_files_and_regions()
    {
        using var host = Host();
        var (browser, orgId) = await host.SignUpAsync($"q{Guid.NewGuid():N}"[..12] + "@limits.test", "Tight Ltd");
        var admin = host.As(TestHost.AdminKey);

        // Only the platform admin sets limits, and only to regions that exist.
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PutAsJsonAsync($"/v1/admin/orgs/{orgId}/limits", new { maxProjects = 50 })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync($"/v1/admin/orgs/{orgId}/limits", new { allowedRegions = new[] { "mars-1" } })).StatusCode);
        (await admin.PutAsJsonAsync($"/v1/admin/orgs/{orgId}/limits", new
        {
            allowedRegions = new[] { "nz-north" }, maxProjects = 1, maxRowsPerProject = 3, maxStorageBytesPerProject = 16,
        })).EnsureSuccessStatusCode();
        var limits = await (await admin.GetAsync($"/v1/admin/orgs/{orgId}/limits")).Json();
        Assert.Equal("nz-north", limits["allowedRegions"]![0]!.GetValue<string>());

        // Regions: the data stays where the organisation promised.
        var away = await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Sydney", region = "au-east" });
        Assert.Equal(HttpStatusCode.Forbidden, away.StatusCode);
        Assert.Equal("region_not_allowed", (await away.Json())["error"]!.GetValue<string>());

        // Projects.
        var created = await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Ledger" });
        created.EnsureSuccessStatusCode();
        var projectId = (await created.Json())["id"]!.GetValue<string>();
        var second = await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Another" });
        Assert.Equal(HttpStatusCode.Forbidden, second.StatusCode);
        Assert.Equal("quota", (await second.Json())["error"]!.GetValue<string>());

        // Rows: updates go through at the limit, new rows do not.
        var api = $"/v1/projects/{projectId}";
        (await browser.PostAsJsonAsync($"{api}/collections", new { name = "invoices", fields = new object[] { new { name = "total", type = "number" } } })).EnsureSuccessStatusCode();
        for (var i = 1; i <= 3; i++)
            (await browser.PostAsJsonAsync($"{api}/collections/invoices/records", new { id = $"i{i}", data = new { total = i * 100 } })).EnsureSuccessStatusCode();
        var fourth = await browser.PostAsJsonAsync($"{api}/collections/invoices/records", new { id = "i4", data = new { total = 400 } });
        Assert.Equal(HttpStatusCode.Forbidden, fourth.StatusCode);
        Assert.Contains("limit is 3", (await fourth.Json())["message"]!.GetValue<string>());
        (await browser.PatchAsJsonAsync($"{api}/collections/invoices/records/i1", new { data = new { total = 150 } })).EnsureSuccessStatusCode();

        // Files: an upload past the bytes allowed is refused and leaves nothing behind.
        (await browser.PostAsJsonAsync($"{api}/buckets", new { name = "docs" })).EnsureSuccessStatusCode();
        static ByteArrayContent Text(string s) { var c = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(s)); c.Headers.ContentType = new MediaTypeHeaderValue("text/plain"); return c; }
        Assert.Equal(HttpStatusCode.Created, (await browser.PutAsync($"{api}/buckets/docs/files/a.txt", Text("twelve bytes"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await browser.PutAsync($"{api}/buckets/docs/files/b.txt", Text("eight b!"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"{api}/buckets/docs/files/b.txt")).StatusCode);

        var usage = await (await browser.GetAsync($"{api}/usage")).Json();
        Assert.Equal(3, usage["rows"]!.GetValue<long>());
        Assert.Equal(3, usage["maxRows"]!.GetValue<long>());
        Assert.Equal(12, usage["storageBytes"]!.GetValue<long>());

        // Raising the limit takes effect at once.
        (await admin.PutAsJsonAsync($"/v1/admin/orgs/{orgId}/limits", new { maxRowsPerProject = 10 })).EnsureSuccessStatusCode();
        (await browser.PostAsJsonAsync($"{api}/collections/invoices/records", new { id = "i4", data = new { total = 400 } })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Created, (await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Another" })).StatusCode);
    }

    [Fact]
    public void A_server_pointed_at_another_regions_database_refuses_to_start()
    {
        using var nz = new TestHost();
        _ = nz.Services; // Starts, and writes nz-north into its database.
        using var wrong = new TestHost { SharedWith = nz, Region = "au-east" };
        var e = Assert.ThrowsAny<Exception>(() => wrong.Services);
        Assert.Contains("belongs to region 'nz-north'", Flatten(e));
    }

    private static string Flatten(Exception e) => e.InnerException is null ? e.Message : e.Message + " | " + Flatten(e.InnerException);

    [Fact]
    public async Task Database_servers_are_the_platform_admins_and_need_postgres()
    {
        using var host = new TestHost();
        var p = await host.CreateProjectAsync("Servers");
        var body = new { name = "big-one", host = "127.0.0.1", port = 5432, adminUsername = "postgres", adminPassword = "x" };
        Assert.Equal(HttpStatusCode.Forbidden, (await p.Owner.PostAsJsonAsync("/v1/admin/servers", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await p.Owner.GetAsync("/v1/admin/servers")).StatusCode);
        if (TestHost.OnPostgres) return; // The PostgreSQL test below covers the rest.
        Assert.Equal(HttpStatusCode.Conflict, (await host.As(TestHost.AdminKey).PostAsJsonAsync("/v1/admin/servers", body)).StatusCode);
    }

    [Fact]
    public async Task A_project_can_live_on_a_database_server_of_its_own()
    {
        if (!TestHost.OnPostgres) return; // Needs a PostgreSQL server to register.
        using var host = new TestHost();
        var admin = host.As(TestHost.AdminKey);
        var pg = new NpgsqlConnectionStringBuilder(Environment.GetEnvironmentVariable("ANCHORBASE_TEST_PG"));

        var wrong = await admin.PostAsJsonAsync("/v1/admin/servers", new { name = "dedicated-1", host = pg.Host, port = pg.Port, adminUsername = pg.Username, adminPassword = "not-the-password", sslMode = "disable" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);

        var added = await admin.PostAsJsonAsync("/v1/admin/servers", new { name = "dedicated-1", host = pg.Host, port = pg.Port, adminUsername = pg.Username, adminPassword = pg.Password, sslMode = "disable" });
        Assert.Equal(HttpStatusCode.Created, added.StatusCode);
        var listed = (await (await admin.GetAsync("/v1/admin/servers")).Json()).AsArray();
        Assert.DoesNotContain(pg.Password!, listed.ToJsonString());

        Assert.Equal(422, (int)(await admin.PostAsJsonAsync("/v1/projects", new { name = "Nowhere", server = "no-such" })).StatusCode);
        var res = await admin.PostAsJsonAsync("/v1/projects", new { name = "Own server", server = "dedicated-1" });
        res.EnsureSuccessStatusCode();
        var created = await res.Json();
        var id = created["project"]!["id"]!.GetValue<string>();
        var owner = host.As(created["ownerKey"]!["secret"]!.GetValue<string>());
        (await owner.PostAsJsonAsync($"/v1/projects/{id}/collections", new { name = "invoices", fields = new object[] { new { name = "total", type = "number" } } })).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync($"/v1/projects/{id}/collections/invoices/records", new { id = "i1", data = new { total = 120 } })).EnsureSuccessStatusCode();

        string? database = null;
        host.WithDb(db => database = db.ProjectPlacements.Single(x => x.ProjectId == id).Database);
        Assert.NotNull(database);
        Assert.Equal(1, (await (await admin.GetAsync("/v1/admin/servers")).Json()).AsArray().Single()!["projects"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.Conflict, (await admin.DeleteAsync("/v1/admin/servers/dedicated-1")).StatusCode);

        // Deleting the project drops its database on that server; then the server can go.
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"/v1/projects/{id}?confirm=Own%20server")).StatusCode);
        await using (var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(pg.ConnectionString) { Database = "postgres" }.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE datname = @n", conn);
            cmd.Parameters.AddWithValue("n", database!);
            Assert.Equal(0L, (long)(await cmd.ExecuteScalarAsync())!);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync("/v1/admin/servers/dedicated-1")).StatusCode);
    }
}
