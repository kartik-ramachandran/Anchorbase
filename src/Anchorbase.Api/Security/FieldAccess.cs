using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using Anchorbase.Api.Endpoints;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Anchorbase.Api.Security;

/// <summary>
/// Limits within a table, from a key's grant: which fields it may see and change (Fields), which it sees only masked
/// (Masked), and which rows at all (Rows, a filter in the REST syntax, e.g. "region=eq.nz&amp;status=neq.closed").
/// Owners and project admins are never limited. Applied wherever rows are read or written.
/// </summary>
public static class FieldAccess
{
    public const string MaskValue = "•••";

    private static readonly ConcurrentDictionary<string, Filter?> Parsed = new();

    private static Grant? Limits(Principal p, string collection) =>
        p.IsOwner || p.Kind is PrincipalKind.Admin ? null : p.GrantFor(collection) is { } g && (g.Fields is not null || g.Masked is not null || g.Rows is not null) ? g : null;

    public static bool Limited(Principal p, string collection) => Limits(p, collection) is not null;

    /// <summary>How this key sees a field: in full, masked, or not at all.</summary>
    public enum Sight { Full, Masked, Hidden }

    public static Sight SightOf(Principal p, string collection, string field)
    {
        if (Limits(p, collection) is not { } g) return Sight.Full;
        if (g.Masked?.Contains(field) == true) return Sight.Masked;
        return g.Fields is null || g.Fields.Contains(field) ? Sight.Full : Sight.Hidden;
    }

    /// <summary>
    /// A field this key may not filter or sort on, or null. Filtering on a hidden or masked field would tell the key its
    /// values (credit_limit=gt.5000 says which rows are over 5,000), so only fields it sees in full may be used.
    /// </summary>
    public static string? HiddenFieldUsed(Principal p, string collection, Filter? where, IEnumerable<Sort>? order)
    {
        if (!Limited(p, collection)) return null;
        foreach (var f in FieldsIn(where).Concat(order?.Select(s => s.Field) ?? []))
            if (!f.StartsWith('_') && f != "id" && SightOf(p, collection, f) is not Sight.Full) return f;
        return null;
    }

    private static IEnumerable<string> FieldsIn(Filter? f) => f switch
    {
        Filter.And a => a.Items.SelectMany(FieldsIn),
        Filter.Or o => o.Items.SelectMany(FieldsIn),
        Filter.Not n => FieldsIn(n.Inner),
        Filter.Compare c => [c.Field],
        Filter.In i => [i.Field],
        Filter.Is i => [i.Field],
        _ => [],
    };

    /// <summary>The row filter a grant holds the key to, or null for every row.</summary>
    public static Filter? RowFilter(Principal p, string collection)
    {
        if (Limits(p, collection)?.Rows is not { Length: > 0 } rows) return null;
        return Parsed.GetOrAdd(rows, r => RestQuery.Parse(new QueryCollection(QueryHelpers.ParseQuery(r)), 1).Where);
    }

    /// <summary>Checks a grant's row filter can be read, when the grant is saved.</summary>
    public static void Validate(Grant g)
    {
        if (g.Rows is { Length: > 0 } rows)
        {
            var query = new QueryCollection(QueryHelpers.ParseQuery(rows));
            if (RestQuery.StrictProblem(query) is { } problem)
                throw new ApiError(422, "invalid", $"The row filter on '{g.Collection}' is not valid: {problem}.");
            try { RestQuery.Parse(query, 1); }
            catch (ApiError e) { throw new ApiError(422, "invalid", $"The row filter on '{g.Collection}' is not valid: {e.Message}"); }
        }
    }

    /// <summary>A row as this key may see it: only its fields, with masked ones hidden. Null data stays null.</summary>
    public static JsonNode? Shape(Principal p, string collection, JsonNode? data)
    {
        if (Limits(p, collection) is not { } g || data is not JsonObject o) return data;
        var shaped = new JsonObject();
        foreach (var (k, v) in o)
        {
            if (g.Fields is not null && !g.Fields.Contains(k) && !(g.Masked?.Contains(k) ?? false)) continue;
            shaped[k] = g.Masked?.Contains(k) == true && v is not null ? MaskValue : v?.DeepClone();
        }

        return shaped;
    }

    public static RecordDto Shape(Principal p, RecordDto r) => Limited(p, r.Collection) ? r with { Data = Shape(p, r.Collection, r.Data) } : r;

    public static AuditDto Shape(Principal p, AuditDto e) =>
        e.Collection is { } c && Limited(p, c) ? e with { Before = Shape(p, c, e.Before), After = Shape(p, c, e.After) } : e;

    /// <summary>Whether a row (by its data) is one this key may see.</summary>
    public static bool RowAllowed(Principal p, string collection, string id, JsonNode? data, IReadOnlyList<FieldDef> fields)
    {
        if (RowFilter(p, collection) is not { } filter) return true;
        return data is JsonObject o && QueryService.Test(filter, id, o, fields);
    }

    /// <summary>Why this key may not make this change, or null when it may: fields outside its grant, or rows outside its filter.</summary>
    public static string? WriteProblem(Principal p, ChangeRequest req, string id, JsonObject? existing, JsonObject? final, IReadOnlyList<FieldDef> fields)
    {
        if (Limits(p, req.Collection) is not { } g) return null;
        if (g.Fields is not null && req.Data is not null)
        {
            var outside = req.Data.Select(kv => kv.Key).Where(k => !g.Fields.Contains(k)).ToList();
            if (outside.Count > 0) return $"This key may not change {string.Join(", ", outside)} in '{req.Collection}'.";
        }

        if (g.Masked is not null && req.Data is not null && req.Data.Any(kv => g.Masked.Contains(kv.Key)))
            return $"This key sees {string.Join(", ", req.Data.Select(kv => kv.Key).Where(g.Masked.Contains))} only masked, so it may not change them.";
        if (RowFilter(p, req.Collection) is { } filter)
        {
            if (existing is not null && !QueryService.Test(filter, id, existing, fields)) return $"No record '{id}' in '{req.Collection}'.";
            if (final is not null && !QueryService.Test(filter, id, final, fields)) return $"This key may only write rows in '{req.Collection}' that match its filter ({g.Rows}).";
        }

        return null;
    }
}
