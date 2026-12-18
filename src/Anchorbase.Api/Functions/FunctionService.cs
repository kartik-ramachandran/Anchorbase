using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Endpoints;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Anchorbase.Api.Silver;
using Cronos;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Functions;

public sealed record FunctionDto(
    string Name, string? Description, string Code, bool Enabled, bool Public, bool Approval, int TimeoutSeconds,
    string? Schedule, string? TimeZone, string? ScheduleText, DateTime? NextRunAt, DateTime? LastRunAt, string? LastStatus,
    DateTime CreatedAt, DateTime UpdatedAt, string UpdatedBy, string? Topic, int Retries, string MissedRuns, int JobTimeoutSeconds, int Concurrency)
{
    public string Language { get; init; } = "javascript";

    public static FunctionDto From(FunctionDef f) => new(
        f.Name, f.Description, f.Code, f.Enabled, f.Public, f.Approval, f.TimeoutSeconds, f.Schedule, f.TimeZone,
        f.Schedule is null ? null : FunctionService.Describe(f.Schedule), f.NextRunAt, f.LastRunAt, f.LastStatus, f.CreatedAt, f.UpdatedAt, f.UpdatedBy, f.Topic,
        f.Retries, f.MissedRuns, f.JobTimeoutSeconds, f.Concurrency) { Language = f.Language };
}

/// <summary>A function's settings. Topic: "" to stop running on a topic. MissedRuns: once, each or skip.</summary>
public sealed record FunctionBody(
    string? Name, string? Description, string? Code, bool? Enabled, bool? Public, bool? Approval, int? TimeoutSeconds,
    string? Schedule, string? TimeZone, string? Topic = null, int? Retries = null, string? MissedRuns = null, int? JobTimeoutSeconds = null, int? Concurrency = null,
    string? Language = null);

public sealed record FunctionRunDto(string Id, string Function, string Trigger, DateTime StartedAt, int Ms, string Status, int? StatusCode, string? Logs, string? Error);

public sealed record SecretDto(string Name, DateTime UpdatedAt, string UpdatedBy);

