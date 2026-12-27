using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Accounts;

public sealed record UserDto(string Id, string Email, string Name, bool EmailVerified, bool HasPassword, DateTime CreatedAt, bool MfaEnabled)
{
    public static UserDto From(User u) => new(u.Id, u.Email, u.Name, u.EmailVerifiedAt is not null, u.PasswordHash is not null, u.CreatedAt, u.MfaEnabled);
}

public sealed record OrgDto(string Id, string Name, string Slug, string Role, bool SsoEnabled, bool SsoEnforced, IReadOnlyList<string> SsoDomains,
    IReadOnlyList<string> SsoVerifiedDomains)
{
    public static OrgDto From(Organization o, string role) =>
        new(o.Id, o.Name, o.Slug, role, o.SsoEnabled, o.SsoEnforced, Domains(o.SsoDomains), Verified(o));

    /// <summary>The listed domains the organisation has proved it controls: the only ones that sign anyone in.</summary>
    public static IReadOnlyList<string> Verified(Organization o) =>
        Domains(o.SsoVerifiedDomains).Where(d => Domains(o.SsoDomains).Contains(d, StringComparer.OrdinalIgnoreCase)).ToList();

    public static IReadOnlyList<string> Domains(string? s) =>
        (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed record MemberDto(string UserId, string Email, string Name, string Role, DateTime JoinedAt, DateTime? LastLoginAt);

public sealed record InviteDto(string Email, string Role, string InvitedBy, DateTime ExpiresAt);

/// <summary>One person's access to a project. Fixed is true for organisation owners and admins, who always have full control.</summary>
public sealed record PersonAccessDto(
    string UserId, string Email, string Name, string OrgRole, string Role, bool Overridden, bool Fixed,
    IReadOnlyList<Grant> Grants, bool CanApprove);

/// <summary>Who is signed in on this request (from the session cookie).</summary>
public sealed record SessionUser(User User, UserSession Session);

/// <summary>
/// Anchorbase accounts: people, their organisations and sessions. Passwords are PBKDF2 hashes; every emailed link
/// is single-use, short-lived and stored only as a hash. Sign-in failures never say whether the email exists.
/// </summary>
public sealed partial class AccountService(ControlDb db, EmailSender email, AdminService admin, ProjectWriter writer, IOptions<AnchorOptions> options,
    Regions.RegionClient regions, Microsoft.AspNetCore.DataProtection.IDataProtectionProvider protection)
{
    private Microsoft.AspNetCore.DataProtection.IDataProtector Mfa => protection.CreateProtector("Anchorbase.Accounts.Mfa.v1");

    // ---------------------------------------------------------------- A second factor (an authenticator app)

    /// <summary>Starts setting up an authenticator: a new secret, kept aside until a first code proves the app has it.</summary>
    public async Task<object> MfaSetupAsync(SessionUser who, CancellationToken ct)
    {
        var user = await db.Users.SingleAsync(u => u.Id == who.User.Id, ct);
        var secret = Auth.Totp.NewSecret();
        user.MfaPendingProtected = Mfa.Protect(secret);
        await db.SaveChangesAsync(ct);
        return new { secret, uri = Auth.Totp.Uri(secret, user.Email, "Anchorbase") };
    }

    public async Task<UserDto> MfaEnableAsync(SessionUser who, string? code, CancellationToken ct)
    {
        var user = await db.Users.SingleAsync(u => u.Id == who.User.Id, ct);
        if (user.MfaPendingProtected is null) throw new ApiError(409, "no_setup", "Start setting up an authenticator first.");
        if (!Auth.Totp.Check(Mfa.Unprotect(user.MfaPendingProtected), code)) throw new ApiError(422, "invalid_code", "That code is not right. Check the time on your phone, and try the newest code.");
        user.MfaSecretProtected = user.MfaPendingProtected;
        user.MfaPendingProtected = null;
        // Other browsers signed in with a password alone: sign them out.
        await db.Sessions.Where(s => s.UserId == user.Id && s.TokenHash != who.Session.TokenHash).ExecuteDeleteAsync(ct);
        await Services.OrgAudit.AddForMemberAsync(db, user, "member.mfa_enabled", null, null, ct);
        await db.SaveChangesAsync(ct);
        return UserDto.From(user);
    }

    public async Task<UserDto> MfaDisableAsync(SessionUser who, string? code, CancellationToken ct)
    {
        var user = await db.Users.SingleAsync(u => u.Id == who.User.Id, ct);
        if (user.MfaSecretProtected is null) return UserDto.From(user);
        if (!Auth.Totp.Check(Mfa.Unprotect(user.MfaSecretProtected), code)) throw new ApiError(422, "invalid_code", "That code is not right.");
        user.MfaSecretProtected = null;
        await Services.OrgAudit.AddForMemberAsync(db, user, "member.mfa_disabled", null, null, ct);
        await db.SaveChangesAsync(ct);
        return UserDto.From(user);
    }

    /// <summary>A password was right and the account has a second factor: a short-lived ticket to finish with a code.</summary>
    public Task<string> MfaChallengeAsync(User user, CancellationToken ct) =>
        IssueTokenAsync("mfa_login", user.Email, user.Id, null, null, null, TimeSpan.FromMinutes(5), ct);

    /// <summary>Finishes a sign-in with the authenticator's code. Wrong codes count towards the same lockout as wrong passwords.</summary>
    public async Task<User> MfaCompleteAsync(string? ticket, string? code, CancellationToken ct)
    {
        var t = await FindTokenAsync(ticket, "mfa_login", ct) ?? throw new ApiError(401, "mfa_expired", "That sign-in took too long. Start again.");
        var user = await db.Users.SingleAsync(u => u.Id == t.UserId, ct);
        if (user.LockedUntil is { } until && until > Clock.Now())
            throw new ApiError(429, "locked", "Too many wrong codes. Try again later.");
        if (user.MfaSecretProtected is null || !Auth.Totp.Check(Mfa.Unprotect(user.MfaSecretProtected), code))
        {
            user.FailedLogins += 1;
            if (user.FailedLogins >= MaxFailures)
            {
                user.LockedUntil = Clock.Now().Add(LockFor);
                user.FailedLogins = 0;
                t.UsedAt = Clock.Now();
            }

            await db.SaveChangesAsync(ct);
            throw new ApiError(401, "invalid_code", "That code is not right.");
        }

        t.UsedAt = Clock.Now();
        user.FailedLogins = 0;
        await db.SaveChangesAsync(ct);
        return user;
    }

    public const string CookieName = "ab_session";
    public static readonly TimeSpan SessionLife = TimeSpan.FromDays(14);
    private const int MaxFailures = 5;
    private static readonly TimeSpan LockFor = TimeSpan.FromMinutes(15);

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();

    public static string Normalize(string? email) => (email ?? "").Trim().ToLowerInvariant();

    public static string DomainOf(string email) => email[(email.IndexOf('@') + 1)..];

    private int Iterations => options.Value.PasswordIterations;

    // ---------------------------------------------------------------- Sign up, sign in, sessions

    public async Task<User> SignupAsync(string? rawEmail, string? password, string? name, string? orgName, string? inviteToken, string baseUrl, CancellationToken ct)
    {
        var addr = Normalize(rawEmail);
        if (!EmailPattern().IsMatch(addr)) throw new ApiError(422, "invalid", "Enter a valid email address.");
        if (string.IsNullOrWhiteSpace(name)) throw new ApiError(422, "invalid", "Enter your name.");
        if (Passwords.Problem(password, addr) is { } problem) throw new ApiError(422, "weak_password", problem);

        OneTimeToken? invite = null;
        if (!string.IsNullOrWhiteSpace(inviteToken))
        {
            invite = await FindTokenAsync(inviteToken, "invite", ct);
            if (invite is null || invite.Email != addr) throw new ApiError(422, "invalid", "That invitation is not valid for this email address.");
        }
        else if (!options.Value.AllowSignup)
        {
            throw new ApiError(403, "signup_closed", "Sign-up is by invitation only on this deployment.");
        }

        if (await SsoOrgForAsync(addr, ct) is { SsoEnforced: true } sso)
            throw new ApiError(403, "use_sso", $"{sso.Name} signs its people in with single sign-on. Use “Continue with SSO”.");

        if (await db.Users.AnyAsync(u => u.Email == addr, ct))
            throw new ApiError(409, "exists", "There is already an account for that email. Sign in, or reset your password.");

        var user = new User
        {
            Id = Ids.New("usr"),
            Email = addr,
            Name = name.Trim(),
            PasswordHash = Passwords.Hash(password!, Iterations),
            CreatedAt = Clock.Now(),
            // An invitation was sent to this address, so following it proves the inbox.
            EmailVerifiedAt = invite is null ? null : Clock.Now(),
        };
        db.Users.Add(user);

        if (invite is not null)
        {
            invite.UsedAt = Clock.Now();
            db.Memberships.Add(new Membership { OrganizationId = invite.OrganizationId!, UserId = user.Id, Role = invite.Role ?? OrgRoles.Member, CreatedAt = Clock.Now() });
        }
        else
        {
            var org = NewOrg(string.IsNullOrWhiteSpace(orgName) ? $"{user.Name.Split(' ')[0]}'s organisation" : orgName.Trim());
            db.Organizations.Add(org);
            db.Memberships.Add(new Membership { OrganizationId = org.Id, UserId = user.Id, Role = OrgRoles.Owner, CreatedAt = Clock.Now() });
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            throw new ApiError(409, "exists", "There is already an account for that email. Sign in, or reset your password.");
        }

        if (invite is null) await SendVerificationAsync(user, baseUrl, ct);
        return user;
    }

    public async Task<User> CheckPasswordAsync(string? rawEmail, string? password, CancellationToken ct)
    {
        var addr = Normalize(rawEmail);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Email == addr, ct);
        const string wrong = "That email and password don't match an account.";

        if (user is null)
        {
            Passwords.Verify(password ?? "", Passwords.Decoy(Iterations)); // Same time as a real check.
            throw new ApiError(401, "invalid_login", wrong);
        }

        if (user.LockedUntil is { } until && until > Clock.Now())
            throw new ApiError(429, "locked", $"Too many wrong passwords. Try again after {(int)Math.Ceiling((until - Clock.Now()).TotalMinutes)} minutes, or reset your password.");

        if (await SsoOrgForAsync(addr, ct) is { SsoEnforced: true } sso)
            throw new ApiError(403, "use_sso", $"{sso.Name} signs its people in with single sign-on. Use “Continue with SSO”.");

        if (!Passwords.Verify(password ?? "", user.PasswordHash))
        {
            user.FailedLogins += 1;
            var locked = user.FailedLogins >= MaxFailures;
            if (locked)
            {
                user.LockedUntil = Clock.Now().Add(LockFor);
                user.FailedLogins = 0;
            }

            await Services.OrgAudit.AddForMemberAsync(db, user, locked ? "member.locked_out" : "member.sign_in_failed", "wrong password", null, ct);
            await db.SaveChangesAsync(ct);
            throw new ApiError(401, "invalid_login", user.PasswordHash is null ? "This account signs in with SSO. Use “Continue with SSO”, or reset your password to add one." : wrong);
        }

        user.FailedLogins = 0;
        user.LockedUntil = null;
        await db.SaveChangesAsync(ct);
        return user;
    }

    /// <summary>Starts a session and returns the raw token for the cookie. Only its hash is stored.</summary>
    public async Task<string> StartSessionAsync(User user, string method, string? userAgent, CancellationToken ct)
    {
        // Every way in (password, authenticator, SSO) ends here, so a suspension holds whichever is used.
        if (await db.Users.AsNoTracking().Where(u => u.Id == user.Id).Select(u => u.SuspendedAt).SingleAsync(ct) is not null)
            throw new ApiError(403, "suspended", "This account is suspended. Ask whoever runs this Anchorbase to lift it.");
        var token = Keys.New();
        db.Sessions.Add(new UserSession
        {
            TokenHash = Keys.Hash(token),
            UserId = user.Id,
            Method = method,
            CreatedAt = Clock.Now(),
            ExpiresAt = Clock.Now().Add(SessionLife),
            UserAgent = userAgent?.Length > 300 ? userAgent[..300] : userAgent,
        });
        var tracked = await db.Users.SingleAsync(u => u.Id == user.Id, ct);
        tracked.LastLoginAt = Clock.Now();
        await Services.OrgAudit.AddForMemberAsync(db, user, "member.signed_in", method, null, ct);
        await db.SaveChangesAsync(ct);
        return token;
    }

    public async Task<SessionUser?> ResolveSessionAsync(string token, CancellationToken ct)
    {
        var hash = Keys.Hash(token);
        var session = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.TokenHash == hash, ct);
        if (session is null || session.ExpiresAt <= Clock.Now()) return null;
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Id == session.UserId, ct);
        return user is null || user.SuspendedAt is not null ? null : new SessionUser(user, session);
    }

    public async Task EndSessionAsync(string token, CancellationToken ct) =>
        await db.Sessions.Where(s => s.TokenHash == Keys.Hash(token)).ExecuteDeleteAsync(ct);

    // ---------------------------------------------------------------- Email verification and password reset

    public async Task SendVerificationAsync(User user, string baseUrl, CancellationToken ct)
    {
        if (user.EmailVerifiedAt is not null) return;
        var token = await IssueTokenAsync("verify_email", user.Email, user.Id, null, null, null, TimeSpan.FromHours(24), ct);
        var link = $"{baseUrl}/verify?token={Uri.EscapeDataString(token)}";
        await email.SendAsync(user.Email, "Confirm your email for Anchorbase",
            $"Hi {user.Name},\n\nConfirm your email address for Anchorbase:\n{link}\n\nThe link works once, for 24 hours. If you did not sign up, ignore this email.", link, ct);
    }

    public async Task<User> VerifyEmailAsync(string? token, CancellationToken ct)
    {
        var t = await FindTokenAsync(token, "verify_email", ct) ?? throw new ApiError(400, "invalid_token", "That link has expired or was already used. Sign in and ask for a new one.");
        var user = await db.Users.SingleAsync(u => u.Id == t.UserId, ct);
        user.EmailVerifiedAt ??= Clock.Now();
        t.UsedAt = Clock.Now();
        await db.SaveChangesAsync(ct);
        return user;
    }

    /// <summary>Always succeeds from the caller's point of view, so it cannot be used to find out who has an account.</summary>
    public async Task ForgotPasswordAsync(string? rawEmail, string baseUrl, CancellationToken ct)
    {
        var addr = Normalize(rawEmail);
        var user = await db.Users.SingleOrDefaultAsync(u => u.Email == addr, ct);
        if (user is null) return;

        if (await SsoOrgForAsync(addr, ct) is { SsoEnforced: true } sso)
        {
            await email.SendAsync(user.Email, "Signing in to Anchorbase",
                $"Hi {user.Name},\n\nSomeone asked to reset your Anchorbase password. {sso.Name} signs you in with single sign-on, so there is no password to reset: choose “Continue with SSO” on the sign-in page.\n\n{baseUrl}/login", $"{baseUrl}/login", ct);
            return;
        }

        var token = await IssueTokenAsync("reset_password", user.Email, user.Id, null, null, null, TimeSpan.FromHours(1), ct);
        var link = $"{baseUrl}/reset?token={Uri.EscapeDataString(token)}";
        await email.SendAsync(user.Email, "Reset your Anchorbase password",
            $"Hi {user.Name},\n\nChoose a new password for Anchorbase:\n{link}\n\nThe link works once, for one hour. If you did not ask for this, ignore this email; your password has not changed.", link, ct);
    }

    public async Task<User> ResetPasswordAsync(string? token, string? password, CancellationToken ct)
    {
        var t = await FindTokenAsync(token, "reset_password", ct) ?? throw new ApiError(400, "invalid_token", "That link has expired or was already used. Ask for a new one.");
        var user = await db.Users.SingleAsync(u => u.Id == t.UserId, ct);
        if (Passwords.Problem(password, user.Email) is { } problem) throw new ApiError(422, "weak_password", problem);

        user.PasswordHash = Passwords.Hash(password!, Iterations);
        user.EmailVerifiedAt ??= Clock.Now(); // They opened a link sent to this inbox.
        user.FailedLogins = 0;
        user.LockedUntil = null;
        t.UsedAt = Clock.Now();
        // A reset signs out every other browser.
        await db.Sessions.Where(s => s.UserId == user.Id).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
        return user;
    }

    public async Task ChangePasswordAsync(SessionUser who, string? current, string? next, CancellationToken ct)
    {
        var user = await db.Users.SingleAsync(u => u.Id == who.User.Id, ct);
        if (user.PasswordHash is not null && !Passwords.Verify(current ?? "", user.PasswordHash))
            throw new ApiError(422, "invalid", "Your current password is wrong.");
        if (Passwords.Problem(next, user.Email) is { } problem) throw new ApiError(422, "weak_password", problem);
        user.PasswordHash = Passwords.Hash(next!, Iterations);
        await db.Sessions.Where(s => s.UserId == user.Id && s.TokenHash != who.Session.TokenHash).ExecuteDeleteAsync(ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task<string> IssueTokenAsync(
        string purpose, string addr, string? userId, string? orgId, string? role, string? invitedBy, TimeSpan life, CancellationToken ct)
    {
        // Only the newest link of each kind works.
        await db.OneTimeTokens
            .Where(t => t.Email == addr && t.Purpose == purpose && t.UsedAt == null && t.OrganizationId == orgId)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.UsedAt, Clock.Now()), ct);

        var token = Keys.New();
        db.OneTimeTokens.Add(new OneTimeToken
        {
            TokenHash = Keys.Hash(token),
            Purpose = purpose,
            Email = addr,
            UserId = userId,
            OrganizationId = orgId,
            Role = role,
            InvitedBy = invitedBy,
            CreatedAt = Clock.Now(),
            ExpiresAt = Clock.Now().Add(life),
        });
        await db.SaveChangesAsync(ct);
        return token;
    }

    private async Task<OneTimeToken?> FindTokenAsync(string? token, string purpose, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var hash = Keys.Hash(token.Trim());
        var t = await db.OneTimeTokens.SingleOrDefaultAsync(x => x.TokenHash == hash && x.Purpose == purpose, ct);
        return t is null || t.UsedAt is not null || t.ExpiresAt <= Clock.Now() ? null : t;
    }

    // ---------------------------------------------------------------- Organisations

    private static Organization NewOrg(string name) => new()
    {
        Id = Ids.New("org"),
        Name = name.Length > 80 ? name[..80] : name,
        Slug = $"{Slugify(name)}-{Guid.NewGuid().ToString("N")[..6]}",
        CreatedAt = Clock.Now(),
    };

    private static string Slugify(string s)
    {
        var slug = Regex.Replace(s.ToLowerInvariant(), "[^a-z0-9]+", "-").Trim('-');
        return slug.Length == 0 ? "org" : slug.Length > 40 ? slug[..40].Trim('-') : slug;
    }

    public async Task<Organization?> SsoOrgForAsync(string addr, CancellationToken ct)
    {
        if (!addr.Contains('@')) return null;
        var domain = DomainOf(addr);
        var candidates = await db.Organizations.AsNoTracking()
            .Where(o => o.SsoVerifiedDomains != null && o.SsoVerifiedDomains.Contains(domain))
            .ToListAsync(ct);
        return candidates.FirstOrDefault(o => o.SsoEnabled && OrgDto.Verified(o).Contains(domain, StringComparer.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<OrgDto>> MyOrgsAsync(string userId, CancellationToken ct)
    {
        var rows = await (from m in db.Memberships.AsNoTracking()
                          join o in db.Organizations.AsNoTracking() on m.OrganizationId equals o.Id
                          where m.UserId == userId
                          orderby o.Name
                          select new { o, m.Role }).ToListAsync(ct);
        return rows.Select(r => OrgDto.From(r.o, r.Role)).ToList();
    }

    public async Task<OrgDto> CreateOrgAsync(SessionUser who, string? name, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ApiError(422, "invalid", "Name the organisation.");
        var org = NewOrg(name.Trim());
        db.Organizations.Add(org);
        db.Memberships.Add(new Membership { OrganizationId = org.Id, UserId = who.User.Id, Role = OrgRoles.Owner, CreatedAt = Clock.Now() });
        Services.OrgAudit.Add(db, org.Id, who.User.Id, who.User.Name, "org.created", detail: org.Name);
        await db.SaveChangesAsync(ct);
        return OrgDto.From(org, OrgRoles.Owner);
    }

    /// <summary>The caller's role in the organisation; 404 if they are not in it (so it does not reveal that it exists).</summary>
    public async Task<(Organization Org, string Role)> RequireMemberAsync(SessionUser who, string orgId, bool manage, CancellationToken ct)
    {
        var m = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(x => x.OrganizationId == orgId && x.UserId == who.User.Id, ct)
                ?? throw new ApiError(404, "not_found", "No such organisation.");
        if (manage && !OrgRoles.CanManage(m.Role)) throw new ApiError(403, "forbidden", "Only an owner or admin of the organisation can do that.");
        var org = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
        return (org, m.Role);
    }

    public async Task<IReadOnlyList<MemberDto>> MembersAsync(SessionUser who, string orgId, CancellationToken ct)
    {
        await RequireMemberAsync(who, orgId, manage: false, ct);
        return await (from m in db.Memberships.AsNoTracking()
                      join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                      where m.OrganizationId == orgId
                      orderby u.Name
                      select new MemberDto(u.Id, u.Email, u.Name, m.Role, m.CreatedAt, u.LastLoginAt)).ToListAsync(ct);
    }

    public async Task<IReadOnlyList<InviteDto>> InvitesAsync(SessionUser who, string orgId, CancellationToken ct)
    {
        await RequireMemberAsync(who, orgId, manage: true, ct);
        var now = Clock.Now();
        return await db.OneTimeTokens.AsNoTracking()
            .Where(t => t.OrganizationId == orgId && t.Purpose == "invite" && t.UsedAt == null && t.ExpiresAt > now)
            .OrderBy(t => t.Email)
            .Select(t => new InviteDto(t.Email, t.Role ?? OrgRoles.Member, t.InvitedBy ?? "", t.ExpiresAt))
            .ToListAsync(ct);
    }

    public async Task<InviteDto> InviteAsync(SessionUser who, string orgId, string? rawEmail, string? role, string baseUrl, CancellationToken ct)
    {
        var (org, myRole) = await RequireMemberAsync(who, orgId, manage: true, ct);
        var addr = Normalize(rawEmail);
        if (!EmailPattern().IsMatch(addr)) throw new ApiError(422, "invalid", "Enter a valid email address.");
        role = string.IsNullOrWhiteSpace(role) ? OrgRoles.Member : role.Trim().ToLowerInvariant();
        if (!OrgRoles.All.Contains(role)) throw new ApiError(422, "invalid", "Role must be owner, admin, member or viewer.");
        if (role == OrgRoles.Owner && myRole != OrgRoles.Owner) throw new ApiError(403, "forbidden", "Only an owner can invite another owner.");

        var existingUser = await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.Email == addr, ct);
        if (existingUser is not null && await db.Memberships.AnyAsync(m => m.OrganizationId == orgId && m.UserId == existingUser.Id, ct))
            throw new ApiError(409, "exists", $"{addr} is already a member.");

        var token = await IssueTokenAsync("invite", addr, existingUser?.Id, orgId, role, who.User.Name, TimeSpan.FromDays(7), ct);
        var link = existingUser is null
            ? $"{baseUrl}/signup?invite={Uri.EscapeDataString(token)}&email={Uri.EscapeDataString(addr)}"
            : $"{baseUrl}/login?invite={Uri.EscapeDataString(token)}";
        await email.SendAsync(addr, $"{who.User.Name} invited you to {org.Name} on Anchorbase",
            $"Hi,\n\n{who.User.Name} invited you to join {org.Name} on Anchorbase as {role}.\n\n{link}\n\nThe invitation works once, for 7 days.", link, ct);
        Services.OrgAudit.Add(db, orgId, who.User.Id, who.User.Name, "member.invited", addr, $"as {role}");
        await db.SaveChangesAsync(ct);
        return new InviteDto(addr, role, who.User.Name, Clock.Now().AddDays(7));
    }

    public async Task<OrgDto> AcceptInviteAsync(SessionUser who, string? token, CancellationToken ct)
    {
        var t = await FindTokenAsync(token, "invite", ct) ?? throw new ApiError(400, "invalid_token", "That invitation has expired or was already used.");
        if (t.Email != who.User.Email)
            throw new ApiError(403, "wrong_account", $"That invitation is for {t.Email}. Sign in with that address to accept it.");
        if (!await db.Memberships.AnyAsync(m => m.OrganizationId == t.OrganizationId && m.UserId == who.User.Id, ct))
            db.Memberships.Add(new Membership { OrganizationId = t.OrganizationId!, UserId = who.User.Id, Role = t.Role ?? OrgRoles.Member, CreatedAt = Clock.Now() });
        t.UsedAt = Clock.Now();
        var user = await db.Users.SingleAsync(u => u.Id == who.User.Id, ct);
        user.EmailVerifiedAt ??= Clock.Now();
        Services.OrgAudit.Add(db, t.OrganizationId!, who.User.Id, who.User.Name, "member.joined", who.User.Email, $"as {t.Role ?? OrgRoles.Member}");
        await db.SaveChangesAsync(ct);
        var org = await db.Organizations.SingleAsync(o => o.Id == t.OrganizationId, ct);
        return OrgDto.From(org, t.Role ?? OrgRoles.Member);
    }

    public async Task<MemberDto> SetRoleAsync(SessionUser who, string orgId, string userId, string? role, CancellationToken ct)
    {
        var (_, myRole) = await RequireMemberAsync(who, orgId, manage: true, ct);
        role = role?.Trim().ToLowerInvariant() ?? "";
        if (!OrgRoles.All.Contains(role)) throw new ApiError(422, "invalid", "Role must be owner, admin, member or viewer.");
        var m = await db.Memberships.SingleOrDefaultAsync(x => x.OrganizationId == orgId && x.UserId == userId, ct)
                ?? throw new ApiError(404, "not_found", "No such member.");
        if ((role == OrgRoles.Owner || m.Role == OrgRoles.Owner) && myRole != OrgRoles.Owner)
            throw new ApiError(403, "forbidden", "Only an owner can make or change an owner.");
        if (m.Role == OrgRoles.Owner && role != OrgRoles.Owner && await OwnerCountAsync(orgId, ct) == 1)
            throw new ApiError(409, "last_owner", "An organisation needs at least one owner.");
        var u = await db.Users.AsNoTracking().SingleAsync(x => x.Id == userId, ct);
        Services.OrgAudit.Add(db, orgId, who.User.Id, who.User.Name, "member.role_changed", u.Email, $"{m.Role} → {role}");
        m.Role = role;
        await db.SaveChangesAsync(ct);
        return new MemberDto(u.Id, u.Email, u.Name, role, m.CreatedAt, u.LastLoginAt);
    }

    public async Task RemoveMemberAsync(SessionUser who, string orgId, string userId, CancellationToken ct)
    {
        var self = userId == who.User.Id;
        var (_, myRole) = await RequireMemberAsync(who, orgId, manage: !self, ct);
        var m = await db.Memberships.SingleOrDefaultAsync(x => x.OrganizationId == orgId && x.UserId == userId, ct)
                ?? throw new ApiError(404, "not_found", "No such member.");
        if (m.Role == OrgRoles.Owner && !self && myRole != OrgRoles.Owner) throw new ApiError(403, "forbidden", "Only an owner can remove an owner.");
        if (m.Role == OrgRoles.Owner && await OwnerCountAsync(orgId, ct) == 1)
            throw new ApiError(409, "last_owner", "An organisation needs at least one owner. Make someone else an owner first.");
        db.Memberships.Remove(m);
        var gone = await db.Users.AsNoTracking().Where(x => x.Id == userId).Select(x => x.Email).SingleAsync(ct);
        Services.OrgAudit.Add(db, orgId, who.User.Id, who.User.Name, self ? "member.left" : "member.removed", gone, $"was {m.Role}");
        await db.SaveChangesAsync(ct);
    }

    private Task<int> OwnerCountAsync(string orgId, CancellationToken ct) =>
        db.Memberships.CountAsync(x => x.OrganizationId == orgId && x.Role == OrgRoles.Owner, ct);

    // ---------------------------------------------------------------- Projects in organisations

    public async Task<IReadOnlyList<object>> ProjectsAsync(SessionUser who, string orgId, CancellationToken ct)
    {
        var (_, orgRole) = await RequireMemberAsync(who, orgId, manage: false, ct);
        var region = options.Value.Region;
        var overrides = await db.ProjectMembers.AsNoTracking().Where(m => m.UserId == who.User.Id).ToDictionaryAsync(m => m.ProjectId, ct);
        // From the directory in the control plane: the organisation's projects in every region, not only this one.
        return (await db.Directory.AsNoTracking().Where(p => p.OrganizationId == orgId).OrderBy(p => p.Name).ToListAsync(ct))
            .Select(p => (p, role: RoleIn(orgRole, overrides.GetValueOrDefault(p.ProjectId))))
            .Where(x => x.role != ProjectRoles.None) // Projects someone has no access to are not listed for them.
            .Select(x => (object)new
            {
                Id = x.p.ProjectId, x.p.Name, x.p.Region, x.p.CreatedAt, x.role,
                here = string.Equals(x.p.Region, region, StringComparison.OrdinalIgnoreCase),
                endpoint = options.Value.EndpointFor(x.p.Region),
            })
            .ToList();
    }

    /// <summary>What an organisation role gives in every project, unless overridden for one project.</summary>
    public static string DefaultProjectRole(string orgRole) => orgRole switch
    {
        OrgRoles.Owner or OrgRoles.Admin => ProjectRoles.Admin,
        OrgRoles.Viewer => ProjectRoles.Viewer,
        _ => ProjectRoles.Editor,
    };

    /// <summary>Owners and admins always have full control; anyone else gets their override, or their organisation role's default.</summary>
    private static string RoleIn(string orgRole, ProjectMember? overrideRow) =>
        OrgRoles.CanManage(orgRole) ? ProjectRoles.Admin : overrideRow?.Role ?? DefaultProjectRole(orgRole);

    /// <summary>
    /// A new project in the organisation, in this region or another one. Another region makes it there (its data never
    /// passes through here) and lists it in the shared directory.
    /// </summary>
    public async Task<ProjectDto> CreateProjectAsync(SessionUser who, string orgId, string? name, string? region, CancellationToken ct, string? server = null)
    {
        var (org, _) = await RequireMemberAsync(who, orgId, manage: true, ct);
        var actor = new Actor(who.User.Id, who.User.Name, "user");
        var target = string.IsNullOrWhiteSpace(region) ? options.Value.Region : region.Trim();
        // The organisation's limits: which regions its data may live in, and how many projects it may have.
        if (Services.QuotaService.RegionProblem(org, target) is { } notHere) throw new ApiError(403, "region_not_allowed", notHere);
        if (org.MaxProjects is { } most && await db.Directory.CountAsync(d => d.OrganizationId == orgId, ct) >= most)
            throw new ApiError(403, "quota", $"{org.Name} may have at most {most} projects. Delete one, or ask for a higher limit.");
        var created = string.Equals(target, options.Value.Region, StringComparison.OrdinalIgnoreCase)
            ? await admin.CreateOrgProjectAsync(actor, orgId, name ?? "", ct, server)
            : await regions.CreateProjectAsync(target, actor, orgId, name ?? "", ct);
        Services.OrgAudit.Add(db, orgId, who.User.Id, who.User.Name, "project.created", created.Id, $"{created.Name} in {created.Region}");
        await db.SaveChangesAsync(ct);
        return created;
    }

    /// <summary>
    /// A signed-in member of the project's organisation, with what their role allows in this project, acting under
    /// their own name. Null when they are not in the organisation or have no access to this project.
    /// </summary>
    public Task<Principal?> MemberPrincipalAsync(SessionUser who, string projectId, CancellationToken ct) =>
        MemberPrincipalAsync(who.User, projectId, who.Session.Method is "password+totp" or "sso", ct);

    /// <summary>The same, for a person known by their account alone (an OAuth grant they made earlier, say).</summary>
    public async Task<Principal?> MemberPrincipalAsync(User user, string projectId, bool strong, CancellationToken ct)
    {
        var orgId = await db.Directory.AsNoTracking().Where(p => p.ProjectId == projectId).Select(p => p.OrganizationId).SingleOrDefaultAsync(ct);
        if (orgId is null) return null;
        var membership = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(m => m.OrganizationId == orgId && m.UserId == user.Id, ct);
        if (membership is null) return null;
        var row = await db.ProjectMembers.AsNoTracking().SingleOrDefaultAsync(m => m.ProjectId == projectId && m.UserId == user.Id, ct);
        var role = RoleIn(membership.Role, row);
        if (role == ProjectRoles.None) return null;
        var grants = ProjectRoles.GrantsFor(role, row is null ? null : Json.Read<List<Grant>>(row.GrantsJson));
        return new Principal(user.Id, user.Name, PrincipalKind.User, projectId, grants, role, row?.CanApprove ?? false, strongAuth: strong);
    }

    // ---------------------------------------------------------------- Who can do what in a project

    public async Task<IReadOnlyList<PersonAccessDto>> PeopleAsync(string projectId, CancellationToken ct)
    {
        var orgId = await db.Directory.AsNoTracking().Where(p => p.ProjectId == projectId).Select(p => p.OrganizationId).SingleOrDefaultAsync(ct)
                    ?? throw new ApiError(409, "no_organisation", "This project is not in an organisation, so only keys can open it.");
        var people = await (from m in db.Memberships.AsNoTracking()
                            join u in db.Users.AsNoTracking() on m.UserId equals u.Id
                            where m.OrganizationId == orgId
                            orderby u.Name
                            select new { u.Id, u.Email, u.Name, m.Role }).ToListAsync(ct);
        var rows = await db.ProjectMembers.AsNoTracking().Where(x => x.ProjectId == projectId).ToDictionaryAsync(x => x.UserId, ct);
        return people.Select(p =>
        {
            var row = rows.GetValueOrDefault(p.Id);
            var isFixed = OrgRoles.CanManage(p.Role);
            var role = RoleIn(p.Role, row);
            var grants = row is not null && role == ProjectRoles.Custom ? Json.Read<List<Grant>>(row.GrantsJson) : (IReadOnlyList<Grant>)[];
            return new PersonAccessDto(p.Id, p.Email, p.Name, p.Role, role, row is not null && !isFixed, isFixed, grants,
                role == ProjectRoles.Custom && (row?.CanApprove ?? false));
        }).ToList();
    }

    /// <summary>Sets one person's access to a project ("default" goes back to their organisation role). Audited in the project's log.</summary>
    public async Task<PersonAccessDto> SetAccessAsync(
        Principal by, string projectId, string userId, string? role, IReadOnlyList<Grant>? grants, bool canApprove, CancellationToken ct)
    {
        if (!by.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin can change who can do what.");
        var orgId = await db.Directory.AsNoTracking().Where(p => p.ProjectId == projectId).Select(p => p.OrganizationId).SingleOrDefaultAsync(ct)
                    ?? throw new ApiError(409, "no_organisation", "This project is not in an organisation.");
        var membership = await db.Memberships.AsNoTracking().SingleOrDefaultAsync(m => m.OrganizationId == orgId && m.UserId == userId, ct)
                         ?? throw new ApiError(404, "not_found", "That person is not in this project's organisation.");
        if (OrgRoles.CanManage(membership.Role))
            throw new ApiError(409, "fixed", "Organisation owners and admins always have full control. Change their organisation role first.");

        role = role?.Trim().ToLowerInvariant() ?? "";
        var reset = role is "" or "default";
        if (!reset && !ProjectRoles.All.Contains(role))
            throw new ApiError(422, "invalid", "Role must be default, admin, editor, viewer, custom or none.");
        var clean = (grants ?? []).Where(g => !string.IsNullOrWhiteSpace(g.Collection)).Select(g => g with { Collection = g.Collection.Trim() }).ToList();
        if (role == ProjectRoles.Custom && clean.Count == 0) throw new ApiError(422, "invalid", "A custom role needs at least one grant.");

        var user = await db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, ct);

        // Access lives in the control plane (so every region sees it); the record of the change goes in the project's
        // own audit log, in its region.
        var row = await db.ProjectMembers.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.UserId == userId, ct);
        if (reset)
        {
            if (row is not null) db.ProjectMembers.Remove(row);
        }
        else
        {
            if (row is null)
            {
                row = new ProjectMember { ProjectId = projectId, UserId = userId };
                db.ProjectMembers.Add(row);
            }

            row.Role = role;
            row.GrantsJson = Json.Write(role == ProjectRoles.Custom ? clean : []);
            row.CanApprove = role == ProjectRoles.Custom && canApprove;
            row.UpdatedAt = Clock.Now();
            row.UpdatedBy = by.Name;
        }

        await db.SaveChangesAsync(ct);
        await writer.WriteAsync(projectId, scope =>
        {
            var effective = reset ? DefaultProjectRole(membership.Role) : role;
            scope.Audit(by.Actor, "access.changed", detail:
                $"{user.Name} <{user.Email}>: {(reset ? $"back to the organisation default ({effective})" : effective)}",
                after: role == ProjectRoles.Custom ? Json.Write(new { grants = clean, canApprove }) : null);
            return Task.FromResult(true);
        }, ct);

        return (await PeopleAsync(projectId, ct)).Single(p => p.UserId == userId);
    }

    // ---------------------------------------------------------------- Single sign-on settings

    public async Task<OrgDto> SetSsoAsync(SessionUser who, string orgId, string? issuer, string? clientId, string? protectedSecret,
        IReadOnlyList<string>? domains, bool enforced, string? defaultRole, CancellationToken ct)
    {
        var (tracked, clean, role) = await PrepareSsoAsync(who, orgId, domains, enforced, defaultRole, ct);
        var switched = tracked.SsoProtocol == SamlService.Protocol;
        tracked.SsoProtocol = null;
        tracked.SamlEntityId = tracked.SamlSsoUrl = tracked.SamlCertificates = tracked.SamlMetadataUrl = null;
        tracked.SsoIssuer = issuer!.Trim().TrimEnd('/');
        tracked.SsoClientId = clientId!.Trim();
        if (protectedSecret is not null) tracked.SsoClientSecretProtected = protectedSecret;
        Services.OrgAudit.Add(db, orgId, who.User.Id, who.User.Name, "sso.updated", tracked.SsoIssuer,
            $"{(switched ? "switched from SAML to OpenID Connect; " : "")}domains {string.Join(", ", clean)}{(enforced ? "; required for everyone" : "")}{(protectedSecret is not null ? "; new client secret" : "")}");
        await db.SaveChangesAsync(ct);
        return OrgDto.From(tracked, role);
    }

    /// <summary>
    /// Sets up SAML: the provider's entity id, sign-in URL and signing certificates, from its metadata. With no new
    /// metadata, the provider already set up is kept (to change domains or the default role only).
    /// </summary>
    public async Task<OrgDto> SetSamlAsync(SessionUser who, string orgId, SamlService.IdpSettings? idp, string? metadataUrl,
        IReadOnlyList<string>? domains, bool enforced, string? defaultRole, CancellationToken ct)
    {
        var (tracked, clean, role) = await PrepareSsoAsync(who, orgId, domains, enforced, defaultRole, ct);
        var wasSaml = tracked.SsoProtocol == SamlService.Protocol && tracked.SamlEntityId is not null;
        if (idp is null && !wasSaml) throw new ApiError(422, "invalid", "Paste your identity provider's SAML metadata, or give its metadata URL.");

        var detail = new List<string> { !wasSaml && tracked.SsoIssuer is not null ? "switched from OpenID Connect to SAML" : "SAML" };
        if (idp is not null)
        {
            if (wasSaml && tracked.SamlEntityId != idp.EntityId) detail.Add($"provider was {tracked.SamlEntityId}");
            var certs = SamlService.StoreCertificates(idp);
            if (certs != tracked.SamlCertificates)
                detail.Add($"signing certificate{(idp.Certificates.Count == 1 ? "" : "s")} {string.Join(", ", idp.Certificates.Select(SamlService.Fingerprint))}");
            tracked.SamlEntityId = idp.EntityId;
            tracked.SamlSsoUrl = idp.SsoUrl;
            tracked.SamlCertificates = certs;
            tracked.SamlMetadataUrl = metadataUrl;
        }

        tracked.SsoProtocol = SamlService.Protocol;
        tracked.SsoIssuer = tracked.SsoClientId = tracked.SsoClientSecretProtected = null;
        detail.Add($"domains {string.Join(", ", clean)}");
        if (enforced) detail.Add("required for everyone");
        Services.OrgAudit.Add(db, orgId, who.User.Id, who.User.Name, "sso.updated", tracked.SamlEntityId, string.Join("; ", detail));
        await db.SaveChangesAsync(ct);
        return OrgDto.From(tracked, role);
    }

    /// <summary>What both kinds of single sign-on share: owners only, the domains, the default role and enforcement.</summary>
    private async Task<(Organization Tracked, List<string> Domains, string Role)> PrepareSsoAsync(SessionUser who, string orgId,
        IReadOnlyList<string>? domains, bool enforced, string? defaultRole, CancellationToken ct)
    {
        var (_, role) = await RequireMemberAsync(who, orgId, manage: true, ct);
        if (role != OrgRoles.Owner) throw new ApiError(403, "forbidden", "Only an owner can change single sign-on.");

        var clean = (domains ?? []).Select(d => d.Trim().TrimStart('@').ToLowerInvariant()).Where(d => d.Length > 0).Distinct().ToList();
        if (clean.Count == 0) throw new ApiError(422, "invalid", "Name at least one email domain, like example.com.");
        if (clean.Any(d => !d.Contains('.') || d.Contains('@') || d.Contains(' ')))
            throw new ApiError(422, "invalid", "Domains look like example.com.");
        defaultRole = string.IsNullOrWhiteSpace(defaultRole) ? OrgRoles.Member : defaultRole.Trim().ToLowerInvariant();
        if (defaultRole is not (OrgRoles.Member or OrgRoles.Admin)) throw new ApiError(422, "invalid", "New SSO users join as member or admin.");

        // A domain can belong to one organisation's SSO only: the one that proved it controls it. Listing a domain claims
        // nothing until it is verified, so nobody can block a domain's real owner by listing it first.
        var others = await db.Organizations.AsNoTracking().Where(o => o.Id != orgId && o.SsoVerifiedDomains != null).ToListAsync(ct);
        var taken = clean.Where(d => others.Any(o => OrgDto.Verified(o).Contains(d))).ToList();
        if (taken.Count > 0) throw new ApiError(409, "domain_taken", $"{string.Join(", ", taken)} already signs in through another organisation.");

        // Owners keep a way in: enforcing SSO needs the owner's own address to be on one of the domains.
        if (enforced && !clean.Contains(DomainOf(who.User.Email)))
            throw new ApiError(422, "invalid", "Before enforcing SSO, sign in with an address on one of its domains, so you cannot lock yourself out.");

        var tracked = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
        tracked.SsoDomains = string.Join(',', clean);
        tracked.SsoDomainToken ??= Keys.New()[..32].Replace("_", "x").Replace("-", "y");
        tracked.SsoVerifiedDomains = string.Join(',', OrgDto.Domains(tracked.SsoVerifiedDomains).Where(clean.Contains));
        tracked.SsoEnforced = enforced;
        tracked.SsoDefaultRole = defaultRole;
        return (tracked, clean, role);
    }

    /// <summary>
    /// Checks each listed domain's TXT record (<see cref="DomainProof"/>) and marks the ones that carry this organisation's
    /// value as verified. Only then do they sign anyone in, or link existing accounts on them to the organisation.
    /// </summary>
    public async Task<object> VerifySsoDomainsAsync(SessionUser who, string orgId, DomainTxtLookup dns, CancellationToken ct)
    {
        var (_, role) = await RequireMemberAsync(who, orgId, manage: true, ct);
        if (role != OrgRoles.Owner) throw new ApiError(403, "forbidden", "Only an owner can change single sign-on.");
        var org = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
        if (string.IsNullOrEmpty(org.SsoDomainToken)) throw new ApiError(409, "no_sso", "Set up single sign-on first.");
        var verified = OrgDto.Domains(org.SsoVerifiedDomains).ToList();
        var others = await db.Organizations.AsNoTracking().Where(o => o.Id != orgId && o.SsoVerifiedDomains != null).ToListAsync(ct);
        var results = new List<object>();
        foreach (var domain in OrgDto.Domains(org.SsoDomains))
        {
            if (verified.Contains(domain)) { results.Add(new { domain, verified = true }); continue; }
            if (others.Any(o => OrgDto.Verified(o).Contains(domain)))
            {
                results.Add(new { domain, verified = false, problem = "Another organisation has already verified this domain." });
                continue;
            }

            var txt = await dns.TxtAsync(DomainProof.RecordName(domain), ct);
            var ok = txt.Any(t => t.Trim() == DomainProof.RecordValue(org.SsoDomainToken));
            if (ok) verified.Add(domain);
            results.Add(ok ? new { domain, verified = true }
                : new { domain, verified = false, problem = $"No TXT record {DomainProof.RecordName(domain)} with the value {DomainProof.RecordValue(org.SsoDomainToken)} yet. DNS changes can take a few minutes." });
        }

        var newly = verified.Except(OrgDto.Domains(org.SsoVerifiedDomains)).ToList();
        org.SsoVerifiedDomains = verified.Count == 0 ? null : string.Join(',', verified);
        foreach (var d in newly) Services.OrgAudit.Add(db, orgId, who.User.Id, who.User.Name, "sso.domain_verified", d);
        await db.SaveChangesAsync(ct);
        return new { domains = results, organization = OrgDto.From(org, role) };
    }

    public async Task<OrgDto> ClearSsoAsync(SessionUser who, string orgId, CancellationToken ct)
    {
        var (_, role) = await RequireMemberAsync(who, orgId, manage: true, ct);
        if (role != OrgRoles.Owner) throw new ApiError(403, "forbidden", "Only an owner can change single sign-on.");
        var org = await db.Organizations.SingleAsync(o => o.Id == orgId, ct);
        org.SsoIssuer = org.SsoClientId = org.SsoClientSecretProtected = org.SsoDomains = org.SsoVerifiedDomains = null;
        org.SsoProtocol = org.SamlEntityId = org.SamlSsoUrl = org.SamlCertificates = org.SamlMetadataUrl = null;
        org.SsoEnforced = false;
        Services.OrgAudit.Add(db, orgId, who.User.Id, who.User.Name, "sso.cleared");
        await db.SaveChangesAsync(ct);
        return OrgDto.From(org, role);
    }

    /// <summary>Signs in (or creates) the person an organisation's identity provider vouched for.</summary>
    public async Task<User> SsoUserAsync(Organization org, string addr, string? name, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Email == addr, ct);
        if (user is null)
        {
            user = new User { Id = Ids.New("usr"), Email = addr, Name = string.IsNullOrWhiteSpace(name) ? addr.Split('@')[0] : name.Trim(), CreatedAt = Clock.Now() };
            db.Users.Add(user);
        }

        user.EmailVerifiedAt ??= Clock.Now();
        user.FailedLogins = 0;
        user.LockedUntil = null;
        if (!await db.Memberships.AnyAsync(m => m.OrganizationId == org.Id && m.UserId == user.Id, ct))
            db.Memberships.Add(new Membership { OrganizationId = org.Id, UserId = user.Id, Role = org.SsoDefaultRole, CreatedAt = Clock.Now() });
        await db.SaveChangesAsync(ct);
        return user;
    }
}
