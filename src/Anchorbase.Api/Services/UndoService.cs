using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

public sealed record UndoResult(long Seq, string Collection, string RecordId, string Status, string? Message, ProposalDto? Proposal);

/// <summary>
/// Undoing changes from the audit log: one change, or everything one agent changed since a time. Each undo is an ordinary
/// change through the one write path (so it is audited, and held for approval where the caller's grants say so). A change
/// is only undone while nobody has changed the same fields since; otherwise it is reported as a conflict, not overwritten.
/// </summary>
public sealed class UndoService(AnchorDb db, RecordService records)
{
    public async Task<UndoResult> UndoAsync(Principal who, string projectId, long seq, string? reason, CancellationToken ct)
    {
        var entry = await db.AuditEntries.AsNoTracking().SingleOrDefaultAsync(e => e.ProjectId == projectId && e.Seq == seq, ct)
                    ?? throw new ApiError(404, "not_found", $"No audit entry #{seq}.");
        if (!entry.Action.StartsWith("record.", StringComparison.Ordinal) || entry.Collection is null || entry.RecordId is null)
            throw new ApiError(422, "invalid", $"Entry #{seq} ({entry.Action}) is not a change to a row, so there is nothing to undo.");

        var row = await db.Records.AsNoTracking().SingleOrDefaultAsync(r => r.ProjectId == projectId && r.Collection == entry.Collection && r.Id == entry.RecordId, ct);
        var current = row is { Deleted: false } ? JsonNode.Parse(row.DataJson!) as JsonObject : null;
        var before = Json.Parse(entry.BeforeJson) as JsonObject;
        var after = Json.Parse(entry.AfterJson) as JsonObject;
        var why = $"Undo of #{seq} ({entry.Action} by {entry.ActorName})" + (string.IsNullOrWhiteSpace(reason) ? "" : $": {reason.Trim()}");

        ChangeRequest change;
        switch (entry.Action)
        {
            case "record.created":
                if (current is null) return Skip(entry, "already_gone", "The row has already been deleted.");
                if (!JsonNode.DeepEquals(current, after)) return Skip(entry, "conflict", "The row has changed since it was made, so deleting it would lose newer work.");
                change = new ChangeRequest(entry.Collection, "delete", entry.RecordId, null, row!.Version, why);
                break;

            case "record.deleted":
                if (current is not null) return Skip(entry, "conflict", "The row exists again, so it cannot be brought back over it.");
                if (before is null) return Skip(entry, "conflict", "The log has no earlier state for this row.");
                change = new ChangeRequest(entry.Collection, "create", entry.RecordId, (JsonObject)before.DeepClone(), null, why);
                break;

            default: // record.updated: put back the fields that change set, if they still hold what it set them to.
                if (current is null) return Skip(entry, "conflict", "The row has been deleted since.");
                before ??= [];
                after ??= [];
                var touched = before.Select(kv => kv.Key).Union(after.Select(kv => kv.Key)).Where(k => !JsonNode.DeepEquals(before[k], after[k])).ToList();
                if (touched.Count == 0) return Skip(entry, "nothing", "That change did not change any field.");
                var moved = touched.Where(k => !JsonNode.DeepEquals(current[k], after[k])).ToList();
                if (moved.Count > 0) return Skip(entry, "conflict", $"Someone has changed {string.Join(", ", moved)} since, so undoing would overwrite newer work.");
                var patch = new JsonObject();
                foreach (var k in touched) patch[k] = before[k]?.DeepClone(); // A field the change added comes out (null removes it).
                change = new ChangeRequest(entry.Collection, "update", entry.RecordId, patch, row!.Version, why);
                break;
        }

        var outcome = await records.SubmitAsync(who, projectId, change, ct);
        return outcome switch
        {
            WriteOutcome.Applied => new UndoResult(seq, entry.Collection, entry.RecordId, "undone", null, null),
            WriteOutcome.Pending p => new UndoResult(seq, entry.Collection, entry.RecordId, "pending_approval", "The undo waits for a person to approve it.", p.Proposal),
            WriteOutcome.Conflict c => new UndoResult(seq, entry.Collection, entry.RecordId, "conflict", c.Message, null),
            WriteOutcome.Forbidden f => new UndoResult(seq, entry.Collection, entry.RecordId, "forbidden", f.Message, null),
            WriteOutcome.Invalid i => new UndoResult(seq, entry.Collection, entry.RecordId, "invalid", string.Join(" ", i.Errors), null),
            _ => new UndoResult(seq, entry.Collection, entry.RecordId, outcome.Status, null, null),
        };
    }

    /// <summary>
    /// Everything one actor (an agent key, a person) changed since a time, undone newest first. Changes others have since built
    /// on are left alone and reported. Not all-or-nothing: each undo stands on its own, and the result lists every one.
    /// </summary>
    public async Task<IReadOnlyList<UndoResult>> UndoActorAsync(Principal who, string projectId, string actorId, DateTime since, string? reason, CancellationToken ct)
    {
        var seqs = await db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.ActorId == actorId && e.At >= since && e.Action.StartsWith("record."))
            .OrderByDescending(e => e.Seq).Select(e => e.Seq).Take(1000).ToListAsync(ct);
        var results = new List<UndoResult>();
        foreach (var seq in seqs) results.Add(await UndoAsync(who, projectId, seq, reason, ct));
        return results;
    }

    private static UndoResult Skip(Domain.AuditEntry e, string status, string message) => new(e.Seq, e.Collection!, e.RecordId!, status, message, null);
}
