using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Tests;

public sealed class AnchorbaseTests(TestHost host) : IClassFixture<TestHost>
{
    private static readonly object NotesCollection = new
    {
        name = "notes",
        fields = new object[]
        {
            new { name = "title", type = "string", required = true },
            new { name = "status", type = "string", values = new[] { "open", "done" } },
            new { name = "score", type = "integer" },
        },
    };

    private async Task<TestHost.NewProject> ProjectWithNotesAsync()
    {
        var project = await host.CreateProjectAsync();
        (await project.Owner.PostAsJsonAsync($"/v1/projects/{project.Id}/collections", NotesCollection)).EnsureSuccessStatusCode();
        return project;
    }

    private static string Records(TestHost.NewProject p, string collection = "notes") => $"/v1/projects/{p.Id}/collections/{collection}/records";

    [Fact]
    public async Task Owner_writes_are_versioned_and_validated()
    {
        var p = await ProjectWithNotesAsync();

        var created = await p.Owner.PostAsJsonAsync(Records(p), new { id = "n1", data = new { title = "First", status = "open" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(1, (await created.Json())["version"]!.GetValue<long>());

        var updated = await p.Owner.PatchAsJsonAsync($"{Records(p)}/n1", new { data = new { status = "done" }, baseVersion = 1 });
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        var body = await updated.Json();
        Assert.Equal(2, body["version"]!.GetValue<long>());
        Assert.Equal("First", body["data"]!["title"]!.GetValue<string>());

        var bad = await p.Owner.PostAsJsonAsync(Records(p), new { data = new { title = 5, status = "maybe", extra = 1 } });
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);
        var errors = (await bad.Json())["errors"]!.AsArray().Select(e => e!.GetValue<string>()).ToList();
        Assert.Contains(errors, e => e.Contains("extra"));
        Assert.Contains(errors, e => e.Contains("'status'"));
        Assert.Contains(errors, e => e.Contains("'title'"));

        var deleted = await p.Owner.DeleteAsync($"{Records(p)}/n1?baseVersion=2");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);
        Assert.True((await deleted.Json())["deleted"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Stale_base_version_is_a_conflict_that_returns_the_current_record()
    {
        var p = await ProjectWithNotesAsync();
        await p.Owner.PostAsJsonAsync(Records(p), new { id = "n1", data = new { title = "A" } });
        await p.Owner.PatchAsJsonAsync($"{Records(p)}/n1", new { data = new { title = "B" } });

        var stale = await p.Owner.PatchAsJsonAsync($"{Records(p)}/n1", new { data = new { title = "C" }, baseVersion = 1 });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Equal("B", (await stale.Json())["current"]!["data"]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task Agent_writes_wait_for_a_person_and_agents_cannot_approve()
    {
        var p = await ProjectWithNotesAsync();
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "drafting bot",
            kind = "agent",
            grants = new[] { new { collection = "notes", read = true, write = true, delete = false, requireApproval = true } },
        });

        var proposed = await agent.PostAsJsonAsync(Records(p), new { id = "n1", data = new { title = "From the bot" }, reason = "Drafted from email" });
        Assert.Equal(HttpStatusCode.Accepted, proposed.StatusCode);
        var proposalId = (await proposed.Json())["proposal"]!["id"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"{Records(p)}/n1")).StatusCode);

        var selfApprove = await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposalId}/approve", new { });
        Assert.Equal(HttpStatusCode.Forbidden, selfApprove.StatusCode);

        var approved = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposalId}/approve", new { note = "Looks right" });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal("applied", (await approved.Json())["proposal"]!["status"]!.GetValue<string>());

        var history = (await (await p.Owner.GetAsync($"{Records(p)}/n1/history")).Json()).AsArray();
        var actions = history.Select(h => h!["action"]!.GetValue<string>()).ToList();
        Assert.Equal(["proposal.created", "record.created", "proposal.approved"], actions);
        Assert.Contains("drafting bot", history[1]!["detail"]!.GetValue<string>());

        var again = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposalId}/approve", new { });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Approving_a_proposal_the_record_has_moved_past_applies_nothing()
    {
        var p = await ProjectWithNotesAsync();
        await p.Owner.PostAsJsonAsync(Records(p), new { id = "n1", data = new { title = "Original" } });
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "bot", kind = "agent",
            grants = new[] { new { collection = "*", read = true, write = true, requireApproval = true } },
        });

        var proposed = await agent.PatchAsJsonAsync($"{Records(p)}/n1", new { data = new { title = "Bot edit" }, reason = "tidy" });
        var proposalId = (await proposed.Json())["proposal"]!["id"]!.GetValue<string>();

        await p.Owner.PatchAsJsonAsync($"{Records(p)}/n1", new { data = new { title = "Human edit" } });

        var approve = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposalId}/approve", new { });
        Assert.Equal(HttpStatusCode.Conflict, approve.StatusCode);
        Assert.Equal("conflicted", (await approve.Json())["proposal"]!["status"]!.GetValue<string>());

        var record = await (await p.Owner.GetAsync($"{Records(p)}/n1")).Json();
        Assert.Equal("Human edit", record["data"]!["title"]!.GetValue<string>());
    }

    [Fact]
    public async Task Audit_chain_verifies_and_detects_tampering()
    {
        var p = await ProjectWithNotesAsync();
        for (var i = 0; i < 3; i++)
            await p.Owner.PostAsJsonAsync(Records(p), new { data = new { title = $"Note {i}" } });

        var ok = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(ok["valid"]!.GetValue<bool>());

        host.WithDb(p.Id, db =>
        {
            var entry = db.AuditEntries.Single(e => e.ProjectId == p.Id && e.Seq == 4);
            entry.AfterJson = "{\"title\":\"Quietly changed\"}";
            db.SaveChanges();
        });

        var broken = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.False(broken["valid"]!.GetValue<bool>());
        Assert.Equal(4, broken["brokenAtSeq"]!.GetValue<long>());
    }

    [Fact]
    public async Task Concurrent_writes_keep_one_linear_chain()
    {
        var p = await ProjectWithNotesAsync();
        var writes = Enumerable.Range(0, 20).Select(i =>
            host.As(p.OwnerKey).PostAsJsonAsync(Records(p), new { data = new { title = $"Parallel {i}" } }));
        var results = await Task.WhenAll(writes);
        Assert.All(results, r => Assert.Equal(HttpStatusCode.Created, r.StatusCode));

        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());

        var seqs = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/sync/pull")).Json())["changes"]!.AsArray()
            .Select(c => c!["seq"]!.GetValue<long>()).ToList();
        Assert.Equal(20, seqs.Distinct().Count());
    }

    [Fact]
    public async Task Sync_pulls_changes_and_tombstones_after_a_cursor_and_push_reports_conflicts()
    {
        var p = await ProjectWithNotesAsync();
        var sync = $"/v1/projects/{p.Id}/sync";

        var push = await p.Owner.PostAsJsonAsync($"{sync}/push", new
        {
            changes = new object[]
            {
                new { collection = "notes", operation = "create", id = "a", data = new { title = "A" } },
                new { collection = "notes", operation = "create", id = "b", data = new { title = "B" } },
            },
        });
        var pushed = (await push.Json())["results"]!.AsArray();
        Assert.All(pushed, r => Assert.Equal("applied", r!["status"]!.GetValue<string>()));

        var first = await (await p.Owner.GetAsync($"{sync}/pull?since=0")).Json();
        Assert.Equal(2, first["changes"]!.AsArray().Count);
        var cursor = first["cursor"]!.GetValue<long>();

        await p.Owner.DeleteAsync($"{Records(p)}/a");
        var second = await (await p.Owner.GetAsync($"{sync}/pull?since={cursor}")).Json();
        var change = Assert.Single(second["changes"]!.AsArray());
        Assert.Equal("a", change!["id"]!.GetValue<string>());
        Assert.True(change["deleted"]!.GetValue<bool>());

        var stale = await p.Owner.PostAsJsonAsync($"{sync}/push", new
        {
            changes = new object[] { new { collection = "notes", operation = "update", id = "b", data = new { title = "B2" }, baseVersion = 7 } },
        });
        var result = (await stale.Json())["results"]![0]!;
        Assert.Equal("conflict", result["status"]!.GetValue<string>());
        Assert.Equal(1, result["current"]!["version"]!.GetValue<long>());
    }

    [Fact]
    public async Task Records_can_be_read_as_they_stood_at_an_earlier_point()
    {
        var p = await ProjectWithNotesAsync();
        var v1 = await (await p.Owner.PostAsJsonAsync(Records(p), new { id = "n1", data = new { title = "v1" } })).Json();
        await p.Owner.PatchAsJsonAsync($"{Records(p)}/n1", new { data = new { title = "v2" } });

        var then = await (await p.Owner.GetAsync($"{Records(p)}/n1?asOf={v1["seq"]}")).Json();
        Assert.Equal("v1", then["data"]!["title"]!.GetValue<string>());
        Assert.Equal(1, then["version"]!.GetValue<long>());
    }

    [Fact]
    public async Task Projects_pinned_to_another_region_are_refused()
    {
        var p = await ProjectWithNotesAsync();
        host.WithDb(p.Id, db => db.Projects.Where(x => x.Id == p.Id).ExecuteUpdate(s => s.SetProperty(x => x.Region, "au-east")));

        var res = await p.Owner.GetAsync(Records(p));
        Assert.Equal((HttpStatusCode)421, res.StatusCode);
        Assert.Equal("wrong_region", (await res.Json())["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task Admin_key_creates_projects_but_cannot_read_them()
    {
        var p = await ProjectWithNotesAsync();
        var res = await host.As(TestHost.AdminKey).GetAsync(Records(p));
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().GetAsync(Records(p))).StatusCode);
    }

    [Fact]
    public async Task Billing_pack_installs_collections_and_its_agent_role_is_enforced()
    {
        var p = await host.CreateProjectAsync("Billing");
        var install = await (await p.Owner.PostAsync($"/v1/projects/{p.Id}/packs/billing/install", null)).Json();
        Assert.Equal(4, install["created"]!.AsArray().Count);

        var again = await (await p.Owner.PostAsync($"/v1/projects/{p.Id}/packs/billing/install", null)).Json();
        Assert.Empty(again["created"]!.AsArray());

        var customer = await (await p.Owner.PostAsJsonAsync(Records(p, "customers"), new
        {
            data = new { name = "Harbour Foods Ltd", country = "NZ", segment = "mid_market", credit_limit = 5_000, currency = "NZD", status = "active" },
        })).Json();
        var customerId = customer["id"]!.GetValue<string>();

        var agent = await host.CreateAgentAsync(p, new { name = "billing assistant", kind = "agent", role = "billing/billing-assistant" });

        var review = await agent.PostAsJsonAsync(Records(p, "credit_reviews"), new
        {
            data = new { customer_id = customerId, requested_limit = 50_000, reviewed_on = "2026-10-02", risk_rating = "medium", source = "payment history" },
        });
        Assert.Equal(HttpStatusCode.Created, review.StatusCode);

        var raise = await agent.PatchAsJsonAsync($"{Records(p, "customers")}/{customerId}", new
        {
            data = new { credit_limit = 50_000 },
            reason = "A large order is coming; two years of on-time payments",
        });
        Assert.Equal(HttpStatusCode.Accepted, raise.StatusCode);

        var badStatus = await p.Owner.PostAsJsonAsync(Records(p, "customers"), new { data = new { name = "x", country = "NZ", status = "vip" } });
        Assert.Equal((HttpStatusCode)422, badStatus.StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync(Records(p, "customers"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.DeleteAsync($"{Records(p, "customers")}/{customerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync(Records(p, "unlisted"), new { data = new { x = 1 } })).StatusCode);
    }

    [Fact]
    public async Task Mcp_lists_tools_and_routes_agent_writes_through_approval()
    {
        var p = await ProjectWithNotesAsync();
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "mcp bot", kind = "agent",
            grants = new[] { new { collection = "notes", read = true, write = true, requireApproval = true } },
        });

        var list = await McpAsync(agent, "tools/list", new { });
        var names = list["result"]!["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("submit_change", names);
        Assert.DoesNotContain(names, n => n.Contains("approve"));

        var call = await McpAsync(agent, "tools/call", new
        {
            name = "submit_change",
            arguments = new { collection = "notes", operation = "create", data = new { title = "Via MCP" }, reason = "test" },
        });
        var text = call["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Equal("pending_approval", JsonNode.Parse(text)!["status"]!.GetValue<string>());

        var anonymous = await host.CreateClient().PostAsync("/mcp", new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task Me_tells_a_key_its_project_and_the_console_is_served()
    {
        var p = await host.CreateProjectAsync("Console");
        var me = await (await p.Owner.GetAsync("/v1/me")).Json();
        Assert.Equal("owner", me["kind"]!.GetValue<string>());
        Assert.Equal(p.Id, me["project"]!["id"]!.GetValue<string>());

        var page = await host.CreateClient().GetAsync("/app");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Contains("<title>Anchorbase studio</title>", await page.Content.ReadAsStringAsync());
        Assert.Equal("no-cache", page.Headers.CacheControl?.ToString());

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().GetAsync("/v1/me")).StatusCode);
    }

    private static async Task<JsonNode> McpAsync(HttpClient client, string method, object @params)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var res = await client.SendAsync(request);
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, body);

        // Streamable HTTP may answer as a server-sent event; take the data line.
        var json = body.TrimStart().StartsWith('{')
            ? body
            : body.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..];
        return JsonNode.Parse(json)!;
    }
}
