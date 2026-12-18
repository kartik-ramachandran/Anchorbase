using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Realtime;

/// <summary>
/// Wakes anyone waiting on a project when it changes. Each wait takes the current signal before reading,
/// so a change that lands between a read and the wait is never missed.
/// </summary>
public sealed class ChangeNotifier
{
    private readonly ConcurrentDictionary<string, TaskCompletionSource> _signals = new();

    // When each project last changed (here, or on another server, through the cluster bus), for background work that
    // need not visit projects nothing has happened to.
    private readonly ConcurrentDictionary<string, long> _lastChange = new(StringComparer.Ordinal);
    private long _everythingAt;

    /// <summary>
    /// The projects changed since a time, or null when any may have (the link to other servers was lost meanwhile, so
    /// changes there may have been missed).
    /// </summary>
    public IReadOnlyList<string>? ChangedSince(DateTime since)
    {
        var ticks = since.Ticks;
        if (Interlocked.Read(ref _everythingAt) >= ticks) return null;
        return _lastChange.Where(kv => kv.Value >= ticks).Select(kv => kv.Key).ToList();
    }

    public Task Signal(string projectId) =>
        _signals.GetOrAdd(projectId, _ => new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;

    /// <summary>Fires when any project changes.</summary>
    public Task AnySignal() => Signal(Any);

    private const string Any = "*";

    /// <summary>
    /// Wakes those waiting on this key. <paramref name="wakeAny"/>: also those waiting on any project change (webhooks,
    /// gold, embeddings), which a new stream message is not.
    /// </summary>
    public void Notify(string projectId, bool wakeAny = true)
    {
        if (wakeAny) _lastChange[projectId] = DateTime.UtcNow.Ticks;
        if (_signals.TryRemove(projectId, out var tcs)) tcs.TrySetResult();
        if (wakeAny && _signals.TryRemove(Any, out var any)) any.TrySetResult();
    }

    /// <summary>Wakes every waiter: after a lost connection to other servers, any project may have changed.</summary>
    public void NotifyAll()
    {
        Interlocked.Exchange(ref _everythingAt, DateTime.UtcNow.Ticks);
        foreach (var key in _signals.Keys.ToList())
        {
            if (_signals.TryRemove(key, out var tcs)) tcs.TrySetResult();
        }
    }
}

public sealed record RealtimeEvent(string Name, string Data, string? Id = null);

/// <summary>
/// Broadcast and presence. Each server holds its own connections; on PostgreSQL the <see cref="ClusterBus"/> carries
/// broadcasts and presence changes to every other server sharing the database, and presence is kept in a table, so
/// a listener sees everyone on the channel whichever server they reached. On SQLite (one server) it is all in memory.
/// </summary>
public sealed class RealtimeHub
{
    private sealed record Subscriber(string Id, string ProjectId, HashSet<string> Channels, string Name, JsonElement? State,
        Channel<RealtimeEvent> Outbox);

    private readonly ConcurrentDictionary<string, Subscriber> _subscribers = new();
    private readonly ClusterBus _bus;
    private readonly IServiceScopeFactory _scopes;
    private readonly ILogger<RealtimeHub> _log;

    /// <summary>A presence row older than this belongs to a server that went away without saying so.</summary>
    public static readonly TimeSpan PresenceTimeout = TimeSpan.FromSeconds(45);

    /// <summary>NOTIFY payloads stop at 8000 bytes; broadcasts stay under that with room for the envelope.</summary>
    public const int MaxBroadcastBytes = 7000;

    public RealtimeHub(ClusterBus bus, IServiceScopeFactory scopes, ILogger<RealtimeHub> log)
    {
        _bus = bus;
        _scopes = scopes;
        _log = log;
        _bus.Received += OnRemote;
    }

    public sealed record Member(string ConnectionId, string Name, JsonElement? State);

    public async Task<(string Id, ChannelReader<RealtimeEvent> Reader)> JoinAsync(
        string projectId, IEnumerable<string> channels, string name, JsonElement? presence)
    {
        var sub = new Subscriber(Ids.New("conn"), projectId, [.. channels], name, presence,
            Channel.CreateBounded<RealtimeEvent>(new BoundedChannelOptions(256) { FullMode = BoundedChannelFullMode.DropOldest }));
        _subscribers[sub.Id] = sub;
        if (_bus.Enabled && sub.Channels.Count > 0)
        {
            await WithDbAsync(async db =>
            {
                var stale = Clock.Now() - PresenceTimeout * 2;
                await db.Presence.Where(r => r.HeartbeatAt < stale).ExecuteDeleteAsync();
                foreach (var channel in sub.Channels)
                {
                    db.Presence.Add(new Domain.PresenceRow
                    {
                        ConnectionId = sub.Id, Channel = channel, ProjectId = projectId, InstanceId = _bus.InstanceId,
                        Name = name, StateJson = presence?.GetRawText(), HeartbeatAt = Clock.Now(),
                    });
                }

                await db.SaveChangesAsync();
            });
        }

        foreach (var channel in sub.Channels) await AnnounceAsync(projectId, channel, "join", new Member(sub.Id, sub.Name, sub.State));
        return (sub.Id, sub.Outbox.Reader);
    }

