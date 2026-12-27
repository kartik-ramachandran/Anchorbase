using System.Net;
using System.Net.Http.Json;
using Anchorbase.Api.Accounts;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Regions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>
/// Two regions, each with its own database, sharing one control plane: the shape of a deployment around the world.
/// Calls from one region to the other go through an in-memory router to the other test server.
/// </summary>
public sealed class TwoRegions : IDisposable
{
    public const string Key = "inter-region-test-key";
    public TestHost Nz { get; }
    public TestHost Au { get; }

    public TwoRegions(IReadOnlyDictionary<string, string>? settings = null)
    {
        TestHost? nz = null, au = null;
        HttpMessageHandler Route() => new Router(() => nz!, () => au!);

        nz = new TestHost
        {
            Region = "nz-north",
            KeysOnDisk = false,
            ExtraServices = s => s.AddHttpClient(RegionClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(Route),
        };
        au = new TestHost
        {
            Region = "au-east",
            KeysOnDisk = false,
            ControlFrom = nz,
            ExtraServices = s => s.AddHttpClient(RegionClient.HttpClientName).ConfigurePrimaryHttpMessageHandler(Route),
        };
        foreach (var h in new[] { nz, au })
        {
            h.Settings["Anchorbase:Regions:nz-north"] = "http://nz.test";
            h.Settings["Anchorbase:Regions:au-east"] = "http://au.test";
            h.Settings["Anchorbase:InterRegionKey"] = Key;
            foreach (var (k, v) in settings ?? new Dictionary<string, string>()) h.Settings[k] = v;
        }

        Nz = nz;
        Au = au;
        _ = Nz.Server; // NZ first: it holds the control plane.
        _ = Au.Server;
    }

    /// <summary>A browser for a region that carries a given session cookie (sessions live in the shared control plane).</summary>
    public static HttpClient Browser(TestHost host, string? cookie)
    {
        var client = host.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = false });
        client.DefaultRequestHeaders.Add("X-Anchorbase-Studio", "1");
        if (cookie is not null) client.DefaultRequestHeaders.Add("Cookie", cookie);
        return client;
    }

    /// <summary>Signs up on a region; returns the session cookie and the organisation id.</summary>
    public static async Task<(string Cookie, string OrgId)> SignUpAsync(TestHost host, string email)
    {
        var res = await Browser(host, null).PostAsJsonAsync("/auth/signup",
            new { email, password = "correct horse battery staple", name = "Mere", organization = "Tasman Traders" });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        var cookie = res.Headers.GetValues("Set-Cookie").First(c => c.StartsWith(AccountService.CookieName + "=", StringComparison.Ordinal)).Split(';')[0];
        var orgId = (await res.Json())["organizations"]![0]!["id"]!.GetValue<string>();
        return (cookie, orgId);
    }

    public void Dispose()
    {
        Au.Dispose();
        Nz.Dispose();
    }

    private sealed class Router(Func<TestHost> nz, Func<TestHost> au) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var target = request.RequestUri!.Host switch
            {
                "nz.test" => nz(),
                "au.test" => au(),
                _ => throw new HttpRequestException($"No route to {request.RequestUri.Host}"),
            };
            return new HttpMessageInvoker(target.Server.CreateHandler()).SendAsync(request, ct);
        }
    }
}

