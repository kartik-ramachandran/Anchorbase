using System.Net.Http.Headers;
using System.Security.Claims;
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
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Anchorbase.Api.Auth;

public sealed record AppUserDto(
    string Id, string Email, bool Confirmed, DateTime CreatedAt, DateTime? LastSignInAt, bool Disabled, bool Mfa, IReadOnlyList<string> Providers, JsonNode? Metadata)
{
    /// <summary>What the project says about the user, for policies: the user sees it but cannot change it.</summary>
    public JsonNode? Claims { get; init; }

    /// <summary>The user's phone number in E.164, once confirmed with a code. Null for none.</summary>
    public string? Phone { get; init; }

    public bool PhoneConfirmed { get; init; }
}

public sealed record AppSession(string AccessToken, string TokenType, int ExpiresIn, long ExpiresAt, string RefreshToken, AppUserDto User);

/// <summary>A password was right but a second factor is needed: send the code with this token to /auth/mfa/verify.</summary>
public sealed record MfaChallenge(bool MfaRequired, string MfaToken);

public sealed record ProviderBody(string Id, string Kind, string? Name, string ClientId, string? ClientSecret, string? Authority, bool? Enabled);

public sealed record AppAuthConfigBody(
    bool? Enabled, bool? AllowSignUp, bool? PasswordSignIn, bool? ConfirmEmail, bool? MagicLinks, bool? RequireMfa,
    string? SiteUrl, List<string>? RedirectUrls, int? AccessTokenMinutes, List<ProviderBody>? Providers, List<AppTableRule>? Rules,
    List<string>? AllowedOrigins = null, List<AppBucketRule>? StorageRules = null, bool? PhoneSignIn = null);

public sealed record AppAuthConfigDto(
    bool Enabled, bool AllowSignUp, bool PasswordSignIn, bool ConfirmEmail, bool MagicLinks, bool RequireMfa, string? SiteUrl,
    IReadOnlyList<string> RedirectUrls, string PublicKey, int AccessTokenMinutes, IReadOnlyList<object> Providers, IReadOnlyList<AppTableRule> Rules,
    int Users, DateTime UpdatedAt, string UpdatedBy, IReadOnlyList<string> AllowedOrigins)
{
    public IReadOnlyList<AppBucketRule> StorageRules { get; init; } = [];

    /// <summary>Sign-in by phone with a code sent by text message.</summary>
    public bool PhoneSignIn { get; init; }

    /// <summary>Which SMS provider this server uses (outbox or twilio). Never its settings.</summary>
    public string SmsProvider { get; init; } = "outbox";
}

