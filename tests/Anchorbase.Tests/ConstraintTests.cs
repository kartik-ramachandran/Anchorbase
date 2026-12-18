using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>Unique fields and indexes, defaults, checks, and what deleting a referenced row does.</summary>
public sealed class ConstraintTests(TestHost host) : IClassFixture<TestHost>
{
    private static string Rows(TestHost.NewProject p, string table) => $"/v1/projects/{p.Id}/collections/{table}/records";

    private static async Task TableAsync(TestHost.NewProject p, string name, params object[] fields) =>
        Assert.Equal(HttpStatusCode.Created, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name, fields })).StatusCode);

    [Fact]
    public async Task Unique_fields_defaults_and_checks_hold_for_every_write()
    {
        var p = await host.CreateProjectAsync("Constraints");
        await TableAsync(p, "customers",
            new { name = "email", type = "string", unique = true, pattern = "^[^@]+@[^@]+$" },
            new { name = "code", type = "string", minLength = 3, maxLength = 3 },
            new { name = "credit_limit", type = "number", min = 0, max = 100000, @default = 1000 },
            new { name = "status", type = "string", values = new[] { "active", "closed" }, @default = "active" },
            new { name = "opened_at", type = "datetime", @default = "now" },
            new { name = "ref", type = "string", @default = "uuid" });

        var made = await (await p.Owner.PostAsJsonAsync(Rows(p, "customers"), new { id = "c1", data = new { email = "a@example.test", code = "AAA" } })).Json();
        var data = made["data"]!;
        Assert.Equal(1000m, data["credit_limit"]!.GetValue<decimal>());
        Assert.Equal("active", data["status"]!.GetValue<string>());
        Assert.NotNull(data["opened_at"]);
        Assert.True(Guid.TryParse(data["ref"]!.GetValue<string>(), out _));

        // Unique: on create, on update, and twice within one batch.
        var dup = await p.Owner.PostAsJsonAsync(Rows(p, "customers"), new { id = "c2", data = new { email = "a@example.test", code = "BBB" } });
        Assert.Equal(HttpStatusCode.Conflict, dup.StatusCode);
        Assert.Contains("must be unique", (await dup.Json())["message"]!.GetValue<string>());
        (await p.Owner.PostAsJsonAsync(Rows(p, "customers"), new { id = "c2", data = new { email = "b@example.test", code = "BBB" } })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PatchAsJsonAsync($"{Rows(p, "customers")}/c2", new { data = new { email = "a@example.test" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.PatchAsJsonAsync($"{Rows(p, "customers")}/c2", new { data = new { code = "CCC" } })).StatusCode);
        var batch = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/sync/push", new
        {
            changes = new object[]
            {
                new { collection = "customers", operation = "create", id = "c3", data = new { email = "same@example.test", code = "DDD" } },
                new { collection = "customers", operation = "create", id = "c4", data = new { email = "same@example.test", code = "EEE" } },
            },
        });
        var results = (await batch.Json())["results"]!.AsArray();
        Assert.Equal("applied", results[0]!["status"]!.GetValue<string>());
        Assert.Equal("conflict", results[1]!["status"]!.GetValue<string>());

        // Checks.
        foreach (var bad in new object[] { new { email = "not-an-email", code = "FFF" }, new { email = "f@example.test", code = "TOOLONG" }, new { email = "g@example.test", code = "GGG", credit_limit = -1 } })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PostAsJsonAsync(Rows(p, "customers"), new { data = bad })).StatusCode);

        // A definition that makes no sense is refused.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections",
            new { name = "bad", fields = new object[] { new { name = "x", type = "string", min = 1 } } })).StatusCode);
    }

    [Fact]
    public async Task Constraints_added_later_must_already_hold()
    {
        var p = await host.CreateProjectAsync("Constraints later");
        await TableAsync(p, "invoices", new { name = "region", type = "string" }, new { name = "number", type = "integer" }, new { name = "total", type = "number" });
        foreach (var (id, region, number, total) in new[] { ("i1", "nz", 1, 10), ("i2", "au", 1, 20), ("i3", "nz", 2, -5) })
            (await p.Owner.PostAsJsonAsync(Rows(p, "invoices"), new { id, data = new { region, number, total } })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/fields/number", new { unique = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/fields/total", new { min = 0 })).StatusCode);

        // Numbers are unique per region: a unique index over both.
        Assert.Equal(HttpStatusCode.Created, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/indexes", new { fields = new[] { "region", "number" }, unique = true })).StatusCode);
        var clash = await p.Owner.PostAsJsonAsync(Rows(p, "invoices"), new { id = "i4", data = new { region = "nz", number = 1, total = 5 } });
        Assert.Equal(HttpStatusCode.Conflict, clash.StatusCode);
        Assert.Contains("unique together", (await clash.Json())["message"]!.GetValue<string>());
        (await p.Owner.PostAsJsonAsync(Rows(p, "invoices"), new { id = "i4", data = new { region = "au", number = 2, total = 5 } })).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Deleting_a_referenced_row_restricts_cascades_or_sets_null_as_each_reference_says()
    {
        var p = await host.CreateProjectAsync("On delete");
        await TableAsync(p, "customers", new { name = "name", type = "string" });
        await TableAsync(p, "invoices", new { name = "customer_id", type = "string", references = "customers", onDelete = "cascade" }, new { name = "total", type = "number" });
        await TableAsync(p, "lines", new { name = "invoice_id", type = "string", references = "invoices", onDelete = "cascade" }, new { name = "amount", type = "number" });
        await TableAsync(p, "notes", new { name = "customer_id", type = "string", references = "customers", onDelete = "set_null" }, new { name = "text", type = "string" });
        await TableAsync(p, "payments", new { name = "invoice_id", type = "string", references = "invoices", onDelete = "restrict" });

        async Task Row(string table, string id, object data) => (await p.Owner.PostAsJsonAsync(Rows(p, table), new { id, data })).EnsureSuccessStatusCode();
        async Task<bool> GoneAsync(string table, string id)
        {
            var res = await p.Owner.GetAsync($"{Rows(p, table)}/{id}");
            return res.StatusCode == HttpStatusCode.NotFound || (await res.Json())["deleted"]?.GetValue<bool>() == true;
        }
        await Row("customers", "c1", new { name = "Acme" });
        await Row("customers", "c2", new { name = "Other" });
        await Row("invoices", "i1", new { customer_id = "c1", total = 100 });
        await Row("invoices", "i2", new { customer_id = "c1", total = 50 });
        await Row("invoices", "i3", new { customer_id = "c2", total = 70 });
        await Row("lines", "l1", new { invoice_id = "i1", amount = 60 });
        await Row("lines", "l2", new { invoice_id = "i1", amount = 40 });
        await Row("notes", "n1", new { customer_id = "c1", text = "Prefers email" });
        await Row("payments", "p1", new { invoice_id = "i3" });

        // Restrict: a paid invoice's customer cannot go, because the cascade would reach a payment.
        var refused = await p.Owner.DeleteAsync($"{Rows(p, "customers")}/c2");
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("'payments'", (await refused.Json())["message"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.GetAsync($"{Rows(p, "invoices")}/i3")).StatusCode);

        // Cascade two levels, and set null: one delete, each consequence in the log.
        (await p.Owner.DeleteAsync($"{Rows(p, "customers")}/c1")).EnsureSuccessStatusCode();
        foreach (var (table, id) in new[] { ("invoices", "i1"), ("invoices", "i2"), ("lines", "l1"), ("lines", "l2") })
            Assert.True(await GoneAsync(table, id), $"{table}/{id} is still there");
        var note = await (await p.Owner.GetAsync($"{Rows(p, "notes")}/n1")).Json();
        Assert.Null(note["data"]!["customer_id"]);
        Assert.Equal("Prefers email", note["data"]!["text"]!.GetValue<string>());

        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=500")).Json()).AsArray();
        Assert.Equal(4, audit.Count(e => e!["detail"]?.GetValue<string>() == "cascade: customers 'c1' deleted" || e!["detail"]?.GetValue<string>() == "cascade: invoices 'i1' deleted"));
        Assert.Contains(audit, e => e!["detail"]?.GetValue<string>() == "set null: customers 'c1' deleted");
        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());

        // An agent's delete, approved later, cascades when it is applied.
        var agent = await host.CreateAgentAsync(p, new { name = "agent", kind = "agent", grants = new[] { new { collection = "*", read = true, write = true, delete = true, requireApproval = true } } });
        await Row("invoices", "i9", new { customer_id = "c2", total = 1 });
        await Row("lines", "l9", new { invoice_id = "i9", amount = 1 });
        var proposal = await (await agent.DeleteAsync($"{Rows(p, "invoices")}/i9")).Json();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposal["proposal"]!["id"]}/approve", new { })).EnsureSuccessStatusCode();
        Assert.True(await GoneAsync("lines", "l9"));
    }
}