public sealed class RegionTests
{
    [Fact]
    public async Task One_sign_in_and_one_project_list_span_regions_and_data_stays_where_it_was_made()
    {
        using var r = new TwoRegions();
        var (cookie, orgId) = await TwoRegions.SignUpAsync(r.Nz, $"m{Guid.NewGuid():N}"[..12] + "@tasman.test");
        var nz = TwoRegions.Browser(r.Nz, cookie);
        var au = TwoRegions.Browser(r.Au, cookie);

        // Made from NZ: one project here, one in Australia (made by the AU deployment, in its own database).
        var auckland = await (await nz.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Auckland" })).Json();
        Assert.Equal("nz-north", auckland["region"]!.GetValue<string>());
        var sydneyRes = await nz.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Sydney", region = "au-east" });
        Assert.Equal(HttpStatusCode.Created, sydneyRes.StatusCode);
        var sydney = await sydneyRes.Json();
        Assert.Equal("au-east", sydney["region"]!.GetValue<string>());
        var sydneyId = sydney["id"]!.GetValue<string>();
        r.Au.WithDb(sydneyId, db => Assert.True(db.Projects.Any(p => p.Id == sydneyId)));
        r.Nz.WithDb(sydneyId, db => Assert.False(db.Projects.Any(p => p.Id == sydneyId)));

        // Either region lists both, and says where each lives.
        var listed = (await (await au.GetAsync($"/v1/orgs/{orgId}/projects")).Json()).AsArray();
        Assert.Equal(2, listed.Count);
        var sydneyListed = listed.Single(p => p!["id"]!.GetValue<string>() == sydneyId)!;
        Assert.True(sydneyListed["here"]!.GetValue<bool>());
        Assert.Equal("http://au.test", sydneyListed["endpoint"]!.GetValue<string>());

        // NZ refuses Sydney's data with 421 and names where to go; AU answers.
        var wrong = await nz.GetAsync($"/v1/projects/{sydneyId}/collections");
        Assert.Equal(HttpStatusCode.MisdirectedRequest, wrong.StatusCode);
        Assert.Equal("http://au.test", wrong.Headers.GetValues(ErrorResponse.RegionEndpointHeader).Single());
        var body = await wrong.Json();
        Assert.Equal("au-east", body["region"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await au.GetAsync($"/v1/projects/{sydneyId}/collections")).StatusCode);

        // A project key made in AU, used against NZ: sent to AU, not "unknown key".
        var made = await (await r.Au.As(TestHost.AdminKey).PostAsJsonAsync("/v1/projects", new { name = "Brisbane" })).Json();
        var key = made["ownerKey"]!["secret"]!.GetValue<string>();
        var keyed = await r.Nz.As(key).GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.MisdirectedRequest, keyed.StatusCode);
        Assert.Equal("http://au.test", (await keyed.Json())["endpoint"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await r.Au.As(key).GetAsync("/v1/me")).StatusCode);

        // Regions talk only with the shared key; without it the internal API does not exist.
        Assert.Equal(HttpStatusCode.NotFound, (await r.Au.CreateClient().PostAsJsonAsync("/internal/v1/projects",
            new { actorId = "x", actorName = "x", organizationId = orgId, name = "Sneaky" })).StatusCode);

        var regions = await (await r.Nz.CreateClient().GetAsync("/v1/regions")).Json();
        Assert.Equal("nz-north", regions["here"]!.GetValue<string>());
        Assert.Equal(2, regions["regions"]!.AsArray().Count);
    }