/// <summary>
/// Sign-in for a project's own app users, apart from the people who run the project in the studio: email and password
/// (with confirmation), magic links, password recovery, codes sent by text message, authenticator-app codes, and OAuth /
/// OpenID Connect providers.
/// Users get short-lived access tokens (JWT, HS256, signed with the project's own secret) and refresh tokens that turn
/// over on each use. What a token may do with each table is set by the project's rules (<see cref="AppTableRule"/>).
/// </summary>
public sealed class AppAuthService(
    AnchorDb db, ProjectWriter writer, IDataProtectionProvider protection, EmailSender email, IHttpClientFactory http,
    IOptions<AnchorOptions> options, IMemoryCache cache, Data.ProjectDatabases databases, Regions.ControlPlane directory, ISmsSender sms)
{
    public const string HttpClientName = "app-auth";
    private const string Purpose = "Anchorbase.AppAuth";
    private const string Issuer = "anchorbase";
    private const string Audience = "authenticated";
    private static readonly TimeSpan RefreshLife = TimeSpan.FromDays(30);
    private static readonly TimeSpan LinkLife = TimeSpan.FromHours(1);

    private IDataProtector Protector => protection.CreateProtector(Purpose);
    private int Iterations => options.Value.PasswordIterations;

    // ---------------------------------------------------------------- Settings

    private static string NewSecret(int bytes = 32) => Base64UrlEncoder.Encode(RandomNumberGenerator.GetBytes(bytes));

    private async Task<AppAuthConfig> ConfigAsync(string projectId, CancellationToken ct, bool track = false)
    {
        var query = track ? db.AppAuthConfigs : db.AppAuthConfigs.AsNoTracking();
        var config = await query.SingleOrDefaultAsync(c => c.ProjectId == projectId, ct);
        if (config is not null) return config;
        config = new AppAuthConfig
        {
            ProjectId = projectId, PublicKey = "pk_" + NewSecret(24), JwtSecretProtected = Protector.Protect(NewSecret(48)),
            UpdatedAt = Clock.Now(), UpdatedBy = "Anchorbase",
        };
        db.AppAuthConfigs.Add(config);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            // Two first requests at once: use the one that won.
            db.ChangeTracker.Clear();
            return await query.SingleAsync(c => c.ProjectId == projectId, ct);
        }

        await RegisterPublicKeyAsync(projectId, config.PublicKey, ct);
        return config;
    }

    private async Task<AppAuthConfig> EnabledAsync(string projectId, CancellationToken ct)
    {
        var config = await ConfigAsync(projectId, ct);
        if (!config.Enabled) throw new ApiError(404, "auth_off", "Sign-in for app users is off for this project. Turn it on under Authentication in the studio.");
        return config;
    }

    private static void RequireOwner(Principal p)
    {
        if (!p.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin manages sign-in for app users.");
    }

    public async Task<AppAuthConfigDto> GetConfigAsync(Principal owner, string projectId, CancellationToken ct)
    {
        RequireOwner(owner);
        return await DtoAsync(await ConfigAsync(projectId, ct), ct);
    }

    private async Task<AppAuthConfigDto> DtoAsync(AppAuthConfig c, CancellationToken ct) => new(
        c.Enabled, c.AllowSignUp, c.PasswordSignIn, c.ConfirmEmail, c.MagicLinks, c.RequireMfa, c.SiteUrl, Json.Read<List<string>>(c.RedirectUrlsJson),
        c.PublicKey, c.AccessTokenMinutes,
        Json.Read<List<AppProvider>>(c.ProvidersJson).Select(p => (object)new { p.Id, p.Kind, p.Name, p.ClientId, p.Authority, p.Enabled, hasSecret = p.ClientSecretProtected is not null }).ToList(),
        Json.Read<List<AppTableRule>>(c.RulesJson), await db.AppUsers.CountAsync(u => u.ProjectId == c.ProjectId, ct), c.UpdatedAt, c.UpdatedBy,
        Json.Read<List<string>>(c.AllowedOriginsJson))
    {
        StorageRules = Json.Read<List<AppBucketRule>>(c.StorageRulesJson), PhoneSignIn = c.PhoneSignIn, SmsProvider = sms.Name,
    };

    public async Task<AppAuthConfigDto> UpdateConfigAsync(Principal owner, string projectId, AppAuthConfigBody body, CancellationToken ct)
    {
        RequireOwner(owner);
        await ConfigAsync(projectId, ct);
        var dto = await writer.WriteAsync(projectId, async scope =>
        {
            var c = await scope.Db.AppAuthConfigs.SingleAsync(x => x.ProjectId == projectId, ct);
            var before = Json.Write(new { c.Enabled, c.AllowSignUp, c.PasswordSignIn, c.ConfirmEmail, c.MagicLinks, c.PhoneSignIn, c.RequireMfa, c.SiteUrl, c.RedirectUrlsJson, c.RulesJson, providers = Json.Read<List<AppProvider>>(c.ProvidersJson).Select(p => p.Id) });
            if (body.Enabled is { } enabled) c.Enabled = enabled;
            if (body.AllowSignUp is { } signUp) c.AllowSignUp = signUp;
            if (body.PasswordSignIn is { } password) c.PasswordSignIn = password;
            if (body.ConfirmEmail is { } confirm) c.ConfirmEmail = confirm;
            if (body.MagicLinks is { } magic) c.MagicLinks = magic;
            if (body.PhoneSignIn is { } phone) c.PhoneSignIn = phone;
            if (body.RequireMfa is { } mfa) c.RequireMfa = mfa;
            if (body.SiteUrl is not null) c.SiteUrl = string.IsNullOrWhiteSpace(body.SiteUrl) ? null : AbsoluteUrl(body.SiteUrl);
            if (body.RedirectUrls is not null) c.RedirectUrlsJson = Json.Write(body.RedirectUrls.Where(u => !string.IsNullOrWhiteSpace(u)).Select(AbsoluteUrl).Distinct().ToList());
            if (body.AccessTokenMinutes is { } minutes) c.AccessTokenMinutes = Math.Clamp(minutes, 5, 24 * 60);
            if (body.AllowedOrigins is not null) c.AllowedOriginsJson = Json.Write(Security.Cors.CleanOrigins(body.AllowedOrigins));
            if (body.Providers is not null)
            {
                var old = Json.Read<List<AppProvider>>(c.ProvidersJson).ToDictionary(p => p.Id);
                var list = new List<AppProvider>();
                foreach (var p in body.Providers)
                {
                    var kind = p.Kind.Trim().ToLowerInvariant();
                    if (kind is not ("google" or "github" or "microsoft" or "oidc")) throw new ApiError(422, "invalid", $"Provider kind is google, github, microsoft or oidc, not '{p.Kind}'.");
                    var id = string.IsNullOrWhiteSpace(p.Id) ? kind : p.Id.Trim().ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(p.ClientId)) throw new ApiError(422, "invalid", $"{id}: the client id is required.");
                    if (kind == "oidc" && string.IsNullOrWhiteSpace(p.Authority)) throw new ApiError(422, "invalid", $"{id}: an OpenID Connect provider needs its issuer address (authority).");
                    var secret = !string.IsNullOrEmpty(p.ClientSecret) ? Protector.Protect(p.ClientSecret) : old.GetValueOrDefault(id)?.ClientSecretProtected;
                    list.Add(new AppProvider(id, kind, string.IsNullOrWhiteSpace(p.Name) ? char.ToUpperInvariant(kind[0]) + kind[1..] : p.Name.Trim(),
                        p.ClientId.Trim(), secret, kind == "oidc" ? AbsoluteUrl(p.Authority!) : null, p.Enabled ?? true));
                }

                if (list.Select(p => p.Id).Distinct().Count() != list.Count) throw new ApiError(422, "invalid", "Each provider needs its own id.");
                c.ProvidersJson = Json.Write(list);
            }

            if (body.Rules is not null)
            {
                var tables = (await scope.Db.Collections.AsNoTracking().Where(x => x.ProjectId == projectId).ToListAsync(ct)).ToDictionary(x => x.Name);
                foreach (var r in body.Rules)
                {
                    if (string.IsNullOrWhiteSpace(r?.Table)) throw new ApiError(422, "invalid", "Each rule names its table.");
                    if (!tables.TryGetValue(r.Table, out var table)) throw new ApiError(422, "invalid", $"No table '{r.Table}'.");
                    if (r.Read is not ("none" or "own" or "all") || r.AnonRead is not ("none" or "all")) throw new ApiError(422, "invalid", $"{r.Table}: read is none, own or all; anonRead is none or all.");
                    // Updates and deletes reach rows the user owns, or (with a read policy) rows the policy shows them.
                    if (r.OwnerField is null && (r.Read == "own" || ((r.Update || r.Delete) && string.IsNullOrWhiteSpace(r.ReadWhere))))
                        throw new ApiError(422, "invalid", $"{r.Table}: name the field that holds the owner's user id, or give a readWhere policy.");
                    if (AppRules.PolicyProblem(r) is { } policy) throw new ApiError(422, "invalid", policy);
                    if (r.OwnerField is { } f && Json.Read<List<FieldDef>>(table.FieldsJson).FirstOrDefault(x => x.Name == f) is not { Type: "string" })
                        throw new ApiError(422, "invalid", $"{r.Table}: the owner field must be a text field of the table, and '{f}' is not.");
                }

                c.RulesJson = Json.Write(body.Rules.GroupBy(r => r.Table).Select(g => g.Last()).ToList());
            }

            if (body.StorageRules is not null)
            {
                var buckets = await scope.Db.Buckets.AsNoTracking().Where(x => x.ProjectId == projectId).Select(x => x.Name).ToListAsync(ct);
                foreach (var b in body.StorageRules)
                {
                    if (string.IsNullOrWhiteSpace(b?.Bucket) || !buckets.Contains(b.Bucket)) throw new ApiError(422, "invalid", $"No bucket '{b?.Bucket}'.");
                    if (b.Read is not ("none" or "own" or "all") || b.Write is not ("none" or "own"))
                        throw new ApiError(422, "invalid", $"{b.Bucket}: read is none, own or all; write is none or own.");
                }

                c.StorageRulesJson = Json.Write(body.StorageRules.GroupBy(b => b.Bucket).Select(g => g.Last()).ToList());
            }

            c.UpdatedAt = Clock.Now();
            c.UpdatedBy = owner.Actor.Name;
            scope.Audit(owner.Actor, "auth.settings_changed", before: before,
                after: Json.Write(new { c.Enabled, c.AllowSignUp, c.PasswordSignIn, c.ConfirmEmail, c.MagicLinks, c.PhoneSignIn, c.RequireMfa, c.SiteUrl, c.RedirectUrlsJson, c.RulesJson, providers = Json.Read<List<AppProvider>>(c.ProvidersJson).Select(p => p.Id) }));
            return c;
        }, ct);
        cache.Remove(ConfigKey(projectId));
        return await DtoAsync(dto, ct);
    }

    /// <summary>A new signing secret (every signed-in user must sign in again) or a new publishable key.</summary>
    public async Task<AppAuthConfigDto> RotateAsync(Principal owner, string projectId, string what, CancellationToken ct)
    {
        RequireOwner(owner);
        await ConfigAsync(projectId, ct);
        var config = await writer.WriteAsync(projectId, async scope =>
        {
            var c = await scope.Db.AppAuthConfigs.SingleAsync(x => x.ProjectId == projectId, ct);
            if (what == "secret")
            {
                c.JwtSecretProtected = Protector.Protect(NewSecret(48));
                await scope.Db.AppTokens.Where(t => t.ProjectId == projectId && t.Kind == "refresh").ExecuteDeleteAsync(ct);
            }
            else if (what == "public-key") c.PublicKey = "pk_" + NewSecret(24);
            else throw new ApiError(422, "invalid", "Rotate the secret or the public-key.");
            scope.Audit(owner.Actor, "auth.rotated", detail: what);
            return c;
        }, ct);
        cache.Remove(ConfigKey(projectId));
        if (what == "public-key") await RegisterPublicKeyAsync(projectId, config.PublicKey, ct);
        return await DtoAsync(config, ct);
    }

    /// <summary>The signing secret, for an app's own server to check tokens. Reading it is audited.</summary>
    public async Task<string> RevealSecretAsync(Principal owner, string projectId, CancellationToken ct)
    {
        RequireOwner(owner);
        var c = await ConfigAsync(projectId, ct);
        await writer.WriteAsync(projectId, scope => { scope.Audit(owner.Actor, "auth.secret_revealed"); return Task.FromResult(true); }, ct);
        return Protector.Unprotect(c.JwtSecretProtected);
    }

    private static string AbsoluteUrl(string url) =>
        Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.ToString().TrimEnd('/') : throw new ApiError(422, "invalid", $"'{url}' is not an http or https address.");

    /// <summary>Where a link may send someone back to: the site, or an address that starts with an allowed one.</summary>
    private static string? Redirect(AppAuthConfig c, string? wanted)
    {
        var allowed = Json.Read<List<string>>(c.RedirectUrlsJson).Append(c.SiteUrl).OfType<string>().ToList();
        if (string.IsNullOrWhiteSpace(wanted)) return c.SiteUrl;
        if (!Uri.TryCreate(wanted, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) throw new ApiError(422, "invalid", "redirectTo is not an http or https address.");
        var text = u.ToString();
        return allowed.Any(a => text == a || text.StartsWith(a.TrimEnd('/') + "/", StringComparison.Ordinal) || text.StartsWith(a + "?", StringComparison.Ordinal) || text.StartsWith(a + "#", StringComparison.Ordinal))
            ? text
            : throw new ApiError(422, "redirect_not_allowed", $"'{wanted}' is not one of this project's redirect addresses. Add it under Authentication in the studio.");
    }

    // ---------------------------------------------------------------- Tokens

    private static string ConfigKey(string projectId) => $"appauth:{projectId}";

    private async Task<AppAuthConfig?> CachedConfigAsync(string projectId, CancellationToken ct)
    {
        if (cache.TryGetValue(ConfigKey(projectId), out AppAuthConfig? c)) return c;
        // From the project's own database, whatever this request's route is bound to: a token can arrive on a path with
        // no project in it (/v1/me), and the home database knows nothing of the project's sign-in settings. Caching that
        // "nothing" would turn sign-in off for every user of the project for a while.
        await using var own = databases.Open(projectId);
        c = await own.AppAuthConfigs.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId, ct);
        cache.Set(ConfigKey(projectId), c, TimeSpan.FromSeconds(10));
        return c;
    }

    private SymmetricSecurityKey Key(AppAuthConfig c) => new(Encoding.UTF8.GetBytes(Protector.Unprotect(c.JwtSecretProtected)));

    private async Task<AppSession> SessionAsync(AppAuthConfig c, AppUser user, string aal, CancellationToken ct, string? family = null)
    {
        var now = DateTime.UtcNow;
        var expires = now.AddMinutes(c.AccessTokenMinutes);
        family ??= NewSecret(12);
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = Audience, IssuedAt = now, NotBefore = now, Expires = expires,
            Subject = new ClaimsIdentity([new Claim("sub", user.Id), new Claim("email", user.Email), new Claim("phone", user.Phone ?? ""), new Claim("role", "authenticated"), new Claim("aal", aal), new Claim("session_id", family)]),
            Claims = new Dictionary<string, object> { ["ref"] = c.ProjectId },
            SigningCredentials = new SigningCredentials(Key(c), SecurityAlgorithms.HmacSha256),
        });
        var refresh = NewSecret(32);
        db.AppTokens.Add(new AppToken
        {
            Hash = Keys.Hash(refresh), ProjectId = c.ProjectId, UserId = user.Id, Kind = "refresh", ExpiresAt = now.Add(RefreshLife),
            DataJson = Json.Write(new { aal, family }),
        });
        user.LastSignInAt = Clock.Now();
        await db.SaveChangesAsync(ct);
        return new AppSession(token, "bearer", c.AccessTokenMinutes * 60, new DateTimeOffset(expires).ToUnixTimeSeconds(), refresh, UserDto(user, []));
    }

    /// <summary>
    /// The caller behind a bearer token, if it is one of this server's app-user tokens: a user's access token (JWT) or a
    /// project's publishable key. Null otherwise, so the usual key lookup goes on.
    /// </summary>
    public async Task<Principal?> ResolveAsync(string token, CancellationToken ct)
    {
        if (token.StartsWith("pk_", StringComparison.Ordinal))
        {
            var c = await db.AppAuthConfigs.AsNoTracking().SingleOrDefaultAsync(x => x.PublicKey == token, ct);
            if (c is null || !c.Enabled) return null;
            await RegisterPublicKeyAsync(c.ProjectId, token, ct); // Keys made before the directory knew them.
            return AppRules.PrincipalFor(c.ProjectId, new AppUserContext(null, null, "aal1", c.RequireMfa, Rules(c)) { Buckets = BucketRules(c) });
        }

        if (token.Count(ch => ch == '.') != 2 || !token.StartsWith("eyJ", StringComparison.Ordinal)) return null;
        JsonWebToken unverified;
        try { unverified = new JsonWebToken(token); }
        catch (ArgumentException) { return null; }
        if (!unverified.TryGetPayloadValue("ref", out string? projectId) || projectId is null) return null;
        var config = await CachedConfigAsync(projectId, ct);
        if (config is null || !config.Enabled) throw new ApiError(401, "unauthorized", "Sign-in for app users is off for this project.");
        var result = await new JsonWebTokenHandler().ValidateTokenAsync(token, new TokenValidationParameters
        {
            ValidIssuer = Issuer, ValidAudience = Audience, IssuerSigningKey = Key(config), ClockSkew = TimeSpan.FromSeconds(30),
            ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
        });
        if (!result.IsValid) throw new ApiError(401, "invalid_token", result.Exception is SecurityTokenExpiredException ? "The token has expired. Refresh it." : "The token is not valid.");
        var sub = result.Claims["sub"].ToString()!;
        // A deleted or turned-off account stops working at once, whatever its token says.
        var account = await db.AppUsers.AsNoTracking().Where(u => u.Id == sub && u.ProjectId == projectId).Select(u => new { u.DisabledAt, u.ClaimsJson, u.Phone }).SingleOrDefaultAsync(ct);
        if (account is null || account.DisabledAt is not null) throw new ApiError(401, "unauthorized", "This account is turned off or no longer exists.");
        return AppRules.PrincipalFor(projectId, new AppUserContext(sub, result.Claims["email"].ToString(), result.Claims["aal"].ToString()!, config.RequireMfa, Rules(config))
        {
            Claims = (Json.Parse(account.ClaimsJson) as JsonObject ?? []).ToDictionary(kv => kv.Key, kv => kv.Value?.DeepClone()),
            Buckets = BucketRules(config),
            Phone = account.Phone,
        });
    }

    private static Dictionary<string, AppTableRule> Rules(AppAuthConfig c) => Json.Read<List<AppTableRule>>(c.RulesJson).ToDictionary(r => r.Table);

    /// <summary>
    /// Puts a publishable key in the key directory, so a request that names no project in its path (GraphQL at
    /// /graphql/v1) still finds the project's database. Once per key per server.
    /// </summary>
    private async Task RegisterPublicKeyAsync(string projectId, string publicKey, CancellationToken ct)
    {
        var hash = Keys.Hash(publicKey);
        if (cache.TryGetValue($"pkreg:{hash}", out _)) return;
        await directory.RegisterKeysAsync(projectId, options.Value.Region, [hash], ct);
        cache.Set($"pkreg:{hash}", true, TimeSpan.FromHours(1));
    }

    /// <summary>The project an app user's token names (its "ref"), read without checking it: only to find the database.</summary>
    public static string? ProjectOfToken(string token)
    {
        if (token.Count(ch => ch == '.') != 2) return null;
        try { return new JsonWebToken(token).TryGetPayloadValue("ref", out string? projectId) ? projectId : null; }
        catch (ArgumentException) { return null; }
    }

    private static Dictionary<string, AppBucketRule> BucketRules(AppAuthConfig c) => Json.Read<List<AppBucketRule>>(c.StorageRulesJson).ToDictionary(b => b.Bucket);

    /// <summary>
    /// What the project says about one of its app users (team, plan, role…), for policies to use as {claims.name}.
    /// Only the project sets these; the user cannot. The whole set is replaced.
    /// </summary>
    public async Task<JsonObject> SetClaimsAsync(Principal owner, string projectId, string userId, JsonObject claims, CancellationToken ct)
    {
        RequireOwner(owner);
        if (claims.Any(kv => !System.Text.RegularExpressions.Regex.IsMatch(kv.Key, "^[a-zA-Z0-9_]{1,64}$")))
            throw new ApiError(422, "invalid", "Claim names are letters, digits and underscores.");
        if (claims.ToJsonString().Length > 8192) throw new ApiError(422, "invalid", "Claims are at most 8 KB.");
        await writer.WriteAsync(projectId, async scope =>
        {
            var user = await scope.Db.AppUsers.SingleOrDefaultAsync(u => u.ProjectId == projectId && u.Id == userId, ct)
                       ?? throw new ApiError(404, "not_found", "No such user.");
            var before = user.ClaimsJson;
            user.ClaimsJson = claims.ToJsonString();
            scope.Audit(owner.Actor, "auth.user_claims_changed", "auth.users", userId, before, user.ClaimsJson);
            return true;
        }, ct);
        return claims;
    }

    private static AppUserDto UserDto(AppUser u, IReadOnlyList<string> providers) => new(
        u.Id, u.Email, u.EmailConfirmedAt is not null, u.CreatedAt, u.LastSignInAt, u.DisabledAt is not null, u.MfaEnabledAt is not null, providers, Json.Parse(u.MetadataJson))
    { Claims = Json.Parse(u.ClaimsJson), Phone = u.Phone, PhoneConfirmed = u.PhoneConfirmedAt is not null };

    private async Task<string> OneTimeAsync(AppAuthConfig c, AppUser? user, string kind, object? data, TimeSpan life, CancellationToken ct)
    {
        var token = NewSecret(32);
        db.AppTokens.Add(new AppToken { Hash = Keys.Hash(token), ProjectId = c.ProjectId, UserId = user?.Id, Kind = kind, ExpiresAt = DateTime.UtcNow.Add(life), DataJson = data is null ? null : Json.Write(data) });
        await db.SaveChangesAsync(ct);
        return token;
    }

    private async Task<AppToken> UseAsync(string projectId, string token, string kind, CancellationToken ct)
    {
        var hash = Keys.Hash(token ?? "");
        var t = await db.AppTokens.SingleOrDefaultAsync(x => x.Hash == hash && x.ProjectId == projectId && x.Kind == kind, ct);
        if (t is null || t.UsedAt is not null || t.ExpiresAt < DateTime.UtcNow) throw new ApiError(401, "invalid_token", "This link or code has expired or was used already.");
        t.UsedAt = DateTime.UtcNow;
        return t;
    }

    private static string Normalize(string? email)
    {
        var e = email?.Trim().ToLowerInvariant() ?? "";
        if (e.Length is < 3 or > 254 || !e.Contains('@') || e.StartsWith('@') || e.EndsWith('@')) throw new ApiError(422, "invalid", "Give a valid email address.");
        return e;
    }

    private Task<AppUser?> UserByEmailAsync(string projectId, string email, CancellationToken ct) =>
        db.AppUsers.SingleOrDefaultAsync(u => u.ProjectId == projectId && u.Email == email, ct);

    // ---------------------------------------------------------------- Email, password, links

    public async Task<object> SignUpAsync(string projectId, string? emailIn, string? password, JsonObject? data, string? redirectTo, string baseUrl, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        if (!c.AllowSignUp) throw new ApiError(403, "signup_off", "This app does not take new sign-ups.");
        if (!c.PasswordSignIn) throw new ApiError(403, "password_off", "This app does not use passwords. Sign in with a link or a provider.");
        var address = Normalize(emailIn);
        if (Passwords.Problem(password, address) is { } problem) throw new ApiError(422, "weak_password", problem);
        var redirect = Redirect(c, redirectTo);
        var user = await UserByEmailAsync(projectId, address, ct);
        if (user is not null)
        {
            // Say the same as for a new address, so sign-up cannot be used to find out who has an account.
            if (user.EmailConfirmedAt is null && c.ConfirmEmail) await SendConfirmationAsync(c, user, redirect, baseUrl, ct);
            return new { user = (object?)null, confirmationSent = c.ConfirmEmail };
        }

        user = new AppUser
        {
            Id = Ids.New("usr"), ProjectId = projectId, Email = address, PasswordHash = Passwords.Hash(password!, Iterations), CreatedAt = Clock.Now(),
            MetadataJson = (data ?? []).ToJsonString(), EmailConfirmedAt = c.ConfirmEmail ? null : Clock.Now(),
        };
        db.AppUsers.Add(user);
        await db.SaveChangesAsync(ct);
        if (c.ConfirmEmail)
        {
            await SendConfirmationAsync(c, user, redirect, baseUrl, ct);
            return new { user = UserDto(user, []), confirmationSent = true };
        }

        return await SessionAsync(c, user, "aal1", ct);
    }

    private async Task SendConfirmationAsync(AppAuthConfig c, AppUser user, string? redirect, string baseUrl, CancellationToken ct)
    {
        var token = await OneTimeAsync(c, user, "signup", new { redirect }, TimeSpan.FromDays(1), ct);
        await email.SendAsync(user.Email, "Confirm your email", "Confirm your email address to finish signing up.", VerifyLink(baseUrl, c, "signup", token, redirect), ct);
    }

    private static string VerifyLink(string baseUrl, AppAuthConfig c, string type, string token, string? redirect) =>
        $"{baseUrl}/v1/projects/{c.ProjectId}/auth/verify?type={type}&token={Uri.EscapeDataString(token)}" + (redirect is null ? "" : $"&redirect_to={Uri.EscapeDataString(redirect)}");

    public async Task<object> PasswordAsync(string projectId, string? emailIn, string? password, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        if (!c.PasswordSignIn) throw new ApiError(403, "password_off", "This app does not use passwords.");
        var address = Normalize(emailIn);
        var user = await UserByEmailAsync(projectId, address, ct);
        if (user?.PasswordHash is null)
        {
            Passwords.Verify(password ?? "", Passwords.Decoy(Iterations)); // The same time as a real check.
            throw new ApiError(400, "invalid_credentials", "Wrong email or password.");
        }

        if (user.LockedUntil > DateTime.UtcNow) throw new ApiError(429, "locked", "Too many wrong passwords. Try again in a few minutes, or reset the password.");
        if (!Passwords.Verify(password ?? "", user.PasswordHash))
        {
            user.FailedSignIns++;
            if (user.FailedSignIns >= 10) { user.LockedUntil = DateTime.UtcNow.AddMinutes(15); user.FailedSignIns = 0; }
            await db.SaveChangesAsync(ct);
            throw new ApiError(400, "invalid_credentials", "Wrong email or password.");
        }

        user.FailedSignIns = 0;
        if (user.DisabledAt is not null) throw new ApiError(403, "disabled", "This account is turned off.");
        if (user.EmailConfirmedAt is null && c.ConfirmEmail) throw new ApiError(403, "email_not_confirmed", "Confirm your email first: follow the link we sent.");
        return await SignedInAsync(c, user, ct);
    }

    /// <summary>The first factor checked: a session, or a challenge when the user has a second factor.</summary>
    private async Task<object> SignedInAsync(AppAuthConfig c, AppUser user, CancellationToken ct)
    {
        if (user.MfaEnabledAt is null) return await SessionAsync(c, user, "aal1", ct);
        var token = await OneTimeAsync(c, user, "mfa", null, TimeSpan.FromMinutes(5), ct);
        return new MfaChallenge(true, token);
    }

    public async Task<AppSession> RefreshAsync(string projectId, string? refreshToken, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        var hash = Keys.Hash(refreshToken ?? "");
        var t = await db.AppTokens.SingleOrDefaultAsync(x => x.Hash == hash && x.ProjectId == projectId && x.Kind == "refresh", ct);
        if (t is null || t.ExpiresAt < DateTime.UtcNow) throw new ApiError(401, "invalid_token", "Sign in again.");
        var data = JsonNode.Parse(t.DataJson ?? "{}")!;
        var family = data["family"]?.GetValue<string>();
        if (t.UsedAt is not null)
        {
            // A refresh token used twice was copied: end that whole sign-in.
            await db.AppTokens.Where(x => x.ProjectId == projectId && x.UserId == t.UserId && x.Kind == "refresh" && x.DataJson!.Contains(family!)).ExecuteDeleteAsync(ct);
            throw new ApiError(401, "invalid_token", "This refresh token was used already, so the session has ended. Sign in again.");
        }

        t.UsedAt = DateTime.UtcNow;
        var user = await db.AppUsers.SingleAsync(u => u.Id == t.UserId, ct);
        if (user.DisabledAt is not null) throw new ApiError(403, "disabled", "This account is turned off.");
        return await SessionAsync(c, user, data["aal"]?.GetValue<string>() ?? "aal1", ct, family);
    }

    public async Task SendLinkAsync(string projectId, string kind, string? emailIn, string? redirectTo, bool createUser, string baseUrl, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        if (kind == "magiclink" && !c.MagicLinks) throw new ApiError(403, "magic_links_off", "This app does not sign in by email link.");
        var address = Normalize(emailIn);
        var redirect = Redirect(c, redirectTo);
        var user = await UserByEmailAsync(projectId, address, ct);
        if (user is null && kind == "magiclink" && createUser && c.AllowSignUp)
        {
            user = new AppUser { Id = Ids.New("usr"), ProjectId = projectId, Email = address, CreatedAt = Clock.Now() };
            db.AppUsers.Add(user);
            await db.SaveChangesAsync(ct);
        }

        // No account: send nothing, but answer the same, so this cannot be used to find out who has one.
        if (user is null || user.DisabledAt is not null) return;
        var token = await OneTimeAsync(c, user, kind, new { redirect }, LinkLife, ct);
        if (kind == "recovery")
            await email.SendAsync(user.Email, "Reset your password", "Follow the link to choose a new password. It works for an hour.", VerifyLink(baseUrl, c, kind, token, redirect), ct);
        else
            await email.SendAsync(user.Email, "Your sign-in link", "Follow the link to sign in. It works once, for an hour.", VerifyLink(baseUrl, c, kind, token, redirect), ct);
    }

    /// <summary>Follows an emailed link: confirms the email and signs the user in. Returns the session and where to go.</summary>
    public async Task<(object Session, string? Redirect)> VerifyAsync(string projectId, string? type, string? token, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        if (type is not ("signup" or "magiclink" or "recovery" or "invite")) throw new ApiError(422, "invalid", "type is signup, magiclink, recovery or invite.");
        var t = await UseAsync(projectId, token ?? "", type, ct);
        var user = await db.AppUsers.SingleAsync(u => u.Id == t.UserId, ct);
        if (user.DisabledAt is not null) throw new ApiError(403, "disabled", "This account is turned off.");
        user.EmailConfirmedAt ??= Clock.Now(); // Following a link sent to the address shows it is theirs.
        await db.SaveChangesAsync(ct);
        var redirect = JsonNode.Parse(t.DataJson ?? "{}")?["redirect"]?.GetValue<string>();
        return (await SignedInAsync(c, user, ct), redirect);
    }

    // ---------------------------------------------------------------- Phone and text-message codes

    private SmsOptions Sms => options.Value.Sms;

    private static void RequirePhone(AppAuthConfig c)
    {
        if (!c.PhoneSignIn) throw new ApiError(403, "phone_off", "This app does not sign in by phone. Turn it on under Authentication in the studio.");
    }

    private Task<AppUser?> UserByPhoneAsync(string projectId, string phone, CancellationToken ct) =>
        db.AppUsers.SingleOrDefaultAsync(u => u.ProjectId == projectId && u.Phone == phone, ct);

    /// <summary>A code's salted hash. The salt is the row's own, so equal codes for two numbers never look alike.</summary>
    private static string CodeHash(string salt, string phone, string purpose, string code) =>
        Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromBase64String(salt), Encoding.UTF8.GetBytes($"{phone}:{purpose}:{code}")));

    /// <summary>
    /// Sends a six-digit code by text message: to sign in (and sign up, when allowed), like signInWithOtp({ phone }).
    /// A number without an account gets nothing when no account may be made, but the answer is the same.
    /// </summary>
    public async Task SendPhoneCodeAsync(string projectId, string? phoneIn, bool createUser, string? clientAddress, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        RequirePhone(c);
        var phone = PhoneNumbers.Normalize(phoneIn);
        await CheckSendLimitsAsync(projectId, phone, clientAddress, ct);
        var user = await UserByPhoneAsync(projectId, phone, ct);
        var send = user is null ? createUser && c.AllowSignUp : user.DisabledAt is null;
        await SendCodeAsync(c, phone, "sms", null, createUser && c.AllowSignUp, send, clientAddress, ct);
    }

    /// <summary>A signed-in user adds or changes their phone number: a code goes to the new number (Supabase's phone_change).</summary>
    public async Task SendPhoneChangeAsync(Principal principal, string? phoneIn, string? clientAddress, CancellationToken ct)
    {
        var (c, user) = await MeAsync(principal, ct);
        RequirePhone(c);
        var phone = PhoneNumbers.Normalize(phoneIn);
        if (phone == user.Phone) throw new ApiError(409, "exists", "That is your number already.");
        await CheckSendLimitsAsync(c.ProjectId, phone, clientAddress, ct);
        if (await db.AppUsers.AnyAsync(u => u.ProjectId == c.ProjectId && u.Phone == phone && u.Id != user.Id, ct))
            throw new ApiError(409, "phone_exists", "Another account has that phone number.");
        await SendCodeAsync(c, phone, "phone_change", user.Id, false, true, clientAddress, ct);
    }

    /// <summary>Too many codes to one number, from one address, or from the whole project in the last hour: refused.</summary>
    private async Task CheckSendLimitsAsync(string projectId, string phone, string? clientAddress, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var hour = now.AddHours(-1);
        var codes = db.AppPhoneCodes.AsNoTracking().Where(x => x.ProjectId == projectId && x.CreatedAt > hour);
        var last = await codes.Where(x => x.Phone == phone).OrderByDescending(x => x.CreatedAt).Select(x => (DateTime?)x.CreatedAt).FirstOrDefaultAsync(ct);
        if (last is { } at && Sms.ResendSeconds > 0 && at > now.AddSeconds(-Sms.ResendSeconds))
            throw new ApiError(429, "too_soon", $"A code was sent to this number just now. Wait {Sms.ResendSeconds} seconds before asking for another.");
        if (await codes.CountAsync(x => x.Phone == phone, ct) >= Sms.SendsPerPhonePerHour)
            throw new ApiError(429, "too_many_codes", "Too many codes were sent to this number. Try again in an hour.");
        var ip = Keys.Hash(clientAddress ?? "local");
        if (await codes.CountAsync(x => x.IpHash == ip, ct) >= Sms.SendsPerIpPerHour)
            throw new ApiError(429, "too_many_codes", "Too many codes were asked for from this address. Try again in an hour.");
        if (await codes.CountAsync(ct) >= Sms.SendsPerProjectPerHour)
            throw new ApiError(429, "too_many_codes", "This app has sent too many codes in the last hour. Try again later.");
    }

    /// <summary>Makes a new code (any earlier one for the number stops working) and sends it, or only records the request.</summary>
    private async Task SendCodeAsync(AppAuthConfig c, string phone, string purpose, string? userId, bool createUser, bool send, string? clientAddress, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await db.AppPhoneCodes.Where(x => x.ProjectId == c.ProjectId && x.Phone == phone && x.Purpose == purpose && x.UsedAt == null)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.UsedAt, now), ct);
        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        var salt = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
        var row = new AppPhoneCode
        {
            Id = Ids.New("otp"), ProjectId = c.ProjectId, Phone = phone, Purpose = purpose, UserId = userId, CreateUser = createUser,
            Salt = salt, CodeHash = CodeHash(salt, phone, purpose, code), IpHash = Keys.Hash(clientAddress ?? "local"),
            CreatedAt = now, ExpiresAt = now.AddMinutes(Math.Max(1, Sms.CodeMinutes)), UsedAt = send ? null : now,
        };
        db.AppPhoneCodes.Add(row);
        await db.SaveChangesAsync(ct);
        if (!send) return;

        var project = await db.Projects.AsNoTracking().Where(p => p.Id == c.ProjectId).Select(p => p.Name).SingleOrDefaultAsync(ct) ?? "your app";
        var text = purpose == "sms"
            ? $"{code} is your {project} sign-in code. It works for {Math.Max(1, Sms.CodeMinutes)} minutes. Do not share it."
            : $"{code} is your {project} code to add this number. It works for {Math.Max(1, Sms.CodeMinutes)} minutes.";
        try
        {
            await sms.SendAsync(phone, text, ct);
        }
        catch (SmsFailedException e)
        {
            row.UsedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(CancellationToken.None);
            throw new ApiError(502, "sms_failed", $"The text message could not be sent. {e.Message}");
        }
    }

    /// <summary>
    /// Checks a code sent by text message, like verifyOtp({ phone, token, type }). Type sms signs in (making the account
    /// on first sign-in, where allowed); type phone_change, sent with the user's access token, adds the number to the
    /// account. A code works once, for a few minutes, and stops working after a few wrong tries.
    /// </summary>
    public async Task<object> VerifyPhoneAsync(string projectId, string? type, string? phoneIn, string? token, Principal? principal, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        RequirePhone(c);
        if (type is not ("sms" or "phone_change")) throw new ApiError(422, "invalid", "type is sms or phone_change for a phone code.");
        var phone = PhoneNumbers.Normalize(phoneIn);
        var me = type == "phone_change" ? await MeAsync(principal ?? throw new ApiError(401, "unauthorized", "Send the user's access token."), ct) : default;
        var row = await UseCodeAsync(projectId, phone, type, token, ct);

        if (type == "phone_change")
        {
            var user = me.User;
            if (row.UserId != user.Id) throw new ApiError(401, "invalid_token", "This code has expired or was used already. Ask for a new one.");
            if (await db.AppUsers.AnyAsync(u => u.ProjectId == projectId && u.Phone == phone && u.Id != user.Id, ct))
                throw new ApiError(409, "phone_exists", "Another account has that phone number.");
            user.Phone = phone;
            user.PhoneConfirmedAt = Clock.Now();
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { throw new ApiError(409, "phone_exists", "Another account has that phone number."); }
            return await SessionAsync(c, user, principal!.App!.Aal, ct);
        }

        var account = await UserByPhoneAsync(projectId, phone, ct);
        if (account is null)
        {
            if (!row.CreateUser || !c.AllowSignUp) throw new ApiError(403, "signup_off", "This app does not take new sign-ups.");
            var id = Ids.New("usr");
            // Every account has an email; one that signed up by phone gets an address that can never receive mail.
            account = new AppUser { Id = id, ProjectId = projectId, Email = $"{id}@users.invalid", Phone = phone, PhoneConfirmedAt = Clock.Now(), CreatedAt = Clock.Now() };
            db.AppUsers.Add(account);
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException)
            {
                // The same number signed up twice at once: use the account that won.
                db.ChangeTracker.Clear();
                account = await UserByPhoneAsync(projectId, phone, ct) ?? throw new ApiError(409, "conflict", "Try again.");
            }
        }
        else
        {
            account.PhoneConfirmedAt ??= Clock.Now();
            await db.SaveChangesAsync(ct);
        }

        if (account.DisabledAt is not null) throw new ApiError(403, "disabled", "This account is turned off.");
        return await SignedInAsync(c, account, ct);
    }

    /// <summary>
    /// Uses up the number's live code if the one given matches. Each try counts, in the database, before the code is
    /// compared (in constant time), so tries at once cannot get past the limit.
    /// </summary>
    private async Task<AppPhoneCode> UseCodeAsync(string projectId, string phone, string purpose, string? token, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var row = await db.AppPhoneCodes.AsNoTracking()
            .Where(x => x.ProjectId == projectId && x.Phone == phone && x.Purpose == purpose && x.UsedAt == null)
            .OrderByDescending(x => x.CreatedAt).FirstOrDefaultAsync(ct);
        if (row is null || row.ExpiresAt < now) throw new ApiError(401, "invalid_token", "This code has expired or was used already. Ask for a new one.");

        var max = Math.Max(1, Sms.MaxAttempts);
        var counted = await db.AppPhoneCodes.Where(x => x.Id == row.Id && x.UsedAt == null && x.Attempts < max)
            .ExecuteUpdateAsync(x => x.SetProperty(p => p.Attempts, p => p.Attempts + 1), ct);
        if (counted == 0) throw new ApiError(429, "too_many_attempts", "Too many wrong codes. Ask for a new one.");

        var given = (token ?? "").Trim();
        var right = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(CodeHash(row.Salt, phone, purpose, given)), Encoding.ASCII.GetBytes(row.CodeHash));
        if (!right)
        {
            if (row.Attempts + 1 >= max)
            {
                await db.AppPhoneCodes.Where(x => x.Id == row.Id && x.UsedAt == null).ExecuteUpdateAsync(x => x.SetProperty(p => p.UsedAt, DateTime.UtcNow), ct);
                throw new ApiError(400, "invalid_code", "That code is not right, and it has now stopped working. Ask for a new one.");
            }

            throw new ApiError(400, "invalid_code", "That code is not right.");
        }

        // Once only, even when the right code arrives twice at the same moment.
        var used = await db.AppPhoneCodes.Where(x => x.Id == row.Id && x.UsedAt == null).ExecuteUpdateAsync(x => x.SetProperty(p => p.UsedAt, DateTime.UtcNow), ct);
        if (used == 0) throw new ApiError(401, "invalid_token", "This code has expired or was used already. Ask for a new one.");
        return row;
    }

    // ---------------------------------------------------------------- The signed-in user

    private async Task<(AppAuthConfig Config, AppUser User)> MeAsync(Principal principal, CancellationToken ct)
    {
        if (principal.App is not { SignedIn: true } app) throw new ApiError(401, "unauthorized", "Send the user's access token.");
        var c = await EnabledAsync(principal.ProjectId!, ct);
        var user = await db.AppUsers.SingleOrDefaultAsync(u => u.Id == app.UserId && u.ProjectId == principal.ProjectId, ct)
                   ?? throw new ApiError(401, "unauthorized", "No such user.");
        return (c, user);
    }

    public async Task<AppUserDto> GetUserAsync(Principal principal, CancellationToken ct)
    {
        var (_, user) = await MeAsync(principal, ct);
        return UserDto(user, await db.AppIdentities.Where(i => i.UserId == user.Id).Select(i => i.Provider).ToListAsync(ct));
    }

    public async Task<AppUserDto> UpdateUserAsync(Principal principal, string? password, JsonObject? data, CancellationToken ct)
    {
        var (_, user) = await MeAsync(principal, ct);
        if (password is not null)
        {
            if (Passwords.Problem(password, user.Email) is { } problem) throw new ApiError(422, "weak_password", problem);
            user.PasswordHash = Passwords.Hash(password, Iterations);
            user.LockedUntil = null;
        }

        if (data is not null)
        {
            var merged = JsonNode.Parse(user.MetadataJson) as JsonObject ?? [];
            foreach (var (k, v) in data) merged[k] = v?.DeepClone();
            user.MetadataJson = merged.ToJsonString();
        }

        await db.SaveChangesAsync(ct);
        return UserDto(user, []);
    }

    public async Task SignOutAsync(Principal principal, CancellationToken ct)
    {
        var (_, user) = await MeAsync(principal, ct);
        await db.AppTokens.Where(t => t.UserId == user.Id && t.Kind == "refresh").ExecuteDeleteAsync(ct);
    }

    // ---------------------------------------------------------------- Second factor (TOTP)

    public async Task<object> EnrollAsync(Principal principal, CancellationToken ct)
    {
        var (c, user) = await MeAsync(principal, ct);
        if (user.MfaEnabledAt is not null) throw new ApiError(409, "exists", "This account has an authenticator already. Remove it first.");
        var secret = Totp.NewSecret();
        user.MfaSecretProtected = Protector.Protect(secret);
        await db.SaveChangesAsync(ct);
        var project = await db.Projects.AsNoTracking().Where(p => p.Id == c.ProjectId).Select(p => p.Name).SingleAsync(ct);
        return new { secret, uri = Totp.Uri(secret, user.Email, project) };
    }

    /// <summary>The first code from the authenticator: turns the factor on, and the session moves up to aal2.</summary>
    public async Task<AppSession> ConfirmEnrollAsync(Principal principal, string? code, CancellationToken ct)
    {
        var (c, user) = await MeAsync(principal, ct);
        if (user.MfaSecretProtected is null) throw new ApiError(409, "invalid", "Start by adding an authenticator.");
        if (!Totp.Check(Protector.Unprotect(user.MfaSecretProtected), code)) throw new ApiError(400, "invalid_code", "That code is not right. Check the time on the device and try the next one.");
        user.MfaEnabledAt = Clock.Now();
        return await SessionAsync(c, user, "aal2", ct);
    }

    public async Task<AppSession> ChallengeAsync(string projectId, string? mfaToken, string? code, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        var hash = Keys.Hash(mfaToken ?? "");
        var t = await db.AppTokens.SingleOrDefaultAsync(x => x.Hash == hash && x.ProjectId == projectId && x.Kind == "mfa", ct);
        if (t is null || t.UsedAt is not null || t.ExpiresAt < DateTime.UtcNow) throw new ApiError(401, "invalid_token", "Sign in again.");
        var user = await db.AppUsers.SingleAsync(u => u.Id == t.UserId, ct);
        if (user.MfaSecretProtected is null || !Totp.Check(Protector.Unprotect(user.MfaSecretProtected), code))
        {
            user.FailedSignIns++;
            if (user.FailedSignIns >= 10) { t.UsedAt = DateTime.UtcNow; user.FailedSignIns = 0; }
            await db.SaveChangesAsync(ct);
            throw new ApiError(400, "invalid_code", "That code is not right.");
        }

        t.UsedAt = DateTime.UtcNow;
        user.FailedSignIns = 0;
        return await SessionAsync(c, user, "aal2", ct);
    }

    public async Task RemoveFactorAsync(Principal principal, CancellationToken ct)
    {
        var (_, user) = await MeAsync(principal, ct);
        if (user.MfaEnabledAt is not null && principal.App!.Aal != "aal2") throw new ApiError(403, "mfa_required", "Verify with the authenticator first.");
        user.MfaEnabledAt = null;
        user.MfaSecretProtected = null;
        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- OAuth and OpenID Connect

    private sealed record Endpoints(string Authorize, string Token, string? UserInfo, string Scope);

    private async Task<Endpoints> EndpointsAsync(AppProvider p, CancellationToken ct)
    {
        if (p.Kind == "github") return new("https://github.com/login/oauth/authorize", "https://github.com/login/oauth/access_token", "https://api.github.com/user", "read:user user:email");
        var authority = p.Kind switch { "google" => "https://accounts.google.com", "microsoft" => "https://login.microsoftonline.com/common/v2.0", _ => p.Authority! };
        var key = $"oidc:{authority}";
        if (!cache.TryGetValue(key, out JsonNode? doc))
        {
            using var res = await http.CreateClient(HttpClientName).GetAsync($"{authority.TrimEnd('/')}/.well-known/openid-configuration", ct);
            if (!res.IsSuccessStatusCode) throw new ApiError(502, "provider_unreachable", $"Could not read {p.Name}'s OpenID configuration.");
            doc = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct));
            cache.Set(key, doc, TimeSpan.FromHours(1));
        }

        return new(doc!["authorization_endpoint"]!.GetValue<string>(), doc["token_endpoint"]!.GetValue<string>(), doc["userinfo_endpoint"]?.GetValue<string>(), "openid email profile");
    }

    private static AppProvider Provider(AppAuthConfig c, string? id) =>
        Json.Read<List<AppProvider>>(c.ProvidersJson).FirstOrDefault(p => p.Id == id && p.Enabled) ?? throw new ApiError(404, "not_found", $"No sign-in provider '{id}'.");

    public static string CallbackUrl(string baseUrl, string projectId) => $"{baseUrl}/v1/projects/{projectId}/auth/callback";

    /// <summary>Where to send the user to sign in with a provider (code flow with PKCE and a one-time state).</summary>
    public async Task<string> AuthorizeAsync(string projectId, string? providerId, string? redirectTo, string baseUrl, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        var p = Provider(c, providerId);
        var redirect = Redirect(c, redirectTo) ?? throw new ApiError(422, "invalid", "Set the site address under Authentication first: a provider sends people back to it.");
        var e = await EndpointsAsync(p, ct);
        var verifier = NewSecret(48);
        var challenge = Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var state = await OneTimeAsync(c, null, "oauth", new { provider = p.Id, redirect, verifier }, TimeSpan.FromMinutes(15), ct);
        var query = new Dictionary<string, string?>
        {
            ["client_id"] = p.ClientId, ["redirect_uri"] = CallbackUrl(baseUrl, projectId), ["response_type"] = "code", ["scope"] = e.Scope,
            ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256",
        };
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(e.Authorize, query);
    }

    /// <summary>The provider sent the user back: finds or makes the app user, and signs them in.</summary>
    public async Task<(object Session, string? Redirect)> CallbackAsync(string projectId, string? code, string? state, string baseUrl, CancellationToken ct)
    {
        var c = await EnabledAsync(projectId, ct);
        var t = await UseAsync(projectId, state ?? "", "oauth", ct);
        await db.SaveChangesAsync(ct);
        var data = JsonNode.Parse(t.DataJson!)!;
        var p = Provider(c, data["provider"]!.GetValue<string>());
        var redirect = data["redirect"]?.GetValue<string>();
        if (string.IsNullOrEmpty(code)) throw new ApiError(400, "invalid", "The provider did not send a code: the sign-in was cancelled or refused.");
        var e = await EndpointsAsync(p, ct);
        var client = http.CreateClient(HttpClientName);

        using var tokenRequest = new HttpRequestMessage(HttpMethod.Post, e.Token)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = CallbackUrl(baseUrl, projectId),
                ["client_id"] = p.ClientId, ["client_secret"] = p.ClientSecretProtected is null ? "" : Protector.Unprotect(p.ClientSecretProtected),
                ["code_verifier"] = data["verifier"]!.GetValue<string>(),
            }),
        };
        tokenRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var tokenResponse = await client.SendAsync(tokenRequest, ct);
        var tokens = JsonNode.Parse(await tokenResponse.Content.ReadAsStringAsync(ct));
        var access = tokens?["access_token"]?.GetValue<string>() ?? throw new ApiError(502, "provider_error", $"{p.Name} did not give a token: {tokens?["error_description"] ?? tokens?["error"]}");

        string subject;
        string? address;
        bool verified;
        if (p.Kind == "github")
        {
            var me = await GetJsonAsync(client, e.UserInfo!, access, ct);
            subject = me["id"]!.ToString();
            var emails = await GetJsonAsync(client, "https://api.github.com/user/emails", access, ct);
            var primary = emails.AsArray().FirstOrDefault(x => x?["primary"]?.GetValue<bool>() == true && x["verified"]?.GetValue<bool>() == true);
            address = primary?["email"]?.GetValue<string>();
            verified = address is not null;
        }
        else
        {
            var me = await GetJsonAsync(client, e.UserInfo ?? throw new ApiError(502, "provider_error", $"{p.Name} has no userinfo endpoint."), access, ct);
            subject = me["sub"]!.GetValue<string>();
            address = me["email"]?.GetValue<string>();
            verified = me["email_verified"] is JsonValue v && (v.TryGetValue(out bool b) ? b : v.ToString() == "true");
        }

        var identity = await db.AppIdentities.SingleOrDefaultAsync(i => i.ProjectId == projectId && i.Provider == p.Id && i.Subject == subject, ct);
        AppUser? user = identity is null ? null : await db.AppUsers.SingleOrDefaultAsync(u => u.Id == identity.UserId, ct);
        if (user is null)
        {
            var normalized = address is null ? null : Normalize(address);
            var existing = normalized is null ? null : await UserByEmailAsync(projectId, normalized, ct);
            if (existing is not null && !verified)
                throw new ApiError(409, "email_not_verified", $"{p.Name} has not verified {address}, so it cannot sign in to the account with that email. Sign in another way.");
            user = existing;
            if (user is null)
            {
                if (!c.AllowSignUp) throw new ApiError(403, "signup_off", "This app does not take new sign-ups.");
                user = new AppUser
                {
                    Id = Ids.New("usr"), ProjectId = projectId, Email = normalized ?? $"{p.Id}-{subject}@users.invalid", CreatedAt = Clock.Now(),
                    EmailConfirmedAt = verified ? Clock.Now() : null,
                };
                db.AppUsers.Add(user);
            }
            else if (verified) user.EmailConfirmedAt ??= Clock.Now();

            db.AppIdentities.Add(new AppIdentity { ProjectId = projectId, Provider = p.Id, Subject = subject, UserId = user.Id, Email = address, CreatedAt = Clock.Now() });
            await db.SaveChangesAsync(ct);
        }

        if (user.DisabledAt is not null) throw new ApiError(403, "disabled", "This account is turned off.");
        return (await SignedInAsync(c, user, ct), redirect);
    }

    private static async Task<JsonNode> GetJsonAsync(HttpClient client, string url, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.UserAgent.ParseAdd("Anchorbase");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        using var res = await client.SendAsync(request, ct);
        if (!res.IsSuccessStatusCode) throw new ApiError(502, "provider_error", $"The provider answered {(int)res.StatusCode} for {new Uri(url).Host}.");
        return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct))!;
    }

    // ---------------------------------------------------------------- Managing users (project admins)

    public async Task<IReadOnlyList<AppUserDto>> ListUsersAsync(Principal owner, string projectId, string? search, int limit, CancellationToken ct)
    {
        RequireOwner(owner);
        var q = db.AppUsers.AsNoTracking().Where(u => u.ProjectId == projectId);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var text = search.Trim();
            var digits = new string(text.Where(char.IsAsciiDigit).ToArray());
            q = digits.Length >= 4 && text.All(ch => char.IsAsciiDigit(ch) || ch is '+' or ' ' or '-' or '(' or ')')
                ? q.Where(u => u.Phone != null && u.Phone.Contains(digits))
                : q.Where(u => u.Email.Contains(text.ToLower()) || u.Id == text);
        }
        var users = await q.OrderByDescending(u => u.CreatedAt).Take(Math.Clamp(limit, 1, 500)).ToListAsync(ct);
        var ids = users.Select(u => u.Id).ToList();
        var providers = (await db.AppIdentities.AsNoTracking().Where(i => ids.Contains(i.UserId)).ToListAsync(ct)).ToLookup(i => i.UserId, i => i.Provider);
        return users.Select(u => UserDto(u, providers[u.Id].ToList())).ToList();
    }

    public async Task<AppUserDto> CreateUserAsync(Principal owner, string projectId, string? emailIn, string? password, bool invite, string baseUrl, CancellationToken ct)
    {
        RequireOwner(owner);
        var c = await ConfigAsync(projectId, ct);
        var address = Normalize(emailIn);
        if (password is not null && Passwords.Problem(password, address) is { } problem) throw new ApiError(422, "weak_password", problem);
        var user = await writer.WriteAsync(projectId, async scope =>
        {
            if (await scope.Db.AppUsers.AnyAsync(u => u.ProjectId == projectId && u.Email == address, ct)) throw new ApiError(409, "exists", $"{address} has an account already.");
            var u = new AppUser
            {
                Id = Ids.New("usr"), ProjectId = projectId, Email = address, CreatedAt = Clock.Now(),
                PasswordHash = password is null ? null : Passwords.Hash(password, Iterations), EmailConfirmedAt = invite ? null : Clock.Now(),
            };
            scope.Db.AppUsers.Add(u);
            scope.Audit(owner.Actor, "auth.user_created", detail: $"{u.Id} {address}" + (invite ? ", invited" : ""));
            return u;
        }, ct);
        if (invite)
        {
            var token = await OneTimeAsync(c, user, "invite", new { redirect = c.SiteUrl }, TimeSpan.FromDays(7), ct);
            await email.SendAsync(address, "You are invited", "You have been given an account. Follow the link to sign in.", VerifyLink(baseUrl, c, "invite", token, c.SiteUrl), ct);
        }

        return UserDto(user, []);
    }

    public async Task<AppUserDto> ChangeUserAsync(Principal owner, string projectId, string id, bool? disabled, bool? confirm, bool? resetMfa, CancellationToken ct)
    {
        RequireOwner(owner);
        var user = await writer.WriteAsync(projectId, async scope =>
        {
            var u = await scope.Db.AppUsers.SingleOrDefaultAsync(x => x.Id == id && x.ProjectId == projectId, ct) ?? throw new ApiError(404, "not_found", $"No user '{id}'.");
            var what = new List<string>();
            if (disabled is { } d) { u.DisabledAt = d ? Clock.Now() : null; what.Add(d ? "turned off" : "turned on"); }
            if (confirm == true && u.EmailConfirmedAt is null) { u.EmailConfirmedAt = Clock.Now(); what.Add("email confirmed"); }
            if (resetMfa == true) { u.MfaEnabledAt = null; u.MfaSecretProtected = null; what.Add("authenticator removed"); }
            if (disabled == true || resetMfa == true) await scope.Db.AppTokens.Where(t => t.UserId == u.Id && t.Kind == "refresh").ExecuteDeleteAsync(ct);
            scope.Audit(owner.Actor, "auth.user_changed", detail: $"{u.Id} {u.Email}: {string.Join(", ", what)}");
            return u;
        }, ct);
        return UserDto(user, []);
    }

    public async Task DeleteUserAsync(Principal owner, string projectId, string id, CancellationToken ct)
    {
        RequireOwner(owner);
        await writer.WriteAsync(projectId, async scope =>
        {
            var u = await scope.Db.AppUsers.SingleOrDefaultAsync(x => x.Id == id && x.ProjectId == projectId, ct) ?? throw new ApiError(404, "not_found", $"No user '{id}'.");
            await scope.Db.AppTokens.Where(t => t.UserId == u.Id).ExecuteDeleteAsync(ct);
            await scope.Db.AppIdentities.Where(i => i.UserId == u.Id).ExecuteDeleteAsync(ct);
            await scope.Db.AppPhoneCodes.Where(x => x.ProjectId == projectId && x.UserId == u.Id).ExecuteDeleteAsync(ct);
            scope.Db.AppUsers.Remove(u);
            scope.Audit(owner.Actor, "auth.user_deleted", detail: $"{u.Id} {u.Email}");
            return true;
        }, ct);
    }
}

