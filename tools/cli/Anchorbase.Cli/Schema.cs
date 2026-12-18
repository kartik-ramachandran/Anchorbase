using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Anchorbase.Cli;

/// <summary>A schema file: every table, its fields and its indexes. What schema pull writes and schema push reads.</summary>
public sealed class SchemaSpec
{
    public int Version { get; set; } = 1;
    public List<TableSpec> Tables { get; set; } = [];
}

public sealed class TableSpec
{
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public List<FieldSpec> Fields { get; set; } = [];
    public List<IndexSpec> Indexes { get; set; } = [];
}

public sealed class FieldSpec
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = "";

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Required { get; set; }

    public List<string>? Values { get; set; }
    public string? Description { get; set; }
    public string? References { get; set; }
    public int? Dimensions { get; set; }
    public List<string>? EmbedFrom { get; set; }
}

public sealed class IndexSpec
{
    /// <summary>The server's name for the index. Written by pull for reference; push matches indexes by their fields.</summary>
    public string? Name { get; set; }

    public List<string> Fields { get; set; } = [];

    [JsonIgnore]
    public string Key => string.Join(",", Fields);
}

public enum StepKind { CreateTable, AddField, AddIndex, Describe, DropIndex, DropField, DropTable }

public sealed record SchemaStep(StepKind Kind, string Table, string Text, Func<ApiClient, Connection, CancellationToken, Task> Apply);

public sealed record SchemaPlan(List<SchemaStep> Steps, List<string> Notes);

public static class Schema
{
    public static readonly JsonSerializerOptions FileOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static readonly string[] Types = ["string", "number", "integer", "boolean", "date", "datetime", "json", "vector"];

    /// <summary>The server's tables as a schema file.</summary>
    public static SchemaSpec FromServer(JsonArray collections)
    {
        var spec = new SchemaSpec();
        foreach (var c in collections.OrderBy(c => c.Str("name"), StringComparer.Ordinal))
        {
            var table = c.Deserialize<TableSpec>(FileOptions) ?? new TableSpec();
            table.Fields ??= [];
            table.Indexes ??= [];
            foreach (var f in table.Fields)
            {
                if (f.Values is { Count: 0 }) f.Values = null;
                if (f.EmbedFrom is { Count: 0 }) f.EmbedFrom = null;
            }
            spec.Tables.Add(table);
        }
        return spec;
    }

    public static SchemaSpec Read(string path)
    {
        if (!File.Exists(path)) throw new CliException($"No schema file at {path}. Run anchorbase schema pull to write one.");
        SchemaSpec? spec;
        try { spec = JsonSerializer.Deserialize<SchemaSpec>(File.ReadAllText(path), FileOptions); }
        catch (JsonException e) { throw new CliException($"{path} is not a valid schema file: {e.Message}"); }
        if (spec is null) throw new CliException($"{path} is empty.");
        spec.Tables ??= [];
        Validate(spec, path);
        return spec;
    }

    public static string Write(SchemaSpec spec) => JsonSerializer.Serialize(spec, FileOptions) + Environment.NewLine;

