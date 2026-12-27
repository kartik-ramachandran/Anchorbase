using System.Net;
using System.Text;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Accounts;

public static class AccountApi
{
    public sealed record SignupBody(string? Email, string? Password, string? Name, string? Organization, string? Invite);
    public sealed record LoginBody(string? Email, string? Password, string? Invite);
    public sealed record EmailBody(string? Email);
    public sealed record ResetBody(string? Token, string? Password);
    public sealed record TokenBody(string? Token);
    public sealed record PasswordBody(string? Current, string? Next);
    public sealed record NameBody(string? Name);
    public sealed record CodeBody(string? Code);
    public sealed record MfaLoginBody(string? Ticket, string? Code, string? Invite);
    public sealed record NewProjectBody(string? Name, string? Region, string? Server = null);
    public sealed record InviteBody(string? Email, string? Role);
    public sealed record RoleBody(string? Role);
    public sealed record AccessBody(string? Role, List<Security.Grant>? Grants, bool? CanApprove);
    public sealed record SsoBody(string? Issuer, string? ClientId, string? ClientSecret, List<string>? Domains, bool? Enforced, string? DefaultRole,
        string? Protocol = null, string? Metadata = null, string? MetadataUrl = null);

    public const string UserItem = "anchorbase.user";
    public const string StudioHeader = "X-Anchorbase-Studio";

    public static SessionUser? GetUser(this HttpContext http) => http.Items[UserItem] as SessionUser;

    private static SessionUser RequireUser(HttpContext http) =>
        http.GetUser() ?? throw new ApiError(401, "signed_out", "Sign in first.");

    private static string Base(HttpContext http) =>
        A2aServer.BaseUrl(http, http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value);

    private static void SetSessionCookie(HttpContext http, string token) =>
        http.Response.Cookies.Append(AccountService.CookieName, token, new CookieOptions
        {
            HttpOnly = true,
            Secure = http.Request.IsHttps,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = DateTimeOffset.UtcNow.Add(AccountService.SessionLife),
            IsEssential = true,
            // Sessions live in the global control plane, so one sign-in works on every regional host under this domain.
            Domain = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value.CookieDomain,
        });

    private static async Task<object> MeAsync(AccountService accounts, Domain.User user, CancellationToken ct) =>
        new { user = UserDto.From(user), organizations = await accounts.MyOrgsAsync(user.Id, ct) };

