using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Streams: Kafka-style topics, consumer groups, approval for agents' messages, tables as streams.</summary>
public sealed class StreamTests(TestHost host) : IClassFixture<TestHost>
{
    private static async Task<JsonNode> OkAsync(HttpResponseMessage res)
    {
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Json();
    }

    private static async Task CreateTopicAsync(TestHost.NewProject p, string name, int partitions, object? extra = null)
    {
        var body = new JsonObject { ["name"] = name, ["partitions"] = partitions };
        if (extra is not null) foreach (var (k, v) in JsonSerializerNode(extra)) body[k] = v?.DeepClone();
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/streams/topics", body));
    }

    private static JsonObject JsonSerializerNode(object o) => System.Text.Json.JsonSerializer.SerializeToNode(o, HttpExtensions.Web)!.AsObject();

    [Fact]
    public async Task Messages_with_one_key_stay_in_order_and_the_chain_shows_tampering()
    {
        var p = await host.CreateProjectAsync("Streams basics");
        var api = $"/v1/projects/{p.Id}/streams";
        await CreateTopicAsync(p, "orders.events", 4);

        // Ten events for each of three orders, one request each, in order.
        foreach (var i in Enumerable.Range(0, 10))
            foreach (var order in new[] { "o1", "o2", "o3" })
                await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics/orders.events/messages", new { key = order, value = new { order, step = i } }));

        var all = await OkAsync(await p.Owner.GetAsync($"{api}/topics/orders.events/messages?limit=100"));
        var messages = all["messages"]!.AsArray();
        Assert.Equal(30, messages.Count);
        foreach (var order in new[] { "o1", "o2", "o3" })
        {
            var mine = messages.Where(m => m!["key"]!.GetValue<string>() == order).ToList();
            Assert.Single(mine.Select(m => m!["partition"]!.GetValue<int>()).Distinct()); // One key, one partition...
            Assert.Equal(Enumerable.Range(0, 10), mine.Select(m => m!["value"]!["step"]!.GetValue<int>())); // ...in order.
            Assert.All(mine, m => Assert.Equal("json", m!["format"]!.GetValue<string>()));
        }

        // The key picks the partition the way Kafka's Java producer does (murmur2), so both put "o1" in the same place.
        var o1 = messages.First(m => m!["key"]!.GetValue<string>() == "o1")!["partition"]!.GetValue<int>();
        Assert.Equal((Anchorbase.Api.Streams.StreamLog.Murmur2("o1"u8) & 0x7fffffff) % 4, o1);

        // Read on from where a partition got to.
        var part = await OkAsync(await p.Owner.GetAsync($"{api}/topics/orders.events/messages?partition={o1}&offset=5&limit=3"));
        Assert.Equal(3, part["messages"]!.AsArray().Count);
        Assert.Equal(5, part["messages"]![0]!["offset"]!.GetValue<long>());
        Assert.Equal(8, part["next"]![o1.ToString()]!.GetValue<long>());

        // A long poll at the end waits for the next message.
        var waiting = p.Owner.GetAsync($"{api}/topics/orders.events/messages?partition={o1}&from=latest&wait=10000");
        await Task.Delay(300);
        Assert.False(waiting.IsCompleted);
        // Under load the poll may not have begun waiting yet: publish again until it wakes (it starts from the latest).
        var published = 0;
        for (var i = 0; i < 20 && !waiting.IsCompleted; i++)
        {
            await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics/orders.events/messages", new { key = "o1", value = "late" }));
            published++;
            await Task.WhenAny(waiting, Task.Delay(250));
        }

        var woke = await OkAsync(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("late", woke["messages"]![0]!["value"]!.GetValue<string>());

        // The chain checks out; editing a message breaks it at that message.
        var check = await OkAsync(await p.Owner.GetAsync($"{api}/topics/orders.events/verify"));
        Assert.True(check["valid"]!.GetValue<bool>());
        Assert.Equal(30 + published, check["messages"]!.GetValue<long>());
        host.WithDb(p.Id, db =>
        {
            var m = db.StreamMessages.Single(x => x.ProjectId == p.Id && x.Topic == "orders.events" && x.Partition == o1 && x.Offset == 3);
            m.Value = "{\"order\":\"o1\",\"step\":999}"u8.ToArray();
            db.SaveChanges();
        });
        check = await OkAsync(await p.Owner.GetAsync($"{api}/topics/orders.events/verify"));
        Assert.False(check["valid"]!.GetValue<bool>());
        var broken = check["partitions"]!.AsArray().Single(x => !x!["valid"]!.GetValue<bool>());
        Assert.Equal(3, broken!["brokenAt"]!.GetValue<long>());
    }

    [Fact]
    public async Task Concurrent_publishers_get_every_offset_once()
    {
        var p = await host.CreateProjectAsync("Streams concurrency");
        var api = $"/v1/projects/{p.Id}/streams";
        await CreateTopicAsync(p, "clicks", 3);

        // 20 publishers, 25 batches of 4 each: 2,000 messages, appended in groups.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(async w =>
        {
            for (var i = 0; i < 25; i++)
            {
                var batch = Enumerable.Range(0, 4).Select(j => new { key = $"u{w}-{j}", value = new { w, i, j } }).ToArray();
                await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics/clicks/messages", new { messages = batch }));
            }
        }));

