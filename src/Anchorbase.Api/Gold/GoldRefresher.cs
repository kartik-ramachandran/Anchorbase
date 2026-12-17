using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Gold;

/// <summary>
/// Keeps gold tables close behind the audit log: after changes (here or, through the cluster bus, on another server)
/// and every few seconds, each gold table whose source changed catches up. Reads catch up on their own too, so this
/// only keeps them fresh for whoever reads next.
/// </summary>
public sealed class GoldRefresher(IServiceScopeFactory scopes, ChangeNotifier notifier, ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<GoldRefresher> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var seconds = options.Value.GoldRefreshSeconds;
        if (seconds <= 0) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            var changed = notifier.AnySignal();
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Gold refresh pass failed");
            }

            try
            {
                // Not after every single write: changes that land close together are caught up together.
                await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(seconds), stoppingToken));
                await Task.Delay(TimeSpan.FromMilliseconds(500), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var region = options.Value.Region;
        await databases.ForEachAsync(async db =>
        {
            var behind = await (from v in db.GoldViews.AsNoTracking()
                                join p in db.Projects.AsNoTracking() on v.ProjectId equals p.Id
                                where v.LastSeq < p.LastSeq && p.MovedAt == null && p.Region == region
                                select new { v.ProjectId, v.Name }).ToListAsync(ct);
            foreach (var v in behind)
            {
                using var scope = scopes.CreateProjectScope(v.ProjectId);
                await scope.ServiceProvider.GetRequiredService<GoldService>().RefreshAsync(v.ProjectId, v.Name, ct);
            }
        }, ct);
    }
}
