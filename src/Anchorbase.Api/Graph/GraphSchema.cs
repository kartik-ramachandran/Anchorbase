using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using GraphQL;
using GraphQL.Resolvers;
using GraphQL.Types;
using GraphQLParser.AST;

namespace Anchorbase.Api.Graph;

/// <summary>What resolvers need from the request: who is asking, in which project, and a per-request cache.</summary>
public sealed class GraphContext(Principal principal, string projectId, IServiceProvider services)
{
    public Principal Principal { get; } = principal;
    public string ProjectId { get; } = projectId;
    public IServiceProvider Services { get; } = services;
    public Dictionary<(string Table, string Id), RecordDto?> Rows { get; } = [];

    public static GraphContext Of(IResolveFieldContext ctx) => (GraphContext)ctx.UserContext["anchorbase"]!;
}

/// <summary>
/// Builds a project's GraphQL schema from its tables, in the style of Supabase's pg_graphql: for each table a
/// <c>&lt;table&gt;Collection</c> connection with filter, orderBy, first/after/offset and totalCount, a lookup by id,
/// <c>insertInto…</c>, <c>update…</c> and <c>deleteFrom…</c> mutations, and fields that follow references both ways.
/// Only tables the caller can read appear, and only the mutations their grants allow. Writes go through the same
/// path as REST, so approvals and the audit log apply; changes held for approval come back as proposals.
/// </summary>
public static class GraphSchema
{
    private const int DefaultPage = 30, MaxPage = 1000;

    private sealed record Table(CollectionDef Def, string Name, string GName, string TypeName, IReadOnlyList<FieldDef> Fields);

    private sealed record Connection(RecordPage Page, int Offset);

    private sealed record Edge(string Cursor, RecordDto Node);

    private sealed record Changes(IReadOnlyList<RecordDto> Records, IReadOnlyList<ProposalDto> Proposals);

    /// <summary>Shared types for one schema: GraphQL.NET wants one instance of each named type per schema.</summary>
    private sealed class Kit
    {
        public readonly IdGraphType Id = new();
        public readonly StringGraphType String = new();
        public readonly LongGraphType Long = new();
        public readonly DecimalGraphType Decimal = new();
        public readonly BooleanGraphType Boolean = new();
        public readonly IntGraphType Int = new();
        public readonly TextScalar Date = new("Date", "A date: 2026-12-10.");
        public readonly TextScalar Datetime = new("Datetime", "A date and time in ISO 8601: 2026-12-10T09:30:00Z.");
        public readonly JsonScalar Json = new();
        public readonly EnumerationGraphType FilterIs = new() { Name = "FilterIs" };
        public readonly EnumerationGraphType Direction = new() { Name = "OrderByDirection" };
        public readonly ObjectGraphType PageInfo = new() { Name = "PageInfo" };
        public readonly ObjectGraphType Proposal = new() { Name = "Proposal", Description = "A change waiting for a person to approve it." };
        public readonly Dictionary<string, InputObjectGraphType> Filters = [];

        public Kit()
        {
            FilterIs.Add("NULL", "NULL");
            FilterIs.Add("NOT_NULL", "NOT_NULL");
            foreach (var d in new[] { "AscNullsFirst", "AscNullsLast", "DescNullsFirst", "DescNullsLast" }) Direction.Add(d, d);

            Field(PageInfo, "hasNextPage", NonNull(Boolean), c => ((Connection)c.Source!).Page.HasMore);
            Field(PageInfo, "hasPreviousPage", NonNull(Boolean), c => ((Connection)c.Source!).Offset > 0);
            Field(PageInfo, "startCursor", String, c => ((Connection)c.Source!) is var x && x.Page.Rows.Count > 0 ? Cursor(x.Offset) : null);
            Field(PageInfo, "endCursor", String, c => ((Connection)c.Source!) is var x && x.Page.Rows.Count > 0 ? Cursor(x.Offset + x.Page.Rows.Count - 1) : null);

            Field(Proposal, "id", NonNull(Id), c => ((ProposalDto)c.Source!).Id);
            Field(Proposal, "status", NonNull(String), c => ((ProposalDto)c.Source!).Status);
            Field(Proposal, "operation", NonNull(String), c => ((ProposalDto)c.Source!).Operation);
            Field(Proposal, "table", NonNull(String), c => ((ProposalDto)c.Source!).Collection);
            Field(Proposal, "record_id", NonNull(String), c => ((ProposalDto)c.Source!).RecordId);
            Field(Proposal, "reason", String, c => ((ProposalDto)c.Source!).Reason);
        }

