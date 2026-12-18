using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Hardening: reasons, four eyes, stale proposals, browsers, headers, limits, outbound calls, secrets at rest, two-step sign-in.</summary>
public sealed class SecurityTests(TestHost host) : IClassFixture<TestHost>
{
    private const string Password = "correct horse battery staple";

    private static async Task<TestHost.NewProject> NotesAsync(TestHost host)
    {
        var p = await host.CreateProjectAsync("Security");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "notes",
            fields = new object[] { new { name = "title", type = "string" }, new { name = "body", type = "string" }, new { name = "status", type = "string" } },
        })).EnsureSuccessStatusCode();
        return p;
    }

    private static string Rows(TestHost.NewProject p) => $"/v1/projects/{p.Id}/collections/notes/records";

    [Fact]
    public async Task A_direct_change_keeps_its_reason_in_the_audit_log()
    {
        var p = await NotesAsync(host);
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "n1", data = new { title = "One" }, reason = "Customer asked for it" })).EnsureSuccessStatusCode();
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=100")).Json()).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "record.created" && e["detail"]?.GetValue<string>() == "Customer asked for it");
    }

    [Fact]
    public async Task A_proposal_still_applies_when_only_other_fields_changed_and_is_refused_when_its_own_did()
    {
        var p = await NotesAsync(host);
        (await p.Owner.PostAsJsonAsync(Rows(p), new { id = "n1", data = new { title = "One", body = "b", status = "open" } })).EnsureSuccessStatusCode();
        var agent = await host.CreateAgentAsync(p, new { name = "writer", kind = "agent", grants = new[] { new { collection = "notes", read = true, write = true, requireApproval = true } } });

        // The agent changes the title; meanwhile a person changes the body. The title still applies.
        var first = await (await agent.PatchAsJsonAsync($"{Rows(p)}/n1", new { data = new { title = "Two" }, reason = "Clearer" })).Json();
        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/n1", new { data = new { body = "edited" } })).EnsureSuccessStatusCode();
        var pending = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray();
        Assert.Empty(pending.Single()!["changedSince"]!.AsArray());
        var approved = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{first["proposal"]!["id"]}/approve", new { });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        var row = await (await p.Owner.GetAsync($"{Rows(p)}/n1")).Json();
        Assert.Equal("Two", row["data"]!["title"]!.GetValue<string>());
        Assert.Equal("edited", row["data"]!["body"]!.GetValue<string>());

        // The agent changes the status; a person changes the status first. That one is stale, and the studio is told why.
        var second = await (await agent.PatchAsJsonAsync($"{Rows(p)}/n1", new { data = new { status = "closed" }, reason = "Done" })).Json();
        (await p.Owner.PatchAsJsonAsync($"{Rows(p)}/n1", new { data = new { status = "on hold" } })).EnsureSuccessStatusCode();
        pending = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray();
        Assert.Equal(["status"], pending.Single()!["changedSince"]!.AsArray().Select(f => f!.GetValue<string>()));
        var refused = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{second["proposal"]!["id"]}/approve", new { })).Json();
        Assert.Equal("conflicted", refused["proposal"]!["status"]!.GetValue<string>());
        Assert.Equal("on hold", (await (await p.Owner.GetAsync($"{Rows(p)}/n1")).Json())["data"]!["status"]!.GetValue<string>());
    }

    [Fact]
    public async Task Browsers_on_allowed_websites_may_call_a_project_and_no_others()
    {
        var p = await NotesAsync(host);
        var url = Rows(p);
        HttpRequestMessage Preflight(string origin)
        {
            var req = new HttpRequestMessage(HttpMethod.Options, url);
            req.Headers.Add("Origin", origin);
            req.Headers.Add("Access-Control-Request-Method", "POST");
            req.Headers.Add("Access-Control-Request-Headers", "authorization, content-type");
            return req;
        }

        var client = host.CreateClient();
        var before = await client.SendAsync(Preflight("https://app.example.com"));
        Assert.False(before.Headers.Contains("Access-Control-Allow-Origin"));

        var saved = await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", new { allowedOrigins = new[] { "https://app.example.com/" } });
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        Assert.Equal("https://app.example.com", (await saved.Json())["allowedOrigins"]![0]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", new { allowedOrigins = new[] { "https://x.test/path" } })).StatusCode);

        var allowed = await client.SendAsync(Preflight("https://app.example.com"));
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        Assert.Equal("https://app.example.com", allowed.Headers.GetValues("Access-Control-Allow-Origin").Single());
        // Keys and tokens only: never cookies, never the studio's own header.
        Assert.False(allowed.Headers.Contains("Access-Control-Allow-Credentials"));
        Assert.DoesNotContain("x-anchorbase-studio", allowed.Headers.GetValues("Access-Control-Allow-Headers").Single());
        Assert.False((await client.SendAsync(Preflight("https://evil.example.com"))).Headers.Contains("Access-Control-Allow-Origin"));

        var get = new HttpRequestMessage(HttpMethod.Get, url);
        get.Headers.Add("Origin", "https://app.example.com");
        get.Headers.Authorization = new("Bearer", p.OwnerKey);
        var real = await client.SendAsync(get);
        Assert.Equal(HttpStatusCode.OK, real.StatusCode);
        Assert.Equal("https://app.example.com", real.Headers.GetValues("Access-Control-Allow-Origin").Single());
    }

    [Fact]
    public async Task Responses_carry_security_headers_and_pages_a_content_security_policy()
    {
        var api = await host.CreateClient().GetAsync("/health");
        Assert.Equal("nosniff", api.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", api.Headers.GetValues("X-Frame-Options").Single());
        var page = await host.CreateClient().GetAsync("/app");
        var csp = page.Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("script-src 'self';", csp);
        Assert.Contains("frame-ancestors 'none'", csp);
    }

    [Fact]
    public async Task Each_key_has_its_own_request_budget()
    {
        using var h = new TestHost();
        h.Settings["Anchorbase:RequestsPerMinutePerKey"] = "5";
        var p = await h.CreateProjectAsync("Limits");
        var other = await h.CreateProjectAsync("Other");
        var codes = new List<HttpStatusCode>();
        for (var i = 0; i < 7; i++) codes.Add((await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections")).StatusCode);
        Assert.Contains(HttpStatusCode.TooManyRequests, codes);
        var limited = await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections");
        Assert.Equal("60", limited.Headers.GetValues("Retry-After").Single());
        // Another key is not held up by the first one's burst.
        Assert.Equal(HttpStatusCode.OK, (await other.Owner.GetAsync($"/v1/projects/{other.Id}/collections")).StatusCode);
    }

    [Fact]
    public async Task Behind_a_trusted_proxy_the_client_scheme_is_believed()
    {
        using var h = new TestHost();
        h.Settings["Anchorbase:Proxy:Enabled"] = "true";
        var browser = h.Browser();
        var req = new HttpRequestMessage(HttpMethod.Post, "/auth/signup")
        {
            Content = JsonContent.Create(new { email = "proxy@example.test", password = Password, name = "P", organization = "P" }),
        };
        req.Headers.Add("X-Forwarded-Proto", "https");
        var res = await browser.SendAsync(req);
        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Contains(res.Headers.GetValues("Set-Cookie"), c => c.StartsWith("ab_session=", StringComparison.Ordinal) && c.Contains("secure", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Outbound_calls_check_the_address_they_connect_to_and_never_follow_redirects()
    {
        var handler = NetworkGuard.Handler(new AnchorOptions { AllowPrivateNetworkTargets = false });
        Assert.False(handler.AllowAutoRedirect);
        using var client = new HttpClient(handler);
        var e = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://127.0.0.1:9/"));
        Assert.Contains("private or local", e.Message);
        var e2 = await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync("http://localhost:9/"));
        Assert.Contains("private or local", e2.Message);
        Assert.True(NetworkGuard.IsPrivate(IPAddress.Parse("::ffff:10.0.0.1")));
        Assert.True(NetworkGuard.IsPrivate(IPAddress.Parse("224.0.0.1")));
        Assert.False(NetworkGuard.IsPrivate(IPAddress.Parse("8.8.8.8")));
    }

    [Fact]
    public async Task Webhook_secrets_and_remote_agent_credentials_are_encrypted_at_rest()
    {
        var p = await NotesAsync(host);
        var made = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/webhooks", new { url = "http://127.0.0.1:9/hook" })).Json();
        var shown = made["secret"]!.GetValue<string>();
        Assert.StartsWith("whsec_", shown);
        host.WithDb(p.Id, db =>
        {
            var stored = db.Webhooks.AsNoTracking().Single(w => w.ProjectId == p.Id).Secret;
            Assert.StartsWith("dp1:", stored);
            Assert.DoesNotContain(shown, stored);

            // A credential stored before encryption existed is encrypted on the next start, and still reads back.
            db.RemoteAgents.Add(new Anchorbase.Api.Domain.RemoteAgent
            {
                Id = "agt_old", ProjectId = p.Id, Name = "old", Url = "https://partner.test/a2a", AuthHeader = "Bearer partner-secret", CreatedAt = DateTime.UtcNow,
            });
            db.SaveChanges();
            var box = host.Services.GetRequiredService<Anchorbase.Api.Security.SecretBox>();
            Assert.True(box.EncryptExistingAsync(db, CancellationToken.None).GetAwaiter().GetResult() >= 1);
            var agent = db.RemoteAgents.AsNoTracking().Single(a => a.Id == "agt_old");
            Assert.StartsWith("dp1:", agent.AuthHeader);
            Assert.Equal("Bearer partner-secret", box.Unprotect(agent.AuthHeader!));
        });
    }

    [Fact]
    public async Task People_with_an_authenticator_need_its_code_to_sign_in_and_after_a_reset()
    {
        using var h = new TestHost();
        var email = $"mfa{Guid.NewGuid():N}"[..12] + "@example.test";
        var (browser, _) = await h.SignUpAsync(email);
        var setup = await (await browser.PostAsync("/auth/mfa/setup", null)).Json();
        var secret = setup["secret"]!.GetValue<string>();
        Assert.StartsWith("otpauth://totp/", setup["uri"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await browser.PostAsJsonAsync("/auth/mfa/enable", new { code = "000000" })).StatusCode);
        var on = await browser.PostAsJsonAsync("/auth/mfa/enable", new { code = Anchorbase.Api.Auth.Totp.Code(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30) });
        Assert.True((await on.Json())["mfaEnabled"]!.GetValue<bool>());

        // A password alone gets a ticket, not a session.
        var other = h.Browser();
        var first = await (await other.PostAsJsonAsync("/auth/login", new { email, password = Password })).Json();
        Assert.True(first["mfaRequired"]!.GetValue<bool>());
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/auth/me")).StatusCode);
        var ticket = first["ticket"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.PostAsJsonAsync("/auth/mfa/login", new { ticket, code = "000000" })).StatusCode);
        var done = await other.PostAsJsonAsync("/auth/mfa/login", new { ticket, code = Anchorbase.Api.Auth.Totp.Code(secret, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30) });
        Assert.Equal(HttpStatusCode.OK, done.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/auth/me")).StatusCode);

        // A reset link proves the inbox, not the authenticator.
        (await h.Browser().PostAsJsonAsync("/auth/forgot", new { email })).EnsureSuccessStatusCode();
        var outbox = Directory.GetFiles(Path.Combine(h.StorageRoot, "outbox")).Select(File.ReadAllText).Last(t => t.Contains("reset?token=", StringComparison.Ordinal));
        var token = System.Web.HttpUtility.UrlDecode(System.Text.RegularExpressions.Regex.Match(outbox, @"reset\?token=([^""\\&\s]+)").Groups[1].Value);
        var reset = await (await h.Browser().PostAsJsonAsync("/auth/reset", new { token, password = "another long passphrase 42" })).Json();
        Assert.True(reset["mfaRequired"]!.GetValue<bool>());
    }
}
