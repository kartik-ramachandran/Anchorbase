using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Api.Import;

/// <summary>A table as read from a source (SQL script, CSV or a live database), before it is mapped.</summary>
public sealed class SourceTable(string name)
{
    public string Name { get; } = name;
    public List<SourceColumn> Columns { get; } = [];
    public List<string> PrimaryKey { get; } = [];
    public List<object?[]> Rows { get; } = [];
    public long? TotalRows { get; set; }
    public List<string> Warnings { get; } = [];

    public SourceColumn? Column(string name) =>
        Columns.FirstOrDefault(c => string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase));
}

public sealed class SourceColumn(string name, string type, bool nullable)
{
    public string Name { get; } = name;

    /// <summary>The type as the source wrote it, e.g. "varchar(255)" or "timestamp with time zone". Empty when unknown.</summary>
    public string Type { get; set; } = type;

    public bool Nullable { get; set; } = nullable;

    /// <summary>Allowed values, from an enum type or a CHECK (col IN (...)) constraint.</summary>
    public List<string>? Values { get; set; }

    /// <summary>The table this column's foreign key points at (single-column keys only).</summary>
    public string? References { get; set; }
}

/// <summary>Maps source types to Anchorbase types and converts values.</summary>
public static class TypeMap
{
    public static string FromSql(string sourceType)
    {
        var t = sourceType.Trim().ToLowerInvariant();
        if (t.Length == 0) return "";
        if (t.EndsWith("[]", StringComparison.Ordinal) || t.StartsWith("array", StringComparison.Ordinal)) return "json";
        var paren = t.IndexOf('(');
        var bare = (paren >= 0 ? t[..paren] : t).Trim();
        var args = paren >= 0 ? t[(paren + 1)..].TrimEnd(')') : "";

        if (bare is "bool" or "boolean" or "bit" && (bare != "bit" || args is "" or "1")) return "boolean";
        if (bare is "tinyint" && args == "1") return "boolean"; // MySQL's boolean.
        var head = bare.Split(' ')[0]; // "bigint unsigned" -> "bigint"
        if (head is "int" or "integer" or "int2" or "int4" or "int8" or "smallint" or "bigint" or "tinyint" or "mediumint"
            or "serial" or "bigserial" or "smallserial" or "serial4" or "serial8" or "year") return "integer";
        if (bare is "numeric" or "decimal" or "dec" or "real" or "float" or "float4" or "float8" or "double" or "double precision"
            or "money" or "smallmoney" or "number") return args.EndsWith(",0", StringComparison.Ordinal) ? "integer" : "number";
        if (bare.StartsWith("double", StringComparison.Ordinal) || bare.StartsWith("float", StringComparison.Ordinal)) return "number";
        if (bare is "date") return "date";
        if (bare.StartsWith("timestamp", StringComparison.Ordinal) || bare is "datetime" or "datetime2" or "smalldatetime" or "datetimeoffset" or "timestamptz")
            return "datetime";
        if (bare is "json" or "jsonb" or "hstore") return "json";
        return "string"; // text, varchar, char, uuid, time, interval, xml, binary as base64…
    }

    /// <summary>Guesses a type from text values (CSV, or INSERTs without a CREATE TABLE).</summary>
    public static string Infer(IEnumerable<object?> values)
    {
        bool allInt = true, allNum = true, allBool = true, allDate = true, allDateTime = true, any = false;
        foreach (var v in values)
        {
            if (v is null) continue;
            if (v is string { Length: 0 }) continue;
            any = true;
            switch (v)
            {
                case bool: allInt = allNum = allDate = allDateTime = false; break;
                case long or int or short: allBool = allDate = allDateTime = false; break;
                case decimal or double or float: allInt = allBool = allDate = allDateTime = false; break;
                default:
                    var s = System.Convert.ToString(v, CultureInfo.InvariantCulture)!.Trim();
                    if (!long.TryParse(s, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) allInt = false;
                    if (!decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _)) allNum = false;
                    if (!IsBool(s)) allBool = false;
                    if (!DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) allDate = false;
                    if (!(s.Length >= 16 && s[4] == '-' && DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out _))) allDateTime = false;
                    break;
            }
        }

