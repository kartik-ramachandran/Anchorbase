using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Accounts;
using Anchorbase.Api.Auth;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Sign-in for a project's own app users, and the row rules their tokens are held to.</summary>
public sealed class AppAuthTests(TestHost host) : IClassFixture<TestHost>
{
    private const string Password = "a long and careful passphrase";

    private static async Task<(TestHost.NewProject P, string PublicKey)> NotesAsync(TestHost h, object? extra = null)
    {
        var p = await h.CreateProjectAsync("Notes app");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "notes", fields = new object[] { new { name = "title", type = "string" }, new { name = "owner_id", type = "string" } },
        })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new { name = "news", fields = new object[] { new { name = "headline", type = "string" } } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/news/records", new { id = "n1", data = new { headline = "Open today" } })).EnsureSuccessStatusCode();
        var res = await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", extra ?? new
        {
            enabled = true, confirmEmail = false, siteUrl = "https://app.example",
            rules = new object[]
            {
                new { table = "notes", read = "own", insert = true, update = true, delete = true, ownerField = "owner_id" },
                new { table = "news", read = "all", anonRead = "all" },
            },
        });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (p, (await res.Json())["publicKey"]!.GetValue<string>());
    }

    private static HttpClient As(TestHost h, string token)
    {
        var c = h.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private static async Task<JsonNode> SignUpAsync(TestHost h, string projectId, string email)
    {
        var res = await h.CreateClient().PostAsJsonAsync($"/v1/projects/{projectId}/auth/signup", new { email, password = Password });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return await res.Json();
    }

    [Fact]
    public async Task App_users_sign_in_and_see_and_change_only_their_own_rows()
    {
        var (p, publicKey) = await NotesAsync(host);
        var api = $"/v1/projects/{p.Id}";
        var alice = await SignUpAsync(host, p.Id, "alice@example.com");
        var bob = await SignUpAsync(host, p.Id, "bob@example.com");
        var asAlice = As(host, alice["accessToken"]!.GetValue<string>());
        var asBob = As(host, bob["accessToken"]!.GetValue<string>());
        var aliceId = alice["user"]!["id"]!.GetValue<string>();

        // A token on a route with no project in it must not make the server think sign-in is off for the project.
        await asAlice.GetAsync("/v1/me");
        Assert.Equal(HttpStatusCode.OK, (await asBob.GetAsync($"{api}/collections/notes/records")).StatusCode);

        // A new row is stamped with its owner; nobody can hand a row to someone else.
        Assert.Equal(HttpStatusCode.Forbidden, (await asAlice.PostAsJsonAsync($"{api}/collections/notes/records", new { id = "x", data = new { title = "sneaky", owner_id = "someone" } })).StatusCode);
        (await asAlice.PostAsJsonAsync($"{api}/collections/notes/records", new { id = "a1", data = new { title = "Alice's" } })).EnsureSuccessStatusCode();
        (await asBob.PostAsJsonAsync($"{api}/collections/notes/records", new { id = "b1", data = new { title = "Bob's" } })).EnsureSuccessStatusCode();
        Assert.Equal(aliceId, (await (await p.Owner.GetAsync($"{api}/collections/notes/records/a1")).Json())["data"]!["owner_id"]!.GetValue<string>());

        // Each sees only their own, by list, by id, and over sync (which realtime uses).
        var mine = (await (await asAlice.GetAsync($"{api}/collections/notes/records")).Json()).AsArray();
        Assert.Equal("a1", Assert.Single(mine)!["id"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await asBob.GetAsync($"{api}/collections/notes/records/a1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await asBob.PatchAsJsonAsync($"{api}/collections/notes/records/a1", new { data = new { title = "mine now" } })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await asBob.DeleteAsync($"{api}/collections/notes/records/a1")).StatusCode);
        (await asBob.DeleteAsync($"{api}/collections/notes/records/b1")).EnsureSuccessStatusCode();
        var pulled = (await (await asAlice.GetAsync($"{api}/sync/pull?collections=notes")).Json())["changes"]!.AsArray();
        Assert.All(pulled, c => Assert.Equal("a1", c!["id"]!.GetValue<string>()));

        // Not history, not the audit log, not the rest of the API.
        Assert.Equal(HttpStatusCode.Forbidden, (await asAlice.GetAsync($"{api}/collections/notes/records/a1/history")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await asAlice.GetAsync($"{api}/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await asAlice.GetAsync($"{api}/functions")).StatusCode);

        // Before signing in, the publishable key reads what the rules open to everyone, and nothing else.
        var anonymous = As(host, publicKey);
        Assert.Single((await (await anonymous.GetAsync($"{api}/collections/news/records")).Json()).AsArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync($"{api}/collections/notes/records")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.PostAsJsonAsync($"{api}/collections/news/records", new { data = new { headline = "x" } })).StatusCode);

        // Password sign-in, and refresh tokens that turn over: a reused one ends the session.
        Assert.Equal(HttpStatusCode.BadRequest, (await host.CreateClient().PostAsJsonAsync($"{api}/auth/token", new { grantType = "password", email = "alice@example.com", password = "wrong one" })).StatusCode);
        var signedIn = await (await host.CreateClient().PostAsJsonAsync($"{api}/auth/token", new { grantType = "password", email = "Alice@Example.com", password = Password })).Json();
        var first = signedIn["refreshToken"]!.GetValue<string>();
        var second = await (await host.CreateClient().PostAsJsonAsync($"{api}/auth/token", new { grantType = "refresh_token", refreshToken = first })).Json();
        Assert.NotNull(second["accessToken"]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().PostAsJsonAsync($"{api}/auth/token", new { grantType = "refresh_token", refreshToken = first })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.CreateClient().PostAsJsonAsync($"{api}/auth/token", new { grantType = "refresh_token", refreshToken = second["refreshToken"]!.GetValue<string>() })).StatusCode);

        // An admin turns an account off: its tokens stop working at once.
        (await p.Owner.PatchAsJsonAsync($"{api}/app-users/{aliceId}", new { disabled = true })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await asAlice.GetAsync($"{api}/collections/notes/records")).StatusCode);

        // Rows written by app users are in the audit log like any others, and the chain holds.
        var audit = (await (await p.Owner.GetAsync($"{api}/audit?limit=1000")).Json()).ToJsonString();
        Assert.Contains("auth.settings_changed", audit);
        Assert.Contains("alice@example.com", audit);
        Assert.True((await (await p.Owner.GetAsync($"{api}/audit/verify")).Json())["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Emails_confirm_accounts_sign_in_by_link_and_reset_passwords()
    {
        var (p, _) = await NotesAsync(host, new
        {
            enabled = true, confirmEmail = true, siteUrl = "https://app.example", redirectUrls = new[] { "https://staging.app.example" },
            rules = new object[] { new { table = "notes", read = "own", insert = true, ownerField = "owner_id" } },
        });
        var api = $"/v1/projects/{p.Id}";
        var mail = host.Services.GetRequiredService<EmailSender>();
        var anonymous = host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        // Sign-up waits for the email to be confirmed.
        var signup = await (await anonymous.PostAsJsonAsync($"{api}/auth/signup", new { email = "carol@example.com", password = Password, redirectTo = "https://staging.app.example/welcome" })).Json();
        Assert.True(signup["confirmationSent"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.PostAsJsonAsync($"{api}/auth/token", new { grantType = "password", email = "carol@example.com", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await anonymous.PostAsJsonAsync($"{api}/auth/signup", new { email = "dan@example.com", password = Password, redirectTo = "https://evil.example" })).StatusCode);

        // The link confirms, signs in, and sends the browser back with the tokens in the fragment.
        var link = mail.Recent.First(m => m.To == "carol@example.com").Link!;
        var back = await anonymous.GetAsync(new Uri(link).PathAndQuery);
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.StartsWith("https://staging.app.example/welcome#access_token=", back.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.BadRequest, (await anonymous.GetAsync(new Uri(link).PathAndQuery)).StatusCode); // Once only.
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync($"{api}/auth/token", new { grantType = "password", email = "carol@example.com", password = Password })).StatusCode);

        // A magic link, and a password reset.
        (await anonymous.PostAsJsonAsync($"{api}/auth/otp", new { email = "carol@example.com" })).EnsureSuccessStatusCode();
        var magic = mail.Recent.First(m => m.To == "carol@example.com" && m.Subject.Contains("sign-in")).Link!;
        var token = System.Web.HttpUtility.ParseQueryString(new Uri(magic).Query)["token"];
        var session = await (await anonymous.PostAsJsonAsync($"{api}/auth/verify", new { type = "magiclink", token })).Json();
        (await anonymous.PostAsJsonAsync($"{api}/auth/recover", new { email = "carol@example.com" })).EnsureSuccessStatusCode();
        var reset = System.Web.HttpUtility.ParseQueryString(new Uri(mail.Recent.First(m => m.To == "carol@example.com" && m.Subject.Contains("Reset")).Link!).Query)["token"];
        var recovered = await (await anonymous.PostAsJsonAsync($"{api}/auth/verify", new { type = "recovery", token = reset })).Json();
        (await As(host, recovered["accessToken"]!.GetValue<string>()).PutAsJsonAsync($"{api}/auth/user", new { password = "an even longer new passphrase" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync($"{api}/auth/token", new { grantType = "password", email = "carol@example.com", password = "an even longer new passphrase" })).StatusCode);
        Assert.NotNull(session["accessToken"]);

        // Asking for a link for an unknown address answers the same and sends nothing.
        Assert.Equal(HttpStatusCode.OK, (await anonymous.PostAsJsonAsync($"{api}/auth/recover", new { email = "nobody@example.com" })).StatusCode);
        Assert.DoesNotContain(mail.Recent, m => m.To == "nobody@example.com");
    }

    [Fact]
    public async Task A_second_factor_is_asked_for_and_can_be_required_for_data()
    {
        var (p, _) = await NotesAsync(host);
        var api = $"/v1/projects/{p.Id}";
        var erin = await SignUpAsync(host, p.Id, "erin@example.com");
        var asErin = As(host, erin["accessToken"]!.GetValue<string>());

        var enroll = await (await asErin.PostAsync($"{api}/auth/factors", null)).Json();
        var secret = enroll["secret"]!.GetValue<string>();
        Assert.StartsWith("otpauth://totp/", enroll["uri"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await asErin.PostAsJsonAsync($"{api}/auth/factors/verify", new { code = "000000" })).StatusCode);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        var strong = await (await asErin.PostAsJsonAsync($"{api}/auth/factors/verify", new { code = Totp.Code(secret, now) })).Json();
        Assert.NotNull(strong["accessToken"]);

        // Signing in now takes the password, then a code.
        var challenge = await (await host.CreateClient().PostAsJsonAsync($"{api}/auth/token", new { grantType = "password", email = "erin@example.com", password = Password })).Json();
        Assert.True(challenge["mfaRequired"]!.GetValue<bool>());
        var aal2 = await (await host.CreateClient().PostAsJsonAsync($"{api}/auth/mfa/verify", new { mfaToken = challenge["mfaToken"]!.GetValue<string>(), code = Totp.Code(secret, now) })).Json();

        // With MFA required for data, a token from before the code is turned away; one after it is not.
        (await p.Owner.PutAsJsonAsync($"{api}/auth-config", new { requireMfa = true })).EnsureSuccessStatusCode();
        await Task.Delay(TimeSpan.FromSeconds(11)); // The settings are cached for ten seconds.
        Assert.Equal(HttpStatusCode.Forbidden, (await asErin.GetAsync($"{api}/collections/notes/records")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await As(host, aal2["accessToken"]!.GetValue<string>()).GetAsync($"{api}/collections/notes/records")).StatusCode);
    }

    [Fact]
    public async Task Users_sign_in_with_an_openid_connect_provider()
    {
        var idp = new FakeOidc();
        using var h = new TestHost
        {
            ExtraServices = s => s.AddHttpClient(AppAuthService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => idp),
        };
        var (p, _) = await NotesAsync(h, new
        {
            enabled = true, confirmEmail = true, siteUrl = "https://app.example",
            providers = new[] { new { id = "acme", kind = "oidc", name = "Acme ID", clientId = "client-1", clientSecret = "s3cret", authority = "https://id.acme.test" } },
            rules = new object[] { new { table = "notes", read = "own", insert = true, ownerField = "owner_id" } },
        });
        var api = $"/v1/projects/{p.Id}";
        var browser = h.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        var go = await browser.GetAsync($"{api}/auth/authorize?provider=acme&redirect_to=https://app.example/done");
        Assert.Equal(HttpStatusCode.Redirect, go.StatusCode);
        var authorize = go.Headers.Location!;
        Assert.Equal("id.acme.test", authorize.Host);
        var q = System.Web.HttpUtility.ParseQueryString(authorize.Query);
        Assert.Equal("S256", q["code_challenge_method"]);

        var back = await browser.GetAsync($"{api}/auth/callback?code=the-code&state={Uri.EscapeDataString(q["state"]!)}");
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.StartsWith("https://app.example/done#access_token=", back.Headers.Location!.ToString());
        Assert.Contains("client_secret=s3cret", idp.TokenRequest);
        Assert.Contains("code_verifier=", idp.TokenRequest);

        // The account exists, confirmed, linked to the provider; the state worked once only.
        var users = (await (await p.Owner.GetAsync($"{api}/app-users")).Json()).AsArray();
        var user = Assert.Single(users)!;
        Assert.Equal("frank@acme.test", user["email"]!.GetValue<string>());
        Assert.True(user["confirmed"]!.GetValue<bool>());
        Assert.Contains("acme", user["providers"]!.AsArray().Select(x => x!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.GetAsync($"{api}/auth/callback?code=the-code&state={Uri.EscapeDataString(q["state"]!)}")).StatusCode);
    }

    private sealed class FakeOidc : HttpMessageHandler
    {
        public string TokenRequest = "";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            string body = path switch
            {
                "/.well-known/openid-configuration" => """{"authorization_endpoint":"https://id.acme.test/authorize","token_endpoint":"https://id.acme.test/token","userinfo_endpoint":"https://id.acme.test/userinfo"}""",
                "/token" => """{"access_token":"provider-token","token_type":"Bearer"}""",
                "/userinfo" when request.Headers.Authorization?.Parameter == "provider-token" => """{"sub":"acme-42","email":"Frank@acme.test","email_verified":true,"name":"Frank"}""",
                _ => "",
            };
            if (path == "/token") TokenRequest = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(body.Length == 0 ? HttpStatusCode.NotFound : HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }
    }
}
