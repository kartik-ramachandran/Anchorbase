using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>
/// Writes and reads records. Every write goes through one path, whether it comes from the REST API,
/// sync push, MCP or an approved proposal: check the grant, check the schema and base version, then
/// either apply it with an audit entry or park it as a proposal for a person to decide.
/// </summary>
public sealed class RecordService(AnchorDb db, ProjectWriter writer, KeyMeter? meter = null, Notifier? notifier = null, QuotaService? quotas = null)
{
    public Task<WriteOutcome> SubmitAsync(Principal principal, string projectId, ChangeRequest req, CancellationToken ct)
    {
        var op = req.Operation.ToLowerInvariant();
        if (op is not ("create" or "update" or "delete"))
            return Task.FromResult<WriteOutcome>(new WriteOutcome.Invalid(["Operation must be create, update or delete."]));

        if (!principal.CanDo(req.Collection, op))
            return Task.FromResult<WriteOutcome>(new WriteOutcome.Forbidden(
                $"This key may not {op} records in '{req.Collection}'."));

        req = Auth.AppRules.Prepare(principal, req with { Operation = op });
        return writer.WriteAsync(projectId, async scope =>
        {
            var collection = await scope.TableAsync(req.Collection, ct);
            if (collection is null) return new WriteOutcome.NotFound($"No collection named '{req.Collection}'.");

            // Check the change before parking it, so a person never reviews something that cannot apply.
            var (plan, error) = await PlanAsync(scope, collection, req, ct);
            if (error is not null) return error;
            Auth.AppRules.CheckExisting(principal, req, plan!.Existing is { Deleted: false } live ? live.DataJson : null, scope.FieldsOf(collection));
            Auth.AppRules.CheckFinal(principal, req, plan.RecordId, plan.FinalData, scope.FieldsOf(collection));
            return await DecideAsync(scope, principal, collection, req, plan!, ct);
        }, ct);
    }

    /// <summary>
    /// Several changes, all or nothing: they are checked and applied in one write, and if any one cannot apply
    /// (invalid, conflicting, not allowed), none do and the error names it. Changes the caller's grants hold for
    /// approval come back as proposals, like single writes.
    /// </summary>
    public async Task<IReadOnlyList<WriteOutcome>> SubmitManyAsync(
        Principal principal, string projectId, IReadOnlyList<ChangeRequest> changes, CancellationToken ct, int max = 500)
    {
        if (changes.Count == 0) return [];
        if (changes.Count > max) throw new ApiError(413, "too_many", $"Send at most {max} changes at a time.");
        var normalized = new List<ChangeRequest>(changes.Count);
        for (var i = 0; i < changes.Count; i++)
        {
            var op = changes[i].Operation.ToLowerInvariant();
            if (op is not ("create" or "update" or "delete")) throw new ApiError(422, "invalid", $"Change {i + 1}: operation must be create, update or delete.");
            if (!principal.CanDo(changes[i].Collection, op))
                throw new ApiError(403, "forbidden", $"Change {i + 1}: this key may not {op} rows in '{changes[i].Collection}'.");
            normalized.Add(Auth.AppRules.Prepare(principal, changes[i] with { Operation = op }));
        }

        var ids = normalized.Where(c => c.RecordId is not null).GroupBy(c => (c.Collection, c.RecordId)).FirstOrDefault(g => g.Count() > 1);
        if (ids is not null) throw new ApiError(422, "invalid", $"Row '{ids.Key.RecordId}' appears more than once in one request.");

        return await writer.WriteAsync(projectId, async scope =>
        {
            var outcomes = new List<WriteOutcome>(normalized.Count);
            for (var i = 0; i < normalized.Count; i++)
            {
                var req = normalized[i];
                var collection = await scope.TableAsync(req.Collection, ct)
                                 ?? throw new ApiError(404, "not_found", $"Change {i + 1}: no table '{req.Collection}'.");
                var (plan, error) = await PlanAsync(scope, collection, req, ct);
                // Throwing undoes every change made so far in this write: nothing is saved.
                if (error is not null) throw ErrorFor(error, i);
                Auth.AppRules.CheckExisting(principal, req, plan!.Existing is { Deleted: false } live ? live.DataJson : null, scope.FieldsOf(collection));
                Auth.AppRules.CheckFinal(principal, req, plan.RecordId, plan.FinalData, scope.FieldsOf(collection));
                var outcome = await DecideAsync(scope, principal, collection, req, plan!, ct);
                if (outcome is WriteOutcome.Forbidden denied) throw ErrorFor(denied, i);
                outcomes.Add(outcome);
            }

            return (IReadOnlyList<WriteOutcome>)outcomes;
        }, ct);
    }

