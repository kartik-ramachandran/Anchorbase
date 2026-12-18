using System.Text;
using System.Text.Json;

namespace Anchorbase.Client;

/// <summary>Sign-in events.</summary>
public enum AuthEvent
{
    /// <summary>Someone signed in.</summary>
    SignedIn,

    /// <summary>They signed out, or their session ended.</summary>
    SignedOut,

    /// <summary>The tokens were refreshed.</summary>
    TokenRefreshed,

    /// <summary>The user's details changed.</summary>
    UserUpdated,
}

/// <summary>
/// Sign-in for your app's users (<c>/v1/projects/{project}/auth</c>). Once someone signs in, every request carries their
/// access token, refreshed shortly before it ends.
/// </summary>
public sealed class AuthClient
{
    private const int MarginSeconds = 30;
    private readonly Core _core;
    private readonly SemaphoreSlim _refresh = new(1, 1);

    internal AuthClient(Core core, bool autoRefresh)
    {
        _core = core;
        AutoRefresh = autoRefresh;
        core.UserToken = AccessTokenAsync;
        Mfa = new MfaClient(this);
    }

    /// <summary>Refresh the access token shortly before it ends.</summary>
    public bool AutoRefresh { get; set; }

    /// <summary>The current session, or null.</summary>
    public Session? Session { get; private set; }

    /// <summary>Raised on each sign-in, sign-out, refresh and change to the user.</summary>
    public event Action<AuthEvent, Session?>? StateChanged;

    /// <summary>Authenticator-app codes for the signed-in user.</summary>
    public MfaClient Mfa { get; }

    private void Set(Session? session, AuthEvent? e)
    {
        Session = session;
        if (e is { } ev) StateChanged?.Invoke(ev, session);
    }

    private static bool Ending(Session s) => s.ExpiresAt - MarginSeconds <= DateTimeOffset.UtcNow.ToUnixTimeSeconds();

    private async Task<string?> AccessTokenAsync(CancellationToken ct)
    {
        var s = Session;
        if (s is null) return null;
        if (AutoRefresh && Ending(s)) return (await RefreshSessionAsync(ct: ct)).Data?.AccessToken;
        return s.AccessToken;
    }

    /// <summary>Uses a session you already have, for example one you kept between runs.</summary>
    public void SetSession(Session session) => Set(session, AuthEvent.SignedIn);

