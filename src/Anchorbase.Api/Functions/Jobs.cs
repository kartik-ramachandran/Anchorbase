using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Functions;

/// <summary>A job to queue: which function, what it gets, and when. With neither runAt nor delaySeconds it runs now.</summary>
public sealed record JobBody(string? Function, JsonNode? Payload, DateTime? RunAt, int? DelaySeconds, int? MaxAttempts, string? Key, string? Reason);

public sealed record JobDto(
    string Id, string Function, string Status, string Trigger, DateTime RunAt, DateTime? ScheduledFor, int Attempts, int MaxAttempts,
    string? LastError, string? LastRunId, JsonNode? Payload, string? Key, DateTime CreatedAt, string CreatedBy, DateTime? StartedAt, DateTime? FinishedAt)
{
    public static JobDto From(FunctionJob j) => new(
        j.Id, j.Function, j.Status, j.Trigger, j.RunAt, j.ScheduledFor, j.Attempts, j.MaxAttempts, j.LastError, j.LastRunId,
        Json.Parse(j.PayloadJson), j.Key, j.CreatedAt, j.CreatedByName, j.StartedAt, j.FinishedAt);
}

/// <summary>queued (with the job), or pending_approval (with the proposal a person decides).</summary>
public sealed record EnqueueResult(string Status, JobDto? Job, string? Proposal);

/// <summary>
/// Queuing jobs, and seeing and handling them. Queuing one needs a grant on "function:&lt;name&gt;" with write (project
/// admins and editors have it); when the grant needs approval, the job waits as a proposal. Each job queued by a key, a
/// person or a function is in the audit log. Scheduled runs are queued by the scheduler and are not.
/// </summary>
public sealed class JobService(AnchorDb db, ProjectWriter writer, JobRunner runner, IOptions<AnchorOptions> options)
{
    public const int MaxPayload = 256 * 1024;

    public static string GrantName(string function) => $"function:{function}";

    /// <summary>A job ready to add, checked: the function exists, and the time and attempts are within limits.</summary>
    internal FunctionJob Build(FunctionDef f, JobBody body, Actor by)
    {
        var payload = body.Payload?.ToJsonString();
        if (payload is { Length: > MaxPayload }) throw new ApiError(413, "too_large", "A job's payload is at most 256 KB.");
        var now = Clock.Now();
        var runAt = body.RunAt is { } at ? DateTime.SpecifyKind(at.ToUniversalTime(), DateTimeKind.Utc)
            : body.DelaySeconds is { } delay ? now.AddSeconds(Math.Max(0, delay))
            : now;
        if (runAt > now.AddYears(1)) throw new ApiError(422, "invalid", "A job runs at most a year from now.");
        var most = Math.Max(1, options.Value.Jobs.MaxAttempts);
        var attempts = body.MaxAttempts ?? 1 + f.Retries;
        if (attempts < 1 || attempts > most) throw new ApiError(422, "invalid", $"maxAttempts is 1 to {most}.");
        var key = body.Key?.Trim();
        if (key is { Length: > 200 }) throw new ApiError(422, "invalid", "A job's key is at most 200 characters.");
        return new FunctionJob
        {
            Id = Ids.New("job"), ProjectId = f.ProjectId, Function = f.Name, PayloadJson = payload, Trigger = "job", Key = key is { Length: > 0 } ? key : null,
            Status = JobStatus.Queued, RunAt = runAt < now ? now : Clock.Truncate(runAt), MaxAttempts = attempts, CreatedAt = now, CreatedBy = by.Id, CreatedByName = by.Name,
        };
    }

