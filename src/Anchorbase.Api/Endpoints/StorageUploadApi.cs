using System.Globalization;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Storage;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// Resumable uploads (tus 1.0, as Supabase Storage has them at /storage/v1/upload/resumable) and image
/// transformations on download (/storage/v1/render/image/...).
/// </summary>
public static class StorageUploadApi
{
    /// <summary>
    /// Where uploads start: the project's own path (for the studio, browsers and app users), and Supabase's path, which
    /// takes the project from the key.
    /// </summary>
    private static readonly string[] Roots = ["/storage/v1/upload/resumable", "/v1/projects/{projectId}/storage/upload/resumable"];

    public static void MapStorageUploads(this WebApplication app)
    {
        foreach (var root in Roots)
        {
            app.MapMethods(root, ["OPTIONS"], Describe);
            app.MapMethods(root + "/{uploadId}", ["OPTIONS"], Describe);
            app.MapPost(root, CreateAsync).DisableAntiforgery();
            app.MapMethods(root + "/{uploadId}", ["HEAD"], HeadAsync);
            app.MapPatch(root + "/{uploadId}", PatchAsync).DisableAntiforgery();
            app.MapDelete(root + "/{uploadId}", TerminateAsync);
            // For clients that can only send GET and POST.
            app.MapPost(root + "/{uploadId}", (HttpContext http, string uploadId, CancellationToken ct) =>
                http.Request.Headers["X-HTTP-Method-Override"].ToString().ToUpperInvariant() switch
                {
                    "PATCH" => PatchAsync(http, uploadId, ct),
                    "DELETE" => TerminateAsync(http, uploadId, ct),
                    "HEAD" => HeadAsync(http, uploadId, ct),
                    _ => throw new ApiError(405, "method_not_allowed", "Send PATCH, HEAD or DELETE (or POST with X-HTTP-Method-Override)."),
                }).DisableAntiforgery();
        }

        // ---------------------------------------------------------------- Image transformations

        app.MapGet("/storage/v1/render/image/public/{projectId}/{bucket}/{**path}", async (string projectId, string bucket, string path, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, StorageService storage, CancellationToken ct) =>
        {
            await Regions.Residency.RequireHereAsync(http.RequestServices, db, opt.Value, projectId, ct, "No such file.");
            var file = await storage.FindAsync(null, projectId, bucket, path, trusted: false, ct);
            return await RenderAsync(http, file, ct);
        });

        app.MapGet("/storage/v1/render/image/signed/{projectId}/{bucket}/{**path}", async (string projectId, string bucket, string path, long exp, string sig, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, StorageService storage, CancellationToken ct) =>
        {
            await Regions.Residency.RequireHereAsync(http.RequestServices, db, opt.Value, projectId, ct, "No such file.");
            var clean = StorageService.CheckPath(path);
            if (!storage.VerifySignature(projectId, bucket, clean, exp, sig))
                throw new ApiError(403, "invalid_signature", "This link is invalid or has expired.");
            var file = await storage.FindAsync(null, projectId, bucket, clean, trusted: true, ct);
            return await RenderAsync(http, file, ct);
        });

        app.MapGet("/storage/v1/render/image/authenticated/{projectId}/{bucket}/{**path}", async (string projectId, string bucket, string path, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var file = await storage.FindAsync(a.Principal, projectId, bucket, path, trusted: false, ct);
            return await RenderAsync(http, file, ct);
        });
    }

    /// <summary>A transformed image of a file the caller may read, from the query (width, height, resize, quality, format).</summary>
    public static async Task<IResult> RenderAsync(HttpContext http, StoredFile file, CancellationToken ct)
    {
        var transformer = http.RequestServices.GetRequiredService<ImageTransformer>();
        var t = ImageTransform.Parse(http.Request.Query, transformer.MaxDimension);
        var etag = ImageTransformer.ETag(file, t);
        http.Response.Headers.ETag = etag;
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        if (file.CacheControl is { } cache) http.Response.Headers.CacheControl = cache;
        if (http.Request.Headers.IfNoneMatch.ToString() == etag) return Results.StatusCode(304);
        var rendered = await transformer.RenderAsync(file, t, ct);
        return Results.Stream(rendered.Content, rendered.ContentType);
    }

    // ---------------------------------------------------------------- tus

    private static IResult Describe(HttpContext http)
    {
        var h = http.Response.Headers;
        h["Tus-Resumable"] = ResumableUploads.TusVersion;
        h["Tus-Version"] = ResumableUploads.TusVersion;
        h["Tus-Extension"] = ResumableUploads.TusExtensions;
        h["Tus-Max-Size"] = ResumableUploads.MaxSize.ToString(CultureInfo.InvariantCulture);
        return Results.NoContent();
    }

