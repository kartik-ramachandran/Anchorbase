using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Services;

/// <summary>
/// Deletes dropped tables for good once their time to be restored is up. Checks every few minutes; each deletion is one
/// write under the project's lock, recorded in its audit log as "collection.purged".
/// </summary>
public sealed class DroppedTablePurger(IServiceScopeFactory scopes, ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<DroppedTablePurger> log)
    : BackgroundService
{
    private static readonly Actor Retention = new("system:retention", "Anchorbase (dropped-table retention)", "system");

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Deleting expired dropped tables failed; trying again later");
            }

            try { await Task.Delay(TimeSpan.FromMinutes(5), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var region = options.Value.Region;
        var now = Clock.Now();
        var count = 0;
        await databases.ForEachAsync(async db =>
        {
            var due = await (from d in db.DroppedTables.AsNoTracking()
                             join p in db.Projects.AsNoTracking() on d.ProjectId equals p.Id
                             where d.PurgeAfter <= now && p.MovedAt == null && p.Region == region
                             select new { d.ProjectId, d.Name }).ToListAsync(ct);
            foreach (var d in due)
            {
                using var scope = scopes.CreateProjectScope(d.ProjectId);
                await scope.ServiceProvider.GetRequiredService<SchemaService>().PurgeDroppedAsync(Retention, d.ProjectId, d.Name, ct);
                count++;
            }
        }, ct);
        return count;
    }
}