    /// <summary>Queues a job, or holds it for approval. A job with the key of one already queued returns that one instead.</summary>
    public async Task<EnqueueResult> EnqueueAsync(Principal p, string projectId, JobBody body, CancellationToken ct)
    {
        var name = body.Function?.Trim() ?? throw new ApiError(422, "invalid", "Name the function to run.");
        var grant = GrantName(name);
        if (!p.IsOwner && !p.CanDo(grant, "write"))
            throw new ApiError(403, "forbidden", $"This key may not queue jobs for '{name}'. It needs a grant on '{grant}' with write.");

        var result = await writer.WriteAsync(projectId, async scope =>
        {
            var f = await scope.Db.Functions.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct)
                    ?? throw new ApiError(404, "not_found", $"No function '{name}'.");
            var job = Build(f, body, p.Actor);
            if (job.Key is { } key && await scope.Db.FunctionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.ProjectId == projectId && j.Function == name && j.Key == key, ct) is { } existing)
                return new EnqueueResult(existing.Status, JobDto.From(existing), null);

            if (p.NeedsApproval(grant))
            {
                var proposal = new Proposal
                {
                    Id = Ids.New("prop"), ProjectId = projectId, Collection = grant, RecordId = "", Operation = "enqueue",
                    DataJson = new JsonObject
                    {
                        ["function"] = name, ["payload"] = body.Payload?.DeepClone(), ["runAt"] = body.RunAt is null && body.DelaySeconds is null ? null : Clock.Format(job.RunAt),
                        ["maxAttempts"] = job.MaxAttempts, ["key"] = job.Key,
                    }.ToJsonString(),
                    Reason = body.Reason, ProposedBy = p.KeyId, ProposedByName = p.Name, CreatedAt = Clock.Now(),
                };
                scope.Db.Proposals.Add(proposal);
                scope.Audit(p.Actor, "proposal.created", grant, detail: $"{proposal.Id}: run {name}" + (body.Reason is null ? "" : $" ({body.Reason})"));
                return new EnqueueResult("pending_approval", null, proposal.Id);
            }

            scope.Db.FunctionJobs.Add(job);
            scope.Audit(p.Actor, "job.queued", grant, job.Id, after: Describe(job), detail: body.Reason);
            return new EnqueueResult(JobStatus.Queued, JobDto.From(job), null);
        }, ct);
        if (result.Job is not null) runner.Wake();
        return result;
    }

    /// <summary>A held job, approved: queued now, in the approval's own transaction, as the job of whoever asked for it.</summary>
    internal async Task<FunctionJob?> QueueApprovedAsync(WriteScope scope, Proposal proposal, CancellationToken ct)
    {
        var data = Json.Parse(proposal.DataJson) as JsonObject;
        var name = data?["function"]?.GetValue<string>() ?? "";
        var f = await scope.Db.Functions.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == scope.Project.Id && x.Name == name, ct);
        if (f is null) return null;
        DateTime? runAt = data?["runAt"]?.GetValue<string>() is { } at ? DateTime.Parse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal) : null;
        var job = Build(f, new JobBody(name, data?["payload"]?.DeepClone(), runAt, null, data?["maxAttempts"]?.GetValue<int>(), data?["key"]?.GetValue<string>(), null),
            new Actor(proposal.ProposedBy, proposal.ProposedByName, "agent"));
        if (job.Key is { } key && await scope.Db.FunctionJobs.AnyAsync(j => j.ProjectId == f.ProjectId && j.Function == name && j.Key == key, ct)) job.Key = null;
        scope.Db.FunctionJobs.Add(job);
        return job;
    }

    internal static string Describe(FunctionJob j) => new JsonObject
    {
        ["function"] = j.Function, ["runAt"] = Clock.Format(j.RunAt), ["maxAttempts"] = j.MaxAttempts, ["key"] = j.Key,
    }.ToJsonString();

    public async Task<IReadOnlyList<JobDto>> ListAsync(Principal p, string projectId, string? function, string? status, int limit, CancellationToken ct)
    {
        var q = db.FunctionJobs.AsNoTracking().Where(j => j.ProjectId == projectId);
        if (!p.IsOwner) q = q.Where(j => j.CreatedBy == p.KeyId);
        if (!string.IsNullOrWhiteSpace(function)) q = q.Where(j => j.Function == function);
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(j => j.Status == status);
        var jobs = await q.OrderByDescending(j => j.CreatedAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);
        return jobs.Select(JobDto.From).ToList();
    }

    public async Task<JobDto> GetAsync(Principal p, string projectId, string id, CancellationToken ct) => JobDto.From(await FindAsync(p, projectId, id, ct));

    private async Task<FunctionJob> FindAsync(Principal p, string projectId, string id, CancellationToken ct)
    {
        var job = await db.FunctionJobs.AsNoTracking().SingleOrDefaultAsync(j => j.ProjectId == projectId && j.Id == id, ct);
        if (job is null || (!p.IsOwner && job.CreatedBy != p.KeyId)) throw new ApiError(404, "not_found", $"No job '{id}'.");
        return job;
    }

    /// <summary>A failed or cancelled job, tried again now with its attempts counted afresh.</summary>
    public async Task<JobDto> RetryAsync(Principal p, string projectId, string id, CancellationToken ct)
    {
        var job = await FindAsync(p, projectId, id, ct);
        if (job.Status is not (JobStatus.Failed or JobStatus.Cancelled)) throw new ApiError(409, "not_failed", $"The job is {job.Status}: only failed or cancelled jobs are retried.");
        await writer.WriteAsync(projectId, async scope =>
        {
            var now = Clock.Now();
            var n = await scope.Db.FunctionJobs.Where(j => j.Id == id && (j.Status == JobStatus.Failed || j.Status == JobStatus.Cancelled))
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatus.Queued).SetProperty(j => j.Attempts, 0).SetProperty(j => j.RunAt, now)
                    .SetProperty(j => j.FinishedAt, (DateTime?)null).SetProperty(j => j.LeaseOwner, (string?)null).SetProperty(j => j.LeaseUntil, (DateTime?)null), ct);
            if (n == 0) throw new ApiError(409, "not_failed", "The job changed meanwhile.");
            scope.Audit(p.Actor, "job.retried", GrantName(job.Function), id);
            return true;
        }, ct);
        runner.Wake();
        return await GetAsync(p, projectId, id, ct);
    }

    /// <summary>
    /// A queued job (or one waiting to be tried again) taken off the queue, or a failed one dismissed. A running job finishes
    /// its run.
    /// </summary>
    public async Task<JobDto> CancelAsync(Principal p, string projectId, string id, CancellationToken ct)
    {
        var job = await FindAsync(p, projectId, id, ct);
        if (job.Status is not (JobStatus.Queued or JobStatus.Failed)) throw new ApiError(409, "not_queued", $"The job is {job.Status}: only queued or failed jobs can be cancelled.");
        await writer.WriteAsync(projectId, async scope =>
        {
            var now = Clock.Now();
            var n = await scope.Db.FunctionJobs.Where(j => j.Id == id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Failed))
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatus.Cancelled).SetProperty(j => j.FinishedAt, now), ct);
            if (n == 0) throw new ApiError(409, "not_queued", "The job started meanwhile.");
            scope.Audit(p.Actor, "job.cancelled", GrantName(job.Function), id);
            return true;
        }, ct);
        return await GetAsync(p, projectId, id, ct);
    }
}

