using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>
/// What an agent asks to change about the tables: a new table, a field added, changed or dropped, an index. All fields
/// are optional; which ones matter depends on the operation.
/// </summary>
public sealed record SchemaProposalBody(
    string? Operation, string? Table, string? Name, string? Description, List<FieldDef>? Fields, FieldDef? Field,
    string? FieldName, FieldChange? Change, List<string>? IndexFields, bool? Unique, string? Reason);

/// <summary>
/// Agents proposing changes to the tables themselves. An agent never changes a table: it asks, and a project admin
/// decides. Approved, the change runs through the same code as a person's own (checks on existing rows, silver,
/// indexes, gold tables follow along) as the person who approved it, with the agent named in the log. Dropping a
/// whole table is not something an agent can ask for; people do that themselves.
/// </summary>
public sealed class SchemaProposals(AnchorDb db, ProjectWriter writer, AdminService admin, SchemaService schema)
{
    public const string Prefix = "schema.";

    public static readonly string[] Operations = ["create_table", "add_field", "change_field", "drop_field", "create_index"];

    /// <summary>
    /// Who may ask: a key or person whose grant for the table (or "*" for a new table) says schema: true. Owners can
    /// change tables directly, but may also ask, to have a second person look.
    /// </summary>
    public static bool MayPropose(Principal p, string? table) =>
        p.IsOwner || (table is null ? p.Grants.Any(g => g.Collection == "*" && g.Schema) : p.GrantFor(table)?.Schema == true);

    public async Task<ProposalDto> ProposeAsync(Principal who, string projectId, SchemaProposalBody body, CancellationToken ct)
    {
        var op = body.Operation?.Trim().ToLowerInvariant() ?? "";
        if (!Operations.Contains(op))
            throw new ApiError(422, "invalid", $"operation is one of {string.Join(", ", Operations)}. Dropping a table is left to people.");
        var table = op == "create_table" ? body.Name?.Trim() : body.Table?.Trim();
        if (string.IsNullOrEmpty(table)) throw new ApiError(422, "invalid", op == "create_table" ? "Name the new table." : "Name the table to change.");
        if (!MayPropose(who, op == "create_table" ? null : table))
            throw new ApiError(403, "forbidden", op == "create_table"
                ? "Asking for a new table needs a grant on \"*\" with schema: true."
                : $"Asking to change '{table}' needs a grant on it with schema: true.");

        // What would be applied, checked now so an agent hears at once about a change that could never apply.
        var data = new JsonObject();
        var field = "";
        var def = op == "create_table" ? null : await RecordService.FindCollectionAsync(db, projectId, table, ct)
                  ?? throw new ApiError(404, "not_found", $"No table '{table}'.");
        var names = def is null ? [] : Json.Read<List<FieldDef>>(def.FieldsJson).Select(f => f.Name).ToHashSet();
        switch (op)
        {
            case "create_table":
                AdminService.CheckDefinition(table, body.Fields ?? []);
                if (await RecordService.FindCollectionAsync(db, projectId, table, ct) is not null) throw new ApiError(409, "exists", $"There is already a table '{table}'.");
                data["description"] = body.Description;
                data["fields"] = SchemaProposalJson.ToNode(body.Fields ?? []);
                break;
            case "add_field":
                if (body.Field is null || string.IsNullOrWhiteSpace(body.Field.Name)) throw new ApiError(422, "invalid", "Give the field to add, with its name and type.");
                if (names.Contains(body.Field.Name)) throw new ApiError(409, "exists", $"'{table}' already has a field '{body.Field.Name}'.");
                field = body.Field.Name;
                data["field"] = SchemaProposalJson.ToNode(body.Field);
                break;
            case "change_field":
            case "drop_field":
                field = body.FieldName?.Trim() ?? "";
                if (!names.Contains(field)) throw new ApiError(404, "not_found", $"'{table}' has no field '{field}'.");
                if (op == "change_field")
                {
                    if (body.Change is null) throw new ApiError(422, "invalid", "Say what to change about the field.");
                    data["change"] = SchemaProposalJson.ToNode(body.Change);
                }
                break;
            case "create_index":
                var fields = body.IndexFields?.Select(f => f.Trim()).Where(f => f.Length > 0).ToList() ?? [];
                if (fields.Count is < 1 or > 4) throw new ApiError(422, "invalid", "An index covers one to four fields.");
                if (fields.FirstOrDefault(f => !names.Contains(f)) is { } unknown) throw new ApiError(404, "not_found", $"'{table}' has no field '{unknown}'.");
                field = string.Join(",", fields);
                data["fields"] = SchemaProposalJson.ToNode(fields);
                data["unique"] = body.Unique ?? false;
                break;
        }

        return await writer.WriteAsync(projectId, async scope =>
        {
            var gov = await scope.GovernanceAsync(ct);
            var proposal = new Proposal
            {
                Id = Ids.New("chg"),
                ProjectId = projectId,
                Collection = table,
                RecordId = field,
                Operation = Prefix + op,
                DataJson = data.ToJsonString(),
                Reason = string.IsNullOrWhiteSpace(body.Reason) ? null : body.Reason.Trim(),
                ProposedBy = who.KeyId,
                ProposedByName = who.Name,
                Status = ProposalStatus.Pending,
                CreatedAt = Clock.Now(),
                RequiredApprovals = 1,
                ExpiresAt = gov is { ProposalLifetimeHours: > 0 } ? Clock.Now().AddHours(gov.ProposalLifetimeHours) : null,
            };
            scope.Db.Proposals.Add(proposal);
            scope.Audit(who.Actor, "proposal.created", table, field, after: proposal.DataJson,
                detail: $"{proposal.Id}: {Describe(proposal)}" + (proposal.Reason is null ? "" : $" ({proposal.Reason})"));
            return ProposalDto.From(proposal);
        }, ct);
    }