        /// <summary>The filter input for one kind of value, e.g. StringFilter { eq, neq, in, is, like, … }.</summary>
        public InputObjectGraphType FilterFor(string name, IGraphType value, params string[] ops)
        {
            if (Filters.TryGetValue(name, out var existing)) return existing;
            var input = new InputObjectGraphType { Name = name };
            foreach (var op in ops)
            {
                input.AddField(new FieldType
                {
                    Name = op,
                    ResolvedType = op switch { "in" => new ListGraphType(new NonNullGraphType(value)), "is" => FilterIs, _ => value },
                });
            }

            Filters[name] = input;
            return input;
        }
    }

    private static readonly string[] Comparisons = ["eq", "neq", "gt", "gte", "lt", "lte", "in", "is"];
    private static readonly string[] TextOps = ["eq", "neq", "gt", "gte", "lt", "lte", "in", "is", "like", "ilike", "startsWith"];

    public static Schema Build(IReadOnlyList<CollectionDef> collections, Principal principal)
    {
        var kit = new Kit();
        var readable = collections.Where(c => principal.CanRead(c.Name)).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
        var takenTypes = new HashSet<string>(StringComparer.Ordinal) { "Query", "Mutation", "PageInfo", "Proposal" };
        var tables = readable.Select(c =>
        {
            var gname = c.Name.Replace('.', '_');
            var type = Unique(Pascal(gname), takenTypes);
            return new Table(c, c.Name, gname, type, Json.Read<List<FieldDef>>(c.FieldsJson).Where(f => f.Name != QueryService.Id).ToList());
        }).ToList();
        var byName = tables.ToDictionary(t => t.Name, StringComparer.Ordinal);

        // Object types first, so relationship fields can point at each other.
        var objects = tables.ToDictionary(t => t.Name, t => new ObjectGraphType { Name = t.TypeName, Description = t.Def.Description ?? $"A row of {t.Name}." });
        var connections = new Dictionary<string, ObjectGraphType>();
        var filters = new Dictionary<string, InputObjectGraphType>();
        var orders = new Dictionary<string, InputObjectGraphType>();

        foreach (var t in tables)
        {
            var obj = objects[t.Name];
            Field(obj, "id", NonNull(kit.Id), c => ((RecordDto)c.Source!).Id);
            Field(obj, QueryService.VersionField, NonNull(kit.Long), c => ((RecordDto)c.Source!).Version);
            Field(obj, QueryService.SeqField, NonNull(kit.Long), c => ((RecordDto)c.Source!).Seq);
            Field(obj, QueryService.UpdatedAtField, NonNull(kit.Datetime), c => Clock.Format(((RecordDto)c.Source!).UpdatedAt));
            Field(obj, QueryService.UpdatedByField, NonNull(kit.String), c => ((RecordDto)c.Source!).UpdatedBy);
            foreach (var f in t.Fields)
            {
                var field = f;
                // A key held to some fields sees only those; a masked field reads as text ("•••"), whatever its type.
                var sight = FieldAccess.SightOf(principal, t.Name, f.Name);
                if (sight is FieldAccess.Sight.Hidden) continue;
                obj.AddField(new FieldType
                {
                    Name = f.Name,
                    Description = sight is FieldAccess.Sight.Masked ? "Masked for this key." : Describe(f),
                    ResolvedType = sight is FieldAccess.Sight.Masked ? kit.String : OutputType(kit, f),
                    Resolver = sight is FieldAccess.Sight.Masked
                        ? new FuncFieldResolver<object?>(c => (((RecordDto)c.Source!).Data as JsonObject)?[field.Name] is null ? null : FieldAccess.MaskValue)
                        : new FuncFieldResolver<object?>(c => Read(((RecordDto)c.Source!).Data as JsonObject, field)),
                });
            }

            var edge = new ObjectGraphType { Name = $"{t.TypeName}Edge" };
            Field(edge, "cursor", NonNull(kit.String), c => ((Edge)c.Source!).Cursor);
            Field(edge, "node", NonNull(obj), c => ((Edge)c.Source!).Node);

            var connection = new ObjectGraphType { Name = $"{t.TypeName}Connection" };
            Field(connection, "edges", NonNull(new ListGraphType(NonNull(edge))), c =>
            {
                var x = (Connection)c.Source!;
                return x.Page.Rows.Select((r, i) => new Edge(Cursor(x.Offset + i), r)).ToList();
            });
            Field(connection, "pageInfo", NonNull(kit.PageInfo), c => c.Source);
            Field(connection, "totalCount", kit.Int, c => ((Connection)c.Source!).Page.Total is { } n ? (int)Math.Min(n, int.MaxValue) : null);
            connections[t.Name] = connection;

            var filter = new InputObjectGraphType { Name = $"{t.TypeName}Filter" };
            filter.AddField(new FieldType { Name = "id", ResolvedType = kit.FilterFor("IDFilter", kit.Id, "eq", "neq", "in", "like", "startsWith") });
            filter.AddField(new FieldType { Name = QueryService.SeqField, ResolvedType = kit.FilterFor("LongFilter", kit.Long, Comparisons) });
            filter.AddField(new FieldType { Name = QueryService.VersionField, ResolvedType = kit.FilterFor("LongFilter", kit.Long, Comparisons) });
            filter.AddField(new FieldType { Name = QueryService.UpdatedAtField, ResolvedType = kit.FilterFor("DatetimeFilter", kit.Datetime, Comparisons) });
            filter.AddField(new FieldType { Name = QueryService.UpdatedByField, ResolvedType = kit.FilterFor("StringFilter", kit.String, TextOps) });
            foreach (var f in t.Fields) filter.AddField(new FieldType { Name = f.Name, ResolvedType = FilterType(kit, f) });
            filter.AddField(new FieldType { Name = "and", ResolvedType = new ListGraphType(NonNull(filter)) });
            filter.AddField(new FieldType { Name = "or", ResolvedType = new ListGraphType(NonNull(filter)) });
            filter.AddField(new FieldType { Name = "not", ResolvedType = filter });
            filters[t.Name] = filter;

            var order = new InputObjectGraphType { Name = $"{t.TypeName}OrderBy" };
            foreach (var name in new[] { "id", QueryService.SeqField, QueryService.VersionField, QueryService.UpdatedAtField, QueryService.UpdatedByField }
                         .Concat(t.Fields.Where(f => f.Type != "json").Select(f => f.Name)))
                order.AddField(new FieldType { Name = name, ResolvedType = kit.Direction });
            orders[t.Name] = order;
        }

        // Relationships: a reference field gets the row it points at; the table it points at gets a collection back.
        foreach (var t in tables)
        {
            var obj = objects[t.Name];
            var used = new HashSet<string>(t.Fields.Select(f => f.Name).Concat(QueryService.SystemFields), StringComparer.Ordinal);
            foreach (var f in t.Fields.Where(f => f.References is not null && byName.ContainsKey(f.References!)))
            {
                var target = byName[f.References!];
                var field = f;
                var name = Unique(f.Name.EndsWith("_id", StringComparison.Ordinal) && f.Name.Length > 3 ? f.Name[..^3] : $"{f.Name}_ref", used);
                obj.AddField(new FieldType
                {
                    Name = name,
                    Description = $"The {target.Name} row {f.Name} points at.",
                    ResolvedType = objects[target.Name],
                    Resolver = new FuncFieldResolver<object?>(async c =>
                    {
                        var id = Read(((RecordDto)c.Source!).Data as JsonObject, field)?.ToString();
                        return id is null ? null : await RowAsync(GraphContext.Of(c), target.Name, id, c.CancellationToken);
                    }),
                });
            }
        }

        foreach (var source in tables)
        {
            foreach (var f in source.Fields.Where(f => f.References is not null && byName.ContainsKey(f.References!)))
            {
                var target = byName[f.References!];
                var targetObj = objects[target.Name];
                var several = source.Fields.Count(x => x.References == f.References) > 1;
                var used = new HashSet<string>(targetObj.Fields.Select(x => x.Name), StringComparer.Ordinal);
                var name = Unique(several ? $"{source.GName}_by_{f.Name}Collection" : $"{source.GName}Collection", used);
                var field = f;
                var src = source;
                targetObj.AddField(new FieldType
                {
                    Name = name,
                    Description = $"Rows of {source.Name} whose {f.Name} points at this row.",
                    ResolvedType = NonNull(connections[source.Name]),
                    Arguments = CollectionArgs(kit, filters[source.Name], orders[source.Name]),
                    Resolver = new FuncFieldResolver<object?>(async c =>
                    {
                        var parent = (RecordDto)c.Source!;
                        Filter link = new Filter.Compare(field.Name, "eq", parent.Id);
                        return await CollectionAsync(c, src, link);
                    }),
                });
            }
        }

        // Root query.
        var query = new ObjectGraphType { Name = "Query" };
        foreach (var t in tables)
        {
            var table = t;
            query.AddField(new FieldType
            {
                Name = $"{t.GName}Collection",
                Description = $"Rows of {t.Name}, filtered, sorted and paged.",
                ResolvedType = NonNull(connections[t.Name]),
                Arguments = CollectionArgs(kit, filters[t.Name], orders[t.Name]),
                Resolver = new FuncFieldResolver<object?>(async c => await CollectionAsync(c, table, null)),
            });
            query.AddField(new FieldType
            {
                Name = t.GName,
                Description = $"One row of {t.Name} by id.",
                ResolvedType = objects[t.Name],
                Arguments = new QueryArguments(new QueryArgument(NonNull(kit.Id)) { Name = "id" }),
                Resolver = new FuncFieldResolver<object?>(async c =>
                    await RowAsync(GraphContext.Of(c), table.Name, c.GetArgument<string>("id"), c.CancellationToken)),
            });
        }

        if (tables.Count == 0)
            Field(query, "_empty", kit.String, _ => null, "There are no tables you can read yet.");

        // Root mutation: only what the caller's grants allow.
        var mutation = new ObjectGraphType { Name = "Mutation" };
        foreach (var t in tables)
        {
            var table = t;
            ObjectGraphType Response(string kind)
            {
                var r = new ObjectGraphType { Name = $"{t.TypeName}{kind}Response" };
                Field(r, "affectedCount", NonNull(kit.Int), c => ((Changes)c.Source!).Records.Count);
                Field(r, "records", NonNull(new ListGraphType(NonNull(objects[t.Name]))), c => ((Changes)c.Source!).Records);
                Field(r, "proposals", NonNull(new ListGraphType(NonNull(kit.Proposal))), c => ((Changes)c.Source!).Proposals,
                    "Changes held for a person's approval. They are not in records until approved.");
                return r;
            }

            if (principal.CanDo(t.Name, "create"))
            {
                var insert = new InputObjectGraphType { Name = $"{t.TypeName}InsertInput" };
                insert.AddField(new FieldType { Name = "id", ResolvedType = kit.Id, Description = "Leave out to generate one." });
                foreach (var f in t.Fields) insert.AddField(new FieldType { Name = f.Name, ResolvedType = InputType(kit, f), Description = Describe(f) });
                mutation.AddField(new FieldType
                {
                    Name = $"insertInto{t.TypeName}Collection",
                    Description = $"Add rows to {t.Name}, all or nothing.",
                    ResolvedType = Response("Insert"),
                    Arguments = new QueryArguments(new QueryArgument(NonNull(new ListGraphType(NonNull(insert)))) { Name = "objects" }),
                    Resolver = new FuncFieldResolver<object?>(async c =>
                    {
                        var objects = (c.GetArgument<List<object>>("objects") ?? []).Cast<IDictionary<string, object?>>().ToList();
                        var changes = objects.Select(o => new ChangeRequest(table.Name, "create",
                            o.TryGetValue("id", out var id) ? id?.ToString() : null, ToData(o, table), null, "via GraphQL")).ToList();
                        return await SubmitAsync(c, changes);
                    }),
                });
            }

            if (principal.CanDo(t.Name, "update"))
            {
                var set = new InputObjectGraphType { Name = $"{t.TypeName}UpdateInput" };
                foreach (var f in t.Fields) set.AddField(new FieldType { Name = f.Name, ResolvedType = InputType(kit, f), Description = Describe(f) });
                mutation.AddField(new FieldType
                {
                    Name = $"update{t.TypeName}Collection",
                    Description = $"Change rows of {t.Name} that match the filter: at most atMost of them (default 1), all or nothing.",
                    ResolvedType = NonNull(Response("Update")),
                    Arguments = new QueryArguments(
                        new QueryArgument(NonNull(set)) { Name = "set" },
                        new QueryArgument(filters[t.Name]) { Name = "filter" },
                        new QueryArgument(kit.Int) { Name = "atMost", DefaultValue = 1 }),
                    Resolver = new FuncFieldResolver<object?>(async c =>
                    {
                        var data = ToData((IDictionary<string, object?>)c.GetArgument<object>("set")!, table);
                        var rows = await MatchingAsync(c, table);
                        return await SubmitAsync(c, rows.Select(r => new ChangeRequest(table.Name, "update", r.Id, data, r.Version, "via GraphQL")).ToList());
                    }),
                });
            }

            if (principal.CanDo(t.Name, "delete"))
            {
                mutation.AddField(new FieldType
                {
                    Name = $"deleteFrom{t.TypeName}Collection",
                    Description = $"Delete rows of {t.Name} that match the filter: at most atMost of them (default 1), all or nothing. History stays in the audit log.",
                    ResolvedType = NonNull(Response("Delete")),
                    Arguments = new QueryArguments(
                        new QueryArgument(filters[t.Name]) { Name = "filter" },
                        new QueryArgument(kit.Int) { Name = "atMost", DefaultValue = 1 }),
                    Resolver = new FuncFieldResolver<object?>(async c =>
                    {
                        var rows = await MatchingAsync(c, table);
                        var result = (Changes)(await SubmitAsync(c, rows.Select(r => new ChangeRequest(table.Name, "delete", r.Id, null, r.Version, "via GraphQL")).ToList()))!;
                        // A delete returns the rows as they were.
                        return result with { Records = rows.Where(r => result.Records.Any(x => x.Id == r.Id)).ToList() };
                    }),
                });
            }
        }

        var schema = new Schema { Query = query, NameConverter = GraphQL.Conversion.DefaultNameConverter.Instance };
        if (mutation.Fields.Count > 0) schema.Mutation = mutation;
        return schema;
    }

