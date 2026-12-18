using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Anchorbase.Client;

/// <summary>
/// Reads and writes one table. Chain filters, then call a terminal method:
/// <code>var r = await client.From("customers").Gte("credit", 1000).Order("credit", ascending: false).Limit(10).GetAsync&lt;Customer&gt;();</code>
/// Filters, order and paging apply to <see cref="GetAsync{T}"/>, <see cref="SingleAsync{T}"/>, <see cref="UpdateWhereAsync{T}"/> and <see cref="DeleteWhereAsync"/>.
/// </summary>
public sealed partial class TableQuery
{
    private readonly Core _core;
    private readonly List<KeyValuePair<string, string?>> _params = [];
    private readonly List<string> _orders = [];
    private string? _columns;
    private bool _count;
    private int? _limit;
    private int? _offset;
    private bool _dryRun;

    internal TableQuery(Core core, string table)
    {
        _core = core;
        Table = table;
    }

    /// <summary>The table.</summary>
    public string Table { get; }

    // ---------------------------------------------------------------- Filters

    /// <summary>Which fields of <c>data</c> to return (<c>"name,credit"</c>). <paramref name="count"/> also counts every matching row.</summary>
    public TableQuery Select(string columns = "*", bool count = false)
    {
        _columns = columns;
        _count |= count;
        return this;
    }

    /// <summary>Any operator by name: <c>Filter("credit", "gte", 10)</c>.</summary>
    public TableQuery Filter(string column, string op, object? value)
    {
        _params.Add(new(column, $"{op}.{Format(op, value)}"));
        return this;
    }

    /// <summary>Equals.</summary>
    public TableQuery Eq(string column, object? value) => Filter(column, "eq", value);

    /// <summary>Not equal.</summary>
    public TableQuery Neq(string column, object? value) => Filter(column, "neq", value);

    /// <summary>Greater than.</summary>
    public TableQuery Gt(string column, object? value) => Filter(column, "gt", value);

    /// <summary>Greater than or equal.</summary>
    public TableQuery Gte(string column, object? value) => Filter(column, "gte", value);

    /// <summary>Less than.</summary>
    public TableQuery Lt(string column, object? value) => Filter(column, "lt", value);

    /// <summary>Less than or equal.</summary>
    public TableQuery Lte(string column, object? value) => Filter(column, "lte", value);

    /// <summary>A pattern: <c>*</c> or <c>%</c> match any run of characters.</summary>
    public TableQuery Like(string column, string pattern) => Filter(column, "like", pattern);

    /// <summary>A pattern, ignoring case.</summary>
    public TableQuery ILike(string column, string pattern) => Filter(column, "ilike", pattern);

    /// <summary>One of the values.</summary>
    public TableQuery In(string column, params object?[] values) => Filter(column, "in", values);

    /// <summary>Null (<c>null</c>), not null (<c>"not_null"</c>), true or false.</summary>
    public TableQuery Is(string column, object? value) => Filter(column, "is", value);

    /// <summary>The opposite of a filter: <c>Not("status", "eq", "closed")</c>.</summary>
    public TableQuery Not(string column, string op, object? value)
    {
        _params.Add(new(column, $"not.{op}.{Format(op, value)}"));
        return this;
    }

    /// <summary>Either condition: <c>Or("status.eq.active,credit.gt.1000")</c>.</summary>
    public TableQuery Or(string conditions)
    {
        _params.Add(new("or", $"({conditions})"));
        return this;
    }

    /// <summary>Both conditions, as one group.</summary>
    public TableQuery And(string conditions)
    {
        _params.Add(new("and", $"({conditions})"));
        return this;
    }

    /// <summary>Sort by a field. Call again to sort by more fields.</summary>
    public TableQuery Order(string column, bool ascending = true, bool? nullsFirst = null)
    {
        var part = $"{column}.{(ascending ? "asc" : "desc")}";
        if (nullsFirst is { } nf) part += nf ? ".nullsfirst" : ".nullslast";
        _orders.Add(part);
        return this;
    }

    /// <summary>At most this many rows.</summary>
    public TableQuery Limit(int count)
    {
        _limit = count;
        return this;
    }

    /// <summary>Skip this many rows.</summary>
    public TableQuery Offset(int count)
    {
        _offset = count;
        return this;
    }

    /// <summary>Rows <paramref name="from"/> to <paramref name="to"/>, counting from 0, both included.</summary>
    public TableQuery Range(int from, int to)
    {
        _offset = from;
        _limit = to - from + 1;
        return this;
    }

    /// <summary>Makes the writes a dry run: the server says what would happen (<see cref="Result{T}.Previews"/>) and saves nothing.</summary>
    public TableQuery DryRun()
    {
        _dryRun = true;
        return this;
    }

    // ---------------------------------------------------------------- Reading

