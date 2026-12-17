using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>
/// The approval gate. Only an owner key can decide a proposal, and an agent key never can, so
/// every agent change that needs approval has a person behind it in the audit log.
/// </summary>
public sealed class ProposalService(AnchorDb db, ProjectWriter writer, Streams.StreamSignals signals, Functions.JobService jobs, Functions.JobRunner runner)
{
    public sealed record Decision(ProposalDto Proposal, WriteOutcome? Outcome);

    public async Task<IReadOnlyList<ProposalDto>> ListAsync(string projectId, string? status, string? proposedBy, CancellationToken ct)
    {
        var query = db.Proposals.AsNoTracking().Where(p => p.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(p => p.Status == status);
        if (!string.IsNullOrWhiteSpace(proposedBy)) query = query.Where(p => p.ProposedBy == proposedBy);
        return (await query.OrderBy(p => p.CreatedAt).ToListAsync(ct)).Select(ProposalDto.From).ToList();
    }

    public async Task<Decision> ApproveAsync(Principal approver, string projectId, string proposalId, string? note, CancellationToken ct)
    {
        RequireOwner(approver);
        string? published = null;
        var decision = await writer.WriteAsync(projectId, async scope =>
        {
            var proposal = await LoadPendingAsync(scope, proposalId, ct);
            if (proposal.Operation == "publish")
            {
                published = await PublishHeldAsync(scope, proposal, approver, note, ct);
                return new Decision(ProposalDto.From(proposal), null);
            }

            if (proposal.Operation == "enqueue")
            {
                // A job someone asked to run: queued now, in this transaction, as theirs.
                Decide(proposal, approver, note);
                var job = await jobs.QueueApprovedAsync(scope, proposal, ct);
                if (job is null)
                {
                    proposal.Status = ProposalStatus.Conflicted;
                    proposal.DecisionNote = "The function no longer exists.";
                    scope.Audit(approver.Actor, "proposal.conflicted", proposal.Collection, detail: $"{proposal.Id}: {proposal.DecisionNote}");
                }
                else
                {
                    proposal.Status = ProposalStatus.Applied;
                    scope.Audit(approver.Actor, "proposal.approved", proposal.Collection, job.Id,
                        detail: $"{proposal.Id}: queued {job.Function}, asked for by {proposal.ProposedByName}");
                }

                return new Decision(ProposalDto.From(proposal), null);
            }

            var collection = await scope.TableAsync(proposal.Collection, ct);

            WriteOutcome outcome;
            if (collection is null)
            {
                outcome = new WriteOutcome.NotFound($"Collection '{proposal.Collection}' no longer exists.");
            }
            else
            {
                var request = new ChangeRequest(proposal.Collection, proposal.Operation, proposal.RecordId,
                    Json.Parse(proposal.DataJson) as JsonObject, proposal.BaseVersion, proposal.Reason);
                var (plan, error) = await RecordService.PlanAsync(scope, collection, request, ct);
                outcome = error ?? RecordService.Apply(scope, approver.Actor, collection, proposal.Operation, plan!,
                    via: $"Approved {proposal.Id}, proposed by {proposal.ProposedByName}" + (note is null ? "" : $": {note}"));
            }

            Decide(proposal, approver, note);
            if (outcome is WriteOutcome.Applied applied)
            {
                proposal.Status = ProposalStatus.Applied;
                proposal.ResultVersion = applied.Record.Version;
                scope.Audit(approver.Actor, "proposal.approved", proposal.Collection, proposal.RecordId, detail: proposal.Id);
            }
            else
            {
                // The record moved on since the agent proposed this. Nothing is applied; the agent can re-propose.
                proposal.Status = ProposalStatus.Conflicted;
                proposal.DecisionNote = Describe(outcome);
                scope.Audit(approver.Actor, "proposal.conflicted", proposal.Collection, proposal.RecordId,
                    detail: $"{proposal.Id}: {proposal.DecisionNote}");
            }

            return new Decision(ProposalDto.From(proposal), outcome);
        }, ct);
        if (published is not null) signals.Notify(projectId, published);
        if (decision.Proposal.Operation == "enqueue") runner.Wake();
        return decision;
    }

    /// <summary>
    /// Approving messages an agent asked to publish: they are appended now, in this same transaction (so the proposal is
    /// never marked applied without them, nor they published without it), as the agent's messages, with headers that say
    /// who approved them. Returns the topic, or null when it no longer exists.
    /// </summary>
    private static async Task<string?> PublishHeldAsync(WriteScope scope, Proposal proposal, Principal approver, string? note, CancellationToken ct)
    {
        var data = Json.Parse(proposal.DataJson) as JsonObject;
        var topic = data?["topic"]?.GetValue<string>() ?? "";
        Decide(proposal, approver, note);
        if (!await scope.Db.StreamTopics.AnyAsync(t => t.ProjectId == scope.Project.Id && t.Name == topic, ct))
        {
            proposal.Status = ProposalStatus.Conflicted;
            proposal.DecisionNote = $"The topic '{topic}' no longer exists.";
            scope.Audit(approver.Actor, "proposal.conflicted", proposal.Collection, detail: $"{proposal.Id}: {proposal.DecisionNote}");
            return null;
        }

        var approval = new List<KeyValuePair<string, byte[]>>
        {
            new("anchorbase-approved-by", System.Text.Encoding.UTF8.GetBytes(approver.Name)),
            new("anchorbase-proposal", System.Text.Encoding.UTF8.GetBytes(proposal.Id)),
        };
        var held = (data?["messages"] as JsonArray ?? []).OfType<JsonObject>().Select(m => (
            Partition: m["partition"]?.GetValue<int>() ?? 0,
            Message: new Streams.NewMessage(
                m["keyBase64"]?.GetValue<string>() is { } k ? Convert.FromBase64String(k) : null,
                m["valueBase64"]?.GetValue<string>() is { } v ? Convert.FromBase64String(v) : null,
                Streams.StreamLog.HeadersJson(Streams.StreamLog.ReadHeaders(m["headers"]?.GetValue<string>()).Concat(approval).ToList())))).ToList();

        var producer = new Actor(proposal.ProposedBy, proposal.ProposedByName, "agent");
        var count = 0;
        foreach (var part in held.GroupBy(h => h.Partition).OrderBy(g => g.Key))
        {
            var head = await Streams.StreamLog.LockAsync(scope.Db, scope.Project.Id, topic, part.Key, ct)
                       ?? throw new ApiError(409, "conflict", $"The topic '{topic}' has no partition {part.Key}.");
            var chained = Streams.StreamLog.Chain(head, part.Select(h => h.Message), producer);
            scope.Db.StreamMessages.AddRange(chained);
            count += chained.Count;
        }

        proposal.Status = ProposalStatus.Applied;
        scope.Audit(approver.Actor, "proposal.approved", proposal.Collection, detail: $"{proposal.Id}: published {count} message{(count == 1 ? "" : "s")} to {topic}, proposed by {proposal.ProposedByName}");
        return topic;
    }

    public Task<Decision> RejectAsync(Principal approver, string projectId, string proposalId, string? note, CancellationToken ct)
    {
        RequireOwner(approver);
        return writer.WriteAsync(projectId, async scope =>
        {
            var proposal = await LoadPendingAsync(scope, proposalId, ct);
            Decide(proposal, approver, note);
            proposal.Status = ProposalStatus.Rejected;
            scope.Audit(approver.Actor, "proposal.rejected", proposal.Collection, proposal.RecordId,
                detail: proposal.Id + (note is null ? "" : $": {note}"));
            return new Decision(ProposalDto.From(proposal), null);
        }, ct);
    }

    /// <summary>The agent that proposed a change takes it back before anyone decides it.</summary>
    public Task<Decision> WithdrawAsync(Principal proposer, string projectId, string proposalId, CancellationToken ct) =>
        writer.WriteAsync(projectId, async scope =>
        {
            var proposal = await LoadPendingAsync(scope, proposalId, ct);
            if (proposal.ProposedBy != proposer.KeyId && !proposer.IsOwner)
                throw new ApiError(403, "forbidden", "Only the agent that proposed a change can withdraw it.");
            Decide(proposal, proposer, "Withdrawn by the agent that proposed it.");
            proposal.Status = ProposalStatus.Rejected;
            scope.Audit(proposer.Actor, "proposal.withdrawn", proposal.Collection, proposal.RecordId, detail: proposal.Id);
            return new Decision(ProposalDto.From(proposal), null);
        }, ct);

    private static void RequireOwner(Principal p)
    {
        if (!p.CanApprove) throw new ApiError(403, "forbidden", "You cannot decide proposals in this project. Agents can never approve.");
    }

    private static async Task<Proposal> LoadPendingAsync(WriteScope scope, string id, CancellationToken ct)
    {
        var proposal = await scope.Db.Proposals.SingleOrDefaultAsync(p => p.ProjectId == scope.Project.Id && p.Id == id, ct)
            ?? throw new ApiError(404, "not_found", $"No proposal '{id}'.");
        if (proposal.Status != ProposalStatus.Pending)
            throw new ApiError(409, "already_decided", $"Proposal '{id}' is already {proposal.Status}.");
        return proposal;
    }

    private static void Decide(Proposal proposal, Principal approver, string? note)
    {
        proposal.DecidedBy = approver.Name;
        proposal.DecidedAt = Clock.Now();
        proposal.DecisionNote = note;
    }

    private static string Describe(WriteOutcome outcome) => outcome switch
    {
        WriteOutcome.Conflict c => c.Message,
        WriteOutcome.NotFound n => n.Message,
        WriteOutcome.Invalid i => string.Join(" ", i.Errors),
        WriteOutcome.Forbidden f => f.Message,
        _ => outcome.Status,
    };
}