/// <summary>Time-based one-time passwords (RFC 6238): six digits, every 30 seconds, SHA-1, as authenticator apps expect.</summary>
public static class Totp
{
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    public static string NewSecret()
    {
        var bytes = RandomNumberGenerator.GetBytes(20);
        var sb = new StringBuilder();
        for (var i = 0; i < bytes.Length * 8; i += 5)
        {
            var index = 0;
            for (var b = 0; b < 5; b++) index = (index << 1) | ((bytes[(i + b) / 8] >> (7 - (i + b) % 8)) & 1);
            sb.Append(Alphabet[index]);
        }

        return sb.ToString();
    }

    private static byte[] Decode(string secret)
    {
        var bits = secret.TrimEnd('=').ToUpperInvariant().Select(ch => Alphabet.IndexOf(ch)).Where(v => v >= 0).ToList();
        var bytes = new byte[bits.Count * 5 / 8];
        for (var i = 0; i < bytes.Length * 8; i++)
            if (((bits[i / 5] >> (4 - i % 5)) & 1) == 1) bytes[i / 8] |= (byte)(1 << (7 - i % 8));
        return bytes;
    }

    public static string Code(string secret, long step)
    {
        var counter = BitConverter.GetBytes(step);
        if (BitConverter.IsLittleEndian) Array.Reverse(counter);
        var hash = HMACSHA1.HashData(Decode(secret), counter);
        var offset = hash[^1] & 0x0f;
        var value = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (value % 1_000_000).ToString("D6");
    }

    /// <summary>Right now, or one step either side (clocks drift).</summary>
    public static bool Check(string secret, string? code)
    {
        if (code is null || code.Trim().Length != 6) return false;
        var step = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        return Enumerable.Range(-1, 3).Any(d => CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(Code(secret, step + d)), Encoding.ASCII.GetBytes(code.Trim())));
    }

    public static string Uri(string secret, string account, string issuer) =>
        $"otpauth://totp/{System.Uri.EscapeDataString(issuer)}:{System.Uri.EscapeDataString(account)}?secret={secret}&issuer={System.Uri.EscapeDataString(issuer)}&algorithm=SHA1&digits=6&period=30";
}
