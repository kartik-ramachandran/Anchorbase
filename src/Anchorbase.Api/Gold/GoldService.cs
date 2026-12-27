using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Gold;

/// <summary>
/// What a gold table is: one source table, grouped by some fields (and optionally a date bucket), with measures. Joins
/// bring in the tables the source's rows refer to: a join on "customer" to "customers" makes every customers field
/// usable as "customer.region", "customer.tier" and so on, in groupBy, where and measures.
/// </summary>
public sealed record GoldDefinition(
    string Source,
    IReadOnlyList<string>? GroupBy,
    GoldBucket? Bucket,
    Dictionary<string, JsonNode?>? Where,
    IReadOnlyList<GoldMeasure> Measures,
    IReadOnlyList<GoldJoin>? Joins = null);

/// <summary>A reference field of the source table (holding a row's id) and the table it points to.</summary>
public sealed record GoldJoin(string Field, string Table);

/// <summary>Groups by a date or date-time field cut to a day, month or year: valued_at by month gives valued_at_month = "2026-03".</summary>
public sealed record GoldBucket(string Field, string Grain);

/// <summary>count (rows, or rows where the field is set), sum, avg, min or max of a numeric or date field.</summary>
public sealed record GoldMeasure(string Name, string Op, string? Field = null);

public sealed record GoldViewDto(
    string Name, string? Description, GoldDefinition Definition, long BuiltToSeq, string BuiltToHash, DateTime? BuiltAt, long Rows,
    bool Shared, int MinGroupSize, string? Pack, bool Stale)
{
    public static GoldViewDto From(GoldView v, long head) => new(v.Name, v.Description, Json.Read<GoldDefinition>(v.DefinitionJson),
        v.LastSeq, v.LastHash, v.BuiltAt, v.Rows, v.Shared, v.MinGroupSize, v.Pack, v.LastSeq < head);
}

public sealed record GoldRead(string View, long BuiltToSeq, string BuiltToHash, DateTime? BuiltAt, IReadOnlyList<JsonObject> Rows, long Total);

public sealed record GoldVerify(bool Valid, string View, long BuiltToSeq, string BuiltToHash, bool HashInChain, long Rows, int Mismatches,
    IReadOnlyList<string> Problems);

/// <summary>
/// Gold tables: aggregates kept up to date from the audit log. Each change to the source table is applied as a delta
/// (take the row's old values out of its group, put its new values in), so catching up costs only the new changes.
/// Every gold table records the audit sequence and hash it is built to, and <see cref="VerifyAsync"/> rebuilds it from
/// the chain independently and compares, so a figure in a report can be traced to the exact changes behind it.
/// </summary>
public sealed partial class GoldService(AnchorDb db, ProjectWriter writer)
{
    private const int BatchSize = 5000;
    private static readonly string[] Ops = ["count", "sum", "avg", "min", "max"];
    private static readonly string[] Grains = ["day", "month", "year"];

    // ---------------------------------------------------------------- Defining

    /// <summary>Reading a gold table needs read access to its source and to every table it joins.</summary>
    public static bool Readable(Principal principal, GoldView v) =>
        principal.CanRead(v.Source) && (Json.Read<GoldDefinition>(v.DefinitionJson).Joins ?? []).All(j => principal.CanRead(j.Table));

    public async Task<IReadOnlyList<GoldViewDto>> ListAsync(Principal principal, string projectId, CancellationToken ct)
    {
        var head = await HeadAsync(projectId, ct);
        return (await db.GoldViews.AsNoTracking().Where(v => v.ProjectId == projectId).OrderBy(v => v.Name).ToListAsync(ct))
            .Where(v => Readable(principal, v))
            .Select(v => GoldViewDto.From(v, head)).ToList();
    }