    /// <summary>
    /// Approves a schema change: the usual checks (not one's own, people only, strong sign-in, not expired), then the
    /// change itself, then the proposal marked applied. If the change can no longer apply (the field went, rows break a
    /// new rule), the proposal is marked conflicted with the reason and nothing changes.
    /// </summary>
    public async Task<ProposalService.Decision> ApproveAsync(Principal approver, string projectId, string proposalId, string? note, CancellationToken ct)
    {
        if (!approver.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can approve a change to the tables.");
        var proposal = await writer.WriteAsync(projectId, async scope =>
        {
            var p = await ProposalService.LoadPendingAsync(scope, proposalId, ct);
            return await ProposalService.GateAsync(scope, approver, p, note, ct) is null ? null : p;
        }, ct);
        if (proposal is null) // Recorded as one approval of several.
            return new ProposalService.Decision(ProposalDto.From(await db.Proposals.AsNoTracking().SingleAsync(p => p.Id == proposalId, ct)), null);

        string? problem = null;
        try
        {
            await ApplyAsync(approver, projectId, proposal, ct);
        }
        catch (ApiError e) when (e.Status is 400 or 404 or 409 or 422)
        {
            problem = e.Message;
        }

        var decided = await writer.WriteAsync(projectId, async scope =>
        {
            var p = await ProposalService.LoadPendingAsync(scope, proposalId, ct);
            ProposalService.Decide(p, approver, problem is null ? note : problem);
            p.Status = problem is null ? ProposalStatus.Applied : ProposalStatus.Conflicted;
            scope.Audit(approver.Actor, problem is null ? "proposal.approved" : "proposal.conflicted", p.Collection, p.RecordId,
                detail: $"{p.Id}: {Describe(p)}, proposed by {p.ProposedByName}" + (problem is null ? (note is null ? "" : $": {note}") : $": {problem}"));
            return ProposalDto.From(p);
        }, ct);
        return new ProposalService.Decision(decided, null);
    }

    private async Task ApplyAsync(Principal approver, string projectId, Proposal p, CancellationToken ct)
    {
        var data = Json.Parse(p.DataJson) as JsonObject ?? [];
        switch (p.Operation[Prefix.Length..])
        {
            case "create_table":
                await admin.CreateCollectionAsync(approver, projectId, p.Collection, data["description"]?.GetValue<string>(),
                    data["fields"].Deserialize<List<FieldDef>>() ?? [], ct);
                break;
            case "add_field":
                await schema.AddFieldAsync(approver, projectId, p.Collection, data["field"].Deserialize<FieldDef>()!, ct);
                break;
            case "change_field":
                await schema.ChangeFieldAsync(approver, projectId, p.Collection, p.RecordId, data["change"].Deserialize<FieldChange>()!, ct);
                break;
            case "drop_field":
                await schema.DropFieldAsync(approver, projectId, p.Collection, p.RecordId, ct);
                break;
            case "create_index":
                await admin.CreateIndexAsync(approver, projectId, p.Collection, data["fields"].Deserialize<List<string>>(), ct, data["unique"]?.GetValue<bool>() ?? false);
                break;
            default:
                throw new ApiError(422, "invalid", $"Unknown schema change '{p.Operation}'.");
        }
    }

    /// <summary>The change in a few words, for the log and the approvals screen.</summary>
    public static string Describe(Proposal p) => p.Operation[Prefix.Length..] switch
    {
        "create_table" => $"create table {p.Collection}",
        "add_field" => $"add field {p.Collection}.{p.RecordId}",
        "change_field" => $"change field {p.Collection}.{p.RecordId}",
        "drop_field" => $"drop field {p.Collection}.{p.RecordId}",
        "create_index" => $"index {p.Collection} on {p.RecordId}",
        var other => other,
    };
}

internal static class SchemaProposalJson
{
    public static T? Deserialize<T>(this JsonNode? node) => node is null ? default : System.Text.Json.JsonSerializer.Deserialize<T>(node, Json.Web);

    public static JsonNode? ToNode<T>(T value) => System.Text.Json.JsonSerializer.SerializeToNode(value, Json.Web);
}
