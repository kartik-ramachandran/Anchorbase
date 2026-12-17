using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Tests;

/// <summary>The medallion layers: bronze (audit log and raw sources), silver (typed tables), gold (aggregates), the lake.</summary>
public sealed class LayerTests(TestHost host) : IClassFixture<TestHost>
{
    private static object Customer(string name, string manager, int employees, decimal credit, string segment = "small_business") => new
    {
        name, account_manager = manager, country = "NZ", segment, status = "active", employees, credit_limit = credit,
    };

    private async Task<TestHost.NewProject> BillingProjectAsync()
    {
        var p = await host.CreateProjectAsync("Billing");
        (await p.Owner.PostAsync($"/v1/projects/{p.Id}/packs/billing/install", null)).EnsureSuccessStatusCode();
        return p;
    }

    private static async Task<JsonNode> SqlAsync(HttpClient client, string projectId, string query)
    {
        var res = await client.PostAsJsonAsync($"/v1/projects/{projectId}/silver/sql", new { query });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return await res.Json();
    }

    // ---------------------------------------------------------------- Silver

    [Fact]
    public async Task Silver_tables_are_typed_and_follow_every_write_including_approvals()
    {
        if (!TestHost.OnPostgres) return; // Silver is PostgreSQL tables.
        var p = await BillingProjectAsync();
        var rows = $"/v1/projects/{p.Id}/collections/customers/records";
        (await p.Owner.PostAsJsonAsync(rows, new { id = "p1", data = Customer("Kauri Traders", "Aroha", 3, 450.5m) })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(rows, new { id = "p2", data = Customer("Rimu Wholesale", "Aroha", 4, 600m) })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(rows, new { id = "p3", data = Customer("Totara Supplies", "James", 2, 300m, "mid_market") })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"{rows}/p1", new { data = new { employees = 5 } })).EnsureSuccessStatusCode();
        (await p.Owner.DeleteAsync($"{rows}/p3")).EnsureSuccessStatusCode();

        // An agent's change lands in silver only when a person approves it.
        var agent = await host.CreateAgentAsync(p, new { name = "intake", kind = "agent", grants = new[] { new { collection = "customers", read = true, write = true, requireApproval = true } } });
        var proposed = await (await agent.PostAsJsonAsync(rows, new { id = "p4", data = Customer("Nikau Foods", "James", 3, 500m) })).Json();
        var count = await SqlAsync(p.Owner, p.Id, "select count(*) as n from customers");
        Assert.Equal(2, count["rows"]![0]![0]!.GetValue<long>());
        (await p.Owner.PostAsync($"/v1/projects/{p.Id}/proposals/{proposed["proposal"]!["id"]!.GetValue<string>()}/approve", null)).EnsureSuccessStatusCode();

        var result = await SqlAsync(p.Owner, p.Id,
            "select _id, name, employees, credit_limit, _version from customers order by _id");
        var columns = result["columns"]!.AsArray().Select(c => $"{c!["name"]}:{c["type"]}").ToList();
        Assert.Contains("employees:bigint", columns);
        Assert.Contains("credit_limit:numeric", columns);
        var data = result["rows"]!.AsArray();
        Assert.Equal(["p1", "p2", "p4"], data.Select(r => r![0]!.GetValue<string>()));
        Assert.Equal(5, data[0]![2]!.GetValue<long>()); // The update.
        Assert.Equal(450.5m, data[0]![3]!.GetValue<decimal>());
        Assert.Equal(2, data[0]![4]!.GetValue<long>());

        // Real SQL: a join and an aggregate, which the REST API cannot do.
        var agg = await SqlAsync(p.Owner, p.Id, "select account_manager, count(*) n, avg(credit_limit)::numeric(10,2) avg_credit from customers group by account_manager order by account_manager");
        Assert.Equal("Aroha", agg["rows"]![0]![0]!.GetValue<string>());

