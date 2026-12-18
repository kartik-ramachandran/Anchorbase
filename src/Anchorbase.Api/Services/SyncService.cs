using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>
/// Local-first sync. Clients keep a cursor (the last sequence number they saw), pull every change
/// after it, including deletes as tombstones, and push their own changes with the version each
/// one was based on. A change made against a stale version comes back as a conflict holding the
/// server's copy, and the client decides how to merge: the server never silently overwrites.
/// </summary>
public sealed class SyncService(AnchorDb db, RecordService records, ReadLog? reads = null)
{
    public sealed record PullResult(IReadOnlyList<RecordDto> Changes, long Cursor, bool HasMore);

    public sealed record PushChange(string Collection, string Operation, string? Id, JsonObject? Data, long? BaseVersion, string? Reason);

    public sealed record PushResult(
        int Index, string Status, RecordDto? Record, ProposalDto? Proposal, RecordDto? Current, string? Message,
        IReadOnlyList<string>? Errors);

    public async Task<PullResult> PullAsync(
        Principal principal, string projectId, long since, IReadOnlyCollection<string>? collections, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 1000);

        // Read the head first and stop there, so a write landing mid-pull is never skipped by the cursor.
        var head = await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.LastSeq).SingleAsync(ct);
        var query = db.Records.AsNoTracking().Where(r => r.ProjectId == projectId && r.Seq > since && r.Seq <= head);

        // An agent only ever sees collections it may read; an empty set means it sees nothing.
        var readable = await db.Collections.AsNoTracking()
            .Where(c => c.ProjectId == projectId)
            .Select(c => c.Name)
            .ToListAsync(ct);
        var allowed = readable.Where(principal.CanRead);
        if (collections is { Count: > 0 }) allowed = allowed.Where(collections.Contains);
        var allowedList = allowed.ToList();
        query = query.Where(r => allowedList.Contains(r.Collection));

        var rows = await query.OrderBy(r => r.Seq).Take(limit + 1).ToListAsync(ct);
        var hasMore = rows.Count > limit;
        if (hasMore) rows.RemoveAt(rows.Count - 1);

        // Nothing left to send: the cursor jumps to the head, past audit-only entries the client cannot see.
        var cursor = hasMore ? rows[^1].Seq : Math.Max(since, head);

        // App users only hear about their own rows where the rules say so. A deleted row has no data left: whose it was
        // is in the audit entry that deleted it.
        if (principal.App is { } app && rows.Any(r => Auth.AppRules.HasRowRule(app, r.Collection)))
        {
            var deletedSeqs = rows.Where(r => r.Deleted && Auth.AppRules.HasRowRule(app, r.Collection)).Select(r => r.Seq).ToList();
            var before = deletedSeqs.Count == 0 ? new Dictionary<long, string?>()
                : await db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && deletedSeqs.Contains(e.Seq)).ToDictionaryAsync(e => e.Seq, e => e.BeforeJson, ct);
            var fieldsOf = new Dictionary<string, IReadOnlyList<Domain.FieldDef>>();
            foreach (var name in rows.Select(r => r.Collection).Distinct())
                fieldsOf[name] = await RecordService.FindCollectionAsync(db, projectId, name, ct) is { } d ? Infrastructure.Json.Read<List<Domain.FieldDef>>(d.FieldsJson) : [];
            rows = rows.Where(r => !Auth.AppRules.HasRowRule(app, r.Collection)
                || Auth.AppRules.CanSee(principal, r.Collection, System.Text.Json.Nodes.JsonNode.Parse((r.Deleted ? before.GetValueOrDefault(r.Seq) : r.DataJson) ?? "null"), r.Id, fieldsOf[r.Collection])).ToList();
        }

        // A key limited by its grant to some rows and fields hears only about those, and sees only those fields.
        var limited = rows.Select(r => r.Collection).Distinct().Where(c => Security.FieldAccess.Limited(principal, c)).ToList();
        if (limited.Count > 0)
        {
            var defs = await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId && limited.Contains(c.Name))
                .ToDictionaryAsync(c => c.Name, c => Infrastructure.Json.Read<List<Domain.FieldDef>>(c.FieldsJson), ct);
            rows = rows.Where(r => r.Deleted || !defs.TryGetValue(r.Collection, out var f)
                || Security.FieldAccess.RowAllowed(principal, r.Collection, r.Id, System.Text.Json.Nodes.JsonNode.Parse(r.DataJson ?? "null"), f)).ToList();
        }

        foreach (var g in rows.GroupBy(r => r.Collection)) reads?.Record(principal, projectId, g.Key, "pull", g.Select(r => r.Id));
        return new PullResult(rows.Select(r => Security.FieldAccess.Shape(principal, RecordDto.From(r))).ToList(), cursor, hasMore);
    }

    public async Task<IReadOnlyList<PushResult>> PushAsync(
        Principal principal, string projectId, IReadOnlyList<PushChange> changes, CancellationToken ct)
    {
        if (changes.Count > 500) throw new Infrastructure.ApiError(413, "too_many", "Push at most 500 changes at a time.");

        // In order (a client's later change may depend on an earlier one), each with its own outcome, and committed
        // together rather than one commit per change.
        var outcomes = await records.SubmitEachAsync(principal, projectId,
            changes.Select(c => new ChangeRequest(c.Collection, c.Operation, c.Id, c.Data, c.BaseVersion, c.Reason)).ToList(), ct);
        var results = new List<PushResult>(changes.Count);
        for (var i = 0; i < changes.Count; i++)
        {
            var outcome = outcomes[i];
            results.Add(outcome switch
            {
                WriteOutcome.Applied a => new PushResult(i, outcome.Status, a.Record, null, null, null, null),
                WriteOutcome.Pending p => new PushResult(i, outcome.Status, null, p.Proposal, null, null, null),
                WriteOutcome.Conflict x => new PushResult(i, outcome.Status, null, null, x.Current, x.Message, null),
                WriteOutcome.Invalid v => new PushResult(i, outcome.Status, null, null, null, null, v.Errors),
                WriteOutcome.Forbidden f => new PushResult(i, outcome.Status, null, null, null, f.Message, null),
                WriteOutcome.NotFound n => new PushResult(i, outcome.Status, null, null, null, n.Message, null),
                _ => throw new InvalidOperationException(),
            });
        }

        return results;
    }
}
