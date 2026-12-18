using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>A sync push commits together, but each change keeps its own outcome and sees the ones before it.</summary>
public sealed class PushTests(TestHost host) : IClassFixture<TestHost>
{
    [Fact]
    public async Task A_push_is_one_commit_with_an_outcome_per_change_in_order()
    {
        var p = await host.CreateProjectAsync("Push");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "owners", fields = new object[] { new { name = "name", type = "string", required = true } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "pets", fields = new object[] { new { name = "name", type = "string", required = true }, new { name = "owner", type = "string", references = "owners" } },
        })).EnsureSuccessStatusCode();
        var head = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json())["lastSeq"]!.GetValue<long>();

        var changes = new object[]
        {
            new { collection = "owners", operation = "create", id = "o1", data = new { name = "Aroha" } },
            new { collection = "pets", operation = "create", id = "p1", data = new { name = "Rua", owner = "o1" } },     // Parent made just above.
            new { collection = "pets", operation = "create", id = "p2", data = new { name = 7 } },                        // Invalid: stops nothing else.
            new { collection = "pets", operation = "create", id = "p3", data = new { name = "Tama", owner = "nobody" } }, // Dangling reference.
            new { collection = "pets", operation = "update", id = "p1", data = new { name = "Rua II" } },                 // Same row again.
            new { collection = "owners", operation = "create", id = "o2", data = new { name = "Mere" } },
        };
        var res = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/sync/push", new { changes })).Json();
        var statuses = res["results"]!.AsArray().Select(r => r!["status"]!.GetValue<string>()).ToList();
        Assert.Equal(["applied", "applied", "invalid", "invalid", "applied", "applied"], statuses);

        var pet = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/pets/records/p1")).Json();
        Assert.Equal("Rua II", pet["data"]!["name"]!.GetValue<string>());
        Assert.Equal(2, pet["version"]!.GetValue<long>());

        // In order in the audit log, and the chain holds.
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?after={head}")).Json()).AsArray();
        Assert.Equal(["o1", "p1", "p1", "o2"], audit.Select(e => e!["recordId"]!.GetValue<string>()));
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_large_push_is_loaded_in_bulk_and_reads_back_exactly()
    {
        var p = await host.CreateProjectAsync("Bulk");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "sales", fields = new object[] { new { name = "region", type = "string", required = true }, new { name = "amount", type = "integer" }, new { name = "note", type = "string" } },
        })).EnsureSuccessStatusCode();
        var changes = Enumerable.Range(0, 300).Select(i => new
        {
            collection = "sales", operation = "create", id = $"s{i:D3}",
            data = (object)(i % 2 == 0 ? new { region = "Northland", amount = 9_000 + i, note = $"row {i} é \"quoted\"" } : new { region = "Waikato", amount = 10_000 + i, note = (string?)null }),
        }).ToArray();
        var res = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/sync/push", new { changes })).Json();
        Assert.All(res["results"]!.AsArray(), r => Assert.Equal("applied", r!["status"]!.GetValue<string>()));

        var all = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/sales/records?limit=1000")).Json()).AsArray();
        Assert.Equal(300, all.Count);
        var s2 = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/sales/records/s002")).Json();
        Assert.Equal("row 2 é \"quoted\"", s2["data"]!["note"]!.GetValue<string>());
        Assert.Equal(9_002, s2["data"]!["amount"]!.GetValue<long>());

        // The chain verifies, history reads, and the rows can be changed afterwards.
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());
        Assert.Single((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/sales/records/s150/history")).Json()).AsArray());
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/sales/records/s150", new { data = new { amount = 1 } })).EnsureSuccessStatusCode();
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());

        if (TestHost.OnPostgres)
        {
            var sql = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/silver/sql", new { query = "select count(*), sum(amount) from sales" })).Json();
            Assert.Equal(300, sql["rows"]![0]![0]!.GetValue<long>());
        }
    }
}