    public static void MapAccounts(this WebApplication app)
    {
        // ---------------------------------------------------------------- Pages
        var web = app.Environment.WebRootPath;
        IResult Page(string file) => Results.File(Path.Combine(web, file), "text/html; charset=utf-8");
        app.MapGet("/app", (HttpContext h) => { h.Response.Headers.CacheControl = "no-cache"; return Page("app.html"); });
        foreach (var path in new[] { "/login", "/signup", "/forgot", "/reset", "/verify" })
            app.MapGet(path, (HttpContext h) => { h.Response.Headers.CacheControl = "no-cache"; return Page("auth.html"); });

        var auth = app.MapGroup("/auth").RequireRateLimiting("auth");

        // ---------------------------------------------------------------- Sign up, sign in, out
        auth.MapPost("/signup", async (SignupBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            var user = await accounts.SignupAsync(b.Email, b.Password, b.Name, b.Organization, b.Invite, Base(http), ct);
            SetSessionCookie(http, await accounts.StartSessionAsync(user, "password", http.Request.Headers.UserAgent, ct));
            return Results.Json(await MeAsync(accounts, user, ct), statusCode: 201);
        });

        auth.MapPost("/login", async (LoginBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            var user = await accounts.CheckPasswordAsync(b.Email, b.Password, ct);
            // A second factor: no session yet, only a ticket to finish with the authenticator's code.
            if (user.MfaEnabled) return Results.Ok(new { mfaRequired = true, ticket = await accounts.MfaChallengeAsync(user, ct) });
            var token = await accounts.StartSessionAsync(user, "password", http.Request.Headers.UserAgent, ct);
            SetSessionCookie(http, token);
            if (!string.IsNullOrWhiteSpace(b.Invite))
            {
                var who = await accounts.ResolveSessionAsync(token, ct);
                await accounts.AcceptInviteAsync(who!, b.Invite, ct);
            }

            return Results.Ok(await MeAsync(accounts, user, ct));
        });

        auth.MapPost("/mfa/login", async (MfaLoginBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            var user = await accounts.MfaCompleteAsync(b.Ticket, b.Code, ct);
            var token = await accounts.StartSessionAsync(user, "password+totp", http.Request.Headers.UserAgent, ct);
            SetSessionCookie(http, token);
            if (!string.IsNullOrWhiteSpace(b.Invite))
                await accounts.AcceptInviteAsync((await accounts.ResolveSessionAsync(token, ct))!, b.Invite, ct);
            return Results.Ok(await MeAsync(accounts, user, ct));
        });

        auth.MapPost("/mfa/setup", async (HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.MfaSetupAsync(RequireUser(http), ct)));

        auth.MapPost("/mfa/enable", async (CodeBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.MfaEnableAsync(RequireUser(http), b.Code, ct)));

        auth.MapPost("/mfa/disable", async (CodeBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.MfaDisableAsync(RequireUser(http), b.Code, ct)));

        auth.MapPost("/logout", async (HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            if (http.Request.Cookies[AccountService.CookieName] is { } token) await accounts.EndSessionAsync(token, ct);
            http.Response.Cookies.Delete(AccountService.CookieName, new CookieOptions
            {
                Path = "/", Domain = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value.CookieDomain,
            });
            return Results.Ok(new { signedOut = true });
        });

        auth.MapGet("/me", async (HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await MeAsync(accounts, RequireUser(http).User, ct)));

        // ---------------------------------------------------------------- Email and passwords
        auth.MapPost("/forgot", async (EmailBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            await accounts.ForgotPasswordAsync(b.Email, Base(http), ct);
            return Results.Ok(new { sent = true, message = "If there is an account for that address, we have emailed it a link." });
        });

        auth.MapPost("/reset", async (ResetBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            var user = await accounts.ResetPasswordAsync(b.Token, b.Password, ct);
            // A reset link proves the inbox, not the authenticator: someone with a second factor still needs it.
            if (user.MfaEnabled) return Results.Ok(new { mfaRequired = true, ticket = await accounts.MfaChallengeAsync(user, ct) });
            SetSessionCookie(http, await accounts.StartSessionAsync(user, "password", http.Request.Headers.UserAgent, ct));
            return Results.Ok(await MeAsync(accounts, user, ct));
        });

        auth.MapPost("/verify", async (TokenBody b, AccountService accounts, CancellationToken ct) =>
        {
            var user = await accounts.VerifyEmailAsync(b.Token, ct);
            return Results.Ok(new { verified = true, email = user.Email });
        });

        auth.MapPost("/resend", async (HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            await accounts.SendVerificationAsync(RequireUser(http).User, Base(http), ct);
            return Results.Ok(new { sent = true });
        });

        auth.MapPost("/password", async (PasswordBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            await accounts.ChangePasswordAsync(RequireUser(http), b.Current, b.Next, ct);
            return Results.Ok(new { changed = true });
        });

        auth.MapPost("/invite/accept", async (TokenBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.AcceptInviteAsync(RequireUser(http), b.Token, ct)));

        // ---------------------------------------------------------------- Single sign-on
        auth.MapGet("/sso/check", async (string? email, AccountService accounts, CancellationToken ct) =>
        {
            var org = await accounts.SsoOrgForAsync(AccountService.Normalize(email), ct);
            return Results.Ok(new
            {
                sso = org is not null, organization = org?.Name, enforced = org?.SsoEnforced ?? false,
                protocol = org is null ? null : org.SsoProtocol ?? "oidc",
            });
        });

        auth.MapGet("/sso/start", async (string? email, string? org, string? next, HttpContext http, SsoService sso, CancellationToken ct) =>
        {
            try
            {
                return Results.Redirect(await sso.StartAsync(http, email, org, next, ct));
            }
            catch (ApiError e)
            {
                return Results.Redirect($"/login?error={Uri.EscapeDataString(e.Message)}");
            }
        });

        auth.MapGet("/sso/callback", async (string? code, string? state, string? error, string? error_description, HttpContext http,
            SsoService sso, AccountService accounts, CancellationToken ct) =>
        {
            if (!string.IsNullOrEmpty(error))
                return Results.Redirect($"/login?error={Uri.EscapeDataString($"Your identity provider said: {error_description ?? error}")}");
            try
            {
                var (user, next) = await sso.CompleteAsync(http, code, state, ct);
                SetSessionCookie(http, await accounts.StartSessionAsync(user, "sso", http.Request.Headers.UserAgent, ct));
                return Results.Redirect(next);
            }
            catch (ApiError e)
            {
                return Results.Redirect($"/login?error={Uri.EscapeDataString(e.Message)}");
            }
        });

        // SAML: this server's metadata for one organisation, and the ACS its identity provider posts the response to.
        auth.MapGet("/saml/{orgId}/metadata", async (string orgId, HttpContext http, ControlDb db, SamlService saml, CancellationToken ct) =>
        {
            if (!await db.Organizations.AsNoTracking().AnyAsync(o => o.Id == orgId, ct))
                throw new ApiError(404, "not_found", "There is no such organisation.");
            return Results.Text(saml.SpMetadata(http, orgId), "application/samlmetadata+xml", Encoding.UTF8);
        });

        auth.MapPost("/saml/{orgId}/acs", async (string orgId, HttpContext http, SamlService saml, AccountService accounts, CancellationToken ct) =>
        {
            try
            {
                var (user, next) = await saml.CompleteAsync(http, orgId, ct);
                SetSessionCookie(http, await accounts.StartSessionAsync(user, "sso", http.Request.Headers.UserAgent, ct));
                return Results.Redirect(next);
            }
            catch (ApiError e)
            {
                return Results.Redirect($"/login?error={Uri.EscapeDataString(e.Message)}");
            }
        });

        // ---------------------------------------------------------------- Organisations
        var orgs = app.MapGroup("/v1/orgs");

        orgs.MapGet("", async (HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.MyOrgsAsync(RequireUser(http).User.Id, ct)));

        orgs.MapPost("", async (NameBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Json(await accounts.CreateOrgAsync(RequireUser(http), b.Name, ct), statusCode: 201));

        orgs.MapGet("/{orgId}/members", async (string orgId, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.MembersAsync(RequireUser(http), orgId, ct)));

        orgs.MapPatch("/{orgId}/members/{userId}", async (string orgId, string userId, RoleBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.SetRoleAsync(RequireUser(http), orgId, userId, b.Role, ct)));

        orgs.MapDelete("/{orgId}/members/{userId}", async (string orgId, string userId, HttpContext http, AccountService accounts, CancellationToken ct) =>
        {
            await accounts.RemoveMemberAsync(RequireUser(http), orgId, userId, ct);
            return Results.Ok(new { removed = true });
        });

        orgs.MapGet("/{orgId}/invites", async (string orgId, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.InvitesAsync(RequireUser(http), orgId, ct)));

        orgs.MapPost("/{orgId}/invites", async (string orgId, InviteBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Json(await accounts.InviteAsync(RequireUser(http), orgId, b.Email, b.Role, Base(http), ct), statusCode: 201));

        orgs.MapGet("/{orgId}/projects", async (string orgId, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.ProjectsAsync(RequireUser(http), orgId, ct)));

        orgs.MapPost("/{orgId}/projects", async (string orgId, NewProjectBody b, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Json(await accounts.CreateProjectAsync(RequireUser(http), orgId, b.Name, b.Region, ct, b.Server), statusCode: 201));

        // ---------------------------------------------------------------- Who can do what in a project
        app.MapGet("/v1/projects/{projectId}/people", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, AccountService accounts, CancellationToken ct) =>
        {
            await Security.Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            return Results.Ok(await accounts.PeopleAsync(projectId, ct));
        });

        app.MapPut("/v1/projects/{projectId}/people/{userId}", async (string projectId, string userId, AccessBody b, HttpContext http, AnchorDb db,
            IOptions<AnchorOptions> opt, AccountService accounts, CancellationToken ct) =>
        {
            var a = await Security.Access.ForProjectAsync(http, db, opt.Value, projectId, ownerOnly: true);
            return Results.Ok(await accounts.SetAccessAsync(a.Principal, projectId, userId, b.Role, b.Grants, b.CanApprove ?? false, ct));
        });

        orgs.MapGet("/{orgId}/sso", async (string orgId, HttpContext http, AccountService accounts, SsoService sso, SamlService saml, CancellationToken ct) =>
        {
            var (org, _) = await accounts.RequireMemberAsync(RequireUser(http), orgId, manage: true, ct);
            return Results.Ok(new
            {
                enabled = org.SsoEnabled,
                protocol = org.SsoProtocol ?? "oidc",
                // What to give a SAML identity provider, and what it gave us.
                saml = new
                {
                    entityId = saml.EntityId(http, org.Id),
                    acsUrl = saml.AcsUrl(http, org.Id),
                    metadataUrl = saml.MetadataUrl(http, org.Id),
                    idpEntityId = org.SamlEntityId,
                    idpSsoUrl = org.SamlSsoUrl,
                    idpMetadataUrl = org.SamlMetadataUrl,
                    certificates = SamlService.Certificates(org).Select(c => new
                    {
                        subject = c.Subject, fingerprint = SamlService.Fingerprint(c), notAfter = c.NotAfter.ToUniversalTime(),
                        expired = c.NotAfter.ToUniversalTime() < DateTime.UtcNow,
                    }),
                },
                issuer = org.SsoIssuer,
                clientId = org.SsoClientId,
                hasSecret = !string.IsNullOrEmpty(org.SsoClientSecretProtected),
                domains = OrgDto.Domains(org.SsoDomains),
                verifiedDomains = OrgDto.Verified(org),
                // What to add to DNS, per domain, to prove the organisation controls it.
                verification = OrgDto.Domains(org.SsoDomains).Select(d => new
                {
                    domain = d, type = "TXT", name = DomainProof.RecordName(d),
                    value = org.SsoDomainToken is null ? null : DomainProof.RecordValue(org.SsoDomainToken),
                    verified = OrgDto.Verified(org).Contains(d),
                }),
                enforced = org.SsoEnforced,
                defaultRole = org.SsoDefaultRole,
                redirectUri = sso.CallbackUrl(http),
                startUrl = $"{Base(http)}/auth/sso/start?org={Uri.EscapeDataString(org.Slug)}",
            });
        });

        orgs.MapPut("/{orgId}/sso", async (string orgId, SsoBody b, HttpContext http, AccountService accounts, SsoService sso, SamlService saml, CancellationToken ct) =>
        {
            var who = RequireUser(http);
            await accounts.RequireMemberAsync(who, orgId, manage: true, ct);
            if (string.Equals(b.Protocol, SamlService.Protocol, StringComparison.OrdinalIgnoreCase))
            {
                // New metadata (pasted, or read from its URL) replaces the provider; none keeps the one set up already.
                var fromUrl = string.IsNullOrWhiteSpace(b.Metadata) && !string.IsNullOrWhiteSpace(b.MetadataUrl);
                var idp = string.IsNullOrWhiteSpace(b.Metadata) && !fromUrl ? null : await saml.ReadMetadataAsync(b.Metadata, b.MetadataUrl, ct);
                return Results.Ok(await accounts.SetSamlAsync(who, orgId, idp, fromUrl ? b.MetadataUrl!.Trim() : null, b.Domains,
                    b.Enforced ?? false, b.DefaultRole, ct));
            }

            if (b.Protocol is { Length: > 0 } protocol && !protocol.Equals("oidc", StringComparison.OrdinalIgnoreCase))
                throw new ApiError(422, "invalid", "The protocol is oidc or saml.");
            if (string.IsNullOrWhiteSpace(b.Issuer) || string.IsNullOrWhiteSpace(b.ClientId))
                throw new ApiError(422, "invalid", "The issuer URL and client ID are required.");
            await sso.DiscoverAsync(b.Issuer, ct); // Fails early if the issuer is wrong or unreachable.
            var secret = string.IsNullOrWhiteSpace(b.ClientSecret) ? null : sso.ProtectSecret(b.ClientSecret.Trim());
            return Results.Ok(await accounts.SetSsoAsync(who, orgId, b.Issuer, b.ClientId, secret, b.Domains, b.Enforced ?? false, b.DefaultRole, ct));
        });

        orgs.MapPost("/{orgId}/sso/verify", async (string orgId, HttpContext http, AccountService accounts, DomainTxtLookup dns, CancellationToken ct) =>
            Results.Ok(await accounts.VerifySsoDomainsAsync(RequireUser(http), orgId, dns, ct)));

        orgs.MapDelete("/{orgId}/sso", async (string orgId, HttpContext http, AccountService accounts, CancellationToken ct) =>
            Results.Ok(await accounts.ClearSsoAsync(RequireUser(http), orgId, ct)));

        // ---------------------------------------------------------------- Local email outbox
        if (app.Environment.IsDevelopment())
        {
            app.MapGet("/dev/outbox", (EmailSender email, Auth.SmsOutbox sms) =>
            {
                var sb = new StringBuilder("<!DOCTYPE html><html lang=en><meta charset=utf-8><script src=\"/icons.js\"></script><script src=\"/theme.js\"></script>")
                    .Append("<meta name=viewport content=\"width=device-width, initial-scale=1\"><title>Outbox · Anchorbase</title>")
                    .Append("<link rel=stylesheet href=\"/design.css\"><link rel=stylesheet href=\"/site.css\">")
                    .Append("<style>.outbox{max-width:760px;margin:40px auto;padding:0 16px}.outbox header{display:flex;justify-content:space-between;align-items:center}")
                    .Append(".outbox article{border:1px solid var(--border);border-radius:20px;padding:18px 22px;margin:12px 0;background:var(--panel)}")
                    .Append(".outbox pre{white-space:pre-wrap;color:var(--muted);font-size:13px}.outbox h1{font-size:32px;font-stretch:125%;letter-spacing:-.035em}.outbox small{color:var(--faint)}</style>")
                    .Append("<main class=outbox><header><h1>Outbox</h1><button class=theme-toggle type=button data-theme-toggle aria-label=\"Switch light or dark\"></button></header>")
                    .Append("<p><small>Emails this server would have sent. Local development only; set Anchorbase:Smtp:Host to send for real.</small></p>");
                if (email.Recent.Count == 0) sb.Append("<p>No emails yet.</p>");
                foreach (var m in email.Recent)
                {
                    sb.Append("<article><strong>").Append(WebUtility.HtmlEncode(m.Subject)).Append("</strong><br><small>To ")
                        .Append(WebUtility.HtmlEncode(m.To)).Append(" · ").Append(Clock.Format(m.At)).Append("</small><pre>")
                        .Append(WebUtility.HtmlEncode(m.Text)).Append("</pre>");
                    if (m.Link is not null) sb.Append("<a href=\"").Append(WebUtility.HtmlEncode(m.Link)).Append("\">Open the link</a>");
                    sb.Append("</article>");
                }

                // Codes app users sign in with by phone, while the SMS provider is the outbox.
                foreach (var m in sms.Recent)
                {
                    sb.Append("<article><strong>Text message</strong><br><small>To ").Append(WebUtility.HtmlEncode(m.To)).Append(" · ")
                        .Append(Clock.Format(m.At)).Append("</small><pre>").Append(WebUtility.HtmlEncode(m.Text)).Append("</pre></article>");
                }

                return Results.Content(sb.Append("</main>").ToString(), "text/html; charset=utf-8");
            });
        }
    }
}
