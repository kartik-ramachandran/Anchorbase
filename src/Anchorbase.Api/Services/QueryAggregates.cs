using System.Data.Common;
using System.Globalization;
using System.Text.Json.Nodes;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using NpgsqlTypes;

namespace Anchorbase.Api.Services;

/// <summary>One aggregate over a field: sum, avg, min or max.</summary>
public sealed record AggregateSpec(string Function, string Field);

/// <summary>How many rows matched, and each aggregate asked for (null where no row had a value).</summary>
public sealed record AggregateResult(long Count, IReadOnlyDictionary<AggregateSpec, object?> Values);

/// <summary>
/// Count, sum, average, minimum and maximum over the rows a filter matches, with the same access rules as a list: a
/// key's row filter, app-user policies, and only fields the caller sees in full. Worked out in the database: SQL over
/// the JSONB data on PostgreSQL, json_extract on SQLite. On SQLite, filters it cannot write exactly as SQL (text
/// patterns, dates with times) are applied in memory, as lists are there.
/// </summary>
public sealed partial class QueryService
{
    public static readonly string[] AggregateFunctions = ["sum", "avg", "min", "max"];

    /// <summary>Whether a function applies to a field type: sums and averages to numbers, min and max to anything ordered.</summary>
    public static bool Aggregates(string function, string fieldType) => function switch
    {
        "sum" or "avg" => fieldType is "integer" or "number",
        "min" or "max" => fieldType is "integer" or "number" or "date" or "datetime" or "string",
        _ => false,
    };

    public async Task<AggregateResult> AggregateAsync(Principal principal, string projectId, string collection, Filter? where,
        IReadOnlyCollection<AggregateSpec> specs, CancellationToken ct)
    {
        if (!principal.CanRead(collection)) throw new ApiError(403, "forbidden", $"This key may not read '{collection}'.");
        var def = await RecordService.FindCollectionAsync(db, projectId, collection, ct)
                  ?? throw new ApiError(404, "not_found", $"No table '{collection}'.");
        var fields = Json.Read<List<FieldDef>>(def.FieldsJson).ToDictionary(f => f.Name, StringComparer.Ordinal);
        if (FieldAccess.HiddenFieldUsed(principal, collection, where, null) is { } hidden)
            throw new ApiError(403, "forbidden", $"This key may not filter on '{hidden}' in '{collection}'.");
        foreach (var s in specs)
        {
            // A sum over a field the key cannot see would tell it the values.
            if (!fields.TryGetValue(s.Field, out var f) || FieldAccess.SightOf(principal, collection, s.Field) is not FieldAccess.Sight.Full)
                throw new ApiError(403, "forbidden", $"This key may not aggregate '{s.Field}' in '{collection}'.");
            if (!Aggregates(s.Function, f.Type)) throw new ApiError(422, "invalid", $"'{s.Function}' does not apply to '{s.Field}', which is {f.Type}.");
        }

        var narrowed = Auth.AppRules.Narrow(principal, collection, where);
        if (FieldAccess.RowFilter(principal, collection) is { } rows) narrowed = narrowed is null ? rows : new Filter.And([narrowed, rows]);
        var normalized = narrowed is null ? null : Normalize(narrowed, fields);
        var list = specs.Distinct().ToList();

        var result = db.Database.IsNpgsql()
            ? await PgAggregateAsync(projectId, collection, fields, normalized, list, ct)
            : await SqliteAggregateAsync(projectId, collection, fields, normalized, list, ct)
              ?? await MemoryAggregateAsync(projectId, collection, fields, normalized, list, ct);
        reads?.Record(principal, projectId, collection, "aggregate", []);
        return result;
    }

    // ---------------------------------------------------------------- PostgreSQL

    private async Task<AggregateResult> PgAggregateAsync(string projectId, string collection, IReadOnlyDictionary<string, FieldDef> fields,
        Filter? where, IReadOnlyList<AggregateSpec> specs, CancellationToken ct)
    {
        var b = new SqlBuilder(fields);
        var condition = where is null ? "" : " AND " + b.Where(where);
        var columns = specs.Select(s => $"{s.Function.ToUpperInvariant()}({b.Typed(s.Field, KindOf(s.Field, fields))})");
        var sql = $"SELECT COUNT(*){string.Concat(columns.Select(c => ", " + c))} FROM \"Records\" " +
                  $"WHERE \"ProjectId\" = @project AND \"Collection\" = @collection AND NOT \"Deleted\"{condition}";
        b.Args.Add(new NpgsqlParameter("@project", NpgsqlDbType.Text) { Value = projectId });
        b.Args.Add(new NpgsqlParameter("@collection", NpgsqlDbType.Text) { Value = collection });
        return await RunAggregateAsync(sql, b.Args, fields, specs, ct);
    }

