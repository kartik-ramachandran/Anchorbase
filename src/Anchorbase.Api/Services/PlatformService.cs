using System.Reflection;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Services;

public sealed record PlatformProjectDto(
    string Id, string Name, string Region, DateTime CreatedAt, string? OrganizationId, string? OrganizationName,
    string Placement, string PlacementStatus, string? Server, long Rows, long StorageBytes, int Tables, int Keys, int AgentKeys,
    int PausedKeys, int PendingProposals, long AuditEntries, DateTime? LastActivityAt, DateTime? AgentsPausedAt, string? AgentsPausedBy,
    DateTime? LastVerifiedAt, string? BranchOf, string? BranchName, DateTime? MovedAt);

public sealed record PlatformKeyDto(
    string Id, string Name, string Kind, string Prefix, DateTime CreatedAt, DateTime? ExpiresAt, DateTime? PausedAt, string? PausedReason,
    DateTime? LastUsedAt, int? WritesPerDay);

public sealed record PlatformOrgDto(
    string Id, string Name, string Slug, DateTime CreatedAt, int Members, int Projects, bool SsoEnabled, bool SsoEnforced,
    IReadOnlyList<string> VerifiedDomains, IReadOnlyList<string>? AllowedRegions, int? MaxProjects, long? MaxRowsPerProject, long? MaxStorageBytesPerProject);

public sealed record PlatformUserDto(
    string Id, string Email, string Name, DateTime CreatedAt, DateTime? LastLoginAt, bool EmailVerified, bool MfaEnabled, bool HasPassword,
    DateTime? LockedUntil, DateTime? SuspendedAt, string? SuspendedReason, int Sessions, bool PlatformAdmin,
    IReadOnlyList<PlatformMembershipDto> Organizations);

public sealed record PlatformMembershipDto(string OrganizationId, string Name, string Role);

public sealed record PlatformSessionDto(string Method, DateTime CreatedAt, DateTime ExpiresAt, string? UserAgent);

public sealed record PlatformAuditDto(long Id, DateTime At, string ActorName, string Action, string? Target, string? Detail, string? Ip);

