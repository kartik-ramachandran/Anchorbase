using System.Net;
using System.Text.Json.Nodes;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Auth;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// Sign-in for a project's own app users (/v1/projects/{id}/auth/…), and its settings and users for project admins.
/// The sign-in endpoints need no key: an app's sign-in screen calls them before anyone is signed in.
/// </summary>
public static class AppAuthApi
{
    public sealed record SignUpBody(string? Email, string? Password, JsonObject? Data, string? RedirectTo);
    public sealed record TokenBody(string? GrantType, string? Email, string? Password, string? RefreshToken);
    public sealed record LinkBody(string? Email, string? RedirectTo, bool? CreateUser, string? Phone = null);
    public sealed record VerifyBody(string? Type, string? Token, string? Phone = null);
    public sealed record UserBody(string? Password, JsonObject? Data, string? Phone = null);
    public sealed record CodeBody(string? Code, string? MfaToken);
    public sealed record RotateBody(string? What);
    public sealed record NewUserBody(string? Email, string? Password, bool? Invite);
    public sealed record ChangeUserBody(bool? Disabled, bool? Confirm, bool? ResetMfa);

    public static void MapAppAuth(this WebApplication app)
    {
        var auth = app.MapGroup("/v1/projects/{projectId}/auth").RequireRateLimiting("app-auth");
        string BaseUrl(HttpContext http) => A2aServer.BaseUrl(http, http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value);

        async Task<Principal> Me(HttpContext http, string projectId) =>
            (await Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId)).Principal;

        // What a sign-in screen needs to know.
        auth.MapGet("/settings", async (string projectId, AnchorDb db, CancellationToken ct) =>
        {
            var c = await db.AppAuthConfigs.FindAsync([projectId], ct);
            if (c is null || !c.Enabled) return Results.Ok(new { enabled = false });
            var providers = Json.Read<List<AppProvider>>(c.ProvidersJson).Where(p => p.Enabled).Select(p => new { p.Id, p.Name, p.Kind });
            return Results.Ok(new { enabled = true, signUp = c.AllowSignUp, password = c.PasswordSignIn, magicLinks = c.MagicLinks, phone = c.PhoneSignIn, requireMfa = c.RequireMfa, providers });
        });

        auth.MapPost("/signup", async (string projectId, SignUpBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.SignUpAsync(projectId, body.Email, body.Password, body.Data, body.RedirectTo, BaseUrl(http), ct)));

        auth.MapPost("/token", async (string projectId, TokenBody body, string? grant_type, AppAuthService svc, CancellationToken ct) =>
            (body.GrantType ?? grant_type) switch
            {
                "password" => Results.Ok(await svc.PasswordAsync(projectId, body.Email, body.Password, ct)),
                "refresh_token" => Results.Ok(await svc.RefreshAsync(projectId, body.RefreshToken, ct)),
                _ => throw new ApiError(422, "invalid", "grantType is password or refresh_token."),
            });

        // An emailed link, or with a phone number instead, a code by text message.
        auth.MapPost("/otp", async (string projectId, LinkBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            if (body.Phone is not null)
            {
                await svc.SendPhoneCodeAsync(projectId, body.Phone, body.CreateUser ?? true, http.Connection.RemoteIpAddress?.ToString(), ct);
                return Results.Ok(new { sent = true });
            }

            await svc.SendLinkAsync(projectId, "magiclink", body.Email, body.RedirectTo, body.CreateUser ?? true, BaseUrl(http), ct);
            return Results.Ok(new { sent = true });
        });

        auth.MapPost("/recover", async (string projectId, LinkBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            await svc.SendLinkAsync(projectId, "recovery", body.Email, body.RedirectTo, false, BaseUrl(http), ct);
            return Results.Ok(new { sent = true });
        });

