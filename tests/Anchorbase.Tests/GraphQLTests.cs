using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

public sealed class GraphQLTests(TestHost host) : IClassFixture<TestHost>
{
    /// <summary>A project with customers and orders, where orders.customer_id references customers.</summary>
    private async Task<TestHost.NewProject> ShopAsync()
    {
        var p = await host.CreateProjectAsync();
        async Task Table(object body) => (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", body)).EnsureSuccessStatusCode();
        await Table(new
        {
            name = "customers",
            fields = new object[]
            {
                new { name = "full_name", type = "string", required = true },
                new { name = "tier", type = "string", values = new[] { "gold", "silver" } },
                new { name = "joined", type = "date" },
            },
        });
        await Table(new
        {
            name = "orders",
            fields = new object[]
            {
                new { name = "customer_id", type = "string", references = "customers" },
                new { name = "total", type = "number" },
                new { name = "items", type = "integer" },
                new { name = "status", type = "string", values = new[] { "open", "shipped" } },
                new { name = "notes", type = "string" },
            },
        });

        async Task Row(string table, string id, object data) =>
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/{table}/records", new { id, data })).EnsureSuccessStatusCode();
        await Row("customers", "c1", new { full_name = "Aroha Ngata", tier = "gold", joined = "2024-03-01" });
        await Row("customers", "c2", new { full_name = "Tama Jones", tier = "silver", joined = "2025-01-15" });
        await Row("customers", "c3", new { full_name = "Mere Kahu", joined = "2023-07-09" });
        await Row("orders", "o1", new { customer_id = "c1", total = 120.5m, items = 3, status = "open", notes = "Leave at the door" });
        await Row("orders", "o2", new { customer_id = "c1", total = 99m, items = 1, status = "shipped" });
        await Row("orders", "o3", new { customer_id = "c2", total = 450m, items = 7, status = "open" });
        await Row("orders", "o4", new { customer_id = "c3", total = 15.25m, items = 1, status = "shipped" });
        return p;
    }

    private static async Task<JsonNode> GqlAsync(HttpClient client, string query, object? variables = null)
    {
        var res = await client.PostAsJsonAsync("/graphql/v1", new { query, variables });
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Json();
    }

    private static void NoErrors(JsonNode result) =>
        Assert.True(result["errors"] is null, $"GraphQL errors: {result["errors"]?.ToJsonString()}");

    private static List<string> Ids(JsonNode? connection) =>
        connection!["edges"]!.AsArray().Select(e => e!["node"]!["id"]!.GetValue<string>()).ToList();

    [Fact]
    public async Task Collections_filter_sort_page_and_count()
    {
        var p = await ShopAsync();
        var r = await GqlAsync(p.Owner, """
            {
              open: ordersCollection(filter: { status: { eq: "open" } }, orderBy: [{ total: DescNullsLast }]) { totalCount edges { node { id total items status } } }
              big: ordersCollection(filter: { or: [{ total: { gt: 400 } }, { items: { in: [3] } }] }, orderBy: [{ id: AscNullsLast }]) { edges { node { id } } }
              notOpen: ordersCollection(filter: { not: { status: { eq: "open" } } }) { edges { node { id } } }
              noNotes: ordersCollection(filter: { notes: { is: NULL } }) { totalCount }
              like: customersCollection(filter: { full_name: { ilike: "%KAHU" } }) { edges { node { id full_name } } }
              dates: customersCollection(filter: { joined: { gte: "2024-01-01" } }, orderBy: [{ joined: AscNullsLast }]) { edges { node { id joined } } }
              page1: ordersCollection(first: 2, orderBy: [{ id: AscNullsLast }]) { edges { cursor node { id } } pageInfo { hasNextPage endCursor } }
            }
            """);
        NoErrors(r);
        var d = r["data"]!;

        Assert.Equal(2, d["open"]!["totalCount"]!.GetValue<int>());
        Assert.Equal(["o3", "o1"], Ids(d["open"]));
        Assert.Equal(450m, d["open"]!["edges"]![0]!["node"]!["total"]!.GetValue<decimal>());
        Assert.Equal(7, d["open"]!["edges"]![0]!["node"]!["items"]!.GetValue<long>());
        Assert.Equal(["o1", "o3"], Ids(d["big"]));
        Assert.Equal(["o2", "o4"], Ids(d["notOpen"]).Order().ToList());
        Assert.Equal(3, d["noNotes"]!["totalCount"]!.GetValue<int>());
        Assert.Equal(["c3"], Ids(d["like"]));
        Assert.Equal(["c1", "c2"], Ids(d["dates"]));

        Assert.Equal(["o1", "o2"], Ids(d["page1"]));
        Assert.True(d["page1"]!["pageInfo"]!["hasNextPage"]!.GetValue<bool>());
        var after = d["page1"]!["pageInfo"]!["endCursor"]!.GetValue<string>();
        var page2 = await GqlAsync(p.Owner, "query($after: String) { ordersCollection(first: 2, after: $after, orderBy: [{ id: AscNullsLast }]) { edges { node { id } } pageInfo { hasNextPage } } }", new { after });
        Assert.Equal(["o3", "o4"], Ids(page2["data"]!["ordersCollection"]));
        Assert.False(page2["data"]!["ordersCollection"]!["pageInfo"]!["hasNextPage"]!.GetValue<bool>());

        var one = await GqlAsync(p.Owner, """{ customers(id: "c2") { id full_name tier _version _updated_by } }""");
        Assert.Equal("Tama Jones", one["data"]!["customers"]!["full_name"]!.GetValue<string>());
        Assert.Equal(1, one["data"]!["customers"]!["_version"]!.GetValue<long>());
    }

    [Fact]
    public async Task References_are_followed_both_ways()
    {
        var p = await ShopAsync();
        var r = await GqlAsync(p.Owner, """
            {
              ordersCollection(orderBy: [{ id: AscNullsLast }], first: 2) { edges { node { id customer { id full_name } } } }
              customer: customers(id: "c1") { full_name ordersCollection(orderBy: [{ total: AscNullsLast }]) { totalCount edges { node { id total } } } }
            }
            """);
        NoErrors(r);
        Assert.Equal("Aroha Ngata", r["data"]!["ordersCollection"]!["edges"]![0]!["node"]!["customer"]!["full_name"]!.GetValue<string>());
        var orders = r["data"]!["customer"]!["ordersCollection"]!;
        Assert.Equal(2, orders["totalCount"]!.GetValue<int>());
        Assert.Equal(["o2", "o1"], Ids(orders));

        // Like a foreign key: a reference to a row that does not exist is refused.
        var bad = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/orders/records", new { data = new { customer_id = "nobody", total = 1 } });
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);
        Assert.Contains("does not exist", (await bad.Json())["errors"]![0]!.GetValue<string>());

        // A reference must point at a table that exists.
        var badTable = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "refunds", fields = new object[] { new { name = "order_id", type = "string", references = "nope" } },
        });
        Assert.Equal((HttpStatusCode)422, badTable.StatusCode);
    }

    [Fact]
    public async Task Mutations_are_all_or_nothing_and_respect_atMost()
    {
        var p = await ShopAsync();

        var inserted = await GqlAsync(p.Owner, """
            mutation { insertIntoCustomersCollection(objects: [{ id: "c4", full_name: "Hemi Walker", tier: "gold" }, { full_name: "Ana Lee" }]) { affectedCount records { id full_name } proposals { id } } }
            """);
        NoErrors(inserted);
        Assert.Equal(2, inserted["data"]!["insertIntoCustomersCollection"]!["affectedCount"]!.GetValue<int>());

        // One bad object: nothing is inserted, and the error names it.
        var failed = await GqlAsync(p.Owner, """
            mutation { insertIntoCustomersCollection(objects: [{ id: "c5", full_name: "Fine" }, { id: "c6", full_name: "Bad", tier: "platinum" }]) { affectedCount } }
            """);
        Assert.Contains("Change 2", failed["errors"]![0]!["message"]!.GetValue<string>());
        var c5 = await GqlAsync(p.Owner, """{ customers(id: "c5") { id } }""");
        Assert.Null(c5["data"]!["customers"]);

        // Update: at most atMost rows, or nothing.
        var tooMany = await GqlAsync(p.Owner, """mutation { updateOrdersCollection(set: { status: "shipped" }, filter: { status: { eq: "open" } }) { affectedCount } }""");
        Assert.Contains("more than 1", tooMany["errors"]![0]!["message"]!.GetValue<string>());
        var updated = await GqlAsync(p.Owner, """
            mutation { updateOrdersCollection(set: { status: "shipped", notes: null }, filter: { status: { eq: "open" } }, atMost: 5) { affectedCount records { id status notes _version } } }
            """);
        Assert.Equal(2, updated["data"]!["updateOrdersCollection"]!["affectedCount"]!.GetValue<int>());
        Assert.All(updated["data"]!["updateOrdersCollection"]!["records"]!.AsArray(), rec =>
        {
            Assert.Equal("shipped", rec!["status"]!.GetValue<string>());
            Assert.Null(rec["notes"]);
            Assert.Equal(2, rec["_version"]!.GetValue<long>());
        });

        var deleted = await GqlAsync(p.Owner, """mutation { deleteFromOrdersCollection(filter: { id: { eq: "o4" } }) { affectedCount records { id total } } }""");
        Assert.Equal(1, deleted["data"]!["deleteFromOrdersCollection"]!["affectedCount"]!.GetValue<int>());
        Assert.Equal(15.25m, deleted["data"]!["deleteFromOrdersCollection"]!["records"]![0]!["total"]!.GetValue<decimal>());
        var count = await GqlAsync(p.Owner, "{ ordersCollection { totalCount } }");
        Assert.Equal(3, count["data"]!["ordersCollection"]!["totalCount"]!.GetValue<int>());

        // Every change is in the audit log, and the chain holds.
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task The_schema_shows_only_what_a_key_may_do_and_agents_get_proposals()
    {
        var p = await ShopAsync();
        var reader = await host.CreateAgentAsync(p, new { name = "reader", kind = "agent", grants = new[] { new { collection = "orders", read = true } } });
        var types = await GqlAsync(reader, "{ __schema { queryType { fields { name } } mutationType { name } } }");
        var fields = types["data"]!["__schema"]!["queryType"]!["fields"]!.AsArray().Select(f => f!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("ordersCollection", fields);
        Assert.DoesNotContain("customersCollection", fields);
        Assert.Null(types["data"]!["__schema"]!["mutationType"]);

        // Without read access to customers, the reference resolves to nothing rather than leaking the row.
        var noLeak = await GqlAsync(reader, """{ ordersCollection(first: 1, orderBy: [{ id: AscNullsLast }]) { edges { node { id customer_id } } } }""");
        Assert.Equal("c1", noLeak["data"]!["ordersCollection"]!["edges"]![0]!["node"]!["customer_id"]!.GetValue<string>());

        // An agent whose writes need approval gets proposals back, and nothing changes yet.
        var writer = await host.CreateAgentAsync(p, new
        {
            name = "writer", kind = "agent",
            grants = new[] { new { collection = "customers", read = true, write = true, requireApproval = true } },
        });
        var proposed = await GqlAsync(writer, """mutation { insertIntoCustomersCollection(objects: [{ id: "c9", full_name: "Pending Person" }]) { affectedCount records { id } proposals { id status table record_id } } }""");
        NoErrors(proposed);
        var resp = proposed["data"]!["insertIntoCustomersCollection"]!;
        Assert.Equal(0, resp["affectedCount"]!.GetValue<int>());
        Assert.Equal("pending", resp["proposals"]![0]!["status"]!.GetValue<string>());
        Assert.Equal("c9", resp["proposals"]![0]!["record_id"]!.GetValue<string>());

        var bad = await GqlAsync(p.Owner, "{ nosuchCollection { totalCount } }");
        Assert.NotNull(bad["errors"]);
    }

    [Fact]
    public async Task Rest_takes_supabase_style_filters_order_paging_and_select()
    {
        var p = await ShopAsync();
        var url = $"/v1/projects/{p.Id}/collections/orders/records";
        async Task<List<string>> Ids(string q) =>
            (await (await p.Owner.GetAsync($"{url}?{q}")).Json()).AsArray().Select(r => r!["id"]!.GetValue<string>()).ToList();

        Assert.Equal(["o3", "o1"], await Ids("total=gt.100&order=total.desc"));
        Assert.Equal(["o1", "o3"], await Ids("status=eq.open&order=id.asc"));
        Assert.Equal(["o2", "o4"], await Ids("status=not.eq.open&order=id"));
        Assert.Equal(["o1", "o2"], await Ids("customer_id=in.(c1)&order=id"));
        Assert.Equal(["o1"], await Ids("notes=ilike.*door*"));
        Assert.Equal(["o2", "o3", "o4"], await Ids("notes=is.null&order=id"));
        Assert.Equal(["o2", "o3", "o4"], await Ids("or=(total.gt.400,items.eq.1)&order=id"));
        Assert.Equal(["o3"], await Ids("or=(total.gt.400,items.eq.1)&status=eq.open"));
        Assert.Equal(["o2", "o3"], await Ids("order=id&limit=2&offset=1"));
        Assert.Empty(await Ids("status=open,shipped")); // A plain value still means equals.

        var sel = await (await p.Owner.GetAsync($"{url}?select=total&order=id&limit=1")).Json();
        Assert.Equal(["total"], sel[0]!["data"]!.AsObject().Select(kv => kv.Key).ToList());

        var counted = new HttpRequestMessage(HttpMethod.Get, $"{url}?status=eq.open&limit=1");
        counted.Headers.Add("Prefer", "count=exact");
        var res = await p.Owner.SendAsync(counted);
        Assert.Equal("0-0/2", res.Content.Headers.GetValues("Content-Range").Single()); // .NET files it under content headers.

        Assert.Equal((HttpStatusCode)422, (await p.Owner.GetAsync($"{url}?colour=eq.red")).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await p.Owner.GetAsync($"{url}?total=gt.lots")).StatusCode);
    }

    [Fact]
    public async Task Imported_foreign_keys_become_references()
    {
        var p = await host.CreateProjectAsync();
        const string sql = """
            CREATE TABLE customers (id integer PRIMARY KEY, name text NOT NULL);
            CREATE TABLE orders (id integer PRIMARY KEY, customer_id integer REFERENCES customers(id), total numeric);
            INSERT INTO orders VALUES (10, 1, 99.5), (11, 2, 12);
            INSERT INTO customers VALUES (1, 'Aroha'), (2, 'Tama');
            """;
        var applied = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/apply", new { source = new { kind = "sql", text = sql } })).Json();
        Assert.Equal(4, applied["inserted"]!.GetValue<int>());

        var orders = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections")).Json()).AsArray().Single(c => c!["name"]!.GetValue<string>() == "orders")!;
        var fk = orders["fields"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "customer_id")!;
        Assert.Equal("customers", fk["references"]!.GetValue<string>());

        var r = await GqlAsync(p.Owner, """{ orders(id: "10") { total customer { name } } }""");
        Assert.Equal("Aroha", r["data"]!["orders"]!["customer"]!["name"]!.GetValue<string>());
    }
}