    // ---------------------------------------------------------------- Resolvers

    private static QueryArguments CollectionArgs(Kit kit, InputObjectGraphType filter, InputObjectGraphType order) => new(
        new QueryArgument(kit.Int) { Name = "first", Description = $"How many rows (default {DefaultPage}, at most {MaxPage})." },
        new QueryArgument(kit.String) { Name = "after", Description = "Start after this cursor (from pageInfo.endCursor)." },
        new QueryArgument(kit.Int) { Name = "offset", Description = "Skip this many rows." },
        new QueryArgument(filter) { Name = "filter" },
        new QueryArgument(new ListGraphType(NonNull(order))) { Name = "orderBy" });

    private static async Task<object?> CollectionAsync(IResolveFieldContext c, Table table, Filter? extra)
    {
        var g = GraphContext.Of(c);
        var filter = ToFilter(Arg(c, "filter"));
        if (extra is not null) filter = filter is null ? extra : new Filter.And([filter, extra]);
        var offset = Math.Max(0, Arg(c, "offset") is int o ? o : 0);
        if (Arg(c, "after") is string after) offset += Uncursor(after) + 1;
        var first = Math.Clamp(Arg(c, "first") is int f ? f : DefaultPage, 1, MaxPage);
        var wantsCount = c.SubFields?.ContainsKey("totalCount") == true;

        try
        {
            var page = await g.Services.GetRequiredService<QueryService>().RunAsync(g.Principal, g.ProjectId,
                new RecordQuery(table.Name, filter, ToOrder(Arg(c, "orderBy")), offset, first, wantsCount), c.CancellationToken);
            return new Connection(page, offset);
        }
        catch (ApiError e)
        {
            throw new ExecutionError(e.Message) { Code = e.Code };
        }
    }

