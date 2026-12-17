using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Functions;

/// <summary>
/// Cron: queues scheduled functions as jobs when they are due. Every few seconds it looks for functions whose next run
/// has come, claims each by moving its next run on (only one server wins the claim, so several servers sharing a
/// database queue each occurrence once), and queues a job for it, which the <see cref="JobRunner"/> runs with the
/// function's retries and job time limit. Occurrences missed while every server was down are made up once (the
/// default), each in turn, or skipped, as the function says.
/// </summary>
public sealed class FunctionScheduler(
    IServiceScopeFactory scopes, ProjectDatabases databases, JobRunner runner, IOptions<AnchorOptions> options, ILogger<FunctionScheduler> log) : BackgroundService
{
    /// <summary>How late a run may be and still count as on time, for functions that skip missed runs.</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromMinutes(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunDueAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Checking scheduled functions failed; trying again shortly");
            }

            try { await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>
    /// Queues a job for every function that is due. Returns how many jobs it queued; with <paramref name="wait"/>, it also
    /// runs the jobs that are due and waits for them.
    /// </summary>
    public async Task<int> RunDueAsync(CancellationToken ct, bool wait = false)
    {
        var now = Clock.Now();
        var region = options.Value.Region;
        var queued = 0;
        await databases.ForEachAsync(async db => queued += await QueueDueAsync(db, now, region, ct), ct);
        if (queued > 0) runner.Wake();
        if (wait) await runner.RunOnceAsync(ct, wait: true);
        return queued;
    }

    private async Task<int> QueueDueAsync(AnchorDb db, DateTime now, string region, CancellationToken ct)
    {
        var due = await (from f in db.Functions.AsNoTracking()
                         join p in db.Projects.AsNoTracking() on f.ProjectId equals p.Id
                         where f.Enabled && f.Schedule != null && f.NextRunAt != null && f.NextRunAt <= now && p.MovedAt == null && p.Region == region
                         select f).ToListAsync(ct);

        var queued = 0;
        foreach (var f in due)
        {
            var occurrences = Occurrences(f, now);
            var next = FunctionService.NextRun(f, now);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var claimed = await db.Functions.Where(x => x.ProjectId == f.ProjectId && x.Name == f.Name && x.NextRunAt == f.NextRunAt)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.NextRunAt, next), ct);
            if (claimed == 0) continue; // Another server took it.

            foreach (var at in occurrences)
            {
                db.FunctionJobs.Add(new FunctionJob
                {
                    Id = Ids.New("job"), ProjectId = f.ProjectId, Function = f.Name, Trigger = "schedule", ScheduledFor = at,
                    Key = $"schedule:{Clock.Format(at)}", Status = JobStatus.Queued, RunAt = now, MaxAttempts = 1 + f.Retries,
                    CreatedAt = now, CreatedBy = "schedule", CreatedByName = "Schedule",
                });
            }

            try
            {
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                queued += occurrences.Count;
            }
            catch (DbUpdateException e)
            {
                // The same occurrence queued already (its key is taken): nothing to add, but the schedule still moves on.
                log.LogDebug(e, "Scheduled run of {Function} in {Project} was queued already", f.Name, f.ProjectId);
                await tx.RollbackAsync(ct);
                db.ChangeTracker.Clear();
                await db.Functions.Where(x => x.ProjectId == f.ProjectId && x.Name == f.Name && x.NextRunAt == f.NextRunAt)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.NextRunAt, next), ct);
            }
            finally
            {
                db.ChangeTracker.Clear();
            }
        }

        return queued;
    }

    /// <summary>The occurrences to run now: the one due, and, when the function makes up missed runs, the others since.</summary>
    private List<DateTime> Occurrences(FunctionDef f, DateTime now)
    {
        var first = DateTime.SpecifyKind(f.NextRunAt!.Value, DateTimeKind.Utc);
        var missed = new List<DateTime> { first };
        var cap = Math.Max(1, options.Value.Jobs.MaxCatchUp);
        for (var at = FunctionService.NextRun(f, first); at is { } t && t <= now && missed.Count < cap; at = FunctionService.NextRun(f, t))
            missed.Add(DateTime.SpecifyKind(t, DateTimeKind.Utc));

        return f.MissedRuns switch
        {
            "each" => missed,
            "skip" => now - missed[^1] <= Grace ? [missed[^1]] : [],
            _ => [missed[^1]], // once: the latest stands for all of them.
        };
    }
}
