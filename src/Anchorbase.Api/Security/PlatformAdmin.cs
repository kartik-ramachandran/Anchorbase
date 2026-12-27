using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Security;

/// <summary>
/// Who may run the platform: whoever sends the admin key, or a signed-in account listed in
/// <c>Anchorbase:PlatformAdmins</c> (by default only after a second factor or SSO). Either way the platform admin sees
/// and runs projects, organisations, people and servers, never a project's rows, files or audit entries.
/// </summary>
public static class PlatformAdmin
{
    /// <summary>The platform admin making this request, or a 401/403 saying how to become one.</summary>
    public static Principal Require(HttpContext http)
    {
        if (http.GetPrincipal() is { } principal)
            return principal.Kind == PrincipalKind.Admin ? principal
                : throw new ApiError(403, "forbidden", "This needs the platform admin key, not a project key.");

        if (http.Items[Accounts.AccountApi.UserItem] is not Accounts.SessionUser who)
            throw new ApiError(401, "unauthorized", "Send the platform admin key, or sign in with an account allowed to run the platform.");

        var options = http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value;
        if (!IsListed(options, who.User.Email))
            throw new ApiError(403, "forbidden", "This account is not a platform admin. Add its email to Anchorbase:PlatformAdmins, or use the admin key.");
        if (options.PlatformAdminsNeedStrongSignIn && who.Session.Method is not ("password+totp" or "sso"))
            throw new ApiError(403, "strong_sign_in", "Running the platform needs a sign-in with an authenticator code or SSO. Turn on two-step sign-in in Your account, then sign in again.");
        return new Principal($"admin:{who.User.Id}", who.User.Email, PrincipalKind.Admin, null, []);
    }

    public static bool IsListed(AnchorOptions options, string email) =>
        options.PlatformAdmins.Any(a => string.Equals(a.Trim(), email, StringComparison.OrdinalIgnoreCase));

    /// <summary>Notes what the platform admin did, in the platform's own log. The caller saves.</summary>
    public static void Log(ControlDb control, HttpContext http, Principal admin, string action, string? target, string? detail = null) =>
        control.PlatformAudit.Add(new PlatformAuditEntry
        {
            At = Clock.Now(), ActorId = admin.KeyId, ActorName = admin.Name, Action = action, Target = target,
            Detail = detail is { Length: > 2000 } ? detail[..2000] : detail,
            Ip = http.Connection.RemoteIpAddress?.ToString(),
        });
}
