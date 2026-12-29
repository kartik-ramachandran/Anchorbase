using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>What changes around a proposal while it waits: rows it points at, rows a delete takes with it, rows deleted under it.</summary>
public sealed class ProposalBasisTests(TestHost host) : IClassFixture<TestHost>
{
    private sealed record Shop(TestHost.NewProject P, HttpClient Agent)
    {
        public string Api => $"/v1/projects/{P.Id}";
        public string Rows(string table) => $"{Api}/collections/{table}/records";
    }

    private static async Task<JsonNode> OkAsync(HttpResponseMessage res)
    {
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Json();
    }

    private async Task<Shop> ShopAsync(object[]? policies = null)
    {
        var p = await host.CreateProjectAsync("Basis");
        var api = $"/v1/projects/{p.Id}";
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections", new
        {
            name = "customers", fields = new object[] { new { name = "name", type = "string" }, new { name = "status", type = "string" }, new { name = "phone", type = "string" }, new { name = "credit_limit", type = "number" } },
        }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections", new
        {
            name = "invoices", fields = new object[] { new { name = "customer", type = "string", references = "customers", onDelete = "cascade" }, new { name = "total", type = "number" } },
        }));
        foreach (var id in new[] { "c1", "c2" })
            await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/customers/records", new { id, data = new { name = $"Customer {id}", status = "active", phone = "1", credit_limit = 5000 } }));
        if (policies is not null) await OkAsync(await p.Owner.PutAsJsonAsync($"{api}/governance", new { policies }));
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "billing agent", kind = "agent",
            grants = new object[]
            {
                new { collection = "invoices", read = true, write = true, delete = true, requireApproval = true },
                new { collection = "customers", read = true, write = true, delete = true, requireApproval = true, fields = new[] { "name", "status", "phone" } },
            },
        });
        return new Shop(p, agent);
    }

    private static async Task<string> ProposeInvoiceAsync(Shop s, string id = "i1", string customer = "c1")
    {
        var res = await s.Agent.PostAsJsonAsync(s.Rows("invoices"), new { id, data = new { customer, total = 120 }, reason = "June hours" });
        Assert.Equal(HttpStatusCode.Accepted, res.StatusCode);
        return (await res.Json())["proposal"]!["id"]!.GetValue<string>();
    }

    private static async Task<JsonNode> PendingAsync(Shop s, string id, HttpClient? by = null) =>
        (await OkAsync(await (by ?? s.P.Owner).GetAsync($"{s.Api}/proposals?status=pending"))).AsArray().Single(p => p!["id"]!.GetValue<string>() == id)!;

    private static Task<HttpResponseMessage> ApproveAsync(Shop s, string id, object? body = null) =>
        s.P.Owner.PostAsJsonAsync($"{s.Api}/proposals/{id}/approve", body ?? new { });

    private static async Task<List<JsonNode?>> AuditAsync(Shop s) => (await OkAsync(await s.P.Owner.GetAsync($"{s.Api}/audit?limit=1000"))).AsArray().ToList();

    private static async Task ChangeCustomerAsync(Shop s, object data, string id = "c1") => await OkAsync(await s.P.Owner.PatchAsJsonAsync($"{s.Rows("customers")}/{id}", new { data }));

    [Fact]
    public async Task A_changed_parent_is_shown_to_the_approver_and_noted_when_they_go_ahead()
    {
        var s = await ShopAsync();
        var id = await ProposeInvoiceAsync(s);
        Assert.Null((await PendingAsync(s, id))["parentChanges"]);

        await ChangeCustomerAsync(s, new { status = "on_hold", credit_limit = 100 });
        var change = Assert.Single((await PendingAsync(s, id))["parentChanges"]!.AsArray())!;
        Assert.Equal("customer", change["field"]!.GetValue<string>());
        var status = change["fields"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "status")!;
        Assert.Equal("active", status["before"]!.GetValue<string>());
        Assert.Equal("on_hold", status["now"]!.GetValue<string>());

        // The agent hears of the status, but not of the credit limit its grant hides.
        var seen = (await PendingAsync(s, id, s.Agent))["parentChanges"]!.ToJsonString();
        Assert.Contains("on_hold", seen);
        Assert.DoesNotContain("credit_limit", seen);

        await OkAsync(await ApproveAsync(s, id));
        Assert.Contains(await AuditAsync(s), e => e!["action"]!.GetValue<string>() == "record.created" && e["recordId"]?.GetValue<string>() == "i1"
            && e["detail"]!.GetValue<string>().Contains("customer customers 'c1' changed (") && e["detail"]!.GetValue<string>().Contains("status"));

        // A change that was put back is no change.
        var second = await ProposeInvoiceAsync(s, "i2", "c2");
        await ChangeCustomerAsync(s, new { status = "on_hold" }, "c2");
        await ChangeCustomerAsync(s, new { status = "active" }, "c2");
        Assert.Null((await PendingAsync(s, second))["parentChanges"]);
    }

    [Fact]
    public async Task A_policy_stops_a_proposal_when_the_fields_it_names_change_and_only_those()
    {
        var s = await ShopAsync(
        [
            new { name = "Invoices are checked", table = "invoices", action = "require" },
            new { name = "Customer must stand", table = "invoices", action = "require", stopIfChanged = new[] { "customer.status", "customer.credit_limit" } },
        ]);
        var fine = await ProposeInvoiceAsync(s);
        await ChangeCustomerAsync(s, new { phone = "2" });
        await OkAsync(await ApproveAsync(s, fine)); // A phone number is not the policy's business.

        // The second policy's stop holds although the first one decided.
        var stopped = await ProposeInvoiceAsync(s, "i2");
        await ChangeCustomerAsync(s, new { status = "on_hold" });
        Assert.Equal("status", (await PendingAsync(s, stopped))["parentChanges"]![0]!["stops"]![0]!.GetValue<string>());
        var res = await ApproveAsync(s, stopped);
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        var decided = (await res.Json())["proposal"]!;
        Assert.Equal("conflicted", decided["status"]!.GetValue<string>());
        Assert.Contains("Customer must stand", decided["decisionNote"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await s.P.Owner.GetAsync($"{s.Rows("invoices")}/i2")).StatusCode);

        // Pointing it at another customer while approving takes the changed one out of it.
        var moved = await ProposeInvoiceAsync(s, "i3");
        await ChangeCustomerAsync(s, new { status = "closed" });
        await OkAsync(await ApproveAsync(s, moved, new { data = new { customer = "c2" } }));

        // A misspelt field is refused when the policy is saved.
        foreach (var bad in new[] { "customer.statsu", "total.status", "status" })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await s.P.Owner.PutAsJsonAsync($"{s.Api}/governance",
                new { policies = new[] { new { name = "x", table = "invoices", action = "require", stopIfChanged = new[] { bad } } } })).StatusCode);
    }

    [Fact]
    public async Task A_delete_that_would_now_take_more_rows_needs_a_fresh_yes_to_exactly_those()
    {
        var s = await ShopAsync();
        async Task Invoice(string id) => await OkAsync(await s.P.Owner.PostAsJsonAsync(s.Rows("invoices"), new { id, data = new { customer = "c1", total = 1 } }));
        await Invoice("a1");
        await Invoice("a2");
        var asked = await s.Agent.DeleteAsync($"{s.Rows("customers")}/c1?reason=Closed");
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        var id = (await asked.Json())["proposal"]!["id"]!.GetValue<string>();
        var cascade = (await PendingAsync(s, id))["cascade"]!;
        Assert.Equal(2, cascade["rows"]!.GetValue<int>());
        Assert.False(cascade["grown"]!.GetValue<bool>());

        // One goes and one comes: the count is the same, the rows are not.
        await OkAsync(await s.P.Owner.DeleteAsync($"{s.Rows("invoices")}/a2"));
        await Invoice("a3");
        cascade = (await PendingAsync(s, id))["cascade"]!;
        Assert.True(cascade["grown"]!.GetValue<bool>());
        var token = cascade["token"]!.GetValue<string>();
        var refused = await ApproveAsync(s, id);
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("cascade_grown", (await refused.Json())["error"]!.GetValue<string>());
        Assert.Equal("pending", (await PendingAsync(s, id))["status"]!.GetValue<string>());

        // It grows again after they looked: the old yes does not cover it.
        await Invoice("a4");
        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(s, id, new { confirmCascade = new[] { token } })).StatusCode);
        token = (await PendingAsync(s, id))["cascade"]!["token"]!.GetValue<string>();
        await OkAsync(await ApproveAsync(s, id, new { confirmCascade = new[] { token } }));
        Assert.Empty((await OkAsync(await s.P.Owner.GetAsync(s.Rows("invoices")))).AsArray());
        Assert.Contains(await AuditAsync(s), e => e!["detail"]?.GetValue<string>().Contains("confirmed that it takes 3 other rows, 2 when proposed") == true);

        // Fewer rows than were looked at needs nothing.
        await OkAsync(await s.P.Owner.PostAsJsonAsync(s.Rows("invoices"), new { id = "b1", data = new { customer = "c2", total = 1 } }));
        var less = (await (await s.Agent.DeleteAsync($"{s.Rows("customers")}/c2")).Json())["proposal"]!["id"]!.GetValue<string>();
        await OkAsync(await s.P.Owner.DeleteAsync($"{s.Rows("invoices")}/b1"));
        await OkAsync(await ApproveAsync(s, less));
    }

    [Fact]
    public async Task Deleting_a_row_says_which_pending_changes_it_strands()
    {
        var s = await ShopAsync();
        var waiting = await ProposeInvoiceAsync(s);
        await s.Agent.PatchAsJsonAsync($"{s.Rows("customers")}/c1", new { data = new { phone = "9" } });

        var look = await OkAsync(await s.P.Owner.DeleteAsync($"{s.Rows("customers")}/c1?dryRun=true"));
        Assert.Equal(2, look["pendingProposals"]!.GetValue<int>());
        // An agent asking the same is not told about other people's proposals.
        Assert.Null((await OkAsync(await s.Agent.DeleteAsync($"{s.Rows("customers")}/c1?dryRun=true")))["pendingProposals"]);
        // An agent's pending delete says it to the approver.
        var del = (await (await s.Agent.DeleteAsync($"{s.Rows("customers")}/c1")).Json())["proposal"]!["id"]!.GetValue<string>();
        Assert.Equal(2, (await PendingAsync(s, del))["pendingProposals"]!.GetValue<int>());

        var gone = await OkAsync(await s.P.Owner.DeleteAsync($"{s.Rows("customers")}/c1"));
        Assert.Equal(3, gone["pendingProposals"]!.GetValue<int>());
        Assert.True((await PendingAsync(s, waiting))["parentChanges"]![0]!["gone"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Conflict, (await ApproveAsync(s, waiting)).StatusCode);
        // An ordinary delete says nothing.
        Assert.Null((await OkAsync(await s.P.Owner.DeleteAsync($"{s.Rows("customers")}/c2")))["pendingProposals"]);
    }

    [Fact]
    public async Task A_parent_and_its_children_asked_for_together_apply_together()
    {
        var s = await ShopAsync([new { name = "Stand", table = "invoices", action = "require", stopIfChanged = new[] { "customer.*" } }]);
        var children = Enumerable.Range(1, 12).Select(i => new { collection = "invoices", operation = "create", id = $"n{i}", data = (object)new { customer = "new", total = i } });
        var changes = children.Prepend(new { collection = "customers", operation = "create", id = "new", data = (object)new { name = "New customer" } })
            .Append(new { collection = "customers", operation = "update", id = "c1", data = (object)new { phone = "5" } })
            .Append(new { collection = "invoices", operation = "create", id = "o1", data = (object)new { customer = "c1", total = 9 } }).ToArray();
        var set = await s.Agent.PostAsJsonAsync($"{s.Api}/changesets", new { reason = "New customer with invoices", changes });
        Assert.True(set.StatusCode == HttpStatusCode.Accepted, await set.Content.ReadAsStringAsync());
        var setId = (await set.Json())["changeSet"]!.GetValue<string>();
        // The set changes c1 itself: that is not something that moved under it, whatever the policy says.
        await OkAsync(await s.P.Owner.PostAsJsonAsync($"{s.Api}/changesets/{setId}/approve", new { }));
        Assert.Equal(13, (await OkAsync(await s.P.Owner.GetAsync(s.Rows("invoices")))).AsArray().Count);

        // Someone else changing c1 while a set waits does stop it, whole.
        var again = await OkAsync(await s.Agent.PostAsJsonAsync($"{s.Api}/changesets", new { changes = new[] { new { collection = "invoices", operation = "create", id = "o2", data = new { customer = "c1", total = 1 } }, new { collection = "invoices", operation = "create", id = "o3", data = new { customer = "c2", total = 1 } } } }));
        await ChangeCustomerAsync(s, new { phone = "6" });
        Assert.Equal(HttpStatusCode.Conflict, (await s.P.Owner.PostAsJsonAsync($"{s.Api}/changesets/{again["changeSet"]!.GetValue<string>()}/approve", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await s.P.Owner.GetAsync($"{s.Rows("invoices")}/o3")).StatusCode);

        // A child of a row the same set deletes is refused.
        Assert.False((await s.Agent.PostAsJsonAsync($"{s.Api}/changesets", new { changes = new object[] { new { collection = "customers", operation = "delete", id = "c2" }, new { collection = "invoices", operation = "create", id = "o4", data = new { customer = "c2", total = 1 } } } })).IsSuccessStatusCode);
    }
}
