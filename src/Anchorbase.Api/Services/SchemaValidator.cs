using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Domain;

namespace Anchorbase.Api.Services;

public static partial class SchemaValidator
{
    /// <summary>Each field list's lookup, built once rather than for every row checked against it.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IReadOnlyList<FieldDef>, Dictionary<string, FieldDef>> ByName = new();

    public static readonly string[] Types = ["string", "number", "integer", "boolean", "date", "datetime", "json", "vector"];

    /// <summary>pgvector's limit for a vector column.</summary>
    public const int MaxDimensions = 16000;

    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}$")]
    private static partial Regex NamePattern();

    public static bool IsValidName(string name) => NamePattern().IsMatch(name);

    /// <summary>
    /// A table name: "orders", or "sales.orders" to put it in the sales schema. Schemas group tables inside one
    /// project; "public" is the default and is never written out.
    /// </summary>
    public static bool IsCollectionName(string name)
    {
        var dot = name.IndexOf('.');
        if (dot < 0) return IsValidName(name);
        var schema = name[..dot];
        return schema != "public" && IsValidName(schema) && IsValidName(name[(dot + 1)..]);
    }

    /// <summary>The schema a table belongs to: the part before the dot, or "public".</summary>
    public static string SchemaOf(string collection) => collection.IndexOf('.') is > 0 and var dot ? collection[..dot] : "public";

    public static List<string> ValidateDefinition(IReadOnlyList<FieldDef> fields)
    {
        var errors = new List<string>();
        if (fields.Count == 0) errors.Add("A collection needs at least one field.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (!IsValidName(f.Name)) errors.Add($"Field name '{f.Name}' must be lower snake_case.");
            if (!seen.Add(f.Name)) errors.Add($"Field '{f.Name}' is defined twice.");
            if (!Types.Contains(f.Type)) errors.Add($"Field '{f.Name}' has unknown type '{f.Type}'. Use one of: {string.Join(", ", Types)}.");
            if (f.Values is { Length: > 0 } && f.Type != "string") errors.Add($"Field '{f.Name}': allowed values only apply to string fields.");
            if (f.References is not null)
            {
                if (!IsCollectionName(f.References)) errors.Add($"Field '{f.Name}' references '{f.References}', which is not a table name.");
                if (f.Type is not ("string" or "integer")) errors.Add($"Field '{f.Name}': a reference holds a row id, so it is a string or integer field.");
            }

            if (f.Type == "vector" && f.Dimensions is not (>= 1 and <= MaxDimensions))
                errors.Add($"Field '{f.Name}': a vector needs dimensions, from 1 to {MaxDimensions}, e.g. 1536.");
            if (f.Type != "vector" && f.Dimensions is not null) errors.Add($"Field '{f.Name}': only vector fields have dimensions.");
            if (f.EmbedFrom is { Length: > 0 })
            {
                if (f.Type != "vector") errors.Add($"Field '{f.Name}': only a vector field can be embedded from other fields.");
                foreach (var source in f.EmbedFrom)
                {
                    var from = fields.FirstOrDefault(x => x.Name == source);
                    if (from is null) errors.Add($"Field '{f.Name}' is embedded from '{source}', which is not a field of this table.");
                    else if (from.Type != "string") errors.Add($"Field '{f.Name}' is embedded from '{source}', which is not a string field.");
                }
            }

            errors.AddRange(Constraints.DefinitionProblems(f));
        }

        return errors;
    }

    /// <summary>Checks a record's data against its collection's fields. Unknown fields are refused.</summary>
    public static List<string> Validate(IReadOnlyList<FieldDef> fields, JsonObject data)
    {
        var errors = new List<string>();
        var byName = ByName.GetValue(fields, f => f.ToDictionary(x => x.Name, StringComparer.Ordinal));

        foreach (var (key, _) in data)
        {
            if (!byName.ContainsKey(key)) errors.Add($"Unknown field '{key}'.");
        }

        foreach (var f in fields)
        {
            data.TryGetPropertyValue(f.Name, out var node);
            if (node is null)
            {
                if (f.Required) errors.Add($"Field '{f.Name}' is required.");
                continue;
            }

            if (!Matches(f, node)) errors.Add($"Field '{f.Name}' must be {Describe(f)}.");
            else if (Constraints.ValueProblem(f, node) is { } problem) errors.Add(problem);
        }

        return errors;
    }

    private static bool Matches(FieldDef f, JsonNode node)
    {
        var kind = node.GetValueKind();
        switch (f.Type)
        {
            case "json":
                return true;
            case "boolean":
                return kind is JsonValueKind.True or JsonValueKind.False;
            case "number":
                return kind == JsonValueKind.Number;
            case "integer":
                return kind == JsonValueKind.Number && node.AsValue().TryGetValue<long>(out _);
            case "string":
                if (kind != JsonValueKind.String) return false;
                return f.Values is not { Length: > 0 } || f.Values.Contains(node.GetValue<string>(), StringComparer.Ordinal);
            case "date":
                return kind == JsonValueKind.String
                    && DateOnly.TryParseExact(node.GetValue<string>(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
            case "datetime":
                return kind == JsonValueKind.String
                    && DateTimeOffset.TryParse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out _);
            case "vector":
                return node is JsonArray a && a.Count == f.Dimensions
                    && a.All(x => x is not null && x.GetValueKind() == JsonValueKind.Number
                                  && double.TryParse(x.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d));
            default:
                return false;
        }
    }

    private static string Describe(FieldDef f) => f.Type switch
    {
        "string" when f.Values is { Length: > 0 } => $"one of: {string.Join(", ", f.Values)}",
        "date" => "a date (yyyy-MM-dd)",
        "datetime" => "an ISO 8601 date and time",
        "integer" => "a whole number",
        "vector" => $"a list of {f.Dimensions} numbers",
        _ => $"a {f.Type}",
    };
}
