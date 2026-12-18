using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Accounts;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Mcp;

/// <summary>
/// OAuth 2.1 for the MCP endpoint, as the MCP authorization spec describes: protected-resource metadata (RFC 9728) and
/// authorization-server metadata (RFC 8414), dynamic client registration (RFC 7591), the authorization code flow with
/// PKCE (S256 only), and rotating refresh tokens. A person signed in to the studio picks the project and what the client
/// may do; the client then works as an agent key made for it, so everything that holds agents (grants, approvals,
/// policies, budgets, pausing, the audit log) holds it too. Revoking that key under Access ends the connection.
/// </summary>
public static class McpOAuth
{
    public const string AccessPrefix = "ab_oat_";
    public const string RefreshPrefix = "ab_ort_";
    private const string CodePrefix = "ab_oac_";
    public static readonly TimeSpan AccessLife = TimeSpan.FromHours(1);
    public static readonly TimeSpan RefreshLife = TimeSpan.FromDays(60);
    private static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(5);

    /// <summary>What a person can let a client do.</summary>
    public static readonly Dictionary<string, (string Label, Grant[] Grants)> Access = new()
    {
        ["read"] = ("Read every table", [new Grant("*", Read: true, Write: false, Delete: false, RequireApproval: true)]),
        ["propose"] = ("Read, and propose changes that a person approves", [new Grant("*", Read: true, Write: true, Delete: true, RequireApproval: true)]),
    };

    private static IDataProtector Protector(HttpContext http) =>
        http.RequestServices.GetRequiredService<IDataProtectionProvider>().CreateProtector("Anchorbase.McpOAuth.v1");

    public static string Base(HttpContext http)
    {
        var configured = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value.PublicUrl;
        return string.IsNullOrWhiteSpace(configured) ? $"{http.Request.Scheme}://{http.Request.Host}" : configured.TrimEnd('/');
    }

    /// <summary>The header a 401 from /mcp carries, so a client can find out how to sign in.</summary>
    public static string Challenge(HttpContext http) =>
        $"Bearer resource_metadata=\"{Base(http)}/.well-known/oauth-protected-resource/mcp\"";

