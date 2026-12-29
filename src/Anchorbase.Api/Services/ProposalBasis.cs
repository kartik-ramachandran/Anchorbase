using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>
/// A row the proposed one points at, at the version it had when the change was proposed. Stop: fields of it that end the
/// proposal if they change ("*" for any), named by <see cref="Policy"/>.
/// </summary>
public sealed record ParentPin(string Field, string Table, string Id, long Version, IReadOnlyList<string>? Stop = null, string? Policy = null);

/// <summary>
/// What a proposal rested on besides its own row: the rows it points at, and for a delete, the rows that would go or lose
/// their reference with it. A reference can stay valid while the facts behind the decision change, so approval compares
/// this with how things stand by then.
/// </summary>
public sealed record ProposalBasis(IReadOnlyList<ParentPin>? Parents = null, int FollowCount = 0, string? FollowHash = null, IReadOnlyList<string>? Follow = null);

/// <summary>One field of a row a proposal points at: its value when the change was proposed, and now.</summary>
public sealed record ParentFieldChange(string Name, JsonNode? Before, JsonNode? Now);

/// <summary>
/// A row a pending proposal points at that changed since. Stops: the fields a policy says end the proposal. Hidden: something
/// changed that the reader may not see.
/// </summary>
public sealed record ParentChange(string Field, string Table, string Id, IReadOnlyList<ParentFieldChange> Fields, bool Gone, bool Hidden,
    IReadOnlyList<string> Stops, string? Policy);

/// <summary>
/// What deleting the row would now delete or change with it. Grown: rows are in it that were not when it was proposed; then
/// approving needs <see cref="Token"/> sent back, which stands for exactly this set of rows.
/// </summary>
public sealed record CascadeDto(int Rows, int WhenProposed, IReadOnlyDictionary<string, int> Tables, bool Grown, string Token);

internal static class Basis
{
    /// <summary>Up to this many rows are remembered one by one; past it, only that the set is the same or not.</summary>
    private const int MaxRemembered = 1000;

    public static ProposalBasis? Of(Proposal p) => p.BasisJson is null ? null : Json.Read<ProposalBasis>(p.BasisJson);

    // ---------------------------------------------------------------- When a change is proposed

    public static async Task<ProposalBasis?> CaptureAsync(
        WriteScope scope, CollectionDef table, Principal who, ChangeRequest req, RecordService.Plan plan, ProjectGovernance gov, CancellationToken ct)
    {
        if (req.Operation == "delete")
        {
            var keys = FollowKeys(plan);
            return new ProposalBasis(FollowCount: keys.Count, FollowHash: Hash(keys), Follow: keys.Count <= MaxRemembered ? keys : null);
        }

        var existing = plan.Existing is { Deleted: false } live ? JsonNode.Parse(live.DataJson!) as JsonObject : null;
        var stops = Governance.StopFields(gov, who, req, existing, plan.FinalData);
        var pins = new List<ParentPin>();
        foreach (var f in scope.FieldsOf(table).Where(f => f.References is not null))
        {
            if (plan.FinalData?[f.Name] is not { } value) continue;
            var id = IdOf(value);
            if (f.References == table.Name && id == plan.RecordId) continue;
            // A parent made earlier in the same change set is not there yet: it is part of what is being approved.
            var version = await scope.Db.Records.AsNoTracking().Where(r => r.ProjectId == scope.Project.Id && r.Collection == f.References && r.Id == id && !r.Deleted)
                .Select(r => (long?)r.Version).FirstOrDefaultAsync(ct);
            if (version is not { } v) continue;
            var mine = stops.Where(s => s.Field == f.Name).ToList();
            pins.Add(new ParentPin(f.Name, f.References!, id, v, mine.Count == 0 ? null : mine.Select(s => s.Parent).Distinct().ToList(),
                mine.Count == 0 ? null : string.Join(", ", mine.Select(s => s.Policy).Distinct())));
        }

        return pins.Count == 0 ? null : new ProposalBasis(pins);
    }

