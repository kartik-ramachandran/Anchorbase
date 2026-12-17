using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>A host with the Kafka listener on, on a free port of this machine.</summary>
public sealed class KafkaHost : IDisposable
{
    public TestHost Host { get; } = new();

    public KafkaHost()
    {
        Host.Settings["Anchorbase:Streams:Kafka:Enabled"] = "true";
        Host.Settings["Anchorbase:Streams:Kafka:Port"] = "0";
        Host.Settings["Anchorbase:Streams:Kafka:ListenAddress"] = "127.0.0.1";
        Host.Settings["Anchorbase:Streams:Kafka:AdvertisedHost"] = "127.0.0.1";
        Host.Settings["Anchorbase:Streams:Kafka:InitialRebalanceDelayMs"] = "0";
    }

    public async Task<string> BootstrapAsync()
    {
        _ = Host.Server; // Starts the host, and with it the listener.
        var port = await Host.Services.GetRequiredService<Anchorbase.Api.Kafka.KafkaServer>().Bound.WaitAsync(TimeSpan.FromSeconds(20));
        return $"127.0.0.1:{port}";
    }

    public void Dispose() => Host.Dispose();
}

/// <summary>
/// Real Kafka clients (Confluent's, built on librdkafka) against Anchorbase's Kafka listener: producing, consuming in a
/// group, committing, and the same grants and approvals as the rest of Anchorbase.
/// </summary>
public sealed class KafkaTests(KafkaHost kafka) : IClassFixture<KafkaHost>
{
    private TestHost Host => kafka.Host;

    private static ClientConfig Config(string bootstrap, string project, string key) => new()
    {
        BootstrapServers = bootstrap, SecurityProtocol = SecurityProtocol.SaslPlaintext, SaslMechanism = SaslMechanism.Plain,
        SaslUsername = project, SaslPassword = key, SocketTimeoutMs = 10000,
    };

    private static IProducer<string, string> Producer(string bootstrap, string project, string key) =>
        new ProducerBuilder<string, string>(new ProducerConfig(Config(bootstrap, project, key))
        {
            Partitioner = Partitioner.Murmur2Random, LingerMs = 5, MessageTimeoutMs = 15000,
        }).Build();

    private static IConsumer<string, string> Consumer(string bootstrap, string project, string key, string group) =>
        new ConsumerBuilder<string, string>(new ConsumerConfig(Config(bootstrap, project, key))
        {
            GroupId = group, AutoOffsetReset = AutoOffsetReset.Earliest, EnableAutoCommit = false, SessionTimeoutMs = 10000,
            HeartbeatIntervalMs = 500, FetchWaitMaxMs = 100, ClientId = $"test-{group}",
        }).Build();

    private static List<ConsumeResult<string, string>> Drain(IConsumer<string, string> consumer, int want, TimeSpan within)
    {
        var got = new List<ConsumeResult<string, string>>();
        var until = DateTime.UtcNow + within;
        while (got.Count < want && DateTime.UtcNow < until)
        {
            var r = consumer.Consume(TimeSpan.FromMilliseconds(250));
            if (r is not null && !r.IsPartitionEOF) got.Add(r);
        }

        return got;
    }

