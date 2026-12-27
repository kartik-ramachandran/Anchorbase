using System.Security.Cryptography;
using System.Text;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Security;

/// <summary>
/// Admin: the platform key. Owner: a project owner key. Agent: an agent key. User: a signed-in person who is a member of
/// the project's organisation. AppUser: someone using the project's own app (signed in to it, or not yet: the publishable key).
/// </summary>
public enum PrincipalKind { Admin, Owner, Agent, User, AppUser }

/// <summary>
/// What an agent key may do with one collection ("*" for all). Agents get nothing they are not
/// granted, and a write needs a person's approval unless the grant says otherwise.
/// </summary>
public sealed record Grant(
    string Collection,
    bool Read = true,
    bool Write = false,
    bool Delete = false,
    bool RequireApproval = true,
    IReadOnlyList<string>? Fields = null,
    IReadOnlyList<string>? Masked = null,
    string? Rows = null,
    bool Schema = false);

/// <summary>Who made a change, as written to the audit log.</summary>
public sealed record Actor(string Id, string Name, string Kind);

/// <summary>
/// What a person may do in one project. admin: everything. editor: change data and approve. viewer: read only.
/// custom: exactly the grants listed, like SQL GRANT. none: no access.
/// </summary>
public static class ProjectRoles
{
    public const string Admin = "admin", Editor = "editor", Viewer = "viewer", Custom = "custom", None = "none";
    public static readonly string[] All = [Admin, Editor, Viewer, Custom, None];

    /// <summary>The grants a role stands for. Admin needs none: it is checked as full control.</summary>
    public static IReadOnlyList<Grant> GrantsFor(string role, IReadOnlyList<Grant>? custom) => role switch
    {
        Editor => [new Grant("*", Read: true, Write: true, Delete: true, RequireApproval: false)],
        Viewer => [new Grant("*", Read: true)],
        Custom => custom ?? [],
        _ => [],
    };
}

public sealed class Principal(
    string keyId, string name, PrincipalKind kind, string? projectId, IReadOnlyList<Grant> grants,
    string? projectRole = null, bool canApprove = false, Auth.AppUserContext? app = null, bool strongAuth = false)
{
    /// <summary>A person signed in with a second factor (an authenticator) or through their organisation's single sign-on.</summary>
    public bool StrongAuth { get; } = strongAuth;

    /// <summary>For an app user: who they are and the row rules they are held to.</summary>
    public Auth.AppUserContext? App { get; } = app;

    public string KeyId { get; } = keyId;
    public string Name { get; } = name;
    public PrincipalKind Kind { get; } = kind;
    public string? ProjectId { get; } = projectId;
    public IReadOnlyList<Grant> Grants { get; } = grants;

    /// <summary>For a signed-in person: their role in this project (see <see cref="ProjectRoles"/>).</summary>
    public string? ProjectRole { get; } = projectRole;

    /// <summary>Full control of the project: owner keys, and people who are project admins.</summary>
    public bool IsOwner => Kind == PrincipalKind.Owner || (Kind == PrincipalKind.User && ProjectRole == ProjectRoles.Admin);

    public bool IsAgent => Kind == PrincipalKind.Agent;
    public bool IsPerson => Kind == PrincipalKind.User;

    /// <summary>Can decide other people's and agents' proposals. Agents never can.</summary>
    public bool CanApprove => IsOwner || (IsPerson && (ProjectRole == ProjectRoles.Editor || (ProjectRole == ProjectRoles.Custom && canApprove)));

    /// <summary>Can read the whole audit log, which holds every row's before and after: only people who can read everything.</summary>
    public bool CanReadAudit => IsOwner || (IsPerson && ProjectRole is ProjectRoles.Editor or ProjectRoles.Viewer);

    public Actor Actor => new(KeyId, Name, Kind.ToString().ToLowerInvariant());

    /// <summary>
    /// The most specific grant wins: the exact name ("sales.orders"), then its schema ("sales.*"), then "*". Other kinds
    /// of resource are named "kind:name" ("topic:orders.created", "bucket:invoices"): the exact name, then the part
    /// before its first dot ("topic:orders.*"), then the whole kind ("topic:*"), then "*".
    /// </summary>
    public Grant? GrantFor(string collection)
    {
        var exact = Grants.FirstOrDefault(g => string.Equals(g.Collection, collection, StringComparison.Ordinal));
        if (exact is not null) return exact;
        var dot = collection.IndexOf('.');
        var colon = collection.IndexOf(':');
        if (colon > 0)
        {
            if (dot > colon + 1)
            {
                var byPrefix = Grants.FirstOrDefault(g => string.Equals(g.Collection, collection[..dot] + ".*", StringComparison.Ordinal));
                if (byPrefix is not null) return byPrefix;
            }

            var byKind = Grants.FirstOrDefault(g => string.Equals(g.Collection, collection[..(colon + 1)] + "*", StringComparison.Ordinal));
            if (byKind is not null) return byKind;
        }
        else if (dot > 0)
        {
            var schemaWide = collection[..dot] + ".*";
            var bySchema = Grants.FirstOrDefault(g => string.Equals(g.Collection, schemaWide, StringComparison.Ordinal));
            if (bySchema is not null) return bySchema;
        }
        else
        {
            var bySchema = Grants.FirstOrDefault(g => g.Collection == "public.*");
            if (bySchema is not null) return bySchema;
        }

        return Grants.FirstOrDefault(g => g.Collection == "*");
    }

    public bool CanRead(string collection) => IsOwner || GrantFor(collection)?.Read == true;

    public bool CanDo(string collection, string operation)
    {
        if (IsOwner) return true;
        var grant = GrantFor(collection);
        if (grant is null) return false;
        return operation == "delete" ? grant.Delete : grant.Write;
    }

    /// <summary>
    /// Owners and admins apply changes directly. Agents, and people with a custom grant that says so, go through
    /// approval: "their changes need approval" works for junior staff the same way it does for agents.
    /// </summary>
    public bool NeedsApproval(string collection) =>
        !IsOwner && (GrantFor(collection)?.RequireApproval ?? true);
}

