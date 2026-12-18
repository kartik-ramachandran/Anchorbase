using System.Collections.Concurrent;
using System.Net.Http.Json;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Services;

/// <summary>
/// Tells the people who approve: by email, and in Slack or Microsoft Teams when the project has their incoming-webhook
/// addresses. Messages are queued and sent in the background, so nothing waits on a mail server.
/// </summary>
public sealed class Notifier(
    IServiceScopeFactory scopes, ProjectDatabases databases, Accounts.EmailSender email, IHttpClientFactory http, SecretBox secrets,
    IOptions<AnchorOptions> options, ILogger<Notifier> log)
{
    public const string HttpClientName = "notify";

    public sealed record Note(string ProjectId, string Subject, string Text, string View);

    private readonly ConcurrentQueue<Note> _queue = new();

    /// <summary>A message for the project's approvers; <paramref name="view"/> is the studio page it links to.</summary>
    public void Enqueue(string projectId, string subject, string text, string view = "approvals") => _queue.Enqueue(new Note(projectId, subject, text, view));

    /// <summary>Sends what is queued. The governance worker calls it every few seconds; tests call it directly.</summary>
    public async Task<int> FlushAsync(CancellationToken ct)
    {
        var sent = 0;
        while (_queue.TryDequeue(out var note))
        {
            try
            {
                await SendAsync(note, ct);
                sent++;
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Could not send a notification for {Project}", note.ProjectId);
            }
        }

        return sent;
    }

    private async Task SendAsync(Note note, CancellationToken ct)
    {
        await using var db = databases.Open(note.ProjectId);
        var gov = await Governance.LoadAsync(db, note.ProjectId, ct);
        var link = $"{(options.Value.PublicUrl ?? "").TrimEnd('/')}/app?project={Uri.EscapeDataString(note.ProjectId)}#{note.View}";
        var projectName = await db.Projects.AsNoTracking().Where(p => p.Id == note.ProjectId).Select(p => p.Name).FirstOrDefaultAsync(ct) ?? note.ProjectId;

        foreach (var to in await RecipientsAsync(gov, note.ProjectId, ct))
            await email.SendAsync(to, $"{note.Subject} · {projectName}", $"{note.Text}\n\nOpen it in Anchorbase:\n{link}", link, ct);

        var client = http.CreateClient(HttpClientName);
        if (gov.SlackWebhookProtected is { } slack)
            await client.PostAsJsonAsync(secrets.Unprotect(slack), new { text = $"*{note.Subject}* ({projectName})\n{note.Text}\n<{link}|Open in Anchorbase>" }, ct);
        if (gov.TeamsWebhookProtected is { } teams)
            await client.PostAsJsonAsync(secrets.Unprotect(teams), new { text = $"**{note.Subject}** ({projectName})\n\n{note.Text}\n\n[Open in Anchorbase]({link})" }, ct);
    }

    /// <summary>The project's chosen addresses, else its organisation's owners and admins.</summary>
    private async Task<IReadOnlyList<string>> RecipientsAsync(ProjectGovernance gov, string projectId, CancellationToken ct)
    {
        var chosen = Json.Read<List<string>>(gov.NotifyEmailsJson);
        if (chosen.Count > 0) return chosen;
        using var scope = scopes.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDb>();
        var orgId = await control.Directory.AsNoTracking().Where(p => p.ProjectId == projectId).Select(p => p.OrganizationId).FirstOrDefaultAsync(ct);
        if (orgId is null) return [];
        return await (from m in control.Memberships.AsNoTracking()
                      join u in control.Users.AsNoTracking() on m.UserId equals u.Id
                      where m.OrganizationId == orgId && (m.Role == OrgRoles.Owner || m.Role == OrgRoles.Admin)
                      select u.Email).ToListAsync(ct);
    }
}

