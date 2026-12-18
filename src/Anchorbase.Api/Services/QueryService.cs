using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;

namespace Anchorbase.Api.Services;

/// <summary>A condition on rows: field comparisons combined with and / or / not.</summary>
public abstract record Filter
{
    public sealed record And(IReadOnlyList<Filter> Items) : Filter;
    public sealed record Or(IReadOnlyList<Filter> Items) : Filter;
    public sealed record Not(Filter Inner) : Filter;

    /// <summary>Op: eq, neq, gt, gte, lt, lte, like, ilike or startsWith.</summary>
    public sealed record Compare(string Field, string Op, object? Value) : Filter;

    public sealed record In(string Field, IReadOnlyList<object?> Values) : Filter;
    public sealed record Is(string Field, bool IsNull) : Filter;
}

public sealed record Sort(string Field, bool Descending = false, bool? NullsFirst = null);

public sealed record RecordQuery(
    string Collection, Filter? Where = null, IReadOnlyList<Sort>? Order = null, int Offset = 0, int Limit = 30, bool Count = false);

public sealed record RecordPage(IReadOnlyList<RecordDto> Rows, long? Total, bool HasMore);

/// <summary>
/// Reads rows with filters, sorting and paging: the engine behind GraphQL and the REST filters. On PostgreSQL every
/// query is parameterised SQL over the JSONB data, with equality written exactly as field indexes are, so indexed
/// filters stay fast at any size. On SQLite (local development and tests) it is evaluated in memory.
/// Besides a table's own fields, every row has id, _seq, _version, _updated_at and _updated_by.
/// </summary>
public sealed partial class QueryService(AnchorDb db, ReadLog? reads = null)
{
    public const string Id = "id", SeqField = "_seq", VersionField = "_version", UpdatedAtField = "_updated_at", UpdatedByField = "_updated_by";
    public static readonly string[] SystemFields = [Id, SeqField, VersionField, UpdatedAtField, UpdatedByField];

    private enum Kind { Text, Integer, Number, Boolean, Date, DateTime, Json, RowId, Seq, Version, UpdatedAt, UpdatedBy }

    private static readonly HashSet<string> Ops = ["eq", "neq", "gt", "gte", "lt", "lte", "like", "ilike", "startsWith"];

    public async Task<RecordPage> RunAsync(Principal principal, string projectId, RecordQuery q, CancellationToken ct)
    {
        if (!principal.CanRead(q.Collection)) throw new ApiError(403, "forbidden", $"This key may not read '{q.Collection}'.");
        var def = await RecordService.FindCollectionAsync(db, projectId, q.Collection, ct)
                  ?? throw new ApiError(404, "not_found", $"No table '{q.Collection}'.");
        var fields = Json.Read<List<FieldDef>>(def.FieldsJson).ToDictionary(f => f.Name, StringComparer.Ordinal);
        if (FieldAccess.HiddenFieldUsed(principal, q.Collection, q.Where, q.Order) is { } hidden)
            throw new ApiError(403, "forbidden", $"This key may not filter or sort on '{hidden}' in '{q.Collection}'.");
        var narrowed = Auth.AppRules.Narrow(principal, q.Collection, q.Where);
        // A key limited to some rows by its grant sees only those.
        if (FieldAccess.RowFilter(principal, q.Collection) is { } rows) narrowed = narrowed is null ? rows : new Filter.And([narrowed, rows]);
        var where = narrowed is null ? null : Normalize(narrowed, fields);
        var order = (q.Order ?? []).Select(s => { KindOf(s.Field, fields); return s; }).ToList();
        if (order.Any(s => KindOf(s.Field, fields) == Kind.Json)) throw new ApiError(422, "invalid", "JSON fields cannot be sorted on.");
        var limit = Math.Clamp(q.Limit, 1, 1000);
        var offset = Math.Max(0, q.Offset);

        var page = db.Database.IsNpgsql()
            ? await SqlAsync(projectId, q.Collection, fields, where, order, offset, limit, q.Count, ct)
            : await MemoryAsync(projectId, q.Collection, fields, where, order, offset, limit, q.Count, ct);
        reads?.Record(principal, projectId, q.Collection, "query", page.Rows.Select(r => r.Id));
        return FieldAccess.Limited(principal, q.Collection) ? page with { Rows = page.Rows.Select(r => FieldAccess.Shape(principal, r)).ToList() } : page;
    }