/// <summary>Resolves the bearer key on each request to a <see cref="Principal"/>.</summary>
public sealed class KeyAuthMiddleware(RequestDelegate next)
{
    public const string ItemKey = "anchorbase.principal";

    public async Task InvokeAsync(HttpContext http, AnchorDb db, IOptions<AnchorOptions> options, Accounts.AccountService accounts,
        Microsoft.Extensions.Caching.Memory.IMemoryCache cache, Auth.AppAuthService appAuth)
    {
        var token = ReadToken(http.Request);
        if (token is not null)
        {
            // A project's own app users: an access token, or the publishable key before anyone signs in.
            Principal? principal;
            try { principal = await appAuth.ResolveAsync(token, http.RequestAborted); }
            catch (ApiError e)
            {
                await Infrastructure.ErrorResponse.WriteAsync(http, e);
                return;
            }

            if (principal is { Kind: PrincipalKind.AppUser } && !Auth.AppRules.PathAllowed(http.Request))
            {
                http.Response.StatusCode = StatusCodes.Status403Forbidden;
                await http.Response.WriteAsJsonAsync(new { error = "forbidden", message = "App users reach rows, GraphQL, realtime, functions and sign-in. The rest of the API is for project keys and the studio." });
                return;
            }

            if (principal is null && token.StartsWith(Mcp.McpOAuth.AccessPrefix, StringComparison.Ordinal))
            {
                // An MCP client signed in with OAuth: it acts as the agent key made for it, if that key still works.
                try
                {
                    principal = Mcp.McpOAuth.ReadAccess(http, token) is { } granted
                        ? await ResolveKeyIdAsync(granted.KeyId, granted.ProjectId, db, http.RequestAborted)
                        : null;
                }
                catch (ApiError e)
                {
                    await Infrastructure.ErrorResponse.WriteAsync(http, e);
                    return;
                }

                if (principal is null)
                {
                    http.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    http.Response.Headers.WWWAuthenticate = Mcp.McpOAuth.Challenge(http) + ", error=\"invalid_token\"";
                    await http.Response.WriteAsJsonAsync(new { error = "invalid_token", message = "The access token has expired or its connection was revoked." });
                    return;
                }
            }

            principal ??= await ResolveAsync(token, db, options.Value, cache, http.RequestAborted);
            if (principal is not null)
            {
                http.Items[ItemKey] = principal;
                if (principal.Kind is PrincipalKind.Owner or PrincipalKind.Agent && principal.ProjectId is { } used)
                    http.RequestServices.GetService<Services.ReadLog>()?.Touch(used, principal.KeyId);
            }
            else if (http.RequestServices.GetService<Regions.ControlPlane>() is { } directory
                     && await directory.RegionOfKeyAsync(Keys.Hash(token), http.RequestAborted) is { } region
                     && !string.Equals(region, options.Value.Region, StringComparison.OrdinalIgnoreCase))
            {
                // A key for a project in another region: say where it works, rather than "unknown key".
                var error = ApiError.WrongRegion("for this key", region, options.Value);
                await Infrastructure.ErrorResponse.WriteAsync(http, error);
                return;
            }
        }
        else if (http.Request.Cookies[Accounts.AccountService.CookieName] is { Length: > 0 } session
                 && await accounts.ResolveSessionAsync(session, http.RequestAborted) is { } user)
        {
            // A signed-in person (browser session). Keys always win over the cookie.
            http.Items[Accounts.AccountApi.UserItem] = user;
        }

        // Cookie-authenticated changes, and every sign-in form post, must carry the studio header. A page on another
        // site cannot add a custom header without a CORS preflight, which this server never grants: no CSRF. The one
        // exception is the SAML ACS, which a provider's page posts to: its signed response and the cookie this browser got
        // when it started the sign-in stand in for the header.
        var unsafeMethod = !HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method) && !HttpMethods.IsOptions(http.Request.Method);
        if (unsafeMethod && token is null
            && (http.Items.ContainsKey(Accounts.AccountApi.UserItem) || http.Request.Path.StartsWithSegments("/auth"))
            && !http.Request.Headers.ContainsKey(Accounts.AccountApi.StudioHeader)
            && !Accounts.SamlService.IsAcs(http.Request.Path))
        {
            http.Response.StatusCode = StatusCodes.Status403Forbidden;
            await http.Response.WriteAsJsonAsync(new { error = "csrf", message = $"Send the {Accounts.AccountApi.StudioHeader} header with this request." });
            return;
        }

