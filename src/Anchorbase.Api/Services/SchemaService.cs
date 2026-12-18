using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Gold;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Silver;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Services;

/// <summary>A change to one field. Leave a property out to keep it as it is.</summary>
public sealed record FieldChange(
    string? Name = null, string? Type = null, bool? Required = null, string[]? Values = null, string? Description = null,
    string? References = null, bool? ClearValues = null, bool? ClearReferences = null, int? Dimensions = null,
    bool? Unique = null, System.Text.Json.Nodes.JsonNode? Default = null, bool? ClearDefault = null,
    decimal? Min = null, decimal? Max = null, int? MinLength = null, int? MaxLength = null, string? Pattern = null, bool? ClearChecks = null,
    string? OnDelete = null);

public sealed record TableChange(string? Name = null, string? Description = null);

/// <summary>
/// Changing tables after they are made, like ALTER TABLE: add, rename, change and drop fields; rename and drop tables.
/// Each change is one write under the project's lock, recorded in the audit log with the definition before and after.
/// Existing rows are checked first (a field cannot become required while rows lack it), rewritten where the change
/// needs it (a renamed or dropped field), and silver, indexes, gold tables, grants and webhooks follow along.
/// Project admins only; agents cannot change the schema.
/// </summary>
public sealed class SchemaService(
    AnchorDb db, ProjectWriter writer, AdminService admin, Regions.ControlPlane directory, SilverService silver,
    Microsoft.Extensions.Options.IOptions<AnchorOptions> options)
{
    /// <summary>Type changes that leave every stored value valid, so no row needs rewriting.</summary>
    private static readonly HashSet<(string From, string To)> Widening =
    [
        ("integer", "number"), ("date", "string"), ("datetime", "string"), ("date", "datetime"),
        ("string", "json"), ("number", "json"), ("integer", "json"), ("boolean", "json"), ("date", "json"), ("datetime", "json"),
    ];

    private static void RequireOwner(Principal p)
    {
        if (!p.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can change tables.");
    }

    private static async Task<(CollectionDef Def, List<FieldDef> Fields)> LoadAsync(WriteScope scope, string table, CancellationToken ct)
    {
        var def = await scope.Db.Collections.SingleOrDefaultAsync(c => c.ProjectId == scope.Project.Id && c.Name == table, ct)
                  ?? throw new ApiError(404, "not_found", $"No table '{table}'.");
        return (def, Json.Read<List<FieldDef>>(def.FieldsJson));
    }

    private static void Check(string table, IReadOnlyList<FieldDef> fields)
    {
        var errors = SchemaValidator.ValidateDefinition(fields);
        if (errors.Count > 0) throw new ApiError(422, "invalid", string.Join(" ", errors));
    }

    private static void Save(WriteScope scope, CollectionDef def, List<FieldDef> fields)
    {
        def.FieldsJson = Json.Write(fields);
        scope.ForgetTables();
    }

    // ---------------------------------------------------------------- Rows: checks and rewrites, on either database

    private static bool Pg(AnchorDb d) => d.Database.IsNpgsql();

    private static string Path(string field) => $"$.\"{field}\"";

    private static Task<long> CountAsync(AnchorDb d, string sql, object[] args, CancellationToken ct) =>
        d.Database.SqlQueryRaw<long>(sql, args).SingleAsync(ct);

    private static Task<long> MissingAsync(AnchorDb d, string project, string table, string field, CancellationToken ct) => Pg(d)
        ? CountAsync(d, """SELECT count(*) AS "Value" FROM "Records" WHERE "ProjectId" = {0} AND "Collection" = {1} AND NOT "Deleted" AND ("DataJson" -> {2} IS NULL OR "DataJson" -> {2} = 'null'::jsonb)""", [project, table, field], ct)
        : CountAsync(d, """SELECT count(*) AS "Value" FROM "Records" WHERE "ProjectId" = {0} AND "Collection" = {1} AND NOT "Deleted" AND (json_type("DataJson", {2}) IS NULL OR json_type("DataJson", {2}) = 'null')""", [project, table, Path(field)], ct);

    private static Task<long> PresentAsync(AnchorDb d, string project, string table, string field, CancellationToken ct) => Pg(d)
        ? CountAsync(d, """SELECT count(*) AS "Value" FROM "Records" WHERE "ProjectId" = {0} AND "Collection" = {1} AND NOT "Deleted" AND "DataJson" -> {2} IS NOT NULL AND "DataJson" -> {2} <> 'null'::jsonb""", [project, table, field], ct)
        : CountAsync(d, """SELECT count(*) AS "Value" FROM "Records" WHERE "ProjectId" = {0} AND "Collection" = {1} AND NOT "Deleted" AND json_type("DataJson", {2}) IS NOT NULL AND json_type("DataJson", {2}) <> 'null'""", [project, table, Path(field)], ct);

    private static Task<long> OutsideValuesAsync(AnchorDb d, string project, string table, string field, string[] values, CancellationToken ct)
    {
        if (Pg(d))
            return CountAsync(d, """SELECT count(*) AS "Value" FROM "Records" WHERE "ProjectId" = {0} AND "Collection" = {1} AND NOT "Deleted" AND "DataJson" ->> {2} IS NOT NULL AND NOT ("DataJson" ->> {2} = ANY({3}))""", [project, table, field, values], ct);
        var list = values.Length == 0 ? "NULL" : string.Join(", ", values.Select((_, i) => "{" + (i + 3) + "}"));
        var sql = "SELECT count(*) AS \"Value\" FROM \"Records\" WHERE \"ProjectId\" = {0} AND \"Collection\" = {1} AND NOT \"Deleted\" " +
                  "AND json_extract(\"DataJson\", {2}) IS NOT NULL AND json_extract(\"DataJson\", {2}) NOT IN (" + list + ")";
        return CountAsync(d, sql, [project, table, Path(field), .. values], ct);
    }

    private static Task<long> DanglingAsync(AnchorDb d, string project, string table, string field, string target, CancellationToken ct) => Pg(d)
        ? CountAsync(d, """SELECT count(*) AS "Value" FROM "Records" r WHERE r."ProjectId" = {0} AND r."Collection" = {1} AND NOT r."Deleted" AND r."DataJson" ->> {2} IS NOT NULL AND NOT EXISTS (SELECT 1 FROM "Records" t WHERE t."ProjectId" = r."ProjectId" AND t."Collection" = {3} AND t."Id" = r."DataJson" ->> {2} AND NOT t."Deleted")""", [project, table, field, target], ct)
        : CountAsync(d, """SELECT count(*) AS "Value" FROM "Records" r WHERE r."ProjectId" = {0} AND r."Collection" = {1} AND NOT r."Deleted" AND json_extract(r."DataJson", {2}) IS NOT NULL AND NOT EXISTS (SELECT 1 FROM "Records" t WHERE t."ProjectId" = r."ProjectId" AND t."Collection" = {3} AND t."Id" = CAST(json_extract(r."DataJson", {2}) AS TEXT) AND NOT t."Deleted")""", [project, table, Path(field), target], ct);

    private static async Task<int> WithLongTimeoutAsync(AnchorDb d, Func<Task<int>> run)
    {
        var previous = d.Database.GetCommandTimeout();
        d.Database.SetCommandTimeout(0); // Rewriting millions of rows takes as long as it takes.
        try { return await run(); }
        finally { d.Database.SetCommandTimeout(previous); }
    }

    private static Task<int> RemoveFieldFromRowsAsync(AnchorDb d, string project, string table, string field, CancellationToken ct) =>
        WithLongTimeoutAsync(d, () => Pg(d)
            ? d.Database.ExecuteSqlRawAsync("""UPDATE "Records" SET "DataJson" = "DataJson" - {2} WHERE "ProjectId" = {0} AND "Collection" = {1} AND "DataJson" -> {2} IS NOT NULL""", [project, table, field], ct)
            : d.Database.ExecuteSqlRawAsync("""UPDATE "Records" SET "DataJson" = json_remove("DataJson", {2}) WHERE "ProjectId" = {0} AND "Collection" = {1} AND json_type("DataJson", {2}) IS NOT NULL""", [project, table, Path(field)], ct));

    private static Task<int> RenameFieldInRowsAsync(AnchorDb d, string project, string table, string from, string to, CancellationToken ct) =>
        WithLongTimeoutAsync(d, () => Pg(d)
            ? d.Database.ExecuteSqlRawAsync("""UPDATE "Records" SET "DataJson" = ("DataJson" - {2}) || jsonb_build_object({3}::text, "DataJson" -> {2}) WHERE "ProjectId" = {0} AND "Collection" = {1} AND "DataJson" -> {2} IS NOT NULL""", [project, table, from, to], ct)
            : d.Database.ExecuteSqlRawAsync("""UPDATE "Records" SET "DataJson" = json_set(json_remove("DataJson", {2}), {3}, json("DataJson" -> {2})) WHERE "ProjectId" = {0} AND "Collection" = {1} AND json_type("DataJson", {2}) IS NOT NULL""", [project, table, Path(from), Path(to)], ct));

    /// <summary>The first row whose value of the field would fail its new checks, said for a person; or null.</summary>
    private static async Task<string?> BreakingCheckAsync(AnchorDb d, string project, string table, string field, FieldDef updated, CancellationToken ct)
    {
        var values = Pg(d)
            ? d.Database.SqlQueryRaw<string>("""SELECT ("DataJson" -> {2})::text AS "Value" FROM "Records" WHERE "ProjectId" = {0} AND "Collection" = {1} AND NOT "Deleted" AND "DataJson" -> {2} IS NOT NULL""", project, table, field)
            : d.Database.SqlQueryRaw<string>("""SELECT json_quote(json_extract("DataJson", {2})) AS "Value" FROM "Records" WHERE "ProjectId" = {0} AND "Collection" = {1} AND NOT "Deleted" AND json_type("DataJson", {2}) IS NOT NULL""", project, table, Path(field));
        await foreach (var raw in values.AsAsyncEnumerable().WithCancellation(ct))
            if (JsonNode.Parse(raw) is { } v && Constraints.ValueProblem(updated, v) is { } problem)
                return $"A row already breaks the new check: {problem} ({raw}). Change those rows first.";
        return null;
    }

    // ---------------------------------------------------------------- Gold tables that use a field

    private static IEnumerable<string> FieldsUsed(GoldDefinition g) =>
        (g.GroupBy ?? []).Concat(g.Bucket is null ? [] : [g.Bucket.Field]).Concat(g.Where?.Keys ?? Enumerable.Empty<string>())
        .Concat(g.Measures.Select(m => m.Field).OfType<string>());

    private static async Task<List<GoldView>> GoldOnAsync(WriteScope scope, string table, CancellationToken ct) =>
        await scope.Db.GoldViews.Where(v => v.ProjectId == scope.Project.Id && v.Source == table).ToListAsync(ct);

    /// <summary>Makes a gold table build again from the rows at the next read or refresh.</summary>
    private static async Task RebuildLaterAsync(WriteScope scope, GoldView v, CancellationToken ct)
    {
        await scope.Db.GoldRows.Where(r => r.ProjectId == v.ProjectId && r.View == v.Name).ExecuteDeleteAsync(ct);
        v.LastSeq = 0;
        v.LastHash = AuditChain.Genesis;
        v.Rows = 0;
        v.BuiltAt = null;
    }

    // ---------------------------------------------------------------- Fields

    public async Task<CollectionDto> AddFieldAsync(Principal owner, string projectId, string table, FieldDef field, CancellationToken ct)
    {
        RequireOwner(owner);
        return await writer.WriteAsync(projectId, async scope =>
        {
            var (def, fields) = await LoadAsync(scope, table, ct);
            if (fields.Any(f => f.Name == field.Name)) throw new ApiError(409, "exists", $"'{table}' already has a field '{field.Name}'.");
            fields.Add(field);
            Check(table, fields);
            if (field.Required && await scope.Db.Records.AnyAsync(r => r.ProjectId == projectId && r.Collection == table && !r.Deleted, ct))
                throw new ApiError(409, "rows_lack_it", $"'{table}' has rows, and none of them has '{field.Name}' yet. Add it as optional, fill it in, then make it required.");
            if (field.References is { } target && target != table && await RecordService.FindCollectionAsync(scope.Db, projectId, target, ct) is null)
                throw new ApiError(422, "invalid", $"There is no table '{target}' to reference.");

            Save(scope, def, fields);
            if (scope.Project.SilverSchema is { } schema)
                scope.Sql($"ALTER TABLE {SilverService.Quote(schema)}.{SilverService.Quote(SilverService.TableFor(table))} ADD COLUMN IF NOT EXISTS {SilverService.Quote(field.Name)} {SilverService.SqlType(field)};");
            scope.Audit(owner.Actor, "field.added", table, field.Name, after: Json.Write(field));
            return CollectionDto.From(def);
        }, ct);
    }

    public async Task<CollectionDto> ChangeFieldAsync(Principal owner, string projectId, string table, string fieldName, FieldChange change, CancellationToken ct)
    {
        RequireOwner(owner);
        var indexesToRebuild = new List<IndexDef>();
        var dto = await writer.WriteAsync(projectId, async scope =>
        {
            var (def, fields) = await LoadAsync(scope, table, ct);
            var at = fields.FindIndex(f => f.Name == fieldName);
            if (at < 0) throw new ApiError(404, "not_found", $"'{table}' has no field '{fieldName}'.");
            var old = fields[at];
            var updated = old with
            {
                Name = change.Name?.Trim() ?? old.Name,
                Type = change.Type?.Trim().ToLowerInvariant() ?? old.Type,
                Required = change.Required ?? old.Required,
                Values = change.ClearValues == true ? null : change.Values ?? old.Values,
                Description = change.Description ?? old.Description,
                References = change.ClearReferences == true ? null : change.References ?? old.References,
                Dimensions = change.Dimensions ?? old.Dimensions,
                Unique = change.Unique ?? old.Unique,
                Default = change.ClearDefault == true ? null : change.Default ?? old.Default,
                Min = change.ClearChecks == true ? null : change.Min ?? old.Min,
                Max = change.ClearChecks == true ? null : change.Max ?? old.Max,
                MinLength = change.ClearChecks == true ? null : change.MinLength ?? old.MinLength,
                MaxLength = change.ClearChecks == true ? null : change.MaxLength ?? old.MaxLength,
                Pattern = change.ClearChecks == true ? null : change.Pattern ?? old.Pattern,
                OnDelete = change.ClearReferences == true ? null : change.OnDelete is { } rule ? (rule == "" ? null : rule) : old.OnDelete,
            };
            if (updated == old && JsonNode.DeepEquals(updated.Default, old.Default)) return CollectionDto.From(def);
            fields[at] = updated;
            Check(table, fields);
            var project = scope.Project.Id;
            var renamed = updated.Name != old.Name;
            var retyped = updated.Type != old.Type || (updated.Type == "vector" && updated.Dimensions != old.Dimensions);
            if (renamed && fields.Count(f => f.Name == updated.Name) > 1) throw new ApiError(409, "exists", $"'{table}' already has a field '{updated.Name}'.");

            // Check the rows before changing anything.
            if (retyped && !Widening.Contains((old.Type, updated.Type)) && await PresentAsync(scope.Db, project, table, old.Name, ct) is var set and > 0)
                throw new ApiError(409, "rows_have_it", $"{set:N0} rows have a value in '{old.Name}', which would not be a valid {updated.Type}. " +
                                                        "Only widening changes (integer to number, date to string or datetime, anything to json) keep existing values.");
            if (updated.Required && !old.Required && await MissingAsync(scope.Db, project, table, old.Name, ct) is var missing and > 0)
                throw new ApiError(409, "rows_lack_it", $"{missing:N0} rows have no '{old.Name}'. Fill them in before making it required.");
            if (updated.Values is { Length: > 0 } values && !(old.Values ?? []).ToHashSet().IsSubsetOf(values)
                && await OutsideValuesAsync(scope.Db, project, table, old.Name, values, ct) is var outside and > 0)
                throw new ApiError(409, "rows_outside", $"{outside:N0} rows have a '{old.Name}' that is not one of: {string.Join(", ", values)}.");
            // A new constraint must already hold for the rows there.
            if (updated.Unique && !old.Unique && await Constraints.DuplicateAsync(scope.Db, project, table, [old.Name], ct) is { } dup)
                throw new ApiError(409, "duplicates", $"More than one row has '{old.Name}' = {dup}. Make them different before making it unique.");
            if ((updated.Min, updated.Max, updated.MinLength, updated.MaxLength, updated.Pattern) != (old.Min, old.Max, old.MinLength, old.MaxLength, old.Pattern)
                && await BreakingCheckAsync(scope.Db, project, table, old.Name, updated, ct) is { } breaking)
                throw new ApiError(409, "rows_outside", breaking);
            if (updated.References is { } target && target != old.References)
            {
                if (target != table && await RecordService.FindCollectionAsync(scope.Db, project, target, ct) is null)
                    throw new ApiError(422, "invalid", $"There is no table '{target}' to reference.");
                if (await DanglingAsync(scope.Db, project, table, old.Name, target, ct) is var dangling and > 0)
                    throw new ApiError(409, "dangling", $"{dangling:N0} rows have a '{old.Name}' that is not an id in '{target}'.");
            }

            var gold = (await GoldOnAsync(scope, table, ct)).Where(v => FieldsUsed(Json.Read<GoldDefinition>(v.DefinitionJson)).Contains(old.Name)).ToList();
            if (retyped)
            {
                foreach (var v in gold)
                {
                    var g = Json.Read<GoldDefinition>(v.DefinitionJson);
                    if (g.Measures.Any(m => m.Field == old.Name && m.Op is "sum" or "avg") && updated.Type is not ("number" or "integer"))
                        throw new ApiError(409, "used_by_gold", $"Gold table '{v.Name}' adds up '{old.Name}', so it must stay a number. Drop or redefine that gold table first.");
                }
            }

            // Then change: rows, definition, silver, gold, indexes.
            if (renamed) await RenameFieldInRowsAsync(scope.Db, project, table, old.Name, updated.Name, ct);
            Save(scope, def, fields);

            if (scope.Project.SilverSchema is { } schema)
            {
                var t = $"{SilverService.Quote(schema)}.{SilverService.Quote(SilverService.TableFor(table))}";
                var col = SilverService.Quote(updated.Name);
                if (renamed) scope.Sql($"ALTER TABLE {t} RENAME COLUMN {SilverService.Quote(old.Name)} TO {col};");
                if (retyped)
                {
                    // Filled again from the rows, so silver holds exactly what a fresh copy would.
                    var value = updated.Type == "json" ? $"r.\"DataJson\" -> {SilverService.Literal(updated.Name)}"
                        : $"(r.\"DataJson\" ->> {SilverService.Literal(updated.Name)})::{SilverService.SqlType(updated)}";
                    scope.Sql($"ALTER TABLE {t} DROP COLUMN IF EXISTS {col}; ALTER TABLE {t} ADD COLUMN {col} {SilverService.SqlType(updated)}; " +
                              $"UPDATE {t} AS s SET {col} = {value} FROM \"Records\" r WHERE r.\"ProjectId\" = {{0}} AND r.\"Collection\" = {{1}} AND r.\"Id\" = s.\"_id\";",
                        project, table);
                }
            }

            foreach (var v in gold)
            {
                if (renamed) v.DefinitionJson = Json.Write(RenameIn(Json.Read<GoldDefinition>(v.DefinitionJson), old.Name, updated.Name));
                await RebuildLaterAsync(scope, v, ct);
            }

            if (renamed)
            {
                var indexes = string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson);
                indexesToRebuild.AddRange(indexes.Where(i => i.Fields.Contains(old.Name)));
                def.IndexesJson = Json.Write(indexes.Where(i => !i.Fields.Contains(old.Name)).ToList());
            }

            scope.Audit(owner.Actor, "field.changed", table, updated.Name, before: Json.Write(old), after: Json.Write(updated),
                detail: renamed ? $"renamed from {old.Name}" : null);
            return CollectionDto.From(def);
        }, ct);

        // Indexes are built outside the write (CONCURRENTLY), on the field's new name.
        foreach (var index in indexesToRebuild)
        {
            await admin.DropPhysicalIndexAsync(projectId, table, index.Name, ct);
            await admin.CreateIndexAsync(owner, projectId, table, [.. index.Fields.Select(f => f == fieldName ? change.Name!.Trim() : f)], ct);
        }

        return indexesToRebuild.Count == 0 ? dto : (await admin.ListCollectionsAsync(owner, projectId, ct)).Single(c => c.Name == table);
    }

    private static GoldDefinition RenameIn(GoldDefinition g, string from, string to)
    {
        string R(string f) => f == from ? to : f;
        return g with
        {
            GroupBy = g.GroupBy?.Select(R).ToList(),
            Bucket = g.Bucket is null ? null : g.Bucket with { Field = R(g.Bucket.Field) },
            Where = g.Where?.ToDictionary(kv => R(kv.Key), kv => kv.Value),
            Measures = g.Measures.Select(m => m with { Field = m.Field is null ? null : R(m.Field) }).ToList(),
        };
    }

    public async Task<CollectionDto> DropFieldAsync(Principal owner, string projectId, string table, string fieldName, CancellationToken ct)
    {
        RequireOwner(owner);
        var dropped = new List<IndexDef>();
        var dto = await writer.WriteAsync(projectId, async scope =>
        {
            var (def, fields) = await LoadAsync(scope, table, ct);
            var old = fields.FirstOrDefault(f => f.Name == fieldName) ?? throw new ApiError(404, "not_found", $"'{table}' has no field '{fieldName}'.");
            if (fields.Count == 1) throw new ApiError(409, "last_field", "A table needs at least one field. Drop the table instead.");
            var gold = (await GoldOnAsync(scope, table, ct)).FirstOrDefault(v => FieldsUsed(Json.Read<GoldDefinition>(v.DefinitionJson)).Contains(fieldName));
            if (gold is not null) throw new ApiError(409, "used_by_gold", $"Gold table '{gold.Name}' uses '{fieldName}'. Drop or redefine it first.");

            var rows = await RemoveFieldFromRowsAsync(scope.Db, projectId, table, fieldName, ct);
            fields.Remove(old);
            Save(scope, def, fields);
            var indexes = string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson);
            dropped.AddRange(indexes.Where(i => i.Fields.Contains(fieldName)));
            def.IndexesJson = Json.Write(indexes.Where(i => !i.Fields.Contains(fieldName)).ToList());
            if (scope.Project.SilverSchema is { } schema)
                scope.Sql($"ALTER TABLE {SilverService.Quote(schema)}.{SilverService.Quote(SilverService.TableFor(table))} DROP COLUMN IF EXISTS {SilverService.Quote(fieldName)};");
            // Rows' history keeps the old values: as-of reads before this entry still show them.
            scope.Audit(owner.Actor, "field.dropped", table, fieldName, before: Json.Write(old), detail: $"removed from {rows:N0} rows");
            return CollectionDto.From(def);
        }, ct);

        foreach (var index in dropped) await admin.DropPhysicalIndexAsync(projectId, table, index.Name, ct);
        return dto;
    }

    // ---------------------------------------------------------------- Projects

    public async Task<ProjectDto> RenameProjectAsync(Principal owner, string projectId, string? name, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can rename a project.");
        name = name?.Trim() ?? "";
        if (name.Length is 0 or > 100) throw new ApiError(422, "invalid", "A project name is 1 to 100 characters.");
        var dto = await writer.WriteAsync(projectId, scope =>
        {
            var before = scope.Project.Name;
            if (before == name) return Task.FromResult(ProjectDto.From(scope.Project));
            scope.Project.Name = name;
            scope.Audit(owner.Actor, "project.renamed", before: Json.Write(new { name = before }), after: Json.Write(new { name }));
            return Task.FromResult(ProjectDto.From(scope.Project));
        }, ct);
        await directory.RegisterProjectAsync(await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, ct), ct);
        return dto;
    }

    // ---------------------------------------------------------------- Tables

    public async Task<CollectionDto> ChangeTableAsync(Principal owner, string projectId, string table, TableChange change, CancellationToken ct)
    {
        RequireOwner(owner);
        var newName = change.Name?.Trim();
        var rename = newName is not null && newName != table;
        if (rename && !SchemaValidator.IsCollectionName(newName!))
            throw new ApiError(422, "invalid", "Table names are lower snake_case, optionally in a schema: orders or sales.orders.");

        var indexes = new List<IndexDef>();
        var dto = await writer.WriteAsync(projectId, async scope =>
        {
            var (def, _) = await LoadAsync(scope, table, ct);
            if (!rename)
            {
                if (change.Description is not null && change.Description != def.Description)
                {
                    var before = def.Description;
                    def.Description = change.Description;
                    scope.ForgetTables();
                    scope.Audit(owner.Actor, "collection.changed", table, before: Json.Write(new { description = before }), after: Json.Write(new { description = def.Description }), detail: "description");
                }

                return CollectionDto.From(def);
            }

            var to = newName!;
            if (await RecordService.FindCollectionAsync(scope.Db, projectId, to, ct) is not null)
                throw new ApiError(409, "exists", $"A table named '{to}' already exists.");

            // The definition's key is its name: the renamed table is a new row that remembers its old names.
            var renamed = new CollectionDef
            {
                ProjectId = projectId, Name = to, Description = change.Description ?? def.Description, FieldsJson = def.FieldsJson, Pack = def.Pack,
                IndexesJson = "[]", CreatedAt = def.CreatedAt,
                FormerNames = string.Join(',', new[] { def.FormerNames, table }.Where(n => !string.IsNullOrEmpty(n))),
            };
            indexes.AddRange(string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson));
            scope.Db.Collections.Remove(def);
            scope.Db.Collections.Add(renamed);

            var rows = await WithLongTimeoutAsync(scope.Db, () => scope.Db.Records.Where(r => r.ProjectId == projectId && r.Collection == table)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Collection, to), ct));
            await scope.Db.Proposals.Where(p => p.ProjectId == projectId && p.Collection == table && p.Status == ProposalStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Collection, to), ct);

            // Everything that names the table follows: references, gold, webhooks, keys' grants.
            foreach (var other in await scope.Db.Collections.Where(c => c.ProjectId == projectId && c.Name != table).ToListAsync(ct))
            {
                var fields = Json.Read<List<FieldDef>>(other.FieldsJson);
                if (!fields.Any(f => f.References == table)) continue;
                other.FieldsJson = Json.Write(fields.Select(f => f.References == table ? f with { References = to } : f).ToList());
            }

            var selfFields = Json.Read<List<FieldDef>>(renamed.FieldsJson);
            if (selfFields.Any(f => f.References == table))
                renamed.FieldsJson = Json.Write(selfFields.Select(f => f.References == table ? f with { References = to } : f).ToList());

            foreach (var v in await GoldOnAsync(scope, table, ct))
            {
                v.Source = to;
                v.DefinitionJson = Json.Write(Json.Read<GoldDefinition>(v.DefinitionJson) with { Source = to });
                await RebuildLaterAsync(scope, v, ct); // Its audit entries carry the old name: start again from the rows.
            }

            foreach (var w in await scope.Db.Webhooks.Where(w => w.ProjectId == projectId && w.Collections != null).ToListAsync(ct))
            {
                var list = w.Collections!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (list.Contains(table)) w.Collections = string.Join(',', list.Select(c => c == table ? to : c));
            }

            foreach (var k in await scope.Db.ApiKeys.Where(k => k.ProjectId == projectId && k.RevokedAt == null).ToListAsync(ct))
            {
                var grants = Json.Read<List<Grant>>(k.GrantsJson);
                if (grants.Any(g => g.Collection == table))
                    k.GrantsJson = Json.Write(grants.Select(g => g.Collection == table ? g with { Collection = to } : g).ToList());
            }

            if (scope.Project.SilverSchema is { } schema)
                scope.Sql($"ALTER TABLE IF EXISTS {SilverService.Quote(schema)}.{SilverService.Quote(SilverService.TableFor(table))} RENAME TO {SilverService.Quote(SilverService.TableFor(to))};");
            scope.ForgetTables();
            scope.Audit(owner.Actor, "collection.renamed", to, before: Json.Write(new { name = table, description = def.Description }), after: Json.Write(new { name = to, description = renamed.Description }), detail: $"{table} renamed to {to}, {rows:N0} rows");
            return CollectionDto.From(renamed);
        }, ct);

        if (rename)
        {
            // People's custom grants live in the control plane.
            foreach (var m in await directory.Db.ProjectMembers.Where(m => m.ProjectId == projectId).ToListAsync(ct))
            {
                var grants = Json.Read<List<Grant>>(m.GrantsJson);
                if (grants.Any(g => g.Collection == table))
                    m.GrantsJson = Json.Write(grants.Select(g => g.Collection == table ? g with { Collection = newName! } : g).ToList());
            }

            await directory.Db.SaveChangesAsync(ct);
            foreach (var index in indexes)
            {
                await admin.DropPhysicalIndexAsync(projectId, table, index.Name, ct);
                await admin.CreateIndexAsync(owner, projectId, newName!, index.Fields, ct);
            }

            if (indexes.Count > 0) dto = (await admin.ListCollectionsAsync(owner, projectId, ct)).Single(c => c.Name == newName);
        }

        return dto;
    }

    /// <summary>
    /// Drops a table. Its rows are kept, out of reach, for <see cref="AnchorOptions.DroppedTableDays"/> days, so a drop
    /// made by mistake can be undone with <see cref="RestoreTableAsync"/>; after that they are deleted for good.
    /// </summary>
    public async Task<DroppedTableDto> DropTableAsync(Principal owner, string projectId, string table, string? confirm, CancellationToken ct)
    {
        RequireOwner(owner);
        if (confirm != table) throw new ApiError(422, "confirm", $"Dropping a table takes its rows with it. Send confirm={table} to go ahead.");
        var days = Math.Max(0, options.Value.DroppedTableDays);
        var indexes = new List<IndexDef>();
        var kept = await writer.WriteAsync(projectId, async scope =>
        {
            var (def, _) = await LoadAsync(scope, table, ct);
            var referencing = (await scope.Db.Collections.Where(c => c.ProjectId == projectId && c.Name != table).ToListAsync(ct))
                .Where(c => Json.Read<List<FieldDef>>(c.FieldsJson).Any(f => f.References == table)).Select(c => c.Name).ToList();
            if (referencing.Count > 0)
                throw new ApiError(409, "referenced", $"{string.Join(", ", referencing)} reference '{table}'. Drop those fields first.");

            indexes.AddRange(string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson));
            var gold = await GoldOnAsync(scope, table, ct);
            foreach (var v in gold)
            {
                await scope.Db.GoldRows.Where(r => r.ProjectId == projectId && r.View == v.Name).ExecuteDeleteAsync(ct);
                scope.Db.GoldViews.Remove(v);
            }

            // The rows move aside, under a name no table can have: nothing reads or writes them until the table is back.
            var bin = "~" + Guid.NewGuid().ToString("N")[..12];
            var live = await scope.Db.Records.LongCountAsync(r => r.ProjectId == projectId && r.Collection == table && !r.Deleted, ct);
            await WithLongTimeoutAsync(scope.Db, () => scope.Db.Records.Where(r => r.ProjectId == projectId && r.Collection == table)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Collection, bin), ct));
            await scope.Db.Proposals.Where(p => p.ProjectId == projectId && p.Collection == table && p.Status == ProposalStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, ProposalStatus.Rejected)
                    .SetProperty(p => p.DecisionNote, "The table was dropped.").SetProperty(p => p.DecidedAt, Clock.Now()), ct);
            scope.Db.Collections.Remove(def);
            if (scope.Project.SilverSchema is { } schema)
                scope.Sql($"DROP TABLE IF EXISTS {SilverService.Quote(schema)}.{SilverService.Quote(SilverService.TableFor(table))};");
            scope.ForgetTables();

            var now = Clock.Now();
            var row = new DroppedTable
            {
                ProjectId = projectId, Name = bin, Table = table, DefinitionJson = Json.Write(def),
                GoldJson = gold.Count > 0 ? Json.Write(gold) : null, Rows = live, DroppedBy = owner.Actor.Name,
                DroppedAt = now, PurgeAfter = now.AddDays(days),
            };
            scope.Db.DroppedTables.Add(row);
            // The rows' history stays in the audit log, and the check keeps following them under their new name.
            scope.Audit(owner.Actor, "collection.dropped", table, before: def.FieldsJson,
                after: Json.Write(new { name = bin, restorableUntil = row.PurgeAfter, description = def.Description, pack = def.Pack }),
                detail: $"{live:N0} rows" + (days > 0 ? $", restorable until {row.PurgeAfter:d MMM yyyy HH:mm} UTC" : "") +
                        (gold.Count > 0 ? $"; gold tables dropped with it: {string.Join(", ", gold.Select(g => g.Name))}" : ""));
            return row;
        }, ct);

        foreach (var index in indexes) await admin.DropPhysicalIndexAsync(projectId, table, index.Name, ct);
        if (days == 0) await PurgeDroppedAsync(owner.Actor, projectId, kept.Name, ct);
        return DroppedTableDto.From(kept);
    }

    /// <summary>The project's dropped tables that can still be restored, newest first.</summary>
    public async Task<IReadOnlyList<DroppedTableDto>> DroppedTablesAsync(Principal owner, string projectId, CancellationToken ct)
    {
        RequireOwner(owner);
        return (await db.DroppedTables.AsNoTracking().Where(d => d.ProjectId == projectId).ToListAsync(ct))
            .OrderByDescending(d => d.DroppedAt).Select(DroppedTableDto.From).ToList();
    }

    /// <summary>Brings a dropped table back as it was: rows, indexes, silver and gold tables. Under its old name unless one is given.</summary>
    public async Task<CollectionDto> RestoreTableAsync(Principal owner, string projectId, string dropped, string? name, CancellationToken ct)
    {
        RequireOwner(owner);
        var indexes = new List<IndexDef>();
        var dto = await writer.WriteAsync(projectId, async scope =>
        {
            var kept = await scope.Db.DroppedTables.SingleOrDefaultAsync(d => d.ProjectId == projectId && d.Name == dropped, ct)
                       ?? throw new ApiError(404, "not_found", "That dropped table is gone: it was restored or deleted for good.");
            var to = string.IsNullOrWhiteSpace(name) ? kept.Table : name.Trim();
            if (!SchemaValidator.IsCollectionName(to))
                throw new ApiError(422, "invalid", "Table names are lower snake_case, optionally in a schema: orders or sales.orders.");
            if (await RecordService.FindCollectionAsync(scope.Db, projectId, to, ct) is not null)
                throw new ApiError(409, "exists", $"A table named '{to}' exists now. Restore this one under another name.");

            var def = Json.Read<CollectionDef>(kept.DefinitionJson);
            var fields = Json.Read<List<FieldDef>>(def.FieldsJson)
                .Select(f => f.References == kept.Table ? f with { References = to } : f).ToList();
            foreach (var f in fields.Where(f => f.References is not null && f.References != to))
            {
                if (await RecordService.FindCollectionAsync(scope.Db, projectId, f.References!, ct) is null)
                    throw new ApiError(409, "missing_reference", $"'{f.Name}' refers to '{f.References}', which no longer exists. Restore or create '{f.References}' first.");
            }

            var restored = new CollectionDef
            {
                ProjectId = projectId, Name = to, Description = def.Description, FieldsJson = Json.Write(fields), Pack = def.Pack,
                IndexesJson = "[]", CreatedAt = def.CreatedAt,
                FormerNames = to == kept.Table ? def.FormerNames : string.Join(',', new[] { def.FormerNames, kept.Table }.Where(n => !string.IsNullOrEmpty(n))),
            };
            indexes.AddRange(string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson));
            scope.Db.DroppedTables.Remove(kept);
            scope.Db.Collections.Add(restored);
            await WithLongTimeoutAsync(scope.Db, () => scope.Db.Records.Where(r => r.ProjectId == projectId && r.Collection == kept.Name)
                .ExecuteUpdateAsync(u => u.SetProperty(r => r.Collection, to), ct));

            // Gold tables that were built on it come back and build again from the rows; one whose name is taken stays gone.
            var skipped = new List<string>();
            foreach (var v in string.IsNullOrEmpty(kept.GoldJson) ? [] : Json.Read<List<GoldView>>(kept.GoldJson))
            {
                if (await scope.Db.GoldViews.AnyAsync(g => g.ProjectId == projectId && g.Name == v.Name, ct)) { skipped.Add(v.Name); continue; }
                v.Source = to;
                v.DefinitionJson = Json.Write(Json.Read<GoldDefinition>(v.DefinitionJson) with { Source = to });
                v.LastSeq = 0;
                v.LastHash = AuditChain.Genesis;
                v.Rows = 0;
                v.BuiltAt = null;
                scope.Db.GoldViews.Add(v);
            }

            scope.ForgetTables();
            scope.Audit(owner.Actor, "collection.restored", to, before: Json.Write(new { name = kept.Name }), after: Json.Write(new { name = to }),
                detail: $"{kept.Rows:N0} rows, dropped {kept.DroppedAt:d MMM yyyy HH:mm} UTC by {kept.DroppedBy}" +
                        (to != kept.Table ? $"; restored as {to} (was {kept.Table})" : "") +
                        (skipped.Count > 0 ? $"; gold tables not restored, their names are taken: {string.Join(", ", skipped)}" : ""));
            return CollectionDto.From(restored);
        }, ct);

        await silver.RefillTableAsync(projectId, dto.Name, ct);
        foreach (var index in indexes) await admin.CreateIndexAsync(owner, projectId, dto.Name, index.Fields, ct);
        if (indexes.Count > 0) dto = (await admin.ListCollectionsAsync(owner, projectId, ct)).Single(c => c.Name == dto.Name);
        return dto;
    }

    /// <summary>Deletes a dropped table's rows for good: when its time is up, or when an admin asks.</summary>
    public async Task PurgeDroppedAsync(Actor by, string projectId, string dropped, CancellationToken ct)
    {
        await writer.WriteAsync(projectId, async scope =>
        {
            var kept = await scope.Db.DroppedTables.SingleOrDefaultAsync(d => d.ProjectId == projectId && d.Name == dropped, ct);
            if (kept is null) return false;
            var rows = await WithLongTimeoutAsync(scope.Db, () =>
                scope.Db.Records.Where(r => r.ProjectId == projectId && r.Collection == kept.Name).ExecuteDeleteAsync(ct));
            scope.Db.DroppedTables.Remove(kept);
            scope.Audit(by, "collection.purged", kept.Name, before: Json.Write(new { name = kept.Table }),
                detail: $"{kept.Table}, dropped {kept.DroppedAt:d MMM yyyy HH:mm} UTC by {kept.DroppedBy}: {rows:N0} rows deleted for good");
            return true;
        }, ct);
    }

    /// <summary>An admin deleting a dropped table for good before its time is up. The confirmation is the name it had.</summary>
    public async Task PurgeDroppedAsync(Principal owner, string projectId, string dropped, string? confirm, CancellationToken ct)
    {
        RequireOwner(owner);
        var kept = await db.DroppedTables.AsNoTracking().SingleOrDefaultAsync(d => d.ProjectId == projectId && d.Name == dropped, ct)
                   ?? throw new ApiError(404, "not_found", "That dropped table is gone: it was restored or deleted for good.");
        if (confirm != kept.Table) throw new ApiError(422, "confirm", $"This deletes its rows for good. Send confirm={kept.Table} to go ahead.");
        await PurgeDroppedAsync(owner.Actor, projectId, dropped, ct);
    }
}
