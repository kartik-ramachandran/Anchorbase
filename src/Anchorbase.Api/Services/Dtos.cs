using System.Text.Json.Nodes;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;

namespace Anchorbase.Api.Services;

public sealed record RecordDto(
    string Id, string Collection, long Version, long Seq, bool Deleted, JsonNode? Data,
    DateTime UpdatedAt, string UpdatedBy)
{
    public static RecordDto From(RecordRow r) =>
        new(r.Id, r.Collection, r.Version, r.Seq, r.Deleted, Json.Parse(r.DataJson), r.UpdatedAt, r.UpdatedBy);
}

public sealed record ProposalDto(
    string Id, string Collection, string RecordId, string Operation, JsonNode? Data, long? BaseVersion,
    string? Reason, string ProposedBy, string ProposedByName, string Status, string? DecidedBy,
    string? DecisionNote, DateTime CreatedAt, DateTime? DecidedAt, long? ResultVersion)
{
    public static ProposalDto From(Proposal p) =>
        new(p.Id, p.Collection, p.RecordId, p.Operation, Json.Parse(p.DataJson), p.BaseVersion, p.Reason,
            p.ProposedBy, p.ProposedByName, p.Status, p.DecidedBy, p.DecisionNote, p.CreatedAt, p.DecidedAt,
            p.ResultVersion);
}

public sealed record AuditDto(
    long Seq, DateTime At, string ActorId, string ActorName, string ActorKind, string Action,
    string? Collection, string? RecordId, JsonNode? Before, JsonNode? After, string? Detail,
    string PrevHash, string Hash)
{
    public static AuditDto From(AuditEntry e) =>
        new(e.Seq, e.At, e.ActorId, e.ActorName, e.ActorKind, e.Action, e.Collection, e.RecordId,
            Json.Parse(e.BeforeJson), Json.Parse(e.AfterJson), e.Detail, e.PrevHash, e.Hash);
}

/// <summary>A dropped table that can still be restored. <see cref="Id"/> names it for restoring or deleting it for good.</summary>
public sealed record DroppedTableDto(string Id, string Table, string? Description, int Fields, long Rows, string DroppedBy, DateTime DroppedAt, DateTime RestorableUntil)
{
    public static DroppedTableDto From(DroppedTable d)
    {
        var def = Json.Read<CollectionDef>(d.DefinitionJson);
        return new(d.Name, d.Table, def.Description, Json.Read<List<FieldDef>>(def.FieldsJson).Count, d.Rows, d.DroppedBy, d.DroppedAt, d.PurgeAfter);
    }
}

public sealed record CollectionDto(string Name, string? Description, IReadOnlyList<FieldDef> Fields, string? Pack, IReadOnlyList<IndexDef> Indexes)
{
    public static CollectionDto From(CollectionDef c) =>
        new(c.Name, c.Description, Json.Read<List<FieldDef>>(c.FieldsJson), c.Pack,
            string.IsNullOrEmpty(c.IndexesJson) ? [] : Json.Read<List<IndexDef>>(c.IndexesJson));
}

/// <summary>An index on one or more fields of a table, so filters on them stay fast however big the table gets.</summary>
public sealed record IndexDef(string Name, IReadOnlyList<string> Fields, DateTime CreatedAt);

/// <summary>A create, update or delete of one record, by whoever is asking.</summary>
public sealed record ChangeRequest(
    string Collection, string Operation, string? RecordId, JsonObject? Data, long? BaseVersion, string? Reason);

/// <summary>Every way a write can end. Sync push reports these per change.</summary>
public abstract record WriteOutcome
{
    public sealed record Applied(RecordDto Record, bool Created) : WriteOutcome;
    public sealed record Pending(ProposalDto Proposal) : WriteOutcome;
    public sealed record Conflict(string Message, RecordDto? Current) : WriteOutcome;
    public sealed record Invalid(IReadOnlyList<string> Errors) : WriteOutcome;
    public sealed record Forbidden(string Message) : WriteOutcome;
    public sealed record NotFound(string Message) : WriteOutcome;

    public string Status => this switch
    {
        Applied => "applied",
        Pending => "pending_approval",
        Conflict => "conflict",
        Invalid => "invalid",
        Forbidden => "forbidden",
        _ => "not_found",
    };
}