        auth.MapPost("/verify", async (string projectId, VerifyBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            body.Type is "sms" or "phone_change"
                ? Results.Ok(await svc.VerifyPhoneAsync(projectId, body.Type, body.Phone, body.Token, body.Type == "phone_change" ? await Me(http, projectId) : null, ct))
                : Results.Ok((await svc.VerifyAsync(projectId, body.Type, body.Token, ct)).Session));

        // An emailed link: confirm, sign in, and send the browser back to the app with the tokens in the fragment.
        auth.MapGet("/verify", async (string projectId, string? type, string? token, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            try
            {
                var (session, redirect) = await svc.VerifyAsync(projectId, type, token, ct);
                return Back(redirect, session, type!, type == "signup" ? "Your email is confirmed. You can go back to the app and sign in." : "You are signed in. Go back to the app.");
            }
            catch (ApiError e)
            {
                return Page("That link did not work", e.Message, 400);
            }
        });

        auth.MapGet("/authorize", async (string projectId, string? provider, string? redirect_to, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Redirect(await svc.AuthorizeAsync(projectId, provider, redirect_to, BaseUrl(http), ct)));

        auth.MapGet("/callback", async (string projectId, string? code, string? state, string? error_description, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            try
            {
                var (session, redirect) = await svc.CallbackAsync(projectId, code, state, BaseUrl(http), ct);
                return Back(redirect, session, "oauth", "You are signed in. Go back to the app.");
            }
            catch (ApiError e)
            {
                return Page("Sign-in did not finish", error_description ?? e.Message, 400);
            }
        });

        auth.MapGet("/user", async (string projectId, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetUserAsync(await Me(http, projectId), ct)));

        // A new phone number is not saved here: a code goes to it, and POST /verify with type phone_change adds it.
        auth.MapPut("/user", async (string projectId, UserBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            var me = await Me(http, projectId);
            if (body.Phone is not null) await svc.SendPhoneChangeAsync(me, body.Phone, http.Connection.RemoteIpAddress?.ToString(), ct);
            return Results.Ok(await svc.UpdateUserAsync(me, body.Password, body.Data, ct));
        });

        auth.MapPost("/logout", async (string projectId, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            await svc.SignOutAsync(await Me(http, projectId), ct);
            return Results.NoContent();
        });

        auth.MapPost("/factors", async (string projectId, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.EnrollAsync(await Me(http, projectId), ct)));

        auth.MapPost("/factors/verify", async (string projectId, CodeBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.ConfirmEnrollAsync(await Me(http, projectId), body.Code, ct)));

        auth.MapDelete("/factors", async (string projectId, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            await svc.RemoveFactorAsync(await Me(http, projectId), ct);
            return Results.NoContent();
        });

        auth.MapPost("/mfa/verify", async (string projectId, CodeBody body, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.ChallengeAsync(projectId, body.MfaToken, body.Code, ct)));

        // ---- For project admins

        var p = app.MapGroup("/v1/projects/{projectId}");
        p.MapGet("/auth-config", async (string projectId, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            var config = await svc.GetConfigAsync(await Me(http, projectId), projectId, ct);
            return Results.Ok(new { config, callbackUrl = AppAuthService.CallbackUrl(BaseUrl(http), projectId), endpoint = $"{BaseUrl(http)}/v1/projects/{projectId}" });
        });

        p.MapPut("/auth-config", async (string projectId, AppAuthConfigBody body, HttpContext http, AppAuthService svc,
            Microsoft.Extensions.Caching.Memory.IMemoryCache cache, CancellationToken ct) =>
        {
            var saved = await svc.UpdateConfigAsync(await Me(http, projectId), projectId, body, ct);
            Security.Cors.Forget(cache, projectId);
            return Results.Ok(saved);
        });

        p.MapPost("/auth-config/rotate", async (string projectId, RotateBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.RotateAsync(await Me(http, projectId), projectId, body.What ?? "", ct)));

        p.MapGet("/auth-config/secret", async (string projectId, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(new { secret = await svc.RevealSecretAsync(await Me(http, projectId), projectId, ct) }));

        p.MapGet("/app-users", async (string projectId, string? search, int? limit, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListUsersAsync(await Me(http, projectId), projectId, search, limit ?? 100, ct)));

        p.MapPost("/app-users", async (string projectId, NewUserBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateUserAsync(await Me(http, projectId), projectId, body.Email, body.Password, body.Invite ?? false, BaseUrl(http), ct), statusCode: 201));

        p.MapPatch("/app-users/{id}", async (string projectId, string id, ChangeUserBody body, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.ChangeUserAsync(await Me(http, projectId), projectId, id, body.Disabled, body.Confirm, body.ResetMfa, ct)));

        // What the project says about a user (team, plan, role): {claims.name} in policies. Never set by the user.
        p.MapPut("/app-users/{id}/claims", async (string projectId, string id, System.Text.Json.Nodes.JsonObject claims, HttpContext http, AppAuthService svc, CancellationToken ct) =>
            Results.Ok(await svc.SetClaimsAsync(await Me(http, projectId), projectId, id, claims, ct)));

        p.MapDelete("/app-users/{id}", async (string projectId, string id, HttpContext http, AppAuthService svc, CancellationToken ct) =>
        {
            await svc.DeleteUserAsync(await Me(http, projectId), projectId, id, ct);
            return Results.NoContent();
        });
    }

    /// <summary>Back to the app with the session in the URL fragment (never sent to a server), or a plain page without one.</summary>
    private static IResult Back(string? redirect, object session, string type, string done)
    {
        if (redirect is null) return Page("Done", done, 200);
        var fragment = session switch
        {
            AppSession s => $"access_token={s.AccessToken}&refresh_token={s.RefreshToken}&expires_in={s.ExpiresIn}&expires_at={s.ExpiresAt}&token_type=bearer&type={type}",
            MfaChallenge m => $"mfa_token={m.MfaToken}&type=mfa",
            _ => "",
        };
        return Results.Redirect($"{redirect.Split('#')[0]}#{fragment}");
    }

    private static IResult Page(string title, string message, int status) => Results.Content(
        $"""<!DOCTYPE html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>{WebUtility.HtmlEncode(title)}</title><body style="font:16px system-ui;background:#07150f;color:#eef8ef;display:grid;place-items:center;min-height:100vh;margin:0"><main style="max-width:420px;padding:32px;text-align:center"><h1 style="font-size:24px">{WebUtility.HtmlEncode(title)}</h1><p style="color:#a9c2b1;line-height:1.5">{WebUtility.HtmlEncode(message)}</p></main></body></html>""",
        "text/html; charset=utf-8", System.Text.Encoding.UTF8, status);
}
