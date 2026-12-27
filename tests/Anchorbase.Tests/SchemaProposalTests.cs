using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>Agents ask for changes to the tables; a project admin decides; nothing changes before.</summary>
public sealed class SchemaProposalTests(TestHost host) : IClassFixture<TestHost>
{
    private static async Task<JsonNode> OkAsync(HttpResponseMessage res)
    {
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Json();
    }

    private async Task<TestHost.NewProject> InvoicesAsync(string name)
    {
        var p = await host.CreateProjectAsync(name);
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "invoices", fields = new object[] { new { name = "customer", type = "string" }, new { name = "total", type = "number" } },
        }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "inv-1", data = new { customer = "Kauri Hardware", total = 120 } }));
        return p;
    }

    private static async Task<JsonNode> FieldsAsync(TestHost.NewProject p) =>
        (await OkAsync(await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections"))).AsArray().Single(c => c!["name"]!.GetValue<string>() == "invoices")!["fields"]!;

    [Fact]
    public async Task An_agent_asks_for_a_field_and_it_is_added_only_when_an_admin_approves()
    {
        var p = await InvoicesAsync("Schema asks");
        var plain = await host.CreateAgentAsync(p, new { name = "reader", kind = "agent", grants = new[] { new { collection = "invoices", read = true, write = true } } });
        var agent = await host.CreateAgentAsync(p, new { name = "billing agent", kind = "agent", grants = new[] { new { collection = "invoices", read = true, write = true, schema = true } } });
        var ask = new { operation = "add_field", table = "invoices", field = new { name = "due_date", type = "date" }, reason = "Reminders need a due date." };

        // Without schema: true, asking is refused.
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsJsonAsync($"/v1/projects/{p.Id}/schema/proposals", ask)).StatusCode);

        var asked = await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/schema/proposals", ask);
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        var proposal = (await asked.Json())["proposal"]!;
        Assert.Equal("schema.add_field", proposal["operation"]!.GetValue<string>());
        // Nothing changed yet.
        Assert.DoesNotContain(FieldNames(await FieldsAsync(p)), n => n == "due_date");

        // The agent cannot approve it; the owner can.
        var id = proposal["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsync($"/v1/projects/{p.Id}/proposals/{id}/approve", null)).StatusCode);
        var decided = await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{id}/approve", new { note = "Fine." }));
        Assert.Equal("applied", decided["proposal"]!["status"]!.GetValue<string>());
        Assert.Contains(FieldNames(await FieldsAsync(p)), n => n == "due_date");

        // The log has the agent's ask, the field added as the approver, and the approval.
        var audit = (await OkAsync(await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=500"))).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "proposal.created" && e["actorName"]!.GetValue<string>() == "billing agent");
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "field.added" && e["actorKind"]!.GetValue<string>() == "owner");
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "proposal.approved" && e["detail"]!.GetValue<string>().Contains("add field invoices.due_date"));

        // Asking for a field that is already there is refused at once.
        Assert.Equal(HttpStatusCode.Conflict, (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/schema/proposals", ask)).StatusCode);
    }

    [Fact]
    public async Task A_change_that_can_no_longer_apply_is_marked_conflicted_and_changes_nothing()
    {
        var p = await InvoicesAsync("Schema conflicts");
        var agent = await host.CreateAgentAsync(p, new { name = "billing agent", kind = "agent", grants = new[] { new { collection = "invoices", read = true, write = true, schema = true } } });
        // Making a field required while a row lacks it cannot apply.
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/invoices/records", new { id = "inv-2", data = new { total = 80 } }));
        var asked = await OkAsync(await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/schema/proposals",
            new { operation = "change_field", table = "invoices", fieldName = "customer", change = new { required = true }, reason = "Every invoice has a customer." }));
        var id = asked["proposal"]!["id"]!.GetValue<string>();
        // Like a row change that no longer applies: 409, and the proposal says why.
        var answer = await p.Owner.PostAsync($"/v1/projects/{p.Id}/proposals/{id}/approve", null);
        Assert.Equal(HttpStatusCode.Conflict, answer.StatusCode);
        var decided = await answer.Json();
        Assert.Equal("conflicted", decided["proposal"]!["status"]!.GetValue<string>());
        Assert.False(string.IsNullOrEmpty(decided["proposal"]!["decisionNote"]!.GetValue<string>()));
        Assert.False((await FieldsAsync(p)).AsArray().Single(f => f!["name"]!.GetValue<string>() == "customer")!["required"]?.GetValue<bool>() ?? false);

        // Rejecting works as for any proposal; dropping a table is never something an agent can ask for.
        var drop = await OkAsync(await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/schema/proposals", new { operation = "drop_field", table = "invoices", fieldName = "total", reason = "Unused." }));
        var rejected = await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{drop["proposal"]!["id"]!.GetValue<string>()}/reject", new { note = "We use it." }));
        Assert.Equal("rejected", rejected["status"]!.GetValue<string>());
        Assert.Contains(FieldNames(await FieldsAsync(p)), n => n == "total");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/schema/proposals", new { operation = "drop_table", table = "invoices", reason = "x" })).StatusCode);
    }

    [Fact]
    public async Task A_new_table_needs_a_schema_grant_on_everything_and_works_over_mcp()
    {
        var p = await InvoicesAsync("Schema tables");
        var narrow = await host.CreateAgentAsync(p, new { name = "narrow", kind = "agent", grants = new[] { new { collection = "invoices", read = true, write = true, schema = true } } });
        var wide = await host.CreateAgentAsync(p, new { name = "designer", kind = "agent", grants = new[] { new { collection = "*", read = true, write = true, schema = true } } });
        var table = new { operation = "create_table", name = "payments", description = "Money received.", fields = new object[] { new { name = "invoice", type = "string", references = "invoices" }, new { name = "amount", type = "number", required = true } }, reason = "Track payments." };
        Assert.Equal(HttpStatusCode.Forbidden, (await narrow.PostAsJsonAsync($"/v1/projects/{p.Id}/schema/proposals", table)).StatusCode);

        // The same ask over MCP.
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "propose_schema_change", arguments = table } }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var body = await (await wide.SendAsync(request)).Content.ReadAsStringAsync();
        Assert.Contains("schema.create_table", body);
        Assert.DoesNotContain("\"isError\":true", body);

        var pending = (await OkAsync(await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending"))).AsArray().Single(x => x!["operation"]!.GetValue<string>() == "schema.create_table")!;
        await OkAsync(await p.Owner.PostAsync($"/v1/projects/{p.Id}/proposals/{pending["id"]!.GetValue<string>()}/approve", null));
        var tables = (await OkAsync(await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections"))).AsArray().Select(c => c!["name"]!.GetValue<string>());
        Assert.Contains("payments", tables);

        // And an index, asked for and approved.
        var idx = await OkAsync(await wide.PostAsJsonAsync($"/v1/projects/{p.Id}/schema/proposals", new { operation = "create_index", table = "invoices", indexFields = new[] { "customer" }, reason = "Lookups by customer are slow." }));
        Assert.Equal("applied", (await OkAsync(await p.Owner.PostAsync($"/v1/projects/{p.Id}/proposals/{idx["proposal"]!["id"]!.GetValue<string>()}/approve", null)))["proposal"]!["status"]!.GetValue<string>());
        var indexes = await p.Owner.GetStringAsync($"/v1/projects/{p.Id}/collections/invoices/indexes");
        Assert.Contains("customer", indexes);
    }

    private static List<string> FieldNames(JsonNode fields) => fields.AsArray().Select(f => f!["name"]!.GetValue<string>()).ToList();
}
