using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Anchorbase.Api.Security;

/// <summary>
/// Browser apps on other websites calling a project's API. Each project lists the websites it allows (under
/// Authentication in the studio). A response never allows credentials, and the studio's own header is never allowed,
/// so a page on another site still cannot act with someone's studio sign-in: only with a key or an app user's token.
/// </summary>
public static partial class Cors
{
    public const string AllowHeaders = "authorization, content-type, apikey, x-api-key, prefer, range, if-match, x-client-info, idempotency-key, "
        + "tus-resumable, upload-length, upload-metadata, upload-offset, x-upsert, x-http-method-override";
    public const string ExposeHeaders = "content-range, etag, location, retry-after, x-anchorbase-sha256, anchorbase-region-endpoint, "
        + "tus-resumable, tus-version, tus-extension, tus-max-size, upload-offset, upload-length, upload-metadata, upload-expires";
    public const string AllowMethods = "GET, POST, PUT, PATCH, DELETE, OPTIONS";

    [GeneratedRegex(@"^/(?:v1/projects|storage/v1/(?:public|signed|render/image/(?:public|signed|authenticated)))/(prj_[A-Za-z0-9]+)(?:/|$)")]
    private static partial Regex ProjectPath();

    [GeneratedRegex(@"^https?://[a-z0-9.\-]+(:\d{1,5})?$")]
    private static partial Regex OriginPattern();

    /// <summary>Origins as browsers send them: scheme, host and port, lower-cased, no path. "*" allows any.</summary>
    public static List<string> CleanOrigins(IEnumerable<string> origins)
    {
        var clean = new List<string>();
        foreach (var raw in origins.Select(o => o.Trim().TrimEnd('/').ToLowerInvariant()).Where(o => o.Length > 0).Distinct())
        {
            if (raw != "*" && !OriginPattern().IsMatch(raw))
                throw new ApiError(422, "invalid", $"'{raw}' is not a website origin. Write it like https://app.example.com (no path), or * for any.");
            clean.Add(raw);
        }

        return clean;
    }

    /// <summary>The project a request is about, from its path, for requests made before routing knows (preflights).</summary>
    public static string? ProjectOf(PathString path) => ProjectPath().Match(path.Value ?? "") is { Success: true } m ? m.Groups[1].Value : null;

    public static async Task MiddlewareAsync(HttpContext http, Func<Task> next)
    {
        var origin = http.Request.Headers.Origin.ToString();
        var projectId = origin.Length > 0 ? ProjectOf(http.Request.Path) : null;
        if (projectId is null)
        {
            await next();
            return;
        }

        var scope = http.RequestServices.GetRequiredService<ProjectScope>();
        scope.ProjectId ??= projectId;
        var allowed = await AllowedAsync(http, projectId, origin.ToLowerInvariant());
        var preflight = HttpMethods.IsOptions(http.Request.Method) && http.Request.Headers.ContainsKey("Access-Control-Request-Method");
        if (allowed)
        {
            var h = http.Response.Headers;
            h.AccessControlAllowOrigin = origin;
            h.Vary = "Origin";
            h.AccessControlExposeHeaders = ExposeHeaders;
            if (preflight)
            {
                h.AccessControlAllowMethods = AllowMethods;
                h.AccessControlAllowHeaders = AllowHeaders;
                h.AccessControlMaxAge = "600";
            }
        }

        if (preflight)
        {
            // Answered here: a preflight carries no key, and the browser only needs the headers above (or their absence).
            http.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        await next();
    }

    private static async Task<bool> AllowedAsync(HttpContext http, string projectId, string origin)
    {
        var cache = http.RequestServices.GetRequiredService<IMemoryCache>();
        var origins = await cache.GetOrCreateAsync($"cors:{projectId}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            try
            {
                var db = http.RequestServices.GetRequiredService<AnchorDb>();
                var json = await db.AppAuthConfigs.AsNoTracking().Where(c => c.ProjectId == projectId).Select(c => c.AllowedOriginsJson).FirstOrDefaultAsync();
                return json is null ? [] : Json.Read<List<string>>(json);
            }
            catch (Exception e) when (e is InvalidOperationException or ApiError or Microsoft.Data.Sqlite.SqliteException or Npgsql.NpgsqlException)
            {
                return [];
            }
        }) ?? [];
        return origins.Contains("*") || origins.Contains(origin);
    }

    /// <summary>Forgets a project's origins after they change, on this server (others pick them up within 30 seconds).</summary>
    public static void Forget(IMemoryCache cache, string projectId) => cache.Remove($"cors:{projectId}");
}