    [Fact]
    public async Task A_project_moves_region_whole_with_its_chain_and_keys_and_leaves_nothing_behind()
    {
        using var r = new TwoRegions();
        var made = await (await r.Nz.As(TestHost.AdminKey).PostAsJsonAsync("/v1/projects", new { name = "Mover" })).Json();
        var id = made["project"]!["id"]!.GetValue<string>();
        var key = made["ownerKey"]!["secret"]!.GetValue<string>();
        var nz = r.Nz.As(key);
        (await nz.PostAsync($"/v1/projects/{id}/packs/billing/install", null)).EnsureSuccessStatusCode();
        for (var i = 0; i < 3; i++)
            (await nz.PostAsJsonAsync($"/v1/projects/{id}/collections/customers/records",
                new { id = $"c{i}", data = new { name = $"Customer {i}", country = "NZ", segment = "small_business", status = "active" } })).EnsureSuccessStatusCode();
        (await nz.PostAsJsonAsync($"/v1/projects/{id}/buckets", new { name = "invoices-pdf" })).EnsureSuccessStatusCode();
        (await nz.PutAsync($"/v1/projects/{id}/buckets/invoices-pdf/files/INV-1.txt", new StringContent("invoice one"))).EnsureSuccessStatusCode();
        (await nz.PostAsJsonAsync($"/v1/projects/{id}/streams/topics", new { name = "invoices", partitions = 2 })).EnsureSuccessStatusCode();
        for (var i = 0; i < 4; i++)
            (await nz.PostAsJsonAsync($"/v1/projects/{id}/streams/topics/invoices/messages", new { key = $"c{i}", value = new { i } })).EnsureSuccessStatusCode();
        (await nz.PostAsJsonAsync($"/v1/projects/{id}/streams/groups/collections/poll", new { topics = new[] { "invoices" }, max = 1 })).EnsureSuccessStatusCode();
        var headBefore = (await (await nz.GetAsync($"/v1/projects/{id}")).Json())["lastSeq"]!.GetValue<long>();

        var moved = await nz.PostAsJsonAsync($"/v1/projects/{id}/move", new { region = "au-east" });
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());
        Assert.Equal("http://au.test", (await moved.Json())["endpoint"]!.GetValue<string>());

        // The same key works in AU; NZ sends it there.
        var au = r.Au.As(key);
        var wrong = await nz.GetAsync($"/v1/projects/{id}/collections/customers/records");
        Assert.Equal(HttpStatusCode.MisdirectedRequest, wrong.StatusCode);
        Assert.Equal("au-east", (await wrong.Json())["region"]!.GetValue<string>());
        var rows = (await (await au.GetAsync($"/v1/projects/{id}/collections/customers/records")).Json()).AsArray();
        Assert.Equal(3, rows.Count);
        Assert.Equal("invoice one", await (await au.GetAsync($"/v1/projects/{id}/buckets/invoices-pdf/files/INV-1.txt")).Content.ReadAsStringAsync());

        // Streams come too: every message, its chain intact, and the group's place.
        var stream = await (await au.GetAsync($"/v1/projects/{id}/streams/topics/invoices/verify")).Json();
        Assert.True(stream["valid"]!.GetValue<bool>(), stream.ToJsonString());
        Assert.Equal(4, stream["messages"]!.GetValue<long>());
        var group = await (await au.GetAsync($"/v1/projects/{id}/streams/groups/collections")).Json();
        Assert.Equal(4, group["lag"]!.GetValue<long>()); // Its first poll was never committed: delivered again in AU.