    private static string IdOf(JsonNode value) =>
        value.GetValueKind() == System.Text.Json.JsonValueKind.String ? value.GetValue<string>() : value.ToJsonString();

    // ---------------------------------------------------------------- Rows a delete takes with it

    private static IEnumerable<(string Table, string Operation, string Id)> Following(RecordService.Plan plan) =>
        (plan.Follow ?? []).SelectMany(f => Following(f.Plan).Prepend((f.Table.Name, f.Operation, f.Plan.RecordId)));

    private static List<string> FollowKeys(RecordService.Plan plan) =>
        Following(plan).Select(f => $"{f.Operation} {f.Table}/{f.Id}").Distinct().Order(StringComparer.Ordinal).ToList();

    private static string Hash(IEnumerable<string> keys) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', keys))))[..24];

    /// <summary>The rows a delete takes with it, counted by table.</summary>
    public static Dictionary<string, int> CascadeTables(RecordService.Plan plan) =>
        Following(plan).Distinct().GroupBy(f => f.Table).ToDictionary(g => g.Key, g => g.Count());

    public static CascadeDto Cascade(ProposalBasis basis, RecordService.Plan plan)
    {
        var keys = FollowKeys(plan);
        var token = Hash(keys);
        // Fewer rows than were looked at is fine; any row that was not among them is not.
        var grown = token != basis.FollowHash && (basis.Follow is null || keys.Except(basis.Follow, StringComparer.Ordinal).Any());
        return new CascadeDto(keys.Count, basis.FollowCount, CascadeTables(plan), grown, token);
    }

    // ---------------------------------------------------------------- Rows a proposal points at, then and now

    /// <summary>The parents that changed since, with every field that differs. A change that was put back does not count.</summary>
    public static async Task<List<ParentChange>> ParentChangesAsync(AnchorDb db, string projectId, ProposalBasis basis, CancellationToken ct)
    {
        var changes = new List<ParentChange>();
        foreach (var pin in basis.Parents ?? [])
        {
            var row = await db.Records.AsNoTracking().Where(r => r.ProjectId == projectId && r.Collection == pin.Table && r.Id == pin.Id)
                .Select(r => new { r.Version, r.Deleted, r.DataJson }).FirstOrDefaultAsync(ct);
            if (row is null || row.Deleted)
            {
                changes.Add(new ParentChange(pin.Field, pin.Table, pin.Id, [], Gone: true, Hidden: false, [], null));
                continue;
            }

            if (row.Version == pin.Version) continue;
            var table = await RecordService.FindCollectionAsync(db, projectId, pin.Table, ct);
            var then = table is null ? null : await RecordService.DataAtAsync(db, projectId, table, pin.Id, pin.Version, ct);
            if (then is null)
            {
                // Its data then is gone from the log (erased): nobody can say what changed, so a policy's stop holds.
                changes.Add(new ParentChange(pin.Field, pin.Table, pin.Id, [], false, Hidden: true, pin.Stop ?? [], pin.Policy));
                continue;
            }

            var now = JsonNode.Parse(row.DataJson ?? "{}") as JsonObject ?? [];
            var fields = then.Select(kv => kv.Key).Union(now.Select(kv => kv.Key)).Where(k => !JsonNode.DeepEquals(then[k], now[k]))
                .Select(k => new ParentFieldChange(k, then[k]?.DeepClone(), now[k]?.DeepClone())).ToList();
            if (fields.Count == 0) continue;
            var stops = pin.Stop is null ? [] : fields.Select(f => f.Name).Where(f => pin.Stop.Contains("*") || pin.Stop.Contains(f)).ToList();
            changes.Add(new ParentChange(pin.Field, pin.Table, pin.Id, fields, false, false, stops, stops.Count == 0 ? null : pin.Policy));
        }

        return changes;
    }

