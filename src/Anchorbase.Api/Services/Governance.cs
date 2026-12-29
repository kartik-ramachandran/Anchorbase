using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>
/// One approval policy. The first policy that matches a change decides it, before the grant's own "needs approval":
/// auto (apply it), require (a person approves), two_people (two different people approve) or deny (refuse it).
/// Owners and project admins are never held by policies. Example: on "customers", an update that raises credit_limit
/// by more than 20 percent needs two people. StopIfChanged names fields of the rows a change points at ("customer.status",
/// or "customer.*"): if one changes while the proposal waits, it can no longer be approved. Unlike the action, that
/// holds for every policy that matches, not just the first.
/// </summary>
public sealed record ApprovalPolicy(
    string Name,
    string Table = "*",
    string? Operation = null,
    string? Who = null,
    IReadOnlyList<PolicyCondition>? When = null,
    string Action = "require",
    string? Message = null,
    IReadOnlyList<string>? StopIfChanged = null);

/// <summary>
/// A test on the change. Op: eq, neq, gt, gte, lt, lte, in, contains, changed (the change sets this field to something
/// new), increases_by (the number rises by more than Value), increases_by_pct (by more than Value percent).
/// </summary>
public sealed record PolicyCondition(string Field, string Op, JsonNode? Value = null);

/// <summary>What a write does after policies and grants: apply, propose (with how many approvals), or deny.</summary>
public sealed record WriteDecision(string Mode, int RequiredApprovals = 1, string? Policy = null, string? Message = null)
{
    public static readonly WriteDecision Apply = new("apply");
    public static WriteDecision Propose(int required = 1, string? policy = null) => new("propose", required, policy);
}

public sealed record GovernanceDto(
    IReadOnlyList<ApprovalPolicy> Policies, bool ApprovalsByPeopleOnly, bool RequireStrongAuthToApprove, int ProposalLifetimeHours,
    int RemindAfterHours, IReadOnlyList<string> NotifyEmails, bool Slack, bool Teams, DateTime? AgentsPausedAt, string? AgentsPausedBy,
    int PauseAgentAbovePerMinute, int VerifyEveryHours, DateTime? LastVerifiedAt, long LastVerifiedSeq, bool? LastVerifyValid,
    DateTime UpdatedAt, string UpdatedBy)
{
    public int FullVerifyEveryDays { get; init; } = 7;
    public DateTime? LastFullVerifiedAt { get; init; }
}

public sealed record GovernanceBody(
    List<ApprovalPolicy>? Policies, bool? ApprovalsByPeopleOnly, bool? RequireStrongAuthToApprove, int? ProposalLifetimeHours,
    int? RemindAfterHours, List<string>? NotifyEmails, string? SlackWebhook, string? TeamsWebhook, int? PauseAgentAbovePerMinute,
    int? VerifyEveryHours, int? FullVerifyEveryDays = null);

public static class Governance
{
    public static readonly string[] Actions = ["auto", "require", "two_people", "deny"];
    public static readonly string[] Ops = ["eq", "neq", "gt", "gte", "lt", "lte", "in", "contains", "changed", "increases_by", "increases_by_pct"];

    /// <summary>The project's settings, or the defaults when none were saved.</summary>
    public static async Task<ProjectGovernance> LoadAsync(AnchorDb db, string projectId, CancellationToken ct) =>
        db.Governance.Local.FirstOrDefault(g => g.ProjectId == projectId)
        ?? await db.Governance.AsNoTracking().SingleOrDefaultAsync(g => g.ProjectId == projectId, ct)
        ?? new ProjectGovernance { ProjectId = projectId };

    public static IReadOnlyList<ApprovalPolicy> Policies(ProjectGovernance g) => Json.Read<List<ApprovalPolicy>>(g.PoliciesJson);

    /// <summary>
    /// Decides a write: the first matching policy, else the grant. Owners are never held. A policy can hold a change the
    /// grant would let through, let through one the grant would hold, ask for two approvers, or refuse it outright.
    /// </summary>
    public static WriteDecision Decide(ProjectGovernance g, Principal who, ChangeRequest req, JsonObject? existing, JsonObject? final)
    {
        var fallback = who.NeedsApproval(req.Collection) ? WriteDecision.Propose() : WriteDecision.Apply;
        if (who.IsOwner) return fallback;
        foreach (var p in Policies(g))
        {
            if (!Matches(p, who, req, existing, final)) continue;
            return p.Action switch
            {
                "auto" => WriteDecision.Apply with { Policy = p.Name },
                "two_people" => WriteDecision.Propose(2, p.Name),
                "deny" => new WriteDecision("deny", Policy: p.Name, Message: p.Message ?? $"The policy '{p.Name}' does not allow this change."),
                _ => WriteDecision.Propose(1, p.Name),
            };
        }

        return fallback;
    }

