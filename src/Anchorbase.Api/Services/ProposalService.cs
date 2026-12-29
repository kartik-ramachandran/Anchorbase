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
public sealed class ProposalService(AnchorDb db, ProjectWriter writer, Streams.StreamSignals signals, Functions.JobService jobs, Functions.JobRunner runner, SchemaProposals schema,
    Storage.StorageService storage)
{
    public sealed record Decision(ProposalDto Proposal, WriteOutcome? Outcome);

    /// <summary>
    /// Proposals, oldest first. Pending ones say what moved since they were proposed: fields of their own row, rows they
    /// point at (as far as <paramref name="viewer"/> may see them), and what a delete would take with it now.
    /// </summary>
    public async Task<IReadOnlyList<ProposalDto>> ListAsync(Principal viewer, string projectId, string? status, string? proposedBy, CancellationToken ct)
    {
        var query = db.Proposals.AsNoTracking().Where(p => p.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(status)) query = query.Where(p => p.Status == status);
        if (!string.IsNullOrWhiteSpace(proposedBy)) query = query.Where(p => p.ProposedBy == proposedBy);
        var list = new List<ProposalDto>();
        var tables = new Dictionary<string, CollectionDef?>();
        WriteScope? reading = null; // Only to work out what deletes would do; nothing is written.
        foreach (var p in await query.OrderBy(p => p.CreatedAt).ToListAsync(ct))
        {
            var dto = ProposalDto.From(p);
            // A pending change to a row that has moved on: does it still apply? Say which of its fields others changed.
            if (p.Status == ProposalStatus.Pending && p.Operation is "update" or "delete" && p.BaseVersion is { } bv)
            {
                if (!tables.TryGetValue(p.Collection, out var def))
                    tables[p.Collection] = def = await RecordService.FindCollectionAsync(db, projectId, p.Collection, ct);
                if (def is not null)
                {
                    var current = await db.Records.AsNoTracking().Where(r => r.ProjectId == projectId && r.Collection == def.Name && r.Id == p.RecordId)
                        .Select(r => (long?)r.Version).FirstOrDefaultAsync(ct);
                    if (current != bv)
                    {
                        var fields = p.Operation == "delete" ? ["*"] : (Json.Parse(p.DataJson) as JsonObject ?? []).Select(kv => kv.Key).ToList();
                        dto = dto with { ChangedSince = p.Operation == "delete"
                            ? ["*"]
                            : await RecordService.ChangedSinceAsync(db, projectId, def, p.RecordId, bv, fields, ct) ?? ["*"] };
                    }
                }
            }

            if (p.Status == ProposalStatus.Pending && Basis.Of(p) is { } basis)
            {
                if (basis.Parents is not null)
                    dto = dto with { ParentChanges = await Basis.VisibleAsync(db, projectId, viewer, await Basis.ParentChangesAsync(db, projectId, basis, ct), ct) };
                if (p.Operation == "delete")
                {
                    reading ??= new WriteScope(db, await db.Projects.AsNoTracking().SingleAsync(x => x.Id == projectId, ct));
                    if (await DeletePlanAsync(reading, p, ct) is { } plan)
                    {
                        var cascade = Basis.Cascade(basis, plan);
                        dto = dto with
                        {
                            Cascade = cascade with { Tables = cascade.Tables.Where(t => viewer.CanRead(t.Key)).ToDictionary() },
                            PendingProposals = viewer.CanApprove ? (await Basis.DependentsAsync(reading, p.Collection, plan, p.Id, ct)).Count : null,
                        };
                    }
                }
            }

            list.Add(dto);
        }

        var ids = list.Select(p => p.Id).ToList();
        var comments = (await db.ProposalComments.AsNoTracking().Where(c => c.ProjectId == projectId && ids.Contains(c.ProposalId)).OrderBy(c => c.At).ToListAsync(ct))
            .ToLookup(c => c.ProposalId);
        return list.Select(p => comments.Contains(p.Id) ? p with { Comments = comments[p.Id].Select(CommentDto.From).ToList() } : p).ToList();
    }

    private static async Task<RecordService.Plan?> DeletePlanAsync(WriteScope scope, Proposal p, CancellationToken ct) =>
        await scope.TableAsync(p.Collection, ct) is { } table
            ? (await RecordService.PlanAsync(scope, table, new ChangeRequest(p.Collection, "delete", p.RecordId, null, null, null), ct)).Plan
            : null;

    /// <summary>What a look at a proposal's basis found: words for the log, and why a policy ends it, if one does.</summary>
    private sealed record Review(string Note = "", string? Stopped = null);

    /// <summary>
    /// Compares what the proposal rested on with how things stand now. A changed parent is noted, unless a policy says that
    /// field ends it. A delete that would now take rows nobody was shown is refused until the approver confirms that very set.
    /// </summary>
    private static async Task<Review> ReviewAsync(WriteScope scope, Proposal p, JsonObject? edits, IReadOnlyList<string>? confirm, CancellationToken ct)
    {
        if (Basis.Of(p) is not { } basis) return new Review();
        if (p.Operation == "delete")
        {
            if (await DeletePlanAsync(scope, p, ct) is not { } plan) return new Review(); // It cannot apply; applying it says why.
            var notes = new List<string>();
            var cascade = Basis.Cascade(basis, plan);
            if (cascade.Grown)
            {
                if (confirm?.Contains(cascade.Token) != true)
                    throw new ApiError(409, "cascade_grown", $"Deleting {p.Collection} '{p.RecordId}' would now also delete or change {cascade.Rows:N0} row{(cascade.Rows == 1 ? "" : "s")} "
                        + $"({string.Join(", ", cascade.Tables.Select(t => $"{t.Value:N0} in {t.Key}"))}); it was {cascade.WhenProposed:N0} when it was proposed. Look at it again, then approve with confirmCascade: [\"{cascade.Token}\"].");
                notes.Add($"confirmed that it takes {cascade.Rows:N0} other rows, {cascade.WhenProposed:N0} when proposed");
            }

            if ((await Basis.DependentsAsync(scope, p.Collection, plan, p.Id, ct)).Count is > 0 and var n) notes.Add(RecordService.Stranded(n));
            return new Review(notes.Count == 0 ? "" : $" ({string.Join("; ", notes)})");
        }

        // A parent the approver swaps for another no longer matters; one that is gone is refused when the change is planned.
        var changes = (await Basis.ParentChangesAsync(scope.Db, scope.Project.Id, basis, ct)).Where(c => !c.Gone && edits?.ContainsKey(c.Field) != true).ToList();
        if (changes.Count == 0) return new Review();
        var stopped = changes.Where(c => c.Stops.Count > 0).ToList();
        return stopped.Count == 0
            ? new Review($" (since it was proposed, {Basis.Describe(changes)})")
            : new Review(Stopped: $"Since it was proposed, {string.Join("; ", stopped.Select(c => $"{c.Field} {c.Table} '{c.Id}' changed ({string.Join(", ", c.Stops)}), and the policy '{c.Policy}' stops it"))}. Nothing was applied; propose it again from how things stand now.");
    }

    public async Task<Decision> ApproveAsync(Principal approver, string projectId, string proposalId, string? note, CancellationToken ct, JsonObject? edits = null,
        IReadOnlyList<string>? confirmCascade = null)
    {
        RequireOwner(approver);
        // A change to the tables themselves is applied by the schema code, as the person who approved it.
        var op = await db.Proposals.AsNoTracking().Where(p => p.ProjectId == projectId && p.Id == proposalId).Select(p => p.Operation).FirstOrDefaultAsync(ct);
        if (op is not null && op.StartsWith(SchemaProposals.Prefix, StringComparison.Ordinal))
        {
            if (edits is { Count: > 0 }) throw new ApiError(422, "invalid", "A schema change cannot be edited when approving. Reject it and ask for what you want.");
            return await schema.ApproveAsync(approver, projectId, proposalId, note, ct);
        }

        // A held upload or file delete: applied by storage, as the person who approved it.
        if (op is "upload" or "delete_file")
        {
            if (edits is { Count: > 0 }) throw new ApiError(422, "invalid", "A file change cannot be edited when approving.");
            return await storage.ApproveHeldAsync(approver, projectId, proposalId, note, ct);
        }

        string? published = null;
        var decision = await writer.WriteAsync(projectId, async scope =>
        {
            var proposal = await LoadPendingAsync(scope, proposalId, ct);
            // A change set is decided whole: approving one part of it alone would apply half of what the agent meant.
            if (proposal.ChangeSetId is { } setId && await scope.Db.Proposals.AnyAsync(x => x.ProjectId == projectId && x.ChangeSetId == setId
                    && x.Id != proposal.Id && x.Status == ProposalStatus.Pending, ct))
                throw new ApiError(409, "part_of_change_set", $"This change is part of change set {setId}; approve or reject the set as a whole.");
            await CheckMayApproveAsync(scope, approver, proposal, ct);
            var review = await ReviewAsync(scope, proposal, edits, confirmCascade, ct);
            if (review.Stopped is { } why)
            {
                Decide(proposal, approver, why);
                proposal.Status = ProposalStatus.Conflicted;
                scope.Audit(approver.Actor, "proposal.conflicted", proposal.Collection, proposal.RecordId, detail: $"{proposal.Id}: {why}");
                return new Decision(ProposalDto.From(proposal), null);
            }

            var (d, topic) = await ApproveInScopeAsync(scope, approver, proposal, note, edits, review.Note, ct);
            published = topic;
            return d;
        }, ct);
        if (published is not null) signals.Notify(projectId, published);
        if (decision.Proposal.Operation == "enqueue") runner.Wake();
        return decision;
    }

    /// <summary>
    /// Approves a change set: every change in it, in the order they were asked for, in one transaction. If any one of them
    /// can no longer apply, none do (the set stays pending, so someone can reject it, or the agent can ask again).
    /// </summary>
    public async Task<IReadOnlyList<Decision>> ApproveSetAsync(Principal approver, string projectId, string setId, string? note, CancellationToken ct,
        IReadOnlyList<string>? confirmCascade = null)
    {
        RequireOwner(approver);
        var published = new List<string>();
        var decisions = await writer.WriteAsync(projectId, async scope =>
        {
            var members = await scope.Db.Proposals.Where(p => p.ProjectId == projectId && p.ChangeSetId == setId && p.Status == ProposalStatus.Pending)
                .OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).ToListAsync(ct);
            if (members.Count == 0) throw new ApiError(404, "not_found", $"No pending change set '{setId}'.");
            var list = new List<Decision>();
            // Every member is looked at before any applies: what the set itself changes is not something that moved.
            var reviews = new Dictionary<string, Review>();
            foreach (var proposal in members)
            {
                await CheckMayApproveAsync(scope, approver, proposal, ct);
                var review = reviews[proposal.Id] = await ReviewAsync(scope, proposal, null, confirmCascade, ct);
                if (review.Stopped is { } why)
                    throw new ApiError(409, "conflict", $"Nothing in the set was applied: {proposal.Collection}/{proposal.RecordId} can no longer apply ({why})");
            }

            foreach (var proposal in members)
            {
                var (d, topic) = await ApproveInScopeAsync(scope, approver, proposal, note, null, reviews[proposal.Id].Note, ct);
                if (topic is not null) published.Add(topic);
                if (d.Proposal.Status is ProposalStatus.Conflicted)
                    throw new ApiError(409, "conflict", $"Nothing in the set was applied: {proposal.Collection}/{proposal.RecordId} can no longer apply ({d.Proposal.DecisionNote}).");
                list.Add(d);
            }

            scope.Audit(approver.Actor, "changeset.approved", detail: $"{setId}: {members.Count} change{(members.Count == 1 ? "" : "s")}" + (note is null ? "" : $": {note}"));
            return (IReadOnlyList<Decision>)list;
        }, ct);
        foreach (var t in published.Distinct()) signals.Notify(projectId, t);
        return decisions;
    }

    public Task<IReadOnlyList<Decision>> RejectSetAsync(Principal approver, string projectId, string setId, string? note, CancellationToken ct)
    {
        RequireOwner(approver);
        return writer.WriteAsync(projectId, async scope =>
        {
            var members = await scope.Db.Proposals.Where(p => p.ProjectId == projectId && p.ChangeSetId == setId && p.Status == ProposalStatus.Pending).ToListAsync(ct);
            if (members.Count == 0) throw new ApiError(404, "not_found", $"No pending change set '{setId}'.");
            foreach (var p in members)
            {
                Decide(p, approver, note);
                p.Status = ProposalStatus.Rejected;
                scope.Audit(approver.Actor, "proposal.rejected", p.Collection, p.RecordId, detail: p.Id + (note is null ? "" : $": {note}"));
            }

            scope.Audit(approver.Actor, "changeset.rejected", detail: setId + (note is null ? "" : $": {note}"));
            return (IReadOnlyList<Decision>)members.Select(p => new Decision(ProposalDto.From(p), null)).ToList();
        }, ct);
    }

    /// <summary>Decides one proposal inside a write. Returns the decision, and the topic messages were published to, if any.</summary>
    private async Task<(Decision Decision, string? Topic)> ApproveInScopeAsync(
        WriteScope scope, Principal approver, Proposal proposal, string? note, JsonObject? edits, string moved, CancellationToken ct)
    {
        var others = await GateAsync(scope, approver, proposal, note, ct);
        if (others is null) return (new Decision(ProposalDto.From(proposal), null), null);
        return await ApplyApprovedAsync(scope, approver, proposal, note, edits, others + moved, ct);
    }

    /// <summary>
    /// The checks every approval passes: not the proposer's own, people only or a strong sign-in where the project says so,
    /// not expired. With two people required, the first approval is recorded and null comes back: nothing to apply yet.
    /// Otherwise, the names of earlier approvers (for the log), or "".
    /// </summary>
    internal static async Task<string?> GateAsync(WriteScope scope, Principal approver, Proposal proposal, string? note, CancellationToken ct)
    {
        await CheckMayApproveAsync(scope, approver, proposal, ct);

        // Two people: the first approval is recorded and the change waits for the second, from someone else.
        var approvals = Json.Parse(proposal.ApprovalsJson) as JsonArray ?? [];
        if (approvals.Any(a => a?["id"]?.GetValue<string>() == approver.KeyId))
            throw new ApiError(409, "already_approved", "You have already approved this; it needs someone else too.");
        if (approvals.Count + 1 < proposal.RequiredApprovals)
        {
            approvals.Add(new JsonObject { ["id"] = approver.KeyId, ["name"] = approver.Name, ["at"] = Clock.Format(Clock.Now()), ["note"] = note });
            proposal.ApprovalsJson = approvals.ToJsonString();
            scope.Audit(approver.Actor, "proposal.endorsed", proposal.Collection, proposal.RecordId,
                detail: $"{proposal.Id}: approval {approvals.Count} of {proposal.RequiredApprovals}" + (note is null ? "" : $": {note}"));
            return null;
        }

        return approvals.Count == 0 ? "" : $", after {string.Join(", ", approvals.Select(a => a?["name"]?.GetValue<string>()))}";
    }

    private static async Task CheckMayApproveAsync(WriteScope scope, Principal approver, Proposal proposal, CancellationToken ct)
    {
        // Four eyes: whoever asked for a change cannot also be the one who lets it through.
        if (proposal.ProposedBy == approver.KeyId)
            throw new ApiError(403, "own_proposal", "You proposed this change, so someone else must approve it.");
        var gov = await scope.GovernanceAsync(ct);
        if (gov.ApprovalsByPeopleOnly && !approver.IsPerson)
            throw new ApiError(403, "people_only", "In this project only people approve changes, signed in to the studio; keys cannot.");
        if (gov.RequireStrongAuthToApprove && approver.IsPerson && !approver.StrongAuth)
            throw new ApiError(403, "strong_auth", "In this project approving needs two-step sign-in. Set up an authenticator under Your account, then sign in again.");
        if (proposal.ExpiresAt is { } expires && expires < Clock.Now())
            throw new ApiError(409, "expired", "This proposal has expired; nobody decided it in time. Ask the agent to propose it again.");
    }

    private async Task<(Decision Decision, string? Topic)> ApplyApprovedAsync(
        WriteScope scope, Principal approver, Proposal proposal, string? note, JsonObject? edits, string others, CancellationToken ct)
    {
        if (proposal.Operation == "publish")
            return (new Decision(ProposalDto.From(proposal), null), await PublishHeldAsync(scope, proposal, approver, note, ct));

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
                    detail: $"{proposal.Id}: queued {job.Function}, asked for by {proposal.ProposedByName}{others}");
            }

            return (new Decision(ProposalDto.From(proposal), null), null);
        }

        // The approver may adjust what is applied (a figure, a spelling): the change as asked for stays in the log.
        var edited = "";
        if (edits is { Count: > 0 })
        {
            if (proposal.Operation == "delete") throw new ApiError(422, "invalid", "A delete has nothing to edit.");
            if (!approver.CanDo(proposal.Collection, "update")) throw new ApiError(403, "forbidden", "You may not change this table yourself, so you cannot edit what an agent asked for.");
            var data = Json.Parse(proposal.DataJson) as JsonObject ?? [];
            foreach (var (k, v) in edits) data[k] = v?.DeepClone();
            scope.Audit(approver.Actor, "proposal.edited", proposal.Collection, proposal.RecordId, before: proposal.DataJson, after: data.ToJsonString(),
                detail: $"{proposal.Id}: {string.Join(", ", edits.Select(kv => kv.Key))} changed before approving");
            proposal.DataJson = data.ToJsonString();
            edited = $"; edited by {approver.Name} ({string.Join(", ", edits.Select(kv => kv.Key))})";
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
            var rebased = "";
            // The row moved on, but nobody touched the fields this change sets: it still says what the agent meant,
            // so apply it on top of the newer row rather than make someone ask the agent again.
            if (error is WriteOutcome.Conflict && proposal.Operation == "update" && proposal.BaseVersion is { } seen
                && await RecordService.ChangedSinceAsync(scope.Db, scope.Project.Id, collection, proposal.RecordId, seen,
                    (request.Data ?? []).Select(kv => kv.Key), ct) is { Count: 0 })
            {
                (plan, error) = await RecordService.PlanAsync(scope, collection, request with { BaseVersion = null }, ct);
                rebased = $" (the row moved on from version {seen}; none of the fields it sets had changed)";
            }

            outcome = error ?? RecordService.Apply(scope, approver.Actor, collection, proposal.Operation, plan!,
                via: $"Approved {proposal.Id}, proposed by {proposal.ProposedByName}{others}{rebased}{edited}" + (proposal.Reason is null ? "" : $" ({proposal.Reason})") + (note is null ? "" : $": {note}"));
        }

        Decide(proposal, approver, note);
        if (outcome is WriteOutcome.Applied applied)
        {
            proposal.Status = ProposalStatus.Applied;
            proposal.ResultVersion = applied.Record.Version;
            scope.Audit(approver.Actor, "proposal.approved", proposal.Collection, proposal.RecordId, detail: proposal.Id + others);
        }
        else
        {
            // The record moved on since the agent proposed this. Nothing is applied; the agent can re-propose.
            proposal.Status = ProposalStatus.Conflicted;
            proposal.DecisionNote = Describe(outcome);
            scope.Audit(approver.Actor, "proposal.conflicted", proposal.Collection, proposal.RecordId,
                detail: $"{proposal.Id}: {proposal.DecisionNote}");
        }

        return (new Decision(ProposalDto.From(proposal), outcome), null);
    }

    // ---------------------------------------------------------------- Comments

    /// <summary>
    /// A note on a proposal: a person asking the agent something, or the agent answering. The proposer and anyone who may
    /// decide it can comment; the comment is in the audit log too.
    /// </summary>
    public async Task<CommentDto> CommentAsync(Principal who, string projectId, string proposalId, string? text, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ApiError(422, "invalid", "Write something.");
        if (text.Length > 4000) throw new ApiError(422, "invalid", "Keep a comment under 4,000 characters.");
        return await writer.WriteAsync(projectId, async scope =>
        {
            var p = await scope.Db.Proposals.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Id == proposalId, ct)
                    ?? throw new ApiError(404, "not_found", $"No proposal '{proposalId}'.");
            if (p.ProposedBy != who.KeyId && !who.CanApprove) throw new ApiError(403, "forbidden", "Only the proposer and the people who decide it can comment.");
            var c = new ProposalComment
            {
                Id = Ids.New("cmt"), ProjectId = projectId, ProposalId = proposalId, ById = who.KeyId, ByName = who.Name,
                ByKind = who.Actor.Kind, Text = text.Trim(), At = Clock.Now(),
            };
            scope.Db.ProposalComments.Add(c);
            scope.Audit(who.Actor, "proposal.commented", p.Collection, p.RecordId, detail: $"{p.Id}: {c.Text}");
            return CommentDto.From(c);
        }, ct);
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

    public async Task<Decision> RejectAsync(Principal approver, string projectId, string proposalId, string? note, CancellationToken ct)
    {
        RequireOwner(approver);
        var (decision, rejected) = await writer.WriteAsync(projectId, async scope =>
        {
            var proposal = await LoadPendingAsync(scope, proposalId, ct);
            // Rejecting part of a change set rejects the set: what is left would not be what the agent asked for.
            var members = proposal.ChangeSetId is { } setId
                ? await scope.Db.Proposals.Where(x => x.ProjectId == projectId && x.ChangeSetId == setId && x.Status == ProposalStatus.Pending).ToListAsync(ct)
                : [proposal];
            foreach (var member in members)
            {
                Decide(member, approver, note);
                member.Status = ProposalStatus.Rejected;
                scope.Audit(approver.Actor, "proposal.rejected", member.Collection, member.RecordId,
                    detail: member.Id + (note is null ? "" : $": {note}"));
            }

            if (members.Count > 1) scope.Audit(approver.Actor, "changeset.rejected", detail: proposal.ChangeSetId + (note is null ? "" : $": {note}"));
            return (new Decision(ProposalDto.From(proposal), null), proposal);
        }, ct);
        await storage.ForgetHeldAsync(projectId, rejected); // A rejected upload's held content goes.
        return decision;
    }

    /// <summary>The agent that proposed a change takes it back before anyone decides it.</summary>
    public async Task<Decision> WithdrawAsync(Principal proposer, string projectId, string proposalId, CancellationToken ct)
    {
        var (decision, withdrawn) = await writer.WriteAsync(projectId, async scope =>
        {
            var proposal = await LoadPendingAsync(scope, proposalId, ct);
            if (proposal.ProposedBy != proposer.KeyId && !proposer.IsOwner)
                throw new ApiError(403, "forbidden", "Only the agent that proposed a change can withdraw it.");
            Decide(proposal, proposer, "Withdrawn by the agent that proposed it.");
            proposal.Status = ProposalStatus.Rejected;
            scope.Audit(proposer.Actor, "proposal.withdrawn", proposal.Collection, proposal.RecordId, detail: proposal.Id);
            return (new Decision(ProposalDto.From(proposal), null), proposal);
        }, ct);
        await storage.ForgetHeldAsync(projectId, withdrawn);
        return decision;
    }

    private static void RequireOwner(Principal p)
    {
        if (!p.CanApprove) throw new ApiError(403, "forbidden", "You cannot decide proposals in this project. Agents can never approve.");
    }

    internal static async Task<Proposal> LoadPendingAsync(WriteScope scope, string id, CancellationToken ct)
    {
        var proposal = await scope.Db.Proposals.SingleOrDefaultAsync(p => p.ProjectId == scope.Project.Id && p.Id == id, ct)
            ?? throw new ApiError(404, "not_found", $"No proposal '{id}'.");
        if (proposal.Status != ProposalStatus.Pending)
            throw new ApiError(409, "already_decided", $"Proposal '{id}' is already {proposal.Status}.");
        return proposal;
    }

    internal static void Decide(Proposal proposal, Principal approver, string? note)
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
