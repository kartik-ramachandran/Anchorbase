using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

public sealed class SpeedFeatureTests(TestHost host) : IClassFixture<TestHost>
{
    private async Task<TestHost.NewProject> ListingsAsync()
    {
        var p = await host.CreateProjectAsync();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "listings",
            fields = new object[]
            {
                new { name = "suburb", type = "string", required = true },
                new { name = "bedrooms", type = "integer" },
                new { name = "price", type = "number" },
                new { name = "sold", type = "boolean" },
            },
        })).EnsureSuccessStatusCode();
        return p;
    }

    [Fact]
    public async Task Indexes_are_created_listed_and_dropped_and_filters_stay_correct()
    {
        var p = await ListingsAsync();
        var url = $"/v1/projects/{p.Id}/collections/listings";
        var rows = new[]
        {
            new { suburb = "Ponsonby", bedrooms = 3, price = 1250000.5m, sold = false },
            new { suburb = "Ponsonby", bedrooms = 2, price = 990000m, sold = true },
            new { suburb = "Onehunga", bedrooms = 3, price = 850000m, sold = false },
        };
        foreach (var r in rows) (await p.Owner.PostAsJsonAsync($"{url}/records", new { data = r })).EnsureSuccessStatusCode();

        var created = await p.Owner.PostAsJsonAsync($"{url}/indexes", new { fields = new[] { "suburb", "bedrooms" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var name = (await created.Json())["name"]!.GetValue<string>();

        // Asking again returns the same index.
        var again = await (await p.Owner.PostAsJsonAsync($"{url}/indexes", new { fields = new[] { "suburb", "bedrooms" } })).Json();
        Assert.Equal(name, again["name"]!.GetValue<string>());
        Assert.Single((await (await p.Owner.GetAsync($"{url}/indexes")).Json()).AsArray());

        // Filters on indexed and unindexed fields, with typed values.
        async Task<int> Count(string q) => (await (await p.Owner.GetAsync($"{url}/records?{q}")).Json()).AsArray().Count;
        Assert.Equal(1, await Count("suburb=Ponsonby&bedrooms=3"));
        Assert.Equal(2, await Count("bedrooms=3"));
        Assert.Equal(1, await Count("sold=true"));
        Assert.Equal(1, await Count("price=990000"));
        Assert.Equal(0, await Count("suburb=Nowhere"));
        // Like PostgREST: a filter on a field that does not exist, or a value of the wrong type, is an error.
        Assert.Equal((HttpStatusCode)422, (await p.Owner.GetAsync($"{url}/records?bedrooms=three")).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await p.Owner.GetAsync($"{url}/records?colour=red")).StatusCode);

        // Bad requests and non-admins are refused.
        Assert.Equal((HttpStatusCode)422, (await p.Owner.PostAsJsonAsync($"{url}/indexes", new { fields = new[] { "colour" } })).StatusCode);
        var agent = await host.CreateAgentAsync(p, new { name = "a", kind = "agent", grants = new[] { new { collection = "*", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync($"{url}/indexes", new { fields = new[] { "suburb" } })).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await p.Owner.DeleteAsync($"{url}/indexes/{name}")).StatusCode);
        Assert.Empty((await (await p.Owner.GetAsync($"{url}/indexes")).Json()).AsArray());
        Assert.Equal(1, await Count("suburb=Ponsonby&bedrooms=3"));

        var actions = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit")).Json()).AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("index.created", actions);
        Assert.Contains("index.dropped", actions);
    }

    [Fact]
    public async Task A_burst_of_good_and_bad_writes_keeps_the_good_ones_and_the_chain()
    {
        var p = await ListingsAsync();
        var url = $"/v1/projects/{p.Id}/collections/listings/records";

        // 60 writes at once: every third is invalid. The invalid ones must not undo the valid ones in the same group.
        var results = await Task.WhenAll(Enumerable.Range(0, 60).Select(i => i % 3 == 0
            ? p.Owner.PostAsJsonAsync(url, new { id = $"bad{i}", data = new { suburb = 42 } })
            : p.Owner.PostAsJsonAsync(url, new { id = $"ok{i}", data = new { suburb = "Grey Lynn", bedrooms = i } })));

        Assert.Equal(40, results.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(20, results.Count(r => r.StatusCode == (HttpStatusCode)422));

        var all = await (await p.Owner.GetAsync($"{url}?limit=1000")).Json();
        Assert.Equal(40, all.AsArray().Count);
        var seqs = all.AsArray().Select(r => r!["seq"]!.GetValue<long>()).ToList();
        Assert.Equal(seqs.Count, seqs.Distinct().Count());

        // A duplicate id in the same burst: exactly one wins.
        var dupes = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ =>
            p.Owner.PostAsJsonAsync(url, new { id = "same", data = new { suburb = "Herne Bay" } })));
        Assert.Equal(1, dupes.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(9, dupes.Count(r => r.StatusCode == HttpStatusCode.Conflict));

        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_revoked_key_stops_working_at_once_despite_the_cache()
    {
        var p = await ListingsAsync();
        var res = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys", new { name = "short-lived", kind = "agent", grants = new[] { new { collection = "*", read = true } } });
        var created = await res.Json();
        var agent = host.As(created["secret"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"/v1/projects/{p.Id}/collections")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"/v1/projects/{p.Id}/collections")).StatusCode); // now cached

        (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}/keys/{created["key"]!["id"]!.GetValue<string>()}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync($"/v1/projects/{p.Id}/collections")).StatusCode);
    }
}