    /// <summary>The parent fields that end this proposal if they change, from every policy that matches it.</summary>
    public static List<(string Field, string Parent, string Policy)> StopFields(ProjectGovernance g, Principal who, ChangeRequest req, JsonObject? existing, JsonObject? final) =>
        Policies(g).Where(p => p.StopIfChanged is { Count: > 0 } && Matches(p, who, req, existing, final))
            .SelectMany(p => p.StopIfChanged!.Select(s => (s[..s.IndexOf('.')], s[(s.IndexOf('.') + 1)..], p.Name))).ToList();

    /// <summary>Checks the fields policies name on referenced rows exist, so a misspelt one is refused, not silently ignored.</summary>
    public static void CheckStops(IEnumerable<ApprovalPolicy> policies, IReadOnlyList<CollectionDef> tables)
    {
        var fields = tables.ToDictionary(t => t.Name, t => Json.Read<List<FieldDef>>(t.FieldsJson));
        foreach (var p in policies)
        foreach (var s in p.StopIfChanged ?? [])
        {
            var (field, parent) = (s[..s.IndexOf('.')], s[(s.IndexOf('.') + 1)..]);
            var known = fields.Where(t => OnTable(p, t.Key)).SelectMany(t => t.Value).Where(f => f.Name == field && f.References is not null)
                .Any(f => parent == "*" || (fields.TryGetValue(f.References!, out var target) && target.Any(x => x.Name == parent)));
            if (!known)
                throw new ApiError(422, "invalid", $"Policy '{p.Name}': '{s}' is not a field of a row that '{p.Table}' points at. Use a reference field, a dot, and a field of the table it references (customer.status), or customer.* for any.");
        }
    }

    private static bool OnTable(ApprovalPolicy p, string table) =>
        p.Table == "*" || string.Equals(p.Table, table, StringComparison.Ordinal)
        || (p.Table.EndsWith(".*", StringComparison.Ordinal) && table.StartsWith(p.Table[..^1], StringComparison.Ordinal));

    private static bool Matches(ApprovalPolicy p, Principal who, ChangeRequest req, JsonObject? existing, JsonObject? final)
    {
        if (!OnTable(p, req.Collection)) return false;
        if (p.Operation is { } op && !op.Split(',', StringSplitOptions.TrimEntries).Contains(req.Operation)) return false;
        if (p.Who is { } w && w switch
            {
                "agents" => !who.IsAgent,
                "people" => !who.IsPerson,
                "app_users" => who.Kind != PrincipalKind.AppUser,
                _ => false,
            }) return false;
        return (p.When ?? []).All(c => Holds(c, req, existing, final));
    }

    private static bool Holds(PolicyCondition c, ChangeRequest req, JsonObject? existing, JsonObject? final)
    {
        var now = (final ?? existing)?[c.Field];
        var before = existing?[c.Field];
        switch (c.Op)
        {
            case "changed":
                return req.Data?.ContainsKey(c.Field) == true && !JsonNode.DeepEquals(before, req.Data[c.Field]);
            case "increases_by" or "increases_by_pct":
                if (Number(now) is not { } after || Number(c.Value) is not { } limit) return false;
                var start = Number(before) ?? 0m;
                if (after <= start) return false;
                return c.Op == "increases_by" ? after - start > limit : start == 0 ? after > 0 : (after - start) / Math.Abs(start) * 100m > limit;
            case "in":
                return c.Value is JsonArray list && list.Any(v => Same(now, v));
            case "contains":
                return now is not null && Text(now).Contains(Text(c.Value), StringComparison.OrdinalIgnoreCase);
            case "eq": return Same(now, c.Value);
            case "neq": return !Same(now, c.Value);
        }

        if (Number(now) is { } a && Number(c.Value) is { } b)
            return c.Op switch { "gt" => a > b, "gte" => a >= b, "lt" => a < b, "lte" => a <= b, _ => false };
        var cmp = string.CompareOrdinal(Text(now), Text(c.Value));
        return now is not null && c.Op switch { "gt" => cmp > 0, "gte" => cmp >= 0, "lt" => cmp < 0, "lte" => cmp <= 0, _ => false };
    }

    private static bool Same(JsonNode? a, JsonNode? b) =>
        Number(a) is { } x && Number(b) is { } y ? x == y : string.Equals(Text(a), Text(b), StringComparison.Ordinal);

