using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>The SQL editor: queries on silver, and every change written through Anchorbase, audited.</summary>
public sealed class SqlEditorTests(TestHost host) : IClassFixture<TestHost>
{
    private static async Task<JsonArray> RunAsync(HttpClient c, string projectId, string sql, bool preview = false)
    {
        var res = await c.PostAsJsonAsync($"/v1/projects/{projectId}/sql", new { query = sql, preview });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await res.Json())["results"]!.AsArray();
    }

    private static JsonNode One(JsonArray results)
    {
        var r = Assert.Single(results)!;
        Assert.Null(r["error"]?.GetValue<string>());
        return r;
    }

    [Fact]
    public async Task Sql_reads_silver_and_writes_through_the_audit_log()
    {
        var p = await host.CreateProjectAsync("Sql shop");
        if (!TestHost.OnPostgres)
        {
            Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/sql", new { query = "select 1" })).StatusCode);
            return;
        }

        // Tables made in SQL become Anchorbase tables.
        One(await RunAsync(p.Owner, p.Id, "CREATE TABLE customers (id text PRIMARY KEY, full_name text NOT NULL, tier varchar(10))"));
        var made = One(await RunAsync(p.Owner, p.Id, """
            create table orders (
              id text primary key,
              customer text references customers(id),
              qty integer,
              status text
            );
            """));
        Assert.Contains("Created orders", made["message"]!.GetValue<string>());

        // INSERT: VALUES and SELECT, each row an audited change.
        var inserted = One(await RunAsync(p.Owner, p.Id, "INSERT INTO customers (id, full_name, tier) VALUES ('c1', 'Aroha', 'gold'), ('c2', 'Ben', null)"));
        Assert.Equal(2, inserted["applied"]!.GetValue<int>());
        One(await RunAsync(p.Owner, p.Id, "insert into orders (id, customer, qty, status) select 'o' || n, 'c1', n, 'open' from generate_series(1, 3) as n"));

        // Queries run on silver, with all of PostgreSQL.
        var read = One(await RunAsync(p.Owner, p.Id, "select customer, sum(qty) as total from orders group by customer"));
        Assert.Equal("read", read["kind"]!.GetValue<string>());
        Assert.Equal(6, read["rows"]![0]![1]!.GetValue<long>());

        // UPDATE with expressions; a preview changes nothing.
        var preview = One(await RunAsync(p.Owner, p.Id, "UPDATE orders SET qty = qty * 10, status = 'paid' WHERE qty >= 2", preview: true));
        Assert.Equal(2, preview["count"]!.GetValue<int>());
        Assert.Equal(2, (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/orders/records/o2")).Json())["data"]!["qty"]!.GetValue<int>());
        One(await RunAsync(p.Owner, p.Id, "UPDATE orders AS o SET qty = o.qty * 10, status = 'paid' FROM customers c WHERE c.id = o.customer AND c.tier = 'gold' AND o.qty >= 2"));
        var o2 = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/orders/records/o2")).Json())["data"]!;
        Assert.Equal(20, o2["qty"]!.GetValue<int>());
        Assert.Equal("paid", o2["status"]!.GetValue<string>());

        // Rows are still checked: a reference to a customer that does not exist is refused, and nothing is written.
        var bad = Assert.Single(await RunAsync(p.Owner, p.Id, "INSERT INTO orders (id, customer, qty) VALUES ('o9', 'nobody', 1)"))!;
        Assert.Contains("nobody", bad["error"]!.GetValue<string>());

        // DELETE, and statements run in order.
        var both = await RunAsync(p.Owner, p.Id, "DELETE FROM orders WHERE status = 'open'; SELECT count(*) FROM orders;");
        Assert.Equal(1, both[0]!["applied"]!.GetValue<int>());
        Assert.Equal(2, both[1]!["rows"]![0]![0]!.GetValue<long>());

        // Schema changes in SQL, and a drop that can be restored.
        One(await RunAsync(p.Owner, p.Id, "ALTER TABLE orders ADD COLUMN note text, RENAME COLUMN qty TO quantity"));
        One(await RunAsync(p.Owner, p.Id, "COMMENT ON TABLE orders IS 'What people bought'"));
        var table = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections")).Json()).AsArray().Single(c => c!["name"]!.GetValue<string>() == "orders")!;
        Assert.Contains(table["fields"]!.AsArray(), f => f!["name"]!.GetValue<string>() == "quantity");
        Assert.Equal("What people bought", table["description"]!.GetValue<string>());
        One(await RunAsync(p.Owner, p.Id, "DROP TABLE orders"));
        Assert.Single((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/dropped-tables")).Json())["tables"]!.AsArray());

        // Nothing goes around the audit log.
        var refused = Assert.Single(await RunAsync(p.Owner, p.Id, "CREATE FUNCTION f() RETURNS int AS $$ SELECT 1 $$ LANGUAGE sql"))!;
        Assert.Contains("not run here", refused["error"]!.GetValue<string>());
        var sneaky = Assert.Single(await RunAsync(p.Owner, p.Id, "WITH x AS (DELETE FROM customers RETURNING *) SELECT * FROM x"))!;
        Assert.NotNull(sneaky["error"]);
        Assert.Equal(2, One(await RunAsync(p.Owner, p.Id, "select count(*) from customers"))["rows"]![0]![0]!.GetValue<long>());

        var actions = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=1000")).Json()).AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Equal(5, actions.Count(a => a == "record.created"));
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());

        // An agent key held to some tables reads with SQL (AgentSqlTests), but cannot write with it.
        var agent = await host.CreateAgentAsync(p, new { name = "clerk", kind = "agent", grants = new[] { new { collection = "customers", read = true } } });
        var write = Assert.Single(await RunAsync(agent, p.Id, "delete from customers"))!;
        Assert.Contains("submit_change", write["error"]!.GetValue<string>());
    }
}
