using System.Text.Json;
using Xunit;

namespace Anchorbase.Client.Tests;

public sealed class GovernanceTests(ProjectFixture fx) : IClassFixture<ProjectFixture>
{
    private AnchorbaseClient Owner => fx.Owner;

    private async Task<(AnchorbaseClient Agent, string KeyId)> AgentAsync()
    {
        var made = (await Owner.Keys.CreateAsync($"agent-{Guid.NewGuid():N}"[..14], "agent", [new Grant("customers", Read: true, Write: true, RequireApproval: true)])).EnsureSuccess()!;
        return (new AnchorbaseClient(ProjectFixture.Url, made.Secret, new() { ProjectId = fx.ProjectId }), made.Key.Id);
    }

    private async Task<string> BaseRowAsync()
    {
        var id = $"cus-{Guid.NewGuid():N}"[..12];
        (await Owner.From("customers").InsertAsync(new Customer { Name = "Base Ltd", Credit = 1 }, id)).EnsureSuccess();
        return id;
    }

    [Fact]
    public async Task Dry_run_saves_nothing()
    {
        var (agent, _) = await AgentAsync();
        using var _a = agent;
        var id = await BaseRowAsync();
        var own = await Owner.From("customers").DryRun().InsertAsync(new Customer { Name = "Maybe Ltd" });
        Assert.Null(own.Error);
        Assert.Null(own.Data);
        Assert.Equal("applied", own.Previews[0].GetProperty("wouldBe").GetString());
        var held = await agent.From("customers").DryRun().UpdateAsync<Customer>(id, new { credit = 2 });
        Assert.Equal("pending_approval", held.Previews[0].GetProperty("wouldBe").GetString());
        Assert.Empty((await Owner.From("customers").Eq("name", "Maybe Ltd").GetAsync<Customer>()).Data!);
    }

    [Fact]
    public async Task Change_sets_are_decided_whole()
    {
        var (agent, _) = await AgentAsync();
        using var _a = agent;
        var id = await BaseRowAsync();
        var set = await agent.ChangeSets.SubmitAsync(
        [
            new Change("customers", "create", Data: new { name = "New Ltd" }),
            new Change("customers", "update", id, new { credit = 0 }, BaseVersion: 1),
        ], "Move the credit");
        Assert.Equal(202, set.Status);
        Assert.Equal("pending_approval", set.Data!.Status);
        var part = set.Data.Results[0].GetProperty("proposal").GetProperty("id").GetString()!;

        var alone = await Owner.Proposals.ApproveAsync(part);
        Assert.Equal(409, alone.Status);
        Assert.Equal("part_of_change_set", alone.Error!.Code);
        Assert.Equal("Checked", (await Owner.Proposals.CommentAsync(part, "Checked")).Data!.Text);

        Assert.Equal("applied", (await Owner.ChangeSets.ApproveAsync(set.Data.ChangeSet!, "ok")).Data!.Status);
        Assert.Equal(0m, (await Owner.From("customers").FindAsync<Customer>(id)).Data!.Data!.Credit);

        var other = await agent.ChangeSets.SubmitAsync([new Change("customers", "create", Data: new { name = "No Ltd" })], "r");
        Assert.Equal("rejected", (await Owner.ChangeSets.RejectAsync(other.Data!.ChangeSet!)).Data!.Proposals[0].Status);
        Assert.Equal("dry_run", (await Owner.ChangeSets.SubmitAsync([new Change("customers", "delete", id)], dryRun: true)).Data!.Status);
    }

    [Fact]
    public async Task Bulk_decisions()
    {
        var (agent, _) = await AgentAsync();
        using var _a = agent;
        var a = (await agent.From("customers").InsertAsync(new Customer { Name = "One" }, reason: "r")).Proposal!.Id;
        var b = (await agent.From("customers").InsertAsync(new Customer { Name = "Two" }, reason: "r")).Proposal!.Id;
        var approved = (await Owner.Proposals.ApproveManyAsync([a, "chg_missing"], "bulk")).EnsureSuccess()!;
        Assert.Equal(["applied", "error"], approved.Results.Select(r => r.Status));
        Assert.Equal("rejected", (await Owner.Proposals.RejectManyAsync([b])).Data!.Results[0].Status);
    }

    [Fact]
    public async Task Key_lifecycle()
    {
        var (agent, keyId) = await AgentAsync();
        using var _a = agent;
        Assert.Equal("renamed", (await Owner.Keys.UpdateAsync(keyId, new KeyChanges { Name = "renamed", WritesPerDay = 100 })).Data!.Name);
        (await Owner.Keys.PauseAsync(keyId, "Looking into it")).EnsureSuccess();
        var paused = await agent.From("customers").GetAsync<Customer>();
        Assert.Equal(403, paused.Status);
        Assert.Equal("key_paused", paused.Error!.Code);
        (await Owner.Keys.ResumeAsync(keyId)).EnsureSuccess();
        Assert.Null((await agent.From("customers").GetAsync<Customer>()).Error);

        var rotated = await Owner.Keys.RotateAsync(keyId);
        Assert.Equal(201, rotated.Status);
        Assert.NotEqual(keyId, rotated.Data!.Key.Id);
        Assert.Equal(401, (await agent.From("customers").GetAsync<Customer>()).Status);
        using var fresh = new AnchorbaseClient(ProjectFixture.Url, rotated.Data.Secret, new() { ProjectId = fx.ProjectId });
        Assert.Null((await fresh.From("customers").GetAsync<Customer>()).Error);
    }

    [Fact]
    public async Task Undo_and_logs()
    {
        var (agent, _) = await AgentAsync();
        using var _a = agent;
        var id = await BaseRowAsync();
        var row = (await Owner.From("customers").UpdateAsync<Customer>(id, new { credit = 99 })).EnsureSuccess()!;
        var undone = await Owner.Audit.UndoAsync(row.Seq, "Wrong number");
        Assert.Null(undone.Error);
        Assert.Equal("undone", undone.Data!.Status);
        Assert.Equal(1m, (await Owner.From("customers").FindAsync<Customer>(id)).Data!.Data!.Credit);
        Assert.Equal(0, (await Owner.Audit.UndoSinceAsync("key_nobody", DateTimeOffset.UtcNow.AddHours(-1))).Data!.Undone);
        Assert.Equal(JsonValueKind.Array, (await Owner.Audit.ListAsync(limit: 5)).Data.ValueKind);
        Assert.Equal(JsonValueKind.Array, (await Owner.Audit.AccessLogAsync(limit: 5)).Data.ValueKind);
        Assert.Equal(JsonValueKind.Array, (await Owner.Audit.AgentActivityAsync(1)).Data.ValueKind);
        Assert.Equal(403, (await agent.Audit.UndoAsync(row.Seq)).Status);
    }
}
