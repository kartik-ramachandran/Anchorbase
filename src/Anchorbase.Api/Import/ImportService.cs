using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Import;

/// <summary>Where the data comes from. Sent with both the preview and the import, so nothing about the source is stored.</summary>
public sealed record ImportSource(
    string Kind, string? Text, string? TableName, string? Engine, string? ConnectionString, string? Schema, int? RowLimit,
    string? TargetSchema);

public sealed record ImportTablePlan(
    string Source, string Name, bool Exists, string? Problem, IReadOnlyList<FieldDef> Fields, string? IdColumn,
    long Rows, int ReadyRows, int BadRows, IReadOnlyList<string> RowErrors, IReadOnlyList<JsonObject> Sample,
    IReadOnlyList<string> Notes);

public sealed record ImportPreview(IReadOnlyList<ImportTablePlan> Tables, IReadOnlyList<string> Skipped, IReadOnlyList<string> Warnings, string Label);

public sealed record ImportTableResult(string Name, bool Created, int Inserted, int AlreadyThere, int Failed, IReadOnlyList<string> Errors);

public sealed record ImportResult(IReadOnlyList<ImportTableResult> Tables, int Inserted, string Label, KeptSource? Source = null);

/// <summary>
/// The raw source of an import, kept byte for byte in the region's lake (bronze): the SQL script or CSV file as sent,
/// or what was read from a live database. Its SHA-256 is in the audit log, so any row can be traced to the exact input.
/// </summary>
public sealed record KeptSource(string Id, string Kind, string Label, string Key, string Sha256, long Bytes, DateTime At);

/// <summary>
/// Turns a SQL script, a CSV file or a live database into Anchorbase tables and rows. A preview shows exactly what
/// will be created; the import then writes every row through the normal write path, so each one is validated and
/// lands in the audit log. Rows whose id already exists are left alone, so running an import twice is safe.
/// </summary>
public sealed class ImportService(AnchorDb db, ProjectWriter writer, AdminService admin, IOptions<AnchorOptions> options, Storage.IBlobStore blobs)
{
    private const int MaxRows = 100_000, ChunkSize = 250;

    private sealed class Mapped
    {
        public required SourceTable Source { get; init; }
        public required string Name { get; init; }
        public required List<FieldDef> Fields { get; init; }
        public required List<int> ColumnIndex { get; init; }
        public string? IdColumn { get; init; }
        public int? IdIndex { get; init; }
        public List<(string? Id, JsonObject Data)> Rows { get; } = [];
        public List<string> RowErrors { get; } = [];
        public int BadRows { get; set; }
        public List<string> Notes { get; } = [];
        public CollectionDef? Existing { get; set; }
        public string? Problem { get; set; }
    }

    public async Task<ImportPreview> PreviewAsync(Principal owner, string projectId, ImportSource source, CancellationToken ct)
    {
        RequireOwner(owner);
        var (tables, skipped, warnings, label) = await ReadAsync(source, ct);
        var mapped = await MapAsync(projectId, tables, source.TargetSchema, ct);
        return new ImportPreview(mapped.Select(m => new ImportTablePlan(
            m.Source.Name, m.Name, m.Existing is not null, m.Problem, m.Fields, m.IdColumn,
            m.Source.TotalRows ?? m.Source.Rows.Count, m.Rows.Count, m.BadRows, m.RowErrors.Take(10).ToList(),
            m.Rows.Take(5).Select(r => r.Data).ToList(), m.Notes)).ToList(), skipped, warnings, label);
    }

