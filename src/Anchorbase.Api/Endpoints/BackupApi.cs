using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>Backups: list, take now, check; restore a lost project (admin); restore a copy as of a moment.</summary>
public static class BackupApi
{
    public sealed record RestoreBody(string? ProjectId, string? Key);

    public sealed record CopyBody(string? Name, DateTime? At, long? Seq);

    public static void MapBackups(this WebApplication app)
    {
        var p = app.MapGroup("/v1/projects/{projectId}");

        async Task<Security.ProjectAccess> Owner(HttpContext http, string projectId) =>
            await Security.Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId, ownerOnly: true);

        p.MapGet("/backups", async (string projectId, HttpContext http, BackupService backups, CancellationToken ct) =>
        {
            await Owner(http, projectId);
            return Results.Ok(await backups.ListAsync(projectId, ct));
        });

        p.MapPost("/backups", async (string projectId, HttpContext http, BackupService backups, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Json(await backups.CreateAsync(projectId, a.Principal.Name, ct), statusCode: 201);
        });

        p.MapPost("/backups/verify", async (string projectId, RestoreBody body, HttpContext http, BackupService backups, CancellationToken ct) =>
        {
            await Owner(http, projectId);
            return Results.Ok(await backups.VerifyAsync(projectId, body.Key ?? "", ct));
        });

        // Point in time: a new project with this one's tables and rows as they were then (its history starts there).
        p.MapPost("/restore-copy", async (string projectId, CopyBody body, HttpContext http, BranchService branches, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Json(await branches.CopyAsOfAsync(a.Principal, projectId, body.Name, body.At, body.Seq, ct), statusCode: 201);
        });

        // The platform admin sees any project's backups, including a deleted project's, to restore it.
        app.MapGet("/v1/admin/backups/{projectId}", async (string projectId, HttpContext http, BackupService backups, CancellationToken ct) =>
        {
            Security.PlatformAdmin.Require(http);
            return Results.Ok(await backups.ListAsync(projectId, ct));
        });

        // A project lost or deleted, brought back whole under its own id: the platform admin's call.
        app.MapPost("/v1/admin/restore", async (RestoreBody body, HttpContext http, BackupService backups, CancellationToken ct) =>
        {
            var admin = Security.PlatformAdmin.Require(http);
            if (string.IsNullOrWhiteSpace(body.ProjectId) || string.IsNullOrWhiteSpace(body.Key)) throw new ApiError(422, "invalid", "Name the project and the backup.");
            var (entries, head) = await backups.RestoreAsync(admin, body.ProjectId, body.Key, ct);
            var control = http.RequestServices.GetRequiredService<Data.ControlDb>();
            Security.PlatformAdmin.Log(control, http, admin, "project.restored", body.ProjectId, body.Key);
            await control.SaveChangesAsync(ct);
            return Results.Ok(new { projectId = body.ProjectId, entries, head });
        });
    }
}
