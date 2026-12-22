using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>
/// A real host on a throwaway database, one per test class. Set ANCHORBASE_TEST_PG to a PostgreSQL
/// connection string (without Database=) to run on PostgreSQL; otherwise a temporary SQLite file.
/// </summary>
public sealed class TestHost : WebApplicationFactory<Program>
{
    public const string AdminKey = "test-admin-key";
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"anchorbase-test-{Guid.NewGuid():N}.db");
    private static readonly string? PgBase = Environment.GetEnvironmentVariable("ANCHORBASE_TEST_PG");
    private readonly string _pgDatabase = $"ab_test_{Guid.NewGuid():N}";
    public readonly string StorageRoot = Path.Combine(Path.GetTempPath(), $"anchorbase-files-{Guid.NewGuid():N}");

    public static bool OnPostgres => !string.IsNullOrWhiteSpace(PgBase);

    public string ConnectionString => SharedWith?.ConnectionString ?? (OnPostgres
        ? $"{PgBase!.TrimEnd(';')};Database={_pgDatabase};Maximum Pool Size=20" // Many test hosts share one server: keep each pool small.
        : $"Data Source={_dbPath}");

    /// <summary>Another host whose database this one uses: two servers of one region.</summary>
    public TestHost? SharedWith { get; init; }

    /// <summary>Another host whose database is this one's control plane: two regions under one control plane.</summary>
    public TestHost? ControlFrom { get; init; }

    public string Region { get; init; } = "nz-north";

    /// <summary>More settings, e.g. Anchorbase:Regions:au-east.</summary>
    public Dictionary<string, string> Settings { get; } = new();

    /// <summary>Keeps Data Protection keys in a folder rather than the control plane.</summary>
    public bool KeysOnDisk { get; init; } = true;

    protected override void ConfigureWebHost(Microsoft.AspNetCore.Hosting.IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Anchorbase", ConnectionString);
        if (ControlFrom is not null) builder.UseSetting("ConnectionStrings:Control", ControlFrom.ConnectionString);
        builder.UseSetting("Anchorbase:Region", Region);
        builder.UseSetting("Anchorbase:AdminKey", AdminKey);
        builder.UseSetting("Anchorbase:StorageRoot", StorageRoot);
        builder.UseSetting("Anchorbase:SigningKey", "test-signing-key-0123456789abcdef");
        builder.UseSetting("Anchorbase:AllowPrivateNetworkTargets", "true");
        builder.UseSetting("Anchorbase:PasswordIterations", "1000"); // Fast hashing for tests only.
        builder.UseSetting("Anchorbase:AuthRequestsPerMinute", "100000");
        if (KeysOnDisk) builder.UseSetting("Anchorbase:KeysFolder", Path.Combine(StorageRoot, "keys"));
        builder.UseSetting("Anchorbase:Smtp:OutboxFolder", Path.Combine(StorageRoot, "outbox"));
        builder.UseSetting("Anchorbase:GoldRefreshSeconds", "0"); // Tests refresh gold themselves.
        builder.UseSetting("Anchorbase:Embeddings:WorkerSeconds", "0"); // And run the embedding worker themselves.
        builder.UseSetting("Anchorbase:GovernanceWorkerSeconds", "0"); // And the governance worker (notifications, expiry, checks).
        builder.UseSetting("Anchorbase:AuditForwardSeconds", "0"); // And the SIEM forwarder.
        builder.UseSetting("Anchorbase:Streams:TriggerPollMilliseconds", "3600000"); // And functions on topics: this worker would take their messages first.
        builder.UseSetting("Anchorbase:Backups:EveryHours", "0"); // Tests back up when they mean to.
        foreach (var (key, value) in Settings) builder.UseSetting(key, value);
        builder.ConfigureTestServices(s => ExtraServices?.Invoke(s));
    }

    /// <summary>Set before the first request to swap services, e.g. where outbound HTTP goes.</summary>
    public Action<IServiceCollection>? ExtraServices { get; set; }

    public HttpClient As(string key)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        return client;
    }

    /// <summary>A browser: keeps cookies, sends the studio header, does not follow redirects.</summary>
    public HttpClient Browser()
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Anchorbase-Studio", "1");
        return client;
    }

    public void WithDb(Action<AnchorDb> act)
    {
        using var scope = Services.CreateScope();
        act(scope.ServiceProvider.GetRequiredService<AnchorDb>());
    }

    /// <summary>A project's own database (or the region's, for a project without one).</summary>
    public void WithDb(string projectId, Action<AnchorDb> act)
    {
        var databases = Services.GetRequiredService<Anchorbase.Api.Data.ProjectDatabases>();
        databases.Forget(projectId);
        using var db = databases.Open(projectId);
        act(db);
    }

    public void WithControl(Action<ControlDb> act)
    {
        using var scope = Services.CreateScope();
        act(scope.ServiceProvider.GetRequiredService<ControlDb>());
    }

    /// <summary>Signs up a person with an organisation and returns their browser and the organisation's id.</summary>
    public async Task<(HttpClient Browser, string OrgId)> SignUpAsync(string email, string org = "Acme")
    {
        var browser = Browser();
        var res = await browser.PostAsJsonAsync("/auth/signup", new { email, password = "correct horse battery staple", name = email.Split('@')[0], organization = org });
        res.EnsureSuccessStatusCode();
        var orgId = (await res.Json())["organizations"]![0]!["id"]!.GetValue<string>();
        return (browser, orgId);
    }

    public sealed record NewProject(string Id, string OwnerKey, HttpClient Owner);

    public async Task<NewProject> CreateProjectAsync(string name = "Test")
    {
        var res = await As(AdminKey).PostAsJsonAsync("/v1/projects", new { name });
        res.EnsureSuccessStatusCode();
        var body = await res.Content.ReadFromJsonAsync<JsonObject>();
        var id = body!["project"]!["id"]!.GetValue<string>();
        var key = body["ownerKey"]!["secret"]!.GetValue<string>();
        return new NewProject(id, key, As(key));
    }

    public async Task<HttpClient> CreateAgentAsync(NewProject project, object body)
    {
        var res = await project.Owner.PostAsJsonAsync($"/v1/projects/{project.Id}/keys", body);
        res.EnsureSuccessStatusCode();
        var created = await res.Content.ReadFromJsonAsync<JsonObject>();
        return As(created!["secret"]!.GetValue<string>());
    }

    protected override void Dispose(bool disposing)
    {
        if (SharedWith is not null)
        {
            // The database belongs to the other host.
            base.Dispose(disposing);
            try { Directory.Delete(StorageRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return;
        }

        if (OnPostgres)
        {
            // Roles belong to the whole server, not the database: the silver reader roles go after it.
            var roles = new List<string>();
            try
            {
                // Each project's own database first: its silver role, then the database itself.
                var own = new List<Anchorbase.Api.Domain.ProjectPlacement>();
                WithDb(db => own.AddRange(db.ProjectPlacements.Where(p => p.Kind == "database").ToList()));
                var databases = Services.GetRequiredService<Anchorbase.Api.Data.ProjectDatabases>();
                foreach (var placement in own)
                {
                    var name = placement.Database;
                    try
                    {
                        var direct = $"{PgBase!.TrimEnd(';')};Database={name}";
                        using (var pdb = new Anchorbase.Api.Data.AnchorDb(Anchorbase.Api.Data.ProjectDatabases.Options(direct)))
                            roles.AddRange(pdb.Projects.Where(p => p.SilverRole != null).Select(p => p.SilverRole!).ToList());
                        // Only this database's pools: clearing every pool would drop the connections of tests running alongside,
                        // and the churn runs Windows out of ports.
                        using (var c1 = new Npgsql.NpgsqlConnection(direct)) Npgsql.NpgsqlConnection.ClearPool(c1);
                        using (var c2 = new Npgsql.NpgsqlConnection(databases.ConnectionFor(placement))) Npgsql.NpgsqlConnection.ClearPool(c2);
                        using var conn = new Npgsql.NpgsqlConnection($"{PgBase!.TrimEnd(';')};Database=postgres");
                        conn.Open();
                        using var drop = new Npgsql.NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", conn);
                        drop.ExecuteNonQuery();
                    }
                    catch (Exception) { /* best effort */ }
                }

                WithDb(db =>
                {
                    roles.AddRange(db.Projects.Where(p => p.SilverRole != null).Select(p => p.SilverRole!).ToList());
                    db.Database.EnsureDeleted();
                });
                if (roles.Count > 0)
                {
                    using var conn = new Npgsql.NpgsqlConnection($"{PgBase!.TrimEnd(';')};Database=postgres");
                    conn.Open();
                    foreach (var role in roles)
                    {
                        using var cmd = new Npgsql.NpgsqlCommand($"DROP ROLE IF EXISTS \"{role}\"", conn);
                        cmd.ExecuteNonQuery();
                    }
                }
            }
            catch (Exception) { /* best effort */ }
        }

        base.Dispose(disposing);
        if (!OnPostgres)
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(_dbPath); } catch (IOException) { }
            // Each project's own file sits next to it, named after it.
            foreach (var file in Directory.EnumerateFiles(Path.GetDirectoryName(_dbPath)!, Path.GetFileNameWithoutExtension(_dbPath) + ".ab_*"))
            {
                try { File.Delete(file); } catch (IOException) { }
            }
        }

        try { Directory.Delete(StorageRoot, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public static class HttpExtensions
{
    public static async Task<JsonNode> Json(this HttpResponseMessage res) =>
        JsonNode.Parse(await res.Content.ReadAsStringAsync())!;

    public static Task<HttpResponseMessage> PatchAsJsonAsync(this HttpClient client, string url, object body) =>
        client.SendAsync(new HttpRequestMessage(HttpMethod.Patch, url) { Content = JsonContent.Create(body) });

    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
}