    // ---------------------------------------------------------------- SQLite

    /// <summary>The aggregate in SQL, or null when the filter has parts SQLite cannot be trusted to answer as memory would.</summary>
    private async Task<AggregateResult?> SqliteAggregateAsync(string projectId, string collection, IReadOnlyDictionary<string, FieldDef> fields,
        Filter? where, IReadOnlyList<AggregateSpec> specs, CancellationToken ct)
    {
        // Times with offsets do not sort as text.
        if (specs.Any(s => fields[s.Field].Type == "datetime")) return null;
        var b = new SqliteBuilder(fields);
        var condition = "";
        if (where is not null)
        {
            if (b.Where(where) is not { } sqlWhere) return null;
            condition = " AND " + sqlWhere;
        }

        var columns = specs.Select(s => $"{s.Function.ToUpperInvariant()}({b.Json(s.Field)})").ToList();
        var sql = $"SELECT COUNT(*){string.Concat(columns.Select(c => ", " + c))} FROM \"Records\" " +
                  $"WHERE \"ProjectId\" = $project AND \"Collection\" = $collection AND NOT \"Deleted\"{condition}";
        b.Args.Add(new SqliteParameter("$project", projectId));
        b.Args.Add(new SqliteParameter("$collection", collection));
        return await RunAggregateAsync(sql, b.Args, fields, specs, ct);
    }

    /// <summary>Filters as SQLite SQL over json_extract, for the parts that answer exactly as the in-memory filter does.</summary>
    private sealed class SqliteBuilder(IReadOnlyDictionary<string, FieldDef> fields)
    {
        public readonly List<SqliteParameter> Args = [];

        private string Param(object value)
        {
            var name = $"$p{Args.Count}";
            Args.Add(new SqliteParameter(name, value));
            return name;
        }

