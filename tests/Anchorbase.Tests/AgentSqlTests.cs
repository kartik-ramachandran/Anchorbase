using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>SQL for agents: PostgreSQL itself holds them to their grants, through a schema of views made for each key.</summary>
public sealed class AgentSqlTests(TestHost host) : IClassFixture<TestHost>
{
    private static async Task<JsonNode> RunAsync(HttpClient c, string projectId, string sql)
    {
        var res = await c.PostAsJsonAsync($"/v1/projects/{projectId}/sql", new { query = sql });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return Assert.Single((await res.Json())["results"]!.AsArray())!;
    }

    [Fact]
    public async Task An_agent_reads_with_sql_only_what_its_grant_shows_it()
    {
        var p = await host.CreateProjectAsync("Agent sql");
        var api = $"/v1/projects/{p.Id}";
        await p.Owner.PostAsJsonAsync($"{api}/collections", new
        {
            name = "invoices",
            fields = new object[] { new { name = "customer", type = "string" }, new { name = "region", type = "string" }, new { name = "total", type = "number" }, new { name = "notes", type = "string" } },
        });
        await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "payroll", fields = new object[] { new { name = "salary", type = "number" } } });
        foreach (var (id, customer, region, total) in new[] { ("i1", "Kauri Hardware", "nz", 120), ("i2", "Tasman Freight", "nz", 80), ("i3", "Harbour Bakery", "au", 300) })
            (await p.Owner.PostAsJsonAsync($"{api}/collections/invoices/records", new { id, data = new { customer, region, total, notes = $"private note {id}" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{api}/collections/payroll/records", new { id = "s1", data = new { salary = 99000 } })).EnsureSuccessStatusCode();

        var created = await (await p.Owner.PostAsJsonAsync($"{api}/keys", new
        {
            name = "collections bot", kind = "agent",
            grants = new[] { new { collection = "invoices", read = true, fields = new[] { "customer", "region", "total" }, masked = new[] { "total" }, rows = "region=eq.nz" } },
        })).Json();
        var agent = host.As(created["secret"]!.GetValue<string>());
        var keyId = created["key"]!["id"]!.GetValue<string>();

        if (!TestHost.OnPostgres)
        {
            Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync($"{api}/sql", new { query = "select 1" })).StatusCode);
            return;
        }

        // Only its rows, without the field it may not see, with the masked one masked. All of PostgreSQL works on top.
        var read = await RunAsync(agent, p.Id, "select * from invoices order by _id");
        Assert.Null(read["error"]);
        var columns = read["columns"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("notes", columns);
        Assert.Contains("customer", columns);
        var rows = read["rows"]!.AsArray();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, r => Assert.Equal("•••", r![columns.IndexOf("total")]!.GetValue<string>()));
        Assert.DoesNotContain("Harbour", read.ToJsonString());
        var counted = await RunAsync(agent, p.Id, "select region, count(*) as n from invoices group by region");
        Assert.Equal("nz", Assert.Single(counted["rows"]!.AsArray())![0]!.GetValue<string>());

        // Other tables, the silver schema itself, and Anchorbase's own tables are out of reach.
        Assert.Contains("does not exist", (await RunAsync(agent, p.Id, "select * from payroll"))["error"]!.GetValue<string>());
        var schema = (await (await p.Owner.GetAsync($"{api}/silver")).Json())["schema"]!.GetValue<string>();
        Assert.Contains("permission denied", (await RunAsync(agent, p.Id, $"select * from \"{schema}\".invoices"))["error"]!.GetValue<string>());
        Assert.Contains("permission denied", (await RunAsync(agent, p.Id, "select * from public.\"Records\""))["error"]!.GetValue<string>());
        // Leaning on a hidden column through the view is refused too.
        Assert.NotNull((await RunAsync(agent, p.Id, "select notes from invoices"))["error"]);

        // Writes go through submit_change.
        Assert.Contains("submit_change", (await RunAsync(agent, p.Id, "update invoices set customer = 'x'"))["error"]!.GetValue<string>());

        // A changed grant is followed at the next query.
        (await p.Owner.PatchAsJsonAsync($"{api}/keys/{keyId}", new { grants = new[] { new { collection = "invoices", read = true, rows = "region=eq.au" } } })).EnsureSuccessStatusCode();
        await Task.Delay(TimeSpan.FromSeconds(11)); // Keys are remembered for up to 10 seconds.
        var after = await RunAsync(agent, p.Id, "select customer, total from invoices");
        Assert.Equal("Harbour Bakery", Assert.Single(after["rows"]!.AsArray())![0]!.GetValue<string>());

        // Over MCP too.
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "run_sql", arguments = new { query = "select count(*) from invoices" } } }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var body = await (await agent.SendAsync(request)).Content.ReadAsStringAsync();
        Assert.DoesNotContain("\"isError\":true", body);
        Assert.Contains("rows", body);
    }
}