        // One unbroken chain: everything from NZ, then the move out and the move in.
        var verify = await (await au.GetAsync($"/v1/projects/{id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());
        Assert.Equal(headBefore + 2, verify["entries"]!.GetValue<long>());
        var actions = (await (await au.GetAsync($"/v1/projects/{id}/audit?after={headBefore}")).Json()).AsArray().Select(e => e!["action"]!.GetValue<string>());
        Assert.Equal(["project.moved_out", "project.moved_in"], actions);

        // Gold comes along as definitions and is rebuilt from the chain in AU.
        var gold = await (await au.GetAsync($"/v1/projects/{id}/gold/customers_by_segment")).Json();
        Assert.Equal(3, gold["rows"]![0]!["customers"]!.GetValue<long>());

        // Nothing of the project's data is left in NZ: its own database is gone, and the directory points the way.
        r.Nz.WithDb(id, db =>
        {
            Assert.False(db.Records.Any(x => x.ProjectId == id));
            Assert.False(db.AuditEntries.Any(x => x.ProjectId == id));
            Assert.False(db.ApiKeys.Any(x => x.ProjectId == id));
            Assert.False(db.Files.Any(x => x.ProjectId == id));
            Assert.False(db.StreamMessages.Any(x => x.ProjectId == id));
            Assert.False(db.Projects.Any(x => x.Id == id && x.MovedAt == null));
            Assert.False(db.ProjectPlacements.Any(x => x.ProjectId == id));
        });
        Assert.False(Directory.Exists(Path.Combine(r.Nz.StorageRoot, id)) && Directory.EnumerateFiles(Path.Combine(r.Nz.StorageRoot, id)).Any());
        r.Nz.WithControl(c => Assert.Equal("nz-north", c.Directory.Single(d => d.ProjectId == id).MovedFrom));
    }

    [Fact]
    public async Task A_large_project_moves_in_parts_and_takes_its_import_files_along()
    {
        // Parts of five: 40 rows, a long audit log and stream messages each go across in many requests.
        using var r = new TwoRegions(new Dictionary<string, string> { ["Anchorbase:MoveBatchSize"] = "5" });
        var made = await (await r.Nz.As(TestHost.AdminKey).PostAsJsonAsync("/v1/projects", new { name = "Big mover" })).Json();
        var id = made["project"]!["id"]!.GetValue<string>();
        var nz = r.Nz.As(made["ownerKey"]!["secret"]!.GetValue<string>());
        (await nz.PostAsJsonAsync($"/v1/projects/{id}/collections", new { name = "invoices", fields = new object[] { new { name = "total", type = "number" } } })).EnsureSuccessStatusCode();
        for (var i = 0; i < 40; i++)
            (await nz.PostAsJsonAsync($"/v1/projects/{id}/collections/invoices/records", new { id = $"i{i:D2}", data = new { total = i * 10 } })).EnsureSuccessStatusCode();
        (await nz.PostAsJsonAsync($"/v1/projects/{id}/streams/topics", new { name = "payments", partitions = 1 })).EnsureSuccessStatusCode();
        for (var i = 0; i < 12; i++)
            (await nz.PostAsJsonAsync($"/v1/projects/{id}/streams/topics/payments/messages", new { value = new { i } })).EnsureSuccessStatusCode();
        (await nz.PostAsJsonAsync($"/v1/projects/{id}/buckets", new { name = "receipts" })).EnsureSuccessStatusCode();
        (await nz.PutAsync($"/v1/projects/{id}/buckets/receipts/files/R-1.txt", new StringContent("receipt one"))).EnsureSuccessStatusCode();
        // The raw file an import came from, as the importer keeps it.
        var source = Anchorbase.Api.Import.ImportService.SourcePrefix(id) + "imp_test.csv";
        var nzBlobs = r.Nz.Services.GetRequiredService<Anchorbase.Api.Storage.IBlobStore>();
        await using (var csv = new MemoryStream("id,total\ni1,10\n"u8.ToArray())) await nzBlobs.WriteAsync(source, csv, "text/csv", CancellationToken.None);
        var headBefore = (await (await nz.GetAsync($"/v1/projects/{id}")).Json())["lastSeq"]!.GetValue<long>();

        var moved = await nz.PostAsJsonAsync($"/v1/projects/{id}/move", new { region = "au-east" });
        Assert.True(moved.StatusCode == HttpStatusCode.OK, await moved.Content.ReadAsStringAsync());

        var au = r.Au.As(made["ownerKey"]!["secret"]!.GetValue<string>());
        Assert.Equal(40, (await (await au.GetAsync($"/v1/projects/{id}/collections/invoices/records?limit=100")).Json()).AsArray().Count);
        var verify = await (await au.GetAsync($"/v1/projects/{id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());
        Assert.Equal(headBefore + 2, verify["entries"]!.GetValue<long>());
        Assert.Equal(12, (await (await au.GetAsync($"/v1/projects/{id}/streams/topics/payments/verify")).Json())["messages"]!.GetValue<long>());
        Assert.Equal("receipt one", await (await au.GetAsync($"/v1/projects/{id}/buckets/receipts/files/R-1.txt")).Content.ReadAsStringAsync());

        // The import's raw file is in AU now, and gone from NZ.
        var auBlobs = r.Au.Services.GetRequiredService<Anchorbase.Api.Storage.IBlobStore>();
        Assert.True(await auBlobs.ExistsAsync(source, CancellationToken.None));
        await using (var read = await auBlobs.OpenReadAsync(source, CancellationToken.None))
            Assert.Equal("id,total\ni1,10\n", await new StreamReader(read).ReadToEndAsync());
        Assert.False(await nzBlobs.ExistsAsync(source, CancellationToken.None));
        // Nothing is left waiting in AU's staging area.
        var staging = Path.Combine(Path.GetFullPath(r.Au.StorageRoot), ".incoming");
        Assert.True(!Directory.Exists(staging) || Directory.GetDirectories(staging).Length == 0);
    }

    [Fact]
    public async Task A_shared_gold_table_reports_across_regions_without_moving_any_rows()
    {
        using var r = new TwoRegions();
        var (cookie, orgId) = await TwoRegions.SignUpAsync(r.Nz, $"g{Guid.NewGuid():N}"[..12] + "@tasman.test");
        var nzBrowser = TwoRegions.Browser(r.Nz, cookie);
        var auBrowser = TwoRegions.Browser(r.Au, cookie);

        async Task<string> ProjectAsync(string name, string region, HttpClient browser, string[] segments)
        {
            var pid = (await (await nzBrowser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name, region })).Json())["id"]!.GetValue<string>();
            (await browser.PostAsync($"/v1/projects/{pid}/packs/billing/install", null)).EnsureSuccessStatusCode();
            var i = 0;
            foreach (var segment in segments)
                (await browser.PostAsJsonAsync($"/v1/projects/{pid}/collections/customers/records",
                    new { id = $"c{i++}", data = new { name = $"Customer {i}", segment, country = "NZ", status = "active", credit_limit = 400 } })).EnsureSuccessStatusCode();
            return pid;
        }

        var nzProject = await ProjectAsync("Auckland", "nz-north", nzBrowser, ["mid_market", "mid_market", "enterprise"]);
        var auProject = await ProjectAsync("Sydney", "au-east", auBrowser, ["small_business", "small_business", "small_business", "enterprise"]);

        // Nothing is shared until an admin says so; then only groups of two or more.
        var empty = await (await nzBrowser.GetAsync($"/v1/orgs/{orgId}/gold/customers_by_segment")).Json();
        Assert.Empty(empty["rows"]!.AsArray());
        (await nzBrowser.PutAsJsonAsync($"/v1/projects/{nzProject}/gold/customers_by_segment/sharing", new { shared = true, minGroupSize = 2 })).EnsureSuccessStatusCode();
        (await auBrowser.PutAsJsonAsync($"/v1/projects/{auProject}/gold/customers_by_segment/sharing", new { shared = true, minGroupSize = 2 })).EnsureSuccessStatusCode();

        var report = await (await nzBrowser.GetAsync($"/v1/orgs/{orgId}/gold/customers_by_segment")).Json();
        Assert.Empty(report["unreachable"]!.AsArray());
        var rows = report["rows"]!.AsArray().Select(x => x!.AsObject()).ToList();
        Assert.Equal(["mid_market", "small_business"], rows.Select(x => x["segment"]!.GetValue<string>()).Order());
        Assert.Equal("au-east", rows.Single(x => x["segment"]!.GetValue<string>() == "small_business")["_region"]!.GetValue<string>());
        Assert.Equal(3, rows.Single(x => x["segment"]!.GetValue<string>() == "small_business")["customers"]!.GetValue<long>());
        Assert.All(report["projects"]!.AsArray(), p => Assert.False(string.IsNullOrEmpty(p!["builtToHash"]!.GetValue<string>())));

        // Sharing is a decision in the project's own audit log.
        var audit = (await (await auBrowser.GetAsync($"/v1/projects/{auProject}/audit?limit=1000")).Json()).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "gold.shared");
    }
}
