using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>Gold tables over joins: invoices grouped by their customer's region, kept right as either table changes.</summary>
public sealed class GoldJoinTests(TestHost host) : IClassFixture<TestHost>
{
    private static async Task<JsonNode> OkAsync(HttpResponseMessage res)
    {
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Json();
    }

    [Fact]
    public async Task A_gold_table_groups_invoices_by_their_customers_region_and_follows_both_tables()
    {
        var p = await host.CreateProjectAsync("Gold joins");
        var api = $"/v1/projects/{p.Id}";
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "customers", fields = new object[] { new { name = "name", type = "string" }, new { name = "region", type = "string" } } }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections", new
        {
            name = "invoices", fields = new object[] { new { name = "customer", type = "string", references = "customers" }, new { name = "total", type = "number" } },
        }));
        foreach (var (id, name, region) in new[] { ("c1", "Kauri Hardware", "nz"), ("c2", "Tasman Freight", "nz"), ("c3", "Harbour Bakery", "au") })
            await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/customers/records", new { id, data = new { name, region } }));
        foreach (var (id, customer, total) in new[] { ("i1", "c1", 120), ("i2", "c2", 80), ("i3", "c3", 300), ("i4", "c1", 50) })
            await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/invoices/records", new { id, data = new { customer, total } }));

        // A join on a field that is not there, or to a table that is not there, is refused.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PostAsJsonAsync($"{api}/gold", new
        {
            name = "bad", definition = new { source = "invoices", joins = new[] { new { field = "client", table = "customers" } }, groupBy = new[] { "client.region" }, measures = new[] { new { name = "n", op = "count" } } },
        })).StatusCode);

        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/gold", new
        {
            name = "revenue_by_region",
            definition = new
            {
                source = "invoices", joins = new[] { new { field = "customer", table = "customers" } }, groupBy = new[] { "customer.region" },
                measures = new object[] { new { name = "invoices", op = "count" }, new { name = "revenue", op = "sum", field = "total" } },
            },
        }));

        async Task<Dictionary<string, (long Invoices, decimal Revenue)>> ReadAsync()
        {
            var read = await OkAsync(await p.Owner.GetAsync($"{api}/gold/revenue_by_region?refresh=true&order=customer.region.desc"));
            return read["rows"]!.AsArray().ToDictionary(r => r!["customer.region"]!.GetValue<string>(),
                r => (r!["invoices"]!.GetValue<long>(), r["revenue"]!.GetValue<decimal>()));
        }

        var first = await ReadAsync();
        Assert.Equal((3L, 250m), first["nz"]);
        Assert.Equal((1L, 300m), first["au"]);

        // A customer moving region moves their invoices; a new invoice lands in its customer's region.
        await OkAsync(await p.Owner.PatchAsJsonAsync($"{api}/collections/customers/records/c2", new { data = new { region = "au" } }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/invoices/records", new { id = "i5", data = new { customer = "c3", total = 20 } }));
        var after = await ReadAsync();
        Assert.Equal((2L, 170m), after["nz"]);
        Assert.Equal((3L, 400m), after["au"]);

        // Checked against the audit chain, with the join worked out from the chain too.
        Assert.True((await OkAsync(await p.Owner.GetAsync($"{api}/gold/revenue_by_region/verify")))["valid"]!.GetValue<bool>());

        // Reading it needs access to both tables.
        var invoicesOnly = await host.CreateAgentAsync(p, new { name = "invoices only", kind = "agent", grants = new[] { new { collection = "invoices", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await invoicesOnly.GetAsync($"{api}/gold/revenue_by_region")).StatusCode);
        Assert.DoesNotContain("revenue_by_region", await invoicesOnly.GetStringAsync($"{api}/gold"));
        var both = await host.CreateAgentAsync(p, new { name = "both", kind = "agent", grants = new[] { new { collection = "invoices", read = true }, new { collection = "customers", read = true } } });
        Assert.Equal(HttpStatusCode.OK, (await both.GetAsync($"{api}/gold/revenue_by_region")).StatusCode);
    }
}
