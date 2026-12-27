using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// The platform admin's capacity controls: database servers projects can be placed on, and each organisation's limits
/// (regions, projects, rows, file bytes). A project's owner can read its own use against those limits.
/// </summary>
public static class CapacityApi
{
    public sealed record ServerBody(string? Name, string? Host, int? Port, string? AdminUsername, string? AdminPassword, string? SslMode, string? Provider, string? OrganizationId);

    public sealed record ServerDto(string Name, string Host, int Port, string AdminUsername, string SslMode, string Provider, string? OrganizationId, int Projects, DateTime CreatedAt);

    public sealed record LimitsBody(IReadOnlyList<string>? AllowedRegions, int? MaxProjects, long? MaxRowsPerProject, long? MaxStorageBytesPerProject);

    public static void MapCapacity(this WebApplication app)
    {
        static Security.Principal RequireAdmin(HttpContext http) => Security.PlatformAdmin.Require(http);

        app.MapGet("/v1/admin/servers", async (HttpContext http, ProjectDatabases databases, CancellationToken ct) =>
        {
            RequireAdmin(http);
            await using var home = databases.OpenHome();
            var servers = await home.DatabaseServers.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
            var placed = await home.ProjectPlacements.AsNoTracking().Where(p => p.Kind == "dedicated" && p.Detail != null)
                .GroupBy(p => p.Detail!).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
            return Results.Ok(servers.Select(s => new ServerDto(s.Name, s.Host, s.Port, s.AdminUsername, s.SslMode, s.Provider, s.OrganizationId,
                placed.GetValueOrDefault(s.Name), s.CreatedAt)));
        });

        // Adds (or replaces) a server. The admin login is checked before it is kept, and its password is kept encrypted.
        app.MapPost("/v1/admin/servers", async (ServerBody body, HttpContext http, ProjectDatabases databases, CancellationToken ct) =>
        {
            RequireAdmin(http);
            var name = body.Name?.Trim() ?? "";
            if (!System.Text.RegularExpressions.Regex.IsMatch(name, "^[a-z0-9][a-z0-9-]{0,62}$"))
                throw new ApiError(422, "invalid", "Name the server with lower-case letters, digits and dashes.");
            if (string.IsNullOrWhiteSpace(body.Host) || string.IsNullOrWhiteSpace(body.AdminUsername) || string.IsNullOrEmpty(body.AdminPassword))
                throw new ApiError(422, "invalid", "Give the server's host, and an admin login and password that may create databases.");
            var ssl = (body.SslMode ?? "prefer").Trim().ToLowerInvariant();
            if (ssl is not ("disable" or "prefer" or "require" or "verify-ca" or "verify-full"))
                throw new ApiError(422, "invalid", "sslMode is disable, prefer, require, verify-ca or verify-full.");
            var server = new DatabaseServer
            {
                Name = name, Host = body.Host.Trim(), Port = body.Port is > 0 and < 65536 ? body.Port.Value : 5432,
                AdminUsername = body.AdminUsername.Trim(), AdminPasswordProtected = databases.Protect(body.AdminPassword),
                SslMode = ssl.Replace("verify-ca", "VerifyCA").Replace("verify-full", "VerifyFull"),
                Provider = string.IsNullOrWhiteSpace(body.Provider) ? "self" : body.Provider.Trim().ToLowerInvariant(),
                OrganizationId = string.IsNullOrWhiteSpace(body.OrganizationId) ? null : body.OrganizationId.Trim(),
                CreatedAt = Clock.Now(),
            };
            var version = await databases.TestServerAsync(server, ct);
            await using var home = databases.OpenHome();
            await LogAsync(http, "server.added", name, $"{server.Host}:{server.Port}");
            var old = await home.DatabaseServers.SingleOrDefaultAsync(s => s.Name == name, ct);
            if (old is not null) { server.CreatedAt = old.CreatedAt; home.DatabaseServers.Remove(old); await home.SaveChangesAsync(ct); }
            home.DatabaseServers.Add(server);
            await home.SaveChangesAsync(ct);
            return Results.Json(new { server.Name, server.Host, server.Port, server.Provider, server.OrganizationId, version }, statusCode: old is null ? 201 : 200);
        });

        app.MapDelete("/v1/admin/servers/{name}", async (string name, HttpContext http, ProjectDatabases databases, CancellationToken ct) =>
        {
            RequireAdmin(http);
            await using var home = databases.OpenHome();
            var server = await home.DatabaseServers.SingleOrDefaultAsync(s => s.Name == name, ct) ?? throw new ApiError(404, "not_found", $"No database server '{name}'.");
            var used = await home.ProjectPlacements.CountAsync(p => p.Kind == "dedicated" && p.Detail == name, ct);
            if (used > 0) throw new ApiError(409, "in_use", $"{used} project(s) live on '{name}'. Move or delete them first.");
            home.DatabaseServers.Remove(server);
            await home.SaveChangesAsync(ct);
            await LogAsync(http, "server.removed", name, null);
            return Results.NoContent();
        });

        app.MapGet("/v1/admin/orgs/{orgId}/limits", async (string orgId, HttpContext http, ControlDb control, CancellationToken ct) =>
        {
            RequireAdmin(http);
            var org = await control.Organizations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orgId, ct) ?? throw new ApiError(404, "not_found", "No such organisation.");
            return Results.Ok(Limits(org));
        });