/// <summary>
/// Runs jobs that are due, on every server. A job is claimed with a lease (so one server runs it), and only while fewer
/// than the function's concurrency of its jobs are running anywhere: on PostgreSQL the claim takes a lock per function,
/// so two servers cannot both take the last place. A job that fails waits, twice as long each time, and is tried again
/// until its attempts run out; then it is held as failed for a person. A server that dies mid-job loses its lease, and
/// another takes the job up.
/// </summary>
public sealed class JobRunner(IServiceScopeFactory scopes, ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<JobRunner> log) : BackgroundService
{
    private readonly SemaphoreSlim _slots = new(Math.Max(1, options.Value.Jobs.SlotsPerServer));
    private TaskCompletionSource _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private DateTime _purgedAt = DateTime.MinValue;

    private JobOptions Settings => options.Value.Jobs;

    /// <summary>Looks for due jobs now, rather than at the next poll.</summary>
    public void Wake() => Interlocked.Exchange(ref _wake, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var wake = _wake.Task;
            try
            {
                await RunOnceAsync(stoppingToken);
                if (DateTime.UtcNow - _purgedAt > TimeSpan.FromMinutes(10)) await PurgeAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Running jobs failed; trying again shortly"); }

            try { await Task.WhenAny(wake, Task.Delay(Math.Max(100, Settings.PollMilliseconds), stoppingToken)); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>Claims and starts the jobs that are due, in every project database. Returns how many it started.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct, bool wait = false)
    {
        var started = new List<Task>();
        await databases.ForEachAsync(db => ClaimDueAsync(db, started, ct), ct);
        if (wait) await Task.WhenAll(started);
        return started.Count;
    }

    private async Task ClaimDueAsync(AnchorDb db, List<Task> started, CancellationToken ct)
    {
        var now = Clock.Now();
        var region = options.Value.Region;
        var due = await (from j in db.FunctionJobs.AsNoTracking()
                         join f in db.Functions.AsNoTracking() on new { j.ProjectId, Name = j.Function } equals new { f.ProjectId, f.Name }
                         join p in db.Projects.AsNoTracking() on j.ProjectId equals p.Id
                         where ((j.Status == JobStatus.Queued && j.RunAt <= now) || (j.Status == JobStatus.Running && j.LeaseUntil < now))
                               && f.Enabled && p.MovedAt == null && p.Region == region
                         orderby j.RunAt
                         select new Due(j.Id, j.ProjectId, j.Function, j.Status, j.Attempts, j.MaxAttempts, f.Concurrency, f.JobTimeoutSeconds))
            .Take(100).ToListAsync(ct);

        foreach (var job in due)
        {
            if (!await _slots.WaitAsync(0, ct)) return; // This server is full; the others take the rest.
            bool claimed;
            try { claimed = await ClaimAsync(db, job, ct); }
            catch
            {
                _slots.Release();
                throw;
            }

            if (!claimed)
            {
                _slots.Release();
                continue;
            }

            started.Add(Task.Run(async () =>
            {
                try { await RunAsync(job); }
                catch (Exception e) { log.LogWarning(e, "Job {Job} of {Project} could not be finished", job.Id, job.ProjectId); }
                finally { _slots.Release(); }
            }, CancellationToken.None));
        }
    }

    private sealed record Due(string Id, string ProjectId, string Function, string Status, int Attempts, int MaxAttempts, int Concurrency, int TimeoutSeconds);

    private int TimeoutFor(Due job) => Math.Clamp(job.TimeoutSeconds, 1, Math.Max(1, Settings.MaxSeconds));

    private async Task<bool> ClaimAsync(AnchorDb db, Due job, CancellationToken ct)
    {
        var now = Clock.Now();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (db.Database.IsNpgsql())
        {
            var lockKey = (long)Streams.StreamLog.Murmur2(System.Text.Encoding.UTF8.GetBytes($"job/{job.ProjectId}/{job.Function}"));
            await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [lockKey], ct);
        }

        // A job whose server died on its last attempt has run out: it is held for a person rather than run again.
        if (job.Status == JobStatus.Running && job.Attempts >= job.MaxAttempts)
        {
            await db.FunctionJobs.Where(j => j.Id == job.Id && j.Status == JobStatus.Running && j.LeaseUntil < now)
                .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatus.Failed).SetProperty(j => j.FinishedAt, now)
                    .SetProperty(j => j.LastError, "The server running it stopped before it finished, on its last attempt.").SetProperty(j => j.LeaseOwner, (string?)null), ct);
            await tx.CommitAsync(ct);
            return false;
        }

