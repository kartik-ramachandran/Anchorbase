using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>GraphQL aggregates, keyset cursors and batched references.</summary>
public sealed class GraphQLExtrasTests(TestHost host) : IClassFixture<TestHost>
{
    /// <summary>Customers and their invoices; invoices.customer_id references customers.</summary>
    private async Task<TestHost.NewProject> BillingAsync(string customers = "customers")
    {
        var p = await host.CreateProjectAsync("Billing");
        async Task Table(object body) => (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", body)).EnsureSuccessStatusCode();
        await Table(new
        {
            name = customers,
            fields = new object[] { new { name = "name", type = "string", required = true }, new { name = "credit_limit", type = "number" } },
        });
        await Table(new
        {
            name = "invoices",
            fields = new object[]
            {
                new { name = "customer_id", type = "string", references = customers },
                new { name = "amount", type = "number" },
                new { name = "lines", type = "integer" },
                new { name = "status", type = "string", values = new[] { "open", "paid" } },
                new { name = "due", type = "date" },
                new { name = "issued_at", type = "datetime" },
                new { name = "notes", type = "string" },
                new { name = "owner_id", type = "string" },
            },
        });

        await RowAsync(p, customers, "c1", new { name = "Harbour Supplies", credit_limit = 5000 });
        await RowAsync(p, customers, "c2", new { name = "Kauri Tools", credit_limit = 1500 });
        await RowAsync(p, customers, "c3", new { name = "Tide Freight", credit_limit = 800 });
        await RowAsync(p, "invoices", "i1", new { customer_id = "c1", amount = 120.5m, lines = 3, status = "open", due = "2026-12-01", issued_at = "2026-11-01T09:00:00Z", notes = "Rush order" });
        await RowAsync(p, "invoices", "i2", new { customer_id = "c1", amount = 99m, lines = 1, status = "paid", due = "2026-10-15", issued_at = "2026-09-15T10:30:00Z" });
        await RowAsync(p, "invoices", "i3", new { customer_id = "c2", amount = 450m, lines = 7, status = "open", due = "2027-01-20", issued_at = "2026-12-20T08:00:00Z", notes = "Net 30" });
        await RowAsync(p, "invoices", "i4", new { customer_id = "c3", amount = 15.25m, lines = 1, status = "paid", due = "2026-08-01" });
        return p;
    }

    private static async Task RowAsync(TestHost.NewProject p, string table, string id, object data) =>
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/{table}/records", new { id, data })).EnsureSuccessStatusCode();

    private static async Task<JsonNode> GqlAsync(HttpClient client, string query, object? variables = null, string path = "/graphql/v1")
    {
        var res = await client.PostAsJsonAsync(path, new { query, variables });
        Assert.True(res.StatusCode == HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await res.Json();
    }

    private static JsonNode Data(JsonNode result)
    {
        Assert.True(result["errors"] is null, $"GraphQL errors: {result["errors"]?.ToJsonString()}");
        return result["data"]!;
    }

    private static List<string> Ids(JsonNode? connection) =>
        connection!["edges"]!.AsArray().Select(e => e!["node"]!["id"]!.GetValue<string>()).ToList();

    [Fact]
    public async Task Aggregates_count_sum_average_and_find_the_smallest_and_largest()
    {
        var p = await BillingAsync();
        var d = Data(await GqlAsync(p.Owner, """
            {
              all: invoicesCollection {
                aggregate {
                  count
                  sum { amount lines }
                  avg { amount lines }
                  min { amount lines due status issued_at }
                  max { amount lines due status issued_at }
                }
              }
              open: invoicesCollection(filter: { status: { eq: "open" } }, first: 1) { totalCount aggregate { count sum { amount lines } } edges { node { id } } }
              noted: invoicesCollection(filter: { notes: { ilike: "%net%" } }) { aggregate { count sum { amount } } }
              none: invoicesCollection(filter: { lines: { gt: 100 } }) { aggregate { count sum { amount } max { due } } }
              customer: customers(id: "c1") { invoicesCollection { aggregate { count max { amount } } } }
            }
            """));

        var all = d["all"]!["aggregate"]!;
        Assert.Equal(4, all["count"]!.GetValue<int>());
        Assert.Equal(684.75m, all["sum"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(12, all["sum"]!["lines"]!.GetValue<long>());
        Assert.Equal(171.1875m, all["avg"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(3m, all["avg"]!["lines"]!.GetValue<decimal>());
        Assert.Equal(15.25m, all["min"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(450m, all["max"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(1, all["min"]!["lines"]!.GetValue<long>());
        Assert.Equal("2026-08-01", all["min"]!["due"]!.GetValue<string>());
        Assert.Equal("2027-01-20", all["max"]!["due"]!.GetValue<string>());
        Assert.Equal("open", all["min"]!["status"]!.GetValue<string>());
        Assert.Equal("paid", all["max"]!["status"]!.GetValue<string>());
        Assert.StartsWith("2026-09-15T10:30:00", all["min"]!["issued_at"]!.GetValue<string>());
        Assert.StartsWith("2026-12-20T08:00:00", all["max"]!["issued_at"]!.GetValue<string>());

        // Over the filter, not just the page.
        Assert.Equal(2, d["open"]!["aggregate"]!["count"]!.GetValue<int>());
        Assert.Equal(570.5m, d["open"]!["aggregate"]!["sum"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(10, d["open"]!["aggregate"]!["sum"]!["lines"]!.GetValue<long>());
        Assert.Equal(2, d["open"]!["totalCount"]!.GetValue<int>());
        Assert.Single(Ids(d["open"]));

        Assert.Equal(1, d["noted"]!["aggregate"]!["count"]!.GetValue<int>());
        Assert.Equal(450m, d["noted"]!["aggregate"]!["sum"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(0, d["none"]!["aggregate"]!["count"]!.GetValue<int>());
        Assert.Null(d["none"]!["aggregate"]!["sum"]!["amount"]);
        Assert.Null(d["none"]!["aggregate"]!["max"]!["due"]);
        Assert.Equal(2, d["customer"]!["invoicesCollection"]!["aggregate"]!["count"]!.GetValue<int>());
        Assert.Equal(120.5m, d["customer"]!["invoicesCollection"]!["aggregate"]!["max"]!["amount"]!.GetValue<decimal>());
    }

    [Fact]
    public async Task Aggregates_never_cover_hidden_fields_or_rows_outside_a_key_s_filter()
    {
        var p = await BillingAsync();
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "collector", kind = "agent",
            grants = new[] { new { collection = "invoices", read = true, fields = new[] { "customer_id", "status", "lines", "amount" }, masked = new[] { "amount" }, rows = "status=eq.open" } },
        });

        // amount is masked and due hidden: neither can be summed or ranged, so they are not in the schema at all.
        var types = Data(await GqlAsync(agent, """
            {
              sum: __type(name: "InvoicesSumAggregate") { fields { name } }
              max: __type(name: "InvoicesMaxAggregate") { fields { name } }
            }
            """));
        Assert.Equal(["lines"], types["sum"]!["fields"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()).ToList());
        var max = types["max"]!["fields"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("amount", max);
        Assert.DoesNotContain("due", max);
        Assert.Contains("status", max);
        var refused = await GqlAsync(agent, "{ invoicesCollection { aggregate { sum { amount } } } }");
        Assert.NotNull(refused["errors"]);

        // Only the rows its filter lets it see: the two open invoices.
        var d = Data(await GqlAsync(agent, "{ invoicesCollection { aggregate { count sum { lines } max { status } } } }"));
        Assert.Equal(2, d["invoicesCollection"]!["aggregate"]!["count"]!.GetValue<int>());
        Assert.Equal(10, d["invoicesCollection"]!["aggregate"]!["sum"]!["lines"]!.GetValue<long>());
        Assert.Equal("open", d["invoicesCollection"]!["aggregate"]!["max"]!["status"]!.GetValue<string>());

        // Filtering on a field it sees only masked would give the values away too.
        var masked = await GqlAsync(agent, "{ invoicesCollection(filter: { amount: { gt: 100 } }) { aggregate { count } } }");
        Assert.NotNull(masked["errors"]);

        // Agents' aggregates are in the access log.
        var log = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/access-log")).Json()).AsArray();
        Assert.Contains(log, e => e!["actorName"]!.GetValue<string>() == "collector" && e["action"]!.GetValue<string>() == "aggregate");
    }

    [Fact]
    public async Task Aggregates_follow_app_user_policies()
    {
        var p = await BillingAsync();
        var config = await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", new
        {
            enabled = true, confirmEmail = false,
            rules = new[] { new { table = "invoices", read = "own", ownerField = "owner_id", insert = true } },
        });
        Assert.True(config.IsSuccessStatusCode, await config.Content.ReadAsStringAsync());
        var signup = await (await host.CreateClient().PostAsJsonAsync($"/v1/projects/{p.Id}/auth/signup", new { email = "ana@example.test", password = "a long enough passphrase" })).Json();
        var userId = signup["user"]!["id"]!.GetValue<string>();
        var user = host.CreateClient();
        user.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", signup["accessToken"]!.GetValue<string>());
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records/i3", new { data = new { owner_id = userId } })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records/i4", new { data = new { owner_id = userId } })).EnsureSuccessStatusCode();

        var d = Data(await GqlAsync(user, "{ invoicesCollection { totalCount aggregate { count sum { amount } } } }", path: $"/v1/projects/{p.Id}/graphql"));
        Assert.Equal(2, d["invoicesCollection"]!["aggregate"]!["count"]!.GetValue<int>());
        Assert.Equal(465.25m, d["invoicesCollection"]!["aggregate"]!["sum"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(2, d["invoicesCollection"]!["totalCount"]!.GetValue<int>());
    }

    [Fact]
    public async Task Keyset_cursors_page_without_repeats_or_gaps_while_rows_are_added()
    {
        var p = await BillingAsync();
        const string page = """
            query($after: String) {
              invoicesCollection(first: 2, after: $after, orderBy: [{ amount: AscNullsLast }]) {
                totalCount
                edges { cursor node { id amount } }
                pageInfo { hasNextPage hasPreviousPage endCursor }
              }
            }
            """;
        var first = Data(await GqlAsync(p.Owner, page))["invoicesCollection"]!;
        Assert.Equal(["i4", "i2"], Ids(first));
        Assert.True(first["pageInfo"]!["hasNextPage"]!.GetValue<bool>());
        Assert.False(first["pageInfo"]!["hasPreviousPage"]!.GetValue<bool>());
        Assert.Equal(first["edges"]![1]!["cursor"]!.GetValue<string>(), first["pageInfo"]!["endCursor"]!.GetValue<string>());

        // A row that sorts before the cursor, and one after: an offset would shift; a keyset does not.
        await RowAsync(p, "invoices", "i0", new { customer_id = "c2", amount = 1m, lines = 1, status = "open" });
        await RowAsync(p, "invoices", "i5", new { customer_id = "c2", amount = 200m, lines = 2, status = "open" });
        var second = Data(await GqlAsync(p.Owner, page, new { after = first["pageInfo"]!["endCursor"]!.GetValue<string>() }))["invoicesCollection"]!;
        Assert.Equal(["i1", "i5"], Ids(second));
        Assert.True(second["pageInfo"]!["hasPreviousPage"]!.GetValue<bool>());
        Assert.Equal(6, second["totalCount"]!.GetValue<int>()); // Every page's rows, not just those after the cursor.

        var third = Data(await GqlAsync(p.Owner, page, new { after = second["pageInfo"]!["endCursor"]!.GetValue<string>() }))["invoicesCollection"]!;
        Assert.Equal(["i3"], Ids(third));
        Assert.False(third["pageInfo"]!["hasNextPage"]!.GetValue<bool>());

        // Ordering on a field some rows leave empty: those rows still come, last.
        var seen = new List<string>();
        string? after = null;
        do
        {
            var r = Data(await GqlAsync(p.Owner, "query($after: String) { invoicesCollection(first: 2, after: $after, orderBy: [{ notes: DescNullsLast }]) { edges { node { id } } pageInfo { hasNextPage endCursor } } }", new { after }))["invoicesCollection"]!;
            seen.AddRange(Ids(r));
            after = r["pageInfo"]!["hasNextPage"]!.GetValue<bool>() ? r["pageInfo"]!["endCursor"]!.GetValue<string>() : null;
        } while (after is not null);
        Assert.Equal(6, seen.Distinct().Count());
        Assert.Equal(["i1", "i3"], seen.Take(2).ToList()); // "Rush order", "Net 30"

        // The default order (oldest first) pages the same way, and a cursor made for one order is refused for another.
        var plain = Data(await GqlAsync(p.Owner, "{ invoicesCollection(first: 3) { pageInfo { endCursor } } }"))["invoicesCollection"]!;
        var rest = Data(await GqlAsync(p.Owner, "query($after: String) { invoicesCollection(after: $after) { edges { node { id } } } }", new { after = plain["pageInfo"]!["endCursor"]!.GetValue<string>() }));
        Assert.Equal(["i4", "i0", "i5"], Ids(rest["invoicesCollection"]));
        var wrong = await GqlAsync(p.Owner, "query($after: String) { invoicesCollection(after: $after, orderBy: [{ lines: AscNullsLast }]) { edges { node { id } } } }",
            new { after = plain["pageInfo"]!["endCursor"]!.GetValue<string>() });
        Assert.Contains("another order", wrong["errors"]![0]!["message"]!.GetValue<string>());
        Assert.NotNull((await GqlAsync(p.Owner, "{ invoicesCollection(after: \"nonsense\") { totalCount } }"))["errors"]);
    }

    [Fact]
    public async Task References_are_loaded_a_table_at_a_time_and_still_filtered()
    {
        const string table = "loadcust"; // A name of its own, so loads by other tests are not counted.
        var p = await BillingAsync(table);
        var loads = new ConcurrentBag<int>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == "Anchorbase",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllData,
            ActivityStopped = a =>
            {
                if (a.OperationName == "graphql.load" && a.GetTagItem("anchorbase.table") as string == table) loads.Add((int)a.GetTagItem("anchorbase.rows")!);
            },
        };
        ActivitySource.AddActivityListener(listener);

        var d = Data(await GqlAsync(p.Owner, "{ invoicesCollection(orderBy: [{ id: AscNullsLast }]) { edges { node { id customer { name } } } } }"));
        Assert.Equal(["Harbour Supplies", "Harbour Supplies", "Kauri Tools", "Tide Freight"],
            d["invoicesCollection"]!["edges"]!.AsArray().Select(e => e!["node"]!["customer"]!["name"]!.GetValue<string>()).ToList());
        Assert.Equal([3], loads.ToList()); // Four invoices, three customers, one query.

        // The referenced table's own rules still hold: an agent limited to some customers sees the others as null.
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "reader", kind = "agent",
            grants = new object[]
            {
                new { collection = "invoices", read = true },
                new { collection = table, read = true, rows = "credit_limit=gte.1000", masked = new[] { "credit_limit" } },
            },
        });
        loads.Clear();
        var limited = Data(await GqlAsync(agent, "{ invoicesCollection(orderBy: [{ id: AscNullsLast }]) { edges { node { id customer { name credit_limit } } } } }"));
        var customers = limited["invoicesCollection"]!["edges"]!.AsArray().Select(e => e!["node"]!["customer"]).ToList();
        Assert.Equal("Kauri Tools", customers[2]!["name"]!.GetValue<string>());
        Assert.Equal("•••", customers[2]!["credit_limit"]!.GetValue<string>());
        Assert.Null(customers[3]); // Tide Freight's limit is under 1,000.
        Assert.Single(loads);
    }
}