        var topic = await OkAsync(await p.Owner.GetAsync($"{api}/topics/clicks"));
        Assert.Equal(2000, topic["messages"]!.GetValue<long>());
        host.WithDb(p.Id, db =>
        {
            foreach (var g in db.StreamMessages.Where(x => x.ProjectId == p.Id && x.Topic == "clicks").AsEnumerable().GroupBy(x => x.Partition))
            {
                var offsets = g.Select(x => x.Offset).OrderBy(x => x).ToList();
                Assert.Equal(Enumerable.Range(0, offsets.Count).Select(x => (long)x), offsets); // No gaps, no repeats.
            }
        });
        Assert.True((await OkAsync(await p.Owner.GetAsync($"{api}/topics/clicks/verify")))["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_group_shares_partitions_and_a_stopped_member_loses_nothing()
    {
        var p = await host.CreateProjectAsync("Streams groups");
        var api = $"/v1/projects/{p.Id}/streams";
        await CreateTopicAsync(p, "jobs", 4);
        for (var i = 0; i < 40; i++)
            await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics/jobs/messages", new { key = $"k{i}", value = i }));

        async Task<JsonNode> Poll(string member, int max = 100, string commit = "auto") =>
            await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/groups/workers/poll", new { topics = new[] { "jobs" }, member, max, commit }));

        // Alone, the first member gets every partition; when a second joins, they split them two and two.
        var a = await Poll("a", max: 1);
        Assert.Equal(4, a["assignment"]!.AsArray().Count);
        await Poll("b", max: 1); // Joins: b's share is still held by a.
        a = await Poll("a", max: 1); // a lets go of b's share...
        var b = await Poll("b", max: 1); // ...and b takes it.
        Assert.Equal(2, a["assignment"]!.AsArray().Count);
        Assert.Equal(2, b["assignment"]!.AsArray().Count);
        var aParts = a["assignment"]!.AsArray().Select(x => x!["partition"]!.GetValue<int>()).ToHashSet();
        Assert.DoesNotContain(b["assignment"]!.AsArray(), x => aParts.Contains(x!["partition"]!.GetValue<int>()));

        // b takes a batch, then stops without committing (it never polls again).
        var taken = await Poll("b", max: 100, commit: "manual");
        var takenValues = taken["messages"]!.AsArray().Select(m => m!["value"]!.GetValue<int>()).ToHashSet();
        Assert.NotEmpty(takenValues);
        host.WithDb(p.Id, db =>
        {
            // Its session runs out.
            foreach (var m in db.StreamMembers.Where(x => x.ProjectId == p.Id && x.MemberId == "b")) m.LastSeen = m.LastSeen.AddMinutes(-5);
            foreach (var c in db.StreamCursors.Where(x => x.ProjectId == p.Id && x.Owner == "b")) c.LeaseUntil = DateTime.UtcNow.AddMinutes(-1);
            db.SaveChanges();
        });

        // a carries on with all four partitions, and gets b's unfinished messages again.
        var seen = new List<int>();
        for (var i = 0; i < 10; i++)
        {
            var next = await Poll("a");
            seen.AddRange(next["messages"]!.AsArray().Select(m => m!["value"]!.GetValue<int>()));
            if (next["messages"]!.AsArray().Count == 0 && next["assignment"]!.AsArray().Count == 4) break;
        }

        Assert.Superset(takenValues, seen.ToHashSet());
        var group = await OkAsync(await p.Owner.GetAsync($"{api}/groups/workers"));
        Assert.Equal(0, group["lag"]!.GetValue<long>());

        // Replay: back to the start, once its members have stopped.
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"{api}/groups/workers/reset", new { topic = "jobs", to = "earliest" })).StatusCode);
        (await p.Owner.PostAsJsonAsync($"{api}/groups/workers/leave", new { member = "a" })).EnsureSuccessStatusCode();
        host.WithDb(p.Id, db =>
        {
            foreach (var m in db.StreamMembers.Where(x => x.ProjectId == p.Id)) m.LastSeen = m.LastSeen.AddMinutes(-5);
            db.SaveChanges();
        });
        group = await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/groups/workers/reset", new { topic = "jobs", to = "earliest" }));
        Assert.Equal(40, group["lag"]!.GetValue<long>());
    }

    [Fact]
    public async Task Agents_publish_with_a_grant_and_held_messages_wait_for_a_person()
    {
        var p = await host.CreateProjectAsync("Streams approvals");
        var api = $"/v1/projects/{p.Id}/streams";
        await CreateTopicAsync(p, "payments.commands", 1);
        await CreateTopicAsync(p, "notes", 1);

        var careful = await host.CreateAgentAsync(p, new
        {
            name = "payments bot", kind = "agent",
            grants = new object[]
            {
                new { collection = "topic:payments.*", read = true, write = true, requireApproval = true },
                new { collection = "topic:notes", read = true, write = true, requireApproval = false },
            },
        });
        var nosy = await host.CreateAgentAsync(p, new { name = "reader", kind = "agent", grants = new[] { new { collection = "orders", read = true } } });

        // A grant without approval publishes at once.
        var note = await careful.PostAsJsonAsync($"{api}/topics/notes/messages", new { value = "hello" });
        Assert.Equal(HttpStatusCode.Created, note.StatusCode);

        // A grant with approval holds the message as a proposal; nothing is on the topic yet.
        var held = await careful.PostAsJsonAsync($"{api}/topics/payments.commands/messages", new { key = "inv-7", value = new { pay = 120.5 }, reason = "Invoice 7 is due" });
        Assert.Equal(HttpStatusCode.Accepted, held.StatusCode);
        var proposal = (await held.Json())["proposal"]!.GetValue<string>();
        var before = await OkAsync(await p.Owner.GetAsync($"{api}/topics/payments.commands/messages"));
        Assert.Empty(before["messages"]!.AsArray());

        // The agent cannot approve; a person can, and the message lands as the agent's, saying who approved it.
        Assert.Equal(HttpStatusCode.Forbidden, (await careful.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposal}/approve", new { })).StatusCode);
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposal}/approve", new { note = "ok" }));
        var after = await OkAsync(await careful.GetAsync($"{api}/topics/payments.commands/messages"));
        var m = after["messages"]![0]!;
        Assert.Equal(120.5, m["value"]!["pay"]!.GetValue<double>());
        Assert.Equal("payments bot", m["producer"]!["name"]!.GetValue<string>());
        Assert.NotNull(m["headers"]!["anchorbase-approved-by"]);
        Assert.True((await OkAsync(await p.Owner.GetAsync($"{api}/topics/payments.commands/verify")))["valid"]!.GetValue<bool>());

        // No grant: the topics are not there at all, and publishing is refused.
        Assert.Equal(HttpStatusCode.NotFound, (await nosy.PostAsJsonAsync($"{api}/topics/notes/messages", new { value = "x" })).StatusCode);
        var visible = (await OkAsync(await nosy.GetAsync($"{api}/topics"))).AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.DoesNotContain("notes", visible);

        // Another key cannot join the payments bot's group and take its messages.
        await OkAsync(await careful.PostAsJsonAsync($"{api}/groups/payer/poll", new { topics = new[] { "notes" } }));
        var other = await host.CreateAgentAsync(p, new { name = "other", kind = "agent", grants = new[] { new { collection = "topic:*", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await other.PostAsJsonAsync($"{api}/groups/payer/poll", new { topics = new[] { "notes" } })).StatusCode);
    }

    [Fact]
    public async Task Every_table_is_a_stream_of_its_changes()
    {
        var p = await host.CreateProjectAsync("Streams tables");
        var api = $"/v1/projects/{p.Id}";
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "orders", fields = new object[] { new { name = "status", type = "string" } } }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "notes", fields = new object[] { new { name = "text", type = "string" } } }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/orders/records", new { id = "o1", data = new { status = "open" } }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/notes/records", new { id = "n1", data = new { text = "hi" } }));
        await OkAsync(await p.Owner.PatchAsJsonAsync($"{api}/collections/orders/records/o1", new { data = new { status = "sent" } }));
        (await p.Owner.DeleteAsync($"{api}/collections/orders/records/o1")).EnsureSuccessStatusCode();

        var topics = (await OkAsync(await p.Owner.GetAsync($"{api}/streams/topics"))).AsArray().Select(t => t!["name"]!.GetValue<string>()).ToList();
        Assert.Contains("table.orders", topics);
        Assert.Contains("audit", topics);

        var changes = (await OkAsync(await p.Owner.GetAsync($"{api}/streams/topics/table.orders/messages")))["messages"]!.AsArray();
        Assert.Equal(["create", "update", "delete"], changes.Select(c => c!["value"]!["op"]!.GetValue<string>()));
        Assert.Equal("sent", changes[1]!["value"]!["after"]!["status"]!.GetValue<string>());
        Assert.Equal("open", changes[1]!["value"]!["before"]!["status"]!.GetValue<string>());
        Assert.All(changes, c => Assert.Equal("o1", c!["key"]!.GetValue<string>()));

        // A group reads it like any topic, and picks up the next change.
        var first = await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/streams/groups/mirror/poll", new { topics = new[] { "table.orders" } }));
        Assert.Equal(3, first["messages"]!.AsArray().Count);
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/orders/records", new { id = "o2", data = new { status = "open" } }));
        var second = await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/streams/groups/mirror/poll", new { topics = new[] { "table.orders" }, member = first["member"]!.GetValue<string>(), waitMs = 2000 }));
        Assert.Equal("o2", Assert.Single(second["messages"]!.AsArray())!["key"]!.GetValue<string>());

        // Read-only: changes come from the table.
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.PostAsJsonAsync($"{api}/streams/topics/table.orders/messages", new { value = 1 })).StatusCode);
    }

    [Fact]
    public async Task Retention_removes_old_messages_and_the_chain_still_checks()
    {
        var p = await host.CreateProjectAsync("Streams retention");
        var api = $"/v1/projects/{p.Id}/streams";
        await CreateTopicAsync(p, "metrics", 1, new { retentionMessages = 5 });
        for (var i = 0; i < 12; i++) await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics/metrics/messages", new { value = i }));

        using (var scope = host.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<Anchorbase.Api.Streams.StreamRetention>().RunOnceAsync(CancellationToken.None);

        var read = await OkAsync(await p.Owner.GetAsync($"{api}/topics/metrics/messages"));
        Assert.Equal(Enumerable.Range(7, 5), read["messages"]!.AsArray().Select(m => m!["value"]!.GetValue<int>()));
        Assert.Equal(7, read["start"]!["0"]!.GetValue<long>());
        Assert.True((await OkAsync(await p.Owner.GetAsync($"{api}/topics/metrics/verify")))["valid"]!.GetValue<bool>());
    }
    [Fact]
    public async Task A_function_runs_on_new_messages_and_publishes_onward()
    {
        var p = await host.CreateProjectAsync("Streams functions");
        var api = $"/v1/projects/{p.Id}";
        await CreateTopicAsync(p, "orders.in", 2);
        await CreateTopicAsync(p, "orders.out", 1);
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/streams/topics/orders.in/messages", new { key = "old", value = "before the function" }));

        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/functions", new
        {
            name = "route", topic = "orders.in",
            code = """
                export default async (req, ctx) => {
                  const { messages } = await req.json();
                  for (const m of messages) {
                    if (m.value === 'poison' && !(await db.sql('select 1 as x')).rows) throw new Error('never');
                    await streams.publish('orders.out', { seen: m.value, from: m.partition }, { key: m.key });
                  }
                  return { handled: messages.length, trigger: ctx.trigger };
                };
                """,
        }));
        foreach (var k in new[] { "a", "b", "c" })
            await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/streams/topics/orders.in/messages", new { key = k, value = $"order {k}" }));

        var triggers = host.Services.GetRequiredService<Anchorbase.Api.Streams.TopicTriggers>();
        var handled = 0;
        // Passes until all three are handled; under load a pass can find nothing ready yet, so pause after an empty one.
        for (var i = 0; i < 40 && handled < 3; i++)
        {
            var n = await triggers.RunOnceAsync(CancellationToken.None);
            handled += n;
            if (n == 0) await Task.Delay(100);
        }

        Assert.Equal(3, handled);

        // Only messages from after it was set to run, each once, published onward as the function.
        var out_ = (await OkAsync(await p.Owner.GetAsync($"{api}/streams/topics/orders.out/messages")))["messages"]!.AsArray();
        Assert.Equal(["order a", "order b", "order c"], out_.Select(m => m!["value"]!["seen"]!.GetValue<string>()).Order());
        Assert.All(out_, m => Assert.Equal("Function route", m!["producer"]!["name"]!.GetValue<string>()));
        Assert.Equal(0, await triggers.RunOnceAsync(CancellationToken.None));
        var runs = (await OkAsync(await p.Owner.GetAsync($"{api}/functions/route/runs"))).AsArray();
        Assert.All(runs, r => Assert.Equal("topic", r!["trigger"]!.GetValue<string>()));
    }
    [Fact]
    public async Task Agents_use_streams_over_mcp_and_consume_carries_on()
    {
        var p = await host.CreateProjectAsync("Streams MCP");
        await CreateTopicAsync(p, "leads", 2);
        var agent = await host.CreateAgentAsync(p, new
        {
            name = "sdr bot", kind = "agent", grants = new[] { new { collection = "topic:leads", read = true, write = true, requireApproval = false } },
        });

        async Task<JsonNode> Tool(string name, object arguments)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name, arguments } }) };
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            var body = await (await agent.SendAsync(request)).Content.ReadAsStringAsync();
            var json = body.TrimStart().StartsWith('{') ? body : body.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..];
            var result = JsonNode.Parse(json)!["result"]!;
            Assert.False(result["isError"]?.GetValue<bool>() ?? false, result.ToJsonString());
            return JsonNode.Parse(result["content"]![0]!["text"]!.GetValue<string>())!;
        }

        var topics = (await Tool("list_topics", new { })).AsArray();
        Assert.Contains(topics, t => t!["name"]!.GetValue<string>() == "leads" && t["canPublish"]!.GetValue<bool>());

        for (var i = 0; i < 3; i++)
            Assert.Equal("published", (await Tool("publish_message", new { topic = "leads", key = $"lead-{i}", value = new { n = i }, reason = "found a lead" }))["status"]!.GetValue<string>());
        var first = await Tool("consume", new { group = "sdr", topics = new[] { "leads" } });
        Assert.Equal(3, first["messages"]!.AsArray().Count);
        Assert.Empty((await Tool("consume", new { group = "sdr", topics = new[] { "leads" } }))["messages"]!.AsArray());
        await Tool("publish_message", new { topic = "leads", key = "lead-9", value = new { n = 9 }, reason = "another" });
        var next = await Tool("consume", new { group = "sdr", topics = new[] { "leads" } });
        Assert.Equal(9, Assert.Single(next["messages"]!.AsArray())!["value"]!["n"]!.GetValue<int>());
        Assert.Equal(3, (await Tool("read_topic", new { topic = "leads", limit = 3 }))["messages"]!.AsArray().Count);
    }
}