    public async Task LeaveAsync(string connectionId)
    {
        if (!_subscribers.TryRemove(connectionId, out var sub)) return;
        sub.Outbox.Writer.TryComplete();
        if (_bus.Enabled && sub.Channels.Count > 0)
            await WithDbAsync(db => db.Presence.Where(r => r.ConnectionId == connectionId).ExecuteDeleteAsync());
        foreach (var channel in sub.Channels) await AnnounceAsync(sub.ProjectId, channel, "leave", new Member(sub.Id, sub.Name, sub.State));
    }

    /// <summary>Keeps this connection's presence alive for other servers.</summary>
    public Task HeartbeatAsync(string connectionId)
    {
        if (!_bus.Enabled) return Task.CompletedTask;
        var now = Clock.Now();
        return WithDbAsync(db => db.Presence.Where(r => r.ConnectionId == connectionId).ExecuteUpdateAsync(u => u.SetProperty(r => r.HeartbeatAt, now)));
    }

    public async Task<IReadOnlyList<Member>> MembersAsync(string projectId, string channel)
    {
        if (!_bus.Enabled)
        {
            return _subscribers.Values
                .Where(s => s.ProjectId == projectId && s.Channels.Contains(channel))
                .Select(s => new Member(s.Id, s.Name, s.State))
                .ToList();
        }

        IReadOnlyList<Member> members = [];
        await WithDbAsync(async db =>
        {
            var fresh = Clock.Now() - PresenceTimeout;
            members = (await db.Presence.AsNoTracking()
                    .Where(r => r.ProjectId == projectId && r.Channel == channel && r.HeartbeatAt > fresh)
                    .OrderBy(r => r.HeartbeatAt).ToListAsync())
                .Select(r => new Member(r.ConnectionId, r.Name, r.StateJson is null ? null : JsonSerializer.Deserialize<JsonElement>(r.StateJson)))
                .ToList();
        });
        return members;
    }

    /// <summary>
    /// Sends a message to everyone listening on a channel, on every server. Returns how many on this server received
    /// it; listeners on other servers get it through the bus.
    /// </summary>
    public async Task<int> BroadcastAsync(string projectId, string channel, string @event, JsonElement? payload, Actor from)
    {
        var data = JsonSerializer.Serialize(new { channel, @event, payload, from = from.Name, at = Clock.Format(Clock.Now()) }, Json.Web);
        if (System.Text.Encoding.UTF8.GetByteCount(data) > MaxBroadcastBytes)
            throw new ApiError(413, "too_large", $"A broadcast is at most {MaxBroadcastBytes / 1000} KB. Send a link or a row id for anything bigger.");
        var count = DeliverLocal(projectId, channel, new RealtimeEvent("broadcast", data));
        if (_bus.Enabled) await _bus.PublishAsync(new ClusterBus.Message("b", projectId, _bus.InstanceId, channel, data));
        return count;
    }

    private int DeliverLocal(string projectId, string channel, RealtimeEvent e)
    {
        var count = 0;
        foreach (var s in _subscribers.Values.Where(s => s.ProjectId == projectId && s.Channels.Contains(channel)))
        {
            if (s.Outbox.Writer.TryWrite(e)) count++;
        }

        return count;
    }

    private async Task AnnounceAsync(string projectId, string channel, string what, Member who)
    {
        await DeliverPresenceAsync(projectId, channel, what, who);
        if (_bus.Enabled)
            await _bus.PublishAsync(new ClusterBus.Message("p", projectId, _bus.InstanceId, channel, JsonSerializer.Serialize(new { what, member = who }, Json.Web)));
    }

    private async Task DeliverPresenceAsync(string projectId, string channel, string what, Member who)
    {
        var data = JsonSerializer.Serialize(new { channel, @event = what, member = who, members = await MembersAsync(projectId, channel) }, Json.Web);
        DeliverLocal(projectId, channel, new RealtimeEvent("presence", data));
    }

