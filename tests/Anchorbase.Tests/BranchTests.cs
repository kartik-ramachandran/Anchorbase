using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>Preview branches: made from a project, changed, compared, merged back, deleted.</summary>
public sealed class BranchTests(TestHost host) : IClassFixture<TestHost>
{
    [Fact]
    public async Task A_branch_is_changed_compared_merged_and_deleted()
    {
        var p = await host.CreateProjectAsync("Billing");
        var api = $"/v1/projects/{p.Id}";
        (await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "customers", fields = new object[] { new { name = "name", type = "string" }, new { name = "credit_limit", type = "number" } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{api}/collections", new
        {
            name = "invoices", fields = new object[] { new { name = "customer_id", type = "string", references = "customers" }, new { name = "total", type = "number" }, new { name = "legacy_code", type = "string" } },
        })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{api}/collections/invoices/indexes", new { fields = new[] { "customer_id" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{api}/functions", new { name = "hello", code = "export default async () => 'v1';" })).EnsureSuccessStatusCode();
        foreach (var id in new[] { "c1", "c2" })
            (await p.Owner.PostAsJsonAsync($"{api}/collections/customers/records", new { id, data = new { name = id, credit_limit = 1000 } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{api}/collections/invoices/records", new { id = "i1", data = new { customer_id = "c1", total = 10 } })).EnsureSuccessStatusCode();

        // A branch, with a copy of the rows.
        var made = await p.Owner.PostAsJsonAsync($"{api}/branches", new { name = "feature/limits", withData = true });
        Assert.True(made.IsSuccessStatusCode, await made.Content.ReadAsStringAsync());
        var branch = await made.Json();
        var branchId = branch["project"]!["id"]!.GetValue<string>();
        Assert.Equal(3, branch["copied"]!["rows"]!.GetValue<int>());
        var b = host.As(branch["ownerKey"]!["secret"]!.GetValue<string>());
        var bapi = $"/v1/projects/{branchId}";
        Assert.Equal(2, (await (await b.GetAsync($"{bapi}/collections/customers/records")).Json()).AsArray().Count);
        Assert.Equal("v1", (await (await b.PostAsJsonAsync($"{bapi}/functions/hello/invoke", new { })).Content.ReadAsStringAsync()).Trim('"'));

        // Changes in the branch: a new unique field, a new check, a new table, new code, a policy, a dropped field.
        (await b.PostAsJsonAsync($"{bapi}/collections/customers/fields", new { name = "email", type = "string", unique = true })).EnsureSuccessStatusCode();
        (await b.PatchAsJsonAsync($"{bapi}/collections/customers/fields/credit_limit", new { min = 0 })).EnsureSuccessStatusCode();
        (await b.PostAsJsonAsync($"{bapi}/collections", new { name = "notes", fields = new object[] { new { name = "customer_id", type = "string", references = "customers", onDelete = "cascade" }, new { name = "text", type = "string" } } })).EnsureSuccessStatusCode();
        (await b.PatchAsJsonAsync($"{bapi}/functions/hello", new { code = "export default async () => 'v2';" })).EnsureSuccessStatusCode();
        (await b.PutAsJsonAsync($"{bapi}/governance", new { policies = new[] { new { name = "Big rises need two", table = "customers", operation = "update", action = "two_people" } } })).EnsureSuccessStatusCode();
        (await b.DeleteAsync($"{bapi}/collections/invoices/fields/legacy_code")).EnsureSuccessStatusCode();
        (await b.PostAsJsonAsync($"{bapi}/collections/notes/records", new { id = "n1", data = new { customer_id = "c1", text = "test data" } })).EnsureSuccessStatusCode();

        var diff = (await (await p.Owner.GetAsync($"{api}/branches/{branchId}/diff")).Json()).AsArray();
        string[] Kinds(JsonArray a) => a.Select(c => $"{c!["kind"]} {c["target"]}").ToArray();
        Assert.Contains("table.add notes", Kinds(diff));
        Assert.Contains("field.add customers.email", Kinds(diff));
        Assert.Contains("field.change customers.credit_limit", Kinds(diff));
        Assert.Contains("function.change hello", Kinds(diff));
        Assert.Contains("governance.change governance", Kinds(diff));
        Assert.Contains(diff, c => c!["kind"]!.GetValue<string>() == "field.drop" && c["destructive"]!.GetValue<bool>());

        // A dry run says what would happen; the merge leaves drops out unless asked.
        var dry = await (await p.Owner.PostAsJsonAsync($"{api}/branches/{branchId}/merge", new { dryRun = true })).Json();
        Assert.Single(dry["skipped"]!.AsArray());
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"{api}/collections/notes/records")).StatusCode);
        var merged = await (await p.Owner.PostAsJsonAsync($"{api}/branches/{branchId}/merge", new { })).Json();
        Assert.True(merged["merged"]!.GetValue<bool>(), merged.ToJsonString());

        var tables = (await (await p.Owner.GetAsync($"{api}/collections")).Json()).AsArray();
        var customers = tables.Single(t => t!["name"]!.GetValue<string>() == "customers")!["fields"]!.AsArray();
        Assert.True(customers.Single(f => f!["name"]!.GetValue<string>() == "email")!["unique"]!.GetValue<bool>());
        Assert.Equal(0m, customers.Single(f => f!["name"]!.GetValue<string>() == "credit_limit")!["min"]!.GetValue<decimal>());
        Assert.Contains(tables, t => t!["name"]!.GetValue<string>() == "notes");
        Assert.Contains(tables.Single(t => t!["name"]!.GetValue<string>() == "invoices")!["fields"]!.AsArray(), f => f!["name"]!.GetValue<string>() == "legacy_code");
        Assert.Empty((await (await p.Owner.GetAsync($"{api}/collections/notes/records")).Json()).AsArray()); // Rows are not merged.
        Assert.Equal("v2", (await (await p.Owner.PostAsJsonAsync($"{api}/functions/hello/invoke", new { })).Content.ReadAsStringAsync()).Trim('"'));
        Assert.Equal("Big rises need two", (await (await p.Owner.GetAsync($"{api}/governance")).Json())["policies"]![0]!["name"]!.GetValue<string>());
        var audit = (await (await p.Owner.GetAsync($"{api}/audit?limit=500")).Json()).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "branch.merged");

        // Asked for, the drop goes through too; then nothing is left to merge.
        var withDrop = await (await p.Owner.PostAsJsonAsync($"{api}/branches/{branchId}/merge", new { allowDrop = true })).Json();
        Assert.True(withDrop["merged"]!.GetValue<bool>(), withDrop.ToJsonString());
        Assert.Empty((await (await p.Owner.GetAsync($"{api}/branches/{branchId}/diff")).Json()).AsArray());

        // Deleted: gone from the list, and its project with it.
        Assert.Single((await (await p.Owner.GetAsync($"{api}/branches")).Json()).AsArray());
        Assert.Equal(HttpStatusCode.NoContent, (await p.Owner.DeleteAsync($"{api}/branches/{branchId}")).StatusCode);
        Assert.Empty((await (await p.Owner.GetAsync($"{api}/branches")).Json()).AsArray());
        Assert.NotEqual(HttpStatusCode.OK, (await b.GetAsync($"{bapi}/collections")).StatusCode);
    }
}
