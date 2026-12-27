using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Realtime;
using Anchorbase.Api.Security;
using Anchorbase.Api.Storage;
using Anchorbase.Api.Webhooks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>Agents (A2A), realtime, storage, webhooks and the project overview.</summary>
public static class PlatformApi
{
    public sealed record RegisterAgentBody(string Name, string Url, string? AuthHeader, bool? RequireApproval);
    public sealed record HandoffBody(string Agent, string? Text, JsonObject? Data, string? Reason);
    public sealed record NoteBody(string? Note);
    public sealed record BroadcastBody(string Channel, string Event, JsonElement? Payload);
    public sealed record CreateBucketBody(string Name, bool? Public, long? MaxBytes, List<string>? AllowedTypes);
    public sealed record SignBody(string Path, int? ExpiresIn, TransformBody? Transform);
    public sealed record TransformBody(int? Width, int? Height, string? Resize, int? Quality, string? Format);
    public sealed record CreateWebhookBody(string Url, List<string>? Collections);
    public sealed record ImportBody(Import.ImportSource Source, List<string>? Tables, Dictionary<string, string>? Rename);

    public static void MapPlatformApi(this WebApplication app)
    {
        var p = app.MapGroup("/v1/projects/{projectId}");

        Task<ProjectAccess> Access(HttpContext http, string projectId, bool ownerOnly = false) =>
            Security.Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId, ownerOnly);

        // ---------------------------------------------------------------- Overview