    private static void Validate(SchemaSpec spec, string path)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var t in spec.Tables)
        {
            if (string.IsNullOrWhiteSpace(t.Name)) throw new CliException($"{path}: a table has no name.");
            if (!names.Add(t.Name)) throw new CliException($"{path}: table '{t.Name}' is there twice.");
            t.Fields ??= [];
            t.Indexes ??= [];
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var f in t.Fields)
            {
                if (string.IsNullOrWhiteSpace(f.Name)) throw new CliException($"{path}: a field of '{t.Name}' has no name.");
                if (!fields.Add(f.Name)) throw new CliException($"{path}: '{t.Name}' has field '{f.Name}' twice.");
                if (!Types.Contains(f.Type))
                    throw new CliException($"{path}: {t.Name}.{f.Name} has type '{f.Type}'. Use one of: {string.Join(", ", Types)}.");
            }
            foreach (var i in t.Indexes)
            {
                if (i.Fields is not { Count: > 0 }) throw new CliException($"{path}: an index on '{t.Name}' has no fields.");
                if (i.Fields.FirstOrDefault(f => !fields.Contains(f)) is { } missing)
                    throw new CliException($"{path}: an index on '{t.Name}' uses '{missing}', which is not one of its fields.");
            }
        }
    }

    /// <summary>
    /// What it takes to make the server match the file. Only adds, unless dropping is allowed. Changes to a field's
    /// type, required or values are reported, not made: they can fail on existing rows and need a person's look.
    /// </summary>
    public static SchemaPlan Plan(SchemaSpec file, SchemaSpec server, bool allowDrop)
    {
        var steps = new List<SchemaStep>();
        var notes = new List<string>();
        var onServer = server.Tables.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var inFile = file.Tables.Select(t => t.Name).ToHashSet(StringComparer.Ordinal);

        // New tables first, the ones others refer to before those that refer to them.
        foreach (var t in OrderByReferences(file.Tables.Where(t => !onServer.ContainsKey(t.Name)).ToList()))
        {
            var table = t;
            steps.Add(new SchemaStep(StepKind.CreateTable, t.Name, $"+ create table {t.Name} ({Count(t.Fields.Count, "field")})",
                (api, conn, ct) => api.PostAsync(conn.P("collections"), new JsonObject
                {
                    ["name"] = table.Name,
                    ["description"] = table.Description,
                    ["fields"] = JsonSerializer.SerializeToNode(table.Fields, FileOptions),
                }, ct)));
            foreach (var i in t.Indexes) steps.Add(AddIndex(t.Name, i));
        }

        foreach (var t in file.Tables)
        {
            if (!onServer.TryGetValue(t.Name, out var s)) continue;
            var serverFields = s.Fields.ToDictionary(f => f.Name, StringComparer.Ordinal);

            foreach (var f in t.Fields)
            {
                if (!serverFields.TryGetValue(f.Name, out var sf))
                {
                    var field = f;
                    steps.Add(new SchemaStep(StepKind.AddField, t.Name, $"+ add field {t.Name}.{f.Name} ({f.Type}{(f.Required ? ", required" : "")})",
                        (api, conn, ct) => api.PostAsync(conn.P($"collections/{Uri.EscapeDataString(t.Name)}/fields"), JsonSerializer.SerializeToNode(field, FileOptions), ct)));
                    continue;
                }

                foreach (var difference in Differences(f, sf))
                    notes.Add($"{t.Name}.{f.Name}: {difference} Not changed; change it in the studio or with PATCH /collections/{t.Name}/fields/{f.Name}.");

                if (f.Description is not null && f.Description != sf.Description)
                {
                    var (table, name, description) = (t.Name, f.Name, f.Description);
                    steps.Add(new SchemaStep(StepKind.Describe, t.Name, $"~ describe field {t.Name}.{f.Name}",
                        (api, conn, ct) => api.PatchAsync(conn.P($"collections/{Uri.EscapeDataString(table)}/fields/{Uri.EscapeDataString(name)}"), new { description }, ct)));
                }
            }

            if (t.Description is not null && t.Description != s.Description)
            {
                var (table, description) = (t.Name, t.Description);
                steps.Add(new SchemaStep(StepKind.Describe, t.Name, $"~ describe table {t.Name}",
                    (api, conn, ct) => api.PatchAsync(conn.P($"collections/{Uri.EscapeDataString(table)}"), new { description }, ct)));
            }

            var serverIndexes = s.Indexes.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var i in t.Indexes.Where(i => !serverIndexes.Contains(i.Key)).DistinctBy(i => i.Key))
                steps.Add(AddIndex(t.Name, i));

            // On the server, not in the file.
            var fileIndexes = t.Indexes.Select(i => i.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var i in s.Indexes.Where(i => !fileIndexes.Contains(i.Key)))
            {
                if (!allowDrop) { notes.Add($"Index {i.Name} on {t.Name} ({string.Join(", ", i.Fields)}) is not in the file: kept. Pass --allow-drop to drop it."); continue; }
                var (table, name) = (t.Name, i.Name ?? "");
                steps.Add(new SchemaStep(StepKind.DropIndex, t.Name, $"- drop index {i.Name} on {t.Name} ({string.Join(", ", i.Fields)})",
                    (api, conn, ct) => api.DeleteAsync(conn.P($"collections/{Uri.EscapeDataString(table)}/indexes/{Uri.EscapeDataString(name)}"), ct)));
            }

            var fileFields = t.Fields.Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var f in s.Fields.Where(f => !fileFields.Contains(f.Name)))
            {
                if (!allowDrop) { notes.Add($"Field {t.Name}.{f.Name} is not in the file: kept. Pass --allow-drop to drop it."); continue; }
                var (table, name) = (t.Name, f.Name);
                steps.Add(new SchemaStep(StepKind.DropField, t.Name, $"- drop field {t.Name}.{f.Name} (its values go with it)",
                    (api, conn, ct) => api.DeleteAsync(conn.P($"collections/{Uri.EscapeDataString(table)}/fields/{Uri.EscapeDataString(name)}"), ct)));
            }
        }

        foreach (var s in server.Tables.Where(s => !inFile.Contains(s.Name)))
        {
            if (!allowDrop) { notes.Add($"Table {s.Name} is not in the file: kept. Pass --allow-drop to drop it."); continue; }
            var name = s.Name;
            steps.Add(new SchemaStep(StepKind.DropTable, s.Name, $"- drop table {s.Name} (its rows go with it; it can be restored for a while)",
                (api, conn, ct) => api.DeleteAsync(conn.P($"collections/{Uri.EscapeDataString(name)}?confirm={Uri.EscapeDataString(name)}"), ct)));
        }

        // Adds before describes, drops last: indexes, then fields, then tables.
        var ordered = steps.Select((s, i) => (s, i)).OrderBy(x => (int)x.s.Kind).ThenBy(x => x.i).Select(x => x.s).ToList();
        return new SchemaPlan(ordered, notes);
    }

    private static SchemaStep AddIndex(string table, IndexSpec index)
    {
        var fields = index.Fields.ToList();
        return new SchemaStep(StepKind.AddIndex, table, $"+ add index on {table} ({string.Join(", ", fields)})",
            (api, conn, ct) => api.PostAsync(conn.P($"collections/{Uri.EscapeDataString(table)}/indexes"), new { fields }, ct));
    }

    private static IEnumerable<string> Differences(FieldSpec file, FieldSpec server)
    {
        if (file.Type != server.Type) yield return $"the type is {server.Type} on the server, {file.Type} in the file.";
        if (file.Required != server.Required) yield return $"it is {(server.Required ? "" : "not ")}required on the server, {(file.Required ? "" : "not ")}required in the file.";
        if (!(file.Values ?? []).SequenceEqual(server.Values ?? []))
            yield return $"the allowed values are [{string.Join(", ", server.Values ?? [])}] on the server, [{string.Join(", ", file.Values ?? [])}] in the file.";
        if (file.References != server.References)
            yield return $"it references {server.References ?? "nothing"} on the server, {file.References ?? "nothing"} in the file.";
        if (file.Dimensions != server.Dimensions && file.Type == "vector")
            yield return $"it has {server.Dimensions} dimensions on the server, {file.Dimensions} in the file.";
    }

    private static List<TableSpec> OrderByReferences(List<TableSpec> tables)
    {
        var byName = tables.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<TableSpec>();

        void Visit(TableSpec t)
        {
            if (done.Contains(t.Name) || !visiting.Add(t.Name)) return; // A cycle: leave the order as written.
            foreach (var r in t.Fields.Select(f => f.References).OfType<string>())
                if (byName.TryGetValue(r, out var other) && other != t) Visit(other);
            visiting.Remove(t.Name);
            if (done.Add(t.Name)) result.Add(t);
        }

        foreach (var t in tables) Visit(t);
        return result;
    }

    private static string Count(int n, string what) => $"{n} {what}{(n == 1 ? "" : "s")}";
}