    private static async Task<JsonNode> OkAsync(HttpResponseMessage res)
    {
        Assert.True(res.IsSuccessStatusCode, $"{(int)res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return await res.Json();
    }

    [Fact]
    public async Task A_kafka_producer_and_the_http_api_agree_and_a_kafka_group_consumes_both()
    {
        var bootstrap = await kafka.BootstrapAsync();
        var p = await Host.CreateProjectAsync("Kafka round trip");
        var api = $"/v1/projects/{p.Id}/streams";
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics", new { name = "orders.events", partitions = 3 }));

        // A Kafka producer: keys land where the HTTP API would put them (both use murmur2).
        using (var producer = Producer(bootstrap, p.Id, p.OwnerKey))
        {
            for (var i = 0; i < 30; i++)
            {
                var r = await producer.ProduceAsync("orders.events", new Message<string, string>
                {
                    Key = $"order-{i % 5}", Value = $$"""{"n":{{i}}}""", Headers = [new Header("source", "kafka"u8.ToArray())],
                });
                Assert.Equal(PersistenceStatus.Persisted, r.Status);
                Assert.Equal((Anchorbase.Api.Streams.StreamLog.Murmur2(Encoding.UTF8.GetBytes($"order-{i % 5}")) & 0x7fffffff) % 3, r.Partition.Value);
            }
        }

        // Read over HTTP: the JSON a Kafka client sent reads as JSON, with its headers, published by the key's owner.
        var read = await OkAsync(await p.Owner.GetAsync($"{api}/topics/orders.events/messages?limit=100"));
        var messages = read["messages"]!.AsArray();
        Assert.Equal(30, messages.Count);
        Assert.All(messages, m => Assert.Equal("json", m!["format"]!.GetValue<string>()));
        Assert.Equal("kafka", messages[0]!["headers"]!["source"]!.GetValue<string>());

        // And the other way: published over HTTP, consumed by a Kafka group of two.
        for (var i = 30; i < 40; i++)
            await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics/orders.events/messages", new { key = $"order-{i % 5}", value = new { n = i } }));

        using var a = Consumer(bootstrap, p.Id, p.OwnerKey, "billing");
        using var b = Consumer(bootstrap, p.Id, p.OwnerKey, "billing");
        a.Subscribe("orders.events");
        b.Subscribe("orders.events");
        // At least once, as with Kafka: a commit made while the group rebalances is refused, and what it covered comes again.
        var seen = new List<ConsumeResult<string, string>>();
        var values = new HashSet<int>();
        var until = DateTime.UtcNow.AddSeconds(45);
        while ((values.Count < 40 || a.Assignment.Count + b.Assignment.Count < 3) && DateTime.UtcNow < until)
        {
            foreach (var c in new[] { a, b })
            {
                var r = c.Consume(TimeSpan.FromMilliseconds(100));
                if (r is null || r.IsPartitionEOF) continue;
                if (values.Add(JsonNode.Parse(r.Message.Value)!["n"]!.GetValue<int>())) seen.Add(r);
                try { c.Commit(r); }
                catch (KafkaException e) when (e.Error.Code is ErrorCode.RebalanceInProgress or ErrorCode.IllegalGeneration or ErrorCode.UnknownMemberId) { }
            }
        }

        Assert.Equal(Enumerable.Range(0, 40), values.Order());
        foreach (var byKey in seen.GroupBy(r => r.Message.Key))
            Assert.Equal(byKey.Select(r => r.Offset.Value).Order(), byKey.Select(r => r.Offset.Value)); // In order, per key.

        // The two members share the three partitions; the group and its commits show over HTTP, with nothing left.
        Assert.Equal(3, a.Assignment.Count + b.Assignment.Count);
        Assert.NotEmpty(a.Assignment);
        Assert.NotEmpty(b.Assignment);
        JsonNode group = new JsonObject();
        for (var i = 0; i < 40; i++)
        {
            foreach (var c in new[] { a, b })
            {
                c.Consume(TimeSpan.FromMilliseconds(50));
                try { c.Commit(); } catch (KafkaException) { }
            }

            group = await OkAsync(await p.Owner.GetAsync($"{api}/groups/billing"));
            if (group["lag"]!.GetValue<long>() == 0) break;
        }

        Assert.Equal("kafka", group["kind"]!.GetValue<string>());
        Assert.Equal(0, group["lag"]!.GetValue<long>());
        a.Close();
        b.Close();
    }

    [Fact]
    public async Task Kafka_clients_get_their_keys_grants_and_approval_holds_their_messages()
    {
        var bootstrap = await kafka.BootstrapAsync();
        var p = await Host.CreateProjectAsync("Kafka grants");
        var api = $"/v1/projects/{p.Id}/streams";
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics", new { name = "payments", partitions = 1 }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/topics", new { name = "secret", partitions = 1 }));
        var res = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys", new
        {
            name = "payments bot", kind = "agent", grants = new[] { new { collection = "topic:payments", read = true, write = true, requireApproval = true } },
        });
        var agentKey = (await OkAsync(res))["secret"]!.GetValue<string>();

        // Its message is taken but held: nothing on the topic until a person approves.
        using (var producer = Producer(bootstrap, p.Id, agentKey))
        {
            var r = await producer.ProduceAsync("payments", new Message<string, string> { Key = "inv-1", Value = """{"pay":50}""" });
            Assert.Equal(PersistenceStatus.Persisted, r.Status);

        }

        // A topic it has no grant on does not exist for it: the client waits for it to appear, then gives up.
        using (var hopeful = new ProducerBuilder<string, string>(new ProducerConfig(Config(bootstrap, p.Id, agentKey)) { MessageTimeoutMs = 3000 }).Build())
        {
            var refused = await Assert.ThrowsAsync<ProduceException<string, string>>(() =>
                hopeful.ProduceAsync("secret", new Message<string, string> { Key = "x", Value = "y" }));
            Assert.Contains(refused.Error.Code, new[] { ErrorCode.UnknownTopicOrPart, ErrorCode.Local_UnknownTopic, ErrorCode.Local_MsgTimedOut });
        }

        Assert.Empty((await OkAsync(await p.Owner.GetAsync($"{api}/topics/secret/messages")))["messages"]!.AsArray());

        var pending = (await OkAsync(await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending"))).AsArray();
        var proposal = Assert.Single(pending, x => x!["operation"]!.GetValue<string>() == "publish")!;
        Assert.Empty((await OkAsync(await p.Owner.GetAsync($"{api}/topics/payments/messages")))["messages"]!.AsArray());
        await OkAsync(await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposal["id"]!.GetValue<string>()}/approve", new { }));

        using var consumer = Consumer(bootstrap, p.Id, agentKey, "payer");
        consumer.Subscribe("payments");
        var got = Drain(consumer, 1, TimeSpan.FromSeconds(30));
        var m = Assert.Single(got);
        Assert.Equal("""{"pay":50}""", m.Message.Value);
        Assert.Contains(m.Message.Headers, h => h.Key == "anchorbase-approved-by");
        consumer.Close();

        // A wrong key is not let in.
        using var stranger = new AdminClientBuilder(Config(bootstrap, p.Id, "ab_not-a-real-key")).Build();
        Assert.ThrowsAny<KafkaException>(() => stranger.GetMetadata(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task Topics_can_be_made_with_kafka_admin_tools_and_tables_consumed_as_change_streams()
    {
        var bootstrap = await kafka.BootstrapAsync();
        var p = await Host.CreateProjectAsync("Kafka admin");
        using var admin = new AdminClientBuilder(Config(bootstrap, p.Id, p.OwnerKey)).Build();
        await admin.CreateTopicsAsync([new TopicSpecification { Name = "clicks", NumPartitions = 4, ReplicationFactor = 1, Configs = new() { ["retention.ms"] = "86400000" } }]);
        var topic = await OkAsync(await p.Owner.GetAsync($"/v1/projects/{p.Id}/streams/topics/clicks"));
        Assert.Equal(4, topic["partitions"]!.GetValue<int>());
        Assert.Equal(24, topic["retentionHours"]!.GetValue<int>());
        var metadata = admin.GetMetadata(TimeSpan.FromSeconds(10));
        Assert.Contains(metadata.Topics, t => t.Topic == "clicks" && t.Partitions.Count == 4);

        // A table's changes, consumed by a Kafka client.
        var api = $"/v1/projects/{p.Id}";
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections", new { name = "orders", fields = new object[] { new { name = "status", type = "string" } } }));
        await OkAsync(await p.Owner.PostAsJsonAsync($"{api}/collections/orders/records", new { id = "o1", data = new { status = "open" } }));
        await OkAsync(await p.Owner.PatchAsJsonAsync($"{api}/collections/orders/records/o1", new { data = new { status = "paid" } }));
        using var consumer = Consumer(bootstrap, p.Id, p.OwnerKey, "orders-mirror");
        consumer.Subscribe("table.orders");
        var changes = Drain(consumer, 2, TimeSpan.FromSeconds(30));
        Assert.Equal(["create", "update"], changes.Select(c => JsonNode.Parse(c.Message.Value)!["op"]!.GetValue<string>()));
        Assert.All(changes, c => Assert.Equal("o1", c.Message.Key));
        consumer.Close();
    }
}

/// <summary>Several Anchorbase servers sharing one database make one Kafka cluster.</summary>
public sealed class KafkaClusterTests
{
    [Fact]
    public async Task Two_servers_are_two_brokers_sharing_partitions_and_groups()
    {
        if (!TestHost.OnPostgres) return; // One SQLite file means one server.
        var a = new TestHost();
        var b = new TestHost { SharedWith = a };
        foreach (var (host, id) in new[] { (a, 0), (b, 1) })
        {
            host.Settings["Anchorbase:Streams:Kafka:Enabled"] = "true";
            host.Settings["Anchorbase:Streams:Kafka:Port"] = "0";
            host.Settings["Anchorbase:Streams:Kafka:ListenAddress"] = "127.0.0.1";
            host.Settings["Anchorbase:Streams:Kafka:AdvertisedHost"] = "127.0.0.1";
            host.Settings["Anchorbase:Streams:Kafka:InitialRebalanceDelayMs"] = "0";
            host.Settings["Anchorbase:Streams:Kafka:NodeId"] = id.ToString();
        }

        using (a)
        using (b)
        {
            _ = a.Server;
            _ = b.Server;
            var portA = await a.Services.GetRequiredService<Anchorbase.Api.Kafka.KafkaServer>().Bound.WaitAsync(TimeSpan.FromSeconds(20));
            await b.Services.GetRequiredService<Anchorbase.Api.Kafka.KafkaServer>().Bound.WaitAsync(TimeSpan.FromSeconds(20));
            foreach (var h in new[] { a, b }) await h.Services.GetRequiredService<Anchorbase.Api.Kafka.KafkaNodes>().HeartbeatAsync(CancellationToken.None);

            var p = await a.CreateProjectAsync("Kafka cluster");
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/streams/topics", new { name = "events", partitions = 6 })).EnsureSuccessStatusCode();
            var config = new ClientConfig
            {
                BootstrapServers = $"127.0.0.1:{portA}", SecurityProtocol = SecurityProtocol.SaslPlaintext, SaslMechanism = SaslMechanism.Plain,
                SaslUsername = p.Id, SaslPassword = p.OwnerKey,
            };

            // Asked through one server, the cluster is both, and each leads some partitions.
            using (var admin = new AdminClientBuilder(config).Build())
            {
                var meta = admin.GetMetadata("events", TimeSpan.FromSeconds(10));
                Assert.Equal(2, meta.Brokers.Count);
                Assert.Equal(2, meta.Topics.Single().Partitions.Select(x => x.Leader).Distinct().Count());
            }

            using (var producer = new ProducerBuilder<string, string>(new ProducerConfig(config) { MessageTimeoutMs = 15000 }).Build())
                for (var i = 0; i < 60; i++)
                    Assert.Equal(PersistenceStatus.Persisted, (await producer.ProduceAsync("events", new Message<string, string> { Key = $"k{i}", Value = i.ToString() })).Status);

            // A group, coordinated by one of the two, reads everything through both.
            using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig(config)
            {
                GroupId = "readers", AutoOffsetReset = AutoOffsetReset.Earliest, FetchWaitMaxMs = 100, SessionTimeoutMs = 10000,
            }).Build();
            consumer.Subscribe("events");
            var values = new HashSet<string>();
            var until = DateTime.UtcNow.AddSeconds(40);
            while (values.Count < 60 && DateTime.UtcNow < until)
                if (consumer.Consume(TimeSpan.FromMilliseconds(200)) is { IsPartitionEOF: false } r) values.Add(r.Message.Value);
            Assert.Equal(60, values.Count);
            consumer.Close();

            var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/streams/topics/events/verify")).Json();
            Assert.True(verify["valid"]!.GetValue<bool>());
        }
    }
}
