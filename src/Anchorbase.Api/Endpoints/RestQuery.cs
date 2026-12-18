using System.Text;
using System.Text.RegularExpressions;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// Reads PostgREST-style query strings (what Supabase's REST API and client libraries send) into a query:
/// <c>?amount=gt.5000&amp;status=in.(sent,overdue)&amp;customer=ilike.*harbour*&amp;paid_on=is.null&amp;order=amount.desc.nullslast&amp;limit=20&amp;offset=40&amp;select=number,amount</c>,
/// plus <c>not.</c> and <c>or=(a.eq.1,b.gt.2)</c>. A plain <c>field=value</c> still means equals.
/// </summary>
public static partial class RestQuery
{
    private static readonly HashSet<string> Reserved = ["limit", "offset", "order", "select", "or", "and", "after", "embed"];

    [GeneratedRegex(@"^(?<not>not\.)?(?<op>eq|neq|gt|gte|lt|lte|like|ilike|in|is)\.(?<value>.*)$", RegexOptions.Singleline)]
    private static partial Regex OperatorPattern();

    public sealed record Parsed(Filter? Where, IReadOnlyList<Sort> Order, int Offset, int Limit, IReadOnlyList<string>? Select, bool Ordered);

    /// <summary>
    /// For filters that guard access, where a typo must not quietly mean something else: every condition names a known
    /// operator (<c>region=eq.nz</c>, not <c>region=nz</c>), and paging, ordering and selection are not allowed.
    /// Returns the first problem, or null.
    /// </summary>
    public static string? StrictProblem(IQueryCollection q)
    {
        if (q.Count == 0) return "it is empty";
        foreach (var (key, values) in q)
        {
            if (key is "limit" or "offset" or "order" or "select" or "after" or "embed") return $"'{key}' has no place in a row filter";
            if (key is "or" or "and") continue;
            foreach (var raw in values.OfType<string>())
                if (!OperatorPattern().IsMatch(raw)) return $"'{key}={raw}' needs an operator, such as {key}=eq.{raw}";
        }

        return null;
    }

    public static Parsed Parse(IQueryCollection q, int defaultLimit = 100)
    {
        var items = new List<Filter>();
        foreach (var (key, values) in q)
        {
            if (Reserved.Contains(key)) continue;
            foreach (var raw in values.OfType<string>()) items.Add(Condition(key, raw));
        }

        if (q.TryGetValue("or", out var or)) items.Add(new Filter.Or(Group(or.ToString(), "or")));
        if (q.TryGetValue("and", out var and)) items.Add(new Filter.And(Group(and.ToString(), "and")));

        var order = new List<Sort>();
        if (q.TryGetValue("order", out var o))
        {
            foreach (var part in o.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var bits = part.Split('.');
                var desc = bits.Skip(1).Contains("desc");
                bool? nullsFirst = bits.Contains("nullsfirst") ? true : bits.Contains("nullslast") ? false : null;
                order.Add(new Sort(bits[0], desc, nullsFirst));
            }
        }

        var limit = int.TryParse(q["limit"], out var l) ? l : defaultLimit;
        var offset = int.TryParse(q["offset"], out var off) ? off : 0;
        var select = q.TryGetValue("select", out var s) && s.ToString() is { Length: > 0 } sel && sel != "*"
            ? sel.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : null;

        return new Parsed(items.Count switch { 0 => null, 1 => items[0], _ => new Filter.And(items) }, order, offset, limit, select, order.Count > 0);
    }

    /// <summary>One <c>field=op.value</c>. Anything without a known operator means equals, as before.</summary>
    private static Filter Condition(string field, string raw)
    {
        var m = OperatorPattern().Match(raw);
        if (!m.Success) return new Filter.Compare(field, "eq", raw);
        var op = m.Groups["op"].Value;
        var value = m.Groups["value"].Value;
        Filter f = op switch
        {
            "in" => new Filter.In(field, List(value)),
            "is" => value.ToLowerInvariant() switch
            {
                "null" => new Filter.Is(field, true),
                "not_null" or "notnull" => new Filter.Is(field, false),
                "true" => new Filter.Compare(field, "eq", true),
                "false" => new Filter.Compare(field, "eq", false),
                _ => throw new ApiError(422, "invalid", $"'is' takes null, not_null, true or false, not '{value}'."),
            },
            "like" or "ilike" => new Filter.Compare(field, op, value.Replace('*', '%')),
            _ => new Filter.Compare(field, op, value),
        };
        return m.Groups["not"].Success ? new Filter.Not(f) : f;
    }

    /// <summary><c>(a.eq.1,b.gt.2)</c> → conditions. Values may be quoted: <c>(name.eq."Smith, J")</c>.</summary>
    private static List<Filter> Group(string raw, string name)
    {
        raw = raw.Trim();
        if (!raw.StartsWith('(') || !raw.EndsWith(')')) throw new ApiError(422, "invalid", $"Write {name} as {name}=(field.op.value,field.op.value).");
        return Split(raw[1..^1]).Select(part =>
        {
            var dot = part.IndexOf('.');
            if (dot <= 0) throw new ApiError(422, "invalid", $"'{part}' in {name} needs field.op.value.");
            return Condition(part[..dot], part[(dot + 1)..]);
        }).ToList();
    }

    private static List<object?> List(string raw)
    {
        raw = raw.Trim();
        if (raw.StartsWith('(') && raw.EndsWith(')')) raw = raw[1..^1];
        return Split(raw).Select(v => (object?)v).ToList();
    }

    /// <summary>Splits on commas outside double quotes and parentheses, removing the quotes.</summary>
    private static List<string> Split(string s)
    {
        var parts = new List<string>();
        var current = new StringBuilder();
        var quoted = false;
        var depth = 0;
        foreach (var ch in s)
        {
            if (ch == '"') { quoted = !quoted; continue; }
            if (!quoted && ch == '(') depth++;
            if (!quoted && ch == ')') depth--;
            if (ch == ',' && !quoted && depth == 0)
            {
                parts.Add(current.ToString().Trim());
                current.Clear();
                continue;
            }

            current.Append(ch);
        }

        if (current.Length > 0) parts.Add(current.ToString().Trim());
        return parts;
    }
}
