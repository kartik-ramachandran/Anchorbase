using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Governance: policies, two people, people only, dry runs, change sets, comments, limits, keys, the kill switch, undo, the read log, expiry.</summary>
public sealed class GovernanceTests(TestHost host) : IClassFixture<TestHost>
{
    private static string Rows(TestHost.NewProject p, string table = "customers") => $"/v1/projects/{p.Id}/collections/{table}/records";

    private static async Task<TestHost.NewProject> CustomersAsync(TestHost host)
    {
        var p = await host.CreateProjectAsync("Governance");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "customers",
            fields = new object[]
            {
                new { name = "name", type = "string", required = true }, new { name = "region", type = "string" },
                new { name = "email", type = "string" }, new { name = "credit_limit", type = "number" }, new { name = "status", type = "string" },
            },
        })).EnsureSuccessStatusCode();
        foreach (var (id, region, limit) in new[] { ("c1", "nz", 5000), ("c2", "nz", 8000), ("c3", "au", 9000) })
            (await p.Owner.PostAsJsonAsync(Rows(p), new { id, data = new { name = $"Customer {id}", region, email = $"{id}@example.test", credit_limit = limit, status = "active" } })).EnsureSuccessStatusCode();
        return p;
    }

    private static Task<HttpClient> WriterAsync(TestHost host, TestHost.NewProject p, bool approval = true) =>
        host.CreateAgentAsync(p, new { name = "billing agent", kind = "agent", grants = new[] { new { collection = "customers", read = true, write = true, delete = false, requireApproval = approval } } });

    private static async Task<JsonNode> GovernAsync(TestHost.NewProject p, object body)
    {
        var res = await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/governance", body);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return await res.Json();
    }

    [Fact]
    public async Task Policies_let_small_changes_through_ask_two_people_for_big_ones_and_refuse_others()
    {
        var p = await CustomersAsync(host);
        var agent = await WriterAsync(host, p);
        await GovernAsync(p, new
        {
            policies = new object[]
            {
                new { name = "No closing accounts", table = "customers", when = new[] { new { field = "status", op = "eq", value = "closed" } }, action = "deny", message = "Agents never close accounts." },
                new { name = "Big rises need two", table = "customers", operation = "update", when = new[] { new { field = "credit_limit", op = "increases_by_pct", value = 50 } }, action = "two_people" },
                new { name = "Small rises are fine", table = "customers", operation = "update", who = "agents", when = new[] { new { field = "credit_limit", op = "lte", value = 10000 } }, action = "auto" },
            },
        });

        // Small: applied at once, though the grant says changes need approval; the policy is in the log.
        var small = await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { credit_limit = 6000 }, reason = "Paid early twice" });
        Assert.Equal(HttpStatusCode.OK, small.StatusCode);
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=200")).Json()).AsArray();
        Assert.Contains(audit, e => e!["detail"]?.GetValue<string>()?.Contains("Small rises are fine") == true);

        // Refused outright, with the policy's own words.
        var refused = await agent.PatchAsJsonAsync($"{Rows(p)}/c2", new { data = new { status = "closed" }, reason = "Dormant" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Contains("never close accounts", (await refused.Json())["message"]!.GetValue<string>());

        // Big: held for two different people.
        var big = await (await agent.PatchAsJsonAsync($"{Rows(p)}/c2", new { data = new { credit_limit = 50000 }, reason = "Large order" })).Json();
        var proposal = big["proposal"]!;
        Assert.Equal(2, proposal["requiredApprovals"]!.GetValue<int>());
        Assert.Equal("Big rises need two", proposal["policy"]!.GetValue<string>());
        var id = proposal["id"]!.GetValue<string>();
        var first = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{id}/approve", new { note = "Looks fine" });
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{id}/approve", new { })).StatusCode);
        Assert.Equal(8000m, (await (await p.Owner.GetAsync($"{Rows(p)}/c2")).Json())["data"]!["credit_limit"]!.GetValue<decimal>());
        var second = await host.CreateAgentAsync(p, new { name = "second owner", kind = "owner" });
        Assert.Equal(HttpStatusCode.OK, (await second.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{id}/approve", new { note = "Agreed" })).StatusCode);
        Assert.Equal(50000m, (await (await p.Owner.GetAsync($"{Rows(p)}/c2")).Json())["data"]!["credit_limit"]!.GetValue<decimal>());

        // Policies are checked when saved.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/governance", new { policies = new[] { new { name = "x", action = "maybe" } } })).StatusCode);
    }

    [Fact]
    public async Task Projects_can_require_people_not_keys_to_approve()
    {
        var p = await CustomersAsync(host);
        var agent = await WriterAsync(host, p);
        await GovernAsync(p, new { approvalsByPeopleOnly = true });
        var held = await (await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { credit_limit = 7000 }, reason = "x" })).Json();
        var res = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{held["proposal"]!["id"]}/approve", new { });
        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.Equal("people_only", (await res.Json())["error"]!.GetValue<string>());
    }

    [Fact]
    public async Task A_dry_run_says_what_would_happen_and_changes_nothing()
    {
        var p = await CustomersAsync(host);
        var agent = await WriterAsync(host, p);
        var before = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json())["lastSeq"]!.GetValue<long>();
        var dry = await (await agent.PatchAsJsonAsync($"{Rows(p)}/c1?dryRun=true", new { data = new { credit_limit = 9999 }, reason = "x" })).Json();
        Assert.Equal("dry_run", dry["status"]!.GetValue<string>());
        Assert.Equal("pending_approval", dry["wouldBe"]!.GetValue<string>());
        Assert.Equal(9999m, dry["after"]!["credit_limit"]!.GetValue<decimal>());
        Assert.Equal(before, (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}")).Json())["lastSeq"]!.GetValue<long>());
        Assert.Empty((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray());
    }

    [Fact]
    public async Task A_change_set_is_decided_whole()
    {
        var p = await CustomersAsync(host);
        var agent = await WriterAsync(host, p);
        var set = await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/changesets", new
        {
            reason = "Merge two accounts",
            changes = new object[]
            {
                new { collection = "customers", operation = "update", id = "c1", data = new { credit_limit = 13000 } },
                new { collection = "customers", operation = "update", id = "c2", data = new { status = "merged" } },
            },
        });
        Assert.Equal(HttpStatusCode.Accepted, set.StatusCode);
        var setId = (await set.Json())["changeSet"]!.GetValue<string>();
        var pending = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray();
        Assert.Equal(2, pending.Count(x => x!["changeSetId"]?.GetValue<string>() == setId));

        // Someone changes one row's status meanwhile: the set can no longer apply, so none of it does.
        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/c2", new { data = new { status = "on hold" } })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/changesets/{setId}/approve", new { })).StatusCode);
        Assert.Equal(5000m, (await (await p.Owner.GetAsync($"{Rows(p)}/c1")).Json())["data"]!["credit_limit"]!.GetValue<decimal>());
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/changesets/{setId}/reject", new { note = "Redo it" })).EnsureSuccessStatusCode();

        // A fresh set applies whole.
        var again = await (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/changesets", new
        {
            reason = "Merge two accounts",
            changes = new object[]
            {
                new { collection = "customers", operation = "update", id = "c1", data = new { credit_limit = 13000 } },
                new { collection = "customers", operation = "update", id = "c2", data = new { status = "merged" } },
            },
        })).Json();
        // One part alone cannot be approved; rejecting one part rejects them all (tried on a third set below).
        var parts = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray();
        var part = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{parts[0]!["id"]}/approve", new { });
        Assert.Equal(HttpStatusCode.Conflict, part.StatusCode);
        Assert.Equal("part_of_change_set", (await part.Json())["error"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/changesets/{again["changeSet"]}/approve", new { })).StatusCode);

        var third = await (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/changesets", new
        {
            reason = "Another pair",
            changes = new object[]
            {
                new { collection = "customers", operation = "update", id = "c1", data = new { status = "a" } },
                new { collection = "customers", operation = "update", id = "c3", data = new { status = "b" } },
            },
        })).Json();
        var thirdParts = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{thirdParts[0]!["id"]}/reject", new { note = "No" })).EnsureSuccessStatusCode();
        Assert.Empty((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray());
        Assert.NotNull(third["changeSet"]);
        Assert.Equal("merged", (await (await p.Owner.GetAsync($"{Rows(p)}/c2")).Json())["data"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Approvers_comment_edit_and_decide_many_at_once()
    {
        var p = await CustomersAsync(host);
        var agent = await WriterAsync(host, p);
        var a = await (await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { credit_limit = 7000 }, reason = "x" })).Json();
        var b = await (await agent.PatchAsJsonAsync($"{Rows(p)}/c2", new { data = new { credit_limit = 9000 }, reason = "y" })).Json();
        var c = await (await agent.PatchAsJsonAsync($"{Rows(p)}/c3", new { data = new { credit_limit = 9500 }, reason = "z" })).Json();
        string Id(JsonNode n) => n["proposal"]!["id"]!.GetValue<string>();

        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{Id(a)}/comments", new { text = "Why 7,000 and not 6,000?" })).EnsureSuccessStatusCode();
        (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{Id(a)}/comments", new { text = "Their order is 6,800." })).EnsureSuccessStatusCode();
        var mine = (await (await agent.GetAsync($"/v1/projects/{p.Id}/proposals")).Json()).AsArray();
        Assert.Equal(2, mine.Single(x => x!["id"]!.GetValue<string>() == Id(a))!["comments"]!.AsArray().Count);

        // The approver adjusts the figure as they approve; the change as asked for stays in the log.
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{Id(a)}/approve", new { data = new { credit_limit = 6800 } })).StatusCode);
        Assert.Equal(6800m, (await (await p.Owner.GetAsync($"{Rows(p)}/c1")).Json())["data"]!["credit_limit"]!.GetValue<decimal>());

        var many = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/approve", new { ids = new[] { Id(b), Id(c), "chg_nope" } })).Json();
        var statuses = many["results"]!.AsArray().Select(r => r!["status"]!.GetValue<string>()).ToList();
        Assert.Equal(["applied", "applied", "error"], statuses);
    }

    [Fact]
    public async Task Grants_can_hold_a_key_to_some_rows_and_fields_and_mask_others()
    {
        var p = await CustomersAsync(host);
        var nz = await host.CreateAgentAsync(p, new
        {
            name = "nz desk", kind = "agent",
            grants = new[] { new { collection = "customers", read = true, write = true, requireApproval = false, fields = new[] { "name", "region", "status" }, masked = new[] { "email" }, rows = "region=eq.nz" } },
        });
        var list = (await (await nz.GetAsync(Rows(p))).Json()).AsArray();
        Assert.Equal(["c1", "c2"], list.Select(r => r!["id"]!.GetValue<string>()).Order());
        Assert.All(list, r =>
        {
            Assert.Null(r!["data"]!["credit_limit"]);
            Assert.Equal("•••", r["data"]!["email"]!.GetValue<string>());
        });
        Assert.Equal(HttpStatusCode.NotFound, (await nz.GetAsync($"{Rows(p)}/c3")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nz.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { credit_limit = 1 } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nz.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { region = "au" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nz.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { status = "vip" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nz.GetAsync($"/v1/projects/{p.Id}/streams/topics/table.customers/messages")).StatusCode);
        // Bad row filters are refused when the key is made.
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys", new
        {
            name = "bad", kind = "agent", grants = new[] { new { collection = "customers", read = true, rows = "region=wat.nz" } },
        })).StatusCode);
    }

    [Fact]
    public async Task Limits_hold_over_graphql_mcp_sync_and_filters()
    {
        var p = await CustomersAsync(host);
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "invoices",
            fields = new object[] { new { name = "customer_id", type = "string", references = "customers" }, new { name = "total", type = "number" } },
        })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(Rows(p, "invoices"), new { id = "i1", data = new { customer_id = "c1", total = 100 } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync(Rows(p, "invoices"), new { id = "i3", data = new { customer_id = "c3", total = 300 } })).EnsureSuccessStatusCode();
        var nz = await host.CreateAgentAsync(p, new
        {
            name = "nz desk", kind = "agent",
            grants = new object[]
            {
                new { collection = "customers", read = true, fields = new[] { "name", "region" }, masked = new[] { "credit_limit" }, rows = "region=eq.nz" },
                new { collection = "invoices", read = true },
            },
        });

        // Filtering or sorting on what the key can't see would give it away.
        Assert.Equal(HttpStatusCode.Forbidden, (await nz.GetAsync($"{Rows(p)}?credit_limit=gt.6000")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await nz.GetAsync($"{Rows(p)}?order=email")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await nz.GetAsync($"{Rows(p)}?name=like.*c1*&order=name")).StatusCode);

        // GraphQL: hidden fields are not in the schema, masked ones read as text, and references stop at the row filter.
        var gql = await (await nz.PostAsJsonAsync("/graphql/v1", new
        {
            query = "{ invoicesCollection(orderBy: [{ id: AscNullsLast }]) { edges { node { id customer { id name credit_limit } } } } }",
        })).Json();
        Assert.True(gql["errors"] is null, gql.ToJsonString());
        var nodes = gql["data"]!["invoicesCollection"]!["edges"]!.AsArray().Select(e => e!["node"]!).ToList();
        Assert.Equal("•••", nodes[0]["customer"]!["credit_limit"]!.GetValue<string>());
        Assert.Null(nodes[1]["customer"]); // c3 is in au.
        var hidden = await (await nz.PostAsJsonAsync("/graphql/v1", new { query = "{ customersCollection { edges { node { email } } } }" })).Json();
        Assert.NotNull(hidden["errors"]);

        // Sync sees only its rows, shaped.
        var pulled = (await (await nz.GetAsync($"/v1/projects/{p.Id}/sync/pull?collections=customers")).Json())["changes"]!.AsArray();
        Assert.Equal(["c1", "c2"], pulled.Select(c => c!["id"]!.GetValue<string>()).Order());
        Assert.All(pulled, c => Assert.Null(c!["data"]!["email"]));

        // MCP queries: ranges and sorting on visible fields work; the row filter still applies.
        var mcp = await McpAsync(nz, "tools/call", new { name = "query_records", arguments = new { collection = "customers", where = "name=like.Customer*", order = "name.desc" } });
        var rows = JsonNode.Parse(mcp["result"]!["content"]![0]!["text"]!.GetValue<string>())!["rows"]!.AsArray();
        Assert.Equal(["c2", "c1"], rows.Select(r => r!["id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Agents_send_change_sets_and_answer_comments_over_mcp()
    {
        var p = await CustomersAsync(host);
        var agent = await WriterAsync(host, p);
        var dry = await McpAsync(agent, "tools/call", new
        {
            name = "submit_changes",
            arguments = new { reason = "Raise two limits", dryRun = true, changes = new object[] { new { collection = "customers", operation = "update", id = "c1", data = new { credit_limit = 6000 } } } },
        });
        Assert.Contains("dry_run", dry["result"]!["content"]![0]!["text"]!.GetValue<string>());

        var call = await McpAsync(agent, "tools/call", new
        {
            name = "submit_changes",
            arguments = new
            {
                reason = "Raise two limits",
                changes = new object[]
                {
                    new { collection = "customers", operation = "update", id = "c1", data = new { credit_limit = 6000 } },
                    new { collection = "customers", operation = "update", id = "c2", data = new { credit_limit = 9000 } },
                },
            },
        });
        var outcome = JsonNode.Parse(call["result"]!["content"]![0]!["text"]!.GetValue<string>())!;
        Assert.Equal("pending_approval", outcome["status"]!.GetValue<string>());
        var pending = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray();
        Assert.Equal(2, pending.Count);
        var first = pending[0]!["id"]!.GetValue<string>();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{first}/comments", new { text = "Why now?" })).EnsureSuccessStatusCode();
        var answer = await McpAsync(agent, "tools/call", new { name = "comment_on_proposal", arguments = new { id = first, text = "Quarter end." } });
        Assert.NotEqual(true, answer["result"]!["isError"]?.GetValue<bool>());
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/changesets/{pending[0]!["changeSetId"]}/approve", new { })).EnsureSuccessStatusCode();
        Assert.Equal(9000m, (await (await p.Owner.GetAsync($"{Rows(p)}/c2")).Json())["data"]!["credit_limit"]!.GetValue<decimal>());
    }

    private static async Task<JsonNode> McpAsync(HttpClient client, string method, object @params)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method, @params }) };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        var res = await client.SendAsync(request);
        var body = await res.Content.ReadAsStringAsync();
        Assert.True(res.IsSuccessStatusCode, body);
        var json = body.TrimStart().StartsWith('{') ? body : body.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..];
        return JsonNode.Parse(json)!;
    }

    [Fact]
    public async Task Keys_pause_resume_expire_rotate_and_keep_to_a_budget()
    {
        var p = await CustomersAsync(host);
        var keys = (await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys", new
        {
            name = "worker", kind = "agent", grants = new[] { new { collection = "customers", read = true, write = true, requireApproval = false } },
        })).Json());
        var keyId = keys["key"]!["id"]!.GetValue<string>();
        var agent = host.As(keys["secret"]!.GetValue<string>());

        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys/{keyId}/pause", new { reason = "Investigating" })).EnsureSuccessStatusCode();
        var paused = await agent.GetAsync(Rows(p));
        Assert.Equal(HttpStatusCode.Forbidden, paused.StatusCode);
        Assert.Equal("Investigating", (await paused.Json())["message"]!.GetValue<string>());
        (await p.Owner.PostAsync($"/v1/projects/{p.Id}/keys/{keyId}/resume", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync(Rows(p))).StatusCode);

        // A daily budget of two changes.
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/keys/{keyId}", new { writesPerDay = 2 })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { status = "a" } })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { status = "b" } })).StatusCode);
        var over = await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { status = "c" } });
        Assert.Equal(HttpStatusCode.Forbidden, over.StatusCode);
        Assert.Contains("budget", (await over.Json())["message"]!.GetValue<string>());
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/keys/{keyId}", new { noBudget = true })).EnsureSuccessStatusCode();

        // Rotated with a grace period: both secrets work for now; the new one keeps the grants.
        var rotated = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys/{keyId}/rotate", new { graceMinutes = 10 })).Json();
        var fresh = host.As(rotated["secret"]!.GetValue<string>());
        Assert.Equal(keyId, rotated["key"]!["rotatedFrom"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await fresh.GetAsync(Rows(p))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync(Rows(p))).StatusCode);

        // Expiring the old one now: it stops at once on this server.
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/keys/{keyId}", new { expiresAt = DateTime.UtcNow.AddMinutes(-1) })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync(Rows(p))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fresh.GetAsync(Rows(p))).StatusCode);
    }

    [Fact]
    public async Task A_burst_of_changes_pauses_the_agent_and_the_kill_switch_stops_them_all()
    {
        var p = await CustomersAsync(host);
        await GovernAsync(p, new { pauseAgentAbovePerMinute = 3 });
        var agent = await WriterAsync(host, p, approval: false);
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++) codes.Add((await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { status = $"s{i}" } })).StatusCode);
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK], codes.Take(3));
        Assert.Equal(HttpStatusCode.Forbidden, codes[3]);
        var keysList = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/keys")).Json()).AsArray();
        Assert.Contains(keysList, k => k!["pausedReason"]?.GetValue<string>()?.Contains("automatically") == true);

        var other = await host.CreateAgentAsync(p, new { name = "reader", kind = "agent", grants = new[] { new { collection = "customers", read = true } } });
        (await p.Owner.PostAsync($"/v1/projects/{p.Id}/governance/pause-agents", null)).EnsureSuccessStatusCode();
        Assert.Equal((HttpStatusCode)423, (await other.GetAsync(Rows(p))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.GetAsync(Rows(p))).StatusCode); // People and owners carry on.
        (await p.Owner.PostAsync($"/v1/projects/{p.Id}/governance/resume-agents", null)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync(Rows(p))).StatusCode);
    }

    [Fact]
    public async Task Changes_can_be_undone_one_at_a_time_or_everything_an_agent_did()
    {
        var p = await CustomersAsync(host);
        var keyRes = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys", new
        {
            name = "careless", kind = "agent", grants = new[] { new { collection = "customers", read = true, write = true, delete = true, requireApproval = false } },
        })).Json();
        var agent = host.As(keyRes["secret"]!.GetValue<string>());
        var since = DateTime.UtcNow.AddSeconds(-1);
        (await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { credit_limit = 1 } })).EnsureSuccessStatusCode();
        (await agent.PatchAsJsonAsync($"{Rows(p)}/c2", new { data = new { credit_limit = 2 } })).EnsureSuccessStatusCode();
        (await agent.DeleteAsync($"{Rows(p)}/c3")).EnsureSuccessStatusCode();
        // A person builds on one of them: that undo must not overwrite it.
        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/c2", new { data = new { credit_limit = 2500 } })).EnsureSuccessStatusCode();

        var result = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/undo", new { actor = keyRes["key"]!["id"]!.GetValue<string>(), since, reason = "Bad batch" })).Json();
        Assert.Equal(2, result["undone"]!.GetValue<int>());
        Assert.Contains(result["results"]!.AsArray(), r => r!["status"]!.GetValue<string>() == "conflict" && r["recordId"]!.GetValue<string>() == "c2");
        Assert.Equal(5000m, (await (await p.Owner.GetAsync($"{Rows(p)}/c1")).Json())["data"]!["credit_limit"]!.GetValue<decimal>());
        Assert.Equal(2500m, (await (await p.Owner.GetAsync($"{Rows(p)}/c2")).Json())["data"]!["credit_limit"]!.GetValue<decimal>());
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.GetAsync($"{Rows(p)}/c3")).StatusCode);
        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task What_agents_read_is_logged_and_summed_up_per_agent()
    {
        var p = await CustomersAsync(host);
        var reader = await host.CreateAgentAsync(p, new { name = "reader", kind = "agent", grants = new[] { new { collection = "customers", read = true } } });
        (await reader.GetAsync(Rows(p))).EnsureSuccessStatusCode();
        (await reader.GetAsync($"{Rows(p)}/c1")).EnsureSuccessStatusCode();
        var log = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/access-log")).Json()).AsArray();
        Assert.Contains(log, e => e!["actorName"]!.GetValue<string>() == "reader" && e["action"]!.GetValue<string>() == "query" && e["count"]!.GetValue<int>() == 3);
        Assert.Contains(log, e => e!["action"]!.GetValue<string>() == "read" && e["sampleIds"]!.GetValue<string>() == "c1");
        var activity = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/agents/activity")).Json()).AsArray();
        Assert.Equal(4, activity.Single(a => a!["key"]!["name"]!.GetValue<string>() == "reader")!["reads"]!.GetValue<int>());
    }

    [Fact]
    public async Task Approvers_are_told_proposals_expire_and_the_audit_check_runs_on_its_schedule()
    {
        using var h = new TestHost();
        var p = await CustomersAsync(h);
        var agent = await WriterAsync(h, p);
        await GovernAsync(p, new { notifyEmails = new[] { "approver@example.test" }, proposalLifetimeHours = 1 });
        var held = await (await agent.PatchAsJsonAsync($"{Rows(p)}/c1", new { data = new { credit_limit = 7000 }, reason = "Order" })).Json();
        var worker = h.Services.GetRequiredService<GovernanceWorker>();
        await worker.RunOnceAsync(CancellationToken.None);
        await h.Services.GetRequiredService<Notifier>().FlushAsync(CancellationToken.None);
        var mail = h.Services.GetRequiredService<Anchorbase.Api.Accounts.EmailSender>().Recent;
        Assert.Contains(mail, m => m.To == "approver@example.test" && m.Subject.Contains("waiting for your approval"));

        // Past its time: expired, and it can no longer be approved.
        h.WithDb(p.Id, db => db.Proposals.Where(x => x.Id == held["proposal"]!["id"]!.GetValue<string>())
            .ExecuteUpdate(u => u.SetProperty(x => x.ExpiresAt, DateTime.UtcNow.AddMinutes(-1))));
        await worker.RunOnceAsync(CancellationToken.None);
        var all = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals")).Json()).AsArray();
        Assert.Equal("expired", all.Single()!["status"]!.GetValue<string>());

        // The scheduled check ran, and is on the record.
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=500")).Json()).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "audit.checked");
        var gov = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/governance")).Json();
        Assert.True(gov["lastVerifyValid"]!.GetValue<bool>());
    }
}