    private static decimal? Number(JsonNode? n) => n switch
    {
        JsonValue v when v.GetValueKind() == JsonValueKind.Number => v.GetValue<decimal>(),
        JsonValue v when v.GetValueKind() == JsonValueKind.String && decimal.TryParse(v.GetValue<string>(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };

    private static string Text(JsonNode? n) => n switch
    {
        null => "",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => v.GetValue<string>(),
        _ => n.ToJsonString(),
    };

    /// <summary>Checks policies someone is saving, so a typo cannot silently let changes through.</summary>
    public static List<ApprovalPolicy> Clean(IEnumerable<ApprovalPolicy> policies)
    {
        var list = new List<ApprovalPolicy>();
        foreach (var p in policies)
        {
            if (string.IsNullOrWhiteSpace(p.Name)) throw new ApiError(422, "invalid", "Every policy needs a name.");
            if (!Actions.Contains(p.Action)) throw new ApiError(422, "invalid", $"Policy '{p.Name}': action is auto, require, two_people or deny.");
            if (p.Operation is { } op && op.Split(',', StringSplitOptions.TrimEntries).Any(o => o is not ("create" or "update" or "delete")))
                throw new ApiError(422, "invalid", $"Policy '{p.Name}': operation is create, update, delete, or several of them.");
            if (p.Who is not (null or "agents" or "people" or "app_users")) throw new ApiError(422, "invalid", $"Policy '{p.Name}': who is agents, people or app_users.");
            foreach (var c in p.When ?? [])
            {
                if (string.IsNullOrWhiteSpace(c.Field)) throw new ApiError(422, "invalid", $"Policy '{p.Name}': a condition needs a field.");
                if (!Ops.Contains(c.Op)) throw new ApiError(422, "invalid", $"Policy '{p.Name}': '{c.Op}' is not a condition. Use {string.Join(", ", Ops)}.");
            }

            var stops = (p.StopIfChanged ?? []).Select(s => s.Trim()).Where(s => s.Length > 0).Distinct().ToList();
            if (stops.FirstOrDefault(s => s.IndexOf('.') is var dot && (dot < 1 || dot == s.Length - 1)) is { } odd)
                throw new ApiError(422, "invalid", $"Policy '{p.Name}': '{odd}' should be a reference field, a dot, and a field of the row it points at, such as customer.status.");
            list.Add(p with { Name = p.Name.Trim(), Table = string.IsNullOrWhiteSpace(p.Table) ? "*" : p.Table.Trim(), StopIfChanged = stops.Count == 0 ? null : stops });
        }

        if (list.Select(p => p.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != list.Count)
            throw new ApiError(422, "invalid", "Two policies have the same name.");
        return list;
    }
}

/// <summary>Reads and changes a project's governance settings. Owners and project admins only; every change audited.</summary>
public sealed class GovernanceService(AnchorDb db, ProjectWriter writer, SecretBox secrets)
{
    public async Task<GovernanceDto> GetAsync(Principal p, string projectId, CancellationToken ct)
    {
        if (!p.IsOwner && !p.CanApprove) throw new ApiError(403, "forbidden", "Only people who approve changes can see how they are governed.");
        return Dto(await Governance.LoadAsync(db, projectId, ct));
    }

    public static GovernanceDto Dto(ProjectGovernance g) => new(
        Governance.Policies(g), g.ApprovalsByPeopleOnly, g.RequireStrongAuthToApprove, g.ProposalLifetimeHours, g.RemindAfterHours,
        Json.Read<List<string>>(g.NotifyEmailsJson), g.SlackWebhookProtected is not null, g.TeamsWebhookProtected is not null,
        g.AgentsPausedAt, g.AgentsPausedBy, g.PauseAgentAbovePerMinute, g.VerifyEveryHours, g.LastVerifiedAt, g.LastVerifiedSeq,
        g.LastVerifyValid, g.UpdatedAt, g.UpdatedBy) { FullVerifyEveryDays = g.FullVerifyEveryDays, LastFullVerifiedAt = g.LastFullVerifiedAt };

    public Task<GovernanceDto> UpdateAsync(Principal p, string projectId, GovernanceBody body, CancellationToken ct)
    {
        if (!p.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin changes how changes are governed.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var g = await TrackedAsync(scope, ct);
            var before = Json.Write(Dto(g));
            if (body.Policies is not null)
            {
                var policies = Governance.Clean(body.Policies);
                if (policies.Any(x => x.StopIfChanged is not null))
                    Governance.CheckStops(policies, await scope.Db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).ToListAsync(ct));
                g.PoliciesJson = Json.Write(policies);
            }
            if (body.ApprovalsByPeopleOnly is { } people) g.ApprovalsByPeopleOnly = people;
            if (body.RequireStrongAuthToApprove is { } strong) g.RequireStrongAuthToApprove = strong;
            if (body.ProposalLifetimeHours is { } life) g.ProposalLifetimeHours = Math.Clamp(life, 0, 24 * 365);
            if (body.RemindAfterHours is { } remind) g.RemindAfterHours = Math.Clamp(remind, 0, 24 * 90);
            if (body.PauseAgentAbovePerMinute is { } rate) g.PauseAgentAbovePerMinute = Math.Max(0, rate);
            if (body.VerifyEveryHours is { } verify) g.VerifyEveryHours = Math.Clamp(verify, 0, 24 * 30);
            if (body.FullVerifyEveryDays is { } full) g.FullVerifyEveryDays = Math.Clamp(full, 1, 90);
            if (body.NotifyEmails is not null)
            {
                var emails = body.NotifyEmails.Select(e => e.Trim().ToLowerInvariant()).Where(e => e.Length > 0).Distinct().ToList();
                if (emails.Any(e => !e.Contains('@'))) throw new ApiError(422, "invalid", "Notification addresses must be email addresses.");
                g.NotifyEmailsJson = Json.Write(emails);
            }

            if (body.SlackWebhook is not null) g.SlackWebhookProtected = await WebhookUrlAsync(body.SlackWebhook, "Slack", ct);
            if (body.TeamsWebhook is not null) g.TeamsWebhookProtected = await WebhookUrlAsync(body.TeamsWebhook, "Teams", ct);
            g.UpdatedAt = Clock.Now();
            g.UpdatedBy = p.Name;
            var after = Dto(g);
            scope.Audit(p.Actor, "governance.updated", before: before, after: Json.Write(after));
            return after;
        }, ct);
    }

    private async Task<string?> WebhookUrlAsync(string url, string what, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new ApiError(422, "invalid", $"The {what} address must be an https URL (an incoming webhook).");
        await Task.CompletedTask;
        _ = ct;
        return secrets.Protect(uri.ToString());
    }

    /// <summary>The kill switch: every agent key in the project is refused until someone turns it off.</summary>
    public Task<GovernanceDto> PauseAgentsAsync(Principal p, string projectId, bool pause, CancellationToken ct)
    {
        if (!p.IsOwner && !p.CanApprove && p.Kind != PrincipalKind.Admin) throw new ApiError(403, "forbidden", "Only people who approve changes can pause agents.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var g = await TrackedAsync(scope, ct);
            g.AgentsPausedAt = pause ? Clock.Now() : null;
            g.AgentsPausedBy = pause ? p.Name : null;
            g.UpdatedAt = Clock.Now();
            g.UpdatedBy = p.Name;
            scope.Audit(p.Actor, pause ? "agents.paused" : "agents.resumed");
            return Dto(g);
        }, ct);
    }