    /// <summary>The project an access token is for (so the request opens the right database), or null.</summary>
    public static (string ProjectId, string KeyId)? ReadAccess(HttpContext http, string token)
    {
        if (!token.StartsWith(AccessPrefix, StringComparison.Ordinal)) return null;
        try
        {
            var parts = Protector(http).Unprotect(token[AccessPrefix.Length..]).Split('|');
            if (parts.Length != 3 || !long.TryParse(parts[2], out var exp) || DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return null;
            return (parts[0], parts[1]);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    private static string AccessToken(HttpContext http, string projectId, string keyId) =>
        AccessPrefix + Protector(http).Protect($"{projectId}|{keyId}|{DateTimeOffset.UtcNow.Add(AccessLife).ToUnixTimeSeconds()}");

    private static string Hash(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    private static string Pkce(string verifier) => AnchorKeys.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static void MapMcpOAuth(this WebApplication app)
    {
        // ---- Discovery ----
        IResult Resource(HttpContext http) => Results.Ok(new
        {
            resource = $"{Base(http)}/mcp",
            authorization_servers = new[] { Base(http) },
            bearer_methods_supported = new[] { "header" },
            scopes_supported = new[] { "mcp" },
            resource_name = "Anchorbase",
            resource_documentation = $"{Base(http)}/app#docs",
        });
        app.MapGet("/.well-known/oauth-protected-resource", Resource);
        app.MapGet("/.well-known/oauth-protected-resource/mcp", Resource);

        app.MapGet("/.well-known/oauth-authorization-server", (HttpContext http) => Results.Ok(new
        {
            issuer = Base(http),
            authorization_endpoint = $"{Base(http)}/oauth/authorize",
            token_endpoint = $"{Base(http)}/oauth/token",
            registration_endpoint = $"{Base(http)}/oauth/register",
            revocation_endpoint = $"{Base(http)}/oauth/revoke",
            response_types_supported = new[] { "code" },
            grant_types_supported = new[] { "authorization_code", "refresh_token" },
            code_challenge_methods_supported = new[] { "S256" },
            token_endpoint_auth_methods_supported = new[] { "none" },
            scopes_supported = new[] { "mcp" },
        }));

        // ---- Dynamic client registration ----
        app.MapPost("/oauth/register", async (JsonObject body, ControlDb control, CancellationToken ct) =>
        {
            var uris = (body["redirect_uris"] as JsonArray ?? []).Select(u => u?.GetValue<string>() ?? "").ToList();
            if (uris.Count == 0 || uris.Count > 10 || uris.Any(u => !RedirectAllowed(u)))
                return Error(400, "invalid_redirect_uri", "Give redirect_uris: https addresses, http on localhost, or an app's own scheme.");
            var name = (body["client_name"]?.GetValue<string>() ?? "MCP client").Trim();
            var client = new OAuthClient
            {
                Id = Ids.New("mcpc"), Name = name.Length > 80 ? name[..80] : name, RedirectUrisJson = Json.Write(uris), CreatedAt = Clock.Now(),
            };
            control.OAuthClients.Add(client);
            await control.SaveChangesAsync(ct);
            return Results.Json(new
            {
                client_id = client.Id, client_name = client.Name, redirect_uris = uris, token_endpoint_auth_method = "none",
                grant_types = new[] { "authorization_code", "refresh_token" }, response_types = new[] { "code" },
                client_id_issued_at = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            }, statusCode: 201);
        });

        // ---- Authorize: the studio's consent page, then its calls ----
        app.MapGet("/oauth/authorize", async (HttpContext http, ControlDb control, IWebHostEnvironment env, CancellationToken ct) =>
        {
            var (problem, _) = await CheckRequestAsync(http, http.Request.Query, control, ct);
            if (problem is not null) return Results.Content(ErrorPage(problem), "text/html");
            if (http.GetUser() is null) return Results.Redirect($"/login?next={Uri.EscapeDataString("/oauth/authorize" + http.Request.QueryString)}");
            http.Response.Headers.CacheControl = "no-store";
            return Results.File(Path.Combine(env.WebRootPath, "oauth.html"), "text/html");
        });

        app.MapGet("/oauth/request", async (HttpContext http, ControlDb control, AccountService accounts, CancellationToken ct) =>
        {
            var (problem, client) = await CheckRequestAsync(http, http.Request.Query, control, ct);
            if (problem is not null) return Error(400, "invalid_request", problem);
            var who = http.GetUser() ?? throw new ApiError(401, "signed_out", "Sign in first.");
            return Results.Ok(new
            {
                client = new { name = client!.Name, redirectHost = Host(http.Request.Query["redirect_uri"].ToString()) },
                user = new { who.User.Name, who.User.Email },
                projects = await ManagedProjectsAsync(http, who, control, accounts, ct),
                access = Access.Select(a => new { value = a.Key, label = a.Value.Label }),
            });
        });

        app.MapPost("/oauth/approve", async (ApproveBody body, HttpContext http, ControlDb control, AccountService accounts, CancellationToken ct) =>
        {
            var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(body.Query ?? "");
            var (problem, _) = await CheckRequestAsync(http, query, control, ct);
            if (problem is not null) throw new ApiError(400, "invalid_request", problem);
            var redirect = query["redirect_uri"].ToString();
            var state = query["state"].ToString();
            if (body.Deny == true) return Results.Ok(new { redirect = Append(redirect, ("error", "access_denied"), ("state", state)) });

            var who = http.GetUser() ?? throw new ApiError(401, "signed_out", "Sign in first.");
            if (!Access.ContainsKey(body.Access ?? "")) throw new ApiError(422, "invalid", "Choose what the client may do.");
            var projectId = body.ProjectId ?? "";
            if (!(await ManagedProjectsAsync(http, who, control, accounts, ct)).Any(p => p.Id == projectId))
                throw new ApiError(403, "forbidden", "Choose a project you administer.");
            var name = string.IsNullOrWhiteSpace(body.Name) ? $"{(await control.OAuthClients.FindAsync([query["client_id"].ToString()], ct))!.Name} (MCP)" : body.Name.Trim();
            var payload = Json.Write(new CodePayload(query["client_id"]!, redirect, query["code_challenge"]!, projectId, who.User.Id, name, body.Access!,
                DateTimeOffset.UtcNow.Add(CodeLife).ToUnixTimeSeconds()));
            var code = CodePrefix + Protector(http).Protect(payload);
            return Results.Ok(new { redirect = Append(redirect, ("code", code), ("state", state)) });
        });

        // ---- Token: a code for the first tokens, a refresh token for the next ----
        app.MapPost("/oauth/token", async (HttpContext http, ControlDb control, CancellationToken ct) =>
        {
            var form = await http.Request.ReadFormAsync(ct);
            return form["grant_type"].ToString() switch
            {
                "authorization_code" => await ExchangeCodeAsync(http, form, control, ct),
                "refresh_token" => await RefreshAsync(http, form, control, ct),
                _ => Error(400, "unsupported_grant_type", "grant_type is authorization_code or refresh_token."),
            };
        }).DisableAntiforgery();

        app.MapPost("/oauth/revoke", async (HttpContext http, ControlDb control, CancellationToken ct) =>
        {
            var form = await http.Request.ReadFormAsync(ct);
            var token = form["token"].ToString();
            if (token.StartsWith(RefreshPrefix, StringComparison.Ordinal))
                await control.OAuthGrants.Where(g => g.RefreshHash == Hash(token)).ExecuteUpdateAsync(u => u.SetProperty(g => g.RevokedAt, Clock.Now()), ct);
            return Results.Ok(); // RFC 7009: the same answer whether or not the token was known.
        }).DisableAntiforgery();
    }

    public sealed record ApproveBody(string? Query, string? ProjectId, string? Access, string? Name, bool? Deny);

    private sealed record CodePayload(string Client, string Redirect, string Challenge, string Project, string User, string Name, string Access, long Exp);

    private sealed record ManagedProject(string Id, string Name, string Region, string? Organization);

    /// <summary>Projects in this region the person administers: those they may connect a client to.</summary>
    private static async Task<List<ManagedProject>> ManagedProjectsAsync(HttpContext http, SessionUser who, ControlDb control, AccountService accounts, CancellationToken ct)
    {
        var region = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value.Region;
        var orgs = await control.Memberships.AsNoTracking().Where(m => m.UserId == who.User.Id).Select(m => m.OrganizationId).ToListAsync(ct);
        var names = await control.Organizations.AsNoTracking().Where(o => orgs.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Name, ct);
        var projects = await control.Directory.AsNoTracking().Where(d => d.OrganizationId != null && orgs.Contains(d.OrganizationId)).OrderBy(d => d.Name).ToListAsync(ct);
        var result = new List<ManagedProject>();
        foreach (var p in projects.Where(p => string.Equals(p.Region, region, StringComparison.OrdinalIgnoreCase)))
            if (await accounts.MemberPrincipalAsync(who, p.ProjectId, ct) is { IsOwner: true })
                result.Add(new ManagedProject(p.ProjectId, p.Name, p.Region, names.GetValueOrDefault(p.OrganizationId!)));
        return result;
    }

    /// <summary>Checks an authorization request. Returns a problem to show (never redirected: the redirect is not yet trusted), and the client.</summary>
    private static async Task<(string? Problem, OAuthClient? Client)> CheckRequestAsync(HttpContext http, IEnumerable<KeyValuePair<string, Microsoft.Extensions.Primitives.StringValues>> raw, ControlDb control, CancellationToken ct)
    {
        var q = raw.ToDictionary(kv => kv.Key, kv => kv.Value.ToString());
        var client = q.TryGetValue("client_id", out var id) ? await control.OAuthClients.AsNoTracking().SingleOrDefaultAsync(c => c.Id == id, ct) : null;
        if (client is null) return ("This application is not registered with this Anchorbase.", null);
        if (!q.TryGetValue("redirect_uri", out var redirect) || !Json.Read<List<string>>(client.RedirectUrisJson).Contains(redirect))
            return ("The address to return to is not one this application registered.", client);
        if (q.GetValueOrDefault("response_type") != "code") return ("Only response_type=code is supported.", client);
        if (string.IsNullOrEmpty(q.GetValueOrDefault("code_challenge")) || q.GetValueOrDefault("code_challenge_method") != "S256")
            return ("The application must use PKCE with S256.", client);
        if (q.TryGetValue("resource", out var resource) && resource.Length > 0 && resource.TrimEnd('/') != $"{Base(http)}/mcp")
            return ($"This server only grants access to {Base(http)}/mcp.", client);
        return (null, client);
    }

    private static async Task<IResult> ExchangeCodeAsync(HttpContext http, IFormCollection form, ControlDb control, CancellationToken ct)
    {
        var code = form["code"].ToString();
        CodePayload? c = null;
        if (code.StartsWith(CodePrefix, StringComparison.Ordinal))
        {
            try { c = Json.Read<CodePayload>(Protector(http).Unprotect(code[CodePrefix.Length..])); }
            catch (CryptographicException) { c = null; }
        }

        if (c is null || DateTimeOffset.UtcNow.ToUnixTimeSeconds() > c.Exp) return Error(400, "invalid_grant", "The code is not valid, or has expired.");
        if (c.Client != form["client_id"].ToString() || c.Redirect != form["redirect_uri"].ToString())
            return Error(400, "invalid_grant", "The code was issued to another client or address.");
        if (Pkce(form["code_verifier"].ToString()) != c.Challenge) return Error(400, "invalid_grant", "code_verifier does not match the code_challenge.");
        if (await control.OAuthGrants.AnyAsync(g => g.CodeHash == Hash(code), ct)) return Error(400, "invalid_grant", "The code was already used.");

        // The person must still administer the project; the key is made as them, so the project's log says who let it in.
        // In a scope of the project's own: this request's has no project in its path, so its database is the home one.
        using var scope = http.RequestServices.GetRequiredService<IServiceScopeFactory>().CreateProjectScope(c.Project);
        var user = await control.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == c.User, ct);
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        if (user is null || await accounts.MemberPrincipalAsync(user, c.Project, false, ct) is not { IsOwner: true } person)
            return Error(400, "invalid_grant", "The person who approved this no longer administers the project.");

        var created = await scope.ServiceProvider.GetRequiredService<AdminService>()
            .CreateKeyAsync(person, c.Project, c.Name, "agent", null, Access[c.Access].Grants, ct);
        var refresh = RefreshPrefix + Keys.New();
        control.OAuthGrants.Add(new OAuthGrant
        {
            Id = Ids.New("oag"), ClientId = c.Client, UserId = c.User, ProjectId = c.Project, KeyId = created.Key.Id, CodeHash = Hash(code),
            RefreshHash = Hash(refresh), RefreshExpiresAt = Clock.Now().Add(RefreshLife), CreatedAt = Clock.Now(),
        });
        await control.OAuthClients.Where(x => x.Id == c.Client).ExecuteUpdateAsync(u => u.SetProperty(x => x.LastUsedAt, Clock.Now()), ct);
        try { await control.SaveChangesAsync(ct); }
        catch (DbUpdateException) { return Error(400, "invalid_grant", "The code was already used."); }
        return Tokens(http, c.Project, created.Key.Id, refresh);
    }

    private static async Task<IResult> RefreshAsync(HttpContext http, IFormCollection form, ControlDb control, CancellationToken ct)
    {
        var token = form["refresh_token"].ToString();
        var grant = await control.OAuthGrants.SingleOrDefaultAsync(g => g.RefreshHash == Hash(token), ct);
        if (grant is null || grant.RevokedAt is not null || grant.RefreshExpiresAt < Clock.Now() || grant.ClientId != form["client_id"].ToString())
            return Error(400, "invalid_grant", "The refresh token is not valid.");

        // The key behind it must still be usable: revoked or expired ends the connection; paused is said on use.
        await using var db = http.RequestServices.GetRequiredService<ProjectDatabases>().Open(grant.ProjectId);
        var key = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.Id == grant.KeyId, ct);
        if (key is null || key.RevokedAt is not null || key.ExpiresAt <= Clock.Now())
        {
            grant.RevokedAt = Clock.Now();
            await control.SaveChangesAsync(ct);
            return Error(400, "invalid_grant", "The connection was revoked in the studio.");
        }

        var next = RefreshPrefix + Keys.New();
        grant.RefreshHash = Hash(next);
        grant.RefreshExpiresAt = Clock.Now().Add(RefreshLife);
        await control.SaveChangesAsync(ct);
        return Tokens(http, grant.ProjectId, grant.KeyId, next);
    }

    private static IResult Tokens(HttpContext http, string projectId, string keyId, string refresh)
    {
        http.Response.Headers.CacheControl = "no-store";
        return Results.Ok(new
        {
            access_token = AccessToken(http, projectId, keyId), token_type = "Bearer", expires_in = (int)AccessLife.TotalSeconds,
            refresh_token = refresh, scope = "mcp",
        });
    }

    private static IResult Error(int status, string error, string description) =>
        Results.Json(new { error, error_description = description }, statusCode: status);

    /// <summary>https anywhere, http only on this machine (desktop clients), or an app's own scheme; never script or data.</summary>
    private static bool RedirectAllowed(string uri)
    {
        if (!Uri.TryCreate(uri, UriKind.Absolute, out var u) || !string.IsNullOrEmpty(u.Fragment)) return false;
        return u.Scheme switch
        {
            "https" => true,
            "http" => u.IsLoopback,
            "javascript" or "data" or "file" or "vbscript" or "blob" or "about" => false,
            _ => u.Scheme.Contains('.') || u.Scheme.Length >= 3,
        };
    }

    private static string Host(string uri) => Uri.TryCreate(uri, UriKind.Absolute, out var u) ? (u.IsLoopback ? "this computer" : u.Host.Length > 0 ? u.Host : u.Scheme) : uri;

    private static string Append(string uri, params (string Key, string Value)[] pairs)
    {
        var sb = new StringBuilder(uri);
        var first = !uri.Contains('?');
        foreach (var (k, v) in pairs.Where(p => !string.IsNullOrEmpty(p.Value)))
        {
            sb.Append(first ? '?' : '&').Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));
            first = false;
        }

        return sb.ToString();
    }

    private static string ErrorPage(string problem) =>
        $"<!DOCTYPE html><html lang=en><head><meta charset=utf-8><title>Cannot connect</title><link rel=stylesheet href=/design.css><link rel=stylesheet href=/console.css></head>" +
        $"<body class=studio><main class=signin><div class=signin-card><h1>Cannot connect</h1><p>{System.Net.WebUtility.HtmlEncode(problem)}</p></div></main></body></html>";
}
