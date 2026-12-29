using System.Text.Json.Nodes;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;

namespace Anchorbase.Api.Services;

public sealed record RecordDto(
    string Id, string Collection, long Version, long Seq, bool Deleted, JsonNode? Data,
    DateTime UpdatedAt, string UpdatedBy)
{
    /// <summary>On a row just deleted, for people who approve: how many pending proposals depended on it and can no longer apply.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? PendingProposals { get; init; }

    public static RecordDto From(RecordRow r) =>
        new(r.Id, r.Collection, r.Version, r.Seq, r.Deleted, Json.Parse(r.DataJson), r.UpdatedAt, r.UpdatedBy);
}

public sealed record ProposalDto(
    string Id, string Collection, string RecordId, string Operation, JsonNode? Data, long? BaseVersion,
    string? Reason, string ProposedBy, string ProposedByName, string Status, string? DecidedBy,
    string? DecisionNote, DateTime CreatedAt, DateTime? DecidedAt, long? ResultVersion)
{
    /// <summary>
    /// For a pending change to a row that has moved on since: the fields it touches that someone else changed meanwhile.
    /// Empty means it still applies cleanly on top of the newer row; null means the row has not moved on (or it is a create).
    /// </summary>
    public IReadOnlyList<string>? ChangedSince { get; init; }

    /// <summary>For a pending change: rows it points at that changed since it was proposed, with the values then and now.</summary>
    public IReadOnlyList<ParentChange>? ParentChanges { get; init; }

    /// <summary>For a pending delete: what would go with the row now. When it has grown, approving needs its token.</summary>
    public CascadeDto? Cascade { get; init; }

    /// <summary>For a pending delete, to people who approve: how many other pending proposals depend on the row.</summary>
    public int? PendingProposals { get; init; }

    /// <summary>How many different people must approve, and who has so far.</summary>
    public int RequiredApprovals { get; init; } = 1;

    public JsonNode? Approvals { get; init; }

    /// <summary>The policy that held it, the set it belongs to, and when it expires if nobody decides.</summary>
    public string? Policy { get; init; }

    public string? ChangeSetId { get; init; }
    public DateTime? ExpiresAt { get; init; }

    /// <summary>Notes from the agent and from people, oldest first.</summary>
    public IReadOnlyList<CommentDto>? Comments { get; init; }

    public static ProposalDto From(Proposal p) =>
        new(p.Id, p.Collection, p.RecordId, p.Operation, Json.Parse(p.DataJson), p.BaseVersion, p.Reason,
            p.ProposedBy, p.ProposedByName, p.Status, p.DecidedBy, p.DecisionNote, p.CreatedAt, p.DecidedAt,
            p.ResultVersion)
        {
            RequiredApprovals = p.RequiredApprovals, Approvals = Json.Parse(p.ApprovalsJson), Policy = p.Policy,
            ChangeSetId = p.ChangeSetId, ExpiresAt = p.ExpiresAt,
        };
}

public sealed record CommentDto(string Id, string ByName, string ByKind, string Text, DateTime At)
{
    public static CommentDto From(ProposalComment c) => new(c.Id, c.ByName, c.ByKind, c.Text, c.At);
}

public sealed record AuditDto(
    long Seq, DateTime At, string ActorId, string ActorName, string ActorKind, string Action,
    string? Collection, string? RecordId, JsonNode? Before, JsonNode? After, string? Detail,
    string PrevHash, string Hash)
{
    /// <summary>Set when the entry's data was erased on request; Before and After are then null.</summary>
    public DateTime? ErasedAt { get; init; }

    public static AuditDto From(AuditEntry e) =>
        new(e.Seq, e.At, e.ActorId, e.ActorName, e.ActorKind, e.Action, e.Collection, e.RecordId,
            Json.Parse(e.BeforeJson), Json.Parse(e.AfterJson), e.Detail, e.PrevHash, e.Hash) { ErasedAt = e.ErasedAt };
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
/// <summary>An index. A unique one is also a constraint: no two live rows may share its fields' values.</summary>
public sealed record IndexDef(string Name, IReadOnlyList<string> Fields, DateTime CreatedAt,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool Unique = false);

/// <summary>A create, update or delete of one record, by whoever is asking.</summary>
public sealed record ChangeRequest(
    string Collection, string Operation, string? RecordId, JsonObject? Data, long? BaseVersion, string? Reason,
    bool DryRun = false, string? ChangeSetId = null);

/// <summary>Every way a write can end. Sync push reports these per change.</summary>
public abstract record WriteOutcome
{
    public sealed record Applied(RecordDto Record, bool Created) : WriteOutcome;
    public sealed record Pending(ProposalDto Proposal) : WriteOutcome;
    public sealed record Conflict(string Message, RecordDto? Current) : WriteOutcome;
    public sealed record Invalid(IReadOnlyList<string> Errors) : WriteOutcome;
    public sealed record Forbidden(string Message) : WriteOutcome;
    public sealed record NotFound(string Message) : WriteOutcome;

    /// <summary>A dry run: what would happen (applied, pending_approval or denied), under which policy, and the row before and after. Nothing is saved.</summary>
    public sealed record Preview(string WouldBe, string? Policy, int RequiredApprovals, string? Message, RecordDto? Current, JsonNode? After) : WriteOutcome
    {
        /// <summary>For a delete: the rows that would go or change with it, by table, and the pending proposals it would strand.</summary>
        public IReadOnlyDictionary<string, int>? Cascade { get; init; }

        public int? PendingProposals { get; init; }
    }

    public string Status => this switch
    {
        Applied => "applied",
        Pending => "pending_approval",
        Conflict => "conflict",
        Invalid => "invalid",
        Forbidden => "forbidden",
        Preview => "dry_run",
        _ => "not_found",
    };
}