    /// <summary>
    /// Many changes, each with its own outcome (unlike <see cref="SubmitManyAsync"/>, one refused change does not stop the
    /// others), applied in order and committed together: one transaction and one commit for the lot instead of one per
    /// change. A row that appears twice starts a new group, so a later change always sees the earlier one.
    /// </summary>
    public async Task<IReadOnlyList<WriteOutcome>> SubmitEachAsync(
        Principal principal, string projectId, IReadOnlyList<ChangeRequest> changes, CancellationToken ct)
    {
        var outcomes = new List<WriteOutcome>(changes.Count);
        var start = 0;
        while (start < changes.Count)
        {
            // The longest run from here in which no row appears twice.
            var seen = new HashSet<(string, string)>();
            var end = start;
            while (end < changes.Count && (changes[end].RecordId is not { } id || seen.Add((changes[end].Collection, id)))) end++;
            var group = changes.Skip(start).Take(end - start).ToList();
            outcomes.AddRange(await writer.WriteAsync(projectId, async scope =>
            {
                // Read the group's rows, and the rows they reference, in a few queries rather than one per change.
                foreach (var byTable in group.Where(c => c.RecordId is not null).GroupBy(c => c.Collection))
                {
                    await scope.PrefetchRowsAsync(byTable.Key, byTable.Select(c => c.RecordId!).ToList(), ct);
                    if (await scope.TableAsync(byTable.Key, ct) is not { } def) continue;
                    foreach (var f in scope.FieldsOf(def).Where(f => f.References is not null))
                    {
                        var targets = byTable.Select(c => c.Data?[f.Name]).OfType<JsonNode>()
                            .Select(v => v.GetValueKind() == System.Text.Json.JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString()).ToList();
                        if (targets.Count > 0) await scope.PrefetchLiveIdsAsync(f.References!, targets, ct);
                    }
                }

                var results = new List<WriteOutcome>(group.Count);
                foreach (var change in group)
                {
                    var op = change.Operation.ToLowerInvariant();
                    if (op is not ("create" or "update" or "delete"))
                    {
                        results.Add(new WriteOutcome.Invalid(["Operation must be create, update or delete."]));
                        continue;
                    }

                    if (!principal.CanDo(change.Collection, op))
                    {
                        results.Add(new WriteOutcome.Forbidden($"This key may not {op} records in '{change.Collection}'."));
                        continue;
                    }

                    ChangeRequest req;
                    try { req = Auth.AppRules.Prepare(principal, change with { Operation = op }); }
                    catch (ApiError e) { results.Add(new WriteOutcome.Forbidden(e.Message)); continue; }
                    var collection = await scope.TableAsync(req.Collection, ct);
                    if (collection is null)
                    {
                        results.Add(new WriteOutcome.NotFound($"No collection named '{req.Collection}'."));
                        continue;
                    }

                    var (plan, error) = await PlanAsync(scope, collection, req, ct);
                    if (error is null)
                    {
                        try
                        {
                            Auth.AppRules.CheckExisting(principal, req, plan!.Existing is { Deleted: false } live ? live.DataJson : null, scope.FieldsOf(collection));
                            Auth.AppRules.CheckFinal(principal, req, plan.RecordId, plan.FinalData, scope.FieldsOf(collection));
                        }
                        catch (ApiError e)
                        {
                            results.Add(e.Status == 404 ? new WriteOutcome.NotFound(e.Message) : new WriteOutcome.Forbidden(e.Message));
                            continue;
                        }
                    }

                    results.Add(error ?? await DecideAsync(scope, principal, collection, req, plan!, ct));
                }

                return (IReadOnlyList<WriteOutcome>)results;
            }, ct));
            start = end;
        }

        return outcomes;
    }

