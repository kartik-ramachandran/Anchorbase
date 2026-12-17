using Anchorbase.Api.Data;
using Anchorbase.Api.Gold;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Silver;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// The medallion layers of a project. Bronze is the audit log (and the raw files imports came from), silver is every
/// table as a typed PostgreSQL table, gold is aggregates built from the audit log; the lake holds Parquet copies of all
/// three in the region's storage.
/// </summary>
public static class LayersApi
{
    public sealed record SqlBody(string? Query, int? MaxRows);
    public sealed record GoldBody(string Name, string? Description, Gold.GoldDefinition Definition, bool? Shared, int? MinGroupSize);
    public sealed record ShareBody(bool Shared, int? MinGroupSize);
    public sealed record ExportBody(bool? Silver, bool? Gold);

    public static void MapLayers(this WebApplication app)
    {
        var p = app.MapGroup("/v1/projects/{projectId}");

        Task<ProjectAccess> Access(HttpContext http, string projectId, bool ownerOnly = false) =>
            Security.Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId, ownerOnly);

        // ---------------------------------------------------------------- Silver

        p.MapGet("/silver", async (string projectId, HttpContext http, SilverService silver, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "Silver holds every table, so it needs access to all of them.");
            return Results.Ok(await silver.StatusAsync(projectId, ct));
        });

        p.MapPost("/silver/enable", async (string projectId, HttpContext http, SilverService silver, AnchorDb db, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            if (!Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.IsRelational(db.Database)
                || !Microsoft.EntityFrameworkCore.NpgsqlDatabaseFacadeExtensions.IsNpgsql(db.Database))
                throw new ApiError(501, "postgres_only", "Silver tables need PostgreSQL.");
            await silver.EnableAsync(projectId, ct, a.Principal.Actor);
            return Results.Ok(await silver.StatusAsync(projectId, ct));
        });

        p.MapPost("/silver/disable", async (string projectId, HttpContext http, SilverService silver, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            await silver.DisableAsync(projectId, a.Principal.Actor, ct);
            return Results.Ok(await silver.StatusAsync(projectId, ct));
        });

        p.MapGet("/silver/credentials", async (string projectId, HttpContext http, SilverService silver, Services.ProjectWriter writer, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            var creds = await silver.CredentialsAsync(projectId, ct);
            // Handing out a database login is worth a line in the audit log.
            await writer.WriteAsync(projectId, scope =>
            {
                scope.Audit(a.Principal.Actor, "silver.credentials_viewed", detail: creds.Username);
                return Task.FromResult(true);
            }, ct);
            return Results.Ok(creds);
        });

        p.MapPost("/silver/sql", async (string projectId, SqlBody body, HttpContext http, SilverService silver, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "SQL can read every table, so it needs access to all of them.");
            return Results.Ok(await silver.QueryAsync(projectId, body.Query ?? "", body.MaxRows ?? 1000, ct));
        });

        // ---------------------------------------------------------------- Gold

        p.MapGet("/gold", async (string projectId, HttpContext http, GoldService gold, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await gold.ListAsync(a.Principal, projectId, ct));
        });

        p.MapPost("/gold", async (string projectId, GoldBody body, HttpContext http, GoldService gold, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            if (body.Definition is null) throw new ApiError(422, "invalid", "Send a definition: source, groupBy, measures.");
            var view = await gold.DefineAsync(a.Principal, projectId, body.Name, body.Description, body.Definition, body.Shared ?? false, body.MinGroupSize ?? 1, ct);
            await gold.RefreshAsync(projectId, view.Name, ct);
            return Results.Json((await gold.ListAsync(a.Principal, projectId, ct)).Single(v => v.Name == view.Name), statusCode: 201);
        });

        p.MapGet("/gold/{name}", async (string projectId, string name, string? order, int? limit, bool? refresh, HttpContext http, GoldService gold, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var filters = http.Request.Query.Where(q => q.Key is not ("order" or "limit" or "refresh")).ToDictionary(q => q.Key, q => q.Value.ToString());
            return Results.Ok(await gold.ReadAsync(a.Principal, projectId, name, filters, order, limit ?? 1000, refresh ?? true, ct));
        });

        p.MapPost("/gold/{name}/refresh", async (string projectId, string name, HttpContext http, GoldService gold, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            await gold.ReadAsync(a.Principal, projectId, name, new Dictionary<string, string>(), null, 1, refresh: false, ct); // Checks read access.
            return Results.Ok(await gold.RefreshAsync(projectId, name, ct));
        });

        p.MapPost("/gold/{name}/rebuild", async (string projectId, string name, HttpContext http, GoldService gold, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await gold.RebuildAsync(a.Principal, projectId, name, ct));
        });

        p.MapGet("/gold/{name}/verify", async (string projectId, string name, HttpContext http, GoldService gold, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await gold.VerifyAsync(a.Principal, projectId, name, ct));
        });

        p.MapPut("/gold/{name}/sharing", async (string projectId, string name, ShareBody body, HttpContext http, GoldService gold, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await gold.ShareAsync(a.Principal, projectId, name, body.Shared, body.MinGroupSize, ct));
        });

        // ---------------------------------------------------------------- Vectors

        p.MapPost("/collections/{collection}/search", async (string projectId, string collection, Vectors.SearchRequest body, HttpContext http,
            Vectors.VectorService vectors, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await vectors.SearchAsync(a.Principal, projectId, collection, body, ct));
        });

        p.MapGet("/embeddings", async (string projectId, HttpContext http, Vectors.VectorService vectors, IServiceProvider sp, CancellationToken ct) =>
        {
            await Access(http, projectId);
            var embedder = Vectors.EmbedderFactory.Create(sp);
            return Results.Ok(new { provider = embedder?.Name ?? "none", sendsTextTo = embedder?.Destination, fields = await vectors.StatusAsync(projectId, ct) });
        });

        // ---------------------------------------------------------------- Bronze: kept import sources

        p.MapGet("/imports", async (string projectId, HttpContext http, Import.ImportService imports, CancellationToken ct) =>
        {
            await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await imports.SourcesAsync(projectId, ct));
        });

        p.MapGet("/imports/{id}/source", async (string projectId, string id, HttpContext http, Import.ImportService imports, CancellationToken ct) =>
        {
            await Access(http, projectId, ownerOnly: true);
            var (kept, bytes) = await imports.OpenSourceAsync(projectId, id, ct);
            http.Response.Headers["X-Anchorbase-Sha256"] = kept.Sha256;
            return Results.File(bytes, kept.Key.EndsWith(".json", StringComparison.Ordinal) ? "application/json" : "text/plain", Path.GetFileName(kept.Key));
        });

        // ---------------------------------------------------------------- Lake

        p.MapGet("/lake", async (string projectId, HttpContext http, Lake.LakeService lake, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "The lake holds every table and the audit log, so it needs access to all of them.");
            return Results.Ok(new { status = await lake.StatusAsync(projectId, ct), files = await lake.FilesAsync(projectId, ct) });
        });

        p.MapPost("/lake/export", async (string projectId, ExportBody? body, HttpContext http, Lake.LakeService lake, CancellationToken ct) =>
        {
            await Access(http, projectId, ownerOnly: true);
            var audit = await lake.ExportAuditAsync(projectId, ct);
            var silver = body?.Silver ?? true ? await lake.ExportSilverAsync(projectId, ct) : [];
            var gold = body?.Gold ?? true ? await lake.ExportGoldAsync(projectId, ct) : [];
            return Results.Ok(new { audit, silver, gold });
        });

        p.MapGet("/lake/verify", async (string projectId, HttpContext http, Lake.LakeService lake, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "Checking the lake needs access to the audit log.");
            return Results.Ok(await lake.VerifyAuditAsync(projectId, ct));
        });

        p.MapGet("/lake/files/{**path}", async (string projectId, string path, HttpContext http, Lake.LakeService lake, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "The lake holds every table, so it needs access to all of them.");
            var stream = await lake.OpenAsync(projectId, path, ct);
            var type = path.EndsWith(".json", StringComparison.Ordinal) ? "application/json" : "application/vnd.apache.parquet";
            return Results.Stream(stream, type, Path.GetFileName(path));
        });

        p.MapDelete("/gold/{name}", async (string projectId, string name, HttpContext http, GoldService gold, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            await gold.DropAsync(a.Principal, projectId, name, ct);
            return Results.NoContent();
        });
    }
}
