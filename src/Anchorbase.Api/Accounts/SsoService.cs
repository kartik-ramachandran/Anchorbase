using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Anchorbase.Api.Accounts;

/// <summary>
/// Single sign-on per organisation, over OpenID Connect (authorization code with PKCE). Works with Microsoft Entra ID,
/// Okta, Google Workspace, Auth0, Keycloak and any other OIDC provider. The ID token's signature, issuer, audience,
/// lifetime and nonce are all checked, and the email must be on one of the organisation's domains. An organisation can
/// use SAML 2.0 instead (<see cref="SamlService"/>); sign-ins start here either way.
/// </summary>
public sealed class SsoService(
    AccountService accounts, ControlDb db, IHttpClientFactory httpFactory, IDataProtectionProvider protection, IOptions<AnchorOptions> options,
    SamlService saml)
{
    public const string HttpClientName = "sso";
    public const string StateCookie = "ab_sso";
    private IDataProtector Protector => protection.CreateProtector("Anchorbase.Sso.v1");

    public string ProtectSecret(string secret) => Protector.Protect(secret);

    private sealed record Pending(string OrgId, string State, string Nonce, string Verifier, string Next, DateTime Expires);

    /// <summary>Reads the provider's discovery document and signing keys. Used when saving settings, to catch mistakes early.</summary>
    public async Task<OpenIdConnectConfiguration> DiscoverAsync(string issuer, CancellationToken ct)
    {
        var uri = await NetworkGuard.CheckAsync(issuer.TrimEnd('/') + "/.well-known/openid-configuration", options.Value, ct);
        var retriever = new HttpDocumentRetriever(httpFactory.CreateClient(HttpClientName)) { RequireHttps = !options.Value.AllowPrivateNetworkTargets };
        try
        {
            var config = await OpenIdConnectConfigurationRetriever.GetAsync(uri.ToString(), retriever, ct);
            if (string.IsNullOrEmpty(config.AuthorizationEndpoint) || string.IsNullOrEmpty(config.TokenEndpoint))
                throw new ApiError(422, "invalid", "That provider's discovery document has no authorization or token endpoint.");
            return config;
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or HttpRequestException)
        {
            throw new ApiError(422, "invalid", $"Could not read the provider's settings from {uri}: {e.Message}");
        }
    }

    /// <summary>Works out the organisation (from an email domain, or its slug) and returns where to send the browser.</summary>
    public async Task<string> StartAsync(HttpContext http, string? email, string? orgSlug, string? next, CancellationToken ct)
    {
        Organization? org = null;
        if (!string.IsNullOrWhiteSpace(email)) org = await accounts.SsoOrgForAsync(AccountService.Normalize(email), ct);
        else if (!string.IsNullOrWhiteSpace(orgSlug)) org = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(o => o.Slug == orgSlug, ct);
        if (org is not { SsoEnabled: true })
            throw new ApiError(404, "no_sso", "Single sign-on is not set up for that email address. Sign in with your password instead.");

        if (org.SsoProtocol == SamlService.Protocol) return await saml.StartAsync(http, org, SafeNext(next), ct);

        var config = await DiscoverAsync(org.SsoIssuer!, ct);
        var pending = new Pending(org.Id, Random(), Random(), Random(), SafeNext(next), Clock.Now().AddMinutes(10));
        http.Response.Cookies.Append(StateCookie, Protector.Protect(JsonSerializer.Serialize(pending)), new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Lax, // The provider sends the browser back with a top-level GET.
            Path = "/auth/sso",
            MaxAge = TimeSpan.FromMinutes(10),
        });

        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(pending.Verifier)));
        var query = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = org.SsoClientId,
            ["redirect_uri"] = CallbackUrl(http),
            ["scope"] = "openid email profile",
            ["state"] = pending.State,
            ["nonce"] = pending.Nonce,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["login_hint"] = string.IsNullOrWhiteSpace(email) ? null : email.Trim(),
        };
        return Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(config.AuthorizationEndpoint, query);
    }

    public string CallbackUrl(HttpContext http) => $"{A2aServer.BaseUrl(http, options.Value)}/auth/sso/callback";

    /// <summary>Finishes sign-in: checks the state, swaps the code for tokens, validates the ID token and signs the person in.</summary>
    public async Task<(User User, string Next)> CompleteAsync(HttpContext http, string? code, string? state, CancellationToken ct)
    {
        var raw = http.Request.Cookies[StateCookie];
        http.Response.Cookies.Delete(StateCookie, new CookieOptions { Path = "/auth/sso" });
        if (string.IsNullOrEmpty(raw)) throw new ApiError(400, "sso_expired", "The sign-in took too long or started in another browser. Try again.");

        Pending pending;
        try { pending = JsonSerializer.Deserialize<Pending>(Protector.Unprotect(raw))!; }
        catch (Exception e) when (e is CryptographicException or JsonException) { throw new ApiError(400, "sso_expired", "The sign-in could not be checked. Try again."); }

        if (pending.Expires < Clock.Now() || string.IsNullOrEmpty(state)
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.UTF8.GetBytes(pending.State)))
            throw new ApiError(400, "sso_state", "The sign-in could not be matched to this browser. Try again.");
        if (string.IsNullOrEmpty(code)) throw new ApiError(400, "sso_failed", "The identity provider did not send a sign-in code.");

        var org = await db.Organizations.AsNoTracking().SingleOrDefaultAsync(o => o.Id == pending.OrgId, ct);
        if (org is not { SsoEnabled: true } || org.SsoProtocol == SamlService.Protocol)
            throw new ApiError(400, "no_sso", "Single sign-on is no longer set up for this organisation.");
        var config = await DiscoverAsync(org.SsoIssuer!, ct);

        // Exchange the code (with the PKCE verifier and the client secret) for tokens.
        var form = new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["redirect_uri"] = CallbackUrl(http),
            ["client_id"] = org.SsoClientId!,
            ["code_verifier"] = pending.Verifier,
        };
        if (!string.IsNullOrEmpty(org.SsoClientSecretProtected)) form["client_secret"] = Protector.Unprotect(org.SsoClientSecretProtected);

        string idToken;
        using (var res = await httpFactory.CreateClient(HttpClientName).PostAsync(config.TokenEndpoint, new FormUrlEncodedContent(form), ct))
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode)
                throw new ApiError(400, "sso_failed", $"The identity provider refused the sign-in ({(int)res.StatusCode}). Check the client ID, secret and redirect URI.");
            using var json = JsonDocument.Parse(body);
            idToken = json.RootElement.TryGetProperty("id_token", out var t) ? t.GetString() ?? "" : "";
        }

        if (idToken.Length == 0) throw new ApiError(400, "sso_failed", "The identity provider sent no ID token.");

        var result = await new JsonWebTokenHandler().ValidateTokenAsync(idToken, new TokenValidationParameters
        {
            ValidIssuer = config.Issuer,
            ValidAudience = org.SsoClientId,
            IssuerSigningKeys = config.SigningKeys,
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(2),
        });
        if (!result.IsValid) throw new ApiError(400, "sso_invalid", $"The identity provider's token did not check out: {result.Exception?.Message}");

        var claims = result.Claims;
        string? Claim(string name) => claims.TryGetValue(name, out var v) ? v?.ToString() : null;

        if (Claim("nonce") is not { } nonce || nonce != pending.Nonce)
            throw new ApiError(400, "sso_invalid", "The identity provider's token was not issued for this sign-in.");
        if (Claim("email_verified") is { } verified && !string.Equals(verified, "true", StringComparison.OrdinalIgnoreCase))
            throw new ApiError(403, "sso_unverified", "Your identity provider has not verified your email address.");

        var addr = AccountService.Normalize(Claim("email") ?? Claim("preferred_username") ?? Claim("upn"));
        if (!addr.Contains('@')) throw new ApiError(400, "sso_invalid", "The identity provider did not say who you are (no email claim).");
        if (!OrgDto.Verified(org).Contains(AccountService.DomainOf(addr), StringComparer.OrdinalIgnoreCase))
            throw new ApiError(403, "sso_domain", $"{addr} is not on one of {org.Name}'s verified domains.");

        var user = await accounts.SsoUserAsync(org, addr, Claim("name"), ct);
        return (user, pending.Next);
    }

    private static string Random() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    /// <summary>Only paths on this site, so the sign-in cannot be used to bounce someone to another website.</summary>
    public static string SafeNext(string? next) =>
        !string.IsNullOrEmpty(next) && next.StartsWith('/') && !next.StartsWith("//", StringComparison.Ordinal) && !next.Contains('\\') ? next : "/app";
}