        var running = await db.FunctionJobs.CountAsync(j => j.ProjectId == job.ProjectId && j.Function == job.Function && j.Status == JobStatus.Running && j.LeaseUntil >= now, ct);
        if (running >= Math.Max(1, job.Concurrency)) return false;

        var until = now.AddSeconds(TimeoutFor(job) + 60);
        var me = options.Value.InstanceId;
        var claimed = await db.FunctionJobs
            .Where(j => j.Id == job.Id && ((j.Status == JobStatus.Queued && j.RunAt <= now) || (j.Status == JobStatus.Running && j.LeaseUntil < now)))
            .ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatus.Running).SetProperty(j => j.LeaseOwner, me).SetProperty(j => j.LeaseUntil, until)
                .SetProperty(j => j.Attempts, j => j.Attempts + 1).SetProperty(j => j.StartedAt, now), ct);
        await tx.CommitAsync(ct);
        return claimed == 1;
    }

    private async Task RunAsync(Due due)
    {
        using var scope = scopes.CreateProjectScope(due.ProjectId);
        var db = scope.ServiceProvider.GetRequiredService<AnchorDb>();
        var job = await db.FunctionJobs.AsNoTracking().SingleAsync(j => j.Id == due.Id);
        var me = options.Value.InstanceId;
        string? error;
        string? runId = null;
        try
        {
            var (result, run) = await scope.ServiceProvider.GetRequiredService<FunctionService>().RunJobAsync(job, TimeoutFor(due), CancellationToken.None);
            runId = run;
            error = result.Status == "ok" && result.StatusCode < 500 ? null : result.Error ?? $"The function answered {result.StatusCode}.";
        }
        catch (Exception e) when (e is ApiError or DbUpdateException or InvalidOperationException)
        {
            error = e.Message;
        }

        var now = Clock.Now();
        var mine = db.FunctionJobs.Where(j => j.Id == job.Id && j.Status == JobStatus.Running && j.LeaseOwner == me);
        if (error is null)
        {
            await mine.ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatus.Succeeded).SetProperty(j => j.FinishedAt, now).SetProperty(j => j.LastRunId, runId)
                .SetProperty(j => j.LastError, (string?)null).SetProperty(j => j.LeaseOwner, (string?)null).SetProperty(j => j.LeaseUntil, (DateTime?)null));
            return;
        }

        if (error.Length > 2000) error = error[..2000];
        if (job.Attempts < job.MaxAttempts)
        {
            var wait = Math.Min(Math.Max(1, Settings.MaxBackoffSeconds), Settings.BackoffSeconds * Math.Pow(2, Math.Max(0, job.Attempts - 1)));
            var next = now.AddSeconds(wait * (0.9 + Random.Shared.NextDouble() * 0.2));
            await mine.ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatus.Queued).SetProperty(j => j.RunAt, Clock.Truncate(next)).SetProperty(j => j.LastError, error)
                .SetProperty(j => j.LastRunId, runId).SetProperty(j => j.LeaseOwner, (string?)null).SetProperty(j => j.LeaseUntil, (DateTime?)null));
        }
        else
        {
            await mine.ExecuteUpdateAsync(u => u.SetProperty(j => j.Status, JobStatus.Failed).SetProperty(j => j.FinishedAt, now).SetProperty(j => j.LastError, error)
                .SetProperty(j => j.LastRunId, runId).SetProperty(j => j.LeaseOwner, (string?)null).SetProperty(j => j.LeaseUntil, (DateTime?)null));
        }
    }

    /// <summary>Finished and cancelled jobs go after the retention days. Failed ones stay until a person retries or cancels them.</summary>
    public async Task PurgeAsync(CancellationToken ct)
    {
        _purgedAt = DateTime.UtcNow;
        var before = Clock.Now().AddDays(-Math.Max(0, Settings.RetentionDays));
        await databases.ForEachAsync(db => db.FunctionJobs
            .Where(j => (j.Status == JobStatus.Succeeded || j.Status == JobStatus.Cancelled) && j.FinishedAt < before).ExecuteDeleteAsync(ct), ct);
    }
}