    private void OnRemote(ClusterBus.Message message)
    {
        if (message.Channel is null || message.Data is null) return;
        if (!_subscribers.Values.Any(s => s.ProjectId == message.Project && s.Channels.Contains(message.Channel))) return;
        switch (message.Kind)
        {
            case "b":
                DeliverLocal(message.Project, message.Channel, new RealtimeEvent("broadcast", message.Data));
                break;
            case "p":
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(message.Data);
                        var what = doc.RootElement.GetProperty("what").GetString() ?? "join";
                        var member = doc.RootElement.GetProperty("member").Deserialize<Member>(Json.Web)!;
                        await DeliverPresenceAsync(message.Project, message.Channel, what, member);
                    }
                    catch (Exception e)
                    {
                        _log.LogWarning(e, "Could not relay a presence change from another server");
                    }
                });
                break;
        }
    }

    private async Task WithDbAsync(Func<Data.AnchorDb, Task> act)
    {
        using var scope = _scopes.CreateScope();
        await act(scope.ServiceProvider.GetRequiredService<Data.AnchorDb>());
    }
}

/// <summary>
/// The realtime stream: one server-sent-events connection carrying record changes the key may read,
/// broadcast messages and presence for the channels it joined.
/// </summary>
public static class RealtimeStream
{
    public static async Task RunAsync(
        HttpContext http, Principal principal, string projectId, long since, IReadOnlyCollection<string>? collections,
        IReadOnlyCollection<string> channels, string? presence, IServiceProvider services)
    {
        var ct = http.RequestAborted;
        var notifier = services.GetRequiredService<ChangeNotifier>();
        var hub = services.GetRequiredService<RealtimeHub>();
        var sync = services.GetRequiredService<SyncService>();

        JsonElement? presenceState = null;
        if (!string.IsNullOrWhiteSpace(presence))
        {
            try { presenceState = JsonSerializer.Deserialize<JsonElement>(presence); }
            catch (JsonException) { throw new ApiError(422, "invalid", "presence must be JSON."); }
        }

        http.Response.Headers.ContentType = "text/event-stream";
        http.Response.Headers.CacheControl = "no-cache";
        http.Response.Headers["X-Accel-Buffering"] = "no";

        var (connectionId, inbox) = await hub.JoinAsync(projectId, channels, principal.Name, presenceState);
        try
        {
            var cursor = since;
            var lastBeat = DateTime.UtcNow;
            await WriteAsync(http, new RealtimeEvent("ready", JsonSerializer.Serialize(new { connectionId, cursor, channels }, Json.Web)), ct);

            while (!ct.IsCancellationRequested)
            {
                var changed = notifier.Signal(projectId);

                // Send everything up to the head, in pages.
                SyncService.PullResult page;
                do
                {
                    page = await sync.PullAsync(principal, projectId, cursor, collections, 200, ct);
                    foreach (var record in page.Changes)
                        await WriteAsync(http, new RealtimeEvent("change", JsonSerializer.Serialize(record, Json.Web), record.Seq.ToString()), ct);
                    if (page.Cursor != cursor && page.Changes.Count == 0)
                        await WriteAsync(http, new RealtimeEvent("cursor", JsonSerializer.Serialize(new { cursor = page.Cursor }, Json.Web)), ct);
                    cursor = page.Cursor;
                } while (page.HasMore && !ct.IsCancellationRequested);

                while (inbox.TryRead(out var message)) await WriteAsync(http, message, ct);

                var heartbeat = Task.Delay(TimeSpan.FromSeconds(15), ct);
                var finished = await Task.WhenAny(changed, inbox.WaitToReadAsync(ct).AsTask(), heartbeat);
                if (finished == heartbeat)
                {
                    await http.Response.WriteAsync(": ping\n\n", ct);
                    await http.Response.Body.FlushAsync(ct);
                }

                // Presence stays alive on other servers only while this connection says so, busy or idle.
                if (channels.Count > 0 && DateTime.UtcNow - lastBeat > TimeSpan.FromSeconds(15))
                {
                    await hub.HeartbeatAsync(connectionId);
                    lastBeat = DateTime.UtcNow;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The client went away.
        }
        finally
        {
            await hub.LeaveAsync(connectionId);
        }
    }

    private static async Task WriteAsync(HttpContext http, RealtimeEvent e, CancellationToken ct)
    {
        var text = (e.Id is null ? "" : $"id: {e.Id}\n") + $"event: {e.Name}\ndata: {e.Data}\n\n";
        await http.Response.WriteAsync(text, ct);
        await http.Response.Body.FlushAsync(ct);
    }
}
