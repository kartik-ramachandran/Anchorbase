using System.Collections.Concurrent;
using System.Threading.Channels;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Realtime;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Graph;

/// <summary>One row change for subscribers: what happened, and the row after it (before it, for a delete).</summary>
public sealed record FeedChange(string Table, string Operation, string Id, long Seq, RecordDto Record);

/// <summary>
/// Row changes for GraphQL subscriptions. Each project with someone subscribed has one reader: it waits for the
/// project's change signal (the one realtime streams use, which other servers raise through the cluster bus), reads the
/// new audit entries once, and hands them to every connection on the project. So the database is read once per change,
/// however many subscribe. Nothing here checks access: each connection does, for its caller, as it delivers.
/// </summary>
public sealed class GraphChangeFeed(ChangeNotifier notifier, IServiceScopeFactory scopes, ILogger<GraphChangeFeed> log)
{
    private const int Page = 500;
    private static readonly string[] Actions = ["record.created", "record.updated", "record.deleted"];

    private sealed class ProjectFeed(string projectId)
    {
        public readonly string ProjectId = projectId;
        public readonly List<Listener> Listeners = [];
        public readonly SemaphoreSlim Turn = new(1, 1);
        public readonly CancellationTokenSource Stop = new();

        /// <summary>Every change up to here has been handed out.</summary>
        public long Cursor;
    }

    /// <summary>One connection's share of a project's changes, in order, in batches.</summary>
    public sealed class Listener(GraphChangeFeed feed, string projectId) : IDisposable
    {
        private readonly Channel<IReadOnlyList<FeedChange>> _batches =
            Channel.CreateBounded<IReadOnlyList<FeedChange>>(new BoundedChannelOptions(64) { SingleReader = true });

        public string ProjectId { get; } = projectId;

        /// <summary>The project reader this listener joined, once it has.</summary>
        internal object? Feed;

        public ChannelReader<IReadOnlyList<FeedChange>> Reader => _batches.Reader;

        /// <summary>True once changes came faster than the connection took them, and some were dropped.</summary>
        public bool FellBehind { get; private set; }

        internal void Offer(IReadOnlyList<FeedChange> batch)
        {
            if (_batches.Writer.TryWrite(batch)) return;
            FellBehind = true;
            _batches.Writer.TryComplete();
        }

        public void Dispose() => feed.Leave(this);
    }

    private readonly ConcurrentDictionary<string, ProjectFeed> _feeds = new(StringComparer.Ordinal);
    private readonly object _gate = new();
    private readonly ConcurrentDictionary<string, int> _connections = new(StringComparer.Ordinal);

    /// <summary>
    /// Starts handing this project's changes after <paramref name="since"/> to a new listener. If the project's reader has
    /// already moved past that point, the changes in between are read for this listener first, so none are missed.
    /// </summary>
    public async Task<Listener> ListenAsync(string projectId, long since, CancellationToken ct)
    {
        var listener = new Listener(this, projectId);
        ProjectFeed feed;
        lock (_gate)
        {
            if (!_feeds.TryGetValue(projectId, out var existing))
            {
                existing = new ProjectFeed(projectId) { Cursor = since };
                _feeds[projectId] = existing;
                _ = Task.Run(() => RunAsync(existing));
            }

            feed = existing;
        }

        await feed.Turn.WaitAsync(ct);
        try
        {
            var from = since;
            while (from < feed.Cursor)
            {
                var (changes, cursor, _) = await ReadAsync(projectId, from, feed.Cursor, ct);
                if (changes.Count > 0) listener.Offer(changes);
                from = cursor;
            }

            lock (_gate)
            {
                // The reader stopped (its last listener left) before this one joined: start a new one.
                if (!feed.Stop.IsCancellationRequested)
                {
                    feed.Listeners.Add(listener);
                    listener.Feed = feed;
                }
            }
        }
        finally
        {
            feed.Turn.Release();
        }

        return listener.Feed is null ? await ListenAsync(projectId, since, ct) : listener;
    }

    private void Leave(Listener listener)
    {
        lock (_gate)
        {
            if (listener.Feed is not ProjectFeed feed) return;
            listener.Feed = null;
            feed.Listeners.Remove(listener);
            if (feed.Listeners.Count > 0) return;
            _feeds.TryRemove(KeyValuePair.Create(feed.ProjectId, feed));
            feed.Stop.Cancel();
        }
    }