        // The MCP endpoint is for agents and owners of one project; never anonymous, never the admin key.
        if (http.Request.Path.StartsWithSegments("/mcp")
            && http.Items[ItemKey] is not Principal { ProjectId: not null })
        {
            http.Response.StatusCode = StatusCodes.Status401Unauthorized;
            http.Response.Headers.WWWAuthenticate = Mcp.McpOAuth.Challenge(http); // How an MCP client finds out how to sign in.
            await http.Response.WriteAsJsonAsync(new
            {
                error = "unauthorized",
                message = "The MCP endpoint needs a project key: 'Authorization: Bearer <key>'.",
            });
            return;
        }

        await next(http);
    }

    public static string? ReadToken(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) return header[7..].Trim();
        var apiKey = request.Headers["X-Api-Key"].ToString();
        return string.IsNullOrWhiteSpace(apiKey) ? null : apiKey.Trim();
    }

    /// <summary>How long a key lookup is remembered. Revoking a key on this server takes effect at once; on others, within this time.</summary>
    public static readonly TimeSpan KeyCacheTime = TimeSpan.FromSeconds(10);

    public static string CacheKey(string keyHash) => $"apikey:{keyHash}";

    /// <summary>The principal for a key known by its id (an OAuth grant's key), with the same checks as a secret.</summary>
    internal static async Task<Principal?> ResolveKeyIdAsync(string keyId, string projectId, AnchorDb db, CancellationToken ct)
    {
        var key = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.Id == keyId && k.ProjectId == projectId && k.RevokedAt == null, ct);
        if (key is null || key.ExpiresAt is { } expires && expires <= Clock.Now()) return null;
        if (key.PausedAt is not null)
            throw new ApiError(403, "key_paused", key.PausedReason ?? "This key is paused. A person can resume it under Access in the studio.");
        return new Principal(key.Id, key.Name, key.Kind == "owner" ? PrincipalKind.Owner : PrincipalKind.Agent, key.ProjectId, Json.Read<List<Grant>>(key.GrantsJson));
    }

    internal static async Task<Principal?> ResolveAsync(
        string token, AnchorDb db, AnchorOptions options, Microsoft.Extensions.Caching.Memory.IMemoryCache cache, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(options.AdminKey)
            && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(options.AdminKey)))
        {
            return new Principal("admin", "platform admin", PrincipalKind.Admin, null, []);
        }

        var hash = Keys.Hash(token);
        if (!Microsoft.Extensions.Caching.Memory.CacheExtensions.TryGetValue(cache, CacheKey(hash), out ApiKey? key))
        {
            key = await db.ApiKeys.AsNoTracking().SingleOrDefaultAsync(k => k.KeyHash == hash && k.RevokedAt == null, ct);
            // Only keys that exist are remembered, so a newly created key works at once.
            if (key is not null) Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(cache, CacheKey(hash), key, KeyCacheTime);
        }

        if (key is null) return null;
        // An expired key is as good as revoked. A paused one says so, so whoever runs the agent knows why.
        if (key.ExpiresAt is { } expires && expires <= Clock.Now()) return null;
        if (key.PausedAt is not null)
            throw new ApiError(403, "key_paused", key.PausedReason ?? "This key is paused. A person can resume it under Access in the studio.");

        var kind = key.Kind == "owner" ? PrincipalKind.Owner : PrincipalKind.Agent;
        return new Principal(key.Id, key.Name, kind, key.ProjectId, Json.Read<List<Grant>>(key.GrantsJson));
    }
}