        // Sets every limit at once: a missing or null one means no limit.
        app.MapPut("/v1/admin/orgs/{orgId}/limits", async (string orgId, LimitsBody body, HttpContext http, ControlDb control, QuotaService quotas,
            IOptions<AnchorOptions> options, CancellationToken ct) =>
        {
            var admin = RequireAdmin(http);
            var org = await control.Organizations.SingleOrDefaultAsync(o => o.Id == orgId, ct) ?? throw new ApiError(404, "not_found", "No such organisation.");
            if (body.MaxProjects is < 0 || body.MaxRowsPerProject is < 0 || body.MaxStorageBytesPerProject is < 0)
                throw new ApiError(422, "invalid", "Limits cannot be negative.");
            var regions = body.AllowedRegions?.Select(r => r.Trim()).Where(r => r.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList() ?? [];
            var known = new[] { options.Value.Region }.Concat(options.Value.Regions.Keys).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (regions.FirstOrDefault(r => !known.Contains(r)) is { } unknown) throw new ApiError(422, "unknown_region", $"No region '{unknown}'.");
            org.AllowedRegions = regions.Count == 0 ? null : string.Join(",", regions);
            org.MaxProjects = body.MaxProjects;
            org.MaxRowsPerProject = body.MaxRowsPerProject;
            org.MaxStorageBytesPerProject = body.MaxStorageBytesPerProject;
            OrgAudit.Add(control, orgId, "admin", "Platform admin", "org.limits_changed", orgId, System.Text.Json.JsonSerializer.Serialize(Limits(org)));
            Security.PlatformAdmin.Log(control, http, admin, "org.limits_changed", orgId, System.Text.Json.JsonSerializer.Serialize(Limits(org)));
            await control.SaveChangesAsync(ct);
            await foreach (var projectId in control.Directory.Where(d => d.OrganizationId == orgId).Select(d => d.ProjectId).AsAsyncEnumerable().WithCancellation(ct))
                quotas.Forget(projectId);
            return Results.Ok(Limits(org));
        });

        app.MapGet("/v1/projects/{projectId}/usage", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> options, QuotaService quotas, CancellationToken ct) =>
        {
            await Security.Access.ForProjectAsync(http, db, options.Value, projectId, ownerOnly: true);
            return Results.Ok(await quotas.UsageAsync(projectId, ct));
        });
    }

    private static async Task LogAsync(HttpContext http, string action, string target, string? detail)
    {
        var control = http.RequestServices.GetRequiredService<ControlDb>();
        Security.PlatformAdmin.Log(control, http, Security.PlatformAdmin.Require(http), action, target, detail);
        await control.SaveChangesAsync(http.RequestAborted);
    }

    private static LimitsBody Limits(Organization org) =>
        new(QuotaService.Allowed(org), org.MaxProjects, org.MaxRowsPerProject, org.MaxStorageBytesPerProject);
}
