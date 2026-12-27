using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>Changing tables and projects after they are made (ALTER TABLE, DROP TABLE, rename and delete a project).</summary>
public static class SchemaApi
{
    public sealed record ProjectChange(string? Name);

    public sealed record RestoreBody(string? Name);

    public static void MapSchema(this WebApplication app)
    {
        var p = app.MapGroup("/v1/projects/{projectId}");

        Task<ProjectAccess> Owner(HttpContext http, string projectId) =>
            Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId, ownerOnly: true);

        // ---- Fields

        p.MapPost("/collections/{collection}/fields", async (string projectId, string collection, FieldDef field, HttpContext http, SchemaService schema, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Json(await schema.AddFieldAsync(a.Principal, projectId, collection, field, ct), statusCode: 201);
        });

        p.MapPatch("/collections/{collection}/fields/{field}", async (string projectId, string collection, string field, FieldChange change, HttpContext http, SchemaService schema, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(await schema.ChangeFieldAsync(a.Principal, projectId, collection, field, change, ct));
        });

        p.MapDelete("/collections/{collection}/fields/{field}", async (string projectId, string collection, string field, HttpContext http, SchemaService schema, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(await schema.DropFieldAsync(a.Principal, projectId, collection, field, ct));
        });

        // ---- Tables

        p.MapPatch("/collections/{collection}", async (string projectId, string collection, TableChange change, HttpContext http, SchemaService schema, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(await schema.ChangeTableAsync(a.Principal, projectId, collection, change, ct));
        });

        p.MapDelete("/collections/{collection}", async (string projectId, string collection, string? confirm, HttpContext http, SchemaService schema, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(await schema.DropTableAsync(a.Principal, projectId, collection, confirm, ct));
        });

        // Dropped tables wait a while before they are deleted for good: list, restore, or delete one now.
        p.MapGet("/dropped-tables", async (string projectId, HttpContext http, SchemaService schema, IOptions<AnchorOptions> options, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(new { days = Math.Max(0, options.Value.DroppedTableDays), tables = await schema.DroppedTablesAsync(a.Principal, projectId, ct) });
        });

        p.MapPost("/dropped-tables/{dropped}/restore", async (string projectId, string dropped, RestoreBody? body, HttpContext http, SchemaService schema, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(await schema.RestoreTableAsync(a.Principal, projectId, dropped, body?.Name, ct));
        });

        // Dropped tables whose rows are gone can be rebuilt from the audit log, which keeps every row's history.
        p.MapGet("/recoverable-tables", async (string projectId, HttpContext http, TableRecovery recovery, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(await recovery.ListAsync(a.Principal, projectId, ct));
        });

        p.MapPost("/recoverable-tables/{dropSeq:long}/recover", async (string projectId, long dropSeq, RestoreBody? body, HttpContext http, TableRecovery recovery, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(await recovery.RecoverAsync(a.Principal, projectId, dropSeq, body?.Name, ct));
        });

        p.MapDelete("/dropped-tables/{dropped}", async (string projectId, string dropped, string? confirm, HttpContext http, SchemaService schema, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            await schema.PurgeDroppedAsync(a.Principal, projectId, dropped, confirm, ct);
            return Results.NoContent();
        });

        // ---- The project itself

        p.MapPatch("", async (string projectId, ProjectChange change, HttpContext http, SchemaService schema, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            return Results.Ok(await schema.RenameProjectAsync(a.Principal, projectId, change.Name, ct));
        });

        // An agent asking for a change to the tables. Nothing changes until a project admin approves it (202).
        p.MapPost("/schema/proposals", async (string projectId, SchemaProposalBody body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, SchemaProposals proposals, CancellationToken ct) =>
        {
            var a = await Security.Access.ForProjectAsync(http, db, opt.Value, projectId);
            return Results.Json(new { status = "pending", proposal = await proposals.ProposeAsync(a.Principal, projectId, body, ct) }, statusCode: 202);
        });

        p.MapDelete("", async (string projectId, string? confirm, HttpContext http, Regions.RegionMover projects, CancellationToken ct) =>
        {
            var a = await Owner(http, projectId);
            await projects.DeleteProjectAsync(a.Principal, projectId, confirm, ct);
            return Results.NoContent();
        });
    }
}
