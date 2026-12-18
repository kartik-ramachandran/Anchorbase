using System.Collections.Concurrent;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Services;

/// <summary>
/// What agents read, and when each key was last used. Reads are counted per agent, table and action, a few row ids kept as a
/// sample, and written every few seconds to the project's access log: apart from the audit chain, because reads change
/// nothing, and cheap enough to leave on. People reading in the studio are not logged here; their changes are, in the chain.
/// </summary>
public sealed class ReadLog(IHttpContextAccessor http, ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<ReadLog> log)
    : BackgroundService
{
    private sealed record Item(string ProjectId, string ActorId, string ActorName, string Collection, string Action, string Via, int Count, IReadOnlyList<string> Sample);

    private readonly ConcurrentQueue<Item> _items = new();
    private readonly ConcurrentDictionary<(string Project, string Key), DateTime> _used = new();
    private readonly ConcurrentDictionary<(string Project, string Key), DateTime> _written = new();

    /// <summary>Notes that an agent read rows. Anything else (people, owners, app users) is not logged here.</summary>
    public void Record(Principal p, string projectId, string collection, string action, IEnumerable<string> ids)
    {
        if (!p.IsAgent) return;
        var list = ids.ToList();
        if (list.Count == 0 && action is "query" or "pull") return;
        _items.Enqueue(new Item(projectId, p.KeyId, p.Name, collection, action, Via(), list.Count, list.Take(5).ToList()));
    }

    /// <summary>Notes that a key was used just now (written at most once a minute per key).</summary>
    public void Touch(string projectId, string keyId) => _used[(projectId, keyId)] = Clock.Now();

    private string Via()
    {
        var path = http.HttpContext?.Request.Path ?? default;
        return path.StartsWithSegments("/mcp") ? "mcp" : path.StartsWithSegments("/graphql") || path.Value?.Contains("/graphql", StringComparison.Ordinal) == true ? "graphql"
            : path.StartsWithSegments("/a2a") ? "a2a" : path.Value?.Contains("/sync/", StringComparison.Ordinal) == true ? "sync" : http.HttpContext is null ? "internal" : "rest";
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var lastPurge = DateTime.MinValue;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                await FlushAsync(stoppingToken);
                if (Clock.Now() - lastPurge > TimeSpan.FromHours(6))
                {
                    lastPurge = Clock.Now();
                    var before = Clock.Now().AddDays(-Math.Max(1, options.Value.AccessLogDays));
                    await databases.ForEachAsync(db => db.AccessLog.Where(e => e.At < before).ExecuteDeleteAsync(stoppingToken), stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception e)
            {
                log.LogWarning(e, "Could not write the access log; trying again shortly");
            }
        }

        await FlushAsync(CancellationToken.None);
    }

    /// <summary>Writes what has been noted so far. Tests call it to see the log at once.</summary>
    public async Task FlushAsync(CancellationToken ct)
    {
        var items = new List<Item>();
        while (_items.TryDequeue(out var item)) items.Add(item);
        var now = Clock.Now();
        var minute = new DateTime(now.Ticks - now.Ticks % TimeSpan.TicksPerMinute, DateTimeKind.Utc);
        var touched = _used.Where(kv => !_written.TryGetValue(kv.Key, out var w) || kv.Value - w > TimeSpan.FromMinutes(1)).ToList();
        foreach (var project in items.Select(i => i.ProjectId).Concat(touched.Select(t => t.Key.Project)).Distinct())
        {
            await using var db = databases.Open(project);
            foreach (var g in items.Where(i => i.ProjectId == project).GroupBy(i => (i.ActorId, i.Collection, i.Action, i.Via)))
            {
                db.AccessLog.Add(new AccessLogEntry
                {
                    ProjectId = project, ActorId = g.Key.ActorId, ActorName = g.First().ActorName, Collection = g.Key.Collection,
                    Action = g.Key.Action, Via = g.Key.Via, Count = g.Sum(i => Math.Max(1, i.Count)),
                    SampleIds = string.Join(',', g.SelectMany(i => i.Sample).Distinct().Take(10)), At = minute,
                });
            }

            foreach (var t in touched.Where(t => t.Key.Project == project))
            {
                await db.ApiKeys.Where(k => k.Id == t.Key.Key).ExecuteUpdateAsync(u => u.SetProperty(k => k.LastUsedAt, t.Value), ct);
                _written[t.Key] = t.Value;
            }

            await db.SaveChangesAsync(ct);
        }
    }
}
