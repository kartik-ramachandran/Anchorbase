using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using GraphQL;

namespace Anchorbase.Api.Graph;

/// <summary>
/// Keyset cursors for GraphQL connections, in the same form as the REST API's <c>Next-Cursor</c>: base64url JSON holding
/// the order and the last row's values for it. A cursor also says where empty values sort, so ordering on a field some
/// rows leave empty still pages without skipping them. Rows written meanwhile do not shift the pages, and a deep page
/// costs what the first does. Cursors from before keyset paging (offsets) still work.
/// </summary>
public static class GraphCursor
{
    private sealed record Cursor(List<SortKey> O, List<JsonNode?> V);

    private sealed record SortKey(string F, bool D, bool? N = null);

    /// <summary>What a cursor stands for: an offset (an old cursor), or a place in an order.</summary>
    public abstract record Place;

    public sealed record Offset(int Index) : Place;

    public sealed record After(IReadOnlyList<Sort> Order, Filter Rows) : Place;

    /// <summary>The order with the row id last, so every row has a place of its own.</summary>
    public static IReadOnlyList<Sort> WithId(IReadOnlyList<Sort> order) =>
        order.Any(s => s.Field == QueryService.Id) ? order : [.. order, new Sort(QueryService.Id)];

    public static string Encode(IReadOnlyList<Sort> order, RecordDto row)
    {
        var cursor = new Cursor(order.Select(s => new SortKey(s.Field, s.Descending, s.NullsFirst)).ToList(), order.Select(s => ValueOf(row, s.Field)).ToList());
        return AnchorKeys.Base64Url(Encoding.UTF8.GetBytes(Json.Write(cursor)));
    }

    public static Place Read(string text)
    {
        // Offset cursors ("o:12", base64) came before keyset paging; clients may still hold them.
        try
        {
            var plain = Encoding.UTF8.GetString(Convert.FromBase64String(text));
            if (plain.StartsWith("o:", StringComparison.Ordinal) && int.TryParse(plain[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var i)) return new Offset(i);
        }
        catch (FormatException)
        {
        }

        Cursor? c;
        try { c = Json.Read<Cursor>(Encoding.UTF8.GetString(AnchorKeys.FromBase64Url(text))); }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException) { c = null; }
        if (c?.O is not { Count: > 0 } || c.V is null || c.O.Count != c.V.Count) throw Invalid();
        var order = c.O.Select(o => new Sort(o.F, o.D, o.N)).ToList();
        return new After(order, AfterFilter(order, c.V));
    }

    public static bool SameOrder(IReadOnlyList<Sort> a, IReadOnlyList<Sort> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Field == p.Second.Field && p.First.Descending == p.Second.Descending
                                                && (p.First.NullsFirst ?? p.First.Descending) == (p.Second.NullsFirst ?? p.Second.Descending));

    /// <summary>
    /// The rows after a place: (a, b, id) after (va, vb, vid) is a beyond va, or a equal and b beyond vb, or both equal
    /// and id beyond vid. "Beyond" knows where empty values sort: after every value when they sort last, before when first.
    /// </summary>
    private static Filter AfterFilter(IReadOnlyList<Sort> order, IReadOnlyList<JsonNode?> values)
    {
        var options = new List<Filter>();
        for (var i = 0; i < order.Count; i++)
        {
            var parts = new List<Filter>();
            for (var j = 0; j < i; j++) parts.Add(Equal(order[j].Field, values[j]));
            parts.Add(Beyond(order[i], values[i]));
            options.Add(parts.Count == 1 ? parts[0] : new Filter.And(parts));
        }

        return new Filter.Or(options);
    }

    private static Filter Equal(string field, JsonNode? v) =>
        v is null ? new Filter.Is(field, IsNull: true) : new Filter.Compare(field, "eq", Text(v));

    private static Filter Beyond(Sort s, JsonNode? v)
    {
        var nullsFirst = s.NullsFirst ?? s.Descending;
        if (v is null) return nullsFirst ? new Filter.Is(s.Field, IsNull: false) : new Filter.Or([]);
        Filter past = v.GetValueKind() is JsonValueKind.True or JsonValueKind.False
            // true and false only compare as equal or not: false comes before true.
            ? (v.GetValue<bool>() == s.Descending ? new Filter.Compare(s.Field, "eq", s.Descending ? "false" : "true") : new Filter.Or([]))
            : new Filter.Compare(s.Field, s.Descending ? "lt" : "gt", Text(v));
        return nullsFirst ? past : new Filter.Or([past, new Filter.Is(s.Field, IsNull: true)]);
    }

    private static ExecutionError Invalid() => new("That cursor is not one this server made.") { Code = "invalid_cursor" };

    private static JsonNode? ValueOf(RecordDto row, string field) => field switch
    {
        QueryService.Id => JsonValue.Create(row.Id),
        QueryService.SeqField => JsonValue.Create(row.Seq),
        QueryService.VersionField => JsonValue.Create(row.Version),
        QueryService.UpdatedAtField => JsonValue.Create(Clock.Format(row.UpdatedAt)),
        QueryService.UpdatedByField => JsonValue.Create(row.UpdatedBy),
        _ => (row.Data as JsonObject)?[field]?.DeepClone(),
    };

    private static string Text(JsonNode v) => v.GetValueKind() switch
    {
        JsonValueKind.String => v.GetValue<string>(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        _ => v.ToJsonString(),
    };
}
