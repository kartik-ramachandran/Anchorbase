using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;

namespace Anchorbase.Tests;

/// <summary>Changes made straight in the database, around Anchorbase: the audit check finds them.</summary>
public sealed class IntegrityTests(TestHost host) : IClassFixture<TestHost>
{
    private async Task<TestHost.NewProject> ProjectAsync()
    {
        var p = await host.CreateProjectAsync();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "customers",
            fields = new object[]
            {
                new { name = "name", type = "string", required = true },
                new { name = "credit_limit", type = "number" },
                new { name = "status", type = "string" },
            },
        })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "v1", data = new { name = "Harbour Foods", credit_limit = 5000, status = "draft" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "v2", data = new { name = "Kauri Traders", credit_limit = 12500.50, status = "draft" } })).EnsureSuccessStatusCode();
        return p;
    }

    private static string Rows(TestHost.NewProject p, string table = "customers") => $"/v1/projects/{p.Id}/collections/{table}/records";

    private static async Task<JsonNode> VerifyAsync(TestHost.NewProject p) => await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();

    private static void AssertValid(JsonNode check) => Assert.True(check["valid"]!.GetValue<bool>(), check.ToJsonString());

    private static string AssertOneBadRow(JsonNode check, string id)
    {
        Assert.False(check["valid"]!.GetValue<bool>(), check.ToJsonString());
        Assert.Null(check["brokenAtSeq"]); // The log itself is fine.
        var bad = Assert.Single(check["rows"]!["problems"]!.AsArray())!;
        Assert.Equal(id, bad["id"]!.GetValue<string>());
        return bad["problem"]!.GetValue<string>();
    }

    /// <summary>What someone with a database password can do: no API, no audit entry.</summary>
    private void Directly(TestHost.NewProject p, Action<AnchorDb, RecordRow> change, string id = "v1") => host.WithDb(p.Id, db =>
    {
        change(db, db.Records.Single(r => r.ProjectId == p.Id && r.Id == id));
        db.SaveChanges();
    });

    private const string Inflated = """{"name":"Harbour Foods","credit_limit":50000,"status":"draft"}""";

    [Fact]
    public async Task A_row_edited_directly_is_found_and_the_field_is_named()
    {
        var p = await ProjectAsync();
        var before = await VerifyAsync(p);
        AssertValid(before);
        Assert.Equal(2, before["rows"]!["checked"]!.GetValue<long>());

        Directly(p, (_, r) => r.DataJson = Inflated);

        var problem = AssertOneBadRow(await VerifyAsync(p), "v1");
        Assert.Contains("credit_limit", problem);
        Assert.Contains("50000", problem);
        Assert.Contains("5000", problem);
    }

    [Fact]
    public async Task A_later_change_to_another_field_does_not_hide_it_but_setting_the_field_resolves_it()
    {
        var p = await ProjectAsync();
        Directly(p, (_, r) => r.DataJson = Inflated);
        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/v1", new { data = new { status = "on_hold" } })).EnsureSuccessStatusCode();

        var problem = AssertOneBadRow(await VerifyAsync(p), "v1");
        Assert.Contains("credit_limit", problem);

        // A person looks at it and sets the right limit, through Anchorbase: that is on the record.
        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/v1", new { data = new { credit_limit = 5000 } })).EnsureSuccessStatusCode();
        AssertValid(await VerifyAsync(p));
    }

    [Fact]
    public async Task Rows_deleted_added_or_rolled_back_directly_are_found()
    {
        var p = await ProjectAsync();
        Directly(p, (db, r) => db.Records.Remove(r));
        Assert.Contains("missing", AssertOneBadRow(await VerifyAsync(p), "v1"));

        var q = await ProjectAsync();
        host.WithDb(q.Id, db =>
        {
            db.Records.Add(new RecordRow { ProjectId = q.Id, Collection = "customers", Id = "v9", DataJson = Inflated, Version = 1, Seq = 3, UpdatedAt = DateTime.UtcNow, UpdatedBy = "x" });
            db.SaveChanges();
        });
        Assert.Contains("added", AssertOneBadRow(await VerifyAsync(q), "v9"));

        // Put back to an earlier state that really existed, with its real sequence number.
        var s = await ProjectAsync();
        RecordRow old = null!;
        host.WithDb(s.Id, db => old = db.Records.Single(r => r.ProjectId == s.Id && r.Id == "v1"));
        (await s.Owner.PatchAsJsonAsync($"{Rows(s)}/v1", new { data = new { credit_limit = 8000 } })).EnsureSuccessStatusCode();
        Directly(s, (_, r) => (r.DataJson, r.Seq, r.Version) = (old.DataJson, old.Seq, old.Version));
        Assert.Contains("last recorded change", AssertOneBadRow(await VerifyAsync(s), "v1"));

        // A delete undone.
        var t = await ProjectAsync();
        (await t.Owner.DeleteAsync($"{Rows(t)}/v1")).EnsureSuccessStatusCode();
        AssertValid(await VerifyAsync(t));
        Directly(t, (_, r) => (r.DataJson, r.Deleted) = (Inflated, false));
        AssertOneBadRow(await VerifyAsync(t), "v1");
    }

    [Fact]
    public async Task Changing_fields_and_tables_is_not_tampering()
    {
        var p = await ProjectAsync();
        var table = $"/v1/projects/{p.Id}/collections/customers";
        (await p.Owner.PatchAsJsonAsync($"{table}/fields/credit_limit", new { name = "limit" })).EnsureSuccessStatusCode();
        AssertValid(await VerifyAsync(p));

        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/v1", new { data = new { status = "on_hold" } })).EnsureSuccessStatusCode();
        AssertValid(await VerifyAsync(p));

        (await p.Owner.PostAsJsonAsync($"{table}/fields", new { name = "credit_limit", type = "number" })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/v2", new { data = new { credit_limit = 1 } })).EnsureSuccessStatusCode();
        (await p.Owner.DeleteAsync($"{table}/fields/status")).EnsureSuccessStatusCode();
        AssertValid(await VerifyAsync(p));

        // Renamed, then a new table takes the old name, with a row of the same id.
        (await p.Owner.PatchAsJsonAsync(table, new { name = "accounts" })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "customers", fields = new[] { new { name = "note", type = "string" } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "v1", data = new { note = "new" } })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"{Rows(p, "accounts")}/v1", new { data = new { limit = 2e6 } })).EnsureSuccessStatusCode();
        AssertValid(await VerifyAsync(p));

        // Tampering is still seen through all of that.
        host.WithDb(p.Id, db =>
        {
            db.Records.Single(r => r.ProjectId == p.Id && r.Collection == "accounts" && r.Id == "v2").DataJson = """{"name":"Kauri Traders","limit":7,"credit_limit":1}""";
            db.SaveChanges();
        });
        Assert.Contains("limit is 7", AssertOneBadRow(await VerifyAsync(p), "v2"));

        // Dropped, the table waits to be restored and the check still watches its rows; deleted for good, they go.
        var dropped = await (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}/collections/accounts?confirm=accounts")).Json();
        Assert.Contains("limit is 7", AssertOneBadRow(await VerifyAsync(p), "v2"));
        (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}/dropped-tables/{dropped["id"]}?confirm=accounts")).EnsureSuccessStatusCode();
        AssertValid(await VerifyAsync(p));
        (await p.Owner.DeleteAsync($"{Rows(p)}/v1")).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "v1", data = new { note = "again" } })).EnsureSuccessStatusCode();
        AssertValid(await VerifyAsync(p));
    }
}
