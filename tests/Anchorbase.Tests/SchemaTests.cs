using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Changing tables and projects after they are made.</summary>
public sealed class SchemaTests(TestHost host) : IClassFixture<TestHost>
{
    private async Task<TestHost.NewProject> ShopAsync()
    {
        var p = await host.CreateProjectAsync("Shop");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "customers", fields = new object[] { new { name = "full_name", type = "string", required = true } },
        })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "orders",
            fields = new object[]
            {
                new { name = "customer", type = "string", references = "customers" },
                new { name = "qty", type = "integer" },
                new { name = "status", type = "string", values = new[] { "open", "paid", "sent" } },
                new { name = "note", type = "string" },
            },
        })).EnsureSuccessStatusCode();
        var rows = $"/v1/projects/{p.Id}/collections";
        (await p.Owner.PostAsJsonAsync($"{rows}/customers/records", new { id = "c1", data = new { full_name = "Aroha" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{rows}/orders/records", new { id = "o1", data = new { customer = "c1", qty = 2, status = "open", note = "gift" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{rows}/orders/records", new { id = "o2", data = new { customer = "c1", qty = 5, status = "paid" } })).EnsureSuccessStatusCode();
        return p;
    }

    private static async Task<JsonNode> RowAsync(HttpClient c, string projectId, string table, string id) =>
        (await (await c.GetAsync($"/v1/projects/{projectId}/collections/{table}/records/{id}")).Json())["data"]!;

    [Fact]
    public async Task Fields_can_be_added_renamed_retyped_and_dropped_with_the_rows_checked_and_kept_in_step()
    {
        var p = await ShopAsync();
        var f = $"/v1/projects/{p.Id}/collections/orders/fields";
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/orders/indexes", new { fields = new[] { "status" } })).EnsureSuccessStatusCode();

        // Add: optional is fine; required is refused while rows lack it.
        Assert.Equal(HttpStatusCode.Created, (await p.Owner.PostAsJsonAsync(f, new { name = "channel", type = "string" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync(f, new { name = "warehouse", type = "string", required = true })).StatusCode);

        // Checks against the rows before any change.
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PatchAsJsonAsync($"{f}/note", new { required = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PatchAsJsonAsync($"{f}/status", new { values = new[] { "open", "sent" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PatchAsJsonAsync($"{f}/qty", new { type = "boolean" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.PatchAsJsonAsync($"{f}/qty", new { type = "number" })).StatusCode); // Widening keeps values.
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.PatchAsJsonAsync($"{f}/status", new { values = new[] { "open", "paid", "sent", "returned" } })).StatusCode);

        // Rename: rows, the index and the definition follow; history is untouched.
        var renamed = await p.Owner.PatchAsJsonAsync($"{f}/status", new { name = "state" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        var table = await renamed.Json();
        Assert.Contains(table["fields"]!.AsArray(), x => x!["name"]!.GetValue<string>() == "state");
        Assert.Contains(table["indexes"]!.AsArray(), i => i!["fields"]![0]!.GetValue<string>() == "state");
        Assert.Equal("paid", (await RowAsync(p.Owner, p.Id, "orders", "o2"))["state"]!.GetValue<string>());
        var filtered = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/orders/records?state=eq.paid")).Json()).AsArray();
        Assert.Single(filtered);
        var history = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/orders/records/o2/history")).Json()).AsArray();
        Assert.Contains("\"status\"", history[0]!["after"]!.ToJsonString());

        // Drop: gone from rows, and a row can still be updated afterwards.
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.DeleteAsync($"{f}/note")).StatusCode);
        Assert.Null((await RowAsync(p.Owner, p.Id, "orders", "o1"))["note"]);
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/orders/records/o1", new { data = new { qty = 3.5 } })).StatusCode);

        // A gold table holds its fields in place.
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/gold", new
        {
            name = "qty_by_state", definition = new { source = "orders", groupBy = new[] { "state" }, measures = new object[] { new { name = "total", op = "sum", field = "qty" } } },
        })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.DeleteAsync($"{f}/qty")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PatchAsJsonAsync($"{f}/qty", new { type = "string" })).StatusCode);
        // Renaming a field it uses carries the gold table along.
        (await p.Owner.PatchAsJsonAsync($"{f}/qty", new { name = "quantity" })).EnsureSuccessStatusCode();
        var gold = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/gold/qty_by_state")).Json();
        Assert.Equal(5m, gold["rows"]!.AsArray().Single(r => r!["state"]!.GetValue<string>() == "paid")!["total"]!.GetValue<decimal>());

        if (TestHost.OnPostgres)
        {
            var sql = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/silver/sql", new { query = "select _id, state, quantity from orders order by _id" })).Json();
            Assert.Equal(["_id", "state", "quantity"], sql["columns"]!.AsArray().Select(c => c!["name"]!.GetValue<string>()));
            Assert.Equal(3.5m, sql["rows"]![0]![2]!.GetValue<decimal>());

            // The field index exists on silver too, on the renamed column.
            host.WithDb(p.Id, db =>
            {
                var schema = db.Projects.Single(x => x.Id == p.Id).SilverSchema!;
                var defs = Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.SqlQueryRaw<string>(db.Database,
                    "SELECT indexdef AS \"Value\" FROM pg_indexes WHERE schemaname = {0} AND tablename = 'orders'", schema).ToList();
                Assert.Contains(defs, d => d.Contains("(state)", StringComparison.Ordinal));
            });
        }

        var actions = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=1000")).Json()).AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("field.added", actions);
        Assert.Contains("field.changed", actions);
        Assert.Contains("field.dropped", actions);
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Tables_can_be_renamed_and_dropped_and_everything_that_names_them_follows()
    {
        var p = await ShopAsync();
        var agent = await host.CreateAgentAsync(p, new { name = "clerk", kind = "agent", grants = new[] { new { collection = "customers", read = true } } });

        var renamed = await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/customers", new { name = "crm.clients", description = "People who buy" });
        Assert.Equal(HttpStatusCode.OK, renamed.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/customers/records/c1")).StatusCode);
        Assert.Equal("Aroha", (await RowAsync(p.Owner, p.Id, "crm.clients", "c1"))["full_name"]!.GetValue<string>());

        // The reference, the agent's grant and the row's history all follow the new name.
        var orders = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections")).Json()).AsArray().Single(c => c!["name"]!.GetValue<string>() == "orders")!;
        Assert.Contains(orders["fields"]!.AsArray(), x => x!["references"]?.GetValue<string>() == "crm.clients");
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync($"/v1/projects/{p.Id}/collections/crm.clients/records/c1")).StatusCode);
        var history = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/crm.clients/records/c1/history")).Json()).AsArray();
        Assert.Contains(history, e => e!["action"]!.GetValue<string>() == "record.created");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/orders/records", new { id = "o3", data = new { customer = "c1", qty = 1 } })).EnsureSuccessStatusCode();

        // Dropping: needs the name typed, and nothing may reference it.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}/collections/orders")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}/collections/crm.clients?confirm=crm.clients")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}/collections/orders?confirm=orders")).StatusCode);
        Assert.DoesNotContain((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections")).Json()).AsArray(), c => c!["name"]!.GetValue<string>() == "orders");
        host.WithDb(p.Id, db => Assert.False(db.Records.Any(r => r.ProjectId == p.Id && r.Collection == "orders")));

        var actions = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=1000")).Json()).AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("collection.renamed", actions);
        Assert.Contains("collection.dropped", actions);
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());

        // Agents never change the schema.
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/crm.clients", new { name = "x" })).StatusCode);
    }

    [Fact]
    public async Task A_dropped_table_can_be_restored_for_a_week_and_is_then_deleted_for_good()
    {
        var p = await ShopAsync();
        var api = $"/v1/projects/{p.Id}";
        (await p.Owner.PostAsJsonAsync($"{api}/collections/orders/indexes", new { fields = new[] { "status" } })).EnsureSuccessStatusCode();
        var agent = await host.CreateAgentAsync(p, new { name = "clerk", kind = "agent", grants = new[] { new { collection = "orders", read = true } } });

        // Dropped: gone from every list and read, rows and all, but kept aside for 7 days.
        var res = await p.Owner.DeleteAsync($"{api}/collections/orders?confirm=orders");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var dropped = await res.Json();
        Assert.Equal("orders", dropped["table"]!.GetValue<string>());
        Assert.Equal(2, dropped["rows"]!.GetValue<long>());
        var until = dropped["restorableUntil"]!.GetValue<DateTime>();
        Assert.InRange(until, DateTime.UtcNow.AddDays(7).AddMinutes(-5), DateTime.UtcNow.AddDays(7).AddMinutes(5));
        Assert.DoesNotContain((await (await p.Owner.GetAsync($"{api}/collections")).Json()).AsArray(), c => c!["name"]!.GetValue<string>() == "orders");
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"{api}/collections/orders/records/o1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await agent.GetAsync($"{api}/collections/orders/records/o1")).StatusCode);
        Assert.Equal(1, (await (await p.Owner.GetAsync($"{api}/overview")).Json())["records"]!.GetValue<int>());
        Assert.True((await (await p.Owner.GetAsync($"{api}/audit/verify")).Json())["valid"]!.GetValue<bool>());

        // Only admins see and handle dropped tables.
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"{api}/dropped-tables")).StatusCode);
        var bin = (await (await p.Owner.GetAsync($"{api}/dropped-tables")).Json())!;
        Assert.Equal(7, bin["days"]!.GetValue<int>());
        var id = Assert.Single(bin["tables"]!.AsArray())!["id"]!.GetValue<string>();

        // A new table took the name: restoring under it is refused, under another name it comes back whole.
        (await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "orders", fields = new[] { new { name = "x", type = "string" } } })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"{api}/dropped-tables/{id}/restore", new { })).StatusCode);
        var restored = await p.Owner.PostAsJsonAsync($"{api}/dropped-tables/{id}/restore", new { name = "old_orders" });
        Assert.Equal(HttpStatusCode.OK, restored.StatusCode);
        var table = await restored.Json();
        Assert.Contains(table["indexes"]!.AsArray(), i => i!["fields"]![0]!.GetValue<string>() == "status");
        Assert.Contains(table["fields"]!.AsArray(), f => f!["references"]?.GetValue<string>() == "customers");
        Assert.Equal("gift", (await RowAsync(p.Owner, p.Id, "old_orders", "o1"))["note"]!.GetValue<string>());
        var history = (await (await p.Owner.GetAsync($"{api}/collections/old_orders/records/o1/history")).Json()).AsArray();
        Assert.Contains(history, e => e!["action"]!.GetValue<string>() == "record.created");
        Assert.Empty((await (await p.Owner.GetAsync($"{api}/dropped-tables")).Json())["tables"]!.AsArray());
        if (TestHost.OnPostgres)
        {
            // Its silver copy is back too, for SQL.
            var sql = await p.Owner.PostAsJsonAsync($"{api}/silver/sql", new { query = "select count(*) as n from old_orders" });
            Assert.True(sql.IsSuccessStatusCode, await sql.Content.ReadAsStringAsync());
            Assert.Equal(2, (await sql.Json())["rows"]![0]![0]!.GetValue<long>());
        }
        Assert.True((await (await p.Owner.GetAsync($"{api}/audit/verify")).Json())["valid"]!.GetValue<bool>());

        // Dropped again and left: when the week is up, it is deleted for good.
        var again = (await (await p.Owner.DeleteAsync($"{api}/collections/old_orders?confirm=old_orders")).Json())["id"]!.GetValue<string>();
        host.WithDb(p.Id, db =>
        {
            db.DroppedTables.Single(d => d.ProjectId == p.Id && d.Name == again).PurgeAfter = DateTime.UtcNow.AddMinutes(-1);
            db.SaveChanges();
        });
        await host.Services.GetRequiredService<DroppedTablePurger>().RunOnceAsync(CancellationToken.None);
        host.WithDb(p.Id, db =>
        {
            Assert.False(db.Records.Any(r => r.ProjectId == p.Id && r.Collection == again));
            Assert.False(db.DroppedTables.Any(d => d.ProjectId == p.Id));
        });
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.PostAsJsonAsync($"{api}/dropped-tables/{again}/restore", new { })).StatusCode);

        // An admin can also delete one for good straight away, typing its name.
        var now = (await (await p.Owner.DeleteAsync($"{api}/collections/orders?confirm=orders")).Json())["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.DeleteAsync($"{api}/dropped-tables/{now}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await p.Owner.DeleteAsync($"{api}/dropped-tables/{now}?confirm=orders")).StatusCode);

        var actions = (await (await p.Owner.GetAsync($"{api}/audit?limit=1000")).Json()).AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("collection.restored", actions);
        Assert.Equal(2, actions.Count(a => a == "collection.purged"));
        Assert.True((await (await p.Owner.GetAsync($"{api}/audit/verify")).Json())["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_table_deleted_for_good_is_rebuilt_from_the_audit_log_as_it_was_when_dropped()
    {
        var p = await ShopAsync();
        var api = $"/v1/projects/{p.Id}";
        var rows = $"{api}/collections/orders/records";

        // A life: rows added, changed and deleted, a field renamed and one dropped, an index, a description, a new name.
        (await p.Owner.PostAsJsonAsync(rows, new { id = "o3", data = new { customer = "c1", qty = 9, status = "open" } })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"{rows}/o1", new { data = new { qty = 3 } })).EnsureSuccessStatusCode();
        (await p.Owner.DeleteAsync($"{rows}/o2")).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"{api}/collections/orders/fields/qty", new { name = "quantity" })).EnsureSuccessStatusCode();
        (await p.Owner.DeleteAsync($"{api}/collections/orders/fields/note")).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{api}/collections/orders/indexes", new { fields = new[] { "status" } })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"{api}/collections/orders", new { name = "sales.orders", description = "What people bought" })).EnsureSuccessStatusCode();

        // Dropped, then deleted for good.
        var bin = (await (await p.Owner.DeleteAsync($"{api}/collections/sales.orders?confirm=sales.orders")).Json())["id"]!.GetValue<string>();
        Assert.Empty((await (await p.Owner.GetAsync($"{api}/recoverable-tables")).Json()).AsArray()); // Restorable still: not this.
        (await p.Owner.DeleteAsync($"{api}/dropped-tables/{bin}?confirm=sales.orders")).EnsureSuccessStatusCode();

        var listed = Assert.Single((await (await p.Owner.GetAsync($"{api}/recoverable-tables")).Json()).AsArray())!;
        Assert.Equal("sales.orders", listed["table"]!.GetValue<string>());
        Assert.Equal(2, listed["rows"]!.GetValue<long>());
        var seq = listed["id"]!.GetValue<long>();

        // Its name taken in the meantime: recovered under another, rows as they were at the drop.
        (await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "sales.orders", fields = new[] { new { name = "x", type = "string" } } })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"{api}/recoverable-tables/{seq}/recover", new { })).StatusCode);
        var res = await p.Owner.PostAsJsonAsync($"{api}/recoverable-tables/{seq}/recover", new { name = "sales.orders_back" });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var back = await res.Json();
        Assert.Equal(2, back["rows"]!.GetValue<long>());
        var table = back["table"]!;
        Assert.Equal("What people bought", table["description"]!.GetValue<string>());
        Assert.Contains(table["fields"]!.AsArray(), f => f!["name"]!.GetValue<string>() == "quantity");
        Assert.DoesNotContain(table["fields"]!.AsArray(), f => f!["name"]!.GetValue<string>() == "note");
        Assert.Contains(table["fields"]!.AsArray(), f => f!["references"]?.GetValue<string>() == "customers");
        Assert.Contains(table["indexes"]!.AsArray(), i => i!["fields"]![0]!.GetValue<string>() == "status");

        var o1 = await RowAsync(p.Owner, p.Id, "sales.orders_back", "o1");
        Assert.Equal(3, o1["quantity"]!.GetValue<int>());
        Assert.Null(o1["note"]);
        Assert.Null(o1["qty"]);
        Assert.Equal(9, (await RowAsync(p.Owner, p.Id, "sales.orders_back", "o3"))["quantity"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"{api}/collections/sales.orders_back/records/o2")).StatusCode);

        // Each row came back as an audited change, the check holds, and it is no longer offered.
        var history = (await (await p.Owner.GetAsync($"{api}/collections/sales.orders_back/records/o1/history")).Json()).AsArray();
        Assert.Contains(history, e => e!["detail"]?.GetValue<string>()?.StartsWith("recovered from the audit log") == true);
        Assert.True((await (await p.Owner.GetAsync($"{api}/audit/verify")).Json())["valid"]!.GetValue<bool>());
        Assert.Empty((await (await p.Owner.GetAsync($"{api}/recoverable-tables")).Json()).AsArray());
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"{api}/recoverable-tables/{seq}/recover", new { name = "again" })).StatusCode);
    }

    [Fact]
    public async Task A_project_can_be_renamed_and_deleted_for_good()
    {
        var p = await ShopAsync();
        var renamed = await (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}", new { name = "Shop NZ" })).Json();
        Assert.Equal("Shop NZ", renamed["name"]!.GetValue<string>());
        host.WithControl(c => Assert.Equal("Shop NZ", c.Directory.Single(d => d.ProjectId == p.Id).Name));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}?confirm=Shop")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}?confirm=Shop%20NZ")).StatusCode);
        var gone = await p.Owner.GetAsync($"/v1/projects/{p.Id}");
        Assert.True(gone.StatusCode == HttpStatusCode.Unauthorized, $"{(int)gone.StatusCode}: {(await gone.Content.ReadAsStringAsync())[..Math.Min(3000, (int)(gone.Content.Headers.ContentLength ?? 3000))]}"); // Its keys went with it.
        host.WithDb(p.Id, db =>
        {
            Assert.False(db.Projects.Any(x => x.Id == p.Id));
            Assert.False(db.Records.Any(x => x.ProjectId == p.Id));
            Assert.False(db.AuditEntries.Any(x => x.ProjectId == p.Id));
        });
        host.WithControl(c =>
        {
            Assert.False(c.Directory.Any(d => d.ProjectId == p.Id));
            Assert.False(c.KeyDirectory.Any(k => k.ProjectId == p.Id));
        });
    }
    [Fact]
    public async Task Row_counts_per_table_can_be_read_for_one_schema_and_leave_out_deleted_rows()
    {
        var p = await ShopAsync();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "crm.leads", fields = new object[] { new { name = "email", type = "string" } },
        })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/crm.leads/records", new { id = "l1", data = new { email = "a@example.com" } })).EnsureSuccessStatusCode();
        (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}/collections/orders/records/o2")).EnsureSuccessStatusCode();

        var publicCounts = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collection-counts?schema=public")).Json();
        Assert.Equal(1, publicCounts["customers"]!.GetValue<long>());
        Assert.Equal(1, publicCounts["orders"]!.GetValue<long>());
        Assert.Null(publicCounts["crm.leads"]);

        var crm = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collection-counts?schema=crm")).Json();
        Assert.Equal(1, crm["crm.leads"]!.GetValue<long>());
        Assert.Single(crm.AsObject());

        var all = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collection-counts")).Json();
        Assert.Equal(3, all.AsObject().Count);
    }
}
