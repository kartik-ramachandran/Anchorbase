using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

public static class Api
{
    public sealed record CreateProjectBody(string Name);
    public sealed record CreateKeyBody(string Name, string Kind, string? Role, List<Grant>? Grants);
    public sealed record CreateCollectionBody(string Name, string? Description, List<FieldDef> Fields);
    public sealed record CreateRecordBody(string? Id, JsonObject? Data, string? Reason);
    public sealed record UpdateRecordBody(JsonObject? Data, long? BaseVersion, string? Reason);
    public sealed record DecideBody(string? Note);
    public sealed record PushBody(List<SyncService.PushChange> Changes);
    public sealed record IndexBody(List<string>? Fields);

    public static void MapAnchorbaseApi(this WebApplication app)
    {
        app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

        // What a compliance reviewer asks first: where does the data live?
        app.MapGet("/v1/residency", (IOptions<AnchorOptions> opt, AnchorDb db, HttpContext http) => Results.Ok(new
        {
            region = opt.Value.Region,
            cloud = opt.Value.Cloud,
            database = AnchorDb.IsPostgres(db.Database.GetConnectionString() ?? "") ? "postgresql" : "sqlite",
            files = opt.Value.Blobs.Provider,
            embeddings = Vectors.EmbedderFactory.Create(http.RequestServices) is { } e ? new { provider = e.Name, sendsTextTo = e.Destination } : null,
            statement = $"Every project on this deployment is pinned to {opt.Value.Region}. Its records, audit log and keys " +
                        "are stored only in this deployment's database, and requests for a project pinned elsewhere are refused.",
        }));

        app.MapGet("/v1/packs", (PackCatalog packs) => Results.Ok(packs.All));

        // Who am I: lets a client (the console) find its project from the key alone.
        app.MapGet("/v1/me", async (HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt) =>
        {
            if (http.GetPrincipal() is null && http.Items[Accounts.AccountApi.UserItem] is Accounts.SessionUser signedIn)
                return Results.Ok(new { keyId = signedIn.User.Id, name = signedIn.User.Name, kind = "user", user = Accounts.UserDto.From(signedIn.User) });
            var principal = http.GetPrincipal() ?? throw new ApiError(401, "unauthorized", "Send a key: 'Authorization: Bearer <key>'.");
            if (principal.ProjectId is null)
                return Results.Ok(new { keyId = principal.KeyId, name = principal.Name, kind = "admin" });
            var a = await Access.ForProjectAsync(http, db, opt.Value, principal.ProjectId);
            return Results.Ok(new
            {
                keyId = principal.KeyId,
                name = principal.Name,
                kind = principal.Kind.ToString().ToLowerInvariant(),
                project = ProjectDto.From(a.Project),
            });
        });

        app.MapPost("/v1/projects", async (CreateProjectBody body, HttpContext http, AdminService admin, CancellationToken ct) =>
        {
            var principal = http.GetPrincipal() ?? throw new ApiError(401, "unauthorized", "Send the platform admin key.");
            var (project, owner) = await admin.CreateProjectAsync(principal, body.Name, ct);
            return Results.Json(new { project, ownerKey = owner }, statusCode: 201);
        });

        var p = app.MapGroup("/v1/projects/{projectId}");

        p.MapGet("", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var pr = a.Principal;
            return Results.Ok(new
            {
                a.Project.Id, a.Project.Name, a.Project.Region, a.Project.CreatedAt, a.Project.LastSeq,
                access = new
                {
                    role = pr.IsPerson ? pr.ProjectRole : pr.IsOwner ? "admin" : "agent",
                    manage = pr.IsOwner,
                    approve = pr.CanApprove,
                    audit = pr.CanReadAudit,
                    grants = pr.IsOwner ? null : pr.Grants,
                },
            });
        });