    /// <summary>
    /// A change set: several changes, maybe across tables, that only make sense together (an invoice and its lines, a
    /// transfer between two accounts). They are decided as one: if any needs approval, all are held as one set that a
    /// person approves or rejects whole (with the most approvals any of them needs); if any is refused, none happen;
    /// otherwise all apply in one transaction.
    /// </summary>
    public async Task<(string SetId, IReadOnlyList<WriteOutcome> Outcomes)> SubmitSetAsync(
        Principal principal, string projectId, string? reason, IReadOnlyList<ChangeRequest> changes, bool dryRun, CancellationToken ct)
    {
        if (changes.Count == 0) throw new ApiError(422, "invalid", "A change set needs at least one change.");
        if (changes.Count > 100) throw new ApiError(413, "too_many", "A change set holds at most 100 changes.");
        var setId = Ids.New("set");
        var normalized = new List<ChangeRequest>(changes.Count);
        for (var i = 0; i < changes.Count; i++)
        {
            var op = changes[i].Operation.ToLowerInvariant();
            if (op is not ("create" or "update" or "delete")) throw new ApiError(422, "invalid", $"Change {i + 1}: operation must be create, update or delete.");
            if (!principal.CanDo(changes[i].Collection, op))
                throw new ApiError(403, "forbidden", $"Change {i + 1}: this key may not {op} rows in '{changes[i].Collection}'.");
            normalized.Add(Auth.AppRules.Prepare(principal, changes[i] with { Operation = op, Reason = changes[i].Reason ?? reason, ChangeSetId = setId, DryRun = false }));
        }

        var twice = normalized.Where(c => c.RecordId is not null).GroupBy(c => (c.Collection, c.RecordId)).FirstOrDefault(g => g.Count() > 1);
        if (twice is not null) throw new ApiError(422, "invalid", $"Row '{twice.Key.RecordId}' appears more than once in one change set.");

        var outcomes = await writer.WriteAsync(projectId, async scope =>
        {
            var gov = await scope.GovernanceAsync(ct);
            var planned = new List<(ChangeRequest Req, CollectionDef Table, Plan Plan, WriteDecision Decision)>();
            for (var i = 0; i < normalized.Count; i++)
            {
                var req = normalized[i];
                var table = await scope.TableAsync(req.Collection, ct) ?? throw new ApiError(404, "not_found", $"Change {i + 1}: no table '{req.Collection}'.");
                var (plan, error) = await PlanAsync(scope, table, req, ct);
                if (error is not null) throw ErrorFor(error, i);
                var existing = plan!.Existing is { Deleted: false } live ? JsonNode.Parse(live.DataJson!) as JsonObject : null;
                Auth.AppRules.CheckExisting(principal, req, existing?.ToJsonString(), scope.FieldsOf(table));
                Auth.AppRules.CheckFinal(principal, req, plan.RecordId, plan.FinalData, scope.FieldsOf(table));
                if (FieldAccess.WriteProblem(principal, req, plan.RecordId, existing, plan.FinalData, scope.FieldsOf(table)) is { } problem)
                    throw new ApiError(403, "forbidden", $"Change {i + 1}: {problem}");
                var decision = Governance.Decide(gov, principal, req, existing, plan.FinalData);
                if (decision.Mode == "deny") throw new ApiError(403, "forbidden", $"Change {i + 1}: {decision.Message}");
                planned.Add((req, table, plan, decision));
                // Changes later in the set may point at a row this one adds, and may not at one it deletes.
                if (req.Operation != "update") scope.WillBeLive(table.Name, plan.RecordId, live: req.Operation == "create");
            }

            var held = planned.Where(p => p.Decision.Mode == "propose").ToList();
            var setDecision = held.Count == 0 ? WriteDecision.Apply
                : WriteDecision.Propose(held.Max(p => p.Decision.RequiredApprovals), string.Join(", ", held.Select(p => p.Decision.Policy).OfType<string>().Distinct()) is { Length: > 0 } names ? names : null);
            if (dryRun)
            {
                return (IReadOnlyList<WriteOutcome>)planned.Select(p => (WriteOutcome)new WriteOutcome.Preview(
                    held.Count > 0 ? "pending_approval" : "applied", setDecision.Policy, held.Count > 0 ? setDecision.RequiredApprovals : 0, null,
                    p.Plan.Existing is { Deleted: false } row ? FieldAccess.Shape(principal, RecordDto.From(row)) : null,
                    FieldAccess.Shape(principal, p.Req.Collection, p.Plan.FinalData))).ToList();
            }

            if (held.Count == 0 && quotas is not null && planned.Count(p => p.Plan.Existing is not { Deleted: false }) is > 0 and var adding)
                await quotas.CheckRowsAsync(scope.Db, scope.Project.Id, adding, ct);
            var list = new List<WriteOutcome>();
            foreach (var p in planned)
            {
                if (principal.IsAgent && await MeterAsync(scope, principal, gov, ct) is WriteOutcome.Forbidden stopped)
                    throw new ApiError(403, "forbidden", stopped.Message);
                list.Add(held.Count > 0
                    ? await ProposeAsync(scope, principal, p.Table, p.Req, p.Plan, setDecision, gov, ct, order: list.Count)
                    : Apply(scope, principal.Actor, p.Table, p.Req.Operation, p.Plan, via: p.Req.Reason));
            }

            if (held.Count > 0) scope.Audit(principal.Actor, "changeset.proposed", detail: $"{setId}: {list.Count} changes" + (reason is null ? "" : $" ({reason})"));
            return list;
        }, ct);
        return (setId, outcomes);
    }

    private static ApiError ErrorFor(WriteOutcome outcome, int index) => outcome switch
    {
        WriteOutcome.Conflict c => new ApiError(409, "conflict", $"Change {index + 1}: {c.Message}"),
        WriteOutcome.Invalid v => new ApiError(422, "invalid", $"Change {index + 1}: {string.Join(" ", v.Errors)}"),
        WriteOutcome.Forbidden f => new ApiError(403, "forbidden", $"Change {index + 1}: {f.Message}"),
        WriteOutcome.NotFound n => new ApiError(404, "not_found", $"Change {index + 1}: {n.Message}"),
        _ => new ApiError(500, "error", $"Change {index + 1} could not be applied."),
    };