    /// <summary>The changes as one reader may see them: only fields their grants show, masked where they are masked.</summary>
    public static async Task<IReadOnlyList<ParentChange>?> VisibleAsync(AnchorDb db, string projectId, Principal viewer, List<ParentChange> changes, CancellationToken ct)
    {
        if (viewer.IsOwner) return changes.Count == 0 ? null : changes;
        var list = new List<ParentChange>();
        foreach (var c in changes)
        {
            var readable = viewer.Kind != PrincipalKind.AppUser && viewer.CanRead(c.Table);
            if (readable && FieldAccess.RowFilter(viewer, c.Table) is not null)
            {
                var row = await db.Records.AsNoTracking().Where(r => r.ProjectId == projectId && r.Collection == c.Table && r.Id == c.Id).Select(r => r.DataJson).FirstOrDefaultAsync(ct);
                var table = await RecordService.FindCollectionAsync(db, projectId, c.Table, ct);
                readable = table is not null && FieldAccess.RowAllowed(viewer, c.Table, c.Id, Json.Parse(row), Json.Read<List<FieldDef>>(table.FieldsJson));
            }

            var shown = !readable ? [] : c.Fields.Where(f => FieldAccess.SightOf(viewer, c.Table, f.Name) is not FieldAccess.Sight.Hidden)
                .Select(f => FieldAccess.SightOf(viewer, c.Table, f.Name) is FieldAccess.Sight.Masked
                    ? new ParentFieldChange(f.Name, FieldAccess.MaskValue, FieldAccess.MaskValue) : f).ToList();
            var hidden = c.Hidden || shown.Count < c.Fields.Count;
            // An approver must know something moved even when they may not see what; the agent that asked need not.
            if (shown.Count == 0 && !c.Gone && !viewer.CanApprove) continue;
            var names = shown.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            list.Add(c with { Fields = shown, Hidden = hidden, Stops = viewer.CanApprove ? c.Stops : c.Stops.Where(names.Contains).ToList() });
        }

        return list.Count == 0 ? null : list;
    }

    /// <summary>In a few words, for the log and for messages: customer 'c1' changed (status, credit_limit).</summary>
    public static string Describe(IEnumerable<ParentChange> changes) =>
        string.Join("; ", changes.Select(c => $"{c.Field} {c.Table} '{c.Id}' changed ({(c.Fields.Count == 0 ? "unknown fields" : string.Join(", ", c.Fields.Select(f => f.Name)))})"));

    // ---------------------------------------------------------------- Pending proposals that depend on a row

    /// <summary>
    /// The pending proposals that would no longer apply if this row (and what goes with it) were deleted: changes to it, and
    /// changes to rows that point at it. The project's pending ones are read once per write, not once per deleted row.
    /// </summary>
    public static async Task<IReadOnlyList<string>> DependentsAsync(WriteScope scope, string table, RecordService.Plan plan, string? except, CancellationToken ct)
    {
        if (scope.PendingOn is not { } index)
        {
            index = new Dictionary<(string, string), HashSet<string>>();
            void Add(string t, string id, string proposal)
            {
                if (!index.TryGetValue((t, id), out var set)) index[(t, id)] = set = new HashSet<string>(StringComparer.Ordinal);
                set.Add(proposal);
            }

            var pending = await scope.Db.Proposals.AsNoTracking().Where(p => p.ProjectId == scope.Project.Id && p.Status == ProposalStatus.Pending)
                .Select(p => new { p.Id, p.Collection, p.RecordId, p.Operation, p.BasisJson }).ToListAsync(ct);
            foreach (var p in pending)
            {
                if (p.Operation is "update" or "delete") Add(p.Collection, p.RecordId, p.Id);
                foreach (var pin in p.BasisJson is null ? [] : Json.Read<ProposalBasis>(p.BasisJson).Parents ?? []) Add(pin.Table, pin.Id, p.Id);
            }

            scope.PendingOn = index;
        }

        if (index.Count == 0) return [];
        return Following(plan).Where(f => f.Operation == "delete").Select(f => (f.Table, f.Id)).Prepend((table, plan.RecordId)).Distinct()
            .SelectMany(k => index.TryGetValue(k, out var set) ? set : []).Where(id => id != except).Distinct().ToList();
    }
}