    /// <summary>Creation, and creation-with-upload when the request carries the first bytes.</summary>
    private static async Task<IResult> CreateAsync(HttpContext http, CancellationToken ct)
    {
        var (access, uploads) = await BeginAsync(http);
        var req = http.Request;
        if (req.Headers.ContainsKey("Upload-Defer-Length"))
            throw new ApiError(400, "invalid", "Send Upload-Length: uploads of unknown length are not supported.");
        if (!long.TryParse(req.Headers["Upload-Length"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var length))
            throw new ApiError(400, "invalid", "Send Upload-Length: the size of the whole file in bytes.");
        var upsert = !string.Equals(req.Headers["x-upsert"].ToString(), "false", StringComparison.OrdinalIgnoreCase);

        var upload = await uploads.CreateAsync(access.Principal, access.Project.Id, length, req.Headers["Upload-Metadata"].ToString(), upsert, ct);
        var opt = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value;
        http.Response.Headers.Location = $"{A2aServer.BaseUrl(http, opt)}{req.PathBase}{req.Path.Value?.TrimEnd('/')}/{upload.Id}";
        http.Response.Headers["Upload-Expires"] = upload.ExpiresAt.ToString("r", CultureInfo.InvariantCulture);

        var withBytes = IsPart(req) && (req.ContentLength is > 0 || req.Headers.TransferEncoding.Count > 0);
        if (withBytes || length == 0)
        {
            Unlimit(http);
            var appended = await uploads.AppendAsync(access.Principal, access.Project.Id, upload.Id, 0, withBytes ? req.Body : Stream.Null, ct);
            Progress(http, appended);
        }

        return Results.StatusCode(201);
    }

    private static async Task<IResult> HeadAsync(HttpContext http, string uploadId, CancellationToken ct)
    {
        var (access, uploads) = await BeginAsync(http);
        var upload = await uploads.FindAsync(access.Principal, access.Project.Id, uploadId, ct);
        var h = http.Response.Headers;
        h["Upload-Offset"] = upload.Offset.ToString(CultureInfo.InvariantCulture);
        h["Upload-Length"] = upload.Length.ToString(CultureInfo.InvariantCulture);
        h["Upload-Expires"] = upload.ExpiresAt.ToString("r", CultureInfo.InvariantCulture);
        if (upload.Metadata.Length > 0) h["Upload-Metadata"] = upload.Metadata;
        h.CacheControl = "no-store";
        return Results.Ok();
    }

    private static async Task<IResult> PatchAsync(HttpContext http, string uploadId, CancellationToken ct)
    {
        var (access, uploads) = await BeginAsync(http);
        if (!IsPart(http.Request))
            throw new ApiError(415, "unsupported_media_type", "Send the bytes with Content-Type: application/offset+octet-stream.");
        if (!long.TryParse(http.Request.Headers["Upload-Offset"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var offset))
            throw new ApiError(400, "invalid", "Send Upload-Offset: where these bytes start.");
        Unlimit(http);
        var appended = await uploads.AppendAsync(access.Principal, access.Project.Id, uploadId, offset, http.Request.Body, ct);
        Progress(http, appended);
        return Results.NoContent();
    }

    private static async Task<IResult> TerminateAsync(HttpContext http, string uploadId, CancellationToken ct)
    {
        var (access, uploads) = await BeginAsync(http);
        await uploads.TerminateAsync(access.Principal, access.Project.Id, uploadId, ct);
        return Results.NoContent();
    }

    /// <summary>The tus version check, then the caller and their project: from the path, or from the key on Supabase's path.</summary>
    private static async Task<(ProjectAccess Access, ResumableUploads Uploads)> BeginAsync(HttpContext http)
    {
        http.Response.Headers["Tus-Resumable"] = ResumableUploads.TusVersion;
        if (http.Request.Headers["Tus-Resumable"].ToString() != ResumableUploads.TusVersion)
        {
            http.Response.Headers["Tus-Version"] = ResumableUploads.TusVersion;
            throw new ApiError(412, "tus_version", $"Send Tus-Resumable: {ResumableUploads.TusVersion}.");
        }

        var projectId = http.GetRouteValue("projectId") as string ?? http.GetPrincipal()?.ProjectId
                        ?? throw new ApiError(401, "unauthorized",
                            "Send a project key: 'Authorization: Bearer <key>'. Signed in to the studio, use /v1/projects/{id}/storage/upload/resumable.");
        var services = http.RequestServices;
        var access = await Access.ForProjectAsync(http, services.GetRequiredService<AnchorDb>(),
            services.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId);
        return (access, services.GetRequiredService<ResumableUploads>());
    }

    private static bool IsPart(HttpRequest req) =>
        string.Equals(req.ContentType?.Split(';')[0].Trim(), "application/offset+octet-stream", StringComparison.OrdinalIgnoreCase);

    /// <summary>A part may be larger than the server's usual request limit; the upload's own length limits it instead.</summary>
    private static void Unlimit(HttpContext http)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = null;
    }

    private static void Progress(HttpContext http, ResumableUploads.Appended appended)
    {
        http.Response.Headers["Upload-Offset"] = appended.Upload.Offset.ToString(CultureInfo.InvariantCulture);
        http.Response.Headers["Upload-Expires"] = appended.Upload.ExpiresAt.ToString("r", CultureInfo.InvariantCulture);
        if (appended.File is { } file) http.Response.Headers["X-Anchorbase-Sha256"] = file.Sha256;
        // Finished, but held for a person's approval: the proposal to watch for.
        if (appended.File?.Proposal is { } held) http.Response.Headers["X-Anchorbase-Proposal"] = held.Id;
    }
}