    /// <summary>Takes one of a key's connections, or returns false when it already has as many as it may.</summary>
    public bool TryOpen(string key, int max)
    {
        while (true)
        {
            var now = _connections.GetValueOrDefault(key);
            if (now >= max) return false;
            if (now == 0 ? _connections.TryAdd(key, 1) : _connections.TryUpdate(key, now + 1, now)) return true;
        }
    }

    public void Close(string key)
    {
        while (_connections.TryGetValue(key, out var now))
        {
            if (now <= 1 ? _connections.TryRemove(KeyValuePair.Create(key, now)) : _connections.TryUpdate(key, now - 1, now)) return;
        }
    }

    private async Task RunAsync(ProjectFeed feed)
    {
        var ct = feed.Stop.Token;
        while (!ct.IsCancellationRequested)
        {
            // Take the signal before reading, so a change landing mid-read wakes the next round.
            var changed = notifier.Signal(feed.ProjectId);
            try
            {
                bool more;
                do
                {
                    var (changes, cursor, hasMore) = await ReadAsync(feed.ProjectId, feed.Cursor, null, ct);
                    more = hasMore;
                    await feed.Turn.WaitAsync(ct);
                    try
                    {
                        List<Listener> listeners;
                        lock (_gate) listeners = [.. feed.Listeners];
                        if (changes.Count > 0)
                            foreach (var l in listeners) l.Offer(changes);
                        feed.Cursor = cursor;
                    }
                    finally
                    {
                        feed.Turn.Release();
                    }
                } while (more && !ct.IsCancellationRequested);

                await changed.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Could not read changes for GraphQL subscriptions in {Project}; trying again shortly", feed.ProjectId);
                try { await Task.Delay(TimeSpan.FromSeconds(2), ct); }
                catch (OperationCanceledException) { return; }
            }
        }
    }

    /// <summary>
    /// Row changes after a point, from the audit log (so every change shows, not only each row's latest), up to the
    /// project's head or <paramref name="upTo"/>.
    /// </summary>
    private async Task<(List<FeedChange> Changes, long Cursor, bool More)> ReadAsync(string projectId, long after, long? upTo, CancellationToken ct)
    {
        using var scope = scopes.CreateProjectScope(projectId);
        var db = scope.ServiceProvider.GetRequiredService<AnchorDb>();
        var head = upTo ?? await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.LastSeq).SingleAsync(ct);
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.Seq > after && e.Seq <= head && Actions.Contains(e.Action) && e.Collection != null && e.RecordId != null)
            .OrderBy(e => e.Seq).Take(Page + 1).ToListAsync(ct);
        var more = entries.Count > Page;
        if (more) entries.RemoveAt(entries.Count - 1);
        var cursor = more ? entries[^1].Seq : Math.Max(after, head);
        if (entries.Count == 0) return ([], cursor, more);

        // Versions are kept on the row, not in the log: count back from the row's own.
        var ids = entries.Select(e => e.RecordId!).Distinct().ToList();
        var rows = (await db.Records.AsNoTracking().Where(r => r.ProjectId == projectId && ids.Contains(r.Id)).ToListAsync(ct))
            .ToDictionary(r => (r.Collection, r.Id));
        var changes = new List<FeedChange>(entries.Count);
        foreach (var group in entries.GroupBy(e => (e.Collection!, e.RecordId!)))
        {
            var list = group.ToList();
            if (!rows.TryGetValue(group.Key, out var row)) continue;
            var last = list[^1].Seq;
            var later = row.Seq > last
                ? await db.AuditEntries.AsNoTracking().CountAsync(e => e.ProjectId == projectId && e.Collection == row.Collection && e.RecordId == row.Id
                    && e.Seq > last && e.Seq <= row.Seq && Actions.Contains(e.Action), ct)
                : 0;
            for (var i = 0; i < list.Count; i++)
            {
                var e = list[i];
                var deleted = e.Action == "record.deleted";
                // Erased data (a person's, on request) is gone from the log too: nothing to send.
                if (Json.Parse(deleted ? e.BeforeJson : e.AfterJson) is not { } data) continue;
                var version = row.Version - later - (list.Count - 1 - i);
                var record = new RecordDto(row.Id, row.Collection, version, e.Seq, deleted, data, e.At, e.ActorName);
                changes.Add(new FeedChange(row.Collection, e.Action switch { "record.created" => "INSERT", "record.updated" => "UPDATE", _ => "DELETE" }, row.Id, e.Seq, record));
            }
        }

        changes.Sort((a, b) => a.Seq.CompareTo(b.Seq));
        return (changes, cursor, more);
    }
}