        public string Json(string field) => $"json_extract(\"DataJson\", {Param($"$.\"{field}\"")})";

        private string? Column(string field, Kind kind) => kind switch
        {
            Kind.RowId => "\"Id\"",
            Kind.Seq => "\"Seq\"",
            Kind.Version => "\"Version\"",
            Kind.UpdatedBy => "\"UpdatedBy\"",
            Kind.Integer or Kind.Number or Kind.Boolean or Kind.Date or Kind.Text => Json(field),
            _ => null, // Times, and JSON: compared in memory.
        };

        /// <summary>A value as json_extract gives it back: whole numbers, doubles, 1 and 0 for booleans, text.</summary>
        private static object Value(Kind kind, object v) => kind switch
        {
            Kind.Number => (double)Convert.ToDecimal(v, CultureInfo.InvariantCulture),
            Kind.Boolean => (bool)v ? 1L : 0L,
            Kind.Integer or Kind.Seq or Kind.Version => Convert.ToInt64(v, CultureInfo.InvariantCulture),
            _ => (string)v,
        };

        // Each comparison is true or false, never null, so NOT means what it does in memory.
        public string? Where(Filter f)
        {
            switch (f)
            {
                case Filter.And a:
                {
                    var items = a.Items.Select(Where).ToList();
                    return items.Count == 0 ? "1" : items.Any(i => i is null) ? null : "(" + string.Join(" AND ", items) + ")";
                }

                case Filter.Or o:
                {
                    var items = o.Items.Select(Where).ToList();
                    return items.Count == 0 ? "0" : items.Any(i => i is null) ? null : "(" + string.Join(" OR ", items) + ")";
                }

                case Filter.Not n:
                    return Where(n.Inner) is { } inner ? $"NOT ({inner})" : null;
                case Filter.Is i:
                {
                    var kind = KindOf(i.Field, fields);
                    var column = kind is Kind.UpdatedAt ? "\"UpdatedAt\"" : Column(i.Field, kind) ?? Json(i.Field);
                    return $"{column} IS {(i.IsNull ? "" : "NOT ")}NULL";
                }

                case Filter.In i:
                {
                    var kind = KindOf(i.Field, fields);
                    if (Column(i.Field, kind) is not { } column) return null;
                    if (i.Values.Count == 0) return "0";
                    return $"IFNULL({column} IN ({string.Join(", ", i.Values.Select(v => Param(Value(kind, v!))))}), 0)";
                }

                case Filter.Compare c:
                {
                    var kind = KindOf(c.Field, fields);
                    if (c.Op is "like" or "ilike" or "startsWith" || Column(c.Field, kind) is not { } column) return null;
                    // Text compares exactly in memory (ordinal); SQLite agrees on equal and not equal, so only those.
                    var ranged = c.Op is not ("eq" or "neq");
                    if (ranged && kind is Kind.Text or Kind.RowId or Kind.UpdatedBy or Kind.Boolean) return null;
                    var op = c.Op switch { "eq" => "=", "neq" => "<>", "gt" => ">", "gte" => ">=", "lt" => "<", _ => "<=" };
                    return $"IFNULL({column} {op} {Param(Value(kind, c.Value!))}, 0)";
                }

                default:
                    return null;
            }
        }
    }

    // ---------------------------------------------------------------- Running the SQL

    private async Task<AggregateResult> RunAggregateAsync(string sql, IEnumerable<DbParameter> args, IReadOnlyDictionary<string, FieldDef> fields,
        IReadOnlyList<AggregateSpec> specs, CancellationToken ct)
    {
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            foreach (var a in args) command.Parameters.Add(a);
            await using var reader = await command.ExecuteReaderAsync(ct);
            await reader.ReadAsync(ct);
            var values = new Dictionary<AggregateSpec, object?>();
            for (var i = 0; i < specs.Count; i++)
                values[specs[i]] = reader.IsDBNull(i + 1) ? null : Shape(specs[i].Function, fields[specs[i].Field].Type, reader.GetValue(i + 1));
            return new AggregateResult(Convert.ToInt64(reader.GetValue(0), CultureInfo.InvariantCulture), values);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    /// <summary>
    /// An aggregate as GraphQL and JSON give it: sums of whole numbers are whole, averages are decimals, and min and max
    /// keep the field's own type (dates as 2026-12-10, times in UTC).
    /// </summary>
    private static object Shape(string function, string type, object value)
    {
        if (function == "avg" || type == "number") return Trim(Convert.ToDecimal(value, CultureInfo.InvariantCulture));
        return type switch
        {
            "integer" => Convert.ToInt64(value, CultureInfo.InvariantCulture),
            "date" => value switch
            {
                DateTime d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
            },
            "datetime" => value switch
            {
                DateTime t => Utc(new DateTimeOffset(DateTime.SpecifyKind(t, DateTimeKind.Utc))),
                DateTimeOffset t => Utc(t),
                _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
            },
            _ => Convert.ToString(value, CultureInfo.InvariantCulture)!,
        };
    }

    private static string Utc(DateTimeOffset t) => t.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'", CultureInfo.InvariantCulture);

    /// <summary>Drops trailing zeros (PostgreSQL averages come back as 3.0000000000000000).</summary>
    private static decimal Trim(decimal d) => d / 1.0000000000000000000000000000m;

    // ---------------------------------------------------------------- In memory

    private async Task<AggregateResult> MemoryAggregateAsync(string projectId, string collection, IReadOnlyDictionary<string, FieldDef> fields,
        Filter? where, IReadOnlyList<AggregateSpec> specs, CancellationToken ct)
    {
        var rows = (await db.Records.AsNoTracking()
                .Where(r => r.ProjectId == projectId && r.Collection == collection && !r.Deleted)
                .ToListAsync(ct))
            .Select(r => (Row: r, Data: Json.Parse(r.DataJson) as JsonObject ?? []))
            .Where(x => where is null || Matches(where, x.Row, x.Data, fields))
            .ToList();

        var values = new Dictionary<AggregateSpec, object?>();
        foreach (var s in specs)
        {
            var kind = KindOf(s.Field, fields);
            var present = rows.Select(x => Value(s.Field, kind, x.Row, x.Data)).OfType<object>().ToList();
            if (present.Count == 0)
            {
                values[s] = null;
                continue;
            }

            object result = s.Function switch
            {
                "sum" => present.Cast<decimal>().Sum(),
                "avg" => present.Cast<decimal>().Average(),
                "min" => present.Aggregate((a, b) => CompareValues(a, b, false) <= 0 ? a : b),
                _ => present.Aggregate((a, b) => CompareValues(a, b, false) >= 0 ? a : b),
            };
            values[s] = Shape(s.Function, fields[s.Field].Type, result);
        }

        return new AggregateResult(rows.Count, values);
    }
}
