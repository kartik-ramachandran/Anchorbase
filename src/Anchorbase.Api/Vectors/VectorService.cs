using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Anchorbase.Api.Silver;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Vectors;

public sealed record SearchRequest(string? Text, float[]? Vector, string? Field, int? Limit, Dictionary<string, string>? Filter, string? Metric);

public sealed record SearchHit(RecordDto Record, double Distance, double Score);

/// <summary>How the search ran: pgvector with an HNSW index, pgvector scanning every row, or in this server's memory.</summary>
public sealed record SearchResult(string Collection, string Field, string Metric, string Method, string? Embedder, IReadOnlyList<SearchHit> Hits);

public sealed record EmbeddingStatus(string Collection, string Field, IReadOnlyList<string> From, int Dimensions, bool Backfilling,
    long LastSeq, long Embedded, string? LastError, DateTime? UpdatedAt);

/// <summary>
/// Similarity search over vector fields, under the caller's read grant. On PostgreSQL with silver and pgvector it runs
/// in the database (an HNSW index answers cosine searches when the field has one); otherwise it scores rows in memory,
/// which suits development and small tables. A text query is embedded with the same embedder as the field's rows.
/// </summary>
public sealed class VectorService(AnchorDb db, IServiceProvider services)
{
    private static readonly string[] Metrics = ["cosine", "l2", "inner"];

    public static bool PgVectorReady { get; set; }

    public async Task<SearchResult> SearchAsync(Principal principal, string projectId, string collection, SearchRequest req, CancellationToken ct)
    {
        if (!principal.CanRead(collection)) throw new ApiError(403, "forbidden", $"This key may not read '{collection}'.");
        var def = await RecordService.FindCollectionAsync(db, projectId, collection, ct) ?? throw new ApiError(404, "not_found", $"No table '{collection}'.");
        var fields = Json.Read<List<FieldDef>>(def.FieldsJson);
        var vectors = fields.Where(f => f.Type == "vector").ToList();
        if (vectors.Count == 0) throw new ApiError(422, "no_vectors", $"'{collection}' has no vector field.");
        var field = req.Field is null ? vectors[0] : vectors.FirstOrDefault(f => f.Name == req.Field)
                    ?? throw new ApiError(422, "invalid", $"'{collection}' has no vector field '{req.Field}'.");
        // A key held to some fields may search only by what it can see: the vector, the text it was made from, and the filters.
        if (Security.FieldAccess.Limited(principal, collection))
            foreach (var used in new[] { field.Name }.Concat(field.EmbedFrom ?? []).Concat(req.Filter?.Keys.AsEnumerable() ?? []))
                if (Security.FieldAccess.SightOf(principal, collection, used) is not Security.FieldAccess.Sight.Full)
                    throw new ApiError(403, "forbidden", $"This key may not search '{collection}' by '{used}'.");
        var metric = (req.Metric ?? "cosine").ToLowerInvariant();
        if (!Metrics.Contains(metric)) throw new ApiError(422, "invalid", "metric is cosine, l2 or inner.");
        var limit = Math.Clamp(req.Limit ?? 10, 1, 200);
        foreach (var (name, _) in req.Filter ?? [])
            if (!fields.Any(f => f.Name == name && f.Type != "vector")) throw new ApiError(422, "invalid", $"'{collection}' has no field '{name}' to filter on.");

        string? embedderName = null;
        float[] query;
        if (req.Vector is { Length: > 0 } v) query = v;
        else if (!string.IsNullOrWhiteSpace(req.Text))
        {
            var embedder = EmbedderFactory.Create(services) ?? throw new ApiError(501, "embeddings_off", "Embeddings are off (Anchorbase:Embeddings:Provider is none). Send a vector instead.");
            query = (await embedder.EmbedAsync([req.Text], field.Dimensions!.Value, ct))[0];
            embedderName = embedder.Name;
        }
        else throw new ApiError(422, "invalid", "Send text to search for, or a vector.");
        if (query.Length != field.Dimensions) throw new ApiError(422, "invalid", $"'{field.Name}' holds {field.Dimensions} numbers; the query has {query.Length}.");

        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, ct);
        var result = db.Database.IsNpgsql() && PgVectorReady && project.SilverSchema is { } schema
            ? await SearchPgAsync(schema, def, field, fields, query, metric, limit, req.Filter, embedderName, ct)
            : await SearchInMemoryAsync(def, field, fields, query, metric, limit, req.Filter, embedderName, ct);