    /// <summary>Whether one row (by id and data) matches a filter: for row limits on writes and single reads.</summary>
    public static bool Test(Filter filter, string id, JsonObject data, IReadOnlyList<FieldDef> fields)
    {
        var byName = fields.ToDictionary(f => f.Name, StringComparer.Ordinal);
        var normalized = Normalize(filter, byName);
        return Matches(normalized, new RecordRow { Id = id, DataJson = data.ToJsonString() }, data, byName);
    }

    // ---------------------------------------------------------------- Checking and typing a filter

    private static Kind KindOf(string field, IReadOnlyDictionary<string, FieldDef> fields) => field switch
    {
        Id => Kind.RowId,
        SeqField => Kind.Seq,
        VersionField => Kind.Version,
        UpdatedAtField => Kind.UpdatedAt,
        UpdatedByField => Kind.UpdatedBy,
        _ when fields.TryGetValue(field, out var f) => f.Type switch
        {
            "integer" => Kind.Integer,
            "number" => Kind.Number,
            "boolean" => Kind.Boolean,
            "date" => Kind.Date,
            "datetime" => Kind.DateTime,
            "json" => Kind.Json,
            _ => Kind.Text,
        },
        _ => throw new ApiError(422, "invalid", $"There is no field '{field}'."),
    };

    /// <summary>Checks fields and operators, and turns each value into the type its field holds.</summary>
    private static Filter Normalize(Filter f, IReadOnlyDictionary<string, FieldDef> fields) => f switch
    {
        Filter.And a => new Filter.And(a.Items.Select(x => Normalize(x, fields)).ToList()),
        Filter.Or o => new Filter.Or(o.Items.Select(x => Normalize(x, fields)).ToList()),
        Filter.Not n => new Filter.Not(Normalize(n.Inner, fields)),
        Filter.Is i => Check(i, KindOf(i.Field, fields)),
        Filter.In i => new Filter.In(i.Field, i.Values.Select(v => Typed(i.Field, KindOf(i.Field, fields), v, "in")).ToList()),
        Filter.Compare c => CheckCompare(c, KindOf(c.Field, fields)),
        _ => throw new ApiError(422, "invalid", "Unknown filter."),
    };

    private static Filter Check(Filter.Is i, Kind _) => i;

    private static Filter CheckCompare(Filter.Compare c, Kind kind)
    {
        if (!Ops.Contains(c.Op)) throw new ApiError(422, "invalid", $"Unknown operator '{c.Op}'.");
        if (kind == Kind.Json) throw new ApiError(422, "invalid", $"'{c.Field}' holds JSON; only 'is null' filters apply to it.");
        if (c.Op is "like" or "ilike" or "startsWith" && kind is not (Kind.Text or Kind.RowId or Kind.UpdatedBy or Kind.Date or Kind.DateTime))
            throw new ApiError(422, "invalid", $"'{c.Op}' compares text, and '{c.Field}' is not text.");
        if (kind == Kind.Boolean && c.Op is not ("eq" or "neq")) throw new ApiError(422, "invalid", $"'{c.Field}' is true or false: use eq or neq.");
        return c with { Value = Typed(c.Field, kind, c.Value, c.Op) };
    }

