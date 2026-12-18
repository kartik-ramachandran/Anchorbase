using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>Idempotency keys, keyset paging and embedded related rows on the REST API.</summary>
public sealed class RestExtrasTests(TestHost host) : IClassFixture<TestHost>
{
    private static string Rows(TestHost.NewProject p, string table) => $"/v1/projects/{p.Id}/collections/{table}/records";

    private static async Task<TestHost.NewProject> BillingAsync(TestHost host)
    {
        var p = await host.CreateProjectAsync("REST extras");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "customers", fields = new object[] { new { name = "name", type = "string" } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "invoices", fields = new object[] { new { name = "customer_id", type = "string", references = "customers" }, new { name = "total", type = "number" } },
        })).EnsureSuccessStatusCode();
        return p;
    }

    private static HttpRequestMessage Post(string url, object body, string key)
    {
        var m = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        m.Headers.Add("Idempotency-Key", key);
        return m;
    }

    [Fact]
    public async Task A_write_with_an_idempotency_key_happens_once()
    {
        var p = await BillingAsync(host);
        var first = await p.Owner.SendAsync(Post(Rows(p, "customers"), new { id = "c1", data = new { name = "Acme" } }, "create-c1"));
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var seq = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json())["lastSeq"]!.GetValue<long>();

        // The retry gets the same answer, marked as a replay; nothing is written again.
        var again = await p.Owner.SendAsync(Post(Rows(p, "customers"), new { id = "c1", data = new { name = "Acme" } }, "create-c1"));
        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
        Assert.Equal("true", again.Headers.GetValues("Idempotent-Replayed").Single());
        Assert.Equal(await first.Content.ReadAsStringAsync(), await again.Content.ReadAsStringAsync());
        Assert.Equal(seq, (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json())["lastSeq"]!.GetValue<long>());

        // The same key for something else is refused; another caller's same key is their own.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.SendAsync(Post(Rows(p, "customers"), new { id = "c2", data = new { name = "Other" } }, "create-c1"))).StatusCode);
        var agent = await host.CreateAgentAsync(p, new { name = "agent", kind = "agent", grants = new[] { new { collection = "customers", read = true, write = true, requireApproval = false } } });
        Assert.Equal(HttpStatusCode.Created, (await agent.SendAsync(Post(Rows(p, "customers"), new { id = "c3", data = new { name = "Third" } }, "create-c1"))).StatusCode);

        // A refusal is remembered too: retrying a bad request gives the same refusal.
        var bad = await p.Owner.SendAsync(Post(Rows(p, "customers"), new { id = "c4", data = new { nope = 1 } }, "bad-1"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        Assert.Equal("true", (await p.Owner.SendAsync(Post(Rows(p, "customers"), new { id = "c4", data = new { nope = 1 } }, "bad-1"))).Headers.GetValues("Idempotent-Replayed").Single());
    }

    [Fact]
    public async Task Keyset_pages_follow_a_cursor_and_are_not_shifted_by_new_rows()
    {
        var p = await BillingAsync(host);
        (await p.Owner.PostAsJsonAsync(Rows(p, "customers"), new { id = "c1", data = new { name = "Acme" } })).EnsureSuccessStatusCode();
        var changes = Enumerable.Range(1, 25).Select(i => (object)new { collection = "invoices", operation = "create", id = $"i{i:D2}", data = new { customer_id = "c1", total = i % 5 * 10 } }).ToArray();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/sync/push", new { changes })).EnsureSuccessStatusCode();

        var seen = new List<string>();
        var url = $"{Rows(p, "invoices")}?order=total.desc&limit=10";
        var pages = 0;
        while (url is not null)
        {
            var res = await p.Owner.GetAsync(url);
            res.EnsureSuccessStatusCode();
            var rows = (await res.Json()).AsArray();
            seen.AddRange(rows.Select(r => r!["id"]!.GetValue<string>()));
            pages++;
            if (pages == 1)
            {
                // A new row that sorts first arrives after the first page: offset paging would repeat a row; a cursor does not.
                (await p.Owner.PostAsJsonAsync(Rows(p, "invoices"), new { id = "i99", data = new { customer_id = "c1", total = 1000 } })).EnsureSuccessStatusCode();
            }

            url = res.Headers.TryGetValues("Next-Cursor", out var next) ? $"{Rows(p, "invoices")}?order=total.desc&limit=10&after={next.Single()}" : null;
        }

        Assert.Equal(3, pages);
        Assert.Equal(25, seen.Count);
        Assert.Equal(25, seen.Distinct().Count());
        Assert.DoesNotContain("i99", seen);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.GetAsync($"{Rows(p, "invoices")}?after=not-a-cursor")).StatusCode);
        var cursor = (await p.Owner.GetAsync($"{Rows(p, "invoices")}?order=total.desc&limit=10")).Headers.GetValues("Next-Cursor").Single();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.GetAsync($"{Rows(p, "invoices")}?order=total.asc&after={cursor}")).StatusCode);
    }

    [Fact]
    public async Task Related_rows_are_embedded_both_ways_as_the_caller_may_see_them()
    {
        var p = await BillingAsync(host);
        (await p.Owner.PostAsJsonAsync(Rows(p, "customers"), new { id = "c1", data = new { name = "Acme" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(Rows(p, "customers"), new { id = "c2", data = new { name = "Other" } })).EnsureSuccessStatusCode();
        foreach (var (id, customer, total) in new[] { ("i1", "c1", 10), ("i2", "c1", 20), ("i3", "c2", 30) })
            (await p.Owner.PostAsJsonAsync(Rows(p, "invoices"), new { id, data = new { customer_id = customer, total } })).EnsureSuccessStatusCode();

        var invoices = (await (await p.Owner.GetAsync($"{Rows(p, "invoices")}?order=id&embed=customer_id")).Json()).AsArray();
        Assert.Equal("Acme", invoices[0]!["embedded"]!["customer_id"]!["data"]!["name"]!.GetValue<string>());
        Assert.Equal("Other", invoices[2]!["embedded"]!["customer_id"]!["data"]!["name"]!.GetValue<string>());

        var customers = (await (await p.Owner.GetAsync($"{Rows(p, "customers")}?order=id&embed=invoices.customer_id")).Json()).AsArray();
        Assert.Equal(["i1", "i2"], customers[0]!["embedded"]!["invoices.customer_id"]!.AsArray().Select(r => r!["id"]!.GetValue<string>()));
        Assert.Single(customers[1]!["embedded"]!["invoices.customer_id"]!.AsArray());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.GetAsync($"{Rows(p, "invoices")}?embed=total")).StatusCode);

        // A key that may read invoices but not customers cannot reach customers through an embed.
        var agent = await host.CreateAgentAsync(p, new { name = "agent", kind = "agent", grants = new[] { new { collection = "invoices", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"{Rows(p, "invoices")}?embed=customer_id")).StatusCode);
    }

    [Fact]
    public async Task The_studio_search_finds_tables_and_rows_in_any_case()
    {
        using var host = new TestHost();
        var p = await host.CreateProjectAsync("Search");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "customers", fields = new object[] { new { name = "name", type = "string" }, new { name = "city", type = "string" } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/customers/records", new { id = "c-100", data = new { name = "Harbour Freight 50%", city = "Wellington" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/customers/records", new { id = "c-200", data = new { name = "Kauri Supplies", city = "Auckland" } })).EnsureSuccessStatusCode();

        var found = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/search?q=WELLING")).Json();
        var row = Assert.Single(found["rows"]!.AsArray());
        Assert.Equal("c-100", row!["id"]!.GetValue<string>());
        Assert.Equal("city: Wellington", row["snippet"]!.GetValue<string>());
        Assert.Equal("customers", (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/search?q=custom")).Json())["tables"]![0]!["name"]!.GetValue<string>());
        Assert.Equal("c-200", (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/search?q=c-2")).Json())["rows"]![0]!["id"]!.GetValue<string>());
        // Wildcards are searched for, not used: only the row that has "0%" in it.
        Assert.Single((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/search?q=0%25")).Json())["rows"]!.AsArray());

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.GetAsync($"/v1/projects/{p.Id}/search?q=a")).StatusCode);
        var agent = await host.CreateAgentAsync(p, new { name = "agent", kind = "agent", grants = new[] { new { collection = "customers", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"/v1/projects/{p.Id}/search?q=Wellington")).StatusCode);
    }
}