    public static async Task<ProjectGovernance> TrackedAsync(WriteScope scope, CancellationToken ct)
    {
        var g = await scope.Db.Governance.SingleOrDefaultAsync(x => x.ProjectId == scope.Project.Id, ct);
        if (g is not null) return g;
        g = new ProjectGovernance { ProjectId = scope.Project.Id, UpdatedAt = Clock.Now() };
        scope.Db.Governance.Add(g);
        return g;
    }
}

/// <summary>
/// Counts each agent key's changes, per minute and per day, on this server: to hold a key to its daily budget, and to
/// pause one that suddenly makes far more changes than usual. The daily count is refreshed from the audit log every
/// minute, so several servers stay roughly in step.
/// </summary>
public sealed class KeyMeter
{
    private sealed class Counts
    {
        public long Minute;
        public int InMinute;
        public DateOnly Day;
        public int Today;
        public DateTime SeededAt;
    }

    private readonly ConcurrentDictionary<string, Counts> _keys = new();

    /// <summary>Records one change by a key and returns its counts: this minute, and today (seeding today's from the log when stale).</summary>
    public async Task<(int ThisMinute, int Today)> CountAsync(AnchorDb db, string projectId, string keyId, CancellationToken ct)
    {
        var now = Clock.Now();
        var c = _keys.GetOrAdd(keyId, _ => new Counts());
        var day = DateOnly.FromDateTime(now);
        if (c.Day != day || now - c.SeededAt > TimeSpan.FromMinutes(1))
        {
            var start = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            var count = await db.AuditEntries.AsNoTracking().CountAsync(e => e.ProjectId == projectId && e.ActorId == keyId && e.At >= start
                && (e.Action.StartsWith("record.") || e.Action == "proposal.created"), ct);
            lock (c)
            {
                c.Day = day;
                c.Today = count;
                c.SeededAt = now;
            }
        }

        lock (c)
        {
            var minute = now.Ticks / TimeSpan.TicksPerMinute;
            if (c.Minute != minute) { c.Minute = minute; c.InMinute = 0; }
            c.InMinute++;
            c.Today++;
            return (c.InMinute, c.Today);
        }
    }

    public void Forget(string keyId) => _keys.TryRemove(keyId, out _);
}