    private static async Task<RecordDto?> RowAsync(GraphContext g, string table, string id, CancellationToken ct)
    {
        if (!g.Principal.CanRead(table)) return null;
        if (g.Rows.TryGetValue((table, id), out var cached)) return cached;
        var row = await g.Services.GetRequiredService<RecordService>().GetAsync(g.ProjectId, table, id, null, ct);
        if (row is not null && g.Principal.App is not null)
        {
            var def = await RecordService.FindCollectionAsync(g.Services.GetRequiredService<Data.AnchorDb>(), g.ProjectId, table, ct);
            if (!Auth.AppRules.CanSee(g.Principal, table, row.Data, row.Id, def is null ? null : Json.Read<List<FieldDef>>(def.FieldsJson))) row = null;
        }

        if (row is { Deleted: true }) row = null;
        // A key held to some rows and fields sees a reference the same way it sees the table itself.
        if (row is not null && FieldAccess.Limited(g.Principal, table))
        {
            var db = g.Services.GetRequiredService<Data.AnchorDb>();
            row = await Endpoints.Api.RowVisibleAsync(db, g.Principal, g.ProjectId, table, row, ct) ? FieldAccess.Shape(g.Principal, row) : null;
        }

        g.Rows[(table, id)] = row;
        return row;
    }