/// <summary>
/// The admin dashboard's view of the platform: every project in this region with its size and state, every
/// organisation and person, and the controls to run them. It reads counts, names and settings, never rows, files or
/// audit entries, so running the platform never means seeing a customer's data.
/// </summary>
public sealed class PlatformService(
    ProjectDatabases databases, ControlDb control, AdminService admin, GovernanceService governance, BackupService backups, BackupStore backupStore,
    IntegrityService integrity, Regions.RegionMover projects, IOptions<AnchorOptions> options, Microsoft.Extensions.Caching.Memory.IMemoryCache cache, IServiceScopeFactory scopes)
{
    private static readonly DateTime Started = DateTime.UtcNow;

    public async Task<object> OverviewAsync(CancellationToken ct)
    {
        var o = options.Value;
        var list = await ProjectsAsync(null, ct);
        var now = Clock.Now();
        return new
        {
            region = o.Region,
            regions = new[] { o.Region }.Concat(o.Regions.Keys).Distinct(StringComparer.OrdinalIgnoreCase),
            version = typeof(PlatformService).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion?.Split('+')[0] ?? "dev",
            database = databases.OnPostgres ? "postgresql" : "sqlite",
            startedAt = Started,
            projects = list.Count(p => p.MovedAt is null),
            organizations = await control.Organizations.CountAsync(ct),
            people = await control.Users.CountAsync(ct),
            suspended = await control.Users.CountAsync(u => u.SuspendedAt != null, ct),
            signedIn = await control.Sessions.Where(s => s.ExpiresAt > now).Select(s => s.UserId).Distinct().CountAsync(ct),
            rows = list.Sum(p => p.Rows),
            storageBytes = list.Sum(p => p.StorageBytes),
            agentKeys = list.Sum(p => p.AgentKeys),
            pausedKeys = list.Sum(p => p.PausedKeys),
            pendingProposals = list.Sum(p => p.PendingProposals),
            projectsWithAgentsPaused = list.Count(p => p.AgentsPausedAt is not null),
            servers = await ServerCountAsync(ct),
            backups = new { on = backupStore.On, everyHours = o.Backups.EveryHours, keepDays = o.Backups.KeepDays },
            platformAdmins = o.PlatformAdmins.Count,
            strongSignIn = o.PlatformAdminsNeedStrongSignIn,
        };
    }

    private async Task<int> ServerCountAsync(CancellationToken ct)
    {
        await using var home = databases.OpenHome();
        return await home.DatabaseServers.CountAsync(ct);
    }

    // ---------------------------------------------------------------- Projects

    /// <summary>Every project whose data is in this region, from every database it may live in, with its size and state.</summary>
    public async Task<IReadOnlyList<PlatformProjectDto>> ProjectsAsync(string? search, CancellationToken ct)
    {
        Dictionary<string, ProjectPlacement> placements;
        await using (var home = databases.OpenHome())
            placements = await home.ProjectPlacements.AsNoTracking().ToDictionaryAsync(p => p.ProjectId, ct);
        var orgs = await control.Organizations.AsNoTracking().ToDictionaryAsync(o => o.Id, o => o.Name, ct);

        var found = new List<PlatformProjectDto>();
        await databases.ForEachAsync(async db =>
        {
            var here = await db.Projects.AsNoTracking().ToListAsync(ct);
            if (here.Count == 0) return;
            var ids = here.Select(p => p.Id).ToList();
            var rows = await db.Records.Where(r => ids.Contains(r.ProjectId) && !r.Deleted && !r.Collection.StartsWith("~"))
                .GroupBy(r => r.ProjectId).Select(g => new { g.Key, Count = g.LongCount() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
            var bytes = await db.Files.Where(f => ids.Contains(f.ProjectId)).GroupBy(f => f.ProjectId)
                .Select(g => new { g.Key, Sum = g.Sum(f => f.Size) }).ToDictionaryAsync(g => g.Key, g => g.Sum, ct);
            var tables = await db.Collections.Where(c => ids.Contains(c.ProjectId)).GroupBy(c => c.ProjectId)
                .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
            var keys = await db.ApiKeys.AsNoTracking().Where(k => ids.Contains(k.ProjectId) && k.RevokedAt == null)
                .Select(k => new { k.ProjectId, k.Kind, Paused = k.PausedAt != null }).ToListAsync(ct);
            var pending = await db.Proposals.Where(p => ids.Contains(p.ProjectId) && p.Status == ProposalStatus.Pending)
                .GroupBy(p => p.ProjectId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
            var last = await db.AuditEntries.Where(e => ids.Contains(e.ProjectId)).GroupBy(e => e.ProjectId)
                .Select(g => new { g.Key, At = g.Max(e => e.At) }).ToDictionaryAsync(g => g.Key, g => (DateTime?)g.At, ct);
            var gov = await db.Governance.AsNoTracking().Where(g => ids.Contains(g.ProjectId)).ToDictionaryAsync(g => g.ProjectId, ct);

            var dtos = here.Select(p =>
            {
                placements.TryGetValue(p.Id, out var place);
                gov.TryGetValue(p.Id, out var g);
                var mine = keys.Where(k => k.ProjectId == p.Id).ToList();
                return new PlatformProjectDto(
                    p.Id, p.Name, p.Region, p.CreatedAt, p.OrganizationId, p.OrganizationId is { } o ? orgs.GetValueOrDefault(o) : null,
                    place?.Kind ?? "shared", place?.Status ?? "ready", place?.Kind == "dedicated" ? place.Detail : null,
                    rows.GetValueOrDefault(p.Id), bytes.GetValueOrDefault(p.Id), tables.GetValueOrDefault(p.Id),
                    mine.Count, mine.Count(k => k.Kind != "owner"), mine.Count(k => k.Paused), pending.GetValueOrDefault(p.Id),
                    p.LastSeq, last.GetValueOrDefault(p.Id), g?.AgentsPausedAt, g?.AgentsPausedBy, g?.LastVerifiedAt,
                    p.BranchOf, p.BranchName, p.MovedAt);
            });
            lock (found) found.AddRange(dtos);
        }, ct);

        var q = search?.Trim();
        return found
            .GroupBy(p => p.Id).Select(g => g.OrderBy(p => p.MovedAt is null ? 0 : 1).First()) // A forwarding stub and the project: the project.
            .Where(p => string.IsNullOrEmpty(q) || p.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || p.Id.Contains(q, StringComparison.OrdinalIgnoreCase)
                        || (p.OrganizationName?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false))
            .OrderByDescending(p => p.LastActivityAt ?? p.CreatedAt).ToList();
    }

    public async Task<object> ProjectAsync(string projectId, CancellationToken ct)
    {
        var project = (await ProjectsAsync(null, ct)).FirstOrDefault(p => p.Id == projectId)
                      ?? throw new ApiError(404, "not_found", "No such project in this region.");
        await using var db = databases.Open(projectId);
        var keys = await db.ApiKeys.AsNoTracking().Where(k => k.ProjectId == projectId && k.RevokedAt == null).OrderBy(k => k.Kind).ThenBy(k => k.Name)
            .Select(k => new PlatformKeyDto(k.Id, k.Name, k.Kind, k.Prefix, k.CreatedAt, k.ExpiresAt, k.PausedAt, k.PausedReason, k.LastUsedAt, k.WritesPerDay))
            .ToListAsync(ct);
        var people = await control.ProjectMembers.AsNoTracking().CountAsync(m => m.ProjectId == projectId, ct);
        IReadOnlyList<BackupDto> taken = backupStore.On ? await backups.ListAsync(projectId, ct) : [];
        return new { project, keys, people, backups = taken, backupsOn = backupStore.On };
    }

    /// <summary>The emergency stop for one project: every agent key refused until someone resumes them. Logged in the project too.</summary>
    public async Task<object> PauseAgentsAsync(HttpContext http, Principal who, string projectId, bool pause, CancellationToken ct)
    {
        var dto = await governance.PauseAgentsAsync(who, projectId, pause, ct);
        cache.Remove($"agents-paused:{projectId}"); // Takes effect at once on this server; on others within seconds.
        PlatformAdmin.Log(control, http, who, pause ? "project.agents_paused" : "project.agents_resumed", projectId);
        await control.SaveChangesAsync(ct);
        return dto;
    }

    /// <summary>Stops every agent in every project in this region at once (or lets them all go again).</summary>
    public async Task<object> PauseAllAgentsAsync(HttpContext http, Principal who, bool pause, CancellationToken ct)
    {
        var changed = 0;
        foreach (var p in await ProjectsAsync(null, ct))
        {
            if (p.MovedAt is not null || (p.AgentsPausedAt is not null) == pause) continue;
            using (var scope = scopes.CreateProjectScope(p.Id)) // Each project's own database.
                await scope.ServiceProvider.GetRequiredService<GovernanceService>().PauseAgentsAsync(who, p.Id, pause, ct);
            cache.Remove($"agents-paused:{p.Id}");
            changed++;
        }

        PlatformAdmin.Log(control, http, who, pause ? "platform.agents_paused" : "platform.agents_resumed", options.Value.Region, $"{changed} project(s)");
        await control.SaveChangesAsync(ct);
        return new { changed, paused = pause };
    }

    public async Task<object> PauseKeyAsync(HttpContext http, Principal who, string projectId, string keyId, bool pause, string? reason, CancellationToken ct)
    {
        var dto = await admin.PauseKeyAsync(who, projectId, keyId, pause, string.IsNullOrWhiteSpace(reason) ? (pause ? "Paused by the platform admin." : null) : reason, ct);
        PlatformAdmin.Log(control, http, who, pause ? "key.paused" : "key.resumed", projectId, keyId);
        await control.SaveChangesAsync(ct);
        return dto;
    }

    /// <summary>Checks the project's audit chain end to end. Says whether it holds and where it breaks, not what it holds.</summary>
    public async Task<object> VerifyAsync(HttpContext http, Principal who, string projectId, CancellationToken ct)
    {
        var result = await integrity.CheckAsync(projectId, ct);
        PlatformAdmin.Log(control, http, who, "project.verified", projectId, result.Valid ? "valid" : "broken");
        await control.SaveChangesAsync(ct);
        return new { result.Valid, result.Entries, result.Problem, result.BrokenAtSeq };
    }

    public async Task<BackupDto> BackupAsync(HttpContext http, Principal who, string projectId, CancellationToken ct)
    {
        var dto = await backups.CreateAsync(projectId, who.Name, ct);
        PlatformAdmin.Log(control, http, who, "project.backed_up", projectId, dto.Key);
        await control.SaveChangesAsync(ct);
        return dto;
    }

    public async Task DeleteProjectAsync(HttpContext http, Principal who, string projectId, string? confirm, CancellationToken ct)
    {
        await projects.DeleteProjectAsync(who, projectId, confirm, ct);
        PlatformAdmin.Log(control, http, who, "project.deleted", projectId, confirm);
        await control.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- Organisations

    public async Task<IReadOnlyList<PlatformOrgDto>> OrgsAsync(string? search, CancellationToken ct)
    {
        var members = await control.Memberships.GroupBy(m => m.OrganizationId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var projectCounts = await control.Directory.Where(d => d.OrganizationId != null).GroupBy(d => d.OrganizationId!)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var q = search?.Trim();
        return (await control.Organizations.AsNoTracking().OrderBy(o => o.Name).ToListAsync(ct))
            .Where(o => string.IsNullOrEmpty(q) || o.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || o.Slug.Contains(q, StringComparison.OrdinalIgnoreCase))
            .Select(o => new PlatformOrgDto(o.Id, o.Name, o.Slug, o.CreatedAt, members.GetValueOrDefault(o.Id), projectCounts.GetValueOrDefault(o.Id),
                o.SsoEnabled, o.SsoEnforced, Accounts.OrgDto.Verified(o), QuotaService.Allowed(o), o.MaxProjects, o.MaxRowsPerProject, o.MaxStorageBytesPerProject))
            .ToList();
    }

    public async Task<object> OrgAsync(string orgId, CancellationToken ct)
    {
        var org = (await OrgsAsync(null, ct)).FirstOrDefault(o => o.Id == orgId) ?? throw new ApiError(404, "not_found", "No such organisation.");
        var people = await (from m in control.Memberships.AsNoTracking()
                            join u in control.Users.AsNoTracking() on m.UserId equals u.Id
                            where m.OrganizationId == orgId
                            orderby u.Email
                            select new { u.Id, u.Email, u.Name, m.Role, u.LastLoginAt, u.SuspendedAt }).ToListAsync(ct);
        var projectList = await control.Directory.AsNoTracking().Where(d => d.OrganizationId == orgId).OrderBy(d => d.Name)
            .Select(d => new { id = d.ProjectId, d.Name, d.Region, d.CreatedAt }).ToListAsync(ct);
        var log = await control.OrgAudit.AsNoTracking().Where(e => e.OrganizationId == orgId).OrderByDescending(e => e.Id).Take(50)
            .Select(e => new { e.At, e.ActorName, e.Action, e.Target }).ToListAsync(ct);
        return new { organization = org, people, projects = projectList, log };
    }

    // ---------------------------------------------------------------- People

    public async Task<IReadOnlyList<PlatformUserDto>> UsersAsync(string? search, CancellationToken ct)
    {
        var q = search?.Trim().ToLowerInvariant();
        var users = await control.Users.AsNoTracking()
            .Where(u => string.IsNullOrEmpty(q) || u.Email.Contains(q) || u.Name.ToLower().Contains(q))
            .OrderByDescending(u => u.LastLoginAt ?? u.CreatedAt).Take(500).ToListAsync(ct);
        var ids = users.Select(u => u.Id).ToList();
        var now = Clock.Now();
        var sessions = await control.Sessions.Where(s => ids.Contains(s.UserId) && s.ExpiresAt > now).GroupBy(s => s.UserId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var memberships = await (from m in control.Memberships.AsNoTracking()
                                 join o in control.Organizations.AsNoTracking() on m.OrganizationId equals o.Id
                                 where ids.Contains(m.UserId)
                                 select new { m.UserId, Dto = new PlatformMembershipDto(o.Id, o.Name, m.Role) }).ToListAsync(ct);
        return users.Select(u => new PlatformUserDto(
            u.Id, u.Email, u.Name, u.CreatedAt, u.LastLoginAt, u.EmailVerifiedAt is not null, u.MfaEnabled, u.PasswordHash is not null,
            u.LockedUntil is { } l && l > now ? l : null, u.SuspendedAt, u.SuspendedReason, sessions.GetValueOrDefault(u.Id),
            PlatformAdmin.IsListed(options.Value, u.Email), memberships.Where(m => m.UserId == u.Id).Select(m => m.Dto).ToList())).ToList();
    }

    public async Task<object> UserAsync(string userId, CancellationToken ct)
    {
        var user = (await UsersAsync(null, ct)).FirstOrDefault(u => u.Id == userId)
                   ?? (await control.Users.AsNoTracking().AnyAsync(u => u.Id == userId, ct)
                       ? (await UsersAsync((await control.Users.AsNoTracking().SingleAsync(u => u.Id == userId, ct)).Email, ct)).First(u => u.Id == userId)
                       : throw new ApiError(404, "not_found", "No such person."));
        var now = Clock.Now();
        var sessions = await control.Sessions.AsNoTracking().Where(s => s.UserId == userId && s.ExpiresAt > now).OrderByDescending(s => s.CreatedAt)
            .Select(s => new PlatformSessionDto(s.Method, s.CreatedAt, s.ExpiresAt, s.UserAgent)).ToListAsync(ct);
        var log = await control.OrgAudit.AsNoTracking().Where(e => e.ActorId == userId).OrderByDescending(e => e.Id).Take(30)
            .Select(e => new { e.At, e.Action, e.Target, e.Ip }).ToListAsync(ct);
        return new { user, sessions, log };
    }

    /// <summary>Suspends a person: their sessions end and every way of signing in is refused until it is lifted.</summary>
    public async Task<object> SuspendAsync(HttpContext http, Principal who, string userId, bool suspend, string? reason, CancellationToken ct)
    {
        var user = await control.Users.SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw new ApiError(404, "not_found", "No such person.");
        if (suspend && who.KeyId == $"admin:{user.Id}") throw new ApiError(409, "self", "You cannot suspend yourself.");
        user.SuspendedAt = suspend ? Clock.Now() : null;
        user.SuspendedReason = suspend ? (string.IsNullOrWhiteSpace(reason) ? null : reason.Trim()) : null;
        if (suspend) await control.Sessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);
        PlatformAdmin.Log(control, http, who, suspend ? "person.suspended" : "person.unsuspended", user.Email, user.SuspendedReason);
        await control.SaveChangesAsync(ct);
        return await UserAsync(userId, ct);
    }

    public async Task<object> SignOutEverywhereAsync(HttpContext http, Principal who, string userId, CancellationToken ct)
    {
        var user = await control.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw new ApiError(404, "not_found", "No such person.");
        var ended = await control.Sessions.Where(s => s.UserId == userId).ExecuteDeleteAsync(ct);
        PlatformAdmin.Log(control, http, who, "person.signed_out", user.Email, $"{ended} session(s)");
        await control.SaveChangesAsync(ct);
        return new { ended };
    }

    public async Task<object> UnlockAsync(HttpContext http, Principal who, string userId, CancellationToken ct)
    {
        var user = await control.Users.SingleOrDefaultAsync(u => u.Id == userId, ct) ?? throw new ApiError(404, "not_found", "No such person.");
        user.LockedUntil = null;
        user.FailedLogins = 0;
        PlatformAdmin.Log(control, http, who, "person.unlocked", user.Email);
        await control.SaveChangesAsync(ct);
        return await UserAsync(userId, ct);
    }

    // ---------------------------------------------------------------- The platform's own log

    public async Task<IReadOnlyList<PlatformAuditDto>> LogAsync(long? before, int? limit, CancellationToken ct) =>
        await control.PlatformAudit.AsNoTracking().Where(e => before == null || e.Id < before).OrderByDescending(e => e.Id).Take(Math.Clamp(limit ?? 100, 1, 500))
            .Select(e => new PlatformAuditDto(e.Id, e.At, e.ActorName, e.Action, e.Target, e.Detail, e.Ip)).ToListAsync(ct);
}
