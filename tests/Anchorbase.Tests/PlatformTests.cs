using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Webhooks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace Anchorbase.Tests;

public sealed class PlatformTests(TestHost host) : IClassFixture<TestHost>
{
    private static readonly object Notes = new
    {
        name = "notes",
        fields = new object[]
        {
            new { name = "title", type = "string", required = true },
            new { name = "status", type = "string", values = new[] { "open", "done" } },
        },
    };

    private static async Task<TestHost.NewProject> ProjectAsync(TestHost h)
    {
        var p = await h.CreateProjectAsync();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", Notes)).EnsureSuccessStatusCode();
        return p;
    }

    // ---------------------------------------------------------------- Agent2Agent server

    private static object Send(object data, string? taskId = null) => new
    {
        jsonrpc = "2.0",
        id = 1,
        method = "message/send",
        @params = new
        {
            message = new
            {
                kind = "message", role = "user", messageId = Guid.NewGuid().ToString(), taskId,
                parts = new object[] { new { kind = "data", data } },
            },
        },
    };

    private static object Rpc(string method, object @params) => new { jsonrpc = "2.0", id = 2, method, @params };

    private static async Task<JsonNode> CallAsync(HttpClient client, string projectId, object body)
    {
        var res = await client.PostAsJsonAsync($"/a2a/{projectId}", body);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await res.Json();
    }

    [Fact]
    public async Task A2a_card_is_public_and_lists_the_same_skills_as_mcp()
    {
        var p = await ProjectAsync(host);
        var card = await (await host.CreateClient().GetAsync($"/a2a/{p.Id}/.well-known/agent-card.json")).Json();

        Assert.Equal(A2aServer.ProtocolVersion, card["protocolVersion"]!.GetValue<string>());
        Assert.EndsWith($"/a2a/{p.Id}", card["url"]!.GetValue<string>());
        var skills = card["skills"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).ToList();
        Assert.Contains("submit_change", skills);
        Assert.Contains("hand_off", skills);
        Assert.Equal("bearer", card["securitySchemes"]!["bearer"]!["scheme"]!.GetValue<string>());

        // Calling it needs a key.
        var anonymous = await host.CreateClient().PostAsJsonAsync($"/a2a/{p.Id}", Send(new { skill = "list_collections" }));
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
    }