/// <summary>
/// The background side of governance, on every server (each piece is claimed so it happens once): tells approvers about
/// new proposals, reminds them about old ones, expires stale ones, and runs each project's audit check on its schedule,
/// telling people if it finds anything.
/// </summary>
public sealed class GovernanceWorker(IServiceScopeFactory scopes, ProjectDatabases databases, Notifier notifier, Realtime.ChangeNotifier changes, IOptions<AnchorOptions> options, ILogger<GovernanceWorker> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var every = options.Value.GovernanceWorkerSeconds;
        if (every <= 0) return;
        var lastPass = DateTime.MinValue;
        // New proposals only appear where something was written: most passes look there alone. Reminders, expiry,
        // scheduled checks and backups run on a full pass every few minutes.
        var sweep = new Sweep(Sweep.Default);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), stoppingToken);
                await notifier.FlushAsync(stoppingToken);
                if (Clock.Now() - lastPass >= TimeSpan.FromSeconds(every))
                {
                    lastPass = Clock.Now();
                    if (sweep.Next() is { } since) await NotifyChangedAsync(since, stoppingToken);
                    else await RunOnceAsync(stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception e)
            {
                log.LogWarning(e, "Governance pass failed; trying again shortly");
            }
        }
    }

    /// <summary>Approvers told about new proposals, in the projects changed since a time only.</summary>
    private Task NotifyChangedAsync(DateTime since, CancellationToken ct) =>
        databases.ForEachChangedAsync(changes, since, async db =>
        {
            var fresh = await db.Proposals.AsNoTracking().Where(p => p.Status == ProposalStatus.Pending && p.NotifiedAt == null).ToListAsync(ct);
            foreach (var project in fresh.GroupBy(p => p.ProjectId)) await NotifyNewAsync(db, project.Key, project.ToList(), ct);
        }, ct);

    /// <summary>One pass over every project database. Tests call it directly.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        await databases.ForEachAsync(async db =>
        {
            var now = Clock.Now();
            var pending = await db.Proposals.AsNoTracking().Where(p => p.Status == ProposalStatus.Pending).ToListAsync(ct);
            foreach (var project in pending.GroupBy(p => p.ProjectId))
            {
                var gov = await Governance.LoadAsync(db, project.Key, ct);
                await NotifyNewAsync(db, project.Key, project.Where(p => p.NotifiedAt is null).ToList(), ct);
                if (gov.RemindAfterHours > 0)
                    await RemindAsync(db, project.Key, project.Where(p => p.RemindedAt is null && p.NotifiedAt is not null && p.CreatedAt < now.AddHours(-gov.RemindAfterHours)).ToList(), ct);
                foreach (var stale in project.Where(p => p.ExpiresAt is { } at && at < now)) await ExpireAsync(project.Key, stale.Id, ct);
            }

            // Idempotency keys are kept for a day.
            await db.Idempotency.Where(r => r.CreatedAt < now.Subtract(Infrastructure.Idempotency.KeepFor)).ExecuteDeleteAsync(ct);

            // Every project in this database, with its settings or the defaults (a check a day).
            var saved = await db.Governance.AsNoTracking().ToDictionaryAsync(g => g.ProjectId, ct);
            var backupEvery = options.Value.Backups.EveryHours;
            foreach (var id in await db.Projects.AsNoTracking().Where(p => p.MovedAt == null).Select(p => p.Id).ToListAsync(ct))
            {
                var gov = saved.GetValueOrDefault(id) ?? new ProjectGovernance { ProjectId = id };
                if (!(gov.VerifyEveryHours <= 0 || gov.LastVerifiedAt is { } last && last > now.AddHours(-gov.VerifyEveryHours))) await VerifyAsync(id, ct);
                if (backupEvery > 0 && !(gov.LastBackupAt is { } b && b > now.AddHours(-backupEvery))) await BackupAsync(id, backupEvery, ct);
            }
        }, ct);
    }

    private async Task NotifyNewAsync(AnchorDb db, string projectId, IReadOnlyList<Proposal> fresh, CancellationToken ct)
    {
        if (fresh.Count == 0) return;
        // Claimed by setting NotifiedAt only where it is still unset: one server tells people, not every server.
        var ids = fresh.Select(p => p.Id).ToList();
        var claimed = await db.Proposals.Where(p => ids.Contains(p.Id) && p.NotifiedAt == null).ExecuteUpdateAsync(u => u.SetProperty(p => p.NotifiedAt, Clock.Now()), ct);
        if (claimed == 0) return;
        var lines = fresh.Take(10).Select(p => $"• {p.ProposedByName}: {p.Operation} {p.Collection}/{p.RecordId}" + (p.Reason is null ? "" : $" ({p.Reason})")
            + (p.RequiredApprovals > 1 ? $" — needs {p.RequiredApprovals} approvals" : ""));
        notifier.Enqueue(projectId, fresh.Count == 1 ? "A change is waiting for your approval" : $"{fresh.Count} changes are waiting for your approval",
            string.Join('\n', lines) + (fresh.Count > 10 ? $"\n…and {fresh.Count - 10} more." : ""));
    }

    private async Task RemindAsync(AnchorDb db, string projectId, IReadOnlyList<Proposal> old, CancellationToken ct)
    {
        if (old.Count == 0) return;
        var ids = old.Select(p => p.Id).ToList();
        var claimed = await db.Proposals.Where(p => ids.Contains(p.Id) && p.RemindedAt == null).ExecuteUpdateAsync(u => u.SetProperty(p => p.RemindedAt, Clock.Now()), ct);
        if (claimed == 0) return;
        notifier.Enqueue(projectId, $"Still waiting: {old.Count} change{(old.Count == 1 ? "" : "s")}",
            string.Join('\n', old.Take(10).Select(p => $"• {p.ProposedByName}: {p.Operation} {p.Collection}/{p.RecordId}, since {p.CreatedAt:d MMM HH:mm} UTC")));
    }

    private async Task ExpireAsync(string projectId, string proposalId, CancellationToken ct)
    {
        using var scope = scopes.CreateProjectScope(projectId);
        var writer = scope.ServiceProvider.GetRequiredService<ProjectWriter>();
        await writer.WriteAsync(projectId, async w =>
        {
            var p = await w.Db.Proposals.SingleOrDefaultAsync(x => x.Id == proposalId && x.Status == ProposalStatus.Pending, ct);
            if (p is null) return false;
            p.Status = ProposalStatus.Expired;
            p.DecidedAt = Clock.Now();
            p.DecidedBy = "Anchorbase";
            p.DecisionNote = "Nobody decided it in time.";
            w.Audit(new Actor("anchorbase", "Anchorbase", "system"), "proposal.expired", p.Collection, p.RecordId, detail: p.Id);
            return true;
        }, ct);
    }

    /// <summary>The scheduled backup, claimed first so only one server takes it; a failure is announced.</summary>
    private async Task BackupAsync(string projectId, int everyHours, CancellationToken ct)
    {
        using var scope = scopes.CreateProjectScope(projectId);
        var claimed = await scope.ServiceProvider.GetRequiredService<ProjectWriter>().WriteAsync(projectId, async w =>
        {
            var g = await GovernanceService.TrackedAsync(w, ct);
            if (g.LastBackupAt is { } last && last > Clock.Now().AddHours(-everyHours)) return false;
            g.LastBackupAt = Clock.Now();
            w.MarkChanged();
            return true;
        }, ct);
        if (!claimed) return;
        try
        {
            var made = await scope.ServiceProvider.GetRequiredService<BackupService>().CreateAsync(projectId, "Anchorbase (scheduled)", ct);
            if (made.Valid != true) notifier.Enqueue(projectId, "A backup did not check out", made.Problem ?? "The backup could not be verified.", "settings");
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Backing up {Project} failed", projectId);
            notifier.Enqueue(projectId, "A backup failed", e.Message, "settings");
        }
    }

    /// <summary>The scheduled audit check. Its result is kept in the project's settings and its log; problems are announced.</summary>
    private async Task VerifyAsync(string projectId, CancellationToken ct)
    {
        using var scope = scopes.CreateProjectScope(projectId);
        var writer = scope.ServiceProvider.GetRequiredService<ProjectWriter>();
        // Claimed first (a short write that moves the time on), so only one server runs a project's check.
        // The checkpoint the quick check starts from, read with the claim: (seq, hash, whether a full check is due).
        var claimed = await writer.WriteAsync(projectId, async w =>
        {
            var g = await GovernanceService.TrackedAsync(w, ct);
            if (g.LastVerifiedAt is { } last && last > Clock.Now().AddHours(-g.VerifyEveryHours)) return null;
            g.LastVerifiedAt = Clock.Now();
            w.MarkChanged();
            var full = g.LastVerifyValid != true || g.LastVerifiedSeq == 0 || g.LastVerifiedHash is null
                       || g.LastFullVerifiedAt is not { } f || f < Clock.Now().AddDays(-Math.Max(1, g.FullVerifyEveryDays));
            return (Seq: g.LastVerifiedSeq, Hash: g.LastVerifiedHash, Full: full) as (long Seq, string? Hash, bool Full)?;
        }, ct);
        if (claimed is not { } from) return;

        // A full check (the whole log and every row) now and then; in between, only what was written since the last one.
        var integrity = scope.ServiceProvider.GetRequiredService<IntegrityService>();
        var result = from.Full
            ? await integrity.CheckAsync(projectId, ct)
            : await integrity.CheckSinceAsync(projectId, from.Seq, from.Hash!, ct);
        await writer.WriteAsync(projectId, async w =>
        {
            var g = await GovernanceService.TrackedAsync(w, ct);
            g.LastVerifiedSeq = result.Entries;
            g.LastVerifiedHash = result.Head;
            g.LastVerifyValid = result.Valid;
            if (from.Full && result.Valid) g.LastFullVerifiedAt = Clock.Now();
            var kind = from.Full ? "Full check" : $"Entries since {from.Seq}";
            w.Audit(new Actor("anchorbase", "Anchorbase", "system"), "audit.checked",
                detail: result.Valid ? $"{kind}: all accounted for, {result.Entries} entries, head {result.Head[..16]}…" : $"{kind}: problems found: {result.Problem ?? $"{result.Rows?.Problems.Count} rows do not match the log"}");
            return true;
        }, ct);
        Infrastructure.Telemetry.AuditChecks.Add(1, new KeyValuePair<string, object?>("result", result.Valid ? "valid" : "problem"),
            new KeyValuePair<string, object?>("kind", from.Full ? "full" : "since_last"));
        if (!result.Valid)
        {
            notifier.Enqueue(projectId, "The audit check found a problem",
                result.Problem ?? string.Join('\n', (result.Rows?.Problems ?? []).Take(10).Select(p => $"• {p.Collection}/{p.Id}: {p.Problem}")), "audit");
            return;
        }

        // Checked and sound: sign the head and publish it where the database cannot reach.
        try { await scope.ServiceProvider.GetRequiredService<AnchorService>().PublishAsync(projectId, ct); }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Could not publish the audit anchor for {Project}", projectId);
        }
    }
}