    /// <summary>The rows an update or delete applies to: those matching the filter, refusing if there are more than atMost.</summary>
    private static async Task<IReadOnlyList<RecordDto>> MatchingAsync(IResolveFieldContext c, Table table)
    {
        var g = GraphContext.Of(c);
        var atMost = Math.Clamp(Arg(c, "atMost") is int a ? a : 1, 1, 500);
        RecordPage page;
        try
        {
            page = await g.Services.GetRequiredService<QueryService>().RunAsync(g.Principal, g.ProjectId,
                new RecordQuery(table.Name, ToFilter(Arg(c, "filter")), null, 0, atMost + 1, false), c.CancellationToken);
        }
        catch (ApiError e)
        {
            throw new ExecutionError(e.Message) { Code = e.Code };
        }

        if (page.Rows.Count > atMost)
            throw new ExecutionError($"The filter matches more than {atMost} row{(atMost == 1 ? "" : "s")} of {table.Name}. Narrow it, or raise atMost.") { Code = "too_many" };
        return page.Rows;
    }

    private static async Task<object?> SubmitAsync(IResolveFieldContext c, IReadOnlyList<ChangeRequest> changes)
    {
        var g = GraphContext.Of(c);
        try
        {
            var outcomes = await g.Services.GetRequiredService<RecordService>().SubmitManyAsync(g.Principal, g.ProjectId, changes, c.CancellationToken);
            return new Changes(
                outcomes.OfType<WriteOutcome.Applied>().Select(a => FieldAccess.Shape(g.Principal, a.Record)).ToList(),
                outcomes.OfType<WriteOutcome.Pending>().Select(p => p.Proposal).ToList());
        }
        catch (ApiError e)
        {
            throw new ExecutionError(e.Message) { Code = e.Code };
        }
    }

