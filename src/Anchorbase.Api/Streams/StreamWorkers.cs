using System.Collections.Concurrent;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Streams;

/// <summary>
/// Retention: every minute, removes messages older than their topic keeps (or past its count), from the front of each
/// partition. The partition remembers the hash of the last message removed, so its chain can still be checked from where
/// it now starts. Several servers may run this at once: each removal is guarded by where the partition started.
/// </summary>
public sealed class StreamRetention(ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<StreamRetention> log) : BackgroundService
{
    /// <summary>At most this many messages are removed from one partition in one go.</summary>
    private const int Chunk = 50_000;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Streams.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Stream retention failed; trying again shortly"); }

            try { await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.Streams.RetentionCheckSeconds)), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Removes what has expired, in every project database. Returns how many messages went.</summary>
    public async Task<long> RunOnceAsync(CancellationToken ct)
    {
        long removed = 0;
        await databases.ForEachAsync(async db => removed += await RetainAsync(db, ct), ct);
        return removed;
    }

    private static async Task<long> RetainAsync(AnchorDb db, CancellationToken ct)
    {
        var now = Clock.Now();
        long removed = 0;
        var topics = await db.StreamTopics.AsNoTracking().Where(t => t.RetentionHours != null || t.RetentionMessages != null).ToListAsync(ct);
        foreach (var t in topics)
        {
            var heads = await db.StreamPartitions.AsNoTracking().Where(h => h.ProjectId == t.ProjectId && h.Topic == t.Name).ToListAsync(ct);
            foreach (var head in heads)
            {
                var cut = head.LogStartOffset;
                if (t.RetentionMessages is { } most) cut = Math.Max(cut, head.NextOffset - most);
                if (t.RetentionHours is { } hours)
                {
                    var cutoff = now.AddHours(-hours);
                    // Times only go forward in a partition: everything before the first message inside the window goes.
                    var firstKept = await db.StreamMessages.AsNoTracking()
                        .Where(m => m.ProjectId == head.ProjectId && m.Topic == head.Topic && m.Partition == head.Partition && m.Offset >= head.LogStartOffset && m.At >= cutoff)
                        .OrderBy(m => m.Offset).Select(m => (long?)m.Offset).FirstOrDefaultAsync(ct);
                    cut = Math.Max(cut, firstKept ?? head.NextOffset);
                }

                cut = Math.Min(cut, head.LogStartOffset + Chunk);
                if (cut <= head.LogStartOffset) continue;

                var lastRemoved = await db.StreamMessages.AsNoTracking()
                    .Where(m => m.ProjectId == head.ProjectId && m.Topic == head.Topic && m.Partition == head.Partition && m.Offset == cut - 1)
                    .Select(m => m.Hash).FirstOrDefaultAsync(ct);
                if (lastRemoved is null) continue;

                await using var tx = await db.Database.BeginTransactionAsync(ct);
                var moved = await db.StreamPartitions
                    .Where(h => h.ProjectId == head.ProjectId && h.Topic == head.Topic && h.Partition == head.Partition && h.LogStartOffset == head.LogStartOffset)
                    .ExecuteUpdateAsync(u => u.SetProperty(h => h.LogStartOffset, cut).SetProperty(h => h.StartPrevHash, lastRemoved), ct);
                if (moved == 0) continue; // Another server got here first.
                removed += await db.StreamMessages
                    .Where(m => m.ProjectId == head.ProjectId && m.Topic == head.Topic && m.Partition == head.Partition && m.Offset < cut)
                    .ExecuteDeleteAsync(ct);
                await tx.CommitAsync(ct);
            }
        }

        return removed;
    }
}

/// <summary>
/// Functions that run on a topic's messages. Each server is a member of the function's consumer group, so the
/// partitions are shared between servers and each message is handled once (again only if a run fails). A run that fails
/// is tried again with the same messages, waiting longer each time, up to a minute; nothing is skipped.
/// </summary>
public sealed class TopicTriggers(IServiceScopeFactory scopes, ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<TopicTriggers> log) : BackgroundService
{
    private readonly ConcurrentDictionary<(string Project, string Function), (int Failures, DateTime NotBefore)> _backoff = new();

    /// <summary>
    /// The functions that run on a topic, looked up across every project database every 15 seconds (or at once after a
    /// function changes here), rather than every second: a deployment with thousands of projects has few such functions.
    /// </summary>
    private volatile List<(string Project, string Function)> _triggered = [];

    private DateTime _listedAt = DateTime.MinValue;

    /// <summary>A function's topic changed on this server: look again before the next round.</summary>
    public void Invalidate() => _listedAt = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Streams.Enabled) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Running topic-triggered functions failed; trying again shortly"); }

            try { await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(100, options.Value.Streams.TriggerPollMilliseconds)), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Gives each function its next messages. Returns how many messages were handled.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var region = options.Value.Region;
        if (DateTime.UtcNow - _listedAt > TimeSpan.FromSeconds(15))
        {
            _listedAt = DateTime.UtcNow;
            var found = new List<(string Project, string Function)>();
            await databases.ForEachAsync(async db =>
            {
                var rows = await (from f in db.Functions.AsNoTracking()
                                  join p in db.Projects.AsNoTracking() on f.ProjectId equals p.Id
                                  where f.Enabled && f.Topic != null && p.MovedAt == null && p.Region == region
                                  select new { f.ProjectId, f.Name }).ToListAsync(ct);
                lock (found) found.AddRange(rows.Select(f => (f.ProjectId, f.Name)));
            }, ct);
            _triggered = found;
        }

        var triggered = _triggered;

        var now = DateTime.UtcNow;
        var handled = 0;
        await Parallel.ForEachAsync(triggered.Where(f => !_backoff.TryGetValue(f, out var b) || b.NotBefore <= now),
            new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = ct }, async (f, token) =>
            {
                try
                {
                    using var scope = scopes.CreateProjectScope(f.Project);
                    var count = await scope.ServiceProvider.GetRequiredService<Functions.FunctionService>().RunTopicAsync(f.Project, f.Function, options.Value.InstanceId, token);
                    Interlocked.Add(ref handled, count);
                    _backoff.TryRemove(f, out _);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    var failures = _backoff.TryGetValue(f, out var b) ? b.Failures + 1 : 1;
                    _backoff[f] = (failures, DateTime.UtcNow.AddSeconds(Math.Min(60, Math.Pow(2, failures))));
                    log.LogInformation("Function {Function} of {Project} failed on its topic's messages ({Failures} in a row): {Error}", f.Function, f.Project, failures, e.Message);
                }
            });
        return handled;
    }
}
