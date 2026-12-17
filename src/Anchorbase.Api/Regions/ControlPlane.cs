using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Regions;

/// <summary>
/// The directory in the global control plane: which region holds each project and each key. Written when projects
/// and keys are made, moved or revoked; read to list an organisation's projects across regions and to send a caller
/// to the right region.
/// </summary>
public sealed class ControlPlane(ControlDb control)
{
    public ControlDb Db => control;

    public async Task RegisterProjectAsync(Project project, CancellationToken ct)
    {
        var row = await control.Directory.SingleOrDefaultAsync(d => d.ProjectId == project.Id, ct);
        if (row is null)
        {
            row = new ProjectDirectoryEntry { ProjectId = project.Id, CreatedAt = project.CreatedAt };
            control.Directory.Add(row);
        }

        row.Name = project.Name;
        row.OrganizationId = project.OrganizationId;
        if (!string.Equals(row.Region, project.Region, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(row.Region))
            row.MovedFrom = row.Region;
        row.Region = project.Region;
        row.UpdatedAt = Clock.Now();
        await control.SaveChangesAsync(ct);
    }

    public async Task RegisterKeysAsync(string projectId, string region, IEnumerable<string> keyHashes, CancellationToken ct)
    {
        var hashes = keyHashes.ToList();
        var known = await control.KeyDirectory.Where(k => hashes.Contains(k.KeyHash)).ToDictionaryAsync(k => k.KeyHash, ct);
        foreach (var hash in hashes)
        {
            if (known.TryGetValue(hash, out var row)) row.Region = region;
            else control.KeyDirectory.Add(new KeyDirectoryEntry { KeyHash = hash, ProjectId = projectId, Region = region });
        }

        await control.SaveChangesAsync(ct);
    }

    public Task ForgetKeyAsync(string keyHash, CancellationToken ct) =>
        control.KeyDirectory.Where(k => k.KeyHash == keyHash).ExecuteDeleteAsync(ct);

    /// <summary>A deleted project leaves the directory, with its keys and everyone's access to it.</summary>
    public async Task ForgetProjectAsync(string projectId, CancellationToken ct)
    {
        await control.Directory.Where(d => d.ProjectId == projectId).ExecuteDeleteAsync(ct);
        await control.KeyDirectory.Where(k => k.ProjectId == projectId).ExecuteDeleteAsync(ct);
        await control.ProjectMembers.Where(m => m.ProjectId == projectId).ExecuteDeleteAsync(ct);
    }

    public Task<string?> RegionOfProjectAsync(string projectId, CancellationToken ct) =>
        control.Directory.AsNoTracking().Where(d => d.ProjectId == projectId).Select(d => d.Region).SingleOrDefaultAsync(ct);

    public Task<string?> RegionOfKeyAsync(string keyHash, CancellationToken ct) =>
        control.KeyDirectory.AsNoTracking().Where(k => k.KeyHash == keyHash).Select(k => k.Region).SingleOrDefaultAsync(ct);

    public async Task MoveAsync(string projectId, string toRegion, CancellationToken ct)
    {
        var row = await control.Directory.SingleOrDefaultAsync(d => d.ProjectId == projectId, ct);
        if (row is not null && !string.Equals(row.Region, toRegion, StringComparison.OrdinalIgnoreCase))
        {
            row.MovedFrom = row.Region;
            row.Region = toRegion;
            row.UpdatedAt = Clock.Now();
        }

        await control.KeyDirectory.Where(k => k.ProjectId == projectId).ExecuteUpdateAsync(u => u.SetProperty(k => k.Region, toRegion), ct);
        await control.SaveChangesAsync(ct);
    }

    /// <summary>
    /// On start: every project and live key held in this region is in the directory. Fills the directory for data
    /// made before it existed, and repairs it if a write to the control plane was lost.
    /// </summary>
    public static async Task SyncLocalAsync(AnchorDb db, ControlDb control, string region, CancellationToken ct)
    {
        var projects = await db.Projects.AsNoTracking().Where(p => p.MovedAt == null).ToListAsync(ct);
        projects = projects.Where(p => string.Equals(p.Region, region, StringComparison.OrdinalIgnoreCase)).ToList();
        if (projects.Count == 0) return;

        var ids = projects.Select(p => p.Id).ToList();
        var listed = (await control.Directory.Where(d => ids.Contains(d.ProjectId)).ToListAsync(ct)).ToDictionary(d => d.ProjectId);
        foreach (var p in projects)
        {
            if (listed.TryGetValue(p.Id, out var row))
            {
                if (row.Region != p.Region || row.Name != p.Name || row.OrganizationId != p.OrganizationId)
                {
                    row.Region = p.Region;
                    row.Name = p.Name;
                    row.OrganizationId = p.OrganizationId;
                    row.UpdatedAt = Clock.Now();
                }
            }
            else
            {
                control.Directory.Add(new ProjectDirectoryEntry
                {
                    ProjectId = p.Id, Name = p.Name, OrganizationId = p.OrganizationId, Region = p.Region,
                    CreatedAt = p.CreatedAt, UpdatedAt = Clock.Now(),
                });
            }
        }

        var keys = await db.ApiKeys.AsNoTracking().Where(k => k.RevokedAt == null && ids.Contains(k.ProjectId))
            .Select(k => new { k.KeyHash, k.ProjectId }).ToListAsync(ct);
        var hashes = keys.Select(k => k.KeyHash).ToList();
        var knownKeys = (await control.KeyDirectory.Where(k => hashes.Contains(k.KeyHash)).Select(k => k.KeyHash).ToListAsync(ct)).ToHashSet();
        foreach (var k in keys.Where(k => !knownKeys.Contains(k.KeyHash)))
            control.KeyDirectory.Add(new KeyDirectoryEntry { KeyHash = k.KeyHash, ProjectId = k.ProjectId, Region = region });

        await control.SaveChangesAsync(ct);
    }
}

/// <summary>Data residency: every request for a project's data is answered only in the region that holds it.</summary>
public static class Residency
{
    /// <summary>
    /// The project, if it lives in this region. Otherwise 421 naming the region (and its address) that holds it, or
    /// 404 when no region does.
    /// </summary>
    public static async Task<Project> RequireHereAsync(
        IServiceProvider services, AnchorDb db, AnchorOptions options, string projectId, CancellationToken ct, string notFound = "No such project.")
    {
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(p => p.Id == projectId, ct);
        if (project is { MovedAt: null } && string.Equals(project.Region, options.Region, StringComparison.OrdinalIgnoreCase))
            return project;

        var region = project?.Region;
        if (project is null || project.MovedAt is not null)
            region = await services.GetRequiredService<ControlPlane>().RegionOfProjectAsync(projectId, ct) ?? region;

        if (region is null || string.Equals(region, options.Region, StringComparison.OrdinalIgnoreCase))
            throw new ApiError(404, "not_found", notFound);
        throw ApiError.WrongRegion(projectId, region, options);
    }
}
