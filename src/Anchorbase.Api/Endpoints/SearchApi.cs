using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// One search box for the studio: tables by name, and rows by id or by any value in them. It shows only what the
/// person could see table by table: tables they may read, rows inside their row limits, and values outside their hidden
/// fields (a match only in a hidden field is not a match).
/// </summary>
public static class SearchApi
{
    public sealed record TableHit(string Name, string? Description);

    public sealed record RowHit(string Collection, string Id, string Snippet, DateTime UpdatedAt);

    public sealed record SearchResult(string Query, IReadOnlyList<TableHit> Tables, IReadOnlyList<RowHit> Rows);

    public static void MapSearch(this WebApplication app)
    {
        app.MapGet("/v1/projects/{projectId}/search", async (string projectId, string? q, int? limit, HttpContext http, AnchorDb db,
            IOptions<AnchorOptions> options, AdminService admin, CancellationToken ct) =>
        {
            var a = await Access.ForProjectAsync(http, db, options.Value, projectId);
            var p = a.Principal;
            if (p.Kind is not (PrincipalKind.Owner or PrincipalKind.User))
                throw new ApiError(403, "forbidden", "Search is for people in the studio. Agents query tables, which keeps a record of what they read.");
            var query = (q ?? "").Trim();
            if (query.Length < 2) throw new ApiError(422, "invalid", "Search for at least two characters.");
            if (query.Length > 200) query = query[..200];
            var take = Math.Clamp(limit ?? 20, 1, 50);

            var visible = (await admin.ListCollectionsAsync(p, projectId, ct)).Where(c => p.CanRead(c.Name)).ToList();
            var tables = visible.Where(c => c.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || (c.Description?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false))
                .Take(10).Select(c => new TableHit(c.Name, c.Description)).ToList();

            var names = visible.Select(c => c.Name).ToList();
            var pattern = "%" + query.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            // On PostgreSQL the row data is jsonb, so it is searched as text, in any case.
            var rows = db.Database.IsNpgsql()
                ? db.Records.FromSqlInterpolated($"""
                    SELECT * FROM "Records" WHERE "ProjectId" = {projectId}
                    AND ("Id" ILIKE {pattern} ESCAPE '\' OR "DataJson"::text ILIKE {pattern} ESCAPE '\')
                    """)
                : db.Records.Where(r => r.ProjectId == projectId && (EF.Functions.Like(r.Id, pattern, "\\") || EF.Functions.Like(r.DataJson!, pattern, "\\")));
            rows = rows.AsNoTracking().Where(r => !r.Deleted && names.Contains(r.Collection));
            // A few more than asked for: some may fall away to row limits or hidden fields.
            var candidates = await rows.OrderByDescending(r => r.UpdatedAt).Take(take * 5).ToListAsync(ct);

            var fields = new Dictionary<string, List<FieldDef>>();
            var hits = new List<RowHit>();
            foreach (var r in candidates)
            {
                if (hits.Count == take) break;
                var data = JsonNode.Parse(r.DataJson ?? "null");
                if (FieldAccess.RowFilter(p, r.Collection) is not null)
                {
                    if (!fields.TryGetValue(r.Collection, out var f))
                        fields[r.Collection] = f = Json.Read<List<FieldDef>>((await RecordService.FindCollectionAsync(db, projectId, r.Collection, ct))?.FieldsJson ?? "[]");
                    if (!FieldAccess.RowAllowed(p, r.Collection, r.Id, data, f)) continue;
                }
                var shaped = FieldAccess.Shape(p, r.Collection, data) as JsonObject;
                var snippet = Snippet(shaped, query);
                if (snippet is null && !r.Id.Contains(query, StringComparison.OrdinalIgnoreCase)) continue; // Matched only a hidden field.
                hits.Add(new RowHit(r.Collection, r.Id, snippet ?? Summary(shaped), r.UpdatedAt));
            }
            return Results.Ok(new SearchResult(query, tables, hits));
        });
    }

    /// <summary>The field that matched, as "field: value", or null when no visible value matches.</summary>
    private static string? Snippet(JsonObject? data, string query)
    {
        if (data is null) return null;
        foreach (var (name, value) in data)
        {
            if (value is null) continue;
            var text = value is JsonValue v && v.TryGetValue<string>(out var s) ? s : value.ToJsonString();
            if (name.Contains(query, StringComparison.OrdinalIgnoreCase) || text.Contains(query, StringComparison.OrdinalIgnoreCase))
                return $"{name}: {Clip(text, query)}";
        }
        return null;
    }

    private static string Summary(JsonObject? data) =>
        data is null ? "" : string.Join(" · ", data.Take(3).Select(kv => $"{kv.Key}: {Clip(kv.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : kv.Value?.ToJsonString() ?? "", "")}"));

    private static string Clip(string text, string query)
    {
        const int room = 80;
        if (text.Length <= room) return text;
        var at = query.Length == 0 ? 0 : Math.Max(0, text.IndexOf(query, StringComparison.OrdinalIgnoreCase) - 20);
        var piece = text.Substring(at, Math.Min(room, text.Length - at));
        return (at > 0 ? "…" : "") + piece + (at + piece.Length < text.Length ? "…" : "");
    }
}
