using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>Backups that are checked, a lost project restored whole, and copies as of a moment.</summary>
public sealed class BackupTests
{
    private static async Task<TestHost.NewProject> LedgerAsync(TestHost host)
    {
        var p = await host.CreateProjectAsync("Ledger");
        var api = $"/v1/projects/{p.Id}";
        (await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "accounts", fields = new object[] { new { name = "name", type = "string" }, new { name = "balance", type = "number" } } })).EnsureSuccessStatusCode();
        foreach (var (id, balance) in new[] { ("a1", 100), ("a2", 200) })
            (await p.Owner.PostAsJsonAsync($"{api}/collections/accounts/records", new { id, data = new { name = id, balance } })).EnsureSuccessStatusCode();
        (await p.Owner.PutAsJsonAsync($"{api}/governance", new { policies = new[] { new { name = "Two for big moves", table = "accounts", action = "two_people" } } })).EnsureSuccessStatusCode();
        return p;
    }

    [Fact]
    public async Task A_backup_is_checked_and_a_damaged_one_is_caught()
    {
        using var host = new TestHost();
        var p = await LedgerAsync(host);
        var made = await p.Owner.PostAsync($"/v1/projects/{p.Id}/backups", null);
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var backup = await made.Json();
        Assert.True(backup["valid"]!.GetValue<bool>(), backup.ToJsonString());
        var key = backup["key"]!.GetValue<string>();

        var list = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/backups")).Json()).AsArray();
        Assert.Equal(key, list.Single()!["key"]!.GetValue<string>());

        // Someone damages the stored file: the next check says so.
        var file = Path.Combine(host.StorageRoot, key.Replace('/', Path.DirectorySeparatorChar) + ".json.gz");
        var bytes = await File.ReadAllBytesAsync(file);
        bytes[^10] ^= 0xFF;
        await File.WriteAllBytesAsync(file, bytes);
        var check = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/backups/verify", new { key })).Json();
        Assert.False(check["valid"]!.GetValue<bool>());
        Assert.Contains("SHA-256", check["problem"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_deleted_project_is_restored_whole_under_its_own_id()
    {
        using var host = new TestHost();
        var p = await LedgerAsync(host);
        var key = (await (await p.Owner.PostAsync($"/v1/projects/{p.Id}/backups", null)).Json())["key"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.NoContent, (await p.Owner.DeleteAsync($"/v1/projects/{p.Id}?confirm=Ledger")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).StatusCode);

        var admin = host.As(TestHost.AdminKey);
        Assert.Equal(key, (await (await admin.GetAsync($"/v1/admin/backups/{p.Id}")).Json()).AsArray().Single()!["key"]!.GetValue<string>());
        var restored = await admin.PostAsJsonAsync("/v1/admin/restore", new { projectId = p.Id, key });
        Assert.True(restored.IsSuccessStatusCode, await restored.Content.ReadAsStringAsync());

        // Back as it was: its keys work, its rows and policies are there, and its chain carries on.
        Assert.Equal(200m, (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/accounts/records/a2")).Json())["data"]!["balance"]!.GetValue<decimal>());
        Assert.Equal("Two for big moves", (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/governance")).Json())["policies"]![0]!["name"]!.GetValue<string>());
        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=500")).Json()).AsArray();
        Assert.Equal("project.restored", audit[^1]!["action"]!.GetValue<string>());

        // It cannot be restored over itself.
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/v1/admin/restore", new { projectId = p.Id, key })).StatusCode);
    }

    [Fact]
    public async Task A_copy_as_of_a_moment_has_the_rows_as_they_were_and_erasures_hold()
    {
        using var host = new TestHost();
        var p = await LedgerAsync(host);
        var api = $"/v1/projects/{p.Id}";
        (await p.Owner.PostAsJsonAsync($"{api}/collections/accounts/records", new { id = "a3", data = new { name = "a3", balance = 300 } })).EnsureSuccessStatusCode();
        var then = (await (await p.Owner.GetAsync(api)).Json())["lastSeq"]!.GetValue<long>();

        // After that moment: a mistake, a deletion, and an erasure on request.
        (await p.Owner.PatchAsJsonAsync($"{api}/collections/accounts/records/a1", new { data = new { balance = 0 } })).EnsureSuccessStatusCode();
        (await p.Owner.DeleteAsync($"{api}/collections/accounts/records/a2")).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"{api}/erase", new { collection = "accounts", ids = new[] { "a3" }, reason = "Request ER-9" })).EnsureSuccessStatusCode();

        var made = await p.Owner.PostAsJsonAsync($"{api}/restore-copy", new { seq = then, name = "before the mistake" });
        Assert.True(made.IsSuccessStatusCode, await made.Content.ReadAsStringAsync());
        var copy = await made.Json();
        var c = host.As(copy["ownerKey"]!["secret"]!.GetValue<string>());
        var capi = $"/v1/projects/{copy["project"]!["id"]!.GetValue<string>()}";
        var rows = (await (await c.GetAsync($"{capi}/collections/accounts/records?order=id")).Json()).AsArray();
        Assert.Equal(["a1", "a2"], rows.Select(r => r!["id"]!.GetValue<string>()));
        Assert.Equal(100m, rows[0]!["data"]!["balance"]!.GetValue<decimal>());
        Assert.Equal(then, copy["copied"]!["asOfSeq"]!.GetValue<long>());
        Assert.Contains((await (await p.Owner.GetAsync($"{api}/branches")).Json()).AsArray(), b => b!["name"]!.GetValue<string>() == "before the mistake");
    }
}
