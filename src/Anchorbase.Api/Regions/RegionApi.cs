using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Access = Anchorbase.Api.Security.Access;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Regions;

/// <summary>
/// What this region does for other regions, under the shared inter-region key, and the public face of regions:
/// which exist, and where each project lives.
/// </summary>
public static class RegionApi
{
    public sealed record CreateBody(string ActorId, string ActorName, string? ActorKind, string OrganizationId, string Name);
    public sealed record MoveBody(string? Region);

    public static void MapRegions(WebApplication app)
    {
        // Public: the regions this deployment knows, and which one it is.
        app.MapGet("/v1/regions", (IOptions<AnchorOptions> opt) => Results.Ok(new
        {
            here = opt.Value.Region,
            cloud = opt.Value.Cloud,
            regions = opt.Value.Regions.Select(r => new
                {
                    name = r.Key, endpoint = r.Value.TrimEnd('/'),
                    cloud = opt.Value.RegionClouds.GetValueOrDefault(r.Key) ?? (string.Equals(r.Key, opt.Value.Region, StringComparison.OrdinalIgnoreCase) ? opt.Value.Cloud : "unspecified"),
                })
                .DefaultIfEmpty(new { name = opt.Value.Region, endpoint = "", cloud = opt.Value.Cloud })
                .ToList(),
            crossRegion = !string.IsNullOrEmpty(opt.Value.InterRegionKey),
        }));

        // Move a project to another region (a project admin; the receiving region checks the chain before taking it).
        app.MapPost("/v1/projects/{projectId}/move", async (string projectId, MoveBody body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt,
            RegionMover mover, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            return Results.Ok(await mover.MoveAsync(a.Principal, projectId, body.Region ?? "", ct));
        });

        // One shared gold table across the organisation's projects in every region.
        app.MapGet("/v1/orgs/{orgId}/gold/{view}", async (string orgId, string view, HttpContext http, OrgGold reports, CancellationToken ct) =>
        {
            var who = http.Items[Accounts.AccountApi.UserItem] as Accounts.SessionUser ?? throw new ApiError(401, "signed_out", "Sign in first.");
            return Results.Ok(await reports.ReportAsync(who, orgId, view, ct));
        });

        var internalApi = app.MapGroup("/internal/v1").AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var opt = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value;
            if (!RegionClient.KeyMatches(http.Request.Headers[RegionClient.KeyHeader].ToString(), opt))
                return Results.Json(new { error = "not_found", message = "Not found." }, statusCode: 404); // Do not reveal the endpoint exists.
            return await next(context);
        });

        internalApi.MapPost("/projects", async (CreateBody body, ControlDb control, AdminService admin, CancellationToken ct) =>
        {
            if (!await control.Organizations.AnyAsync(o => o.Id == body.OrganizationId, ct))
                throw new ApiError(404, "not_found", "No such organisation.");
            var project = await admin.CreateOrgProjectAsync(new Actor(body.ActorId, body.ActorName, body.ActorKind ?? "user"), body.OrganizationId, body.Name, ct);
            return Results.Json(project, statusCode: 201);
        });

        internalApi.MapPost("/projects/receive", async (ProjectBundle bundle, Data.ProjectDatabases databases, IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            // The arriving project gets a database of its own here, and is written into it.
            await using (var home = databases.OpenHome())
            {
                if (!await home.ProjectPlacements.AnyAsync(x => x.ProjectId == bundle.Project.Id, ct))
                    await databases.CreateDatabaseAsync(bundle.Project.Id, ct);
            }

            using var scope = Data.ProjectScopes.CreateProjectScope(scopes, bundle.Project.Id);
            var (entries, head) = await scope.ServiceProvider.GetRequiredService<RegionMover>().ReceiveAsync(bundle, ct);
            return Results.Ok(new { entries, head });
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());

        // A project moving here in parts (RegionMover.SendInPartsAsync): kept on disk until "finish".
        var transfers = internalApi.MapGroup("/projects/transfers");
        transfers.MapPost("", async (ProjectBundle meta, IncomingTransfers incoming, CancellationToken ct) =>
            Results.Json(new { transfer = await incoming.StartAsync(meta, ct) }, statusCode: 201));
        transfers.MapPost("/{transfer}/records", async (string transfer, List<Domain.RecordRow> items, IncomingTransfers incoming, CancellationToken ct) =>
        {
            await incoming.AppendAsync(transfer, "records", items, ct);
            return Results.Ok(new { received = items.Count });
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
        transfers.MapPost("/{transfer}/audit", async (string transfer, List<Domain.AuditEntry> items, IncomingTransfers incoming, CancellationToken ct) =>
        {
            await incoming.AppendAsync(transfer, "audit", items, ct);
            return Results.Ok(new { received = items.Count });
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
        transfers.MapPost("/{transfer}/messages", async (string transfer, List<Domain.StreamMessage> items, IncomingTransfers incoming, CancellationToken ct) =>
        {
            await incoming.AppendAsync(transfer, "messages", items, ct);
            return Results.Ok(new { received = items.Count });
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
        transfers.MapPut("/{transfer}/files", async (string transfer, string kind, string name, HttpContext http, IncomingTransfers incoming, CancellationToken ct) =>
        {
            await incoming.SaveFileAsync(transfer, kind, name, http.Request.Body, ct);
            return Results.Ok(new { received = name });
        }).WithMetadata(new Microsoft.AspNetCore.Mvc.DisableRequestSizeLimitAttribute());
        transfers.MapPost("/{transfer}/finish", async (string transfer, IncomingTransfers incoming, Data.ProjectDatabases databases, IServiceScopeFactory scopes, CancellationToken ct) =>
        {
            var meta = incoming.Meta(transfer);
            await using (var home = databases.OpenHome())
            {
                if (!await home.ProjectPlacements.AnyAsync(x => x.ProjectId == meta.Project.Id, ct))
                    await databases.CreateDatabaseAsync(meta.Project.Id, ct);
            }

            using var scope = Data.ProjectScopes.CreateProjectScope(scopes, meta.Project.Id);
            var (entries, head) = await scope.ServiceProvider.GetRequiredService<RegionMover>().ReceiveAsync(meta, incoming.Parts(transfer), ct);
            incoming.Drop(transfer);
            return Results.Ok(new { entries, head });
        });
        transfers.MapDelete("/{transfer}", (string transfer, IncomingTransfers incoming) =>
        {
            incoming.Drop(transfer);
            return Results.NoContent();
        });

        internalApi.MapGet("/orgs/{orgId}/gold/{view}", async (string orgId, string view, string userId, OrgGold reports, CancellationToken ct) =>
            Results.Ok(await reports.LocalAsync(userId, orgId, view, ct)));
    }
}
