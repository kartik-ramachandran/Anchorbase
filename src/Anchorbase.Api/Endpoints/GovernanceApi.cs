using System.Text.Json.Nodes;
using Anchorbase.Api.Accounts;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// Governance: approval policies and settings, the agents' kill switch, change sets, bulk decisions, comments, keys'
/// lifecycle (rotate, pause, expire, budget), undo, and what agents read.
/// </summary>
public static class GovernanceApi
{
    public sealed record ChangeBody(string Collection, string Operation, string? Id, JsonObject? Data, long? BaseVersion, string? Reason);
    public sealed record ChangeSetBody(string? Reason, List<ChangeBody>? Changes, bool? DryRun);
    public sealed record ManyBody(List<string>? Ids, string? Note, List<string>? ConfirmCascade = null);
    public sealed record CommentBody(string? Text);
    public sealed record RotateBody(int? GraceMinutes);
    public sealed record PauseBody(string? Reason);
    public sealed record UndoBody(string? Reason);
    public sealed record UndoActorBody(string? Actor, DateTime? Since, string? Reason);
    public sealed record EraseBody(string? Collection, List<string>? Ids, string? Reason);

    public static void MapGovernance(this WebApplication app)
    {
        var p = app.MapGroup("/v1/projects/{projectId}");

        async Task<ProjectAccess> Access(HttpContext http, string projectId, bool ownerOnly = false) =>
            await Security.Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId, ownerOnly);

        // ---- Settings and the kill switch ----
        p.MapGet("/governance", async (string projectId, HttpContext http, GovernanceService gov, CancellationToken ct) =>
            Results.Ok(await gov.GetAsync((await Access(http, projectId)).Principal, projectId, ct)));

        p.MapPut("/governance", async (string projectId, GovernanceBody body, HttpContext http, GovernanceService gov, CancellationToken ct) =>
            Results.Ok(await gov.UpdateAsync((await Access(http, projectId)).Principal, projectId, body, ct)));

        foreach (var (path, pause) in new[] { ("/governance/pause-agents", true), ("/governance/resume-agents", false) })
        {
            p.MapPost(path, async (string projectId, HttpContext http, GovernanceService gov, IMemoryCache cache, CancellationToken ct) =>
            {
                var dto = await gov.PauseAgentsAsync((await Access(http, projectId)).Principal, projectId, pause, ct);
                cache.Remove($"agents-paused:{projectId}");
                return Results.Ok(dto);
            });
        }

        // ---- Change sets ----
        p.MapPost("/changesets", async (string projectId, ChangeSetBody body, HttpContext http, RecordService records, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var changes = (body.Changes ?? []).Select(c => new ChangeRequest(c.Collection, c.Operation, c.Id, c.Data, c.BaseVersion, c.Reason)).ToList();
            var (setId, outcomes) = await records.SubmitSetAsync(a.Principal, projectId, body.Reason, changes, body.DryRun ?? false, ct);
            var status = outcomes.All(o => o is WriteOutcome.Preview) ? "dry_run" : outcomes.Any(o => o is WriteOutcome.Pending) ? "pending_approval" : "applied";
            return Results.Json(new
            {
                changeSet = status == "pending_approval" ? setId : null,
                status,
                results = outcomes.Select(Describe),
            }, statusCode: status == "pending_approval" ? 202 : 200);
        });

        p.MapPost("/changesets/{setId}/approve", async (string projectId, string setId, Api.DecideBody? body, HttpContext http, ProposalService proposals, CancellationToken ct) =>
        {
            var decisions = await proposals.ApproveSetAsync((await Access(http, projectId)).Principal, projectId, setId, body?.Note, ct, body?.ConfirmCascade);
            var waiting = decisions.Any(d => d.Proposal.Status == Domain.ProposalStatus.Pending);
            return Results.Json(new { changeSet = setId, status = waiting ? "pending" : "applied", proposals = decisions.Select(d => d.Proposal) }, statusCode: waiting ? 202 : 200);
        });