    private static object? Arg(IResolveFieldContext c, string name) =>
        c.Arguments is not null && c.Arguments.TryGetValue(name, out var v) ? v.Value : null;

    // ---------------------------------------------------------------- Converting between GraphQL values and rows

    private static Filter? ToFilter(object? raw)
    {
        if (raw is not IDictionary<string, object?> dict) return null;
        var items = new List<Filter>();
        foreach (var (key, value) in dict)
        {
            if (value is null) continue;
            switch (key)
            {
                case "and":
                    items.Add(new Filter.And(((IEnumerable<object?>)value).Select(ToFilter).OfType<Filter>().ToList()));
                    break;
                case "or":
                    items.Add(new Filter.Or(((IEnumerable<object?>)value).Select(ToFilter).OfType<Filter>().ToList()));
                    break;
                case "not":
                    if (ToFilter(value) is { } inner) items.Add(new Filter.Not(inner));
                    break;
                default:
                    foreach (var (op, operand) in (IDictionary<string, object?>)value)
                    {
                        items.Add(op switch
                        {
                            "in" => new Filter.In(key, ((IEnumerable<object?>)(operand ?? Array.Empty<object?>())).ToList()),
                            "is" => new Filter.Is(key, Equals(operand, "NULL")),
                            _ => new Filter.Compare(key, op, operand),
                        });
                    }

                    break;
            }
        }

        return items.Count switch { 0 => null, 1 => items[0], _ => new Filter.And(items) };
    }