    private static object Typed(string field, Kind kind, object? value, string op)
    {
        if (value is null) throw new ApiError(422, "invalid", $"Compare '{field}' with a value, or use 'is null'.");
        if (value is JsonElement je) value = je.ValueKind switch
        {
            JsonValueKind.String => je.GetString(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => je.GetDecimal(),
            _ => je.GetRawText(),
        };
        if (value is JsonValue jv) value = jv.GetValueKind() == JsonValueKind.String ? jv.GetValue<string>() : jv.ToJsonString();

        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
        if (op is "like" or "ilike" or "startsWith") return text;
        switch (kind)
        {
            case Kind.Integer or Kind.Seq or Kind.Version:
                return value switch
                {
                    long l => l,
                    int i => (long)i,
                    decimal d when d == Math.Truncate(d) => (long)d,
                    double d when d == Math.Truncate(d) => (long)d,
                    _ when long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var p) => p,
                    _ => throw new ApiError(422, "invalid", $"'{field}' needs a whole number, not '{text}'."),
                };
            case Kind.Number:
                return value switch
                {
                    decimal d => d,
                    long l => (decimal)l,
                    int i => (decimal)i,
                    double d => (decimal)d,
                    _ when decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var p) => p,
                    _ => throw new ApiError(422, "invalid", $"'{field}' needs a number, not '{text}'."),
                };
            case Kind.Boolean:
                return value is bool b ? b : bool.TryParse(text, out var pb) ? pb : throw new ApiError(422, "invalid", $"'{field}' needs true or false.");
            case Kind.Date:
                return DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
                    ? text : throw new ApiError(422, "invalid", $"'{field}' needs a date like 2026-12-10.");
            case Kind.DateTime or Kind.UpdatedAt:
                return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto)
                    ? dto.ToUniversalTime() : throw new ApiError(422, "invalid", $"'{field}' needs a date and time.");
            default:
                return text;
        }
    }

    // ---------------------------------------------------------------- PostgreSQL

    private sealed class SqlBuilder(IReadOnlyDictionary<string, FieldDef> fields)
    {
        public readonly List<NpgsqlParameter> Args = [];

        private string Param(object value, NpgsqlDbType type)
        {
            var name = $"@p{Args.Count}";
            Args.Add(new NpgsqlParameter(name, type) { Value = value });
            return name;
        }

        private static string Text(string field) => RecordService.FieldExpression(field);

        /// <summary>The field as SQL, typed for comparing and sorting.</summary>
        public string Typed(string field, Kind kind) => kind switch
        {
            Kind.RowId => "\"Id\"",
            Kind.Seq => "\"Seq\"",
            Kind.Version => "\"Version\"",
            Kind.UpdatedAt => "\"UpdatedAt\"",
            Kind.UpdatedBy => "\"UpdatedBy\"",
            Kind.Integer or Kind.Number => $"({Text(field)})::numeric",
            Kind.Boolean => $"({Text(field)})::boolean",
            Kind.Date => $"({Text(field)})::date",
            Kind.DateTime => $"({Text(field)})::timestamptz",
            _ => Text(field),
        };

        public string Where(Filter f) => f switch
        {
            Filter.And a => a.Items.Count == 0 ? "TRUE" : "(" + string.Join(" AND ", a.Items.Select(Where)) + ")",
            Filter.Or o => o.Items.Count == 0 ? "FALSE" : "(" + string.Join(" OR ", o.Items.Select(Where)) + ")",
            Filter.Not n => $"NOT ({Where(n.Inner)})",
            Filter.Is i => $"{(IsSystem(i.Field) ? Typed(i.Field, KindOf(i.Field, fields)) : Text(i.Field))} IS {(i.IsNull ? "" : "NOT ")}NULL",
            Filter.In i => In(i),
            Filter.Compare c => Compare(c),
            _ => throw new InvalidOperationException(),
        };

        private static bool IsSystem(string field) => SystemFields.Contains(field);

        private string In(Filter.In i)
        {
            var kind = KindOf(i.Field, fields);
            if (i.Values.Count == 0) return "FALSE";
            return kind switch
            {
                // Whole numbers and text compare as text, so a field index answers them.
                Kind.Integer => $"{Text(i.Field)} = ANY({Param(i.Values.Select(v => ((long)v!).ToString(CultureInfo.InvariantCulture)).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text)})",
                Kind.Number => $"{Typed(i.Field, kind)} = ANY({Param(i.Values.Select(v => (decimal)v!).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Numeric)})",
                Kind.Seq or Kind.Version => $"{Typed(i.Field, kind)} = ANY({Param(i.Values.Select(v => (long)v!).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Bigint)})",
                Kind.DateTime => $"{Typed(i.Field, kind)} = ANY({Param(i.Values.Select(v => ((DateTimeOffset)v!).UtcDateTime).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)})",
                Kind.UpdatedAt => $"{Typed(i.Field, kind)} = ANY({Param(i.Values.Select(v => ((DateTimeOffset)v!).UtcDateTime).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.TimestampTz)})",
                Kind.Boolean => $"{Text(i.Field)} = ANY({Param(i.Values.Select(v => (bool)v! ? "true" : "false").ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text)})",
                _ => $"{(IsSystem(i.Field) ? Typed(i.Field, kind) : Text(i.Field))} = ANY({Param(i.Values.Select(v => (string)v!).ToArray(), NpgsqlDbType.Array | NpgsqlDbType.Text)})",
            };
        }

        private string Compare(Filter.Compare c)
        {
            var kind = KindOf(c.Field, fields);
            var op = c.Op switch { "eq" => "=", "neq" => "<>", "gt" => ">", "gte" => ">=", "lt" => "<", "lte" => "<=", _ => "" };
            var textual = IsSystem(c.Field) ? Typed(c.Field, kind) : Text(c.Field);

            switch (c.Op)
            {
                case "like":
                    return $"{textual} LIKE {Param((string)c.Value!, NpgsqlDbType.Text)}";
                case "ilike":
                    return $"{textual} ILIKE {Param((string)c.Value!, NpgsqlDbType.Text)}";
                case "startsWith":
                    return $"{textual} LIKE {Param(EscapeLike((string)c.Value!) + "%", NpgsqlDbType.Text)}";
            }

            return kind switch
            {
                // Equality on whole numbers, booleans, text and dates compares text: what field indexes are built on.
                Kind.Integer when c.Op is "eq" or "neq" => $"{Text(c.Field)} {op} {Param(((long)c.Value!).ToString(CultureInfo.InvariantCulture), NpgsqlDbType.Text)}",
                Kind.Boolean => $"{Text(c.Field)} {op} {Param((bool)c.Value! ? "true" : "false", NpgsqlDbType.Text)}",
                Kind.Integer or Kind.Number => $"{Typed(c.Field, kind)} {op} {Param(Convert.ToDecimal(c.Value, CultureInfo.InvariantCulture), NpgsqlDbType.Numeric)}",
                Kind.Seq or Kind.Version => $"{Typed(c.Field, kind)} {op} {Param((long)c.Value!, NpgsqlDbType.Bigint)}",
                Kind.Date when c.Op is "eq" or "neq" => $"{Text(c.Field)} {op} {Param((string)c.Value!, NpgsqlDbType.Text)}",
                Kind.Date => $"{Typed(c.Field, kind)} {op} CAST({Param((string)c.Value!, NpgsqlDbType.Text)} AS date)",
                Kind.DateTime or Kind.UpdatedAt => $"{Typed(c.Field, kind)} {op} {Param(((DateTimeOffset)c.Value!).UtcDateTime, NpgsqlDbType.TimestampTz)}",
                _ => $"{textual} {op} {Param((string)c.Value!, NpgsqlDbType.Text)}",
            };
        }

        public string OrderBy(IReadOnlyList<Sort> order)
        {
            // System columns are never null: leave out NULLS FIRST/LAST for them, so the order still matches the
            // indexes (an index read backwards gives DESC NULLS FIRST; asking for NULLS LAST would force a sort).
            var parts = order.Select(s =>
                $"{Typed(s.Field, KindOf(s.Field, fields))} {(s.Descending ? "DESC" : "ASC")}" +
                (s.NullsFirst is { } nf && !IsSystem(s.Field) ? (nf ? " NULLS FIRST" : " NULLS LAST") : "")).ToList();
            if (order.All(s => s.Field != SeqField)) parts.Add("\"Seq\" " + (order.Count == 0 ? "ASC" : order[0].Descending ? "DESC" : "ASC"));
            return string.Join(", ", parts);
        }
    }

    private static string EscapeLike(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private async Task<RecordPage> SqlAsync(string projectId, string collection, IReadOnlyDictionary<string, FieldDef> fields,
        Filter? where, IReadOnlyList<Sort> order, int offset, int limit, bool count, CancellationToken ct)
    {
        // Parameters belong to one command each, so the count query builds its own.
        SqlBuilder Build(out string sql)
        {
            var b = new SqlBuilder(fields);
            var condition = where is null ? "" : " AND " + b.Where(where);
            b.Args.Add(new NpgsqlParameter("@project", NpgsqlDbType.Text) { Value = projectId });
            b.Args.Add(new NpgsqlParameter("@collection", NpgsqlDbType.Text) { Value = collection });
            sql = $"FROM \"Records\" WHERE \"ProjectId\" = @project AND \"Collection\" = @collection AND NOT \"Deleted\"{condition}";
            return b;
        }

        var rowsBuilder = Build(out var from);
        var rows = await db.Records
#pragma warning disable EF1002, EF1003 // Not injectable: field names come from the validated schema, and values are parameters.
            .FromSqlRaw($"SELECT * {from} ORDER BY {rowsBuilder.OrderBy(order)} OFFSET {offset} LIMIT {limit + 1}", [.. rowsBuilder.Args])
#pragma warning restore EF1002, EF1003
            .AsNoTracking()
            .ToListAsync(ct);

        long? total = null;
        if (count)
        {
            var countBuilder = Build(out var countFrom);
#pragma warning disable EF1002, EF1003 // Not injectable: field names come from the validated schema, and values are parameters.
            total = await db.Database.SqlQueryRaw<long>($"SELECT COUNT(*) AS \"Value\" {countFrom}", [.. countBuilder.Args]).SingleAsync(ct);
#pragma warning restore EF1002, EF1003
        }

        var more = rows.Count > limit;
        return new RecordPage(rows.Take(limit).Select(RecordDto.From).ToList(), total, more);
    }

    // ---------------------------------------------------------------- In memory (SQLite)

    private async Task<RecordPage> MemoryAsync(string projectId, string collection, IReadOnlyDictionary<string, FieldDef> fields,
        Filter? where, IReadOnlyList<Sort> order, int offset, int limit, bool count, CancellationToken ct)
    {
        var rows = (await db.Records.AsNoTracking()
                .Where(r => r.ProjectId == projectId && r.Collection == collection && !r.Deleted)
                .ToListAsync(ct))
            .Select(r => (Row: r, Data: Json.Parse(r.DataJson) as JsonObject ?? []))
            .Where(x => where is null || Matches(where, x.Row, x.Data, fields))
            .ToList();

        IOrderedEnumerable<(RecordRow Row, JsonObject Data)>? sorted = null;
        foreach (var s in order)
        {
            var kind = KindOf(s.Field, fields);
            // Like PostgreSQL: nulls last when ascending, first when descending, unless asked otherwise.
            var nullsFirst = s.NullsFirst ?? s.Descending;
            var cmp = Comparer<(RecordRow Row, JsonObject Data)>.Create((a, b) =>
            {
                var va = Value(s.Field, kind, a.Row, a.Data);
                var vb = Value(s.Field, kind, b.Row, b.Data);
                if (va is null || vb is null) return CompareValues(va, vb, nullsFirst);
                var r = CompareValues(va, vb, nullsFirst);
                return s.Descending ? -r : r;
            });
            sorted = sorted is null ? rows.OrderBy(x => x, cmp) : sorted.ThenBy(x => x, cmp);
        }

        var seqDesc = order.Count > 0 && order[0].Descending;
        var ordered = sorted is null
            ? rows.OrderBy(x => x.Row.Seq)
            : order.Any(s => s.Field == SeqField) ? sorted : seqDesc ? sorted.ThenByDescending(x => x.Row.Seq) : sorted.ThenBy(x => x.Row.Seq);
        var page = ordered.Skip(offset).Take(limit + 1).ToList();
        return new RecordPage(page.Take(limit).Select(x => RecordDto.From(x.Row)).ToList(), count ? rows.Count : null, page.Count > limit);
    }

    /// <summary>A row's value for a field as something comparable: decimal, string, bool or DateTimeOffset (null if missing).</summary>
    private static object? Value(string field, Kind kind, RecordRow row, JsonObject data)
    {
        switch (kind)
        {
            case Kind.RowId: return row.Id;
            case Kind.Seq: return (decimal)row.Seq;
            case Kind.Version: return (decimal)row.Version;
            case Kind.UpdatedAt: return new DateTimeOffset(DateTime.SpecifyKind(row.UpdatedAt, DateTimeKind.Utc));
            case Kind.UpdatedBy: return row.UpdatedBy;
        }

        var node = data[field];
        if (node is null) return null;
        var valueKind = node.GetValueKind();
        return kind switch
        {
            Kind.Integer or Kind.Number when valueKind == JsonValueKind.Number => node.GetValue<decimal>(),
            Kind.Boolean when valueKind is JsonValueKind.True or JsonValueKind.False => node.GetValue<bool>(),
            Kind.DateTime when valueKind == JsonValueKind.String && DateTimeOffset.TryParse(node.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var d) => d,
            Kind.Json => node.ToJsonString(),
            _ => valueKind == JsonValueKind.String ? node.GetValue<string>() : node.ToJsonString(),
        };
    }

    private static int CompareValues(object? a, object? b, bool nullsFirst)
    {
        if (a is null || b is null) return a is null && b is null ? 0 : a is null ? (nullsFirst ? -1 : 1) : (nullsFirst ? 1 : -1);
        return a switch
        {
            string s => string.CompareOrdinal(s, (string)b),
            decimal d => d.CompareTo(Convert.ToDecimal(b, CultureInfo.InvariantCulture)),
            bool x => x.CompareTo((bool)b),
            DateTimeOffset t => t.CompareTo((DateTimeOffset)b),
            _ => 0,
        };
    }

    private static object? Comparable(Kind kind, object value) => value switch
    {
        long l => (decimal)l,
        int i => (decimal)i,
        bool b => b,
        decimal d => d,
        DateTimeOffset t => t,
        string s when kind is Kind.DateTime or Kind.UpdatedAt => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture),
        _ => value,
    };

    private static bool Matches(Filter f, RecordRow row, JsonObject data, IReadOnlyDictionary<string, FieldDef> fields)
    {
        switch (f)
        {
            case Filter.And a: return a.Items.All(x => Matches(x, row, data, fields));
            case Filter.Or o: return o.Items.Any(x => Matches(x, row, data, fields));
            case Filter.Not n: return !Matches(n.Inner, row, data, fields);
            case Filter.Is i:
                var present = Value(i.Field, KindOf(i.Field, fields), row, data) is not null;
                return i.IsNull ? !present : present;
            case Filter.In i:
            {
                var kind = KindOf(i.Field, fields);
                var v = Value(i.Field, kind, row, data);
                return v is not null && i.Values.Any(x => CompareValues(v, Comparable(kind, x!), false) == 0);
            }

            case Filter.Compare c:
            {
                var kind = KindOf(c.Field, fields);
                var v = Value(c.Field, kind, row, data);
                if (v is null) return false;
                if (c.Op is "like" or "ilike" or "startsWith")
                {
                    var text = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
                    var pattern = (string)c.Value!;
                    if (c.Op == "startsWith") return text.StartsWith(pattern, StringComparison.Ordinal);
                    var regex = "^" + Regex.Escape(pattern).Replace("%", ".*").Replace("_", ".") + "$";
                    return Regex.IsMatch(text, regex, c.Op == "ilike" ? RegexOptions.IgnoreCase : RegexOptions.None);
                }

                var cmp = CompareValues(v, Comparable(kind, c.Value!), false);
                return c.Op switch { "eq" => cmp == 0, "neq" => cmp != 0, "gt" => cmp > 0, "gte" => cmp >= 0, "lt" => cmp < 0, "lte" => cmp <= 0, _ => false };
            }

            default: return false;
        }
    }
}
