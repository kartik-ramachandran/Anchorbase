using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Lake;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>What erasing one record did, and the copies of its data that erasure cannot reach.</summary>
public sealed record ErasureResult(string Collection, string Id, int Entries, int Proposals, bool RowDeleted, IReadOnlyList<string> NotReached);

/// <summary>
/// Erasure on request (a person's right to have their data deleted), without breaking the audit chain. The record's
/// row is deleted for good; every audit entry about it keeps who, when and what kind of change, but loses the data. An
/// entry hashed over digests of its data (format 1) still verifies, because the digests stay. One written before that
/// format keeps its place in the chain, and the check says how many such entries it could not look inside. The erasure
/// is itself an audit entry, listing the entries it emptied, so data can only disappear from the log in plain sight.
/// </summary>
public sealed class ErasureService(AnchorDb db, ProjectWriter writer)
{
    public const int MaxIds = 1000;

    public async Task<IReadOnlyList<ErasureResult>> EraseAsync(
        Principal who, string projectId, string collection, IReadOnlyList<string> ids, string? reason, CancellationToken ct)
    {
        if (!who.IsOwner) throw new ApiError(403, "forbidden", "Only an owner or project admin can erase data.");
        if (string.IsNullOrWhiteSpace(reason))
            throw new ApiError(422, "invalid", "Say why the data is being erased (a request reference, for example). It is kept in the audit log.");
        var wanted = ids.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).ToList();
        if (wanted.Count == 0) throw new ApiError(422, "invalid", "Name the records to erase.");
        if (wanted.Count > MaxIds) throw new ApiError(422, "invalid", $"At most {MaxIds} records at a time.");
        var def = await RecordService.FindCollectionAsync(db, projectId, collection, ct)
                  ?? throw new ApiError(404, "not_found", $"No table '{collection}'.");

        var lakeSeq = await db.LakeExports.AsNoTracking()
            .Where(x => x.ProjectId == projectId && x.Dataset == LakeService.AuditDataset).Select(x => (long?)x.LastSeq).FirstOrDefaultAsync(ct) ?? 0;

        return await writer.WriteAsync(projectId, async scope =>
        {
            var now = Clock.Now();
            var results = new List<ErasureResult>();
            foreach (var id in wanted)
            {
                // Every entry about the row: its changes, and what was proposed and decided for it. (Field and table
                // entries use RecordId for a field's name, so they are left alone.)
                var entries = await scope.Db.AuditEntries
                    .Where(e => e.ProjectId == projectId && e.Collection == def.Name && e.RecordId == id && e.ErasedAt == null
                                && e.Action != "record.erased" && (e.Action.StartsWith("record.") || e.Action.StartsWith("proposal."))
                                && (e.BeforeJson != null || e.AfterJson != null))
                    .OrderBy(e => e.Seq).ToListAsync(ct);
                foreach (var e in entries)
                {
                    if (e.Format >= 1)
                    {
                        e.BeforeDigest = AuditChain.Digest(e.BeforeJson);
                        e.AfterDigest = AuditChain.Digest(e.AfterJson);
                    }

                    e.BeforeJson = null;
                    e.AfterJson = null;
                    e.ErasedAt = now;
                }

                // What agents proposed for the record held its data too; anything still waiting cannot apply any more.
                var proposals = await scope.Db.Proposals.Where(p => p.ProjectId == projectId && p.Collection == def.Name && p.RecordId == id).ToListAsync(ct);
                foreach (var p in proposals)
                {
                    p.DataJson = null;
                    if (p.Status != ProposalStatus.Pending) continue;
                    p.Status = ProposalStatus.Rejected;
                    p.DecidedAt = now;
                    p.DecidedBy = who.Name;
                    p.DecisionNote = "The record was erased.";
                }

                var row = await scope.Db.Records.SingleOrDefaultAsync(r => r.ProjectId == projectId && r.Collection == def.Name && r.Id == id, ct);
                if (row is not null) scope.Db.Records.Remove(row);
                if (entries.Count == 0 && row is null && proposals.Count == 0) continue; // Nothing held about it.

                scope.Audit(who.Actor, "record.erased", def.Name, id,
                    after: new JsonObject { ["seqs"] = new JsonArray(entries.Select(e => (JsonNode)e.Seq).ToArray()) }.ToJsonString(),
                    detail: reason.Trim());

                var notReached = new List<string>();
                if (entries.Count > 0 && entries[0].Seq <= lakeSeq)
                    notReached.Add("the lake's copy of the audit log (bronze/audit parts already written are never rewritten)");
                notReached.Add("backups taken before now, until they expire");
                notReached.Add("webhook deliveries and stream messages already sent");
                results.Add(new ErasureResult(def.Name, id, entries.Count, proposals.Count, row is not null, notReached));
            }

            return (IReadOnlyList<ErasureResult>)results;
        }, ct);
    }
}