    /// <summary>Imports the chosen tables (all, when none are named). <paramref name="rename"/> maps a source table to another target name.</summary>
    public async Task<ImportResult> ApplyAsync(
        Principal owner, string projectId, ImportSource source, IReadOnlyCollection<string>? only,
        IReadOnlyDictionary<string, string>? rename, CancellationToken ct)
    {
        RequireOwner(owner);
        var (tables, _, _, label) = await ReadAsync(source, ct);
        var kept = await KeepSourceAsync(owner, projectId, source, tables, label, ct);
        label = $"{label} ({kept.Id})"; // Every imported row's audit entry names the source it came from.
        if (only is { Count: > 0 }) tables = tables.Where(t => only.Contains(t.Name)).ToList();
        var mapped = DependenciesFirst(await MapAsync(projectId, tables, source.TargetSchema, ct, rename));

        var results = new List<ImportTableResult>();
        foreach (var m in mapped)
        {
            if (m.Problem is not null)
            {
                results.Add(new ImportTableResult(m.Name, false, 0, 0, m.Rows.Count + m.BadRows, [m.Problem]));
                continue;
            }

            var created = false;
            if (m.Existing is null)
            {
                try
                {
                    await admin.CreateCollectionAsync(owner, projectId, m.Name, $"Imported from {label} ({m.Source.Name}).", m.Fields, ct);
                }
                catch (ApiError e)
                {
                    results.Add(new ImportTableResult(m.Name, false, 0, 0, m.Rows.Count + m.BadRows, [e.Message]));
                    continue;
                }

                created = true;
            }

            int inserted = 0, already = 0, failed = m.BadRows;
            var errors = new List<string>(m.RowErrors);
            var seen = new HashSet<string>(StringComparer.Ordinal);

            foreach (var chunk in m.Rows.Chunk(ChunkSize))
            {
                var (i, a, f) = await writer.WriteAsync(projectId, async scope =>
                {
                    int ins = 0, alr = 0, fail = 0;
                    var collection = await scope.TableAsync(m.Name, ct)
                        ?? throw new ApiError(409, "conflict", $"Table '{m.Name}' disappeared during the import.");
                    foreach (var (id, data) in chunk)
                    {
                        if (id is not null && !seen.Add(id))
                        {
                            fail++;
                            if (errors.Count < 10) errors.Add($"Row id '{id}' appears more than once in the source.");
                            continue;
                        }

                        var req = new ChangeRequest(m.Name, "create", id, data, null, null);
                        var (plan, error) = await RecordService.PlanAsync(scope, collection, req, ct, checkReferences: false);
                        switch (error)
                        {
                            case null:
                                RecordService.Apply(scope, owner.Actor, collection, "create", plan!, via: $"Imported from {label}");
                                ins++;
                                break;
                            case WriteOutcome.Conflict:
                                alr++;
                                break;
                            case WriteOutcome.Invalid inv:
                                fail++;
                                if (errors.Count < 10) errors.Add($"{id ?? "row"}: {string.Join(" ", inv.Errors)}");
                                break;
                            default:
                                fail++;
                                break;
                        }
                    }

                    return (ins, alr, fail);
                }, ct);
                inserted += i;
                already += a;
                failed += f;
            }

            results.Add(new ImportTableResult(m.Name, created, inserted, already, failed, errors));
        }

        var total = results.Sum(r => r.Inserted);
        await writer.WriteAsync(projectId, scope =>
        {
            scope.Audit(owner.Actor, "import.completed", detail:
                $"From {label}: {total} rows into {string.Join(", ", results.Select(r => $"{r.Name} ({r.Inserted})"))}");
            return Task.FromResult(true);
        }, ct);

        return new ImportResult(results, total, label, kept);
    }

    public static string SourcePrefix(string projectId) => $"lake/{projectId}/bronze/imports/";

    private async Task<KeptSource> KeepSourceAsync(Principal owner, string projectId, ImportSource source, List<SourceTable> tables, string label, CancellationToken ct)
    {
        var id = Ids.New("imp");
        var kind = source.Kind.ToLowerInvariant();
        // A live database is kept as what was read from it (never its connection string).
        var bytes = kind is "sql" or "csv"
            ? Encoding.UTF8.GetBytes(source.Text ?? "")
            : Encoding.UTF8.GetBytes(System.Text.Json.JsonSerializer.Serialize(new
            {
                engine = source.Engine, schema = source.Schema,
                tables = tables.Select(t => new { t.Name, columns = t.Columns.Select(c => new { c.Name, c.Type }), t.TotalRows, rows = t.Rows }),
            }, Json.Web));
        var ext = kind switch { "sql" => "sql", "csv" => "csv", _ => "json" };
        var key = $"{SourcePrefix(projectId)}{id}.{ext}";
        var sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        using (var content = new MemoryStream(bytes)) await blobs.WriteAsync(key, content, ext == "json" ? "application/json" : "text/plain", ct);

        var kept = new KeptSource(id, kind, label, key, sha, bytes.Length, Clock.Now());
        await writer.WriteAsync(projectId, scope =>
        {
            scope.Audit(owner.Actor, "import.source_kept", detail: $"{label}: {bytes.Length:N0} bytes, sha256 {sha}", after: Json.Write(kept));
            return Task.FromResult(true);
        }, ct);
        return kept;
    }

