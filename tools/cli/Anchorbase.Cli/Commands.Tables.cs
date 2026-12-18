using System.Text;
using System.Text.Json.Nodes;

namespace Anchorbase.Cli;

public static partial class Cli
{
    private static async Task<int> TablesAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var sub = Sub(args, "tables", "list", "show");
        var name = sub == "show" ? args.Required("a table name") : null;
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        var tables = await conn.Api.GetAsync(conn.P("collections"), ct) as JsonArray ?? [];

        if (sub == "list")
        {
            JsonObject counts;
            try { counts = await conn.Api.GetAsync(conn.P("collection-counts"), ct) as JsonObject ?? []; }
            catch (ApiException) { counts = []; } // Counts are a nicety; a key that cannot see them still lists tables.

            if (json)
            {
                ctx.Out.WriteLine(Json.Pretty(tables));
                return Ok;
            }

            if (tables.Count == 0)
            {
                ctx.Out.WriteLine("No tables yet.");
                return Ok;
            }

            var table = new TextTable("TABLE", "ROWS", "FIELDS", "INDEXES", "DESCRIPTION") { MaxCellWidth = 60 };
            foreach (var t in tables)
            {
                var n = t.Str("name") ?? "";
                table.Add(n, counts[n] is JsonNode c ? Json.Text(c) : "", t.Arr("fields").Count.ToString(), t.Arr("indexes").Count.ToString(), t.Str("description"));
            }
            table.Write(ctx.Out);
            return Ok;
        }

        var found = tables.FirstOrDefault(t => t.Str("name") == name)
            ?? throw new CliException($"No table '{name}'. Run anchorbase tables list to see them.");

        if (json)
        {
            ctx.Out.WriteLine(Json.Pretty(found));
            return Ok;
        }

        ctx.Out.WriteLine($"Table {name}");
        if (found.Str("description") is { Length: > 0 } d) ctx.Out.WriteLine(d);
        ctx.Out.WriteLine();
        var fields = new TextTable("FIELD", "TYPE", "REQUIRED", "DETAILS", "DESCRIPTION") { MaxCellWidth = 60 };
        foreach (var f in found.Arr("fields"))
            fields.Add(f.Str("name"), f.Str("type"), f.Bool("required") ? "yes" : "", FieldDetails(f), f.Str("description"));
        fields.Write(ctx.Out);

        var indexes = found.Arr("indexes");
        ctx.Out.WriteLine();
        if (indexes.Count == 0) ctx.Out.WriteLine("No indexes.");
        else
        {
            var ix = new TextTable("INDEX", "FIELDS") { MaxCellWidth = 80 };
            foreach (var i in indexes) ix.Add(i.Str("name"), string.Join(", ", i.Arr("fields").Select(Json.Text)));
            ix.Write(ctx.Out);
        }
        return Ok;
    }

    private static string FieldDetails(JsonNode? f)
    {
        var parts = new List<string>();
        if (f.Arr("values") is { Count: > 0 } values) parts.Add("one of " + string.Join(", ", values.Select(Json.Text)));
        if (f.Str("references") is { } r) parts.Add("references " + r);
        if (f.Long("dimensions") is { } dims) parts.Add($"{dims} dimensions");
        if (f.Arr("embedFrom") is { Count: > 0 } from) parts.Add("embeds " + string.Join(", ", from.Select(Json.Text)));
        return string.Join("; ", parts);
    }

    private static async Task<int> RowsAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        Sub(args, "rows", "list");
        var tableName = args.Required("a table name");
        var filters = args.Options("filter");
        var limit = args.Int("limit", 1, 10_000) ?? 50;
        var offset = args.Int("offset", 0);
        var order = args.Option("order");
        var select = args.Option("select");
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        var query = new StringBuilder($"limit={limit}");
        if (offset is { } o) query.Append($"&offset={o}");
        if (order is not null) query.Append("&order=").Append(Uri.EscapeDataString(order));
        if (select is not null) query.Append("&select=").Append(Uri.EscapeDataString(select));
        foreach (var filter in filters)
            foreach (var part in filter.Split('&', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var eq = part.IndexOf('=');
                if (eq <= 0) throw new UsageException($"A filter looks like field=op.value, e.g. status=eq.open. Got '{part}'.");
                query.Append('&').Append(Uri.EscapeDataString(part[..eq])).Append('=').Append(Uri.EscapeDataString(part[(eq + 1)..]));
            }

        var response = await conn.Api.RawAsync(HttpMethod.Get,
            conn.P($"collections/{Uri.EscapeDataString(tableName)}/records?{query}"), null,
            new Dictionary<string, string> { ["Prefer"] = "count=exact" }, ct);
        var rows = response.Body as JsonArray ?? [];
        var total = Total(response);

        if (json)
        {
            ctx.Out.WriteLine(Json.Pretty(rows));
            return Ok;
        }

        if (rows.Count == 0)
        {
            ctx.Out.WriteLine(total is > 0 ? $"No rows on this page ({total} in all)." : "No rows.");
            return Ok;
        }

        // Columns: the selected fields, else the table's fields in order, then anything else the rows carry.
        // Vectors are long lists of numbers: left out of the table (they are in --json).
        var columns = new List<string>();
        var hidden = new HashSet<string>();
        if (select is not null) columns.AddRange(select.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        else
        {
            try
            {
                var tables = await conn.Api.GetAsync(conn.P("collections"), ct) as JsonArray ?? [];
                foreach (var f in tables.FirstOrDefault(t => t.Str("name") == tableName).Arr("fields"))
                {
                    if (f.Str("name") is not { } n) continue;
                    if (f.Str("type") == "vector") hidden.Add(n);
                    else columns.Add(n);
                }
            }
            catch (ApiException) { }
            foreach (var row in rows)
                if (row?["data"] is JsonObject data)
                    foreach (var (k, _) in data)
                        if (!columns.Contains(k) && !hidden.Contains(k)) columns.Add(k);
        }

        var table = new TextTable(["ID", .. columns.Select(c => c.ToUpperInvariant()), "VERSION"]);
        foreach (var row in rows)
        {
            var data = row?["data"] as JsonObject;
            table.Add([row.Str("id"), .. columns.Select(c => Json.Text(data?[c])), row.Long("version")?.ToString()]);
        }
        table.Write(ctx.Out);

        var from = (offset ?? 0) + 1;
        ctx.Out.WriteLine(total is { } t
            ? $"Rows {from}-{from + rows.Count - 1} of {t}."
            : $"{rows.Count} rows.");
        return Ok;
    }

    /// <summary>The total from a Content-Range header such as 0-49/230.</summary>
    private static long? Total(ApiResponse response)
    {
        string? range = null;
        // PostgREST's form (0-49/230) is not an HTTP byte range, so read the header without checking it.
        if (response.ContentHeaders?.NonValidated.TryGetValues("Content-Range", out var c) == true) range = c.FirstOrDefault();
        else if (response.Headers.NonValidated.TryGetValues("Content-Range", out var h)) range = h.FirstOrDefault();
        if (range is null) return null;
        var slash = range.LastIndexOf('/');
        return slash >= 0 && long.TryParse(range[(slash + 1)..], out var total) ? total : null;
    }
}
