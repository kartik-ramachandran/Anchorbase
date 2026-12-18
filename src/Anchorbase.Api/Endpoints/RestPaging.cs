using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// Keyset paging for row lists: <c>?order=total.desc</c> pages come with a <c>Next-Cursor</c> header, and
/// <c>?after=&lt;cursor&gt;</c> continues after the last row seen. Unlike offset, rows written meanwhile do not shift
/// the pages, and a deep page costs what the first does. The cursor carries the order it was made for.
/// </summary>
public static class Keyset
{
    private sealed record Cursor(List<SortKey> O, List<JsonNode?> V);

    private sealed record SortKey(string F, bool D);

    /// <summary>The order with the row id last, so every row has a place of its own.</summary>
    public static IReadOnlyList<Sort> WithId(IReadOnlyList<Sort> order) =>
        order.Any(s => s.Field == QueryService.Id) ? order : [.. order, new Sort(QueryService.Id)];

    public static string Encode(IReadOnlyList<Sort> order, RecordDto last)
    {
        var cursor = new Cursor(order.Select(s => new SortKey(s.Field, s.Descending)).ToList(), order.Select(s => ValueOf(last, s.Field)).ToList());
        return AnchorKeys.Base64Url(Encoding.UTF8.GetBytes(Json.Write(cursor)));
    }

    /// <summary>The order a cursor was made for, and the filter for the rows after it.</summary>
    public static (IReadOnlyList<Sort> Order, Filter After) Decode(string text)
    {
        Cursor? c;
        try { c = Json.Read<Cursor>(Encoding.UTF8.GetString(AnchorKeys.FromBase64Url(text))); }
        catch (Exception e) when (e is FormatException or JsonException or ArgumentException) { c = null; }
        if (c is null || c.O.Count == 0 || c.O.Count != c.V.Count) throw new ApiError(422, "invalid_cursor", "That cursor is not one this server made.");
        if (c.V.Any(v => v is null))
            throw new ApiError(422, "invalid_cursor", "Keyset paging needs order fields that every row has. Order by fields without empty values, or page with offset.");
        var order = c.O.Select(o => new Sort(o.F, o.D)).ToList();

        // (a, b, id) after (va, vb, vid): a beyond va, or a equal and b beyond vb, or both equal and id beyond vid.
        var options = new List<Filter>();
        for (var i = 0; i < order.Count; i++)
        {
            var parts = new List<Filter>();
            for (var j = 0; j < i; j++) parts.Add(new Filter.Compare(order[j].Field, "eq", Text(c.V[j]!)));
            parts.Add(new Filter.Compare(order[i].Field, order[i].Descending ? "lt" : "gt", Text(c.V[i]!)));
            options.Add(parts.Count == 1 ? parts[0] : new Filter.And(parts));
        }

        return (order, new Filter.Or(options));
    }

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

    public static bool SameOrder(IReadOnlyList<Sort> a, IReadOnlyList<Sort> b) =>
        a.Count == b.Count && a.Zip(b).All(p => p.First.Field == p.Second.Field && p.First.Descending == p.Second.Descending);
}

/// <summary>
/// Related rows in the same answer, like PostgREST's embedding: <c>?embed=customer_id</c> follows a reference field to
/// the row it points at; <c>?embed=invoices.customer_id</c> brings the rows of another table that point at each row
/// (up to 100 each). Embedded rows are read as the caller, so grants, row limits, masking and app-user rules all hold.
/// </summary>
public static class Embedding
{
    public const int MaxPerParent = 100;

    public static async Task<List<JsonObject>> AddAsync(Principal principal, string projectId, string collection, IReadOnlyList<RecordDto> rows, string spec,
        AnchorDb db, QueryService query, CancellationToken ct)
    {
        var def = await RecordService.FindCollectionAsync(db, projectId, collection, ct) ?? throw new ApiError(404, "not_found", $"No table '{collection}'.");
        var fields = Json.Read<List<FieldDef>>(def.FieldsJson);
        var wanted = spec.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().ToList();
        if (wanted.Count > 5) throw new ApiError(422, "invalid", "Embed at most five relations at once.");
        var outputs = rows.Select(r => (JsonObject)JsonSerializer.SerializeToNode(r, Json.Web)!).ToList();
        foreach (var o in outputs) o["embedded"] = new JsonObject();

        foreach (var item in wanted)
        {
            var dot = item.LastIndexOf('.');
            if (dot < 0)
            {
                // Forward: the row this field points at.
                var f = fields.FirstOrDefault(x => x.Name == item && x.References is not null)
                        ?? throw new ApiError(422, "invalid", $"'{item}' is not a reference field of '{collection}'.");
                var ids = rows.Select(r => Key((r.Data as JsonObject)?[item])).OfType<string>().Distinct().ToList();
                var found = ids.Count == 0 ? [] : (await query.RunAsync(principal, projectId,
                    new RecordQuery(f.References!, new Filter.In(QueryService.Id, ids.Cast<object?>().ToList()), null, 0, Math.Min(1000, ids.Count)), ct)).Rows
                    .ToDictionary(r => r.Id);
                for (var i = 0; i < rows.Count; i++)
                    outputs[i]["embedded"]![item] = Key((rows[i].Data as JsonObject)?[item]) is { } id && found.TryGetValue(id, out var hit)
                        ? JsonSerializer.SerializeToNode(hit, Json.Web) : null;
            }
            else
            {
                // Reverse: rows of another table whose field points here.
                var (table, field) = (item[..dot], item[(dot + 1)..]);
                var other = await RecordService.FindCollectionAsync(db, projectId, table, ct) ?? throw new ApiError(422, "invalid", $"No table '{table}' to embed.");
                if (!Json.Read<List<FieldDef>>(other.FieldsJson).Any(x => x.Name == field && x.References == collection))
                    throw new ApiError(422, "invalid", $"'{table}.{field}' does not reference '{collection}'.");
                var ids = rows.Select(r => r.Id).ToList();
                var children = ids.Count == 0 ? [] : (await query.RunAsync(principal, projectId,
                    new RecordQuery(table, new Filter.In(field, ids.Cast<object?>().ToList()), [new Sort(QueryService.Id)], 0, 1000), ct)).Rows;
                var byParent = children.GroupBy(c => Key((c.Data as JsonObject)?[field]) ?? "").ToDictionary(g => g.Key, g => g.Take(MaxPerParent).ToList());
                for (var i = 0; i < rows.Count; i++)
                    outputs[i]["embedded"]![item] = new JsonArray((byParent.GetValueOrDefault(rows[i].Id) ?? []).Select(c => JsonSerializer.SerializeToNode(c, Json.Web)).ToArray());
            }
        }

        return outputs;
    }

    private static string? Key(JsonNode? v) => v?.GetValueKind() switch
    {
        JsonValueKind.String => v.GetValue<string>(),
        JsonValueKind.Number => v.ToJsonString(),
        _ => null,
    };
}