    public async Task<IReadOnlyList<KeptSource>> SourcesAsync(string projectId, CancellationToken ct) =>
        (await db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.Action == "import.source_kept")
            .OrderByDescending(e => e.Seq).Select(e => e.AfterJson!).ToListAsync(ct))
        .Select(Json.Read<KeptSource>).ToList();

    /// <summary>The kept source, checked against the hash in the audit log before it is handed out.</summary>
    public async Task<(KeptSource Source, byte[] Bytes)> OpenSourceAsync(string projectId, string id, CancellationToken ct)
    {
        var kept = (await SourcesAsync(projectId, ct)).FirstOrDefault(k => k.Id == id)
                   ?? throw new ApiError(404, "not_found", $"No kept import source '{id}'.");
        await using var stream = await blobs.OpenReadAsync(kept.Key, ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        var bytes = buffer.ToArray();
        if (Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)) != kept.Sha256)
            throw new ApiError(409, "tampered", $"The kept source of {id} no longer matches the SHA-256 recorded in the audit log.");
        return (kept, bytes);
    }

    /// <summary>Orders tables so that each one comes after the tables it references (cycles keep their original order).</summary>
    private static List<Mapped> DependenciesFirst(List<Mapped> tables)
    {
        var byName = tables.ToDictionary(t => t.Name, StringComparer.Ordinal);
        var done = new HashSet<string>(StringComparer.Ordinal);
        var visiting = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<Mapped>();

        void Visit(Mapped t)
        {
            if (done.Contains(t.Name) || !visiting.Add(t.Name)) return;
            foreach (var target in t.Fields.Select(f => f.References).OfType<string>())
                if (target != t.Name && byName.TryGetValue(target, out var dep)) Visit(dep);
            visiting.Remove(t.Name);
            if (done.Add(t.Name)) ordered.Add(t);
        }

        foreach (var t in tables) Visit(t);
        return ordered;
    }

    private static void RequireOwner(Principal p)
    {
        if (!p.IsOwner) throw new ApiError(403, "forbidden", "Only an owner can import data.");
    }

    private async Task<(List<SourceTable> Tables, IReadOnlyList<string> Skipped, IReadOnlyList<string> Warnings, string Label)> ReadAsync(
        ImportSource s, CancellationToken ct)
    {
        switch (s.Kind?.ToLowerInvariant())
        {
            case "sql":
                if (string.IsNullOrWhiteSpace(s.Text)) throw new ApiError(422, "invalid", "Paste or open a SQL script.");
                var parsed = SqlScriptParser.Parse(s.Text, MaxRows);
                if (parsed.Tables.Count == 0) throw new ApiError(422, "invalid", "No CREATE TABLE, INSERT or COPY statements found in that script.");
                return (parsed.Tables.ToList(), parsed.Skipped, parsed.Warnings, "a SQL script");

            case "csv":
                if (string.IsNullOrWhiteSpace(s.Text)) throw new ApiError(422, "invalid", "Open a CSV file.");
                var name = string.IsNullOrWhiteSpace(s.TableName) ? "imported" : s.TableName;
                var csv = CsvParser.Parse(s.Text, name, MaxRows);
                if (csv.Columns.Count == 0) throw new ApiError(422, "invalid", "That file has no header row.");
                return ([csv], [], [], $"{name}.csv");

            case "database":
                var limit = Math.Clamp(s.RowLimit ?? 10_000, 1, MaxRows);
                var tables = await LiveDatabase.ReadAsync(s.Engine ?? "", s.ConnectionString ?? "", s.Schema, limit, options.Value, ct);
                var warnings = tables.Where(t => t.TotalRows > t.Rows.Count)
                    .Select(t => $"{t.Name} has {t.TotalRows:N0} rows; only the first {t.Rows.Count:N0} are read (raise the row limit to take more).")
                    .ToList();
                return (tables, [], warnings, $"a {s.Engine} database");

            default:
                throw new ApiError(422, "invalid", "Kind must be sql, csv or database.");
        }
    }

    private async Task<List<Mapped>> MapAsync(
        string projectId, List<SourceTable> tables, string? targetSchema, CancellationToken ct, IReadOnlyDictionary<string, string>? rename = null)
    {
        var prefix = "";
        if (!string.IsNullOrWhiteSpace(targetSchema) && targetSchema.Trim() != "public")
        {
            var schema = targetSchema.Trim().ToLowerInvariant();
            if (!SchemaValidator.IsValidName(schema)) throw new ApiError(422, "invalid", "Schema names are lower snake_case.");
            prefix = schema + ".";
        }

        var existing = await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).ToDictionaryAsync(c => c.Name, ct);
        var takenTargets = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Mapped>();
        var targetOf = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in tables)
        {
            var n = rename is not null && rename.TryGetValue(t.Name, out var r) && !string.IsNullOrWhiteSpace(r)
                ? r.Trim()
                : prefix + TypeMap.Name(t.Name);
            if (!takenTargets.Add(n)) n = prefix + TypeMap.Name(t.Name, takenTargets);
            targetOf[t.Name] = n;
        }

        foreach (var t in tables)
        {
            var name = targetOf[t.Name];

            // Fields: one per column, named safely, typed from the source (or guessed from the values).
            var fieldNames = new HashSet<string>(StringComparer.Ordinal);
            var fields = new List<FieldDef>();
            var columnIndex = new List<int>();
            var notes = new List<string>();
            var renamed = new List<string>();
            for (var i = 0; i < t.Columns.Count; i++)
            {
                var c = t.Columns[i];
                var type = TypeMap.FromSql(c.Type);
                if (type.Length == 0) type = TypeMap.Infer(t.Rows.Select(row => row[i]));
                var allValues = t.Rows.Select(row => row[i]).Where(v => v is not null).Select(v => v!.ToString()!).ToList();

                var fieldName = TypeMap.Name(c.Name, fieldNames);
                if (fieldName != c.Name) renamed.Add($"{c.Name} → {fieldName}");

                // Allowed values come from an enum or CHECK, but only if the data actually keeps to them.
                string[]? values = null;
                if (c.Values is { Count: > 0 } && type == "string")
                {
                    var outside = allValues.Where(v => !c.Values.Contains(v)).Distinct().Take(3).ToList();
                    if (outside.Count == 0) values = c.Values.ToArray();
                    else notes.Add($"{fieldName} is plain text, not a list of allowed values: the data also has {string.Join(", ", outside.Select(v => $"'{v}'"))}.");
                }

                // Required only where the source said so and every row has a value.
                var required = !c.Nullable && t.Rows.All(row => row[i] is not null) && t.Rows.Count > 0;

                // A foreign key becomes a reference, if the table it points at comes along or is already here.
                string? references = null;
                if (c.References is not null && type is "string" or "integer")
                {
                    references = targetOf.TryGetValue(c.References, out var tn) ? tn
                        : existing.ContainsKey(prefix + TypeMap.Name(c.References)) ? prefix + TypeMap.Name(c.References)
                        : existing.ContainsKey(TypeMap.Name(c.References)) ? TypeMap.Name(c.References) : null;
                    notes.Add(references is null
                        ? $"{fieldName} pointed at {c.References}, which is not part of this import; it is kept as a plain value."
                        : $"{fieldName} references {references}.");
                }

                fields.Add(new FieldDef(fieldName, type, required, values, c.Type.Length > 0 ? $"From {c.Type}" : null, references));
                columnIndex.Add(i);
            }

            if (renamed.Count > 0) notes.Insert(0, $"Renamed: {string.Join(", ", renamed)}.");

            if (t.Warnings.Contains("foreign keys") || t.Warnings.Contains("expressions"))
                notes.Add(t.Warnings.Contains("foreign keys") ? "Foreign keys over several columns become plain values." : "SQL expressions become empty.");
            if (t.Warnings.Contains("extra cells")) notes.Add("Some lines had more cells than the header; extras were dropped.");

            // The record id: a one-column primary key, else a column named id, else a new id per row.
            int? idIndex = null;
            string? idColumn = null;
            // idColumn is reported as the field's (renamed) name, so the preview can mark it.
            if (t.PrimaryKey.Count == 1 && t.Columns.FindIndex(c => string.Equals(c.Name, t.PrimaryKey[0], StringComparison.OrdinalIgnoreCase)) is >= 0 and var pk)
                (idIndex, idColumn) = (pk, fields[pk].Name);
            else if (t.Columns.FindIndex(c => string.Equals(c.Name, "id", StringComparison.OrdinalIgnoreCase)) is >= 0 and var idc)
                (idIndex, idColumn) = (idc, fields[idc].Name);
            else if (t.PrimaryKey.Count > 1)
            {
                idColumn = string.Join("+", t.PrimaryKey);
                notes.Add($"Rows get ids made from {string.Join(", ", t.PrimaryKey)}.");
            }

            var m = new Mapped { Source = t, Name = name, Fields = fields, ColumnIndex = columnIndex, IdColumn = idColumn, IdIndex = idIndex };
            m.Notes.AddRange(notes);

            if (!SchemaValidator.IsCollectionName(name))
                m.Problem = $"'{name}' is not a valid table name.";
            else if (fields.Count == 0)
                m.Problem = "No columns.";
            else if (existing.TryGetValue(name, out var have))
            {
                m.Existing = have;
                var haveFields = Json.Read<List<FieldDef>>(have.FieldsJson).ToDictionary(f => f.Name);
                var missing = fields.Where(f => !haveFields.ContainsKey(f.Name)).Select(f => f.Name).ToList();
                var clash = fields.Where(f => haveFields.TryGetValue(f.Name, out var hf) && hf.Type != f.Type).Select(f => f.Name).ToList();
                if (missing.Count > 0 || clash.Count > 0)
                    m.Problem = $"A table named '{name}' already exists with different columns" +
                                (missing.Count > 0 ? $" (it has no {string.Join(", ", missing)})" : "") +
                                (clash.Count > 0 ? $" (types differ for {string.Join(", ", clash)})" : "") + ". Import it under another name.";
                else
                    m.Notes.Add("Adds rows to the existing table; rows whose id is already there are left alone.");
            }

            // Convert every row now, so the preview shows exactly what will be written.
            foreach (var row in t.Rows)
            {
                var data = new JsonObject();
                string? error = null;
                for (var f = 0; f < fields.Count; f++)
                {
                    try
                    {
                        var v = TypeMap.Convert(row[columnIndex[f]], fields[f].Type);
                        if (v is not null) data[fields[f].Name] = v;
                    }
                    catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
                    {
                        error = $"{fields[f].Name}: {e.Message}";
                        break;
                    }
                }

                string? id = null;
                if (idIndex is { } ix) id = row[ix] is { } idv ? Convert.ToString(idv, System.Globalization.CultureInfo.InvariantCulture) : null;
                else if (t.PrimaryKey.Count > 1)
                {
                    var parts = t.PrimaryKey.Select(k => t.Columns.FindIndex(c => string.Equals(c.Name, k, StringComparison.OrdinalIgnoreCase)))
                        .Select(k => k >= 0 ? Convert.ToString(row[k], System.Globalization.CultureInfo.InvariantCulture) : "");
                    id = string.Join(":", parts);
                }

                if (error is null)
                {
                    var problems = SchemaValidator.Validate(fields, data);
                    if (problems.Count > 0) error = string.Join(" ", problems);
                }

                if (error is null) m.Rows.Add((string.IsNullOrEmpty(id) ? null : id, data));
                else
                {
                    m.BadRows++;
                    if (m.RowErrors.Count < 10) m.RowErrors.Add($"{id ?? $"row {m.Rows.Count + m.BadRows}"}: {error}");
                }
            }

            result.Add(m);
        }

        return result;
    }
}
