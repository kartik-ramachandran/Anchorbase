using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>
/// Table constraints, as a database has them: unique fields and unique indexes, defaults, checks (ranges, lengths,
/// patterns), and what deleting a row does to rows that reference it (restrict, cascade, set null). They hold for every
/// way in (REST, GraphQL, MCP, sync, imports, approvals), because they are checked where every change is planned, under
/// the project's write lock, so two writers cannot both slip a duplicate in.
/// </summary>
public static class Constraints
{
    public static readonly string[] OnDeleteRules = ["restrict", "cascade", "set_null"];

    /// <summary>The most rows one delete may cascade to; more is refused, rather than a delete that runs for minutes.</summary>
    public const int MaxCascade = 10_000;

    private static readonly ConcurrentDictionary<string, Regex> Patterns = new();

    public static Regex PatternOf(string pattern) =>
        Patterns.GetOrAdd(pattern, p => new Regex(p, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)));

    // ---------------------------------------------------------------- Definitions

    /// <summary>Problems with a field's constraints, for <see cref="SchemaValidator.ValidateDefinition"/>.</summary>
    public static IEnumerable<string> DefinitionProblems(FieldDef f)
    {
        var numeric = f.Type is "number" or "integer";
        if (f.Unique && f.Type is "json" or "vector") yield return $"Field '{f.Name}': json and vector fields cannot be unique.";
        if ((f.Min is not null || f.Max is not null) && !numeric) yield return $"Field '{f.Name}': min and max apply to number and integer fields.";
        if (f.Min is { } lo && f.Max is { } hi && lo > hi) yield return $"Field '{f.Name}': min is above max.";
        if ((f.MinLength is not null || f.MaxLength is not null || f.Pattern is not null) && f.Type != "string")
            yield return $"Field '{f.Name}': minLength, maxLength and pattern apply to string fields.";
        if (f.MinLength is < 0 || f.MaxLength is < 1 || f.MinLength > f.MaxLength) yield return $"Field '{f.Name}': the lengths do not make sense.";
        if (f.Pattern is { } p && !Compiles(p)) yield return $"Field '{f.Name}': the pattern is not a valid regular expression.";
        if (f.OnDelete is { } rule)
        {
            if (f.References is null) yield return $"Field '{f.Name}': onDelete is for reference fields.";
            if (!OnDeleteRules.Contains(rule)) yield return $"Field '{f.Name}': onDelete is restrict, cascade or set_null.";
            if (rule == "set_null" && f.Required) yield return $"Field '{f.Name}': a required field cannot be set to null when its row goes.";
        }

        if (f.Default is { } d)
        {
            var special = d.GetValueKind() == JsonValueKind.String && d.GetValue<string>() is "now" or "uuid";
            if (special && d.GetValue<string>() == "now" && f.Type is not ("datetime" or "date" or "string"))
                yield return $"Field '{f.Name}': the default \"now\" is for date, datetime and string fields.";
            else if (special && d.GetValue<string>() == "uuid" && f.Type != "string")
                yield return $"Field '{f.Name}': the default \"uuid\" is for string fields.";
            else if (!special && SchemaValidator.Validate([f with { Default = null, Required = false, Unique = false }], new JsonObject { [f.Name] = d.DeepClone() }) is { Count: > 0 } bad)
                yield return $"Field '{f.Name}': the default does not fit the field. {bad[0]}";
        }
    }

    private static bool Compiles(string pattern)
    {
        try { _ = PatternOf(pattern); return true; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>A value's problems with the field's checks (its type is already right).</summary>
    public static string? ValueProblem(FieldDef f, JsonNode value)
    {
        if (f.Type is "number" or "integer" && (f.Min is not null || f.Max is not null) && value.GetValueKind() == JsonValueKind.Number)
        {
            var n = value.GetValue<decimal>();
            if (f.Min is { } lo && n < lo) return $"Field '{f.Name}' must be at least {lo.ToString(CultureInfo.InvariantCulture)}.";
            if (f.Max is { } hi && n > hi) return $"Field '{f.Name}' must be at most {hi.ToString(CultureInfo.InvariantCulture)}.";
        }

        if (f.Type == "string" && value.GetValueKind() == JsonValueKind.String)
        {
            var s = value.GetValue<string>();
            if (f.MinLength is { } min && s.Length < min) return $"Field '{f.Name}' must be at least {min} characters.";
            if (f.MaxLength is { } max && s.Length > max) return $"Field '{f.Name}' must be at most {max} characters.";
            if (f.Pattern is { } p)
            {
                try
                {
                    if (!PatternOf(p).IsMatch(s)) return $"Field '{f.Name}' does not match the pattern {p}.";
                }
                catch (RegexMatchTimeoutException)
                {
                    return $"Field '{f.Name}' took too long to check against its pattern.";
                }
            }
        }

        return null;
    }

    // ---------------------------------------------------------------- Defaults

    /// <summary>The data with defaults filled in for fields it leaves out (on create). The same object when none apply.</summary>
    public static JsonObject WithDefaults(IReadOnlyList<FieldDef> fields, JsonObject data)
    {
        JsonObject? copy = null;
        foreach (var f in fields)
        {
            if (f.Default is not { } d || data.ContainsKey(f.Name)) continue;
            copy ??= (JsonObject)data.DeepClone();
            copy[f.Name] = d.GetValueKind() == JsonValueKind.String && d.GetValue<string>() is var s && s is "now" or "uuid"
                ? s == "uuid" ? Guid.NewGuid().ToString()
                    : f.Type == "date" ? Clock.Now().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : Clock.Format(Clock.Now())
                : d.DeepClone();
        }

        return copy ?? data;
    }

    // ---------------------------------------------------------------- Uniqueness

    /// <summary>Every set of fields that must be unique together: unique fields, and unique indexes.</summary>
    public static List<string[]> UniqueSets(CollectionDef def, IReadOnlyList<FieldDef> fields)
    {
        var sets = fields.Where(f => f.Unique).Select(f => new[] { f.Name }).ToList();
        if (!string.IsNullOrEmpty(def.IndexesJson))
            sets.AddRange(Json.Read<List<IndexDef>>(def.IndexesJson).Where(i => i.Unique).Select(i => i.Fields.ToArray()));
        return sets;
    }

    /// <summary>
    /// Why this row's data would break a unique constraint, or null. Rows already changed in this same write count as
    /// they are now, not as stored. A set with a missing value is not checked (like NULLs in SQL).
    /// </summary>
    public static async Task<string?> UniqueProblemAsync(WriteScope scope, CollectionDef def, IReadOnlyList<FieldDef> fields, string id,
        JsonObject? before, JsonObject final, CancellationToken ct)
    {
        foreach (var set in UniqueSets(def, fields))
        {
            var values = set.Select(f => final[f]).ToArray();
            if (values.Any(v => v is null)) continue;
            if (before is not null && set.All(f => JsonNode.DeepEquals(before[f], final[f]))) continue; // Unchanged: it was fine.

            var local = scope.Db.Records.Local.Where(r => r.Collection == def.Name && !r.Deleted && r.Id != id && r.DataJson is not null).ToList();
            var localIds = local.Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
            var clash = local.FirstOrDefault(r => JsonNode.Parse(r.DataJson!) is JsonObject o && set.All(f => JsonNode.DeepEquals(o[f], final[f])))?.Id;
            clash ??= (await MatchingIdsAsync(scope.Db, scope.Project.Id, def.Name, set.Zip(values!).ToArray(), 5 + localIds.Count, ct))
                .FirstOrDefault(x => x != id && !localIds.Contains(x));
            if (clash is not null)
                return set.Length == 1
                    ? $"'{set[0]}' must be unique in '{def.Name}', and '{clash}' already has {values[0]!.ToJsonString()}."
                    : $"({string.Join(", ", set)}) must be unique together in '{def.Name}', and '{clash}' already has those values.";
        }

        return null;
    }

    /// <summary>Ids of live rows whose fields equal the given values, in SQL on either database.</summary>
    public static async Task<List<string>> MatchingIdsAsync(AnchorDb db, string projectId, string collection, (string Field, JsonNode Value)[] where, int limit, CancellationToken ct)
    {
        var args = new List<object> { projectId, collection };
        var clauses = new List<string>();
        var pg = db.Database.IsNpgsql();
        foreach (var (field, value) in where)
        {
            if (pg)
            {
                clauses.Add($"\"DataJson\" -> {{{args.Count}}} = CAST({{{args.Count + 1}}} AS jsonb)");
                args.Add(field);
                args.Add(value.ToJsonString());
            }
            else
            {
                clauses.Add($"json_extract(\"DataJson\", {{{args.Count}}}) = {{{args.Count + 1}}}");
                args.Add($"$.\"{field}\"");
                args.Add(SqliteValue(value));
            }
        }

        var sql = $"SELECT \"Id\" AS \"Value\" FROM \"Records\" WHERE \"ProjectId\" = {{0}} AND \"Collection\" = {{1}} AND NOT \"Deleted\" AND {string.Join(" AND ", clauses)} LIMIT {limit}";
        return await db.Database.SqlQueryRaw<string>(sql, args.ToArray()).ToListAsync(ct);
    }

    /// <summary>A JSON scalar as SQLite's json_extract gives it back: text, a number, or 1 and 0 for booleans.</summary>
    private static object SqliteValue(JsonNode v) => v.GetValueKind() switch
    {
        JsonValueKind.String => v.GetValue<string>(),
        JsonValueKind.True => 1L,
        JsonValueKind.False => 0L,
        JsonValueKind.Number when v.AsValue().TryGetValue<long>(out var l) => l,
        JsonValueKind.Number => v.GetValue<double>(),
        _ => v.ToJsonString(),
    };

    /// <summary>One example of values held by more than one live row, or null: for turning uniqueness on.</summary>
    public static async Task<string?> DuplicateAsync(AnchorDb db, string projectId, string collection, string[] set, CancellationToken ct)
    {
        var pg = db.Database.IsNpgsql();
        var args = new List<object> { projectId, collection };
        var keys = new List<string>();
        foreach (var f in set)
        {
            keys.Add(pg ? $"\"DataJson\" -> {{{args.Count}}}" : $"json_extract(\"DataJson\", {{{args.Count}}})");
            args.Add(pg ? f : $"$.\"{f}\"");
        }

        var concat = pg ? string.Join(" || '|' || ", keys.Select(k => $"({k})::text")) : string.Join(" || '|' || ", keys.Select(k => $"CAST({k} AS TEXT)"));
        var notNull = string.Join(" AND ", keys.Select(k => $"{k} IS NOT NULL"));
        var sql = $"SELECT {concat} AS \"Value\" FROM \"Records\" WHERE \"ProjectId\" = {{0}} AND \"Collection\" = {{1}} AND NOT \"Deleted\" AND {notNull} " +
                  $"GROUP BY {string.Join(", ", keys)} HAVING count(*) > 1 LIMIT 1";
        return await db.Database.SqlQueryRaw<string>(sql, args.ToArray()).FirstOrDefaultAsync(ct);
    }

    // ---------------------------------------------------------------- Deleting a row others point at

    /// <summary>
    /// What deleting this row does to rows referencing it: each referencing field's rule. Returns the changes to make
    /// too (deletes for cascade, updates for set_null), or the reason it cannot be deleted (restrict).
    /// </summary>
    public static async Task<(List<(CollectionDef Table, ChangeRequest Req)> Follow, string? Refused)> OnDeleteAsync(
        WriteScope scope, CollectionDef table, string id, CancellationToken ct)
    {
        var follow = new List<(CollectionDef, ChangeRequest)>();
        var all = await scope.Db.Collections.Where(c => c.ProjectId == scope.Project.Id).ToListAsync(ct);
        foreach (var other in all)
        {
            foreach (var f in scope.FieldsOf(other).Where(f => f.References == table.Name && f.OnDelete is not null))
            {
                JsonNode key = f.Type == "integer" && long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : JsonValue.Create(id);
                var ids = (await MatchingIdsAsync(scope.Db, scope.Project.Id, other.Name, [(f.Name, key)], MaxCascade + 1, ct)).ToHashSet(StringComparer.Ordinal);
                // As things stand in this write: rows changed or added earlier count as they are now.
                foreach (var r in scope.Db.Records.Local.Where(r => r.Collection == other.Name))
                {
                    var points = !r.Deleted && r.DataJson is not null && JsonNode.Parse(r.DataJson) is JsonObject o && JsonNode.DeepEquals(o[f.Name], key);
                    if (points) ids.Add(r.Id); else ids.Remove(r.Id);
                }

                if (other.Name == table.Name) ids.Remove(id); // A row pointing at itself goes with itself.
                if (ids.Count == 0) continue;
                if (ids.Count > MaxCascade) return ([], $"More than {MaxCascade:N0} rows in '{other.Name}' point at it; delete them in batches first.");
                switch (f.OnDelete)
                {
                    case "restrict":
                        return ([], $"{ids.Count:N0} row{(ids.Count == 1 ? "" : "s")} in '{other.Name}' still point{(ids.Count == 1 ? "s" : "")} at it through '{f.Name}' (for example '{ids.First()}'). Delete or change {(ids.Count == 1 ? "it" : "them")} first.");
                    case "cascade":
                        follow.AddRange(ids.Select(x => (other, new ChangeRequest(other.Name, "delete", x, null, null, $"cascade: {table.Name} '{id}' deleted"))));
                        break;
                    case "set_null":
                        follow.AddRange(ids.Select(x => (other, new ChangeRequest(other.Name, "update", x, new JsonObject { [f.Name] = null }, null, $"set null: {table.Name} '{id}' deleted"))));
                        break;
                }
            }
        }

        return (follow, null);
    }
}