        // Read-only, and nothing outside the project's silver schema.
        var write = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/silver/sql", new { query = "delete from customers" });
        Assert.Equal(HttpStatusCode.BadRequest, write.StatusCode);
        var escape = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/silver/sql", new { query = "select * from public.\"Records\"" });
        Assert.Equal(HttpStatusCode.BadRequest, escape.StatusCode);
        Assert.Contains("permission denied", (await escape.Json())["message"]!.GetValue<string>());

        // An agent that cannot read every table gets no SQL.
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/silver/sql", new { query = "select 1" })).StatusCode);

        // BI tools get their own login, which is just as limited; handing it out is audited.
        var creds = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/silver/credentials")).Json();
        await using (var conn = new Npgsql.NpgsqlConnection(creds["connectionString"]!.GetValue<string>()))
        {
            await conn.OpenAsync();
            await using var cmd = new Npgsql.NpgsqlCommand("select count(*) from customers", conn);
            Assert.Equal(3L, await cmd.ExecuteScalarAsync());
        }

        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=1000")).Json()).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "silver.credentials_viewed");
    }

    [Fact]
    public async Task Turning_silver_on_for_an_older_project_builds_it_from_the_rows_it_has()
    {
        if (!TestHost.OnPostgres) return;
        var p = await BillingProjectAsync();
        var rows = $"/v1/projects/{p.Id}/collections/customers/records";
        for (var i = 0; i < 5; i++)
            (await p.Owner.PostAsJsonAsync(rows, new { id = $"p{i}", data = Customer($"Customer {i}", "Hana", i + 1, 100m * (i + 1)) })).EnsureSuccessStatusCode();

        // As if made before silver existed.
        host.WithDb(p.Id, db =>
        {
            var schema = db.Projects.Where(x => x.Id == p.Id).Select(x => x.SilverSchema).Single()!;
            db.Database.ExecuteSqlRaw($"DROP SCHEMA \"{schema}\" CASCADE");
            db.Projects.Where(x => x.Id == p.Id).ExecuteUpdate(u => u.SetProperty(x => x.SilverSchema, (string?)null));
        });
        Assert.False((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/silver")).Json())["enabled"]!.GetValue<bool>());

        var enabled = await (await p.Owner.PostAsync($"/v1/projects/{p.Id}/silver/enable", null)).Json();
        Assert.True(enabled["enabled"]!.GetValue<bool>());
        var n = await SqlAsync(p.Owner, p.Id, "select count(*), sum(employees) from customers");
        Assert.Equal(5, n["rows"]![0]![0]!.GetValue<long>());
        Assert.Equal(15m, n["rows"]![0]![1]!.GetValue<decimal>());
    }

    [Fact]
    public async Task Silver_can_be_turned_off_and_on_again()
    {
        if (!TestHost.OnPostgres) return;
        var p = await BillingProjectAsync();
        var rows = $"/v1/projects/{p.Id}/collections/customers/records";
        (await p.Owner.PostAsJsonAsync(rows, new { id = "p1", data = Customer("Kauri Traders", "Aroha", 3, 450m) })).EnsureSuccessStatusCode();
        string schema = "";
        host.WithDb(p.Id, db => schema = db.Projects.Single(x => x.Id == p.Id).SilverSchema!);

        var off = await (await p.Owner.PostAsync($"/v1/projects/{p.Id}/silver/disable", null)).Json();
        Assert.False(off["enabled"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/silver/sql", new { query = "select 1" })).StatusCode);
        (await p.Owner.PostAsJsonAsync(rows, new { id = "p2", data = Customer("Rimu Wholesale", "James", 4, 600m) })).EnsureSuccessStatusCode(); // Writes carry on.
        host.WithDb(p.Id, db => Assert.Empty(db.Database.SqlQueryRaw<string>("SELECT nspname AS \"Value\" FROM pg_namespace WHERE nspname = {0}", schema).ToList()));

        (await p.Owner.PostAsync($"/v1/projects/{p.Id}/silver/enable", null)).EnsureSuccessStatusCode();
        var n = await SqlAsync(p.Owner, p.Id, "select count(*) from customers");
        Assert.Equal(2, n["rows"]![0]![0]!.GetValue<long>()); // Rebuilt from the rows, including the one written while off.
        var actions = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=1000")).Json()).AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("silver.disabled", actions);
        Assert.Contains("silver.enabled", actions);
    }

    // ---------------------------------------------------------------- Gold

    private static object Invoice(string status, string issuedOn, decimal amount) => new
    {
        customer_id = "c1", number = "INV-1", amount, currency = "NZD", issued_on = issuedOn, status,
    };

    private static JsonObject Group(JsonNode read, string status, string month) =>
        read["rows"]!.AsArray().Select(r => r!.AsObject()).Single(r => r["status"]!.GetValue<string>() == status && r["issued_on_month"]!.GetValue<string>() == month);

    [Fact]
    public async Task Gold_tables_follow_the_audit_log_and_can_be_checked_against_it()
    {
        var p = await BillingProjectAsync();
        var gold = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/gold")).Json()).AsArray().Select(v => v!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("invoices_by_month", gold);
        Assert.Contains("customers_by_segment", gold);

        var rows = $"/v1/projects/{p.Id}/collections/invoices/records";
        (await p.Owner.PostAsJsonAsync(rows, new { id = "v1", data = Invoice("paid", "2026-03-02", 9_000m) })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(rows, new { id = "v2", data = Invoice("paid", "2026-03-20", 11_000m) })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(rows, new { id = "v3", data = Invoice("paid", "2026-03-28", 13_000m) })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(rows, new { id = "v4", data = Invoice("draft", "2026-04-01", 7_000m) })).EnsureSuccessStatusCode();

        var read = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/gold/invoices_by_month")).Json();
        var march = Group(read, "paid", "2026-03");
        Assert.Equal(3, march["invoices"]!.GetValue<long>());
        Assert.Equal(33_000m, march["total_amount"]!.GetValue<decimal>());
        Assert.Equal(11_000m, march["average_amount"]!.GetValue<decimal>());
        Assert.Equal(9_000m, march["smallest_amount"]!.GetValue<decimal>());
        Assert.Equal(13_000m, march["largest_amount"]!.GetValue<decimal>());

        // The highest leaves (deleted), one moves month (update), one changes group (draft to paid).
        (await p.Owner.DeleteAsync($"{rows}/v3")).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"{rows}/v1", new { data = new { issued_on = "2026-02-27" } })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"{rows}/v4", new { data = new { status = "paid", issued_on = "2026-03-15" } })).EnsureSuccessStatusCode();

        read = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/gold/invoices_by_month?order=issued_on_month")).Json();
        march = Group(read, "paid", "2026-03");
        Assert.Equal(2, march["invoices"]!.GetValue<long>());
        Assert.Equal(11_000m, march["largest_amount"]!.GetValue<decimal>()); // Worked out again once 13,000 left.
        Assert.Equal(7_000m, march["smallest_amount"]!.GetValue<decimal>());
        Assert.Equal(9_000m, Group(read, "paid", "2026-02")["average_amount"]!.GetValue<decimal>());
        Assert.DoesNotContain(read["rows"]!.AsArray(), r => r!["status"]!.GetValue<string>() == "draft"); // An emptied group goes.
        Assert.Equal(2, read["rows"]!.AsArray().Count);

        // Built to the head of the chain, and an independent rebuild from the chain agrees.
        var head = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json())["lastSeq"]!.GetValue<long>();
        Assert.Equal(head, read["builtToSeq"]!.GetValue<long>());
        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/gold/invoices_by_month/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());

        // Someone edits a figure behind Anchorbase's back: the check catches it, and a rebuild puts it right.
        host.WithDb(p.Id, db =>
        {
            foreach (var row in db.GoldRows.Where(r => r.ProjectId == p.Id && r.View == "invoices_by_month").ToList())
            {
                var data = JsonNode.Parse(row.DataJson)!.AsObject();
                data["average_amount"] = 1_234_567m;
                row.DataJson = data.ToJsonString();
            }

            db.SaveChanges();
        });
        verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/gold/invoices_by_month/verify")).Json();
        Assert.False(verify["valid"]!.GetValue<bool>());
        Assert.True(verify["mismatches"]!.GetValue<int>() > 0);
        (await p.Owner.PostAsync($"/v1/projects/{p.Id}/gold/invoices_by_month/rebuild", null)).EnsureSuccessStatusCode();
        verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/gold/invoices_by_month/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());

        // Gold is read under the source table's grant.
        var reader = await host.CreateAgentAsync(p, new { name = "analyst", kind = "agent", grants = new[] { new { collection = "invoices", read = true } } });
        var outsider = await host.CreateAgentAsync(p, new { name = "intake", kind = "agent", grants = new[] { new { collection = "customers", read = true } } });
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync($"/v1/projects/{p.Id}/gold/invoices_by_month")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/v1/projects/{p.Id}/gold/invoices_by_month")).StatusCode);
        Assert.DoesNotContain((await (await outsider.GetAsync($"/v1/projects/{p.Id}/gold")).Json()).AsArray(),
            v => v!["name"]!.GetValue<string>() == "invoices_by_month");

        // A table of your own, with a filter; defining it is audited.
        var made = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/gold", new
        {
            name = "paid_by_customer",
            definition = new
            {
                source = "invoices", groupBy = new[] { "customer_id" }, where = new { status = "paid" },
                measures = new object[] { new { name = "n", op = "count" }, new { name = "avg_amount", op = "avg", field = "amount" } },
            },
        });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var mine = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/gold/paid_by_customer")).Json();
        Assert.Equal(3, mine["rows"]![0]!["n"]!.GetValue<long>());
        var bad = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/gold", new
        {
            name = "broken", definition = new { source = "invoices", measures = new object[] { new { name = "x", op = "sum", field = "status" } } },
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bad.StatusCode);
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=1000")).Json()).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "gold.defined" && e["recordId"]?.GetValue<string>() == "paid_by_customer");
    }

    // ---------------------------------------------------------------- Bronze and the lake

    [Fact]
    public async Task Imports_keep_their_raw_source_and_the_lake_is_a_checkable_copy_of_the_chain()
    {
        using var h = new TestHost();
        h.Settings["Anchorbase:Lake:MaxRowsPerPart"] = "4";
        var p = await h.CreateProjectAsync("Lake");
        var csv = string.Join('\n', "id,region,total", "1,Auckland,950", "2,Wellington,1200", "3,Auckland,1010") + '\n';
        var applied = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/apply",
            new { source = new { kind = "csv", text = csv, tableName = "sales" } })).Json();
        Assert.Equal(3, applied["inserted"]!.GetValue<int>());
        var sourceId = applied["source"]!["id"]!.GetValue<string>();

        // Bronze keeps the file byte for byte, with its hash in the audit log, and each row names it.
        var kept = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/imports")).Json()).AsArray().Single()!;
        Assert.Equal(sourceId, kept["id"]!.GetValue<string>());
        var raw = await p.Owner.GetAsync($"/v1/projects/{p.Id}/imports/{sourceId}/source");
        Assert.Equal(csv, await raw.Content.ReadAsStringAsync());
        Assert.Equal(kept["sha256"]!.GetValue<string>(), raw.Headers.GetValues("X-Anchorbase-Sha256").Single());
        var history = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/sales/records/1/history")).Json()).AsArray();
        Assert.Contains(sourceId, history[0]!["detail"]!.GetValue<string>());

        // Gold over the imported table, then everything to the lake.
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/gold", new
        {
            name = "by_region",
            definition = new { source = "sales", groupBy = new[] { "region" }, measures = new object[] { new { name = "n", op = "count" }, new { name = "avg_total", op = "avg", field = "total" } } },
        })).EnsureSuccessStatusCode();
        var exported = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/lake/export", new { })).Json();
        var head = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json())["lastSeq"]!.GetValue<long>();
        Assert.Equal(head, exported["audit"]!["lastSeq"]!.GetValue<long>());
        Assert.True(exported["audit"]!["parts"]!.GetValue<int>() >= 3); // Four entries to a part.
        Assert.Single(exported["silver"]!.AsArray());
        Assert.Single(exported["gold"]!.AsArray());

        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/lake/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());
        Assert.Equal(head, verify["toSeq"]!.GetValue<long>());

        // The files are plain Parquet: the silver snapshot reads back with its typed columns.
        var files = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/lake")).Json())["files"]!.AsArray().Select(f => f!.GetValue<string>()).ToList();
        var snapshot = files.Single(f => f.StartsWith("silver/sales/snapshot-", StringComparison.Ordinal));
        await using (var stream = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/lake/files/{snapshot}")).Content.ReadAsStreamAsync())
        {
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);
            buffer.Position = 0;
            await using var reader = await Parquet.ParquetReader.CreateAsync(buffer);
            Assert.Equal(3, reader.OpenRowGroupReader(0).RowCount);
            Assert.Contains(reader.Schema.GetDataFields(), f => f.Name == "region");
        }

        // More changes export as a new part that links to the last one.
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/sales/records/2", new { data = new { total = 1_250 } })).EnsureSuccessStatusCode();
        await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/lake/export", new { silver = false, gold = false });
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/lake/verify")).Json())["valid"]!.GetValue<bool>());

        // Anyone changing a file in the lake, or the kept source, is caught.
        var part = files.First(f => f.StartsWith("bronze/audit/part-", StringComparison.Ordinal) && f.EndsWith(".parquet", StringComparison.Ordinal));
        var path = Path.Combine(h.StorageRoot, "lake", p.Id, part.Replace('/', Path.DirectorySeparatorChar));
        var bytes = await File.ReadAllBytesAsync(path);
        bytes[bytes.Length / 2] ^= 0xFF;
        await File.WriteAllBytesAsync(path, bytes);
        verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/lake/verify")).Json();
        Assert.False(verify["valid"]!.GetValue<bool>());

        var keptPath = Path.Combine(h.StorageRoot, kept["key"]!.GetValue<string>().Replace('/', Path.DirectorySeparatorChar));
        await File.AppendAllTextAsync(keptPath, "4,Sneaky,1");
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.GetAsync($"/v1/projects/{p.Id}/imports/{sourceId}/source")).StatusCode);
    }
}