    /// <summary>Swaps the refresh token for new tokens. The old one stops working: using it again ends the session.</summary>
    public async Task<Result<Session>> RefreshSessionAsync(string? refreshToken = null, CancellationToken ct = default)
    {
        var seen = Session?.RefreshToken;
        await _refresh.WaitAsync(ct);
        try
        {
            // Another caller refreshed while this one waited: use its tokens rather than spend the old one twice.
            if (refreshToken is null && Session is { } now && seen is not null && now.RefreshToken != seen) return new() { Data = now, Status = 200 };
            var token = refreshToken ?? Session?.RefreshToken;
            if (token is null) return new() { Status = 401, Error = new AnchorbaseException("no_session", "No one is signed in.", 401) };
            var r = await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/auth/token", ct),
                new { grantType = "refresh_token", refreshToken = token }, auth: AuthMode.Key, ct: ct);
            if (r.Error is not null)
            {
                if (refreshToken is null && r.Status is 401 or 403) Set(null, AuthEvent.SignedOut);
                return new() { Status = r.Status, Error = r.Error };
            }

            var session = Core.Read<Session>(r.Json)!;
            Set(session, AuthEvent.TokenRefreshed);
            return new() { Data = session, Status = r.Status };
        }
        finally
        {
            _refresh.Release();
        }
    }

    internal Result<AuthResponse> SignedIn(Raw r)
    {
        if (r.Error is not null) return new() { Status = r.Status, Error = r.Error };
        var j = r.Json ?? default;
        if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("accessToken", out _))
        {
            var session = j.Deserialize<Session>(Core.Json)!;
            Set(session, AuthEvent.SignedIn);
            return new() { Status = r.Status, Data = new AuthResponse { User = session.User, Session = session } };
        }

        if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("mfaRequired", out var m) && m.ValueKind == JsonValueKind.True)
            return new() { Status = r.Status, Data = new AuthResponse { MfaToken = j.GetProperty("mfaToken").GetString() } };

        return new()
        {
            Status = r.Status,
            Data = new AuthResponse
            {
                User = j.ValueKind == JsonValueKind.Object && j.TryGetProperty("user", out var u) && u.ValueKind == JsonValueKind.Object ? u.Deserialize<AppUser>(Core.Json) : null,
                ConfirmationSent = j.ValueKind == JsonValueKind.Object && j.TryGetProperty("confirmationSent", out var c) && c.ValueKind == JsonValueKind.True,
            },
        };
    }

    private async Task<Raw> PostAsync(string path, object body, CancellationToken ct, AuthMode auth = AuthMode.Key) =>
        await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync(path, ct), body, auth: auth, ct: ct);

    /// <summary>Makes an account. Signs in at once, unless the project wants the email confirmed first.</summary>
    public async Task<Result<AuthResponse>> SignUpAsync(string email, string password, object? data = null, string? redirectTo = null, CancellationToken ct = default) =>
        SignedIn(await PostAsync("/auth/signup", new { email, password, data, redirectTo }, ct));

    /// <summary>Signs in with email and password. A user with a second factor gets <see cref="AuthResponse.MfaToken"/> instead of a session.</summary>
    public async Task<Result<AuthResponse>> SignInWithPasswordAsync(string email, string password, CancellationToken ct = default) =>
        SignedIn(await PostAsync("/auth/token", new { grantType = "password", email, password }, ct));

    /// <summary>Emails a sign-in link (a magic link).</summary>
    public async Task<Result<JsonElement>> SignInWithOtpAsync(string email, string? redirectTo = null, bool createUser = true, CancellationToken ct = default) =>
        (await PostAsync("/auth/otp", new { email, redirectTo, createUser }, ct)).As<JsonElement>();

    /// <summary>Signs in with the token from an emailed link. <paramref name="type"/> is magiclink, signup, recovery or invite.</summary>
    public async Task<Result<AuthResponse>> VerifyOtpAsync(string type, string token, CancellationToken ct = default) =>
        SignedIn(await PostAsync("/auth/verify", new { type, token }, ct));

    /// <summary>Emails a link to set a new password.</summary>
    public async Task<Result<JsonElement>> ResetPasswordForEmailAsync(string email, string? redirectTo = null, CancellationToken ct = default) =>
        (await PostAsync("/auth/recover", new { email, redirectTo }, ct)).As<JsonElement>();

    /// <summary>Finishes a sign-in that needs a second factor.</summary>
    public async Task<Result<AuthResponse>> VerifyMfaAsync(string mfaToken, string code, CancellationToken ct = default) =>
        SignedIn(await PostAsync("/auth/mfa/verify", new { mfaToken, code }, ct));

    /// <summary>The address that starts sign-in with a provider (google, github, microsoft, or an OpenID Connect provider's id).</summary>
    public async Task<string> GetOAuthUrlAsync(string provider, string? redirectTo = null, CancellationToken ct = default) =>
        _core.BuildUrl(await _core.ProjectPathAsync("/auth/authorize", ct), [new("provider", provider), new("redirect_to", redirectTo)]);

    /// <summary>Signs out: ends the session on the server too.</summary>
    public async Task<Result<JsonElement>> SignOutAsync(CancellationToken ct = default)
    {
        Result<JsonElement> r = new() { Status = 204 };
        if (Session is not null) r = (await PostAsync("/auth/logout", new { }, ct, AuthMode.User)).As<JsonElement>();
        Set(null, AuthEvent.SignedOut);
        return r.Error?.Status == 401 ? new() { Status = r.Status } : r;
    }

    /// <summary>The signed-in user, from the server.</summary>
    public async Task<Result<AppUser>> GetUserAsync(CancellationToken ct = default)
    {
        if (await AccessTokenAsync(ct) is null) return new() { Status = 401, Error = new AnchorbaseException("no_session", "No one is signed in.", 401) };
        return (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/auth/user", ct), ct: ct)).As<AppUser>();
    }

    /// <summary>Changes the signed-in user's password or their own data.</summary>
    public async Task<Result<AppUser>> UpdateUserAsync(string? password = null, object? data = null, CancellationToken ct = default)
    {
        var r = (await _core.SendAsync(HttpMethod.Put, await _core.ProjectPathAsync("/auth/user", ct), new { password, data }, ct: ct)).As<AppUser>();
        if (r.Data is not null && Session is not null) Set(Session with { User = r.Data }, AuthEvent.UserUpdated);
        return r;
    }

    /// <summary>The access token's claims, without checking its signature.</summary>
    public static JsonElement? ReadClaims(string accessToken)
    {
        try
        {
            var part = accessToken.Split('.')[1].Replace('-', '+').Replace('_', '/');
            part += new string('=', (4 - part.Length % 4) % 4);
            using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(Convert.FromBase64String(part)));
            return doc.RootElement.Clone();
        }
        catch (Exception e) when (e is FormatException or JsonException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    /// <summary>Authenticator-app codes (TOTP).</summary>
    public sealed class MfaClient
    {
        private readonly AuthClient _auth;

        internal MfaClient(AuthClient auth) => _auth = auth;

        /// <summary>Starts adding an authenticator.</summary>
        public async Task<Result<MfaEnrollment>> EnrollAsync(CancellationToken ct = default) =>
            (await _auth.PostAsync("/auth/factors", new { }, ct, AuthMode.User)).As<MfaEnrollment>();

        /// <summary>Finishes adding it with a code from the app. The session moves up to the second factor.</summary>
        public async Task<Result<AuthResponse>> ConfirmAsync(string code, CancellationToken ct = default) =>
            _auth.SignedIn(await _auth.PostAsync("/auth/factors/verify", new { code }, ct, AuthMode.User));

        /// <summary>Removes the authenticator.</summary>
        public async Task<Result<JsonElement>> UnenrollAsync(CancellationToken ct = default) =>
            (await _auth._core.SendAsync(HttpMethod.Delete, await _auth._core.ProjectPathAsync("/auth/factors", ct), ct: ct)).As<JsonElement>();
    }
}
