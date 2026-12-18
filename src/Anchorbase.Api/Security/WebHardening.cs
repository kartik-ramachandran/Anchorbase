using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Anchorbase.Api.Infrastructure;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Security;

/// <summary>What every response carries, which proxies are believed, and how fast one key may go.</summary>
public static class WebHardening
{
    /// <summary>
    /// The studio's pages load only their own scripts (no inline script anywhere), so script-src is 'self' alone. Styles
    /// allow inline style attributes, which the studio sets on elements. Nothing may frame these pages.
    /// </summary>
    public const string PageCsp =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; font-src 'self'; " +
        "connect-src 'self'; media-src 'self' blob:; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'";

    /// <summary>Believes X-Forwarded-For and X-Forwarded-Proto only from the proxies the settings name.</summary>
    public static void AddProxy(IServiceCollection services, ProxyOptions proxy)
    {
        if (!proxy.Enabled) return;
        services.Configure<ForwardedHeadersOptions>(o =>
        {
            o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto | ForwardedHeaders.XForwardedHost;
            o.ForwardLimit = Math.Max(1, proxy.ForwardLimit);
            o.KnownProxies.Clear();
            o.KnownIPNetworks.Clear();
            foreach (var ip in proxy.KnownProxies) o.KnownProxies.Add(IPAddress.Parse(ip.Trim()));
            foreach (var net in proxy.KnownNetworks) o.KnownIPNetworks.Add(System.Net.IPNetwork.Parse(net.Trim()));
        });
    }

    /// <summary>Security headers on every response, and a content security policy on pages.</summary>
    public static Task HeadersAsync(HttpContext http, Func<Task> next)
    {
        http.Response.OnStarting(() =>
        {
            var h = http.Response.Headers;
            h["X-Content-Type-Options"] = "nosniff";
            h["Referrer-Policy"] = "strict-origin-when-cross-origin";
            h["X-Frame-Options"] = "DENY";
            h["Cross-Origin-Opener-Policy"] = "same-origin";
            h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
            if (http.Response.ContentType?.StartsWith("text/html", StringComparison.OrdinalIgnoreCase) == true && !h.ContainsKey("Content-Security-Policy"))
                h["Content-Security-Policy"] = PageCsp;
            return Task.CompletedTask;
        });
        return next();
    }

    /// <summary>
    /// A fixed window per caller across the API, MCP, GraphQL and A2A: by key (hashed), else by session, else by address.
    /// Health checks, the studio's files and sign-in (which has its own, stricter limit) are not counted.
    /// </summary>
    public static PartitionedRateLimiter<HttpContext> PerKey() =>
        PartitionedRateLimiter.Create<HttpContext, string>(http =>
        {
            var limit = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value.RequestsPerMinutePerKey;
            var path = http.Request.Path;
            var counted = path.StartsWithSegments("/v1") || path.StartsWithSegments("/mcp") || path.StartsWithSegments("/graphql") || path.StartsWithSegments("/a2a") || path.StartsWithSegments("/oauth");
            if (limit <= 0 || !counted) return RateLimitPartition.GetNoLimiter("free");

            var who = KeyAuthMiddleware.ReadToken(http.Request) is { } token
                ? "k:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)))[..24]
                : http.Request.Cookies[Accounts.AccountService.CookieName] is { Length: > 0 } session
                    ? "s:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(session)))[..24]
                    : "a:" + (http.Connection.RemoteIpAddress?.ToString() ?? "local");
            return RateLimitPartition.GetFixedWindowLimiter(who, _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = limit,
                Window = TimeSpan.FromMinutes(1),
            });
        });
}
