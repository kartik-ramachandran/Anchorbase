using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>Preview branches: make one, list them, see what one changed, merge it back, delete it.</summary>
public static class BranchApi
{
    public sealed record NewBranchBody(string? Name, bool? WithData);

    public sealed record MergeBody(bool? DryRun, bool? AllowDrop);

    public static void MapBranches(this WebApplication app)
    {
        var p = app.MapGroup("/v1/projects/{projectId}/branches");

        async Task<Security.ProjectAccess> Owner(HttpContext http, string projectId) =>
            await Security.Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId, ownerOnly: true);

        p.MapPost("", async (string projectId, NewBranchBody body, HttpContext http, BranchService branches, CancellationToken ct) =>
            Results.Json(await branches.CreateAsync((await Owner(http, projectId)).Principal, projectId, body.Name, body.WithData ?? false, ct), statusCode: 201));

        p.MapGet("", async (string projectId, HttpContext http, BranchService branches, CancellationToken ct) =>
            Results.Ok(await branches.ListAsync((await Owner(http, projectId)).Principal, projectId, ct)));

        p.MapGet("/{branchId}/diff", async (string projectId, string branchId, HttpContext http, BranchService branches, CancellationToken ct) =>
            Results.Ok(await branches.DiffAsync((await Owner(http, projectId)).Principal, projectId, branchId, ct)));

        p.MapPost("/{branchId}/merge", async (string projectId, string branchId, MergeBody? body, HttpContext http, BranchService branches, CancellationToken ct) =>
            Results.Ok(await branches.MergeAsync((await Owner(http, projectId)).Principal, projectId, branchId, body?.DryRun ?? false, body?.AllowDrop ?? false, ct)));

        p.MapDelete("/{branchId}", async (string projectId, string branchId, HttpContext http, BranchService branches, CancellationToken ct) =>
        {
            await branches.DeleteAsync((await Owner(http, projectId)).Principal, projectId, branchId, ct);
            return Results.NoContent();
        });
    }
}
