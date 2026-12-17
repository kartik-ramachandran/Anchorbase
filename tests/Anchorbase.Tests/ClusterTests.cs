using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Realtime;
using Anchorbase.Api.Webhooks;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Several servers in one region, sharing one PostgreSQL database.</summary>
public sealed class ClusterTests
{
    private static readonly object Notes = new
    {
        name = "notes",
        fields = new object[] { new { name = "title", type = "string", required = true } },
    };

    private static async Task<(TestHost A, TestHost B)> TwoServersAsync()
    {
        var a = new TestHost();
        var b = new TestHost { SharedWith = a };
        _ = a.Server;
        _ = b.Server;
        await a.Services.GetRequiredService<ClusterBus>().Ready.WaitAsync(TimeSpan.FromSeconds(10));
        await b.Services.GetRequiredService<ClusterBus>().Ready.WaitAsync(TimeSpan.FromSeconds(10));
        return (a, b);
    }

    [Fact]
    public async Task A_change_on_one_server_wakes_streams_on_another_at_once()
    {
        if (!TestHost.OnPostgres) return; // One SQLite file means one server.
        var (a, b) = await TwoServersAsync();
        using (a)
        using (b)
        {
            var p = await a.CreateProjectAsync();
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", Notes)).EnsureSuccessStatusCode();
            var onB = b.As(p.OwnerKey);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await using var stream = await TestSse.OpenAsync(onB, $"/v1/projects/{p.Id}/realtime?channels=lobby", cts.Token);
            Assert.Equal("ready", (await stream.NextAsync(cts.Token)).Event);
            await stream.NextAsync(cts.Token, e => e.Event == "presence");

            // Written on A; B's stream hears about it long before its 15-second heartbeat.
            var started = DateTime.UtcNow;
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/records", new { id = "n1", data = new { title = "Hi" } })).EnsureSuccessStatusCode();
            var change = await stream.NextAsync(cts.Token, e => e.Event == "change");
            Assert.Equal("n1", change.Data["id"]!.GetValue<string>());
            Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "The change should arrive through the bus, not the heartbeat.");

            // A broadcast sent to A reaches the listener on B.
            var sent = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/realtime/broadcast",
                new { channel = "lobby", @event = "wave", payload = new { from = "a" } })).Json();
            Assert.Equal(0, sent["delivered"]!.GetValue<int>()); // Nobody is listening on A itself.
            var broadcast = await stream.NextAsync(cts.Token, e => e.Event == "broadcast");
            Assert.Equal("wave", broadcast.Data["event"]!.GetValue<string>());

            // Presence: asked on A, the member connected to B is there.
            var members = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/realtime/presence?channel=lobby")).Json()).AsArray();
            Assert.Single(members);

            // Too big for NOTIFY: refused rather than silently lost on other servers.
            var big = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/realtime/broadcast",
                new { channel = "lobby", @event = "big", payload = new { text = new string('x', 8000) } });
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, big.StatusCode);
        }
    }

    [Fact]
    public async Task Each_webhook_is_delivered_once_however_many_servers_run()
    {
        if (!TestHost.OnPostgres) return;
        var received = new List<string>();
        var receiver = new Receiver(received);
        var a = new TestHost
        {
            ExtraServices = s => s.AddHttpClient(WebhookDispatcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => receiver),
        };
        var b = new TestHost
        {
            SharedWith = a,
            ExtraServices = s => s.AddHttpClient(WebhookDispatcher.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => receiver),
        };
        using (a)
        using (b)
        {
            _ = b.Server;
            var p = await a.CreateProjectAsync();
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", Notes)).EnsureSuccessStatusCode();
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/webhooks", new { url = "http://receiver.test/hook" })).EnsureSuccessStatusCode();

            for (var i = 0; i < 20; i++)
                (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/notes/records", new { id = $"n{i}", data = new { title = $"T{i}" } })).EnsureSuccessStatusCode();

            // Both servers' dispatchers race for the same webhook.
            var dispatchers = new[] { a, b }.Select(h => h.Services.GetRequiredService<WebhookDispatcher>()).ToList();
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                await Task.WhenAll(dispatchers.Select(d => d.RunOnceAsync(CancellationToken.None)));
                lock (received) if (received.Count >= 20) break;
                await Task.Delay(100);
            }

            await Task.Delay(500);
            lock (received)
            {
                Assert.Equal(20, received.Count);
                Assert.Equal(20, received.Distinct().Count());
                Assert.Equal(Enumerable.Range(0, 20).Select(i => $"n{i}"), received);
            }
        }
    }

    private sealed class Receiver(List<string> received) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
            lock (received)
            {
                foreach (var e in body["events"]!.AsArray())
                    if (e!["type"]!.GetValue<string>() == "record.created") received.Add(e["id"]!.GetValue<string>());
            }

            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }
}

internal static class TestSse
{
    public sealed class Stream(HttpResponseMessage response, StreamReader reader) : IAsyncDisposable
    {
        public async Task<(string Event, JsonNode Data)> NextAsync(CancellationToken ct, Func<(string Event, JsonNode Data), bool>? match = null)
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
                var e = (name, JsonNode.Parse(data.ToString())!);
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

    public static async Task<Stream> OpenAsync(HttpClient client, string url, CancellationToken ct)
    {
        var res = await client.SendAsync(new HttpRequestMessage(HttpMethod.Get, url), HttpCompletionOption.ResponseHeadersRead, ct);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return new Stream(res, new StreamReader(await res.Content.ReadAsStreamAsync(ct)));
    }
}
