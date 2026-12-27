using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace Anchorbase.Tests;

/// <summary>A test host with small subscription limits, so they are quick to reach.</summary>
public sealed class SubscriptionHost : IDisposable
{
    public TestHost Host { get; } = new();

    public SubscriptionHost()
    {
        Host.Settings["Anchorbase:GraphQL:MaxConnectionsPerKey"] = "3";
        Host.Settings["Anchorbase:GraphQL:MaxSubscriptionsPerConnection"] = "3";
        Host.Settings["Anchorbase:GraphQL:InitSeconds"] = "2";
    }

    public void Dispose() => Host.Dispose();
}

/// <summary>GraphQL subscriptions over a real WebSocket on the test server (graphql-transport-ws).</summary>
public sealed class GraphSubscriptionTests(SubscriptionHost fixture) : IClassFixture<SubscriptionHost>
{
    private TestHost Host => fixture.Host;

    private async Task<TestHost.NewProject> BillingAsync()
    {
        var p = await Host.CreateProjectAsync("Live billing");
        async Task Table(object body) => (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", body)).EnsureSuccessStatusCode();
        await Table(new { name = "customers", fields = new object[] { new { name = "name", type = "string" }, new { name = "credit_limit", type = "number" } } });
        await Table(new
        {
            name = "invoices",
            fields = new object[]
            {
                new { name = "customer_id", type = "string", references = "customers" },
                new { name = "amount", type = "number" },
                new { name = "lines", type = "integer" },
                new { name = "status", type = "string", values = new[] { "open", "paid" } },
                new { name = "notes", type = "string" },
            },
        });
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/customers/records", new { id = "c1", data = new { name = "Harbour Supplies", credit_limit = 5000 } })).EnsureSuccessStatusCode();
        return p;
    }

    private static string Rows(TestHost.NewProject p) => $"/v1/projects/{p.Id}/collections/invoices/records";

    [Fact]
    public async Task Inserts_updates_and_deletes_arrive_as_they_happen()
    {
        var p = await BillingAsync();
        await using var ws = await Socket.ConnectAsync(Host, "/graphql/v1");
        await ws.InitAsync(new JsonObject { ["Authorization"] = $"Bearer {p.OwnerKey}" });
        await ws.SubscribeAsync("all", "subscription { invoicesChanges { operation id seq record { id amount status _version customer { name } } } }");
        await ws.SubscribeAsync("updates", "subscription($ops: [ChangeOperation!]) { invoicesChanges(operations: $ops) { operation id } }", new JsonObject { ["ops"] = new JsonArray("UPDATE") });

        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "i1", data = new { customer_id = "c1", amount = 120.5m, lines = 3, status = "open" } })).EnsureSuccessStatusCode();
        var inserted = (await ws.NextAsync("all"))["invoicesChanges"]!;
        Assert.Equal("INSERT", inserted["operation"]!.GetValue<string>());
        Assert.Equal(120.5m, inserted["record"]!["amount"]!.GetValue<decimal>());
        Assert.Equal(1, inserted["record"]!["_version"]!.GetValue<long>());
        Assert.Equal("Harbour Supplies", inserted["record"]!["customer"]!["name"]!.GetValue<string>());

        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/i1", new { data = new { status = "paid" } })).EnsureSuccessStatusCode();
        var updated = (await ws.NextAsync("all"))["invoicesChanges"]!;
        Assert.Equal("UPDATE", updated["operation"]!.GetValue<string>());
        Assert.Equal("paid", updated["record"]!["status"]!.GetValue<string>());
        Assert.Equal(2, updated["record"]!["_version"]!.GetValue<long>());
        Assert.Equal("UPDATE", (await ws.NextAsync("updates"))["invoicesChanges"]!["operation"]!.GetValue<string>());

        (await p.Owner.DeleteAsync($"{Rows(p)}/i1")).EnsureSuccessStatusCode();
        var deleted = (await ws.NextAsync("all"))["invoicesChanges"]!;
        Assert.Equal("DELETE", deleted["operation"]!.GetValue<string>());
        Assert.Equal("i1", deleted["id"]!.GetValue<string>());
        Assert.Equal(120.5m, deleted["record"]!["amount"]!.GetValue<decimal>()); // The row as it was.

        // Completed: nothing more for it. Queries work over the socket too.
        await ws.SendAsync(new JsonObject { ["type"] = "complete", ["id"] = "all" });
        await ws.SubscribeAsync("count", "{ invoicesCollection { totalCount } }", wait: false);
        Assert.Equal(0, (await ws.NextAsync("count"))["invoicesCollection"]!["totalCount"]!.GetValue<int>());
        Assert.Equal("complete", (await ws.ReceiveAsync())!["type"]!.GetValue<string>());
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "i2", data = new { amount = 5m } })).EnsureSuccessStatusCode();
        await ws.ExpectNothingAsync(TimeSpan.FromMilliseconds(700));

        // Over plain HTTP, a subscription says where to go.
        var http = await (await p.Owner.PostAsJsonAsync("/graphql/v1", new { query = "subscription { invoicesChanges { id } }" })).Json();
        Assert.Contains("WebSocket", http["errors"]![0]!["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Changes_pass_the_same_checks_as_a_read()
    {
        var p = await BillingAsync();
        var key = await AgentKeyAsync(p, new
        {
            name = "watcher", kind = "agent",
            grants = new object[]
            {
                new { collection = "invoices", read = true, fields = new[] { "customer_id", "amount", "status", "lines" }, masked = new[] { "lines" }, rows = "status=eq.open" },
                new { collection = "customers", read = true },
            },
        });

        await using var ws = await Socket.ConnectAsync(Host, "/graphql/v1", key); // The key in the header this time.
        await ws.InitAsync(null);

        // notes is hidden from this key, so it cannot be asked for; filtering on a masked field is refused too.
        await ws.SubscribeAsync("hidden", "subscription { invoicesChanges { record { id notes } } }", wait: false);
        Assert.Equal("error", (await ws.ReceiveAsync())!["type"]!.GetValue<string>());
        await ws.SubscribeAsync("masked", "subscription { invoicesChanges(filter: { lines: { gt: 1 } }) { id } }", wait: false);
        var masked = (await ws.ReceiveAsync())!;
        Assert.Equal("error", masked["type"]!.GetValue<string>());
        Assert.Contains("lines", masked["payload"]![0]!["message"]!.GetValue<string>());

        await ws.SubscribeAsync("big", "subscription { invoicesChanges(filter: { amount: { gt: 100 } }) { operation id record { id amount status lines } } }");
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "small", data = new { amount = 50m, status = "open", notes = "x" } })).EnsureSuccessStatusCode();     // Its own filter.
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "paid", data = new { amount = 500m, status = "paid", notes = "x" } })).EnsureSuccessStatusCode();     // The key's row filter.
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "big", data = new { amount = 300m, lines = 4, status = "open", notes = "secret" } })).EnsureSuccessStatusCode();
        var message = await ws.NextMessageAsync("big");
        var change = message["payload"]!["data"]!["invoicesChanges"]!;
        Assert.Equal("big", change["id"]!.GetValue<string>()); // Changes come in order: the two before were never sent.
        Assert.Equal("•••", change["record"]!["lines"]!.GetValue<string>());
        Assert.DoesNotContain("secret", message.ToJsonString());

        // A row moving out of the key's filter is not sent either.
        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/big", new { data = new { status = "paid" } })).EnsureSuccessStatusCode();
        await ws.ExpectNothingAsync(TimeSpan.FromMilliseconds(700));

        // What the agent was sent is in the access log, like its other reads.
        var log = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/access-log")).Json()).AsArray();
        Assert.Contains(log, e => e!["actorName"]!.GetValue<string>() == "watcher" && e["action"]!.GetValue<string>() == "subscription"
                                  && e["via"]!.GetValue<string>() == "graphql" && e["sampleIds"]!.GetValue<string>() == "big");
    }

    [Fact]
    public async Task Bad_keys_are_refused_and_limits_hold()
    {
        var p = await BillingAsync();

        // A key in the header is checked before the socket opens.
        await Assert.ThrowsAnyAsync<Exception>(() => Socket.ConnectAsync(Host, "/graphql/v1", "ab_not-a-real-key"));

        // A key in connection_init is checked then: the socket closes as forbidden.
        await using (var bad = await Socket.ConnectAsync(Host, "/graphql/v1"))
        {
            await bad.SendAsync(new JsonObject { ["type"] = "connection_init", ["payload"] = new JsonObject { ["apikey"] = "ab_not-a-real-key" } });
            Assert.Null(await bad.ReceiveAsync());
            Assert.Equal(4403, (int)bad.CloseStatus!);
        }

        // Subscribing before connection_init, or never sending it, closes the socket.
        await using (var early = await Socket.ConnectAsync(Host, "/graphql/v1"))
        {
            await early.SubscribeAsync("x", "subscription { invoicesChanges { id } }", wait: false);
            Assert.Null(await early.ReceiveAsync());
            Assert.Equal(4401, (int)early.CloseStatus!);
        }

        await using (var silent = await Socket.ConnectAsync(Host, "/graphql/v1"))
        {
            Assert.Null(await silent.ReceiveAsync(TimeSpan.FromSeconds(10)));
            Assert.Equal(4408, (int)silent.CloseStatus!);
        }

        // At most three subscriptions on a connection here.
        var key = await AgentKeyAsync(p, new { name = "busy", kind = "agent", grants = new[] { new { collection = "invoices", read = true } } });
        var open = new List<Socket>();
        try
        {
            var first = await Socket.ConnectAsync(Host, "/graphql/v1");
            open.Add(first);
            await first.InitAsync(new JsonObject { ["Authorization"] = $"Bearer {key}" });
            for (var i = 0; i < 3; i++) await first.SubscribeAsync($"s{i}", "subscription { invoicesChanges { id } }");
            await first.SubscribeAsync("s3", "subscription { invoicesChanges { id } }", wait: false);
            var refused = (await first.ReceiveAsync())!;
            Assert.Equal("error", refused["type"]!.GetValue<string>());
            Assert.Contains("at most 3", refused["payload"]![0]!["message"]!.GetValue<string>());
            await first.SubscribeAsync("s0", "subscription { invoicesChanges { id } }", wait: false);
            Assert.Null(await first.ReceiveAsync());
            Assert.Equal(4409, (int)first.CloseStatus!); // The same id twice.

            // At most three connections for one key here (the closed one no longer counts).
            for (var i = 0; i < 3; i++)
            {
                var s = await Socket.ConnectAsync(Host, "/graphql/v1", key);
                open.Add(s);
                await s.InitAsync(null);
            }

            await using var fourth = await Socket.ConnectAsync(Host, "/graphql/v1", key);
            await fourth.SendAsync(new JsonObject { ["type"] = "connection_init" });
            Assert.Null(await fourth.ReceiveAsync());
            Assert.Equal(4403, (int)fourth.CloseStatus!);
            Assert.Contains("connections", fourth.CloseDescription);

            // Another key is not held back by this one.
            await using var owner = await Socket.ConnectAsync(Host, "/graphql/v1", p.OwnerKey);
            await owner.InitAsync(null);
        }
        finally
        {
            foreach (var s in open) await s.DisposeAsync();
        }
    }

    private async Task<string> AgentKeyAsync(TestHost.NewProject p, object body)
    {
        var res = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys", body);
        res.EnsureSuccessStatusCode();
        return (await res.Json())["secret"]!.GetValue<string>();
    }

    /// <summary>A graphql-transport-ws client: messages are read in the background and taken in order.</summary>
    private sealed class Socket : IAsyncDisposable
    {
        private readonly WebSocket _socket;
        private readonly Channel<JsonObject?> _inbox = Channel.CreateUnbounded<JsonObject?>();
        private readonly Task _reading;

        private Socket(WebSocket socket)
        {
            _socket = socket;
            _reading = Task.Run(ReadAsync);
        }

        public WebSocketCloseStatus? CloseStatus => _socket.CloseStatus;
        public string? CloseDescription => _socket.CloseStatusDescription;

        public static async Task<Socket> ConnectAsync(TestHost host, string path, string? key = null)
        {
            host.CreateClient().Dispose(); // Starts the server.
            var client = host.Server.CreateWebSocketClient();
            client.SubProtocols.Add("graphql-transport-ws");
            if (key is not null) client.ConfigureRequest = r => r.Headers.Authorization = $"Bearer {key}";
            var uri = new UriBuilder(host.Server.BaseAddress) { Scheme = "ws", Path = path }.Uri;
            return new Socket(await client.ConnectAsync(uri, CancellationToken.None));
        }

        private async Task ReadAsync()
        {
            var buffer = new byte[64 * 1024];
            try
            {
                while (true)
                {
                    using var message = new MemoryStream();
                    WebSocketReceiveResult part;
                    do
                    {
                        part = await _socket.ReceiveAsync(buffer, CancellationToken.None);
                        if (part.MessageType == WebSocketMessageType.Close) return;
                        message.Write(buffer, 0, part.Count);
                    } while (!part.EndOfMessage);
                    await _inbox.Writer.WriteAsync(JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray())) as JsonObject);
                }
            }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException or OperationCanceledException) { }
            finally
            {
                _inbox.Writer.TryComplete();
            }
        }

        public Task SendAsync(JsonObject message) =>
            _socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

        /// <summary>The next message, or null once the socket has closed.</summary>
        public async Task<JsonObject?> ReceiveAsync(TimeSpan? timeout = null)
        {
            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(10));
            try
            {
                while (await _inbox.Reader.WaitToReadAsync(cts.Token))
                {
                    if (_inbox.Reader.TryRead(out var m) && m?["type"]?.GetValue<string>() != "pong") return m;
                }

                return null;
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("No message arrived in time.");
            }
        }

        public async Task InitAsync(JsonObject? payload)
        {
            var init = new JsonObject { ["type"] = "connection_init" };
            if (payload is not null) init["payload"] = payload;
            await SendAsync(init);
            var ack = await ReceiveAsync();
            Assert.True(ack?["type"]?.GetValue<string>() == "connection_ack", ack?.ToJsonString() ?? $"closed: {CloseStatus} {CloseDescription}");
        }

        /// <summary>Subscribes; with wait, a ping's pong comes back only once the subscription is in place.</summary>
        public async Task SubscribeAsync(string id, string query, JsonObject? variables = null, bool wait = true)
        {
            var payload = new JsonObject { ["query"] = query };
            if (variables is not null) payload["variables"] = variables;
            await SendAsync(new JsonObject { ["type"] = "subscribe", ["id"] = id, ["payload"] = payload });
            if (!wait) return;
            await SendAsync(new JsonObject { ["type"] = "ping" });
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var m = await _inbox.Reader.ReadAsync(cts.Token);
                if (m?["type"]?.GetValue<string>() == "pong") return;
                Assert.Fail($"Expected a pong after subscribing, got {m?.ToJsonString()}");
            }
        }

        public async Task<JsonObject> NextMessageAsync(string id)
        {
            var m = await ReceiveAsync();
            Assert.True(m is not null && m["type"]!.GetValue<string>() == "next" && m["id"]!.GetValue<string>() == id, m?.ToJsonString() ?? "closed");
            Assert.True(m!["payload"]!["errors"] is null, m.ToJsonString());
            return m;
        }

        public async Task<JsonNode> NextAsync(string id) => (await NextMessageAsync(id))["payload"]!["data"]!;

        public async Task ExpectNothingAsync(TimeSpan wait)
        {
            try
            {
                var m = await ReceiveAsync(wait);
                Assert.Fail($"Expected nothing, got {m?.ToJsonString()}");
            }
            catch (TimeoutException)
            {
            }
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_socket.State == WebSocketState.Open) await _socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
            }
            catch (Exception e) when (e is WebSocketException or ObjectDisposedException) { }

            await Task.WhenAny(_reading, Task.Delay(2000));
            _socket.Dispose();
        }
    }
}