    public Task<GoldViewDto> DefineAsync(
        Principal owner, string projectId, string name, string? description, GoldDefinition definition, bool shared, int minGroupSize,
        CancellationToken ct, string? pack = null)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin defines gold tables.");
        name = name?.Trim() ?? "";
        if (!SchemaValidator.IsValidName(name)) throw new ApiError(422, "invalid", "Gold table names are lower snake_case.");
        if (minGroupSize < 1) throw new ApiError(422, "invalid", "minGroupSize is at least 1.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var source = await scope.TableAsync(definition.Source, ct)
                         ?? throw new ApiError(422, "invalid", $"No table '{definition.Source}' to build '{name}' from.");
            var fields = Json.Read<List<FieldDef>>(source.FieldsJson);
            var joins = new List<GoldJoin>();
            foreach (var j in definition.Joins ?? [])
            {
                if (fields.FirstOrDefault(f => f.Name == j.Field) is null)
                    throw new ApiError(422, "invalid", $"'{definition.Source}' has no field '{j.Field}' to join on.");
                if (joins.Any(x => x.Field == j.Field)) throw new ApiError(422, "invalid", $"'{j.Field}' is joined twice.");
                var target = await scope.TableAsync(j.Table, ct) ?? throw new ApiError(422, "invalid", $"No table '{j.Table}' to join.");
                // Each of the joined table's fields, under the join's name.
                fields.AddRange(Json.Read<List<FieldDef>>(target.FieldsJson).Select(f => f with { Name = $"{j.Field}.{f.Name}", Required = false }));
                fields.Add(new FieldDef($"{j.Field}.id", "string"));
                joins.Add(new GoldJoin(j.Field, target.Name));
            }

            if (joins.Count > 4) throw new ApiError(422, "invalid", "A gold table joins at most four tables.");
            var clean = Check(definition, fields) with { Joins = joins.Count == 0 ? null : joins };
            if (await scope.Db.GoldViews.AnyAsync(v => v.ProjectId == projectId && v.Name == name, ct))
                throw new ApiError(409, "exists", $"A gold table named '{name}' already exists. Drop it first to change it.");
            var view = new GoldView
            {
                ProjectId = projectId, Name = name, Description = description, DefinitionJson = Json.Write(clean), Source = clean.Source,
                LastHash = AuditChain.Genesis, Shared = shared, MinGroupSize = minGroupSize, Pack = pack, CreatedAt = Clock.Now(), CreatedBy = owner.Name,
            };
            scope.Db.GoldViews.Add(view);
            scope.Audit(owner.Actor, "gold.defined", clean.Source, name, after: view.DefinitionJson,
                detail: shared ? $"shared across regions, groups of {minGroupSize} or more" : null);
            return GoldViewDto.From(view, scope.Project.LastSeq);
        }, ct);
    }

    public Task DropAsync(Principal owner, string projectId, string name, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin drops gold tables.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var view = await scope.Db.GoldViews.SingleOrDefaultAsync(v => v.ProjectId == projectId && v.Name == name, ct)
                       ?? throw new ApiError(404, "not_found", $"No gold table '{name}'.");
            await scope.Db.GoldRows.Where(r => r.ProjectId == projectId && r.View == name).ExecuteDeleteAsync(ct);
            scope.Db.GoldViews.Remove(view);
            scope.Audit(owner.Actor, "gold.dropped", view.Source, name);
            return true;
        }, ct);
    }

    /// <summary>Turns sharing with the organisation's cross-region reports on or off. Audited, because it lets figures leave the region.</summary>
    public Task<GoldViewDto> ShareAsync(Principal owner, string projectId, string name, bool shared, int? minGroupSize, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin shares gold tables.");
        if (minGroupSize is < 1) throw new ApiError(422, "invalid", "minGroupSize is at least 1.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var view = await scope.Db.GoldViews.SingleOrDefaultAsync(v => v.ProjectId == projectId && v.Name == name, ct)
                       ?? throw new ApiError(404, "not_found", $"No gold table '{name}'.");
            view.Shared = shared;
            if (minGroupSize is { } k) view.MinGroupSize = k;
            scope.Audit(owner.Actor, shared ? "gold.shared" : "gold.unshared", view.Source, name,
                detail: shared ? $"cross-region reports see groups of {view.MinGroupSize} or more" : null);
            return GoldViewDto.From(view, scope.Project.LastSeq);
        }, ct);
    }

    private static GoldDefinition Check(GoldDefinition d, IReadOnlyList<FieldDef> fields)
    {
        var byName = fields.ToDictionary(f => f.Name);
        var errors = new List<string>();
        var groupBy = (d.GroupBy ?? []).Distinct().ToList();
        foreach (var g in groupBy.Where(g => !byName.ContainsKey(g))) errors.Add($"'{d.Source}' has no field '{g}' to group by.");
        GoldBucket? bucket = null;
        if (d.Bucket is { } b)
        {
            var grain = b.Grain?.ToLowerInvariant() ?? "";
            if (!byName.TryGetValue(b.Field, out var bf) || bf.Type is not ("date" or "datetime"))
                errors.Add($"The bucket field '{b.Field}' must be a date or datetime field of '{d.Source}'.");
            if (!Grains.Contains(grain)) errors.Add("A bucket's grain is day, month or year.");
            bucket = new GoldBucket(b.Field, grain);
        }

        foreach (var (field, _) in d.Where ?? []) if (!byName.ContainsKey(field)) errors.Add($"'{d.Source}' has no field '{field}' to filter on.");
        if (d.Measures is not { Count: > 0 }) errors.Add("A gold table needs at least one measure, such as { \"name\": \"rows\", \"op\": \"count\" }.");
        var measures = new List<GoldMeasure>();
        var names = new HashSet<string>(groupBy);
        if (bucket is not null) names.Add(BucketColumn(bucket));
        foreach (var m in d.Measures ?? [])
        {
            var op = m.Op?.ToLowerInvariant() ?? "";
            if (!SchemaValidator.IsValidName(m.Name ?? "")) errors.Add($"Measure name '{m.Name}' must be lower snake_case.");
            else if (!names.Add(m.Name!)) errors.Add($"'{m.Name}' is used twice.");
            if (!Ops.Contains(op)) errors.Add($"Measure '{m.Name}': op is one of {string.Join(", ", Ops)}.");
            if (op != "count" && m.Field is null) errors.Add($"Measure '{m.Name}' needs a field.");
            if (m.Field is not null)
            {
                if (!byName.TryGetValue(m.Field, out var f)) errors.Add($"Measure '{m.Name}': '{d.Source}' has no field '{m.Field}'.");
                else if (op is "sum" or "avg" && f.Type is not ("number" or "integer")) errors.Add($"Measure '{m.Name}': {op} needs a number field.");
                else if (op is "min" or "max" && f.Type is not ("number" or "integer" or "date" or "datetime"))
                    errors.Add($"Measure '{m.Name}': {op} needs a number, date or datetime field.");
            }

            measures.Add(new GoldMeasure(m.Name ?? "", op, m.Field));
        }

        if (errors.Count > 0) throw new ApiError(422, "invalid", string.Join(" ", errors));
        return new GoldDefinition(d.Source, groupBy, bucket, d.Where is { Count: > 0 } ? d.Where : null, measures);
    }

    private static string BucketColumn(GoldBucket b) => $"{b.Field}_{b.Grain}";

    // ---------------------------------------------------------------- The engine

    /// <summary>A group's running totals: enough to apply a change without re-reading the table.</summary>
    private sealed class Totals
    {
        public long N { get; set; }
        public Dictionary<string, MeasureTotals> M { get; set; } = new();
    }

    private sealed class MeasureTotals
    {
        public decimal S { get; set; }
        public long C { get; set; }
        public JsonNode? Min { get; set; }
        public JsonNode? Max { get; set; }

        /// <summary>The min or max left the group: work it out again from the rows.</summary>
        public bool Dirty { get; set; }
    }

    private static JsonObject? KeyOf(GoldDefinition d, JsonObject? row)
    {
        if (row is null) return null;
        foreach (var (field, wanted) in d.Where ?? [])
        {
            if (!JsonNode.DeepEquals(row[field], wanted)) return null;
        }

        var key = new JsonObject();
        foreach (var g in d.GroupBy ?? []) key[g] = row[g]?.DeepClone();
        if (d.Bucket is { } b)
        {
            var text = row[b.Field]?.GetValueKind() == JsonValueKind.String ? row[b.Field]!.GetValue<string>() : null;
            key[BucketColumn(b)] = text is null ? null : Cut(text, b.Grain);
        }

        return key;
    }

    private static string? Cut(string value, string grain)
    {
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind | DateTimeStyles.AssumeUniversal, out var at)) return null;
        var utc = value.Length == 10 ? new DateTime(at.Year, at.Month, at.Day) : at.UtcDateTime; // A plain date has no time zone.
        return grain switch
        {
            "year" => utc.ToString("yyyy", CultureInfo.InvariantCulture),
            "month" => utc.ToString("yyyy-MM", CultureInfo.InvariantCulture),
            _ => utc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        };
    }

    private static string KeyHash(JsonObject key) => Keys.Hash(key.ToJsonString());

    private static decimal? Number(JsonNode? node) =>
        node is not null && node.GetValueKind() == JsonValueKind.Number && node.AsValue().TryGetValue<decimal>(out var d) ? d : null;

    private static int Compare(JsonNode a, JsonNode b) =>
        Number(a) is { } x && Number(b) is { } y ? x.CompareTo(y) : string.CompareOrdinal(a.ToJsonString(), b.ToJsonString());

    private static void Add(GoldDefinition d, Totals t, JsonObject row, int sign)
    {
        t.N += sign;
        foreach (var m in d.Measures)
        {
            if (!t.M.TryGetValue(m.Name, out var mt)) t.M[m.Name] = mt = new MeasureTotals();
            if (m.Field is null) continue;
            var value = row[m.Field];
            if (value is null) continue;
            mt.C += sign;
            if (Number(value) is { } n) mt.S += sign * n;
            if (m.Op is "min" or "max")
            {
                if (sign > 0)
                {
                    if (!mt.Dirty && (mt.Min is null || Compare(value, mt.Min) < 0)) mt.Min = value.DeepClone();
                    if (!mt.Dirty && (mt.Max is null || Compare(value, mt.Max) > 0)) mt.Max = value.DeepClone();
                }
                else if ((mt.Min is not null && Compare(value, mt.Min) == 0) || (mt.Max is not null && Compare(value, mt.Max) == 0))
                {
                    mt.Dirty = true;
                }
            }
        }
    }

    private static decimal Tidy(decimal d) => d / 1.000000000000000000000000000000000m; // Drops trailing zeros: 2.50 and 2.5 read the same.

    private static JsonObject Output(GoldDefinition d, JsonObject key, Totals t)
    {
        var o = (JsonObject)key.DeepClone();
        foreach (var m in d.Measures)
        {
            var mt = t.M.GetValueOrDefault(m.Name) ?? new MeasureTotals();
            o[m.Name] = m.Op switch
            {
                "count" => m.Field is null ? t.N : mt.C,
                "sum" => mt.C == 0 ? null : Tidy(mt.S),
                "avg" => mt.C == 0 ? null : Tidy(Math.Round(mt.S / mt.C, 10)),
                "min" => mt.Min?.DeepClone(),
                _ => mt.Max?.DeepClone(),
            };
        }

        return o;
    }

    /// <summary>Totals for every group, built from scratch from a set of rows. Used to repair min/max, and to verify.</summary>
    private static Dictionary<string, (JsonObject Key, Totals Totals)> Aggregate(GoldDefinition d, IEnumerable<JsonObject> rows)
    {
        var groups = new Dictionary<string, (JsonObject Key, Totals Totals)>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            if (KeyOf(d, row) is not { } key) continue;
            var hash = KeyHash(key);
            if (!groups.TryGetValue(hash, out var g)) groups[hash] = g = (key, new Totals());
            Add(d, g.Totals, row, +1);
        }

        return groups;
    }

    // ---------------------------------------------------------------- Keeping up

    public async Task<long> HeadAsync(string projectId, CancellationToken ct) =>
        await db.Projects.AsNoTracking().Where(p => p.Id == projectId).Select(p => p.LastSeq).SingleAsync(ct);

    /// <summary>Brings a gold table up to the head of the audit log. Cheap when nothing changed.</summary>
    public async Task<GoldViewDto> RefreshAsync(string projectId, string name, CancellationToken ct)
    {
        while (true)
        {
            var (done, dto) = await writer.WriteAsync(projectId, scope => StepAsync(scope, name, ct), ct);
            if (done) return dto;
        }
    }

    /// <summary>Starts a gold table again: built afresh from the rows at the head, then kept up from the audit log.</summary>
    public async Task<GoldViewDto> RebuildAsync(Principal owner, string projectId, string name, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin rebuilds gold tables.");
        await writer.WriteAsync(projectId, async scope =>
        {
            var view = await scope.Db.GoldViews.SingleOrDefaultAsync(v => v.ProjectId == projectId && v.Name == name, ct)
                       ?? throw new ApiError(404, "not_found", $"No gold table '{name}'.");
            await scope.Db.GoldRows.Where(r => r.ProjectId == projectId && r.View == name).ExecuteDeleteAsync(ct);
            view.LastSeq = 0;
            view.LastHash = AuditChain.Genesis;
            view.Rows = 0;
            view.BuiltAt = null;
            scope.Audit(owner.Actor, "gold.rebuilt", view.Source, name);
            return true;
        }, ct);
        return await RefreshAsync(projectId, name, ct);
    }

    /// <summary>One batch of catching up, under the project's write lock (so the head and the rows hold still).</summary>
    private static async Task<(bool Done, GoldViewDto Dto)> StepAsync(WriteScope scope, string name, CancellationToken ct)
    {
        var db = scope.Db;
        var projectId = scope.Project.Id;
        var head = scope.Project.LastSeq;
        var view = await db.GoldViews.SingleOrDefaultAsync(v => v.ProjectId == projectId && v.Name == name, ct)
                   ?? throw new ApiError(404, "not_found", $"No gold table '{name}'.");
        if (view.LastSeq >= head) return (true, GoldViewDto.From(view, head));

        var d = Json.Read<GoldDefinition>(view.DefinitionJson);

        // A joined gold table is worked out again, in the database, when its source or a joined table changed: a change
        // to one customer can move many invoices between groups. Otherwise it is simply up to date at the head.
        var rebuild = view.LastSeq == 0;
        if (d.Joins is { Count: > 0 } joins && !rebuild)
        {
            var tables = joins.Select(j => j.Table).Append(d.Source).Distinct().ToList();
            rebuild = await db.AuditEntries.AnyAsync(e => e.ProjectId == projectId && e.Seq > view.LastSeq && e.Seq <= head
                                                          && tables.Contains(e.Collection!) && e.Action.StartsWith("record."), ct);
            if (!rebuild)
            {
                view.LastSeq = head;
                view.LastHash = scope.Project.LastAuditHash;
                view.BuiltAt = Clock.Now();
                return (true, GoldViewDto.From(view, head));
            }
        }

        // The first build starts from the rows as they stand at the head (in the database, on PostgreSQL), not by
        // replaying all history: as exact, and it also covers rows loaded before the audit log saw them.
        if (rebuild)
        {
            await db.GoldRows.Where(r => r.ProjectId == projectId && r.View == name).ExecuteDeleteAsync(ct);
            var groups = await LiveGroupsAsync(db, projectId, d, ct);
            foreach (var (hash, (key, t)) in groups.Where(g => g.Value.Totals.N > 0))
            {
                db.GoldRows.Add(new GoldRow
                {
                    ProjectId = projectId, View = name, Key = hash, KeyJson = key.ToJsonString(), StateJson = Json.Write(t),
                    DataJson = Output(d, key, t).ToJsonString(), Count = t.N,
                });
            }

            view.Rows = groups.Count(g => g.Value.Totals.N > 0);
            view.LastSeq = head;
            view.LastHash = scope.Project.LastAuditHash;
            view.BuiltAt = Clock.Now();
            scope.MarkChanged();
            return (true, GoldViewDto.From(view, head));
        }

        var entries = await db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && e.Seq > view.LastSeq && e.Seq <= head && e.Collection == d.Source && e.Action.StartsWith("record."))
            .OrderBy(e => e.Seq).Take(BatchSize)
            .Select(e => new { e.Seq, e.Hash, e.BeforeJson, e.AfterJson })
            .ToListAsync(ct);
        var finished = entries.Count < BatchSize;

        // The groups these changes touch, loaded once.
        var changes = entries.Select(e => (Before: Json.Parse(e.BeforeJson) as JsonObject, After: Json.Parse(e.AfterJson) as JsonObject)).ToList();
        var touched = changes.SelectMany(c => new[] { KeyOf(d, c.Before), KeyOf(d, c.After) }).OfType<JsonObject>()
            .GroupBy(KeyHash).ToDictionary(g => g.Key, g => g.First());
        var hashes = touched.Keys.ToList();
        var stored = await db.GoldRows.Where(r => r.ProjectId == projectId && r.View == name && hashes.Contains(r.Key)).ToDictionaryAsync(r => r.Key, ct);
        var totals = hashes.ToDictionary(h => h, h => stored.TryGetValue(h, out var row) ? Json.Read<Totals>(row.StateJson) : new Totals());

        foreach (var (before, after) in changes)
        {
            if (KeyOf(d, before) is { } bk) Add(d, totals[KeyHash(bk)], before!, -1);
            if (KeyOf(d, after) is { } ak) Add(d, totals[KeyHash(ak)], after!, +1);
        }

        // A min or max that left its group is worked out again from the table's rows, which match the head here.
        var dirty = totals.Where(t => t.Value.N > 0 && t.Value.M.Values.Any(m => m.Dirty)).Select(t => t.Key).ToHashSet();
        if (dirty.Count > 0)
        {
            var fresh = await LiveGroupsAsync(db, projectId, d, ct, dirty.Select(h => touched[h]).ToList());
            foreach (var h in dirty) totals[h] = fresh.TryGetValue(h, out var g) ? g.Totals : new Totals();
        }

        foreach (var (hash, t) in totals)
        {
            stored.TryGetValue(hash, out var row);
            if (t.N <= 0)
            {
                if (row is not null)
                {
                    db.GoldRows.Remove(row);
                    view.Rows--;
                }

                continue;
            }

            if (row is null)
            {
                row = new GoldRow { ProjectId = projectId, View = name, Key = hash, KeyJson = touched[hash].ToJsonString() };
                db.GoldRows.Add(row);
                view.Rows++;
            }

            row.StateJson = Json.Write(t);
            row.DataJson = Output(d, touched[hash], t).ToJsonString();
            row.Count = t.N;
        }

        // Built to the head when this batch reached it; otherwise to the last change it covered.
        if (finished)
        {
            view.LastSeq = head;
            view.LastHash = scope.Project.LastAuditHash;
        }
        else
        {
            view.LastSeq = entries[^1].Seq;
            view.LastHash = entries[^1].Hash;
        }

        view.BuiltAt = Clock.Now();
        scope.MarkChanged();
        return (finished, GoldViewDto.From(view, head));
    }

    // ---------------------------------------------------------------- Reading and checking

    public async Task<GoldRead> ReadAsync(Principal principal, string projectId, string name, IReadOnlyDictionary<string, string> filters,
        string? order, int limit, bool refresh, CancellationToken ct, bool forSharing = false)
    {
        var view = await db.GoldViews.AsNoTracking().SingleOrDefaultAsync(v => v.ProjectId == projectId && v.Name == name, ct)
                   ?? throw new ApiError(404, "not_found", $"No gold table '{name}'.");
        if (!forSharing && !Readable(principal, view)) throw new ApiError(403, "forbidden", $"Reading '{name}' needs read access to '{view.Source}' and the tables it joins.");
        if (refresh && view.LastSeq < await HeadAsync(projectId, ct))
        {
            await RefreshAsync(projectId, name, ct);
            view = await db.GoldViews.AsNoTracking().SingleAsync(v => v.ProjectId == projectId && v.Name == name, ct);
        }

        var stored = await db.GoldRows.AsNoTracking().Where(r => r.ProjectId == projectId && r.View == name)
            .Where(r => !forSharing || r.Count >= view.MinGroupSize)
            .Select(r => r.DataJson).ToListAsync(ct);
        IEnumerable<JsonObject> rows = stored.Select(j => JsonNode.Parse(j)!.AsObject());
        foreach (var (field, value) in filters)
            rows = rows.Where(r => r[field] is { } v && (v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : v.ToJsonString()) == value);

        var list = rows.ToList();
        if (!string.IsNullOrWhiteSpace(order))
        {
            // A column, optionally .desc or .asc; joined columns have a dot of their own (customer.region.desc).
            var desc = order.EndsWith(".desc", StringComparison.OrdinalIgnoreCase);
            var field = desc || order.EndsWith(".asc", StringComparison.OrdinalIgnoreCase) ? order[..order.LastIndexOf('.')] : order;
            var cmp = Comparer<JsonObject>.Create((a, b) =>
            {
                var (x, y) = (a[field], b[field]);
                if (x is null || y is null) return (x is null ? 1 : 0) - (y is null ? 1 : 0);
                return Compare(x, y);
            });
            list.Sort(cmp);
            if (desc) list.Reverse();
        }

        var total = list.Count;
        return new GoldRead(name, view.LastSeq, view.LastHash, view.BuiltAt, list.Take(Math.Clamp(limit, 1, 10_000)).ToList(), total);
    }

    /// <summary>
    /// Rebuilds the gold table from the audit chain alone (each row's last state at the built-to sequence), not from
    /// the running totals, and compares group by group. Also checks the built-to hash is the chain's entry at that point.
    /// </summary>
    public async Task<GoldVerify> VerifyAsync(Principal principal, string projectId, string name, CancellationToken ct)
    {
        var view = await db.GoldViews.AsNoTracking().SingleOrDefaultAsync(v => v.ProjectId == projectId && v.Name == name, ct)
                   ?? throw new ApiError(404, "not_found", $"No gold table '{name}'.");
        if (!Readable(principal, view)) throw new ApiError(403, "forbidden", $"Checking '{name}' needs read access to '{view.Source}' and the tables it joins.");
        var d = Json.Read<GoldDefinition>(view.DefinitionJson);
        var problems = new List<string>();

        var hashInChain = view.LastSeq == 0
            ? view.LastHash == AuditChain.Genesis
            : await db.AuditEntries.AnyAsync(e => e.ProjectId == projectId && e.Seq == view.LastSeq && e.Hash == view.LastHash, ct);
        if (!hashInChain) problems.Add($"The table says it is built to entry {view.LastSeq} with hash {view.LastHash}, which the audit chain does not hold.");

        var expected = await ChainGroupsAsync(db, projectId, d, view.LastSeq, ct);
        var actual = await db.GoldRows.AsNoTracking().Where(r => r.ProjectId == projectId && r.View == name)
            .ToDictionaryAsync(r => r.Key, r => r.DataJson, ct);

        var mismatches = 0;
        foreach (var (hash, (key, totals)) in expected)
        {
            var want = Output(d, key, totals);
            if (!actual.TryGetValue(hash, out var got)) { mismatches++; Note($"Group {key.ToJsonString()} is missing."); }
            else if (!JsonNode.DeepEquals(Normal(want), Normal(JsonNode.Parse(got)))) { mismatches++; Note($"Group {key.ToJsonString()} reads {got}, the chain gives {want.ToJsonString()}."); }
        }

        foreach (var hash in actual.Keys.Where(h => !expected.ContainsKey(h))) { mismatches++; Note($"Group {actual[hash]} has no rows behind it."); }
        return new GoldVerify(problems.Count == 0, name, view.LastSeq, view.LastHash, hashInChain, actual.Count, mismatches, problems);

        void Note(string p)
        {
            if (problems.Count < 20) problems.Add(p);
        }
    }

    /// <summary>Numbers compared by value, not by how they were written.</summary>
    private static JsonNode? Normal(JsonNode? n) => n switch
    {
        JsonObject o => new JsonObject(o.Select(kv => KeyValuePair.Create(kv.Key, Normal(kv.Value)))),
        JsonValue v when Number(v) is { } d => JsonValue.Create(Tidy(d)),
        _ => n?.DeepClone(),
    };

    // ---------------------------------------------------------------- Packs

    public async Task<IReadOnlyList<string>> InstallFromPackAsync(Principal owner, string projectId, DomainPack pack, CancellationToken ct)
    {
        var made = new List<string>();
        foreach (var g in pack.Gold ?? [])
        {
            if (await db.GoldViews.AnyAsync(v => v.ProjectId == projectId && v.Name == g.Name, ct)) continue;
            await DefineAsync(owner, projectId, g.Name, g.Description, g.Definition, shared: false, minGroupSize: 1, ct, pack.Name);
            made.Add(g.Name);
        }

        return made;
    }
}
