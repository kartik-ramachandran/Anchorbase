using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Services;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>The SQL editor: queries on silver, and changes written through Anchorbase (see <see cref="SqlEditor"/>).</summary>
public static class SqlApi
{
    public sealed record RunBody(string? Query, bool? Preview, int? MaxRows);

    public static void MapSql(this WebApplication app)
    {
        app.MapPost("/v1/projects/{projectId}/sql", async (string projectId, RunBody body, HttpContext http, SqlEditor editor, CancellationToken ct) =>
        {
            var a = await Security.Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId);
            var results = await editor.RunAsync(a.Principal, projectId, body.Query ?? "", body.Preview ?? false, body.MaxRows ?? 1000, ct);
            return Results.Ok(new { results });
        });
    }
}