    /// <summary>The rows the filters pick.</summary>
    public async Task<Result<List<Row<T>>>> GetAsync<T>(CancellationToken ct = default)
    {
        var headers = _count ? new Dictionary<string, string> { ["Prefer"] = "count=exact" } : null;
        var r = await _core.SendAsync(HttpMethod.Get, await RecordsAsync(ct), query: Query(), headers: headers, ct: ct);
        long? count = null;
        if (r.Response?.Content.Headers.TryGetValues("Content-Range", out var ranges) == true || r.Response?.Headers.TryGetValues("Content-Range", out ranges) == true)
        {
            var total = ranges!.First().Split('/').Last();
            if (long.TryParse(total, out var n)) count = n;
        }

        return new Result<List<Row<T>>>
        {
            Status = r.Status, Error = r.Error, Count = count,
            Data = r.Error is null ? Core.Read<List<Row<T>>>(r.Json) ?? [] : null,
        };
    }

    /// <summary>Exactly one row: none or several is an error (<c>not_single</c>).</summary>
    public Task<Result<Row<T>>> SingleAsync<T>(CancellationToken ct = default) => OneAsync<T>(required: true, ct);

    /// <summary>At most one row: Data is the row or null.</summary>
    public Task<Result<Row<T>>> MaybeSingleAsync<T>(CancellationToken ct = default) => OneAsync<T>(required: false, ct);

    private async Task<Result<Row<T>>> OneAsync<T>(bool required, CancellationToken ct)
    {
        _limit ??= 2;
        var r = await GetAsync<T>(ct);
        if (r.Error is not null) return new() { Status = r.Status, Error = r.Error, Count = r.Count };
        var rows = r.Data!;
        if (rows.Count > 1 || (rows.Count == 0 && required))
            return new() { Status = 406, Count = r.Count, Error = new AnchorbaseException("not_single", rows.Count == 0 ? "Expected one row, got none." : $"Expected one row, got {rows.Count}.", 406) };
        return new() { Status = r.Status, Count = r.Count, Data = rows.FirstOrDefault() };
    }

