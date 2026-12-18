using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Web;
using Anchorbase.Api.Accounts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Anchorbase.Tests;

public sealed class AccountTests(TestHost host) : IClassFixture<TestHost>
{
    private const string Password = "correct horse battery";

    private static string Unique(string domain = "example.test") => $"p{Guid.NewGuid():N}"[..12] + "@" + domain;

    private async Task<(HttpClient Browser, JsonNode Me)> SignupAsync(string email, string name = "Aroha Ngata", string? org = null, string? invite = null)
    {
        var browser = host.Browser();
        var res = await browser.PostAsJsonAsync("/auth/signup", new { email, password = Password, name, organization = org, invite });
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        return (browser, await res.Json());
    }

    private EmailMessage LastEmailTo(string email) =>
        host.Services.GetRequiredService<EmailSender>().Recent.First(m => m.To == email);

    private static string TokenFrom(string link) => HttpUtility.ParseQueryString(new Uri(link).Query)["token"]
        ?? HttpUtility.ParseQueryString(new Uri(link).Query)["invite"]!;

    [Fact]
    public async Task Sign_up_confirm_email_sign_out_and_back_in()
    {
        var email = Unique();
        var (browser, me) = await SignupAsync(email, org: "Kauri Traders");
        Assert.False(me["user"]!["emailVerified"]!.GetValue<bool>());
        Assert.Equal("owner", me["organizations"]![0]!["role"]!.GetValue<string>());
        Assert.Equal("Kauri Traders", me["organizations"]![0]!["name"]!.GetValue<string>());

        // The confirmation link works once.
        var token = TokenFrom(LastEmailTo(email).Link!);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/auth/verify", new { token })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/auth/verify", new { token })).StatusCode);
        Assert.True((await (await browser.GetAsync("/auth/me")).Json())["user"]!["emailVerified"]!.GetValue<bool>());

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/auth/logout", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync("/auth/me")).StatusCode);

        // Email is matched case-insensitively; a second account for it is refused.
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/auth/login", new { email = email.ToUpperInvariant(), password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/auth/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await host.Browser().PostAsJsonAsync("/auth/signup", new { email, password = Password, name = "X" })).StatusCode);
    }

    [Fact]
    public async Task Weak_passwords_and_missing_studio_header_are_refused()
    {
        var weak = await host.Browser().PostAsJsonAsync("/auth/signup", new { email = Unique(), password = "short", name = "A" });
        Assert.Equal((HttpStatusCode)422, weak.StatusCode);
        var common = await host.Browser().PostAsJsonAsync("/auth/signup", new { email = Unique(), password = "password123", name = "A" });
        Assert.Equal((HttpStatusCode)422, common.StatusCode);

        // A form on another site cannot add the header, so it cannot sign anyone in or change anything.
        var plain = host.CreateClient();
        Assert.Equal(HttpStatusCode.Forbidden, (await plain.PostAsJsonAsync("/auth/login", new { email = "a@b.test", password = "x" })).StatusCode);

        var (browser, _) = await SignupAsync(Unique());
        var crossSite = host.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });
        var cookie = await CookieOf(browser);
        var forged = new HttpRequestMessage(HttpMethod.Post, "/v1/orgs") { Content = JsonContent.Create(new { name = "Evil" }) };
        forged.Headers.Add("Cookie", $"{AccountService.CookieName}={cookie}");
        Assert.Equal(HttpStatusCode.Forbidden, (await crossSite.SendAsync(forged)).StatusCode);
    }

    private static async Task<string> CookieOf(HttpClient browser)
    {
        // Sign in again on a fresh request to read the Set-Cookie value.
        var me = await (await browser.GetAsync("/auth/me")).Json();
        var email = me["user"]!["email"]!.GetValue<string>();
        var res = await browser.PostAsJsonAsync("/auth/login", new { email, password = Password });
        var header = res.Headers.GetValues("Set-Cookie").First(c => c.StartsWith(AccountService.CookieName, StringComparison.Ordinal));
        return header.Split(';')[0].Split('=', 2)[1];
    }

    [Fact]
    public async Task Wrong_passwords_lock_the_account_and_a_reset_unlocks_it()
    {
        var email = Unique();
        var (other, _) = await SignupAsync(email);
        var browser = host.Browser();

        for (var i = 0; i < 5; i++)
        {
            var res = await browser.PostAsJsonAsync("/auth/login", new { email, password = "not the password" });
            Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await browser.PostAsJsonAsync("/auth/login", new { email, password = Password })).StatusCode);

        // Unknown addresses get the same answer, and no email.
        var unknown = Unique();
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/auth/forgot", new { email = unknown })).StatusCode);
        Assert.DoesNotContain(host.Services.GetRequiredService<EmailSender>().Recent, m => m.To == unknown);

        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/auth/forgot", new { email })).StatusCode);
        var token = TokenFrom(LastEmailTo(email).Link!);
        Assert.Equal((HttpStatusCode)422, (await browser.PostAsJsonAsync("/auth/reset", new { token, password = "tiny" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await browser.PostAsJsonAsync("/auth/reset", new { token, password = "a brand new passphrase" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await browser.PostAsJsonAsync("/auth/reset", new { token, password = "another new passphrase" })).StatusCode);

        // The reset signed out the other browser, unlocked the account, and the new password works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/auth/me")).StatusCode);
        var fresh = host.Browser();
        Assert.Equal(HttpStatusCode.Unauthorized, (await fresh.PostAsJsonAsync("/auth/login", new { email, password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await fresh.PostAsJsonAsync("/auth/login", new { email, password = "a brand new passphrase" })).StatusCode);
    }

    [Fact]
    public async Task Organisation_members_open_its_projects_and_outsiders_cannot()
    {
        var (owner, me) = await SignupAsync(Unique(), "Owner Person");
        var orgId = me["organizations"]![0]!["id"]!.GetValue<string>();

        var project = await (await owner.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Billing" })).Json();
        var pid = project["id"]!.GetValue<string>();

        // The owner works on the project with their session, no key needed.
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync($"/v1/projects/{pid}/collections", new
        {
            name = "notes", fields = new object[] { new { name = "title", type = "string" } },
        })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync($"/v1/projects/{pid}/collections/notes/records", new { data = new { title = "Hi" } })).StatusCode);
        var audit = (await (await owner.GetAsync($"/v1/projects/{pid}/audit")).Json()).AsArray();
        Assert.Contains(audit, e => e!["actorName"]!.GetValue<string>() == "Owner Person" && e["actorKind"]!.GetValue<string>() == "user");

        // Someone outside the organisation does not see it.
        var (outsider, _) = await SignupAsync(Unique(), "Outsider");
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/v1/projects/{pid}/collections")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"/v1/orgs/{orgId}/members")).StatusCode);

        // Invite a member: they sign up from the email and are in.
        var memberEmail = Unique();
        Assert.Equal(HttpStatusCode.Created, (await owner.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new { email = memberEmail, role = "member" })).StatusCode);
        var invite = TokenFrom(LastEmailTo(memberEmail).Link!);
        var (member, memberMe) = await SignupAsync(memberEmail, "New Member", invite: invite);
        Assert.Single(memberMe["organizations"]!.AsArray());
        Assert.Equal("member", memberMe["organizations"]![0]!["role"]!.GetValue<string>());
        Assert.True(memberMe["user"]!["emailVerified"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync($"/v1/projects/{pid}/collections/notes/records")).StatusCode);

        // Members cannot invite or change roles; the last owner cannot leave.
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new { email = Unique() })).StatusCode);
        var ownerId = me["user"]!["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.Conflict, (await owner.DeleteAsync($"/v1/orgs/{orgId}/members/{ownerId}")).StatusCode);

        // An existing account accepts an invitation by signing in with it.
        var (_, outsiderMe) = (outsider, await (await outsider.GetAsync("/auth/me")).Json());
        var outsiderEmail = outsiderMe["user"]!["email"]!.GetValue<string>();
        await owner.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new { email = outsiderEmail, role = "admin" });
        var invite2 = TokenFrom(LastEmailTo(outsiderEmail).Link!);
        Assert.Equal(HttpStatusCode.OK, (await outsider.PostAsJsonAsync("/auth/invite/accept", new { token = invite2 })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await outsider.GetAsync($"/v1/projects/{pid}/collections")).StatusCode);
    }

    // ---------------------------------------------------------------- Single sign-on against a fake identity provider

    private sealed class FakeDns : DomainTxtLookup
    {
        public readonly Dictionary<string, string> Records = new();

        public override Task<IReadOnlyList<string>> TxtAsync(string name, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Records.TryGetValue(name, out var v) ? [v] : []);
    }

    private sealed class FakeIdp : HttpMessageHandler
    {
        public const string Issuer = "https://idp.test";
        public const string ClientId = "anchorbase-client";
        public const string Secret = "idp-client-secret";
        private readonly RsaSecurityKey _key = new(RSA.Create(2048)) { KeyId = "k1" };
        public string? Nonce { get; set; }
        public string Email { get; set; } = "";
        public string? SeenVerifier { get; private set; }
        public string? SeenSecret { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/.well-known/openid-configuration")
                return Json(new JsonObject
                {
                    ["issuer"] = Issuer,
                    ["authorization_endpoint"] = $"{Issuer}/authorize",
                    ["token_endpoint"] = $"{Issuer}/token",
                    ["jwks_uri"] = $"{Issuer}/jwks",
                    ["id_token_signing_alg_values_supported"] = new JsonArray("RS256"),
                });
            if (path == "/jwks")
            {
                var jwk = JsonWebKeyConverter.ConvertFromRSASecurityKey(_key);
                return Json(new JsonObject
                {
                    ["keys"] = new JsonArray(new JsonObject { ["kty"] = "RSA", ["kid"] = jwk.Kid, ["use"] = "sig", ["alg"] = "RS256", ["n"] = jwk.N, ["e"] = jwk.E }),
                });
            }

            if (path == "/token")
            {
                var form = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
                SeenVerifier = form["code_verifier"];
                SeenSecret = form["client_secret"];
                var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
                {
                    Issuer = Issuer,
                    Audience = ClientId,
                    Expires = DateTime.UtcNow.AddMinutes(5),
                    Subject = new ClaimsIdentity([new Claim("sub", "u-1"), new Claim("email", Email), new Claim("name", "Alice Single"), new Claim("nonce", Nonce ?? "")]),
                    SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.RsaSha256),
                });
                return Json(new JsonObject { ["id_token"] = token, ["access_token"] = "x", ["token_type"] = "Bearer" });
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(JsonObject body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json"),
        };
    }

    [Fact]
    public async Task Sso_signs_people_in_through_their_identity_provider()
    {
        var idp = new FakeIdp();
        var dns = new FakeDns();
        using var h = new TestHost
        {
            ExtraServices = s =>
            {
                s.AddHttpClient(SsoService.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => idp);
                s.AddSingleton<DomainTxtLookup>(dns);
            },
        };

        // Bob already has an account on acme.test, made before Acme set up single sign-on.
        var bob = h.Browser();
        (await bob.PostAsJsonAsync("/auth/signup", new { email = "bob@acme.test", password = Password, name = "Bob", organization = "Bob's" })).EnsureSuccessStatusCode();

        var owner = h.Browser();
        var signup = await owner.PostAsJsonAsync("/auth/signup", new { email = "boss@acme.test", password = Password, name = "Boss", organization = "Acme" });
        var orgId = (await signup.Json())["organizations"]![0]!["id"]!.GetValue<string>();

        var saved = await owner.PutAsJsonAsync($"/v1/orgs/{orgId}/sso", new
        {
            issuer = FakeIdp.Issuer, clientId = FakeIdp.ClientId, clientSecret = FakeIdp.Secret, domains = new[] { "acme.test" }, enforced = true,
        });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var settings = await (await owner.GetAsync($"/v1/orgs/{orgId}/sso")).Json();
        Assert.True(settings["hasSecret"]!.GetValue<bool>());
        Assert.EndsWith("/auth/sso/callback", settings["redirectUri"]!.GetValue<string>());

        // Listing a domain proves nothing: until a DNS record shows Acme controls acme.test, it signs nobody in.
        Assert.Empty(settings["verifiedDomains"]!.AsArray());
        Assert.False((await (await h.Browser().GetAsync("/auth/sso/check?email=alice@acme.test")).Json())["sso"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.OK, (await h.Browser().PostAsJsonAsync("/auth/login", new { email = "bob@acme.test", password = Password })).StatusCode);
        var proof = settings["verification"]![0]!;
        Assert.Equal("_anchorbase.acme.test", proof["name"]!.GetValue<string>());
        var notYet = await (await owner.PostAsync($"/v1/orgs/{orgId}/sso/verify", null)).Json();
        Assert.False(notYet["domains"]![0]!["verified"]!.GetValue<bool>());

        // Someone else can list acme.test too (listing claims nothing), but cannot verify it without the DNS record.
        var squatter = h.Browser();
        var sq = await (await squatter.PostAsJsonAsync("/auth/signup", new { email = "mallory@evil.test", password = Password, name = "M", organization = "Evil" })).Json();
        var evilOrg = sq["organizations"]![0]!["id"]!.GetValue<string>();
        (await squatter.PutAsJsonAsync($"/v1/orgs/{evilOrg}/sso", new
        {
            issuer = FakeIdp.Issuer, clientId = FakeIdp.ClientId, clientSecret = FakeIdp.Secret, domains = new[] { "acme.test" },
        })).EnsureSuccessStatusCode();

        // Acme publishes the record and verifies; from now on acme.test is Acme's alone.
        dns.Records[proof["name"]!.GetValue<string>()] = proof["value"]!.GetValue<string>();
        var verified = await (await owner.PostAsync($"/v1/orgs/{orgId}/sso/verify", null)).Json();
        Assert.True(verified["domains"]![0]!["verified"]!.GetValue<bool>());
        var evilVerify = await (await squatter.PostAsync($"/v1/orgs/{evilOrg}/sso/verify", null)).Json();
        Assert.False(evilVerify["domains"]![0]!["verified"]!.GetValue<bool>());
        Assert.Equal("Acme", (await (await h.Browser().GetAsync("/auth/sso/check?email=alice@acme.test")).Json())["organization"]!.GetValue<string>());

        // Passwords no longer work for acme.test, and new acme.test accounts must use SSO.
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Browser().PostAsJsonAsync("/auth/login", new { email = "boss@acme.test", password = Password })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await h.Browser().PostAsJsonAsync("/auth/signup", new { email = "new@acme.test", password = Password, name = "N" })).StatusCode);
        Assert.True((await (await h.Browser().GetAsync("/auth/sso/check?email=alice@acme.test")).Json())["enforced"]!.GetValue<bool>());

        // Alice has no account yet; SSO creates it and puts her in Acme.
        var alice = h.Browser();
        var start = await alice.GetAsync("/auth/sso/start?email=alice@acme.test&next=/app%23tables");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var authorize = start.Headers.Location!;
        Assert.StartsWith($"{FakeIdp.Issuer}/authorize", authorize.ToString());
        var q = HttpUtility.ParseQueryString(authorize.Query);
        Assert.Equal("S256", q["code_challenge_method"]);
        Assert.Equal(FakeIdp.ClientId, q["client_id"]);

        idp.Nonce = q["nonce"];
        idp.Email = "alice@acme.test";
        var back = await alice.GetAsync($"/auth/sso/callback?code=abc&state={Uri.EscapeDataString(q["state"]!)}");
        Assert.Equal(HttpStatusCode.Redirect, back.StatusCode);
        Assert.Equal("/app#tables", back.Headers.Location!.ToString());
        Assert.Equal(FakeIdp.Secret, idp.SeenSecret);
        Assert.NotNull(idp.SeenVerifier);

        var me = await (await alice.GetAsync("/auth/me")).Json();
        Assert.Equal("alice@acme.test", me["user"]!["email"]!.GetValue<string>());
        Assert.Equal("Alice Single", me["user"]!["name"]!.GetValue<string>());
        Assert.Equal("member", me["organizations"]![0]!["role"]!.GetValue<string>());

        // A replayed callback, or one whose token was made for another sign-in, is refused.
        var replay = await alice.GetAsync($"/auth/sso/callback?code=abc&state={Uri.EscapeDataString(q["state"]!)}");
        Assert.StartsWith("/login?error=", replay.Headers.Location!.ToString());

        var mallory = h.Browser();
        var start2 = await mallory.GetAsync("/auth/sso/start?email=mallory@acme.test");
        var q2 = HttpUtility.ParseQueryString(start2.Headers.Location!.Query);
        idp.Nonce = "some-other-nonce";
        idp.Email = "mallory@acme.test";
        var bad = await mallory.GetAsync($"/auth/sso/callback?code=abc&state={Uri.EscapeDataString(q2["state"]!)}");
        Assert.StartsWith("/login?error=", bad.Headers.Location!.ToString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await mallory.GetAsync("/auth/me")).StatusCode);

        // An identity provider vouching for an address outside the organisation's domains is refused too.
        var eve = h.Browser();
        var start3 = await eve.GetAsync("/auth/sso/start?email=eve@acme.test");
        var q3 = HttpUtility.ParseQueryString(start3.Headers.Location!.Query);
        idp.Nonce = q3["nonce"];
        idp.Email = "eve@elsewhere.test";
        var wrongDomain = await eve.GetAsync($"/auth/sso/callback?code=abc&state={Uri.EscapeDataString(q3["state"]!)}");
        Assert.Contains("domains", HttpUtility.UrlDecode(wrongDomain.Headers.Location!.ToString()));
    }

    // ---------------------------------------------------------------- Who can do what (roles and grants for people)

    private async Task<HttpClient> JoinAsync(HttpClient owner, string orgId, string role)
    {
        var email = Unique();
        (await owner.PostAsJsonAsync($"/v1/orgs/{orgId}/invites", new { email, role })).EnsureSuccessStatusCode();
        var (browser, _) = await SignupAsync(email, $"{role} person", invite: TokenFrom(LastEmailTo(email).Link!));
        return browser;
    }

    private static async Task<string> UserIdAsync(HttpClient browser) =>
        (await (await browser.GetAsync("/auth/me")).Json())["user"]!["id"]!.GetValue<string>();

    [Fact]
    public async Task Nobody_approves_their_own_change()
    {
        var (owner, me) = await SignupAsync(Unique(), "Owner");
        var orgId = me["organizations"]![0]!["id"]!.GetValue<string>();
        var pid = (await (await owner.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Four eyes" })).Json())["id"]!.GetValue<string>();
        (await owner.PostAsJsonAsync($"/v1/projects/{pid}/collections", new { name = "notes", fields = new object[] { new { name = "title", type = "string" } } })).EnsureSuccessStatusCode();

        // A junior colleague whose changes need approval, and who may approve others' changes.
        var junior = await JoinAsync(owner, orgId, "member");
        var juniorId = await UserIdAsync(junior);
        (await owner.PutAsJsonAsync($"/v1/projects/{pid}/people/{juniorId}", new
        {
            role = "custom", canApprove = true, grants = new[] { new { collection = "notes", read = true, write = true, requireApproval = true } },
        })).EnsureSuccessStatusCode();

        var proposed = await junior.PostAsJsonAsync($"/v1/projects/{pid}/collections/notes/records", new { id = "n1", data = new { title = "Mine" }, reason = "Draft" });
        Assert.Equal(HttpStatusCode.Accepted, proposed.StatusCode);
        var proposalId = (await proposed.Json())["proposal"]!["id"]!.GetValue<string>();
        var own = await junior.PostAsJsonAsync($"/v1/projects/{pid}/proposals/{proposalId}/approve", new { });
        Assert.Equal(HttpStatusCode.Forbidden, own.StatusCode);
        Assert.Equal("own_proposal", (await own.Json())["error"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync($"/v1/projects/{pid}/proposals/{proposalId}/approve", new { })).StatusCode);
    }

    [Fact]
    public async Task Roles_and_grants_decide_what_each_person_can_do()
    {
        var (owner, me) = await SignupAsync(Unique(), "Owner");
        var orgId = me["organizations"]![0]!["id"]!.GetValue<string>();
        var pid = (await (await owner.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Roles" })).Json())["id"]!.GetValue<string>();
        foreach (var name in new[] { "notes", "secrets" })
            (await owner.PostAsJsonAsync($"/v1/projects/{pid}/collections", new { name, fields = new object[] { new { name = "title", type = "string" } } })).EnsureSuccessStatusCode();
        (await owner.PostAsJsonAsync($"/v1/projects/{pid}/collections/secrets/records", new { id = "s1", data = new { title = "Hidden" } })).EnsureSuccessStatusCode();
        string Records(string c) => $"/v1/projects/{pid}/collections/{c}/records";

        // A viewer reads everything and changes nothing.
        var viewer = await JoinAsync(owner, orgId, "viewer");
        Assert.Equal("viewer", (await (await viewer.GetAsync($"/v1/projects/{pid}")).Json())["access"]!["role"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync(Records("secrets"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync(Records("notes"), new { data = new { title = "x" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.GetAsync($"/v1/projects/{pid}/keys")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"/v1/projects/{pid}/audit")).StatusCode);

        // A member is an editor by default: writes apply at once, and they can approve.
        var member = await JoinAsync(owner, orgId, "member");
        Assert.Equal(HttpStatusCode.Created, (await member.PostAsJsonAsync(Records("notes"), new { id = "n1", data = new { title = "Direct" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync($"/v1/projects/{pid}/collections", new { name = "x", fields = new object[] { new { name = "a", type = "string" } } })).StatusCode);

        // An admin narrows the member to SQL-style custom grants: notes only, and their changes need approval.
        var memberId = await UserIdAsync(member);
        var set = await owner.PutAsJsonAsync($"/v1/projects/{pid}/people/{memberId}", new
        {
            role = "custom",
            grants = new[] { new { collection = "notes", read = true, write = true, delete = false, requireApproval = true } },
            canApprove = false,
        });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        Assert.Equal("custom", (await set.Json())["role"]!.GetValue<string>());

        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(Records("secrets"))).StatusCode);
        var proposed = await member.PostAsJsonAsync(Records("notes"), new { data = new { title = "Needs a look" } });
        Assert.Equal(HttpStatusCode.Accepted, proposed.StatusCode);
        var proposalId = (await proposed.Json())["proposal"]!["id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync($"/v1/projects/{pid}/proposals/{proposalId}/approve", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/v1/projects/{pid}/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.DeleteAsync($"{Records("notes")}/n1")).StatusCode);

        // The viewer cannot approve it; the owner can.
        Assert.Equal(HttpStatusCode.Forbidden, (await viewer.PostAsJsonAsync($"/v1/projects/{pid}/proposals/{proposalId}/approve", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await owner.PostAsJsonAsync($"/v1/projects/{pid}/proposals/{proposalId}/approve", new { })).StatusCode);

        // No access hides the project entirely.
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync($"/v1/projects/{pid}/people/{memberId}", new { role = "none" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync($"/v1/projects/{pid}")).StatusCode);
        Assert.Empty((await (await member.GetAsync($"/v1/orgs/{orgId}/projects")).Json()).AsArray());

        // Back to the organisation default.
        Assert.Equal(HttpStatusCode.OK, (await owner.PutAsJsonAsync($"/v1/projects/{pid}/people/{memberId}", new { role = "default" })).StatusCode);
        Assert.Equal("editor", (await (await member.GetAsync($"/v1/projects/{pid}")).Json())["access"]!["role"]!.GetValue<string>());

        // Organisation admins always have full control, so they cannot be narrowed per project.
        var admin = await JoinAsync(owner, orgId, "admin");
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync($"/v1/projects/{pid}/people/{await UserIdAsync(admin)}", new { role = "viewer" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PutAsJsonAsync($"/v1/projects/{pid}/people/{await UserIdAsync(viewer)}", new { role = "editor" })).StatusCode);

        // Every change of access is in the project's audit log.
        var audit = (await (await owner.GetAsync($"/v1/projects/{pid}/audit?limit=1000")).Json()).AsArray();
        Assert.Equal(3, audit.Count(e => e!["action"]!.GetValue<string>() == "access.changed"));
        var people = await (await owner.GetAsync($"/v1/projects/{pid}/people")).Json();
        Assert.Equal(4, people.AsArray().Count);
    }

    [Fact]
    public async Task Pages_are_served()
    {
        var client = host.CreateClient();
        Assert.Contains("Start your project", await client.GetStringAsync("/"));
        Assert.Contains("auth.js", await client.GetStringAsync("/login"));
        Assert.Contains("auth.js", await client.GetStringAsync("/reset"));
        Assert.Contains("/studio/main.js", await client.GetStringAsync("/app"));
        Assert.Contains("export function h(", await client.GetStringAsync("/studio/core.js"));
    }
}