    /// <summary>A change worked out. Follow: the changes a delete brings with it (cascades, fields set to null).</summary>
    internal sealed record Plan(string RecordId, RecordRow? Existing, JsonObject? FinalData)
    {
        public List<(CollectionDef Table, string Operation, Plan Plan, string Via)>? Follow { get; init; }
    }

    internal static async Task<(Plan? Plan, WriteOutcome? Error)> PlanAsync(
        WriteScope scope, CollectionDef collection, ChangeRequest req, CancellationToken ct, bool checkReferences = true, int depth = 0)
    {
        var id = req.RecordId;
        var generated = false;
        if (string.IsNullOrWhiteSpace(id))
        {
            if (req.Operation != "create") return (null, new WriteOutcome.Invalid(["A record id is required."]));
            id = Guid.NewGuid().ToString();
            generated = true;
        }

        // A row with an id made just now cannot be there already: no need to look.
        var existing = generated ? null
            : scope.TryGetPrefetched(collection.Name, id, out var prefetched) ? prefetched
            : await scope.Db.Records.SingleOrDefaultAsync(r => r.ProjectId == scope.Project.Id && r.Collection == collection.Name && r.Id == id, ct);
        var live = existing is { Deleted: false } ? existing : null;

        JsonObject? final;
        switch (req.Operation)
        {
            case "create":
                if (live is not null)
                    return (null, new WriteOutcome.Conflict($"Record '{id}' already exists.", RecordDto.From(live)));
                if (req.Data is null) return (null, new WriteOutcome.Invalid(["Data is required to create a record."]));
                final = Constraints.WithDefaults(scope.FieldsOf(collection), req.Data); // A copy only when defaults fill something in.
                break;

            case "update":
                if (live is null) return (null, new WriteOutcome.NotFound($"No record '{id}' in '{collection.Name}'."));
                if (req.BaseVersion is { } bv && bv != live.Version)
                    return (null, new WriteOutcome.Conflict(
                        $"Record '{id}' is at version {live.Version}, not {bv}.", RecordDto.From(live)));
                if (req.Data is null) return (null, new WriteOutcome.Invalid(["Data is required to update a record."]));
                final = Merge(JsonNode.Parse(live.DataJson!)!.AsObject(), req.Data);
                break;

            default: // delete
                if (live is null) return (null, new WriteOutcome.NotFound($"No record '{id}' in '{collection.Name}'."));
                if (req.BaseVersion is { } dv && dv != live.Version)
                    return (null, new WriteOutcome.Conflict(
                        $"Record '{id}' is at version {live.Version}, not {dv}.", RecordDto.From(live)));
                final = null;
                break;
        }

        if (final is not null)
        {
            var fields = scope.FieldsOf(collection);
            var errors = SchemaValidator.Validate(fields, final);
            if (errors.Count > 0) return (null, new WriteOutcome.Invalid(errors));

            // Like a foreign key: a reference must point at a row that exists. Imports skip this (rows may arrive in any order).
            if (checkReferences)
            {
                foreach (var f in fields.Where(f => f.References is not null))
                {
                    if (final[f.Name] is not { } value) continue;
                    var target = value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();
                    if (f.References == collection.Name && target == id) continue; // A row may point at itself.
                    // A row added or changed earlier in this same write counts, before it is saved.
                    var local = scope.Db.Records.Local.FirstOrDefault(r => r.Collection == f.References && r.Id == target);
                    var exists = scope.PlannedLive(f.References!, target) ?? (local is not null
                        ? !local.Deleted
                        : scope.KnownLive(f.References!, target) ?? await scope.Db.Records.AsNoTracking().AnyAsync(
                            r => r.ProjectId == scope.Project.Id && r.Collection == f.References && r.Id == target && !r.Deleted, ct));
                    if (!exists) return (null, new WriteOutcome.Invalid([$"Field '{f.Name}' points at {f.References} '{target}', which does not exist."]));
                }
            }

            // Unique fields and unique indexes, as things stand in this write.
            var before = live?.DataJson is { } b && req.Operation != "create" ? JsonNode.Parse(b) as JsonObject : null;
            if (await Constraints.UniqueProblemAsync(scope, collection, fields, id, before, final, ct) is { } clash)
                return (null, new WriteOutcome.Conflict(clash, null));
        }
        else
        {
            // Deleting a row others point at: each referencing field's rule decides (restrict, cascade, set null).
            if (depth > 20) return (null, new WriteOutcome.Invalid(["Deleting this would cascade more than 20 tables deep."]));
            var (follow, refused) = await Constraints.OnDeleteAsync(scope, collection, id, ct);
            if (refused is not null) return (null, new WriteOutcome.Conflict(refused, null));
            if (follow.Count > 0)
            {
                var plans = new List<(CollectionDef, string, Plan, string)>();
                foreach (var (table, child) in follow)
                {
                    var (p, error) = await PlanAsync(scope, table, child, ct, checkReferences: false, depth + 1);
                    if (error is WriteOutcome.NotFound) continue; // Already going, through another path.
                    if (error is not null) return (null, error);
                    plans.Add((table, child.Operation, p!, child.Reason!));
                }

                return (new Plan(id, existing, final) { Follow = plans }, null);
            }
        }

        return (new Plan(id, existing, final), null);
    }