/// <summary>
/// Edge functions: JavaScript the project runs on request, on a schedule, or from the studio. Defining one, changing it
/// and setting its secrets are audited. A function reads and writes the project as an agent of its own ("Function
/// name"), so each row it changes is in the audit log, and with approval on its changes wait for a person.
/// </summary>
public sealed partial class FunctionService(
    AnchorDb db, ProjectWriter writer, RecordService records, QueryService query, SilverService silver,
    Streams.StreamService streams, Streams.ConsumerGroups groups, Streams.TopicTriggers triggers, JobService jobs, IDataProtectionProvider protection, IHttpClientFactory http, IOptions<AnchorOptions> options, ILogger<FunctionService> log)
{
    public const string HttpClientName = "functions";
    private const string Purpose = "Anchorbase.FunctionSecret";
    private const int MaxRuns = 200;
    private const int MaxCode = 256 * 1024;

    /// <summary>How many functions run at once on this server; more wait their turn.</summary>
    private static readonly SemaphoreSlim Slots = new(32);

    [GeneratedRegex("^[a-z][a-z0-9_-]{0,62}$")]
    private static partial Regex NamePattern();

    [GeneratedRegex("^[A-Z][A-Z0-9_]{0,62}$")]
    private static partial Regex SecretPattern();

    private static void RequireOwner(Principal p)
    {
        if (!p.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin manages functions.");
    }

    // ---------------------------------------------------------------- Schedules

    /// <summary>Reads a cron expression: five fields (minute hour day month weekday), or a shorthand such as @daily.</summary>
    public static CronExpression ParseSchedule(string schedule)
    {
        try { return CronExpression.Parse(schedule.Trim(), CronFormat.Standard); }
        catch (CronFormatException e) { throw new ApiError(422, "invalid", $"'{schedule}' is not a schedule: {e.Message} Use five fields, minute hour day month weekday, such as */15 * * * *."); }
    }

    private static TimeZoneInfo Zone(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return TimeZoneInfo.Utc;
        try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
        catch (TimeZoneNotFoundException) { throw new ApiError(422, "invalid", $"'{id}' is not a time zone. Use an IANA name such as Pacific/Auckland."); }
    }

    public static DateTime? NextRun(FunctionDef f, DateTime after) =>
        !f.Enabled || f.Schedule is null ? null : ParseSchedule(f.Schedule).GetNextOccurrence(DateTime.SpecifyKind(after, DateTimeKind.Utc), Zone(f.TimeZone));

    /// <summary>A few common schedules in words; anything else is shown as written.</summary>
    public static string Describe(string schedule) => schedule.Trim() switch
    {
        "* * * * *" => "Every minute",
        "*/5 * * * *" => "Every 5 minutes",
        "*/15 * * * *" => "Every 15 minutes",
        "*/30 * * * *" => "Every 30 minutes",
        "0 * * * *" or "@hourly" => "Every hour",
        "0 0 * * *" or "@daily" or "@midnight" => "Every day at midnight",
        "0 9 * * *" => "Every day at 9:00",
        "0 9 * * 1-5" => "Weekdays at 9:00",
        "0 0 * * 0" or "@weekly" => "Every Sunday at midnight",
        "0 0 1 * *" or "@monthly" => "On the 1st of every month",
        var s => s,
    };

    // ---------------------------------------------------------------- Defining functions

    public async Task<IReadOnlyList<FunctionDto>> ListAsync(Principal owner, string projectId, CancellationToken ct)
    {
        RequireOwner(owner);
        return (await db.Functions.AsNoTracking().Where(f => f.ProjectId == projectId).OrderBy(f => f.Name).ToListAsync(ct)).Select(FunctionDto.From).ToList();
    }

    public async Task<FunctionDto> GetAsync(Principal owner, string projectId, string name, CancellationToken ct)
    {
        RequireOwner(owner);
        return FunctionDto.From(await db.Functions.AsNoTracking().SingleOrDefaultAsync(f => f.ProjectId == projectId && f.Name == name, ct)
                                ?? throw new ApiError(404, "not_found", $"No function '{name}'."));
    }

    private void Apply(FunctionDef f, FunctionBody body)
    {
        if (body.Description is not null) f.Description = body.Description.Trim() is { Length: > 0 } d ? d : null;
        if (body.Language is { } language)
        {
            language = language.Trim().ToLowerInvariant() switch { "ts" => "typescript", "js" => "javascript", var l => l };
            if (!TypeScript.Languages.Contains(language)) throw new ApiError(422, "invalid", "language is javascript or typescript.");
            f.Language = language;
        }

        if (body.Code is not null)
        {
            if (body.Code.Length > MaxCode) throw new ApiError(413, "too_large", "A function is at most 256 KB of code.");
            f.Code = body.Code;
        }

        // TypeScript is compiled when saved, so a syntax error is refused now, not at the first run.
        if (body.Code is not null || body.Language is not null)
            f.Compiled = f.Language == "typescript" ? TypeScript.Compile(f.Code) : null;

        if (body.Enabled is { } enabled) f.Enabled = enabled;
        if (body.Public is { } pub) f.Public = pub;
        if (body.Approval is { } approval) f.Approval = approval;
        if (body.TimeoutSeconds is { } timeout) f.TimeoutSeconds = Math.Clamp(timeout, 1, Math.Max(1, options.Value.FunctionMaxSeconds));
        if (body.Schedule is not null) f.Schedule = string.IsNullOrWhiteSpace(body.Schedule) ? null : ParseSchedule(body.Schedule) is not null ? body.Schedule.Trim() : null;
        if (body.TimeZone is not null) f.TimeZone = string.IsNullOrWhiteSpace(body.TimeZone) ? null : Zone(body.TimeZone).Id is not null ? body.TimeZone.Trim() : null;
        if (body.Topic is not null) f.Topic = string.IsNullOrWhiteSpace(body.Topic) ? null : body.Topic.Trim();
        if (body.Retries is { } retries)
        {
            var most = Math.Max(0, options.Value.Jobs.MaxAttempts - 1);
            if (retries < 0 || retries > most) throw new ApiError(422, "invalid", $"retries is 0 to {most}.");
            f.Retries = retries;
        }

        if (body.MissedRuns is { } missed)
        {
            missed = missed.Trim().ToLowerInvariant();
            if (missed is not ("once" or "each" or "skip")) throw new ApiError(422, "invalid", "missedRuns is once, each or skip.");
            f.MissedRuns = missed;
        }

        if (body.JobTimeoutSeconds is { } jobTimeout) f.JobTimeoutSeconds = Math.Clamp(jobTimeout, 1, Math.Max(1, options.Value.Jobs.MaxSeconds));
        if (body.Concurrency is { } concurrency)
        {
            if (concurrency is < 1 or > 1000) throw new ApiError(422, "invalid", "concurrency is 1 to 1,000.");
            f.Concurrency = concurrency;
        }

        f.NextRunAt = NextRun(f, Clock.Now());
    }

    /// <summary>When the change is done (committed or not), functions on topics are looked up afresh.</summary>
    private Invalidation Invalidating() => new(triggers);

    private readonly struct Invalidation(Streams.TopicTriggers triggers) : IDisposable
    {
        public void Dispose() => triggers.Invalidate();
    }

    public static string GroupOf(string function) => Streams.ConsumerGroups.FunctionPrefix + function;

    /// <summary>
    /// A function newly set to run on a topic starts at its end: it runs on messages from now on, not on everything the
    /// topic still holds (nor on a table's whole history). Its group can be moved back from the studio to replay.
    /// </summary>
    private static async Task StartTopicAsync(WriteScope scope, FunctionDef f, CancellationToken ct)
    {
        var group = GroupOf(f.Name);
        await scope.Db.StreamCursors.Where(c => c.ProjectId == f.ProjectId && c.Group == group).ExecuteDeleteAsync(ct);
        await scope.Db.StreamMembers.Where(c => c.ProjectId == f.ProjectId && c.Group == group).ExecuteDeleteAsync(ct);
        if (f.Topic is not { } topic) return;
        List<(int Partition, long End)> ends;
        if (Streams.StreamService.IsVirtual(topic))
        {
            if (topic.StartsWith(Streams.StreamService.TablePrefix, StringComparison.Ordinal) && await scope.TableAsync(topic[Streams.StreamService.TablePrefix.Length..], ct) is null)
                throw new ApiError(422, "invalid", $"No table '{topic[Streams.StreamService.TablePrefix.Length..]}' to run on.");
            ends = [(0, scope.Project.LastSeq + 1)];
        }
        else
        {
            ends = (await scope.Db.StreamPartitions.AsNoTracking().Where(h => h.ProjectId == f.ProjectId && h.Topic == topic)
                .Select(h => new { h.Partition, h.NextOffset }).ToListAsync(ct)).Select(h => (h.Partition, h.NextOffset)).ToList();
            if (ends.Count == 0) throw new ApiError(422, "invalid", $"No topic '{topic}' to run on.");
        }

        foreach (var (partition, end) in ends)
            scope.Db.StreamCursors.Add(new StreamCursor { ProjectId = f.ProjectId, Group = group, Topic = topic, Partition = partition, Committed = end, Position = end, CommittedAt = Clock.Now() });
    }

    private static JsonObject Summary(FunctionDef f) => new()
    {
        ["enabled"] = f.Enabled, ["public"] = f.Public, ["approval"] = f.Approval, ["timeoutSeconds"] = f.TimeoutSeconds,
        ["schedule"] = f.Schedule, ["timeZone"] = f.TimeZone, ["topic"] = f.Topic, ["retries"] = f.Retries, ["missedRuns"] = f.MissedRuns,
        ["jobTimeoutSeconds"] = f.JobTimeoutSeconds, ["concurrency"] = f.Concurrency, ["codeHash"] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(f.Code)))[..16],
    };

    public async Task<FunctionDto> CreateAsync(Principal owner, string projectId, FunctionBody body, CancellationToken ct)
    {
        RequireOwner(owner);
        var name = body.Name?.Trim() ?? "";
        if (!NamePattern().IsMatch(name)) throw new ApiError(422, "invalid", "A function name is lower case letters, digits, - and _, starting with a letter: send-digest.");
        using var _ = Invalidating();
        return await writer.WriteAsync(projectId, async scope =>
        {
            if (await scope.Db.Functions.AnyAsync(f => f.ProjectId == projectId && f.Name == name, ct))
                throw new ApiError(409, "exists", $"A function named '{name}' exists already.");
            var now = Clock.Now();
            var f = new FunctionDef { ProjectId = projectId, Name = name, Code = Starter, CreatedAt = now, UpdatedAt = now, UpdatedBy = owner.Actor.Name };
            Apply(f, body);
            if (f.Topic is not null) await StartTopicAsync(scope, f, ct);
            scope.Db.Functions.Add(f);
            scope.Audit(owner.Actor, "function.created", detail: name, after: Summary(f).ToJsonString());
            return FunctionDto.From(f);
        }, ct);
    }

    public async Task<FunctionDto> UpdateAsync(Principal owner, string projectId, string name, FunctionBody body, CancellationToken ct)
    {
        RequireOwner(owner);
        using var _ = Invalidating();
        return await writer.WriteAsync(projectId, async scope =>
        {
            var f = await scope.Db.Functions.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct)
                    ?? throw new ApiError(404, "not_found", $"No function '{name}'.");
            var before = Summary(f);
            var topic = f.Topic;
            Apply(f, body);
            if (f.Topic != topic) await StartTopicAsync(scope, f, ct);
            f.UpdatedAt = Clock.Now();
            f.UpdatedBy = owner.Actor.Name;
            scope.Audit(owner.Actor, "function.changed", detail: name, before: before.ToJsonString(), after: Summary(f).ToJsonString());
            return FunctionDto.From(f);
        }, ct);
    }

    public async Task DeleteAsync(Principal owner, string projectId, string name, CancellationToken ct)
    {
        RequireOwner(owner);
        using var _ = Invalidating();
        await writer.WriteAsync(projectId, async scope =>
        {
            var f = await scope.Db.Functions.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct)
                    ?? throw new ApiError(404, "not_found", $"No function '{name}'.");
            scope.Db.Functions.Remove(f);
            await scope.Db.FunctionRuns.Where(r => r.ProjectId == projectId && r.Function == name).ExecuteDeleteAsync(ct);
            var group = GroupOf(name);
            await scope.Db.StreamCursors.Where(c => c.ProjectId == projectId && c.Group == group).ExecuteDeleteAsync(ct);
            await scope.Db.StreamMembers.Where(c => c.ProjectId == projectId && c.Group == group).ExecuteDeleteAsync(ct);
            await scope.Db.StreamGroups.Where(c => c.ProjectId == projectId && c.Name == group).ExecuteDeleteAsync(ct);
            await scope.Db.FunctionJobs.Where(j => j.ProjectId == projectId && j.Function == name).ExecuteDeleteAsync(ct);
            scope.Audit(owner.Actor, "function.deleted", detail: name, before: Summary(f).ToJsonString());
            return true;
        }, ct);
    }

    private const string Starter = """
        // Runs on a request to its address, on its schedule, or from the studio.
        // db, fetch, secrets and console are ready to use. Rows it changes are in the audit log.
        export default async (req, ctx) => {
          const { rows } = await db.table('orders').list({ filter: 'status=eq.open', limit: 5 });
          console.log(`${rows.length} open orders`);
          return { ok: true, open: rows.length, trigger: ctx.trigger };
        };
        """;

    // ---------------------------------------------------------------- Secrets

    public async Task<IReadOnlyList<SecretDto>> SecretsAsync(Principal owner, string projectId, CancellationToken ct)
    {
        RequireOwner(owner);
        return await db.FunctionSecrets.AsNoTracking().Where(s => s.ProjectId == projectId).OrderBy(s => s.Name)
            .Select(s => new SecretDto(s.Name, s.UpdatedAt, s.UpdatedBy)).ToListAsync(ct);
    }

    public async Task SetSecretAsync(Principal owner, string projectId, string name, string? value, CancellationToken ct)
    {
        RequireOwner(owner);
        if (!SecretPattern().IsMatch(name)) throw new ApiError(422, "invalid", "A secret's name is upper case letters, digits and _, such as STRIPE_KEY.");
        if (string.IsNullOrEmpty(value) || value.Length > 16 * 1024) throw new ApiError(422, "invalid", "A secret's value is 1 to 16,384 characters.");
        await writer.WriteAsync(projectId, async scope =>
        {
            var s = await scope.Db.FunctionSecrets.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct);
            if (s is null) scope.Db.FunctionSecrets.Add(s = new FunctionSecret { ProjectId = projectId, Name = name });
            s.ValueProtected = protection.CreateProtector(Purpose).Protect(value);
            s.UpdatedAt = Clock.Now();
            s.UpdatedBy = owner.Actor.Name;
            // The audit log says that it changed, never what it is.
            scope.Audit(owner.Actor, "function.secret_set", detail: name);
            return true;
        }, ct);
    }

    public async Task RemoveSecretAsync(Principal owner, string projectId, string name, CancellationToken ct)
    {
        RequireOwner(owner);
        await writer.WriteAsync(projectId, async scope =>
        {
            var s = await scope.Db.FunctionSecrets.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct)
                    ?? throw new ApiError(404, "not_found", $"No secret '{name}'.");
            scope.Db.FunctionSecrets.Remove(s);
            scope.Audit(owner.Actor, "function.secret_removed", detail: name);
            return true;
        }, ct);
    }

    // ---------------------------------------------------------------- Runs

    public async Task<IReadOnlyList<FunctionRunDto>> RunsAsync(Principal owner, string projectId, string name, CancellationToken ct)
    {
        RequireOwner(owner);
        return await db.FunctionRuns.AsNoTracking().Where(r => r.ProjectId == projectId && r.Function == name).OrderByDescending(r => r.StartedAt).Take(50)
            .Select(r => new FunctionRunDto(r.Id, r.Function, r.Trigger, r.StartedAt, r.Ms, r.Status, r.StatusCode, r.Logs, r.Error)).ToListAsync(ct);
    }

    /// <summary>A request to a function's address. Public functions need no key; the others need one (or a session).</summary>
    public async Task<FunctionResult> InvokeAsync(string projectId, string name, Principal? caller, FunctionRequest request, CancellationToken ct)
    {
        var f = await db.Functions.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct)
                ?? throw new ApiError(404, "not_found", $"No function '{name}'.");
        if (!f.Enabled) throw new ApiError(409, "disabled", $"The function '{name}' is turned off.");
        if (!f.Public && caller is null) throw new ApiError(401, "unauthorized", "This function needs a key. Send Authorization: Bearer <key>, or make the function public.");
        return await RunAsync(f, caller, request, ct);
    }

    /// <summary>A run from the studio, with a request the admin made up.</summary>
    public async Task<(FunctionResult Result, string RunId)> TestAsync(Principal owner, string projectId, string name, FunctionRequest request, string? code, CancellationToken ct, string? language = null)
    {
        RequireOwner(owner);
        var f = await db.Functions.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct)
                ?? throw new ApiError(404, "not_found", $"No function '{name}'.");
        // Try a draft (its code, its language) before saving it.
        if (language is "javascript" or "typescript") f.Language = language;
        if (code is not null) f.Code = code;
        if (code is not null || language is not null) f.Compiled = f.Language == "typescript" ? TypeScript.Compile(f.Code) : null;
        var result = await RunAsync(f, owner, request with { Trigger = "studio" }, ct);
        var last = await db.FunctionRuns.AsNoTracking().Where(r => r.ProjectId == projectId && r.Function == name).OrderByDescending(r => r.StartedAt).Select(r => r.Id).FirstAsync(ct);
        return (result, last);
    }

    /// <summary>
    /// One attempt at a job (queued, or an occurrence of the schedule), started by <see cref="JobRunner"/>. The request body
    /// is the job's payload; ctx.job says which job, which attempt, and for a scheduled run which occurrence.
    /// </summary>
    public async Task<(FunctionResult Result, string? RunId)> RunJobAsync(FunctionJob job, int timeoutSeconds, CancellationToken ct)
    {
        var f = await db.Functions.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == job.ProjectId && x.Name == job.Function, ct)
                ?? throw new ApiError(404, "not_found", $"The function '{job.Function}' no longer exists.");
        var request = new FunctionRequest("POST", "/", new Dictionary<string, string>(),
            new Dictionary<string, string> { ["content-type"] = "application/json" }, job.PayloadJson, job.Trigger);
        var extra = new JsonObject
        {
            ["job"] = new JsonObject
            {
                ["id"] = job.Id, ["attempt"] = job.Attempts, ["maxAttempts"] = job.MaxAttempts, ["key"] = job.Key, ["runAt"] = Clock.Format(job.RunAt),
                ["scheduledFor"] = job.ScheduledFor is { } at ? Clock.Format(at) : null, ["queuedBy"] = job.CreatedByName,
            },
        };
        return await RunCoreAsync(f, null, request, timeoutSeconds, extra, ct);
    }

    /// <summary>
    /// A run on a topic's next messages, as this server's member of the function's group (started by <see cref="Streams.TopicTriggers"/>).
    /// The request body is {topic, messages}. When the run succeeds the messages are committed; when it fails they are
    /// given to it again next time. Returns how many messages it handled.
    /// </summary>
    public async Task<int> RunTopicAsync(string projectId, string name, string member, CancellationToken ct)
    {
        var f = await db.Functions.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct);
        if (f is not { Enabled: true, Topic: { } topic }) return 0;
        var group = GroupOf(f.Name);
        var poll = await groups.PollAsync(Me(f), projectId, group,
            new Streams.PollBody([topic], member, $"server {member}", Math.Clamp(options.Value.Streams.TriggerBatch, 1, 1000), 0, "latest", "manual", 30), ct, kind: "function");
        if (poll.Messages.Count == 0) return 0;

        var body = new JsonObject { ["topic"] = topic, ["messages"] = System.Text.Json.JsonSerializer.SerializeToNode(poll.Messages, Json.Web) }.ToJsonString();
        var request = new FunctionRequest("POST", "/", new Dictionary<string, string>(),
            new Dictionary<string, string> { ["content-type"] = "application/json" }, body, "topic");
        var result = await RunAsync(f, null, request, ct);
        if (result.Status == "ok" && result.StatusCode < 500)
        {
            await groups.CommitDeliveredAsync(projectId, group, poll.Member, ct);
            return poll.Messages.Count;
        }

        await groups.RewindAsync(projectId, group, poll.Member, ct);
        throw new ApiError(500, "function_failed", result.Error ?? $"The function answered {result.StatusCode}.");
    }

    private async Task<FunctionResult> RunAsync(FunctionDef f, Principal? caller, FunctionRequest request, CancellationToken ct) =>
        (await RunCoreAsync(f, caller, request, f.TimeoutSeconds, null, ct)).Result;

    private async Task<(FunctionResult Result, string? RunId)> RunCoreAsync(
        FunctionDef f, Principal? caller, FunctionRequest request, int timeoutSeconds, JsonObject? extraContext, CancellationToken ct)
    {
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        var protector = protection.CreateProtector(Purpose);
        foreach (var s in await db.FunctionSecrets.AsNoTracking().Where(s => s.ProjectId == f.ProjectId).ToListAsync(ct))
        {
            try { secrets[s.Name] = protector.Unprotect(s.ValueProtected); }
            catch (System.Security.Cryptography.CryptographicException) { log.LogWarning("Secret {Secret} of project {Project} could not be read", s.Name, f.ProjectId); }
        }

        var me = Me(f);
        var context = new JsonObject
        {
            ["project"] = f.ProjectId, ["function"] = f.Name, ["trigger"] = request.Trigger,
            ["caller"] = caller is null ? null : new JsonObject { ["id"] = caller.KeyId, ["name"] = caller.Name, ["kind"] = caller.Kind.ToString().ToLowerInvariant() },
        };
        foreach (var (k, v) in extraContext ?? []) context[k] = v?.DeepClone();

        await Slots.WaitAsync(ct);
        FunctionResult result;
        try
        {
            // The engine and its calls run on a thread of their own: they block while waiting, and must not hold up others.
            result = await Task.Factory.StartNew(
                () => FunctionRuntime.Run(f.RunnableCode, request, context, secrets, timeoutSeconds, (op, args, token) => Host(f, me, op, args, token), ct),
                ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        finally
        {
            Slots.Release();
        }

        var runId = await RecordAsync(f, request.Trigger, result, ct);
        return (result, runId);
    }

    /// <summary>The function, as the agent it acts as.</summary>
    private static Principal Me(FunctionDef f) =>
        new($"function:{f.Name}", $"Function {f.Name}", PrincipalKind.Agent, f.ProjectId,
            [new Grant("*", Read: true, Write: true, Delete: true, RequireApproval: f.Approval)]);

    private async Task<string?> RecordAsync(FunctionDef f, string trigger, FunctionResult result, CancellationToken ct)
    {
        try
        {
            var now = Clock.Now();
            var id = Ids.New("run");
            Infrastructure.Telemetry.FunctionRuns.Add(1, new KeyValuePair<string, object?>("trigger", trigger), new KeyValuePair<string, object?>("status", result.Status));
            Infrastructure.Telemetry.FunctionDuration.Record(result.Ms, new KeyValuePair<string, object?>("trigger", trigger));
            db.FunctionRuns.Add(new FunctionRun
            {
                Id = id, ProjectId = f.ProjectId, Function = f.Name, Trigger = trigger, StartedAt = now.AddMilliseconds(-result.Ms),
                Ms = result.Ms, Status = result.Status, StatusCode = result.StatusCode, Logs = result.Logs.Length == 0 ? null : result.Logs, Error = result.Error,
            });
            await db.SaveChangesAsync(ct);
            await db.Functions.Where(x => x.ProjectId == f.ProjectId && x.Name == f.Name)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastRunAt, now).SetProperty(x => x.LastStatus, result.Status), ct);

            // Keep the newest runs only.
            var old = await db.FunctionRuns.Where(r => r.ProjectId == f.ProjectId && r.Function == f.Name).OrderByDescending(r => r.StartedAt).Skip(MaxRuns).Select(r => r.Id).ToListAsync(ct);
            if (old.Count > 0) await db.FunctionRuns.Where(r => old.Contains(r.Id)).ExecuteDeleteAsync(ct);
            return id;
        }
        catch (Exception e) when (e is DbUpdateException or InvalidOperationException)
        {
            log.LogWarning(e, "Could not record a run of function {Function}", f.Name);
            return null;
        }
    }

    // ---------------------------------------------------------------- What the code can reach

    private JsonNode? Host(FunctionDef f, Principal me, string op, JsonNode? args, CancellationToken ct)
    {
        string Need(string key) => args?[key]?.GetValue<string>() is { Length: > 0 } v ? v : throw new ApiError(422, "invalid", $"{op}: '{key}' is required.");
        return op switch
        {
            "list" => List(f.ProjectId, me, Need("table"), args!, ct).GetAwaiter().GetResult(),
            "get" => Get(f.ProjectId, Need("table"), Need("id"), ct).GetAwaiter().GetResult(),
            "write" => Write(f.ProjectId, me, Need("table"), Need("op"), args?["id"]?.GetValue<string>(), args?["data"] as JsonObject, ct).GetAwaiter().GetResult(),
            "sql" => Sql(f.ProjectId, Need("query"), ct).GetAwaiter().GetResult(),
            "fetch" => Fetch(Need("url"), args!, ct).GetAwaiter().GetResult(),
            "publish" => Publish(f.ProjectId, me, Need("topic"), args!, ct).GetAwaiter().GetResult(),
            "enqueue" => Enqueue(f.ProjectId, me, Need("function"), args!, ct).GetAwaiter().GetResult(),
            _ => throw new ApiError(422, "invalid", $"Unknown call '{op}'."),
        };
    }

    private static JsonObject RowJson(RecordDto r) => new()
    {
        ["id"] = r.Id, ["version"] = r.Version, ["updatedAt"] = Clock.Format(r.UpdatedAt), ["updatedBy"] = r.UpdatedBy, ["data"] = r.Data?.DeepClone(),
    };

    private async Task<JsonNode?> List(string projectId, Principal me, string table, JsonNode args, CancellationToken ct)
    {
        var qs = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(StringComparer.Ordinal);
        if (args["filter"]?.GetValue<string>() is { } filter) foreach (var (k, v) in QueryHelpers.ParseQuery(filter.TrimStart('?'))) qs[k] = v;
        if (args["order"]?.GetValue<string>() is { } order) qs["order"] = order;
        var limit = Math.Clamp(args["limit"]?.GetValue<int>() ?? 100, 1, 1000);
        var offset = Math.Max(0, args["offset"]?.GetValue<int>() ?? 0);
        qs["limit"] = limit.ToString();
        var parsed = RestQuery.Parse(new QueryCollection(qs), limit);
        var sort = parsed.Order.Count > 0 ? parsed.Order : [new Sort(QueryService.SeqField, Descending: true)];
        var page = await query.RunAsync(me, projectId, new RecordQuery(table, parsed.Where, sort, offset, parsed.Limit, Count: true), ct);
        return new JsonObject { ["total"] = page.Total, ["rows"] = new JsonArray(page.Rows.Select(r => (JsonNode)RowJson(r)).ToArray()) };
    }

    private async Task<JsonNode?> Get(string projectId, string table, string id, CancellationToken ct)
    {
        var row = await records.GetAsync(projectId, table, id, null, ct);
        return row is null || row.Deleted ? null : RowJson(row);
    }

    private async Task<JsonNode?> Write(string projectId, Principal me, string table, string op, string? id, JsonObject? data, CancellationToken ct)
    {
        if (op is not ("create" or "update" or "delete")) throw new ApiError(422, "invalid", "op is create, update or delete.");
        var outcome = await records.SubmitAsync(me, projectId, new ChangeRequest(table, op, id, data?.DeepClone().AsObject(), null, $"Function {me.Name}"), ct);
        return outcome switch
        {
            WriteOutcome.Applied a => new JsonObject { ["status"] = "applied", ["row"] = RowJson(a.Record) },
            WriteOutcome.Pending p => new JsonObject { ["status"] = "pending_approval", ["proposal"] = p.Proposal.Id },
            WriteOutcome.Conflict c => throw new ApiError(409, "conflict", c.Message),
            WriteOutcome.Invalid i => throw new ApiError(422, "invalid", string.Join(" ", i.Errors)),
            WriteOutcome.NotFound n => throw new ApiError(404, "not_found", n.Message),
            WriteOutcome.Forbidden fb => throw new ApiError(403, "forbidden", fb.Message),
            _ => throw new ApiError(500, "error", "The write did not apply."),
        };
    }

    private async Task<JsonNode?> Enqueue(string projectId, Principal me, string function, JsonNode args, CancellationToken ct)
    {
        DateTime? runAt = args["runAt"]?.GetValue<string>() is { } at
            ? DateTime.Parse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal)
            : null;
        var result = await jobs.EnqueueAsync(me, projectId, new JobBody(function, args["payload"]?.DeepClone(), runAt,
            args["delaySeconds"]?.GetValue<int>(), args["maxAttempts"]?.GetValue<int>(), args["key"]?.GetValue<string>(), $"Function {me.Name}"), ct);
        return result.Job is { } job
            ? new JsonObject { ["status"] = "queued", ["id"] = job.Id, ["runAt"] = Clock.Format(job.RunAt) }
            : new JsonObject { ["status"] = "pending_approval", ["proposal"] = result.Proposal };
    }

    private async Task<JsonNode?> Publish(string projectId, Principal me, string topic, JsonNode args, CancellationToken ct)
    {
        var headers = (args["headers"] as JsonObject)?.Where(h => h.Value is not null).ToDictionary(h => h.Key, h => h.Value!.ToString());
        var item = new Streams.PublishItem(args["key"]?.GetValue<string>(), args["value"]?.DeepClone(), null, headers, args["partition"]?.GetValue<int>());
        var result = await streams.PublishAsync(me, projectId, topic, [item], $"Function {me.Name}", ct);
        return result.Status == "published"
            ? new JsonObject { ["status"] = "published", ["partition"] = result.Offsets![0].Partition, ["offset"] = result.Offsets[0].Offset }
            : new JsonObject { ["status"] = "pending_approval", ["proposal"] = result.Proposal };
    }

    private async Task<JsonNode?> Sql(string projectId, string sql, CancellationToken ct)
    {
        var r = await silver.QueryAsync(projectId, sql, 1000, ct);
        var rows = new JsonArray();
        foreach (var row in r.Rows)
        {
            var o = new JsonObject();
            for (var i = 0; i < r.Columns.Count; i++) o[r.Columns[i].Name] = JsonValue.Create(row[i]) is { } v ? JsonNode.Parse(v.ToJsonString()) : null;
            rows.Add(o);
        }

        return new JsonObject { ["rows"] = rows, ["truncated"] = r.Truncated };
    }

    private async Task<JsonNode?> Fetch(string url, JsonNode args, CancellationToken ct)
    {
        var uri = await A2a.NetworkGuard.CheckAsync(url, options.Value, ct);
        using var message = new HttpRequestMessage(new HttpMethod(args["method"]?.GetValue<string>()?.ToUpperInvariant() ?? "GET"), uri);
        var headers = args["headers"] as JsonObject ?? [];
        string? contentType = null;
        foreach (var (k, v) in headers)
        {
            if (v is null) continue;
            if (string.Equals(k, "content-type", StringComparison.OrdinalIgnoreCase)) { contentType = v.ToString(); continue; }
            message.Headers.TryAddWithoutValidation(k, v.ToString());
        }

        if (args["body"]?.GetValue<string>() is { } body)
        {
            message.Content = new StringContent(body);
            message.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType ?? "text/plain; charset=utf-8");
        }

        using var response = await http.CreateClient(HttpClientName).SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        var buffer = new byte[2 * 1024 * 1024];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = await stream.ReadAsync(buffer.AsMemory(read), ct)) > 0) read += n;
        var answerHeaders = new JsonObject();
        foreach (var h in response.Headers.Concat(response.Content.Headers)) answerHeaders[h.Key.ToLowerInvariant()] = string.Join(", ", h.Value);
        return new JsonObject { ["status"] = (int)response.StatusCode, ["headers"] = answerHeaders, ["body"] = System.Text.Encoding.UTF8.GetString(buffer, 0, read) };
    }
}