        p.MapGet("/overview", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (a.Principal.IsAgent) throw new ApiError(403, "forbidden", "The overview is for people.");
            return Results.Ok(new
            {
                project = Services.ProjectDto.From(a.Project),
                collections = await db.Collections.CountAsync(c => c.ProjectId == projectId, ct),
                records = await db.Records.CountAsync(r => r.ProjectId == projectId && !r.Deleted && !r.Collection.StartsWith("~"), ct),
                pendingProposals = await db.Proposals.CountAsync(x => x.ProjectId == projectId && x.Status == ProposalStatus.Pending, ct),
                pendingHandoffs = await db.Handoffs.CountAsync(x => x.ProjectId == projectId && x.Status == HandoffStatus.Pending, ct),
                decidedProposals = await db.Proposals.CountAsync(x => x.ProjectId == projectId && x.Status != ProposalStatus.Pending, ct),
                agentActions = await db.AuditEntries.CountAsync(e => e.ProjectId == projectId && e.ActorKind == "agent", ct),
                imports = await db.AuditEntries.CountAsync(e => e.ProjectId == projectId && e.Action == "import.completed", ct),
                agents = await db.RemoteAgents.CountAsync(x => x.ProjectId == projectId && x.RemovedAt == null, ct),
                agentKeys = await db.ApiKeys.CountAsync(k => k.ProjectId == projectId && k.Kind == "agent" && k.RevokedAt == null, ct),
                a2aTasks = await db.A2aTasks.CountAsync(t => t.ProjectId == projectId, ct),
                buckets = await db.Buckets.CountAsync(b => b.ProjectId == projectId, ct),
                files = await db.Files.CountAsync(f => f.ProjectId == projectId, ct),
                fileBytes = await db.Files.Where(f => f.ProjectId == projectId).SumAsync(f => (long?)f.Size, ct) ?? 0,
                webhooks = await db.Webhooks.CountAsync(w => w.ProjectId == projectId, ct),
                auditEntries = a.Project.LastSeq,
                endpoints = new
                {
                    rest = $"{A2aServer.BaseUrl(http, opt.Value)}/v1/projects/{projectId}",
                    mcp = $"{A2aServer.BaseUrl(http, opt.Value)}/mcp",
                    a2a = $"{A2aServer.BaseUrl(http, opt.Value)}/a2a/{projectId}",
                    agentCard = $"{A2aServer.BaseUrl(http, opt.Value)}/a2a/{projectId}/.well-known/agent-card.json",
                    realtime = $"{A2aServer.BaseUrl(http, opt.Value)}/v1/projects/{projectId}/realtime",
                },
            });
        });

        // ---------------------------------------------------------------- Agent2Agent

        p.MapGet("/agents", async (string projectId, HttpContext http, HandoffService handoffs, CancellationToken ct) =>
        {
            await Access(http, projectId);
            return Results.Ok(await handoffs.ListAgentsAsync(projectId, ct));
        });

        p.MapPost("/agents", async (string projectId, RegisterAgentBody body, HttpContext http, HandoffService handoffs, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            var agent = await handoffs.RegisterAsync(a.Principal, projectId, body.Name, body.Url, body.AuthHeader,
                body.RequireApproval ?? true, ct);
            return Results.Json(agent, statusCode: 201);
        });

        p.MapDelete("/agents/{agentId}", async (string projectId, string agentId, HttpContext http, HandoffService handoffs, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await handoffs.RemoveAsync(a.Principal, projectId, agentId, ct));
        });

        p.MapGet("/handoffs", async (string projectId, string? status, HttpContext http, HandoffService handoffs, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await handoffs.ListAsync(a.Principal, projectId, status, ct));
        });

        p.MapPost("/handoffs", async (string projectId, HandoffBody body, HttpContext http, HandoffService handoffs, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var h = await handoffs.RequestAsync(a.Principal, projectId, body.Agent, body.Text, body.Data, body.Reason, ct);
            return Results.Json(h, statusCode: h.Status == HandoffStatus.Pending ? 202 : 201);
        });

        p.MapGet("/handoffs/{handoffId}", async (string projectId, string handoffId, HttpContext http, HandoffService handoffs, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await handoffs.GetAsync(a.Principal, projectId, handoffId, ct));
        });

        p.MapPost("/handoffs/{handoffId}/approve", async (string projectId, string handoffId, NoteBody? body, HttpContext http, HandoffService handoffs, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await handoffs.ApproveAsync(a.Principal, projectId, handoffId, body?.Note, ct));
        });

        p.MapPost("/handoffs/{handoffId}/reject", async (string projectId, string handoffId, NoteBody? body, HttpContext http, HandoffService handoffs, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await handoffs.RejectAsync(a.Principal, projectId, handoffId, body?.Note, ct));
        });

        p.MapGet("/a2a/tasks", async (string projectId, HttpContext http, AnchorDb db, CancellationToken ct) =>
        {
            await Access(http, projectId, ownerOnly: true);
            var tasks = await db.A2aTasks.AsNoTracking().Where(t => t.ProjectId == projectId)
                .OrderByDescending(t => t.CreatedAt).Take(200).ToListAsync(ct);
            var keyNames = await db.ApiKeys.AsNoTracking().Where(k => k.ProjectId == projectId)
                .ToDictionaryAsync(k => k.Id, k => k.Name, ct);
            return Results.Ok(tasks.Select(t => new
            {
                t.Id, t.Skill, t.State, t.StatusText, t.ProposalId, t.CreatedAt, t.UpdatedAt,
                from = keyNames.GetValueOrDefault(t.KeyId, t.KeyId),
                input = Json.Parse(t.InputJson),
            }));
        });

        // ---------------------------------------------------------------- Realtime

        p.MapGet("/realtime", async (string projectId, long? since, string? collections, string? channels, string? presence, HttpContext http) =>
        {
            var a = await Access(http, projectId);
            await RealtimeStream.RunAsync(http, a.Principal, projectId, since ?? a.Project.LastSeq,
                SplitList(collections), SplitList(channels) ?? [], presence, http.RequestServices);
        });

        p.MapPost("/realtime/broadcast", async (string projectId, BroadcastBody body, HttpContext http, RealtimeHub hub) =>
        {
            var a = await Access(http, projectId);
            if (string.IsNullOrWhiteSpace(body.Channel) || string.IsNullOrWhiteSpace(body.Event))
                throw new ApiError(422, "invalid", "channel and event are required.");
            var delivered = await hub.BroadcastAsync(projectId, body.Channel, body.Event, body.Payload, a.Principal.Actor);
            return Results.Ok(new { delivered });
        });

        p.MapGet("/realtime/presence", async (string projectId, string channel, HttpContext http, RealtimeHub hub) =>
        {
            await Access(http, projectId);
            return Results.Ok(await hub.MembersAsync(projectId, channel));
        });

        // ---------------------------------------------------------------- Storage

        p.MapGet("/buckets", async (string projectId, HttpContext http, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await storage.ListBucketsAsync(a.Principal, projectId, ct));
        });

        p.MapPost("/buckets", async (string projectId, CreateBucketBody body, HttpContext http, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            var bucket = await storage.CreateBucketAsync(a.Principal, projectId, body.Name, body.Public ?? false, body.MaxBytes, body.AllowedTypes, ct);
            return Results.Json(bucket, statusCode: 201);
        });

        p.MapDelete("/buckets/{bucket}", async (string projectId, string bucket, HttpContext http, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await storage.DeleteBucketAsync(a.Principal, projectId, bucket, ct));
        });

        p.MapGet("/buckets/{bucket}/files", async (string projectId, string bucket, string? prefix, HttpContext http, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            return Results.Ok(await storage.ListFilesAsync(a.Principal, projectId, bucket, prefix, ct));
        });

        p.MapPut("/buckets/{bucket}/files/{**path}", async (string projectId, string bucket, string path, HttpContext http, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var upsert = !string.Equals(http.Request.Headers["x-upsert"].ToString(), "false", StringComparison.OrdinalIgnoreCase);
            var reason = http.Request.Headers["x-reason"].ToString();
            var file = await storage.UploadAsync(a.Principal, projectId, bucket, path, http.Request.ContentType, http.Request.Body, ct, upsert, reason);
            // An upload that needs approval is held: 202, and the proposal a person decides.
            if (file.Proposal is { } held) return Results.Json(new { status = "pending", proposal = held, file = file with { Proposal = null } }, statusCode: 202);
            return Results.Json(file, statusCode: file.Version == 1 ? 201 : 200);
        }).DisableAntiforgery();

        p.MapGet("/buckets/{bucket}/files/{**path}", async (string projectId, string bucket, string path, HttpContext http, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var file = await storage.FindAsync(a.Principal, projectId, bucket, path, trusted: false, ct);
            return await DownloadAsync(http, storage, file, ct);
        });

        p.MapDelete("/buckets/{bucket}/files/{**path}", async (string projectId, string bucket, string path, HttpContext http, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var deleted = await storage.DeleteFileAsync(a.Principal, projectId, bucket, path, ct, http.Request.Headers["x-reason"].ToString());
            if (deleted.Proposal is { } held) return Results.Json(new { status = "pending", proposal = held }, statusCode: 202);
            return Results.Ok(deleted);
        });

        // A held upload's content, for the person deciding it.
        p.MapGet("/proposals/{proposalId}/file", async (string projectId, string proposalId, HttpContext http, StorageService storage, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var (content, type, path) = await storage.HeldContentAsync(a.Principal, projectId, proposalId, ct);
            http.Response.Headers["X-Content-Type-Options"] = "nosniff";
            // Shown as a download, never run in the page: it has not been approved yet.
            return Results.Stream(content, type.StartsWith("image/", StringComparison.Ordinal) && type != "image/svg+xml" ? type : "application/octet-stream",
                fileDownloadName: type.StartsWith("image/", StringComparison.Ordinal) && type != "image/svg+xml" ? null : Path.GetFileName(path));
        });

        p.MapPost("/buckets/{bucket}/sign", async (string projectId, string bucket, SignBody body, HttpContext http, StorageService storage, ImageTransformer images, IOptions<AnchorOptions> opt, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            // With a transformation, the link is to the resized image (the signature covers the file, not the size).
            var transform = body.Transform is { } t ? ImageTransform.From(t.Width, t.Height, t.Resize, t.Quality, t.Format, images.MaxDimension) : null;
            var (url, expiresAt) = await storage.SignAsync(a.Principal, projectId, bucket, body.Path, body.ExpiresIn ?? 3600, ct);
            if (transform is not null) url = url.Replace("/storage/v1/signed/", "/storage/v1/render/image/signed/", StringComparison.Ordinal) + "&" + transform.Query();
            return Results.Ok(new { url = A2aServer.BaseUrl(http, opt.Value) + url, path = url, expiresAt });
        });

        // Public and signed downloads: no key. A region check still applies.
        app.MapGet("/storage/v1/public/{projectId}/{bucket}/{**path}", async (string projectId, string bucket, string path, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, StorageService storage, CancellationToken ct) =>
        {
            await Regions.Residency.RequireHereAsync(http.RequestServices, db, opt.Value, projectId, ct, "No such file.");
            var file = await storage.FindAsync(null, projectId, bucket, path, trusted: false, ct);
            return await DownloadAsync(http, storage, file, ct);
        });

        app.MapGet("/storage/v1/signed/{projectId}/{bucket}/{**path}", async (string projectId, string bucket, string path, long exp, string sig, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, StorageService storage, CancellationToken ct) =>
        {
            await Regions.Residency.RequireHereAsync(http.RequestServices, db, opt.Value, projectId, ct, "No such file.");
            var clean = StorageService.CheckPath(path);
            if (!storage.VerifySignature(projectId, bucket, clean, exp, sig))
                throw new ApiError(403, "invalid_signature", "This link is invalid or has expired.");
            var file = await storage.FindAsync(null, projectId, bucket, clean, trusted: true, ct);
            return await DownloadAsync(http, storage, file, ct);
        });

        // Resumable uploads (tus) and transformed images.
        app.MapStorageUploads();

        // ---------------------------------------------------------------- Import

        p.MapPost("/import/preview", async (string projectId, ImportBody body, HttpContext http, Import.ImportService import, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await import.PreviewAsync(a.Principal, projectId, body.Source, ct));
        });

        p.MapPost("/import/apply", async (string projectId, ImportBody body, HttpContext http, Import.ImportService import, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await import.ApplyAsync(a.Principal, projectId, body.Source, body.Tables, body.Rename, ct));
        });

        // ---------------------------------------------------------------- Webhooks

        p.MapGet("/webhooks", async (string projectId, HttpContext http, WebhookService hooks, CancellationToken ct) =>
        {
            await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await hooks.ListAsync(projectId, ct));
        });

        p.MapPost("/webhooks", async (string projectId, CreateWebhookBody body, HttpContext http, WebhookService hooks, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Json(await hooks.CreateAsync(a.Principal, projectId, body.Url, body.Collections, ct), statusCode: 201);
        });

        p.MapPost("/webhooks/{id}/pause", async (string projectId, string id, HttpContext http, WebhookService hooks, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await hooks.SetActiveAsync(a.Principal, projectId, id, false, ct));
        });

        p.MapPost("/webhooks/{id}/resume", async (string projectId, string id, HttpContext http, WebhookService hooks, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await hooks.SetActiveAsync(a.Principal, projectId, id, true, ct));
        });

        p.MapDelete("/webhooks/{id}", async (string projectId, string id, HttpContext http, WebhookService hooks, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await hooks.DeleteAsync(a.Principal, projectId, id, ct));
        });

        p.MapGet("/webhooks/{id}/deliveries", async (string projectId, string id, HttpContext http, WebhookService hooks, CancellationToken ct) =>
        {
            await Access(http, projectId, ownerOnly: true);
            return Results.Ok(await hooks.DeliveriesAsync(projectId, id, ct));
        });
    }

    /// <summary>A file as stored, or resized and converted when the query asks (width, height, resize, quality, format).</summary>
    private static async Task<IResult> DownloadAsync(HttpContext http, StorageService storage, StoredFile file, CancellationToken ct)
    {
        if (ImageTransform.Requested(http.Request.Query)) return await StorageUploadApi.RenderAsync(http, file, ct);
        return Serve(http, file, await storage.OpenBlobAsync(file, ct));
    }

    private static IResult Serve(HttpContext http, StoredFile file, Stream stream)
    {
        http.Response.Headers.ETag = $"\"{file.Sha256}\"";
        if (file.CacheControl is { } cache) http.Response.Headers.CacheControl = cache;
        http.Response.Headers["X-Content-Type-Options"] = "nosniff";
        // Never let an uploaded HTML or SVG file run as a page on this origin.
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; img-src 'self'; style-src 'unsafe-inline'; sandbox";
        var name = Path.GetFileName(file.Path);
        var inline = file.ContentType.StartsWith("image/", StringComparison.Ordinal) && file.ContentType != "image/svg+xml"
                     || file.ContentType is "application/pdf" or "text/plain";
        return Results.Stream(stream, file.ContentType, inline ? null : name, enableRangeProcessing: true);
    }

    private static IReadOnlyCollection<string>? SplitList(string? s) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}