public sealed record ProjectAccess(Project Project, Principal Principal);

public static class Access
{
    public static Principal? GetPrincipal(this HttpContext http) => http.Items[KeyAuthMiddleware.ItemKey] as Principal;

    /// <summary>
    /// Checks that the caller's key belongs to the project and that the project lives in this
    /// deployment's region. Throws <see cref="ApiError"/> otherwise.
    /// </summary>
    public static async Task<ProjectAccess> ForProjectAsync(
        HttpContext http, AnchorDb db, AnchorOptions options, string projectId, bool ownerOnly = false)
    {
        var principal = http.GetPrincipal();
        if (principal is null && http.Items[Accounts.AccountApi.UserItem] is Accounts.SessionUser user)
        {
            principal = await http.RequestServices.GetRequiredService<Accounts.AccountService>()
                            .MemberPrincipalAsync(user, projectId, http.RequestAborted)
                        ?? throw new ApiError(404, "not_found", "No such project in your organisations.");
        }

        if (principal is null) throw new ApiError(401, "unauthorized", "Send a project key: 'Authorization: Bearer <key>', or sign in.");

        if (principal.Kind == PrincipalKind.Admin)
            throw new ApiError(403, "forbidden", "The platform admin key creates projects; it cannot read or change project data.");

        if (principal.ProjectId != projectId)
            throw new ApiError(404, "not_found", "No such project for this key.");

        var project = await Regions.Residency.RequireHereAsync(http.RequestServices, db, options, projectId, http.RequestAborted,
            "No such project for this key.");

        if (ownerOnly && !principal.IsOwner)
            throw new ApiError(403, "forbidden", "This needs an owner key.");

        // The kill switch: while a project's agents are paused, every agent key is refused (checked every few seconds).
        if (principal.IsAgent && !principal.KeyId.StartsWith("octa:", StringComparison.Ordinal))
        {
            var cache = http.RequestServices.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            var paused = await Microsoft.Extensions.Caching.Memory.CacheExtensions.GetOrCreateAsync(cache, $"agents-paused:{projectId}", async e =>
            {
                e.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(5);
                return (await Services.Governance.LoadAsync(db, projectId, http.RequestAborted)).AgentsPausedAt is not null;
            });
            if (paused) throw new ApiError(423, "agents_paused", "Every agent in this project is paused. A person can resume them in the studio.");
        }

        return new ProjectAccess(project, principal);
    }
}