        p.MapPost("/changesets/{setId}/reject", async (string projectId, string setId, Api.DecideBody? body, HttpContext http, ProposalService proposals, CancellationToken ct) =>
            Results.Ok(new { changeSet = setId, proposals = (await proposals.RejectSetAsync((await Access(http, projectId)).Principal, projectId, setId, body?.Note, ct)).Select(d => d.Proposal) }));

        // ---- Many proposals at once (each on its own), and comments ----
        p.MapPost("/proposals/approve", async (string projectId, ManyBody body, HttpContext http, ProposalService proposals, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var results = new List<object>();
            foreach (var id in body.Ids ?? [])
            {
                try
                {
                    var d = await proposals.ApproveAsync(a.Principal, projectId, id, body.Note, ct, confirmCascade: body.ConfirmCascade);
                    results.Add(new { id, status = d.Proposal.Status, proposal = d.Proposal });
                }
                catch (ApiError e)
                {
                    results.Add(new { id, status = "error", error = e.Code, message = e.Message });
                }
            }

            return Results.Ok(new { results });
        });

        p.MapPost("/proposals/reject", async (string projectId, ManyBody body, HttpContext http, ProposalService proposals, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var results = new List<object>();
            foreach (var id in body.Ids ?? [])
            {
                try { results.Add(new { id, status = (await proposals.RejectAsync(a.Principal, projectId, id, body.Note, ct)).Proposal.Status }); }
                catch (ApiError e) { results.Add(new { id, status = "error", error = e.Code, message = e.Message }); }
            }

            return Results.Ok(new { results });
        });

        p.MapPost("/proposals/{proposalId}/comments", async (string projectId, string proposalId, CommentBody body, HttpContext http, ProposalService proposals, CancellationToken ct) =>
            Results.Json(await proposals.CommentAsync((await Access(http, projectId)).Principal, projectId, proposalId, body.Text, ct), statusCode: 201));

        // ---- Keys: change, rotate, pause, resume ----
        p.MapPatch("/keys/{keyId}", async (string projectId, string keyId, KeyPatch body, HttpContext http, AdminService admin, CancellationToken ct) =>
            Results.Ok(await admin.UpdateKeyAsync((await Access(http, projectId, ownerOnly: true)).Principal, projectId, keyId, body, ct)));

        p.MapPost("/keys/{keyId}/rotate", async (string projectId, string keyId, RotateBody? body, HttpContext http, AdminService admin, CancellationToken ct) =>
            Results.Json(await admin.RotateKeyAsync((await Access(http, projectId, ownerOnly: true)).Principal, projectId, keyId, body?.GraceMinutes ?? 0, ct), statusCode: 201));

        p.MapPost("/keys/{keyId}/pause", async (string projectId, string keyId, PauseBody? body, HttpContext http, AdminService admin, CancellationToken ct) =>
            Results.Ok(await admin.PauseKeyAsync((await Access(http, projectId)).Principal, projectId, keyId, true, body?.Reason, ct)));

        p.MapPost("/keys/{keyId}/resume", async (string projectId, string keyId, HttpContext http, AdminService admin, CancellationToken ct) =>
            Results.Ok(await admin.PauseKeyAsync((await Access(http, projectId)).Principal, projectId, keyId, false, null, ct)));