        if (!any) return "string";
        if (allBool) return "boolean";
        if (allInt) return "integer";
        if (allNum) return "number";
        if (allDate) return "date";
        if (allDateTime) return "datetime";
        return "string";
    }

    private static bool IsBool(string s) => s.ToLowerInvariant() is "true" or "false" or "t" or "f" or "yes" or "no";

    /// <summary>Converts a source value to the JSON Anchorbase stores for a field type. Throws FormatException if it cannot.</summary>
    public static JsonNode? Convert(object? value, string type)
    {
        if (value is null or DBNull) return null;
        var text = value switch
        {
            string s => s,
            DateTime d => d.Kind == DateTimeKind.Unspecified && type == "date" ? d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) : null,
            _ => null,
        };

        switch (type)
        {
            case "boolean":
                return value switch
                {
                    bool b => b,
                    long or int or short or byte or sbyte or decimal => System.Convert.ToInt64(value, CultureInfo.InvariantCulture) != 0,
                    string s => s.Trim().ToLowerInvariant() switch
                    {
                        "true" or "t" or "1" or "yes" or "y" => true,
                        "false" or "f" or "0" or "no" or "n" => false,
                        _ => throw new FormatException($"'{s}' is not true or false"),
                    },
                    _ => throw new FormatException($"'{value}' is not true or false"),
                };

            case "integer":
                return value switch
                {
                    long l => l,
                    int or short or byte or sbyte or ushort or uint => System.Convert.ToInt64(value, CultureInfo.InvariantCulture),
                    ulong ul when ul <= long.MaxValue => (long)ul,
                    decimal m when m == Math.Truncate(m) => (long)m,
                    double d when d == Math.Truncate(d) && Math.Abs(d) < 9e15 => (long)d,
                    bool b => b ? 1L : 0L,
                    string s when long.TryParse(s.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) => n,
                    string s when decimal.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var m2) && m2 == Math.Truncate(m2) => (long)m2,
                    _ => throw new FormatException($"'{value}' is not a whole number"),
                };

            case "number":
                return value switch
                {
                    decimal m => m,
                    double d when double.IsFinite(d) => d,
                    float f when float.IsFinite(f) => (double)f,
                    long or int or short or byte or sbyte or ushort or uint or ulong => System.Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                    string s when decimal.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) => n,
                    _ => throw new FormatException($"'{value}' is not a number"),
                };

            case "date":
                return value switch
                {
                    DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DateTime d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    DateTimeOffset d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    string s when DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) =>
                        d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    string s when DateTime.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) =>
                        d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    _ => throw new FormatException($"'{value}' is not a date"),
                };

            case "datetime":
                return value switch
                {
                    DateTimeOffset d => d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
                    // A database value with no zone is read as UTC.
                    DateTime d => DateTime.SpecifyKind(d.Kind == DateTimeKind.Local ? d.ToUniversalTime() : d, DateTimeKind.Utc)
                        .ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
                    string s when DateTimeOffset.TryParse(s.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) =>
                        d.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture),
                    _ => throw new FormatException($"'{value}' is not a date and time"),
                };

            case "json":
                if (value is string js)
                {
                    try { return JsonNode.Parse(js); }
                    catch (JsonException) { return JsonValue.Create(js); }
                }

                return JsonSerializer.SerializeToNode(value);

            default: // string
                return value switch
                {
                    string s => s,
                    byte[] bytes => System.Convert.ToBase64String(bytes),
                    DateTime d => text ?? d.ToString("O", CultureInfo.InvariantCulture),
                    DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
                    IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
                    _ => value.ToString(),
                };
        }
    }

    /// <summary>Turns any source name into a valid Anchorbase name: lower snake_case, starting with a letter, at most 63 characters.</summary>
    public static string Name(string source, ISet<string>? taken = null)
    {
        var sb = new StringBuilder();
        var last = '_';
        var prev = ' ';
        foreach (var ch in source.Trim())
        {
            // camelCase and PascalCase become snake_case: OrderLines -> order_lines.
            if (char.IsUpper(ch) && (char.IsLower(prev) || char.IsDigit(prev)) && last != '_') { sb.Append('_'); last = '_'; }
            var c = char.ToLowerInvariant(ch);
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9') { sb.Append(c); last = c; }
            else if (last != '_') { sb.Append('_'); last = '_'; }
            prev = ch;
        }

        var name = sb.ToString().Trim('_');
        // camelCase splitting above can double up; collapse.
        while (name.Contains("__", StringComparison.Ordinal)) name = name.Replace("__", "_", StringComparison.Ordinal);
        if (name.Length == 0 || !char.IsLetter(name[0])) name = "t_" + name;
        if (name.Length > 63) name = name[..63].TrimEnd('_');

        if (taken is not null)
        {
            var unique = name;
            for (var i = 2; taken.Contains(unique); i++)
            {
                var suffix = $"_{i}";
                unique = (name.Length + suffix.Length > 63 ? name[..(63 - suffix.Length)] : name) + suffix;
            }

            taken.Add(unique);
            name = unique;
        }

        return name;
    }
}