    private static IReadOnlyList<Sort> ToOrder(object? raw)
    {
        if (raw is not IEnumerable<object?> list) return [];
        var sorts = new List<Sort>();
        foreach (var item in list.OfType<IDictionary<string, object?>>())
        {
            foreach (var (field, dir) in item)
            {
                var d = dir?.ToString() ?? "AscNullsLast";
                sorts.Add(new Sort(field, d.StartsWith("Desc", StringComparison.Ordinal), d.EndsWith("NullsFirst", StringComparison.Ordinal)));
            }
        }

        return sorts;
    }

    private static JsonObject ToData(IDictionary<string, object?> input, Table table)
    {
        var data = new JsonObject();
        foreach (var f in table.Fields)
        {
            if (!input.TryGetValue(f.Name, out var v)) continue;
            data[f.Name] = v switch
            {
                null => null, // In an update, null removes the field.
                JsonNode n => n.DeepClone(),
                string s => s,
                bool b => b,
                long l => l,
                int i => (long)i,
                decimal d => d,
                double d => d,
                _ => JsonSerializer.SerializeToNode(v),
            };
        }

        return data;
    }

    private static object? Read(JsonObject? data, FieldDef f)
    {
        var node = data?[f.Name];
        if (node is null) return null;
        var kind = node.GetValueKind();
        // Each arm cast to object: otherwise C# finds JsonNode as the common type (it converts implicitly from
        // strings and numbers) and every value comes back as a JsonNode.
        return f.Type switch
        {
            "integer" when kind == JsonValueKind.Number => (object)node.GetValue<long>(),
            "number" when kind == JsonValueKind.Number => (object)node.GetValue<decimal>(),
            "boolean" when kind is JsonValueKind.True or JsonValueKind.False => (object)node.GetValue<bool>(),
            "json" => node.DeepClone(),
            _ => kind == JsonValueKind.String ? (object)node.GetValue<string>() : node.ToJsonString(),
        };
    }

    private static IGraphType OutputType(Kit kit, FieldDef f) => f.Type switch
    {
        "integer" => kit.Long,
        "number" => kit.Decimal,
        "boolean" => kit.Boolean,
        "date" => kit.Date,
        "datetime" => kit.Datetime,
        "json" => kit.Json,
        _ => kit.String,
    };

    private static IGraphType InputType(Kit kit, FieldDef f) => OutputType(kit, f);

    private static IGraphType FilterType(Kit kit, FieldDef f) => f.Type switch
    {
        "integer" => kit.FilterFor("LongFilter", kit.Long, Comparisons),
        "number" => kit.FilterFor("DecimalFilter", kit.Decimal, Comparisons),
        "boolean" => kit.FilterFor("BooleanFilter", kit.Boolean, "eq", "neq", "is"),
        "date" => kit.FilterFor("DateFilter", kit.Date, Comparisons),
        "datetime" => kit.FilterFor("DatetimeFilter", kit.Datetime, Comparisons),
        "json" => kit.FilterFor("JSONFilter", kit.Json, "is"),
        _ => kit.FilterFor("StringFilter", kit.String, TextOps),
    };