    /// <summary>Top-level merge: fields in the patch replace the record's; a null removes the field.</summary>
    private static JsonObject Merge(JsonObject current, JsonObject patch)
    {
        var merged = (JsonObject)current.DeepClone();
        foreach (var (key, value) in patch)
        {
            if (value is null) merged.Remove(key);
            else merged[key] = value.DeepClone();
        }

        return merged;
    }

    internal static WriteOutcome.Applied Apply(
        WriteScope scope, Actor actor, CollectionDef table, string operation, Plan plan, string? via)
    {
        var collection = table.Name;
        var existing = plan.Existing;
        var before = existing is { Deleted: false } ? existing.DataJson : null;
        var after = plan.FinalData?.ToJsonString();
        var action = operation switch { "create" => "record.created", "update" => "record.updated", _ => "record.deleted" };
        var entry = scope.Audit(actor, action, collection, plan.RecordId, before, after, via);

        var created = existing is null or { Deleted: true };
        if (existing is null)
        {
            existing = new RecordRow
            {
                ProjectId = scope.Project.Id,
                Collection = collection,
                Id = plan.RecordId,
                Version = 0,
            };
            scope.Db.Records.Add(existing);
        }

        existing.Version += 1;
        existing.DataJson = after;
        existing.Deleted = operation == "delete";
        existing.Seq = entry.Seq;
        existing.UpdatedAt = entry.At;
        existing.UpdatedBy = actor.Name;
        Silver.SilverService.OnRowChanged(scope, table, existing, plan.FinalData);

        // What a delete brings with it: rows that cascade, and references set to null. Each is a change of its own in the log.
        foreach (var (followTable, followOp, followPlan, why) in plan.Follow ?? [])
            Apply(scope, actor, followTable, followOp, followPlan, why);

        // The data just written, as it is: no need to parse it back out of the row.
        var dto = new RecordDto(existing.Id, existing.Collection, existing.Version, existing.Seq, existing.Deleted, plan.FinalData, existing.UpdatedAt, existing.UpdatedBy);
        return new WriteOutcome.Applied(dto, created && operation == "create");
    }

    /// <summary>
    /// The one place a checked change is decided: the key's field and row limits, then the project's approval policies
    /// (else the grant), then, for agents, their daily budget and a sudden burst. A dry run stops before anything is saved.
    /// </summary>
    private async Task<WriteOutcome> DecideAsync(WriteScope scope, Principal principal, CollectionDef collection, ChangeRequest req, Plan plan, CancellationToken ct)
    {
        var existing = plan.Existing is { Deleted: false } live ? JsonNode.Parse(live.DataJson!) as JsonObject : null;
        if (FieldAccess.WriteProblem(principal, req, plan.RecordId, existing, plan.FinalData, scope.FieldsOf(collection)) is { } problem)
        {
            Infrastructure.Telemetry.Refused.Add(1, new KeyValuePair<string, object?>("reason", "grant"));
            return new WriteOutcome.Forbidden(problem);
        }

        var gov = await scope.GovernanceAsync(ct);
        var decision = Governance.Decide(gov, principal, req, existing, plan.FinalData);
        var stranded = req.Operation == "delete" && principal.CanApprove && (req.DryRun || decision.Mode == "apply")
            ? (await Basis.DependentsAsync(scope, collection.Name, plan, null, ct)).Count : 0;
        if (req.DryRun)
        {
            var current = plan.Existing is { Deleted: false } row ? FieldAccess.Shape(principal, RecordDto.From(row)) : null;
            var wouldBe = decision.Mode switch { "deny" => "denied", "propose" => "pending_approval", _ => "applied" };
            return new WriteOutcome.Preview(wouldBe, decision.Policy, decision.Mode == "propose" ? decision.RequiredApprovals : 0,
                decision.Message, current, FieldAccess.Shape(principal, req.Collection, plan.FinalData))
            {
                Cascade = req.Operation == "delete" ? Basis.CascadeTables(plan).Where(t => principal.CanRead(t.Key)).ToDictionary() : null,
                PendingProposals = req.Operation == "delete" && principal.CanApprove ? stranded : null,
            };
        }

        if (decision.Mode == "deny")
        {
            Infrastructure.Telemetry.Refused.Add(1, new KeyValuePair<string, object?>("reason", "policy"));
            return new WriteOutcome.Forbidden(decision.Message!);
        }
        if (principal.IsAgent && await MeterAsync(scope, principal, gov, ct) is { } stopped) return stopped;
        if (decision.Mode != "propose" && plan.Existing is not { Deleted: false } && quotas is not null)
            await quotas.CheckRowsAsync(scope.Db, scope.Project.Id, 1, ct);
        if (decision.Mode == "propose") return await ProposeAsync(scope, principal, collection, req, plan, decision, gov, ct);
        var via = decision.Policy is null ? req.Reason
            : req.Reason is null ? $"Let through by the policy '{decision.Policy}'" : $"{req.Reason} (let through by the policy '{decision.Policy}')";
        if (stranded > 0) via = (via is null ? "" : via + "; ") + Stranded(stranded);
        var applied = Apply(scope, principal.Actor, collection, req.Operation, plan, via);
        return stranded > 0 ? applied with { Record = applied.Record with { PendingProposals = stranded } } : applied;
    }