    [Fact]
    public async Task A2a_write_waits_in_auth_required_until_a_person_approves()
    {
        var p = await ProjectAsync(host);
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "a2a agent", kind = "agent",
            grants = new[] { new { collection = "notes", read = true, write = true, requireApproval = true } },
        });

        // A read completes at once, with the result as a data artifact.
        var read = await CallAsync(agent, p.Id, Send(new { skill = "list_collections", input = new { } }));
        Assert.Equal("completed", read["result"]!["status"]!["state"]!.GetValue<string>());
        Assert.Equal("notes", read["result"]!["artifacts"]![0]!["parts"]![0]!["data"]!["items"]![0]!["name"]!.GetValue<string>());

        // A write is held for approval.
        var sent = await CallAsync(agent, p.Id, Send(new
        {
            skill = "submit_change",
            input = new { collection = "notes", operation = "create", id = "n1", data = new { title = "From A2A" }, reason = "test" },
        }));
        var task = sent["result"]!;
        Assert.Equal("auth-required", task["status"]!["state"]!.GetValue<string>());
        var taskId = task["id"]!.GetValue<string>();
        var proposalId = task["metadata"]!["proposalId"]!.GetValue<string>();

        // The agent cannot approve its own proposal.
        Assert.Equal(HttpStatusCode.Forbidden,
            (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposalId}/approve", new { })).StatusCode);

        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposalId}/approve", new { note = "ok" })).EnsureSuccessStatusCode();

        var after = await CallAsync(agent, p.Id, Rpc("tasks/get", new { id = taskId }));
        Assert.Equal("completed", after["result"]!["status"]!["state"]!.GetValue<string>());
        Assert.Equal("From A2A", after["result"]!["artifacts"]![0]!["parts"]![0]!["data"]!["record"]!["data"]!["title"]!.GetValue<string>());

        // A rejected one ends rejected.
        var second = (await CallAsync(agent, p.Id, Send(new
        {
            skill = "submit_change",
            input = new { collection = "notes", operation = "create", data = new { title = "No" }, reason = "test" },
        })))["result"]!;
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{second["metadata"]!["proposalId"]}/reject", new { note = "not needed" }))
            .EnsureSuccessStatusCode();
        var rejected = await CallAsync(agent, p.Id, Rpc("tasks/get", new { id = second["id"]!.GetValue<string>() }));
        Assert.Equal("rejected", rejected["result"]!["status"]!["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task A2a_cancel_withdraws_the_proposal_and_others_cannot_see_the_task()
    {
        var p = await ProjectAsync(host);
        var grants = new[] { new { collection = "notes", read = true, write = true, requireApproval = true } };
        var agent = await host.CreateAgentAsync(p, new { name = "one", kind = "agent", grants });
        var other = await host.CreateAgentAsync(p, new { name = "two", kind = "agent", grants });

        var task = (await CallAsync(agent, p.Id, Send(new
        {
            skill = "submit_change",
            input = new { collection = "notes", operation = "create", data = new { title = "Maybe" }, reason = "test" },
        })))["result"]!;
        var id = task["id"]!.GetValue<string>();

        var hidden = await CallAsync(other, p.Id, Rpc("tasks/get", new { id }));
        Assert.Equal(-32001, hidden["error"]!["code"]!.GetValue<int>());

        var canceled = await CallAsync(agent, p.Id, Rpc("tasks/cancel", new { id }));
        Assert.Equal("canceled", canceled["result"]!["status"]!["state"]!.GetValue<string>());

        var proposals = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json();
        Assert.Empty(proposals.AsArray());

        var again = await CallAsync(agent, p.Id, Rpc("tasks/cancel", new { id }));
        Assert.Equal(-32002, again["error"]!["code"]!.GetValue<int>());
    }

    [Fact]
    public async Task A2a_refuses_free_text_and_unknown_methods_clearly()
    {
        var p = await ProjectAsync(host);
        var text = await CallAsync(p.Owner, p.Id, new
        {
            jsonrpc = "2.0", id = 1, method = "message/send",
            @params = new { message = new { kind = "message", role = "user", messageId = "x", parts = new[] { new { kind = "text", text = "please tidy my notes" } } } },
        });
        Assert.Equal("rejected", text["result"]!["status"]!["state"]!.GetValue<string>());
        Assert.Contains("skill", text["result"]!["status"]!["message"]!["parts"]![0]!["text"]!.GetValue<string>());

        var unknown = await CallAsync(p.Owner, p.Id, Rpc("tasks/explode", new { }));
        Assert.Equal(-32601, unknown["error"]!["code"]!.GetValue<int>());

        var stream = await CallAsync(p.Owner, p.Id, Rpc("message/stream", new { }));
        Assert.Equal(-32004, stream["error"]!["code"]!.GetValue<int>());
    }

    // ---------------------------------------------------------------- Handoffs between two deployments

    [Fact]
    public async Task Handoff_to_another_agent_waits_for_approval_then_runs_there()
    {
        using var remote = new TestHost();
        var remoteProject = await ProjectAsync(remote);
        var remoteKey = await CreateAgentSecretAsync(remoteProject, new
        {
            name = "caller", kind = "agent", grants = new[] { new { collection = "*", read = true } },
        });

        using var local = new TestHost
        {
            // Calls to the remote agent go to the second in-memory server.
            ExtraServices = s => s.AddHttpClient(HandoffService.HttpClientName)
                .ConfigurePrimaryHttpMessageHandler(() => remote.Server.CreateHandler()),
        };
        var p = await ProjectAsync(local);

        var registered = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/agents", new
        {
            name = "remote-notes",
            url = $"http://localhost/a2a/{remoteProject.Id}/.well-known/agent-card.json",
            authHeader = $"Bearer {remoteKey}",
        });
        Assert.Equal(HttpStatusCode.Created, registered.StatusCode);
        var agentDto = await registered.Json();
        Assert.True(agentDto["skills"]!.AsArray().Count > 3);

        var worker = await local.CreateAgentAsync(p, new
        {
            name = "worker", kind = "agent",
            grants = new[] { new { collection = "agent:remote-notes", read = true, write = true, requireApproval = true } },
        });
        var nobody = await local.CreateAgentAsync(p, new
        {
            name = "nobody", kind = "agent", grants = new[] { new { collection = "notes", read = true } },
        });

        // Without a grant on the agent, no handoff.
        Assert.Equal(HttpStatusCode.Forbidden, (await nobody.PostAsJsonAsync($"/v1/projects/{p.Id}/handoffs",
            new { agent = "remote-notes", data = new { skill = "list_collections" }, reason = "x" })).StatusCode);

        var asked = await worker.PostAsJsonAsync($"/v1/projects/{p.Id}/handoffs",
            new { agent = "remote-notes", data = new { skill = "list_collections", input = new { } }, reason = "Need their tables" });
        Assert.Equal(HttpStatusCode.Accepted, asked.StatusCode);
        var handoffId = (await asked.Json())["id"]!.GetValue<string>();

        Assert.Equal(HttpStatusCode.Forbidden,
            (await worker.PostAsJsonAsync($"/v1/projects/{p.Id}/handoffs/{handoffId}/approve", new { })).StatusCode);

        var approved = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/handoffs/{handoffId}/approve", new { })).Json();
        Assert.Equal("sent", approved["status"]!.GetValue<string>());
        Assert.Equal("completed", approved["remoteState"]!.GetValue<string>());
        Assert.Equal("notes", approved["response"]!["artifacts"]![0]!["parts"]![0]!["data"]!["items"]![0]!["name"]!.GetValue<string>());

        // The remote side recorded the task it ran for us.
        var remoteTasks = await (await remoteProject.Owner.GetAsync($"/v1/projects/{remoteProject.Id}/a2a/tasks")).Json();
        Assert.Single(remoteTasks.AsArray());

        var audit = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit")).Json();
        var actions = audit.AsArray().Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Contains("agent.registered", actions);
        Assert.Contains("handoff.requested", actions);
        Assert.Contains("handoff.approved", actions);
        Assert.Contains("handoff.sent", actions);
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());
    }

    private static async Task<string> CreateAgentSecretAsync(TestHost.NewProject project, object body)
    {
        var res = await project.Owner.PostAsJsonAsync($"/v1/projects/{project.Id}/keys", body);
        res.EnsureSuccessStatusCode();
        return (await res.Json())["secret"]!.GetValue<string>();
    }

    [Fact]
    public async Task Private_network_addresses_are_refused_unless_allowed()
    {
        var strict = new AnchorOptions();
        await Assert.ThrowsAsync<ApiError>(() => NetworkGuard.CheckAsync("https://127.0.0.1/hook", strict, default));
        await Assert.ThrowsAsync<ApiError>(() => NetworkGuard.CheckAsync("https://10.1.2.3/hook", strict, default));
        await Assert.ThrowsAsync<ApiError>(() => NetworkGuard.CheckAsync("http://93.184.215.14/hook", strict, default));
        await Assert.ThrowsAsync<ApiError>(() => NetworkGuard.CheckAsync("ftp://example.com/x", strict, default));
        var ok = await NetworkGuard.CheckAsync("https://93.184.215.14/hook", strict, default);
        Assert.Equal("93.184.215.14", ok.Host);
        await NetworkGuard.CheckAsync("http://localhost:9999/x", new AnchorOptions { AllowPrivateNetworkTargets = true }, default);
    }

    // ---------------------------------------------------------------- Storage

    [Fact]
    public async Task Storage_uploads_are_checked_audited_and_shareable()
    {
        var p = await ProjectAsync(host);
        var b = $"/v1/projects/{p.Id}/buckets";
        (await p.Owner.PostAsJsonAsync(b, new { name = "photos", maxBytes = 1000, allowedTypes = new[] { "image/*", "text/plain" } })).EnsureSuccessStatusCode();

        var bytes = Encoding.UTF8.GetBytes("hello file");
        var up = await p.Owner.PutAsync($"{b}/photos/files/site/one.txt", Content(bytes, "text/plain"));
        Assert.Equal(HttpStatusCode.Created, up.StatusCode);
        var file = await up.Json();
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(bytes)), file["sha256"]!.GetValue<string>());

        var again = await p.Owner.PutAsync($"{b}/photos/files/site/one.txt", Content(Encoding.UTF8.GetBytes("hello again"), "text/plain"));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(2, (await again.Json())["version"]!.GetValue<long>());
        Assert.Equal("hello again", await (await p.Owner.GetAsync($"{b}/photos/files/site/one.txt")).Content.ReadAsStringAsync());

        // Limits and checks.
        Assert.Equal((HttpStatusCode)413, (await p.Owner.PutAsync($"{b}/photos/files/big.txt", Content(new byte[2000], "text/plain"))).StatusCode);
        Assert.Equal((HttpStatusCode)415, (await p.Owner.PutAsync($"{b}/photos/files/a.pdf", Content(bytes, "application/pdf"))).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await p.Owner.PutAsync($"{b}/photos/files/a%2F..%2F..%2Fescape.txt", Content(bytes, "text/plain"))).StatusCode);

        // Agents need a grant; an upload that needs approval is held (UploadApprovalTests).
        var reader = await host.CreateAgentAsync(p, new { name = "r", kind = "agent", grants = new[] { new { collection = "notes", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync($"{b}/photos/files/site/one.txt")).StatusCode);
        var gated = await host.CreateAgentAsync(p, new
        {
            name = "g", kind = "agent", grants = new[] { new { collection = "bucket:photos", read = true, write = true, requireApproval = true } },
        });
        var gatedRes = await gated.PutAsync($"{b}/photos/files/g.txt", Content(bytes, "text/plain"));
        Assert.Equal(HttpStatusCode.Accepted, gatedRes.StatusCode);
        Assert.Equal("pending", (await gatedRes.Json())["status"]!.GetValue<string>());
        var direct = await host.CreateAgentAsync(p, new
        {
            name = "d", kind = "agent", grants = new[] { new { collection = "bucket:photos", read = true, write = true, requireApproval = false } },
        });
        Assert.Equal(HttpStatusCode.Created, (await direct.PutAsync($"{b}/photos/files/d.txt", Content(bytes, "text/plain"))).StatusCode);

        // Signed links work without a key, and only unaltered.
        var signed = await (await p.Owner.PostAsJsonAsync($"{b}/photos/sign", new { path = "site/one.txt", expiresIn = 60 })).Json();
        var path = signed["path"]!.GetValue<string>();
        var anonymous = host.CreateClient();
        Assert.Equal("hello again", await (await anonymous.GetAsync(path)).Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync(path.Replace("sig=", "sig=x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync(path.Replace("one.txt", "d.txt"))).StatusCode);

        // Private files are not public.
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync($"/storage/v1/public/{p.Id}/photos/site/one.txt")).StatusCode);

        // A public bucket serves without a key.
        (await p.Owner.PostAsJsonAsync(b, new { name = "open", @public = true })).EnsureSuccessStatusCode();
        (await p.Owner.PutAsync($"{b}/open/files/hi.txt", Content(bytes, "text/plain"))).EnsureSuccessStatusCode();
        Assert.Equal("hello file", await (await anonymous.GetAsync($"/storage/v1/public/{p.Id}/open/hi.txt")).Content.ReadAsStringAsync());

        // Delete, and every step is in the audit log.
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.DeleteAsync($"{b}/photos/files/site/one.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"{b}/photos/files/site/one.txt")).StatusCode);
        var actions = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit")).Json()).AsArray()
            .Select(e => e!["action"]!.GetValue<string>()).ToList();
        Assert.Equal(4, actions.Count(a => a == "file.uploaded"));
        Assert.Contains("file.deleted", actions);
        Assert.Contains("bucket.created", actions);
    }

    private static ByteArrayContent Content(byte[] bytes, string type)
    {
        var c = new ByteArrayContent(bytes);
        c.Headers.ContentType = new MediaTypeHeaderValue(type);
        return c;
    }

    // ---------------------------------------------------------------- Realtime

    [Fact]
    public async Task Realtime_streams_changes_the_key_may_read_and_broadcasts()
    {
        var p = await ProjectAsync(host);
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "secrets", fields = new object[] { new { name = "value", type = "string" } },
        })).EnsureSuccessStatusCode();
        var agent = await host.CreateAgentAsync(p, new { name = "listener", kind = "agent", grants = new[] { new { collection = "notes", read = true } } });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var stream = await OpenStreamAsync(agent, $"/v1/projects/{p.Id}/realtime?channels=room-1&presence=%7B%22x%22%3A1%7D", cts.Token);
        Assert.Equal("ready", (await stream.NextAsync(cts.Token)).Event);

        // A change the agent may not read is not sent; one it may read is.
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/secrets/records", new { data = new { value = "hidden" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/records", new { id = "live", data = new { title = "Live" } })).EnsureSuccessStatusCode();

        var change = await stream.NextAsync(cts.Token, e => e.Event == "change");
        Assert.Equal("live", change.Data["id"]!.GetValue<string>());
        Assert.Equal("notes", change.Data["collection"]!.GetValue<string>());

        var sent = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/realtime/broadcast",
            new { channel = "room-1", @event = "wave", payload = new { hi = true } })).Json();
        Assert.Equal(1, sent["delivered"]!.GetValue<int>());
        var broadcast = await stream.NextAsync(cts.Token, e => e.Event == "broadcast");
        Assert.Equal("wave", broadcast.Data["event"]!.GetValue<string>());
        Assert.True(broadcast.Data["payload"]!["hi"]!.GetValue<bool>());

        var members = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/realtime/presence?channel=room-1")).Json();
        Assert.Equal("listener", members[0]!["name"]!.GetValue<string>());
    }

    private sealed record SseEvent(string Event, JsonNode Data);

    private sealed class SseStream(HttpResponseMessage response, StreamReader reader) : IAsyncDisposable
    {
        public async Task<SseEvent> NextAsync(CancellationToken ct, Func<SseEvent, bool>? match = null)
        {
            while (true)
            {
                string? name = null;
                var data = new StringBuilder();
                while (true)
                {
                    var line = await reader.ReadLineAsync(ct) ?? throw new EndOfStreamException();
                    if (line.Length == 0) break;
                    if (line.StartsWith("event: ", StringComparison.Ordinal)) name = line[7..];
                    else if (line.StartsWith("data: ", StringComparison.Ordinal)) data.Append(line[6..]);
                }

                if (name is null) continue;
                var e = new SseEvent(name, JsonNode.Parse(data.ToString())!);
                if (match is null || match(e)) return e;
            }
        }

        public ValueTask DisposeAsync()
        {
            reader.Dispose();
            response.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private static async Task<SseStream> OpenStreamAsync(HttpClient client, string url, CancellationToken ct)
    {
        var res = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead, ct);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return new SseStream(res, new StreamReader(await res.Content.ReadAsStreamAsync(ct)));
    }

    // ---------------------------------------------------------------- Webhooks

    private sealed class Receiver : HttpMessageHandler
    {
        public List<(string Body, string Signature)> Received { get; } = [];
        public HttpStatusCode Answer { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            lock (Received) Received.Add((body, request.Headers.GetValues("X-Anchorbase-Signature").Single()));
            return new HttpResponseMessage(Answer);
        }
    }

    [Fact]
    public async Task Webhooks_deliver_signed_changes_in_order_and_back_off_on_failure()
    {
        var receiver = new Receiver();
        using var h = new TestHost
        {
            ExtraServices = s => s.AddHttpClient(WebhookDispatcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => receiver),
        };
        var p = await ProjectAsync(h);
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/records", new { id = "before", data = new { title = "Before" } }))
            .EnsureSuccessStatusCode();

        var created = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/webhooks",
            new { url = "http://receiver.test/hook", collections = new[] { "notes" } })).Json();
        var secret = created["secret"]!.GetValue<string>();
        var hookId = created["webhook"]!["id"]!.GetValue<string>();

        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/records", new { id = "a", data = new { title = "A" } })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/records/a", new { data = new { status = "done" } })).EnsureSuccessStatusCode();

        await Until(() => receiver.Received.SelectMany(r => Events(r.Body)).Count() >= 2);

        var (body, signature) = receiver.Received[0];
        var t = signature.Split(',')[0][2..];
        Assert.Equal(WebhookService.Sign(secret, long.Parse(t), body), signature);

        var events = receiver.Received.SelectMany(r => Events(r.Body)).ToList();
        Assert.DoesNotContain(events, e => e["id"]!.GetValue<string>() == "before"); // Starts from when it was added.
        Assert.Equal(["record.created", "record.updated"], events.Select(e => e["type"]!.GetValue<string>()).ToArray());
        Assert.Equal("done", events[1]["after"]!["status"]!.GetValue<string>());
        Assert.Null(events[1]["before"]!["status"]);

        // A failing receiver is retried later; nothing is skipped.
        receiver.Answer = HttpStatusCode.InternalServerError;
        var count = receiver.Received.Count;
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/records", new { id = "b", data = new { title = "B" } })).EnsureSuccessStatusCode();
        await Until(() => receiver.Received.Count > count);
        await Until(async () => (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/webhooks")).Json())[0]!["failures"]!.GetValue<int>() >= 1);

        receiver.Answer = HttpStatusCode.OK;
        await Until(() => receiver.Received.Skip(count).SelectMany(r => Events(r.Body)).Count(e => e["id"]!.GetValue<string>() == "b") >= 2, 15);

        var deliveries = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/webhooks/{hookId}/deliveries")).Json();
        Assert.Contains(deliveries.AsArray(), d => !d!["succeeded"]!.GetValue<bool>());
        Assert.Contains(deliveries.AsArray(), d => d!["succeeded"]!.GetValue<bool>());
    }

    private static IEnumerable<JsonNode> Events(string body) => JsonNode.Parse(body)!["events"]!.AsArray()!.Select(e => e!);

    private static Task Until(Func<bool> condition, int seconds = 10) => Until(() => Task.FromResult(condition()), seconds);

    private static async Task Until(Func<Task<bool>> condition, int seconds = 10)
    {
        var end = DateTime.UtcNow.AddSeconds(seconds);
        while (!await condition())
        {
            if (DateTime.UtcNow > end) throw new TimeoutException("Condition not met in time.");
            await Task.Delay(100);
        }
    }

    // ---------------------------------------------------------------- MCP sees the new tools

    [Fact]
    public async Task Overview_counts_everything_for_the_studio()
    {
        var p = await ProjectAsync(host);
        var o = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/overview")).Json();
        Assert.Equal(1, o["collections"]!.GetValue<int>());
        Assert.EndsWith($"/a2a/{p.Id}/.well-known/agent-card.json", o["endpoints"]!["agentCard"]!.GetValue<string>());

        var agent = await host.CreateAgentAsync(p, new { name = "x", kind = "agent", grants = new[] { new { collection = "notes", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync($"/v1/projects/{p.Id}/overview")).StatusCode);
    }
}