        // A key limited to some rows and fields finds only those rows, and sees only those fields.
        if (Security.FieldAccess.Limited(principal, collection))
            result = result with
            {
                Hits = result.Hits.Where(h => Security.FieldAccess.RowAllowed(principal, collection, h.Record.Id, h.Record.Data, fields))
                    .Select(h => h with { Record = Security.FieldAccess.Shape(principal, h.Record) }).ToList(),
            };
        services.GetService<Services.ReadLog>()?.Record(principal, projectId, collection, "search", result.Hits.Select(h => h.Record.Id));
        return result;
    }

    private async Task<SearchResult> SearchPgAsync(string schema, CollectionDef def, FieldDef field, List<FieldDef> fields, float[] query,
        string metric, int limit, Dictionary<string, string>? filter, string? embedderName, CancellationToken ct)
    {
        var table = $"{SilverService.Quote(schema)}.{SilverService.Quote(SilverService.TableFor(def.Name))}";
        var col = SilverService.Quote(field.Name);
        var op = metric switch { "l2" => "<->", "inner" => "<#>", _ => "<=>" };
        var where = new List<string> { $"{col} IS NOT NULL" };
        var args = new List<object> { "[" + string.Join(",", query.Select(x => x.ToString("R", CultureInfo.InvariantCulture))) + "]" };
        foreach (var (name, value) in filter ?? [])
        {
            args.Add(value);
            where.Add($"{SilverService.Quote(name)}::text = {{{args.Count - 1}}}");
        }

        var sql = $"SELECT _id AS \"Id\", ({col} {op} CAST({{0}} AS vector)) AS \"Distance\" FROM {table} WHERE {string.Join(" AND ", where)} " +
                  $"ORDER BY {col} {op} CAST({{0}} AS vector) LIMIT {limit}";
        var hits = await db.Database.SqlQueryRaw<Hit>(sql, [.. args]).ToListAsync(ct);
        var ids = hits.Select(h => h.Id).ToList();
        var rows = await db.Records.AsNoTracking().Where(r => r.ProjectId == def.ProjectId && r.Collection == def.Name && ids.Contains(r.Id)).ToDictionaryAsync(r => r.Id, ct);
        var indexed = (string.IsNullOrEmpty(def.IndexesJson) ? [] : Json.Read<List<IndexDef>>(def.IndexesJson)).Any(i => i.Fields.SequenceEqual([field.Name]));
        return new SearchResult(def.Name, field.Name, metric, indexed && metric == "cosine" ? "pgvector-hnsw" : "pgvector-exact", embedderName,
            hits.Where(h => rows.ContainsKey(h.Id)).Select(h => new SearchHit(RecordDto.From(rows[h.Id]), h.Distance, Score(metric, h.Distance))).ToList());
    }

    private sealed class Hit
    {
        public string Id { get; set; } = "";
        public double Distance { get; set; }
    }

    private async Task<SearchResult> SearchInMemoryAsync(CollectionDef def, FieldDef field, List<FieldDef> fields, float[] query, string metric, int limit,
        Dictionary<string, string>? filter, string? embedderName, CancellationToken ct)
    {
        var scored = new List<(RecordRow Row, double Distance)>();
        await foreach (var r in db.Records.AsNoTracking().Where(r => r.ProjectId == def.ProjectId && r.Collection == def.Name && !r.Deleted)
                           .AsAsyncEnumerable().WithCancellation(ct))
        {
            var data = JsonNode.Parse(r.DataJson!)!.AsObject();
            if (data[field.Name] is not JsonArray a || a.Count != query.Length) continue;
            if (filter is not null && filter.Any(f => Text(data[f.Key]) != f.Value)) continue;
            var x = a.Select(n => n!.GetValue<float>()).ToArray();
            scored.Add((r, Distance(metric, x, query)));
        }

        return new SearchResult(def.Name, field.Name, metric, "in-memory", embedderName,
            scored.OrderBy(s => s.Distance).Take(limit).Select(s => new SearchHit(RecordDto.From(s.Row), s.Distance, Score(metric, s.Distance))).ToList());
    }

    private static string? Text(JsonNode? n) => n is null ? null : n.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : n.ToJsonString();

    /// <summary>The same distances pgvector gives: cosine distance (1 - cosine similarity), Euclidean, and negative inner product.</summary>
    public static double Distance(string metric, float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0, l2 = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
            l2 += (a[i] - b[i]) * (a[i] - b[i]);
        }

        return metric switch
        {
            "l2" => Math.Sqrt(l2),
            "inner" => -dot,
            _ => na == 0 || nb == 0 ? 1 : 1 - dot / (Math.Sqrt(na) * Math.Sqrt(nb)),
        };
    }

    /// <summary>Higher is closer: cosine similarity for cosine, the inner product for inner, and 1 / (1 + distance) for l2.</summary>
    private static double Score(string metric, double distance) => metric switch
    {
        "l2" => 1 / (1 + distance),
        "inner" => -distance,
        _ => 1 - distance,
    };

    // ---------------------------------------------------------------- Embedding status

    public async Task<IReadOnlyList<EmbeddingStatus>> StatusAsync(string projectId, CancellationToken ct)
    {
        var states = await db.Embeddings.AsNoTracking().Where(s => s.ProjectId == projectId).ToListAsync(ct);
        var defs = await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).OrderBy(c => c.Name).ToListAsync(ct);
        var result = new List<EmbeddingStatus>();
        foreach (var d in defs)
        {
            foreach (var f in Json.Read<List<FieldDef>>(d.FieldsJson).Where(f => f.Type == "vector" && f.EmbedFrom is { Length: > 0 }))
            {
                var s = states.FirstOrDefault(x => x.Collection == d.Name && x.Field == f.Name);
                result.Add(new EmbeddingStatus(d.Name, f.Name, f.EmbedFrom!, f.Dimensions ?? 0, s is null || s.BackfillAfterSeq is not null,
                    s?.LastSeq ?? 0, s?.Embedded ?? 0, s?.LastError, s?.UpdatedAt));
            }
        }

        return result;
    }
}