    internal static string Stranded(int n) => $"{n} pending proposal{(n == 1 ? "" : "s")} depended on it";

    /// <summary>An agent's daily budget, and the brake on a sudden burst: a key far over its usual rate is paused at once.</summary>
    private async Task<WriteOutcome?> MeterAsync(WriteScope scope, Principal principal, ProjectGovernance gov, CancellationToken ct)
    {
        if (meter is null) return null;
        var key = await scope.Db.ApiKeys.SingleOrDefaultAsync(k => k.Id == principal.KeyId && k.ProjectId == scope.Project.Id, ct);
        if (key is null) return null;
        var (minute, today) = await meter.CountAsync(scope.Db, scope.Project.Id, key.Id, ct);
        if (gov.PauseAgentAbovePerMinute > 0 && minute > gov.PauseAgentAbovePerMinute)
        {
            key.PausedAt = Clock.Now();
            key.PausedReason = $"Paused automatically: more than {gov.PauseAgentAbovePerMinute} changes in a minute.";
            scope.Audit(new Actor("anchorbase", "Anchorbase", "system"), "key.paused", detail: $"{key.Name}: {key.PausedReason}");
            notifier?.Enqueue(scope.Project.Id, $"Agent '{key.Name}' was paused", $"{key.PausedReason} Nothing more it asks for will apply until someone resumes it under Access.", "keys");
            Infrastructure.Telemetry.Refused.Add(1, new KeyValuePair<string, object?>("reason", "paused"));
            return new WriteOutcome.Forbidden($"This key has been paused: {key.PausedReason}");
        }

        if (key.WritesPerDay is { } budget && today > budget)
        {
            Infrastructure.Telemetry.Refused.Add(1, new KeyValuePair<string, object?>("reason", "budget"));
            return new WriteOutcome.Forbidden($"This key has used its budget of {budget} changes today. It starts again tomorrow (UTC), or a person can raise it.");
        }
        return null;
    }

    private static async Task<WriteOutcome.Pending> ProposeAsync(WriteScope scope, Principal agent, CollectionDef table, ChangeRequest req, Plan plan,
        WriteDecision decision, ProjectGovernance gov, CancellationToken ct, int order = 0)
    {
        var basis = await Basis.CaptureAsync(scope, table, agent, req, plan, gov, ct);
        var proposal = new Proposal
        {
            Id = Ids.New("chg"),
            ProjectId = scope.Project.Id,
            Collection = req.Collection,
            RecordId = plan.RecordId,
            Operation = req.Operation,
            DataJson = req.Data?.ToJsonString(),
            // Pin the version the agent saw, so approving a stale proposal cannot overwrite newer work.
            BaseVersion = req.Operation == "create" ? null : req.BaseVersion ?? plan.Existing?.Version,
            Reason = req.Reason,
            ProposedBy = agent.KeyId,
            ProposedByName = agent.Name,
            Status = ProposalStatus.Pending,
            // A set is applied in the order it was asked for (a parent before its children), so its members' times differ.
            CreatedAt = Clock.Now().AddMilliseconds(order),
            RequiredApprovals = decision.RequiredApprovals,
            Policy = decision.Policy,
            ChangeSetId = req.ChangeSetId,
            BasisJson = basis is null ? null : Json.Write(basis),
            ExpiresAt = gov is { ProposalLifetimeHours: > 0 } ? Clock.Now().AddHours(gov.ProposalLifetimeHours) : null,
        };
        scope.Db.Proposals.Add(proposal);
        scope.PendingOn = null;
        scope.Audit(agent.Actor, "proposal.created", req.Collection, plan.RecordId,
            after: proposal.DataJson, detail: $"{proposal.Id}: {req.Operation}" + (req.Reason is null ? "" : $" ({req.Reason})")
                + (proposal.Policy is null ? "" : $"; held by the policy '{proposal.Policy}'") + (proposal.RequiredApprovals > 1 ? $"; needs {proposal.RequiredApprovals} approvals" : ""));
        return new WriteOutcome.Pending(ProposalDto.From(proposal));
    }

