using System.Collections.Concurrent;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>A project's use against its organisation's limits.</summary>
public sealed record UsageDto(long Rows, long? MaxRows, long StorageBytes, long? MaxStorageBytes, int? MaxProjects, IReadOnlyList<string>? AllowedRegions);

/// <summary>
/// The limits the platform sets on an organisation: which regions its projects may live in, how many projects it may
/// have, and how many rows and file bytes each project may hold. Row counts are read now and then and kept up to date in
/// between, so a limit costs no query on most writes; near the limit it is counted afresh. Projects without an
/// organisation (made with the admin key) have no limits.
/// </summary>
public sealed class QuotaService(IServiceScopeFactory scopes, ProjectDatabases databases)
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, (Organization? Org, DateTime At)> _orgs = new();
    private readonly ConcurrentDictionary<string, (long Rows, DateTime At)> _rows = new();

    public static string? RegionProblem(Organization org, string region)
    {
        var allowed = Allowed(org);
        return allowed is null || allowed.Contains(region, StringComparer.OrdinalIgnoreCase) ? null
            : $"{org.Name} keeps its data in {string.Join(", ", allowed)}, not {region}.";
    }

    public static IReadOnlyList<string>? Allowed(Organization org) =>
        string.IsNullOrWhiteSpace(org.AllowedRegions) ? null : org.AllowedRegions.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>The organisation a project belongs to, with its limits (cached briefly).</summary>
    public async Task<Organization?> OrganizationOfAsync(string projectId, CancellationToken ct)
    {
        if (_orgs.TryGetValue(projectId, out var hit) && DateTime.UtcNow - hit.At < Fresh) return hit.Org;
        using var scope = scopes.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDb>();
        var orgId = await control.Directory.AsNoTracking().Where(d => d.ProjectId == projectId).Select(d => d.OrganizationId).FirstOrDefaultAsync(ct);
        var org = orgId is null ? null : await control.Organizations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orgId, ct);
        _orgs[projectId] = (org, DateTime.UtcNow);
        return org;
    }

    public void Forget(string projectId) { _orgs.TryRemove(projectId, out _); _rows.TryRemove(projectId, out _); }

    /// <summary>Refuses rows past the project's limit. Call when a write adds rows (inside it, so the count is right).</summary>
    public async Task CheckRowsAsync(AnchorDb db, string projectId, int adding, CancellationToken ct)
    {
        if (await OrganizationOfAsync(projectId, ct) is not { MaxRowsPerProject: { } most } org) return;
        var known = _rows.TryGetValue(projectId, out var hit) && DateTime.UtcNow - hit.At < Fresh ? hit.Rows : -1;
        // Far from the limit, the count kept in memory will do; near it, count again.
        if (known < 0 || known + adding > most * 0.9)
            known = await db.Records.CountAsync(r => r.ProjectId == projectId && !r.Deleted && !r.Collection.StartsWith("~"), ct);
        if (known + adding > most)
            throw new ApiError(403, "quota", $"This project holds {known:N0} rows, and {org.Name}'s limit is {most:N0} per project.");
        _rows[projectId] = (known + adding, hit.At == default || known != hit.Rows ? DateTime.UtcNow : hit.At);
    }

    /// <summary>Refuses an upload that would take the project past its storage limit.</summary>
    public async Task CheckStorageAsync(AnchorDb db, string projectId, long adding, CancellationToken ct)
    {
        if (await OrganizationOfAsync(projectId, ct) is not { MaxStorageBytesPerProject: { } most } org) return;
        var used = await db.Files.Where(f => f.ProjectId == projectId).SumAsync(f => (long?)f.Size, ct) ?? 0;
        if (used + adding > most)
            throw new ApiError(403, "quota", $"This project's files take {used:N0} bytes, and {org.Name}'s limit is {most:N0} bytes per project.");
    }

    public async Task<UsageDto> UsageAsync(string projectId, CancellationToken ct)
    {
        var org = await OrganizationOfAsync(projectId, ct);
        await using var db = databases.Open(projectId);
        var rows = await db.Records.CountAsync(r => r.ProjectId == projectId && !r.Deleted && !r.Collection.StartsWith("~"), ct);
        var bytes = await db.Files.Where(f => f.ProjectId == projectId).SumAsync(f => (long?)f.Size, ct) ?? 0;
        return new UsageDto(rows, org?.MaxRowsPerProject, bytes, org?.MaxStorageBytesPerProject, org?.MaxProjects, org is null ? null : Allowed(org));
    }
}