        // ---- SIEM: the log as NDJSON or CEF, and sinks it streams to ----
        p.MapGet("/audit/export", async (string projectId, long? after, string? format, bool? includeData, HttpContext http, AnchorDb db, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "Exporting the audit log needs access to it.");
            var cef = string.Equals(format, "cef", StringComparison.OrdinalIgnoreCase);
            http.Response.ContentType = cef ? "text/plain; charset=utf-8" : "application/x-ndjson";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"audit-{projectId}.{(cef ? "cef" : "ndjson")}\"";
            var from = after ?? 0;
            await foreach (var e in db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.Seq > from).OrderBy(e => e.Seq).AsAsyncEnumerable().WithCancellation(ct))
            {
                var ev = AuditExport.Event(projectId, e, includeData ?? false);
                await http.Response.WriteAsync((cef ? AuditExport.Cef(ev) : ev.ToJsonString()) + "\n", ct);
            }
        });

        p.MapGet("/audit/sinks", async (string projectId, HttpContext http, AnchorDb db, CancellationToken ct) =>
        {
            await Access(http, projectId, ownerOnly: true);
            return Results.Ok((await db.AuditSinks.AsNoTracking().Where(s => s.OwnerId == projectId).OrderBy(s => s.CreatedAt).ToListAsync(ct)).Select(AuditSinkDto.From));
        });

        p.MapPost("/audit/sinks", async (string projectId, AuditSinkBody body, HttpContext http, ProjectWriter writer, SecretBox secrets, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            var sink = AuditSinks.Make(projectId, body, a.Principal.Name, secrets);
            await writer.WriteAsync(projectId, async scope =>
            {
                if (body.FromStart != true) sink.Cursor = scope.Project.LastSeq; // From now on, unless asked for everything.
                scope.Db.AuditSinks.Add(sink);
                scope.Audit(a.Principal.Actor, "audit.sink_added", detail: $"{sink.Name} ({sink.Format}): {sink.Url}");
                await Task.CompletedTask;
                return true;
            }, ct);
            return Results.Json(AuditSinkDto.From(sink), statusCode: 201);
        });

        p.MapDelete("/audit/sinks/{sinkId}", async (string projectId, string sinkId, HttpContext http, ProjectWriter writer, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            await writer.WriteAsync(projectId, async scope =>
            {
                var sink = await scope.Db.AuditSinks.SingleOrDefaultAsync(s => s.Id == sinkId && s.OwnerId == projectId, ct)
                           ?? throw new ApiError(404, "not_found", "No such sink.");
                scope.Db.AuditSinks.Remove(sink);
                scope.Audit(a.Principal.Actor, "audit.sink_removed", detail: $"{sink.Name}: {sink.Url}");
                return true;
            }, ct);
            return Results.NoContent();
        });

        // ---- The organisation's own log ----
        var orgs = app.MapGroup("/v1/orgs/{orgId}");
        async Task<SessionUser> Manager(HttpContext http, string orgId, AccountService accounts, CancellationToken ct)
        {
            var who = http.GetUser() ?? throw new ApiError(401, "signed_out", "Sign in first.");
            await accounts.RequireMemberAsync(who, orgId, manage: true, ct);
            return who;
        }

        orgs.MapGet("/audit", async (string orgId, long? after, int? limit, HttpContext http, AccountService accounts, ControlDb control, CancellationToken ct) =>
        {
            await Manager(http, orgId, accounts, ct);
            var q = control.OrgAudit.AsNoTracking().Where(e => e.OrganizationId == orgId);
            if (after is { } a) q = q.Where(e => e.Id < a); // Newest first: "after" pages back in time.
            return Results.Ok((await q.OrderByDescending(e => e.Id).Take(Math.Clamp(limit ?? 100, 1, 1000)).ToListAsync(ct)).Select(OrgAuditDto.From));
        });

        orgs.MapGet("/audit/export", async (string orgId, string? format, HttpContext http, AccountService accounts, ControlDb control, CancellationToken ct) =>
        {
            await Manager(http, orgId, accounts, ct);
            var cef = string.Equals(format, "cef", StringComparison.OrdinalIgnoreCase);
            http.Response.ContentType = cef ? "text/plain; charset=utf-8" : "application/x-ndjson";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"org-audit-{orgId}.{(cef ? "cef" : "ndjson")}\"";
            await foreach (var e in control.OrgAudit.AsNoTracking().Where(e => e.OrganizationId == orgId).OrderBy(e => e.Id).AsAsyncEnumerable().WithCancellation(ct))
                await http.Response.WriteAsync((cef ? AuditExport.Cef(AuditExport.Event(e)) : AuditExport.Event(e).ToJsonString()) + "\n", ct);
        });

        orgs.MapGet("/audit/sinks", async (string orgId, HttpContext http, AccountService accounts, ControlDb control, CancellationToken ct) =>
        {
            await Manager(http, orgId, accounts, ct);
            return Results.Ok((await control.AuditSinks.AsNoTracking().Where(s => s.OwnerId == orgId).OrderBy(s => s.CreatedAt).ToListAsync(ct)).Select(AuditSinkDto.From));
        });

        orgs.MapPost("/audit/sinks", async (string orgId, AuditSinkBody body, HttpContext http, AccountService accounts, ControlDb control, SecretBox secrets, CancellationToken ct) =>
        {
            var who = await Manager(http, orgId, accounts, ct);
            var sink = AuditSinks.Make(orgId, body, who.User.Name, secrets);
            if (body.FromStart != true)
                sink.Cursor = await control.OrgAudit.Where(e => e.OrganizationId == orgId).MaxAsync(e => (long?)e.Id, ct) ?? 0;
            control.AuditSinks.Add(sink);
            OrgAudit.Add(control, orgId, who.User.Id, who.User.Name, "audit.sink_added", sink.Url, $"{sink.Name} ({sink.Format})");
            await control.SaveChangesAsync(ct);
            return Results.Json(AuditSinkDto.From(sink), statusCode: 201);
        });

        orgs.MapDelete("/audit/sinks/{sinkId}", async (string orgId, string sinkId, HttpContext http, AccountService accounts, ControlDb control, CancellationToken ct) =>
        {
            var who = await Manager(http, orgId, accounts, ct);
            var sink = await control.AuditSinks.SingleOrDefaultAsync(s => s.Id == sinkId && s.OwnerId == orgId, ct) ?? throw new ApiError(404, "not_found", "No such sink.");
            control.AuditSinks.Remove(sink);
            OrgAudit.Add(control, orgId, who.User.Id, who.User.Name, "audit.sink_removed", sink.Url, sink.Name);
            await control.SaveChangesAsync(ct);
            return Results.NoContent();
        });

        // ---- Signed anchors of the audit chain's head ----
        app.MapGet("/.well-known/anchorbase-anchor-keys", async (AnchorKeys keys, CancellationToken ct) => Results.Ok(await keys.JwksAsync(ct)));

        p.MapGet("/audit/anchors", async (string projectId, int? limit, HttpContext http, AnchorService anchors, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "Anchors are part of the audit log.");
            return Results.Ok(await anchors.ListAsync(projectId, limit ?? 100, ct));
        });

        p.MapPost("/audit/anchors", async (string projectId, HttpContext http, AnchorService anchors, CancellationToken ct) =>
        {
            await Access(http, projectId, ownerOnly: true);
            return await anchors.PublishAsync(projectId, ct) is { } anchor ? Results.Json(anchor, statusCode: 201) : Results.NoContent();
        });

        p.MapGet("/audit/anchors/verify", async (string projectId, HttpContext http, AnchorService anchors, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "Anchors are part of the audit log.");
            return Results.Ok(await anchors.VerifyAsync(projectId, ct));
        });

        // ---- Erasure on request: the row goes, its audit entries keep their place but not the data ----
        p.MapPost("/erase", async (string projectId, EraseBody body, HttpContext http, ErasureService erasure, CancellationToken ct) =>
        {
            var a = await Access(http, projectId, ownerOnly: true);
            if (string.IsNullOrWhiteSpace(body.Collection)) throw new ApiError(422, "invalid", "Name the table.");
            return Results.Ok(new { erased = await erasure.EraseAsync(a.Principal, projectId, body.Collection, body.Ids ?? [], body.Reason, ct) });
        });

        // ---- Undo ----
        p.MapPost("/audit/{seq:long}/undo", async (string projectId, long seq, UndoBody? body, HttpContext http, UndoService undo, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "Undoing a change needs access to the audit log.");
            var result = await undo.UndoAsync(a.Principal, projectId, seq, body?.Reason, ct);
            return Results.Json(result, statusCode: result.Status switch { "undone" => 200, "pending_approval" => 202, "forbidden" => 403, _ => 409 });
        });

        p.MapPost("/undo", async (string projectId, UndoActorBody body, HttpContext http, UndoService undo, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "Undoing changes needs access to the audit log.");
            if (string.IsNullOrWhiteSpace(body.Actor) || body.Since is null) throw new ApiError(422, "invalid", "Say whose changes (actor: a key id or person id) and since when (since).");
            var results = await undo.UndoActorAsync(a.Principal, projectId, body.Actor, DateTime.SpecifyKind(body.Since.Value.ToUniversalTime(), DateTimeKind.Utc), body.Reason, ct);
            return Results.Ok(new { undone = results.Count(r => r.Status == "undone"), held = results.Count(r => r.Status == "pending_approval"), results });
        });

        // ---- What agents read, and how each agent is doing ----
        p.MapGet("/access-log", async (string projectId, string? actor, string? collection, int? limit, HttpContext http, AnchorDb db, ReadLog reads, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "The access log needs access to the audit log.");
            await reads.FlushAsync(ct);
            var q = db.AccessLog.AsNoTracking().Where(e => e.ProjectId == projectId);
            if (!string.IsNullOrWhiteSpace(actor)) q = q.Where(e => e.ActorId == actor);
            if (!string.IsNullOrWhiteSpace(collection)) q = q.Where(e => e.Collection == collection);
            return Results.Ok(await q.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(Math.Clamp(limit ?? 200, 1, 2000)).ToListAsync(ct));
        });

        p.MapGet("/agents/activity", async (string projectId, int? days, HttpContext http, AnchorDb db, ReadLog reads, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            if (!a.Principal.CanReadAudit) throw new ApiError(403, "forbidden", "Agent activity needs access to the audit log.");
            await reads.FlushAsync(ct);
            var since = Clock.Now().AddDays(-Math.Clamp(days ?? 7, 1, 90));
            var keys = await db.ApiKeys.AsNoTracking().Where(k => k.ProjectId == projectId && k.Kind == "agent").OrderBy(k => k.Name).ToListAsync(ct);
            var readsBy = (await db.AccessLog.AsNoTracking().Where(e => e.ProjectId == projectId && e.At >= since)
                .GroupBy(e => e.ActorId).Select(g => new { g.Key, Count = g.Sum(e => e.Count) }).ToListAsync(ct)).ToDictionary(x => x.Key, x => x.Count);
            var proposals = await db.Proposals.AsNoTracking().Where(x => x.ProjectId == projectId && x.CreatedAt >= since)
                .GroupBy(x => new { x.ProposedBy, x.Status }).Select(g => new { g.Key.ProposedBy, g.Key.Status, Count = g.Count() }).ToListAsync(ct);
            var changes = (await db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.At >= since && e.Action.StartsWith("record."))
                .GroupBy(e => e.ActorId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct)).ToDictionary(x => x.Key, x => x.Count);
            return Results.Ok(keys.Select(k => new
            {
                key = KeyDto.From(k),
                reads = readsBy.GetValueOrDefault(k.Id),
                changes = changes.GetValueOrDefault(k.Id),
                proposals = proposals.Where(x => x.ProposedBy == k.Id).ToDictionary(x => x.Status, x => x.Count),
            }));
        });
    }

    private static object Describe(WriteOutcome o) => o switch
    {
        WriteOutcome.Applied a => new { status = o.Status, record = a.Record },
        WriteOutcome.Pending pending => new { status = o.Status, proposal = pending.Proposal },
        WriteOutcome.Preview v => new { status = o.Status, wouldBe = v.WouldBe, policy = v.Policy, requiredApprovals = v.RequiredApprovals, cascade = v.Cascade, pendingProposals = v.PendingProposals, current = v.Current, after = v.After },
        _ => new { status = o.Status },
    };
}