    /// <summary>One row by id. <paramref name="asOf"/> gives the row as it was at that point in the audit log.</summary>
    public async Task<Result<Row<T>>> FindAsync<T>(string id, long? asOf = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, $"{await RecordsAsync(ct)}/{Core.Encode(id)}",
            query: [new("asOf", asOf?.ToString(CultureInfo.InvariantCulture))], ct: ct)).As<Row<T>>();

    /// <summary>Every change to a row.</summary>
    public async Task<Result<JsonElement>> HistoryAsync(string id, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, $"{await RecordsAsync(ct)}/{Core.Encode(id)}/history", ct: ct)).As<JsonElement>();

    // ---------------------------------------------------------------- Writing

    /// <summary>Adds a row. Status 201 with the row, or 202 with the proposal when it waits for approval.</summary>
    public async Task<Result<Row<T>>> InsertAsync<T>(T data, string? id = null, string? reason = null, CancellationToken ct = default) =>
        Written<T>(await _core.SendAsync(HttpMethod.Post, await RecordsAsync(ct), new { id, data, reason }, query: WriteQuery(), ct: ct));

    /// <summary>Adds several rows, one after another. Stops at the first error.</summary>
    public async Task<Result<List<Row<T>>>> InsertManyAsync<T>(IEnumerable<T> rows, string? reason = null, CancellationToken ct = default)
    {
        var path = await RecordsAsync(ct);
        var written = new List<Row<T>>();
        var proposals = new List<Proposal>();
        var previews = new List<JsonElement>();
        var status = 201;
        foreach (var data in rows)
        {
            var r = Written<T>(await _core.SendAsync(HttpMethod.Post, path, new { data, reason }, query: WriteQuery(), ct: ct));
            if (r.Error is not null) return new() { Data = written, Error = r.Error, Status = r.Status, Proposals = proposals };
            if (r.Data is not null) written.Add(r.Data);
            proposals.AddRange(r.Proposals);
            previews.AddRange(r.Previews);
            status = r.Status;
        }

        return new() { Data = written, Status = proposals.Count > 0 ? 202 : status, Proposals = proposals, Previews = previews };
    }

    /// <summary>
    /// Changes a row. Pass the version you read as <paramref name="baseVersion"/>: if the row changed since, the result
    /// is a 409 and <see cref="AnchorbaseException.Current"/> holds the row as it is now. A null value removes the field.
    /// </summary>
    public async Task<Result<Row<T>>> UpdateAsync<T>(string id, object changes, long? baseVersion = null, string? reason = null, CancellationToken ct = default) =>
        Written<T>(await _core.SendAsync(HttpMethod.Patch, $"{await RecordsAsync(ct)}/{Core.Encode(id)}", new { data = changes, baseVersion, reason }, query: WriteQuery(), ct: ct));

    /// <summary>Changes the row with this id, or adds it if there is none.</summary>
    public async Task<Result<Row<T>>> UpsertAsync<T>(string id, T data, long? baseVersion = null, string? reason = null, CancellationToken ct = default)
    {
        var r = await UpdateAsync<T>(id, data!, baseVersion, reason, ct);
        if (r.Error?.Status != 404) return r;
        return await InsertAsync(data, id, reason, ct);
    }

    /// <summary>Deletes a row.</summary>
    public async Task<Result<Row<JsonElement>>> DeleteAsync(string id, long? baseVersion = null, string? reason = null, CancellationToken ct = default) =>
        Written<JsonElement>(await _core.SendAsync(HttpMethod.Delete, $"{await RecordsAsync(ct)}/{Core.Encode(id)}",
            query: WriteQuery(new("baseVersion", baseVersion?.ToString(CultureInfo.InvariantCulture)), new("reason", reason)), ct: ct));

    /// <summary>Changes every row the filters pick, each at the version it was read, so nothing changed in between is overwritten.</summary>
    public async Task<Result<List<Row<T>>>> UpdateWhereAsync<T>(object changes, string? reason = null, CancellationToken ct = default) =>
        await EachAsync<T>((row, c) => UpdateAsync<T>(row.Id, changes, row.Version, reason, c), ct);

    /// <summary>Deletes every row the filters pick, each at the version it was read.</summary>
    public async Task<Result<List<Row<JsonElement>>>> DeleteWhereAsync(string? reason = null, CancellationToken ct = default) =>
        await EachAsync<JsonElement>((row, c) => DeleteAsync(row.Id, row.Version, reason, c), ct);

    private async Task<Result<List<Row<T>>>> EachAsync<T>(Func<Row<JsonElement>, CancellationToken, Task<Result<Row<T>>>> change, CancellationToken ct)
    {
        if (_params.Count == 0)
            return new() { Status = 0, Error = new AnchorbaseException("invalid", "Add a filter first, so this cannot change every row by accident.", 0) };
        var read = await GetAsync<JsonElement>(ct);
        if (read.Error is not null) return new() { Status = read.Status, Error = read.Error };
        var written = new List<Row<T>>();
        var proposals = new List<Proposal>();
        var previews = new List<JsonElement>();
        var status = 200;
        foreach (var row in read.Data!)
        {
            var r = await change(row, ct);
            if (r.Error is not null) return new() { Data = written, Error = r.Error, Status = r.Status, Proposals = proposals };
            if (r.Data is not null) written.Add(r.Data);
            proposals.AddRange(r.Proposals);
            previews.AddRange(r.Previews);
            status = r.Status;
        }

        return new() { Data = written, Status = proposals.Count > 0 ? 202 : status, Proposals = proposals, Previews = previews };
    }

    // ---------------------------------------------------------------- Plumbing

    private List<KeyValuePair<string, string?>> WriteQuery(params KeyValuePair<string, string?>[] extra)
    {
        var q = new List<KeyValuePair<string, string?>>(extra);
        if (_dryRun) q.Add(new("dryRun", "true"));
        return q;
    }

    private static Result<Row<T>> Written<T>(Raw r)
    {
        if (r.Error is not null) return new() { Status = r.Status, Error = r.Error };
        if (r.Json is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String && st.GetString() == "dry_run")
            return new() { Status = r.Status, Previews = [body] };
        if (r.Status == 202)
        {
            var p = r.Json is { } j && j.TryGetProperty("proposal", out var pe) && pe.ValueKind == JsonValueKind.Object ? pe.Deserialize<Proposal>(Core.Json) : null;
            return new() { Status = 202, Proposals = p is null ? [] : [p] };
        }

        return new() { Status = r.Status, Data = Core.Read<Row<T>>(r.Json) };
    }

    private Task<string> RecordsAsync(CancellationToken ct) => _core.ProjectPathAsync($"/collections/{Core.Encode(Table)}/records", ct);

    private List<KeyValuePair<string, string?>> Query()
    {
        var q = new List<KeyValuePair<string, string?>>(_params);
        if (_columns is { } c && c != "*") q.Add(new("select", Regex.Replace(c, @"\s+", "")));
        if (_orders.Count > 0) q.Add(new("order", string.Join(',', _orders)));
        if (_limit is { } l) q.Add(new("limit", l.ToString(CultureInfo.InvariantCulture)));
        if (_offset is { } o) q.Add(new("offset", o.ToString(CultureInfo.InvariantCulture)));
        return q;
    }

    [GeneratedRegex("[,()\"\\s]")]
    private static partial Regex NeedsQuotes();

    private static string Plain(object? v) => v switch
    {
        null => "null",
        bool b => b ? "true" : "false",
        DateTime d => d.ToString("O", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.ToString("O", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    private static string Format(string op, object? value)
    {
        if (op == "in")
        {
            var items = value is System.Collections.IEnumerable e and not string ? e.Cast<object?>() : [value];
            return "(" + string.Join(',', items.Select(v =>
            {
                var s = Plain(v);
                return NeedsQuotes().IsMatch(s) ? "\"" + s.Replace("\"", "\\\"") + "\"" : s;
            })) + ")";
        }

        return Plain(value);
    }
}