    /// <summary>
    /// The fields among <paramref name="fields"/> whose value now differs from what they were at <paramref name="baseVersion"/>,
    /// read from the audit log (a row's version is the number of changes recorded for it). Null when that version cannot be
    /// found, or the row is gone: then nobody can say the change still applies.
    /// </summary>
    internal static async Task<IReadOnlyList<string>?> ChangedSinceAsync(
        AnchorDb db, string projectId, CollectionDef table, string id, long baseVersion, IEnumerable<string> fields, CancellationToken ct)
    {
        var row = db.Records.Local.FirstOrDefault(r => r.Collection == table.Name && r.Id == id)
                  ?? await db.Records.AsNoTracking().SingleOrDefaultAsync(r => r.ProjectId == projectId && r.Collection == table.Name && r.Id == id, ct);
        if (row is null || row.Deleted || baseVersion < 1 || baseVersion > row.Version) return null;
        if (baseVersion == row.Version) return [];
        if (await DataAtAsync(db, projectId, table, id, baseVersion, ct) is not { } before) return null;
        var now = JsonNode.Parse(row.DataJson ?? "{}") as JsonObject ?? [];
        return fields.Where(f => !JsonNode.DeepEquals(before[f], now[f])).ToList();
    }

    /// <summary>A row's data at a version, from the audit log (the nth change recorded for it). Null when it is not there.</summary>
    internal static async Task<JsonObject?> DataAtAsync(AnchorDb db, string projectId, CollectionDef table, string id, long version, CancellationToken ct)
    {
        if (version < 1) return null;
        var names = table.AllNames().ToList();
        var then = await db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && names.Contains(e.Collection!) && e.RecordId == id && e.Action.StartsWith("record."))
            .OrderBy(e => e.Seq).Skip((int)version - 1).Select(e => e.AfterJson).FirstOrDefaultAsync(ct);
        return then is null ? null : JsonNode.Parse(then) as JsonObject;
    }

    internal static Task<CollectionDef?> FindCollectionAsync(AnchorDb db, string projectId, string name, CancellationToken ct) =>
        db.Collections.SingleOrDefaultAsync(c => c.ProjectId == projectId && c.Name == name, ct);

    // ---- Reads ----

    /// <summary>
    /// The newest live records (up to <paramref name="limit"/>), filtered by exact field values. On PostgreSQL the
    /// filter is a JSONB containment query (@>) answered from a GIN index and the newest rows come from the
    /// (project, seq) index, so the cost does not grow with the size of the table. SQLite (local development and
    /// tests) filters in memory.
    /// </summary>
    public async Task<IReadOnlyList<RecordDto>> ListAsync(
        string projectId, string collection, IReadOnlyDictionary<string, string> filters, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, 1000);
        var live = db.Records.AsNoTracking().Where(r => r.ProjectId == projectId && r.Collection == collection && !r.Deleted);

        if (db.Database.IsNpgsql())
        {
            if (filters.Count > 0)
            {
                var def = await FindCollectionAsync(db, projectId, collection, ct);
                var where = def is null ? null : FilterSql(Json.Read<List<FieldDef>>(def.FieldsJson), filters, firstArg: 2);
                if (where is null) return [];
                // Field comparisons written exactly as the field indexes are, so PostgreSQL can use them.
#pragma warning disable EF1002, EF1003 // Not injectable: field names come from the validated schema, and values are parameters.
                live = db.Records.FromSqlRaw(
                        "SELECT * FROM \"Records\" WHERE \"ProjectId\" = {0} AND \"Collection\" = {1} AND NOT \"Deleted\"" + where.Value.Sql,
                        [projectId, collection, .. where.Value.Args])
                    .AsNoTracking();
#pragma warning restore EF1002, EF1003
            }

            var newest = await live.OrderByDescending(r => r.Seq).Take(limit).ToListAsync(ct);
            newest.Reverse();
            return newest.Select(RecordDto.From).ToList();
        }

        var rows = await live.OrderBy(r => r.Seq).ToListAsync(ct);

        IEnumerable<RecordRow> matched = rows;
        foreach (var (field, value) in filters)
        {
            matched = matched.Where(r =>
            {
                var node = JsonNode.Parse(r.DataJson!)![field];
                if (node is null) return false;
                var text = node.GetValueKind() == System.Text.Json.JsonValueKind.String
                    ? node.GetValue<string>()
                    : node.ToJsonString();
                return string.Equals(text, value, StringComparison.Ordinal);
            });
        }

        return matched.TakeLast(limit).Select(RecordDto.From).ToList();
    }

    /// <summary>The SQL for one field's value: the same expression a field index is built on.</summary>
    public static string FieldExpression(string field) => $"(\"DataJson\" ->> '{field.Replace("'", "''")}')";

    /// <summary>
    /// Query-string filters as SQL conditions (and their parameters, numbered from <paramref name="firstArg"/>).
    /// Strings, whole numbers, booleans and dates compare as text, which field indexes answer; decimals and JSON use
    /// containment. Null when a filter names an unknown field or a value that cannot match its type.
    /// </summary>
    internal static (string Sql, List<object> Args)? FilterSql(IReadOnlyList<FieldDef> fields, IReadOnlyDictionary<string, string> filters, int firstArg)
    {
        var sql = new System.Text.StringBuilder();
        var args = new List<object>();
        var n = firstArg;
        foreach (var (name, value) in filters)
        {
            var field = fields.FirstOrDefault(f => f.Name == name);
            if (field is null) return null;
            switch (field.Type)
            {
                case "integer":
                    if (!long.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var l)) return null;
                    sql.Append(" AND ").Append(FieldExpression(name)).Append(" = {").Append(n++).Append('}');
                    args.Add(l.ToString(System.Globalization.CultureInfo.InvariantCulture));
                    break;
                case "boolean":
                    if (!bool.TryParse(value, out var b)) return null;
                    sql.Append(" AND ").Append(FieldExpression(name)).Append(" = {").Append(n++).Append('}');
                    args.Add(b ? "true" : "false");
                    break;
                case "number" or "json":
                    var doc = FilterDocument(fields, new Dictionary<string, string> { [name] = value });
                    if (doc is null) return null;
                    sql.Append(" AND \"DataJson\" @> CAST({").Append(n++).Append("} AS jsonb)");
                    args.Add(doc);
                    break;
                default:
                    sql.Append(" AND ").Append(FieldExpression(name)).Append(" = {").Append(n++).Append('}');
                    args.Add(value);
                    break;
            }
        }

        return (sql.ToString(), args);
    }

    /// <summary>
    /// Query-string filters as a JSON document for containment, typed by the collection's fields (so bedrooms=3
    /// matches the number 3). Null when a filter names an unknown field or a value that cannot match its type.
    /// </summary>
    internal static string? FilterDocument(IReadOnlyList<FieldDef> fields, IReadOnlyDictionary<string, string> filters)
    {
        var doc = new JsonObject();
        foreach (var (name, value) in filters)
        {
            var field = fields.FirstOrDefault(f => f.Name == name);
            if (field is null) return null;
            JsonNode? node = field.Type switch
            {
                "integer" when long.TryParse(value, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var l) => l,
                "number" when decimal.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) => d,
                "boolean" when bool.TryParse(value, out var b) => b,
                "integer" or "number" or "boolean" => null,
                "json" => Json.Parse(value),
                _ => value,
            };
            if (node is null) return null;
            doc[name] = node;
        }

        return doc.ToJsonString();
    }

    /// <summary>
    /// A record now, or as it stood at an earlier sequence number, rebuilt from the audit log.
    /// </summary>
    public async Task<RecordDto?> GetAsync(string projectId, string collection, string id, long? asOf, CancellationToken ct)
    {
        if (asOf is null)
        {
            var row = await db.Records.AsNoTracking().SingleOrDefaultAsync(
                r => r.ProjectId == projectId && r.Collection == collection && r.Id == id, ct);
            return row is null ? null : RecordDto.From(row);
        }

        var names = await NamesAsync(projectId, collection, ct);
        var changes = await db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && names.Contains(e.Collection!) && e.RecordId == id
                        && e.Seq <= asOf && e.Action.StartsWith("record."))
            .OrderBy(e => e.Seq)
            .ToListAsync(ct);
        if (changes.Count == 0) return null;

        var last = changes[^1];
        return new RecordDto(id, collection, changes.Count, last.Seq, last.Action == "record.deleted",
            Json.Parse(last.AfterJson), last.At, last.ActorName);
    }

    public async Task<IReadOnlyList<AuditDto>> HistoryAsync(string projectId, string collection, string id, CancellationToken ct)
    {
        var names = await NamesAsync(projectId, collection, ct);
        return (await db.AuditEntries.AsNoTracking()
                .Where(e => e.ProjectId == projectId && names.Contains(e.Collection!) && e.RecordId == id)
                .OrderBy(e => e.Seq)
                .ToListAsync(ct))
            .Select(AuditDto.From).ToList();
    }

    /// <summary>A table's name and every name it had before, so history follows it through renames.</summary>
    private async Task<List<string>> NamesAsync(string projectId, string collection, CancellationToken ct)
    {
        var def = await db.Collections.AsNoTracking().SingleOrDefaultAsync(c => c.ProjectId == projectId && c.Name == collection, ct);
        return def is null ? [collection] : [.. def.AllNames()];
    }
}