    private static string? Describe(FieldDef f)
    {
        var parts = new List<string>();
        if (f.Description is not null) parts.Add(f.Description);
        if (f.Values is { Length: > 0 }) parts.Add($"One of: {string.Join(", ", f.Values)}.");
        if (f.References is not null) parts.Add($"The id of a row in {f.References}.");
        if (f.Required) parts.Add("Required.");
        return parts.Count == 0 ? null : string.Join(" ", parts);
    }

    // ---------------------------------------------------------------- Small helpers

    private static NonNullGraphType NonNull(IGraphType t) => new(t);

    private static void Field(ObjectGraphType obj, string name, IGraphType type, Func<IResolveFieldContext, object?> resolve, string? description = null) =>
        obj.AddField(new FieldType { Name = name, ResolvedType = type, Description = description, Resolver = new FuncFieldResolver<object?>(resolve) });

    private static string Cursor(int index) => Convert.ToBase64String(Encoding.UTF8.GetBytes($"o:{index}"));

    private static int Uncursor(string cursor)
    {
        try
        {
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cursor));
            if (text.StartsWith("o:", StringComparison.Ordinal) && int.TryParse(text[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var i)) return i;
        }
        catch (FormatException)
        {
        }

        throw new ExecutionError("That cursor is not valid.") { Code = "invalid" };
    }

    private static string Pascal(string snake) =>
        string.Concat(snake.Split('_', StringSplitOptions.RemoveEmptyEntries).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));

    private static string Unique(string name, ISet<string> used)
    {
        var candidate = name;
        for (var i = 2; !used.Add(candidate); i++) candidate = $"{name}{i}";
        return candidate;
    }
}

/// <summary>A scalar carried as a string (Date, Datetime), so values keep exactly the form they were stored in.</summary>
public sealed class TextScalar : ScalarGraphType
{
    public TextScalar(string name, string description)
    {
        Name = name;
        Description = description;
    }

    public override object? ParseLiteral(GraphQLValue value) => value switch
    {
        GraphQLStringValue s => s.Value.ToString(),
        GraphQLNullValue => null,
        _ => ThrowLiteralConversionError(value),
    };

    public override object? ParseValue(object? value) => value switch
    {
        null => null,
        string s => s,
        _ => ThrowValueConversionError(value),
    };

    public override object? Serialize(object? value) => value?.ToString();
}

/// <summary>Any JSON value, for json fields.</summary>
public sealed class JsonScalar : ScalarGraphType
{
    public JsonScalar()
    {
        Name = "JSON";
        Description = "Any JSON value.";
    }

    public override object? ParseLiteral(GraphQLValue value) => ToNode(value);

    public override object? ParseValue(object? value) => value switch
    {
        null => null,
        JsonNode n => n,
        JsonElement e => JsonNode.Parse(e.GetRawText()),
        _ => JsonSerializer.SerializeToNode(value),
    };

    public override object? Serialize(object? value) => value;

    private static JsonNode? ToNode(GraphQLValue value) => value switch
    {
        GraphQLNullValue => null,
        GraphQLStringValue s => JsonValue.Create(s.Value.ToString()),
        GraphQLBooleanValue b => JsonValue.Create(b.BoolValue),
        GraphQLIntValue i => JsonValue.Create(decimal.Parse(i.Value.Span, CultureInfo.InvariantCulture)),
        GraphQLFloatValue f => JsonValue.Create(decimal.Parse(f.Value.Span, NumberStyles.Float, CultureInfo.InvariantCulture)),
        GraphQLEnumValue e => JsonValue.Create(e.Name.StringValue),
        GraphQLListValue l => new JsonArray((l.Values ?? []).Select(ToNode).ToArray()),
        GraphQLObjectValue o => new JsonObject((o.Fields ?? []).Select(f => KeyValuePair.Create(f.Name.StringValue, ToNode(f.Value)))),
        _ => throw new InvalidOperationException("Unsupported JSON literal."),
    };
}
