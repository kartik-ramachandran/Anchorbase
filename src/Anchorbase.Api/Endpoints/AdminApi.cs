using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// The admin dashboard (/admin) and the API behind it: projects, organisations, people, the platform's log and the
/// emergency controls. Open to the admin key and to accounts listed in Anchorbase:PlatformAdmins. Nothing here returns
/// a project's rows, files or audit entries.
/// </summary>
public static class AdminApi
{
    public sealed record ReasonBody(string? Reason);

    public sealed record PauseAllBody(bool? Pause, string? Confirm);

    public static void MapPlatformAdmin(this WebApplication app)
    {
        var web = app.Environment.WebRootPath;
        app.MapGet("/admin", (HttpContext h) =>
        {
            h.Response.Headers.CacheControl = "no-cache";
            return Results.File(Path.Combine(web, "admin.html"), "text/html; charset=utf-8");
        });

        var a = app.MapGroup("/v1/admin");

        a.MapGet("/me", (HttpContext http) =>
        {
            var who = PlatformAdmin.Require(http);
            return Results.Ok(new { name = who.Name, via = who.KeyId.StartsWith("admin:", StringComparison.Ordinal) ? "account" : "key" });
        });

        a.MapGet("/overview", async (HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            PlatformAdmin.Require(http);
            return Results.Ok(await platform.OverviewAsync(ct));
        });

        // ---- Projects ----
        a.MapGet("/projects", async (string? q, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            PlatformAdmin.Require(http);
            return Results.Ok(await platform.ProjectsAsync(q, ct));
        });

        a.MapGet("/projects/{projectId}", async (string projectId, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            PlatformAdmin.Require(http);
            return Results.Ok(await platform.ProjectAsync(projectId, ct));
        });

        foreach (var (path, pause) in new[] { ("pause", true), ("resume", false) })
        {
            a.MapPost($"/projects/{{projectId}}/agents/{path}", async (string projectId, HttpContext http, PlatformService platform, CancellationToken ct) =>
                Results.Ok(await platform.PauseAgentsAsync(http, PlatformAdmin.Require(http), projectId, pause, ct)));

            a.MapPost($"/projects/{{projectId}}/keys/{{keyId}}/{path}", async (string projectId, string keyId, ReasonBody? body, HttpContext http, PlatformService platform, CancellationToken ct) =>
                Results.Ok(await platform.PauseKeyAsync(http, PlatformAdmin.Require(http), projectId, keyId, pause, body?.Reason, ct)));
        }

        // Every agent in every project in this region. Stopping them all must be typed out: "pause all agents".
        a.MapPost("/agents/pause-all", async (PauseAllBody body, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            var who = PlatformAdmin.Require(http);
            var pause = body.Pause ?? true;
            if (pause && !string.Equals(body.Confirm?.Trim(), "pause all agents", StringComparison.OrdinalIgnoreCase))
                throw new ApiError(422, "confirm", "Send confirm: \"pause all agents\" to stop every agent in this region.");
            return Results.Ok(await platform.PauseAllAgentsAsync(http, who, pause, ct));
        });

        a.MapPost("/projects/{projectId}/verify", async (string projectId, HttpContext http, PlatformService platform, CancellationToken ct) =>
            Results.Ok(await platform.VerifyAsync(http, PlatformAdmin.Require(http), projectId, ct)));

        a.MapPost("/projects/{projectId}/backups", async (string projectId, HttpContext http, PlatformService platform, CancellationToken ct) =>
            Results.Json(await platform.BackupAsync(http, PlatformAdmin.Require(http), projectId, ct), statusCode: 201));

        a.MapDelete("/projects/{projectId}", async (string projectId, string? confirm, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            await platform.DeleteProjectAsync(http, PlatformAdmin.Require(http), projectId, confirm, ct);
            return Results.NoContent();
        });

        // ---- Organisations ----
        a.MapGet("/orgs", async (string? q, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            PlatformAdmin.Require(http);
            return Results.Ok(await platform.OrgsAsync(q, ct));
        });

        a.MapGet("/orgs/{orgId}", async (string orgId, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            PlatformAdmin.Require(http);
            return Results.Ok(await platform.OrgAsync(orgId, ct));
        });

        // ---- People ----
        a.MapGet("/users", async (string? q, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            PlatformAdmin.Require(http);
            return Results.Ok(await platform.UsersAsync(q, ct));
        });

        a.MapGet("/users/{userId}", async (string userId, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            PlatformAdmin.Require(http);
            return Results.Ok(await platform.UserAsync(userId, ct));
        });

        a.MapPost("/users/{userId}/suspend", async (string userId, ReasonBody? body, HttpContext http, PlatformService platform, CancellationToken ct) =>
            Results.Ok(await platform.SuspendAsync(http, PlatformAdmin.Require(http), userId, true, body?.Reason, ct)));

        a.MapPost("/users/{userId}/unsuspend", async (string userId, HttpContext http, PlatformService platform, CancellationToken ct) =>
            Results.Ok(await platform.SuspendAsync(http, PlatformAdmin.Require(http), userId, false, null, ct)));

        a.MapPost("/users/{userId}/sign-out", async (string userId, HttpContext http, PlatformService platform, CancellationToken ct) =>
            Results.Ok(await platform.SignOutEverywhereAsync(http, PlatformAdmin.Require(http), userId, ct)));

        a.MapPost("/users/{userId}/unlock", async (string userId, HttpContext http, PlatformService platform, CancellationToken ct) =>
            Results.Ok(await platform.UnlockAsync(http, PlatformAdmin.Require(http), userId, ct)));

        // ---- The platform's own log ----
        a.MapGet("/log", async (long? before, int? limit, HttpContext http, PlatformService platform, CancellationToken ct) =>
        {
            PlatformAdmin.Require(http);
            return Results.Ok(await platform.LogAsync(before, limit, ct));
        });
    }
}
