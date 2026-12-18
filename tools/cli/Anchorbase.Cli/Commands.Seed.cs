using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Cli;

public static partial class Cli
{
    public const int SeedBatch = 500;

    private static async Task<int> SeedAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var file = args.Required("a .json or .csv file");
        var table = args.Option("table") ?? throw new UsageException("Missing --table, the table to load the rows into.");
        var upsert = args.Flag("upsert");
        var dryRun = args.Flag("dry-run");
        var json = args.Flag("json");
        var reason = args.Option("reason");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        var path = ctx.Resolve(file);
        if (!File.Exists(path)) throw new CliException($"No file {path}.");
        reason ??= $"Seeded from {Path.GetFileName(path)} by the Anchorbase CLI";

        var tables = await conn.Api.GetAsync(conn.P("collections"), ct) as JsonArray ?? [];
        var def = tables.FirstOrDefault(t => t.Str("name") == table)
            ?? throw new CliException($"No table '{table}'. Create it first, e.g. with anchorbase schema push.");
        var types = def.Arr("fields").Where(f => f.Str("name") is not null).ToDictionary(f => f.Str("name")!, f => f.Str("type") ?? "string", StringComparer.Ordinal);

        var text = await File.ReadAllTextAsync(path, ct);
        var rows = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".json" => RowsFromJson(text, Path.GetFileName(path)),
            ".csv" => RowsFromCsv(text, types, Path.GetFileName(path)),
            _ => throw new UsageException("Seed takes a .json file (an array of objects) or a .csv file with a header row."),
        };

        var batches = (rows.Count + SeedBatch - 1) / SeedBatch;
        if (dryRun)
        {
            if (json) ctx.Out.WriteLine(Json.Pretty(new JsonObject { ["table"] = table, ["rows"] = rows.Count, ["batches"] = batches, ["dryRun"] = true }));
            else ctx.Out.WriteLine($"Dry run: would load {Plural(rows.Count, "row")} into {table} in {Plural(batches, "batch")}.");
            return Ok;
        }

        var interactive = !json && ReferenceEquals(ctx.Out, Console.Out) && !Console.IsOutputRedirected;
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var problems = new List<string>();
        var sent = 0;

        for (var b = 0; b < batches; b++)
        {
            var batch = rows.Skip(b * SeedBatch).Take(SeedBatch).ToList();
            var results = await PushAsync(conn, table, batch, "create", reason, ct);

            // Rows that exist already: with --upsert, change them instead.
            var conflicts = results.Where(r => r.Status == "conflict" && batch[r.Index].Id is not null).ToList();
            if (upsert && conflicts.Count > 0)
            {
                var again = conflicts.Select(c => batch[c.Index]).ToList();
                var updated = await PushAsync(conn, table, again, "update", reason, ct);
                foreach (var u in updated)
                {
                    var original = conflicts[u.Index];
                    results[results.IndexOf(original)] = original with { Status = u.Status == "applied" ? "updated" : u.Status, Message = u.Message };
                }
            }

            foreach (var r in results)
            {
                counts[r.Status] = counts.GetValueOrDefault(r.Status) + 1;
                if (r.Status is not ("applied" or "updated" or "conflict" or "pending_approval") && problems.Count < 20)
                    problems.Add($"Row {b * SeedBatch + r.Index + 1}: {r.Status}: {r.Message}");
            }

            sent += batch.Count;
            if (!json)
            {
                var line = $"{table}: {sent}/{rows.Count} rows ({Summary(counts)})";
                if (interactive) ctx.Out.Write("\r" + line.PadRight(78));
                else ctx.Out.WriteLine(line);
            }
        }
        if (interactive) ctx.Out.WriteLine();

        var failed = counts.Where(kv => kv.Key is not ("applied" or "updated" or "conflict" or "pending_approval")).Sum(kv => kv.Value);
        if (json)
        {
            var summary = new JsonObject { ["table"] = table, ["rows"] = rows.Count, ["batches"] = batches };
            foreach (var (k, v) in counts) summary[k] = v;
            summary["problems"] = new JsonArray(problems.Select(p => (JsonNode)p).ToArray());
            ctx.Out.WriteLine(Json.Pretty(summary));
            return failed == 0 ? Ok : Error;
        }

        foreach (var p in problems) ctx.Err.WriteLine("  " + p);
        if (counts.GetValueOrDefault("conflict") > 0 && !upsert)
            ctx.Out.WriteLine($"{Plural(counts["conflict"], "row")} already there, left as they were. Pass --upsert to update them.");
        if (counts.GetValueOrDefault("pending_approval") > 0)
            ctx.Out.WriteLine($"{Plural(counts["pending_approval"], "row")} wait for approval: this key's changes need a person's yes.");
        ctx.Out.WriteLine(failed == 0 ? $"Loaded {table}." : $"{Plural(failed, "row")} could not be loaded.");
        return failed == 0 ? Ok : Error;
    }

    private static string Summary(Dictionary<string, int> counts)
    {
        var parts = new List<string>();
        if (counts.GetValueOrDefault("applied") is > 0 and var a) parts.Add($"{a} added");
        if (counts.GetValueOrDefault("updated") is > 0 and var u) parts.Add($"{u} updated");
        if (counts.GetValueOrDefault("conflict") is > 0 and var c) parts.Add($"{c} already there");
        if (counts.GetValueOrDefault("pending_approval") is > 0 and var p) parts.Add($"{p} waiting for approval");
        var failed = counts.Where(kv => kv.Key is not ("applied" or "updated" or "conflict" or "pending_approval")).Sum(kv => kv.Value);
        if (failed > 0) parts.Add($"{failed} failed");
        return parts.Count == 0 ? "nothing yet" : string.Join(", ", parts);
    }

    internal sealed record SeedRow(string? Id, JsonObject Data);

    private sealed record PushResult(int Index, string Status, string? Message);

    private static async Task<List<PushResult>> PushAsync(Connection conn, string table, List<SeedRow> rows, string operation, string reason, CancellationToken ct)
    {
        var changes = new JsonArray();
        foreach (var row in rows)
            changes.Add(new JsonObject
            {
                ["collection"] = table, ["operation"] = operation, ["id"] = row.Id, ["data"] = row.Data.DeepClone(), ["reason"] = reason,
            });

        var answer = await conn.Api.PostAsync(conn.P("sync/push"), new JsonObject { ["changes"] = changes }, ct);
        var results = new List<PushResult>();
        foreach (var r in answer.Arr("results"))
        {
            var index = (int)(r.Long("index") ?? results.Count);
            var message = r.Str("message") ?? (r.Arr("errors") is { Count: > 0 } errors ? string.Join(" ", errors.Select(Json.Text)) : null);
            results.Add(new PushResult(index, r.Str("status") ?? "unknown", message));
        }
        if (results.Count != rows.Count) throw new CliException($"The server answered {results.Count} results for {rows.Count} rows.");
        return results;
    }

    internal static List<SeedRow> RowsFromJson(string text, string name)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException e) { throw new CliException($"{name} is not valid JSON: {e.Message}"); }

        var array = root switch
        {
            JsonArray a => a,
            JsonObject o when o["rows"] is JsonArray a => a,
            _ => throw new CliException($"{name} must hold an array of objects, or {{ \"rows\": [ … ] }}."),
        };

        var rows = new List<SeedRow>();
        foreach (var (item, i) in array.Select((x, i) => (x, i)))
        {
            if (item is not JsonObject o) throw new CliException($"{name}: item {i + 1} is not an object.");
            var data = (JsonObject)o.DeepClone();
            string? id = null;
            if (data["id"] is JsonValue idValue)
            {
                id = Json.Text(idValue);
                data.Remove("id");
            }
            rows.Add(new SeedRow(id, data));
        }
        return rows;
    }

    /// <summary>CSV rows, with each value turned into its field's type. An empty cell leaves the field out.</summary>
    internal static List<SeedRow> RowsFromCsv(string text, IReadOnlyDictionary<string, string> types, string name)
    {
        if (text.Length > 0 && text[0] == '﻿') text = text[1..];
        var lines = Csv.Parse(text);
        if (lines.Count == 0) throw new CliException($"{name} is empty.");
        var header = lines[0].Select(h => h.Trim()).ToList();
        if (header.Any(h => h.Length == 0)) throw new CliException($"{name}: a column has no name in the header row.");
        var unknown = header.Where(h => h != "id" && !types.ContainsKey(h)).ToList();
        if (unknown.Count > 0) throw new CliException($"{name}: the table has no field {string.Join(", ", unknown.Select(u => $"'{u}'"))}.");

        var rows = new List<SeedRow>();
        for (var r = 1; r < lines.Count; r++)
        {
            var cells = lines[r];
            if (cells.Count != header.Count)
                throw new CliException($"{name}, line {r + 1}: {cells.Count} values for {header.Count} columns.");
            var data = new JsonObject();
            string? id = null;
            for (var c = 0; c < header.Count; c++)
            {
                var cell = cells[c];
                if (header[c] == "id") { id = cell.Length == 0 ? null : cell; continue; }
                if (cell.Length == 0) continue;
                try { data[header[c]] = Convert(cell, types[header[c]]); }
                catch (FormatException) { throw new CliException($"{name}, line {r + 1}: '{cell}' is not a {types[header[c]]} for {header[c]}."); }
            }
            rows.Add(new SeedRow(id, data));
        }
        return rows;
    }

    private static JsonNode? Convert(string cell, string type)
    {
        switch (type)
        {
            case "number":
                return JsonValue.Create(double.Parse(cell, NumberStyles.Float, CultureInfo.InvariantCulture));
            case "integer":
                return JsonValue.Create(long.Parse(cell, NumberStyles.Integer, CultureInfo.InvariantCulture));
            case "boolean":
                return cell.Trim().ToLowerInvariant() switch
                {
                    "true" or "1" or "yes" or "y" => JsonValue.Create(true),
                    "false" or "0" or "no" or "n" => JsonValue.Create(false),
                    _ => throw new FormatException(),
                };
            case "json":
            case "vector":
                try { return JsonNode.Parse(cell); }
                catch (JsonException) { if (type == "json") return JsonValue.Create(cell); throw new FormatException(); }
            default:
                return JsonValue.Create(cell);
        }
    }
}
