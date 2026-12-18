using System.Text.Json;
using Xunit;

namespace Anchorbase.Client.Tests;

public sealed class RowTests(ProjectFixture fx) : IClassFixture<ProjectFixture>
{
    private AnchorbaseClient Client => fx.Owner;

    private async Task SeedAsync()
    {
        if ((await Client.From("customers").FindAsync<Customer>("cus-moa")).IsSuccess) return;
        (await Client.From("customers").InsertManyAsync(new[]
        {
            new Customer { Name = "Harbour Foods", Credit = 5000, Status = "active" },
            new Customer { Name = "Kauri Timber", Credit = 12000, Status = "active" },
            new Customer { Name = "Pukeko Print", Credit = 800, Status = "on_hold" },
            new Customer { Name = "Tui Brewing", Credit = 20000, Status = "closed" },
            new Customer { Name = "Weta Works" },
        })).EnsureSuccess();
        (await Client.From("customers").InsertAsync(new Customer { Name = "Moa Bakery", Credit = 100 }, id: "cus-moa", reason: "new")).EnsureSuccess();
    }

    private async Task<List<string?>> Names(TableQuery q)
    {
        var r = await q.GetAsync<Customer>();
        Assert.Null(r.Error);
        return r.Data!.Select(x => x.Data!.Name).OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    [Fact]
    public async Task Filters_pick_rows()
    {
        await SeedAsync();
        TableQuery T() => Client.From("customers");
        Assert.Equal(["Pukeko Print"], await Names(T().Eq("status", "on_hold")));
        Assert.DoesNotContain("Harbour Foods", await Names(T().Neq("status", "active")));
        Assert.Equal(["Tui Brewing"], await Names(T().Gt("credit", 12000)));
        Assert.Equal(["Kauri Timber", "Tui Brewing"], await Names(T().Gte("credit", 12000)));
        Assert.Equal(["Moa Bakery"], await Names(T().Lt("credit", 800)));
        Assert.Equal(["Moa Bakery", "Pukeko Print"], await Names(T().Lte("credit", 800)));
        Assert.Equal(["Kauri Timber"], await Names(T().Like("name", "K*")));
        Assert.Equal(["Tui Brewing"], await Names(T().ILike("name", "%brew%")));
        Assert.Equal(["Pukeko Print", "Tui Brewing"], await Names(T().In("status", "on_hold", "closed")));
        Assert.Equal(["Weta Works"], await Names(T().In("name", "Weta Works", "No, Such")));
        Assert.Contains("Weta Works", await Names(T().Is("credit", null)));
        Assert.DoesNotContain("Weta Works", await Names(T().Is("credit", "not_null")));
        Assert.DoesNotContain("Kauri Timber", await Names(T().Not("status", "eq", "active")));
        Assert.Equal(["Pukeko Print", "Tui Brewing"], await Names(T().Or("credit.gte.20000,status.eq.on_hold")));
    }

    [Fact]
    public async Task Order_range_count_and_select()
    {
        await SeedAsync();
        var r = await Client.From("customers").Select(count: true).Gte("credit", 100).Order("credit", ascending: false).Limit(2).GetAsync<Customer>();
        Assert.Equal([20000m, 12000m], r.Data!.Select(x => x.Data!.Credit!.Value));
        Assert.Equal(5, r.Count);
        var page = await Client.From("customers").Gte("credit", 100).Order("credit").Range(1, 2).GetAsync<Customer>();
        Assert.Equal([800m, 5000m], page.Data!.Select(x => x.Data!.Credit!.Value));
        var picked = await Client.From("customers").Select("name").Eq("status", "closed").GetAsync<JsonElement>();
        Assert.Equal("""{"name":"Tui Brewing"}""", picked.Data![0].Data.GetRawText());
    }

    [Fact]
    public async Task Single_and_find()
    {
        await SeedAsync();
        Assert.Equal(12000m, (await Client.From("customers").Eq("name", "Kauri Timber").SingleAsync<Customer>()).Data!.Data!.Credit);
        var none = await Client.From("customers").Eq("name", "Nobody").MaybeSingleAsync<Customer>();
        Assert.Null(none.Error);
        Assert.Null(none.Data);
        Assert.Equal("not_single", (await Client.From("customers").Eq("status", "active").SingleAsync<Customer>()).Error!.Code);
        var missing = await Client.From("customers").FindAsync<Customer>("nope");
        Assert.Equal(404, missing.Status);
        Assert.Equal("not_found", missing.Error!.Code);
        Assert.Equal(JsonValueKind.Array, (await Client.From("customers").HistoryAsync("cus-moa")).Data.ValueKind);
    }

    [Fact]
    public async Task Update_with_base_version_and_conflict()
    {
        await SeedAsync();
        var row = (await Client.From("customers").FindAsync<Customer>("cus-moa")).EnsureSuccess()!;
        var updated = await Client.From("customers").UpdateAsync<Customer>("cus-moa", new { credit = 150 }, row.Version, "raise");
        Assert.Null(updated.Error);
        Assert.Equal(row.Version + 1, updated.Data!.Version);
        Assert.Equal("Moa Bakery", updated.Data.Data!.Name);

        var stale = await Client.From("customers").UpdateAsync<Customer>("cus-moa", new { credit = 999 }, row.Version);
        Assert.Equal(409, stale.Status);
        Assert.Equal("conflict", stale.Error!.Code);
        Assert.Equal(150m, stale.Error.CurrentAs<Customer>()!.Data!.Credit);
        Assert.Throws<AnchorbaseException>(() => stale.EnsureSuccess());
    }

    [Fact]
    public async Task Update_where_and_refusing_no_filter()
    {
        await SeedAsync();
        await Client.From("customers").InsertAsync(new Customer { Name = "Closing Ltd", Status = "closed" });
        var r = await Client.From("customers").Eq("name", "Closing Ltd").UpdateWhereAsync<Customer>(new { status = "on_hold" });
        Assert.Null(r.Error);
        Assert.Single(r.Data!);
        Assert.Equal("on_hold", r.Data![0].Data!.Status);
        Assert.Equal("invalid", (await Client.From("customers").UpdateWhereAsync<Customer>(new { status = "closed" })).Error!.Code);

        var deleted = await Client.From("customers").Eq("name", "Closing Ltd").DeleteWhereAsync("tidy up");
        Assert.Null(deleted.Error);
        Assert.True(deleted.Data!.Single().Deleted);
    }

    [Fact]
    public async Task Invalid_values_and_null_removes_a_field()
    {
        var bad = await Client.From("customers").InsertAsync(new { credit = "lots" });
        Assert.Equal(422, bad.Status);
        Assert.Equal("invalid", bad.Error!.Code);
        Assert.True(bad.Error.Errors!.Count >= 2);

        var row = (await Client.From("customers").InsertAsync(new Customer { Name = "Null Ltd", Credit = 5 })).EnsureSuccess()!;
        var cleared = await Client.From("customers").UpdateAsync<JsonElement>(row.Id, new Dictionary<string, object?> { ["credit"] = null });
        Assert.False(cleared.Data!.Data.TryGetProperty("credit", out _));
        (await Client.From("customers").DeleteAsync(row.Id)).EnsureSuccess();
    }

    [Fact]
    public async Task Upsert_then_delete()
    {
        Assert.Equal(201, (await Client.From("customers").UpsertAsync("cus-kea", new Customer { Name = "Kea Cafe", Credit = 1 })).Status);
        var second = await Client.From("customers").UpsertAsync("cus-kea", new Customer { Name = "Kea Cafe", Credit = 2 });
        Assert.Equal(200, second.Status);
        Assert.Equal(2, second.Data!.Version);
        var gone = await Client.From("customers").DeleteAsync("cus-kea", baseVersion: 2, reason: "closed");
        Assert.Null(gone.Error);
        Assert.True(gone.Data!.Deleted);
        Assert.Empty((await Client.From("customers").Eq("id", "cus-kea").GetAsync<Customer>()).Data!);
    }

    [Fact]
    public async Task Project_from_key_or_url_and_network_errors()
    {
        using var byKey = new AnchorbaseClient(ProjectFixture.Url, Client.Key);
        Assert.Equal(fx.ProjectId, await byKey.GetProjectIdAsync());
        using var byUrl = new AnchorbaseClient($"{ProjectFixture.Url}/v1/projects/{fx.ProjectId}", "pk_x");
        Assert.Equal(fx.ProjectId, await byUrl.GetProjectIdAsync());

        using var offline = new AnchorbaseClient("http://127.0.0.1:9", "ab_x", new() { ProjectId = "prj_x" });
        var r = await offline.From("customers").GetAsync<Customer>();
        Assert.Equal(0, r.Status);
        Assert.Equal("network_error", r.Error!.Code);
    }
}