        // ---- Keys ----
        p.MapGet("/keys", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin, CancellationToken ct) =>
        {
            await Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            return Results.Ok(await admin.ListKeysAsync(projectId, ct));
        });

        p.MapPost("/keys", async (string projectId, CreateKeyBody body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            var created = await admin.CreateKeyAsync(a.Principal, projectId, body.Name, body.Kind, body.Role, body.Grants, ct);
            return Results.Json(created, statusCode: 201);
        });

        p.MapDelete("/keys/{keyId}", async (string projectId, string keyId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            return Results.Ok(await admin.RevokeKeyAsync(a.Principal, projectId, keyId, ct));
        });

        // ---- Collections and packs ----
        p.MapGet("/collections", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            return Results.Ok(await admin.ListCollectionsAsync(a.Principal, projectId, ct));
        });

        // Rows per table, for the tables the caller can see; ?schema=crm narrows it to one schema.
        p.MapGet("/collection-counts", async (string projectId, string? schema, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var names = (await admin.ListCollectionsAsync(a.Principal, projectId, ct)).Select(c => c.Name)
                .Where(n => string.IsNullOrEmpty(schema) || (schema == "public" ? !n.Contains('.') : n.StartsWith(schema + ".", StringComparison.Ordinal)))
                .ToList();
            var counts = await db.Records.Where(r => r.ProjectId == projectId && !r.Deleted && names.Contains(r.Collection))
                .GroupBy(r => r.Collection).Select(g => new { g.Key, Rows = g.LongCount() })
                .ToDictionaryAsync(x => x.Key, x => x.Rows, ct);
            return Results.Ok(names.ToDictionary(n => n, n => counts.GetValueOrDefault(n)));
        });

        p.MapPost("/collections", async (string projectId, CreateCollectionBody body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            var created = await admin.CreateCollectionAsync(a.Principal, projectId, body.Name, body.Description, body.Fields ?? [], ct);
            return Results.Json(created, statusCode: 201);
        });

        p.MapPost("/packs/{pack}/install", async (string projectId, string pack, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin,
            Gold.GoldService gold, PackCatalog packs, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            var installed = await admin.InstallPackAsync(a.Principal, projectId, pack, ct);
            // Its gold tables come after its tables, as writes of their own.
            var goldTables = await gold.InstallFromPackAsync(a.Principal, projectId, packs.Find(pack)!, ct);
            return Results.Ok(new { installed.Pack, installed.Created, installed.AlreadyPresent, installed.Roles, gold = goldTables });
        });

        // ---- Field indexes (like CREATE INDEX) ----
        p.MapGet("/collections/{collection}/indexes", async (string projectId, string collection, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            RequireRead(a.Principal, collection);
            var def = await RecordService.FindCollectionAsync(db, projectId, collection, ct) ?? throw new ApiError(404, "not_found", $"No table '{collection}'.");
            return Results.Ok(CollectionDto.From(def).Indexes);
        });

        p.MapPost("/collections/{collection}/indexes", async (string projectId, string collection, IndexBody body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            return Results.Json(await admin.CreateIndexAsync(a.Principal, projectId, collection, body.Fields, ct), statusCode: 201);
        });

        p.MapDelete("/collections/{collection}/indexes/{name}", async (string projectId, string collection, string name, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AdminService admin, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            await admin.DropIndexAsync(a.Principal, projectId, collection, name, ct);
            return Results.Ok(new { dropped = name });
        });

        // ---- Records ----
        var r = p.MapGroup("/collections/{collection}/records");

        r.MapGet("", async (string projectId, string collection, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, QueryService query, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            RequireRead(a.Principal, collection);

            // PostgREST-style filters, order, paging and select (what Supabase clients send). Without an order, the
            // newest rows come back, oldest first, as before.
            var q = RestQuery.Parse(http.Request.Query);
            var order = q.Ordered ? q.Order : [new Sort(QueryService.SeqField, Descending: true)];
            var wantsCount = http.Request.Headers["Prefer"].ToString().Contains("count=exact", StringComparison.OrdinalIgnoreCase);
            var page = await query.RunAsync(a.Principal, projectId, new RecordQuery(collection, q.Where, order, q.Offset, q.Limit, wantsCount), ct);
            var rows = q.Ordered ? page.Rows : page.Rows.Reverse().ToList();

            if (page.Total is { } total)
                http.Response.Headers["Content-Range"] = rows.Count == 0 ? $"*/{total}" : $"{q.Offset}-{q.Offset + rows.Count - 1}/{total}";
            if (q.Select is { } select)
            {
                var keep = select.ToHashSet(StringComparer.Ordinal);
                rows = rows.Select(row => row with
                {
                    Data = row.Data is JsonObject d ? new JsonObject(d.Where(kv => keep.Contains(kv.Key)).Select(kv => KeyValuePair.Create(kv.Key, kv.Value?.DeepClone()))) : row.Data,
                }).ToList();
            }

            return Results.Ok(rows);
        });

        r.MapPost("", async (string projectId, string collection, CreateRecordBody body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, RecordService records, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var outcome = await records.SubmitAsync(a.Principal, projectId,
                new ChangeRequest(collection, "create", body.Id, body.Data, null, body.Reason), ct);
            return ToHttp(outcome);
        });

        r.MapGet("/{id}", async (string projectId, string collection, string id, long? asOf, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, RecordService records, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            RequireRead(a.Principal, collection);
            var record = await records.GetAsync(projectId, collection, id, asOf, ct);
            return record is null || !Auth.AppRules.CanSee(a.Principal, collection, record.Data)
                ? Error(404, "not_found", $"No record '{id}' in '{collection}'.") : Results.Ok(record);
        });

        r.MapPatch("/{id}", async (string projectId, string collection, string id, UpdateRecordBody body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, RecordService records, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var outcome = await records.SubmitAsync(a.Principal, projectId,
                new ChangeRequest(collection, "update", id, body.Data, body.BaseVersion, body.Reason), ct);
            return ToHttp(outcome);
        });

        r.MapDelete("/{id}", async (string projectId, string collection, string id, long? baseVersion, string? reason, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, RecordService records, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var outcome = await records.SubmitAsync(a.Principal, projectId,
                new ChangeRequest(collection, "delete", id, null, baseVersion, reason), ct);
            return ToHttp(outcome);
        });

        r.MapGet("/{id}/history", async (string projectId, string collection, string id, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, RecordService records, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            RequireRead(a.Principal, collection);
            return Results.Ok(await records.HistoryAsync(projectId, collection, id, ct));
        });

        // ---- Proposals (the approval gate) ----
        p.MapGet("/proposals", async (string projectId, string? status, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, ProposalService proposals, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            // Whoever can approve sees them all; everyone else sees only their own.
            var mine = a.Principal.CanApprove ? null : a.Principal.KeyId;
            return Results.Ok(await proposals.ListAsync(projectId, status, mine, ct));
        });

        p.MapPost("/proposals/{proposalId}/approve", async (string projectId, string proposalId, DecideBody? body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, ProposalService proposals, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var decision = await proposals.ApproveAsync(a.Principal, projectId, proposalId, body?.Note, ct);
            return decision.Outcome is WriteOutcome.Applied applied
                ? Results.Ok(new { proposal = decision.Proposal, record = applied.Record })
                : decision.Proposal.Status == ProposalStatus.Applied // Messages published to a topic: no row.
                    ? Results.Ok(new { proposal = decision.Proposal })
                    : Results.Json(new { error = "conflict", proposal = decision.Proposal }, statusCode: 409);
        });

        p.MapPost("/proposals/{proposalId}/reject", async (string projectId, string proposalId, DecideBody? body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, ProposalService proposals, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var decision = await proposals.RejectAsync(a.Principal, projectId, proposalId, body?.Note, ct);
            return Results.Ok(decision.Proposal);
        });

        // ---- Audit ----
        p.MapGet("/audit", async (string projectId, long? after, int? limit, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, CancellationToken ct) =>
        {
            RequireAudit(await Access.ForProjectAsync(http, db, opt.Value, projectId));
            var from = after ?? 0;
            var take = Math.Clamp(limit ?? 200, 1, 1000);
            var entries = await db.AuditEntries.AsNoTracking()
                .Where(e => e.ProjectId == projectId && e.Seq > from)
                .OrderBy(e => e.Seq).Take(take).ToListAsync(ct);
            return Results.Ok(entries.Select(AuditDto.From));
        });

        // The log against itself, then every row against the log.
        p.MapGet("/audit/verify", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, IntegrityService integrity, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            RequireAudit(a);
            return Results.Ok(await integrity.CheckAsync(projectId, ct));
        });

        // ---- Sync ----
        p.MapGet("/sync/pull", async (string projectId, long? since, string? collections, int? limit, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, SyncService sync, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            var wanted = collections?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return Results.Ok(await sync.PullAsync(a.Principal, projectId, since ?? 0, wanted, limit ?? 500, ct));
        });

        p.MapPost("/sync/push", async (string projectId, PushBody body, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, SyncService sync, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            return Results.Ok(new { results = await sync.PushAsync(a.Principal, projectId, body.Changes ?? [], ct) });
        });
    }

    private static void RequireAudit(ProjectAccess a)
    {
        if (!a.Principal.CanReadAudit)
            throw new ApiError(403, "forbidden", "The audit log holds every change to every table, so it needs access to all of them.");
    }

    private static void RequireRead(Principal principal, string collection)
    {
        if (!principal.CanRead(collection))
            throw new ApiError(403, "forbidden", $"This key may not read '{collection}'.");
    }

    public static IResult Error(int status, string code, string message) =>
        Results.Json(new { error = code, message }, statusCode: status);

    public static IResult ToHttp(WriteOutcome outcome) => outcome switch
    {
        WriteOutcome.Applied a => Results.Json(a.Record, statusCode: a.Created ? 201 : 200),
        WriteOutcome.Pending p => Results.Json(new { status = outcome.Status, proposal = p.Proposal }, statusCode: 202),
        WriteOutcome.Conflict c => Results.Json(new { error = "conflict", message = c.Message, current = c.Current }, statusCode: 409),
        WriteOutcome.Invalid i => Results.Json(new { error = "invalid", errors = i.Errors }, statusCode: 422),
        WriteOutcome.Forbidden f => Error(403, "forbidden", f.Message),
        WriteOutcome.NotFound n => Error(404, "not_found", n.Message),
        _ => Error(500, "error", "Unexpected outcome."),
    };
}
