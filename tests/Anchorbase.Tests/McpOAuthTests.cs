using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Services;

namespace Anchorbase.Tests;

/// <summary>An MCP client signs in with OAuth (discovery, registration, PKCE, consent, tokens, refresh, revocation).</summary>
public sealed class McpOAuthTests
{
    private const string Redirect = "https://client.example/callback";

    private static async Task<JsonNode> McpAsync(HttpClient client, string? token)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/mcp") { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list", @params = new { } }) };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token is not null) request.Headers.Authorization = new("Bearer", token);
        var res = await client.SendAsync(request);
        var body = await res.Content.ReadAsStringAsync();
        return new JsonObject { ["status"] = (int)res.StatusCode, ["challenge"] = res.Headers.WwwAuthenticate.ToString(), ["body"] = body };
    }

    private static Task<HttpResponseMessage> TokenAsync(HttpClient client, params (string, string)[] form) =>
        client.PostAsync("/oauth/token", new FormUrlEncodedContent(form.Select(f => new KeyValuePair<string, string>(f.Item1, f.Item2))));

    [Fact]
    public async Task A_client_signs_in_works_as_an_agent_and_is_cut_off_when_revoked()
    {
        using var host = new TestHost();
        var anon = host.CreateClient();

        // Discovery: the 401 says where to look, and both metadata documents are there.
        var first = await McpAsync(anon, null);
        Assert.Equal(401, first["status"]!.GetValue<int>());
        Assert.Contains("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource/mcp\"", first["challenge"]!.GetValue<string>());
        var resource = await (await anon.GetAsync("/.well-known/oauth-protected-resource/mcp")).Json();
        Assert.Equal("http://localhost/mcp", resource["resource"]!.GetValue<string>());
        var server = await (await anon.GetAsync("/.well-known/oauth-authorization-server")).Json();
        Assert.Equal("S256", server["code_challenge_methods_supported"]![0]!.GetValue<string>());

        // Registration: scripts are not a place to send a code to.
        Assert.Equal(HttpStatusCode.BadRequest, (await anon.PostAsJsonAsync("/oauth/register", new { client_name = "x", redirect_uris = new[] { "javascript:alert(1)" } })).StatusCode);
        var registered = await (await anon.PostAsJsonAsync("/oauth/register", new { client_name = "Test agent", redirect_uris = new[] { Redirect } })).Json();
        var clientId = registered["client_id"]!.GetValue<string>();

        // A person signs in, has a project, and approves.
        var (cookie, orgId) = await TwoRegions.SignUpAsync(host, $"m{Guid.NewGuid():N}"[..12] + "@tasman.test");
        var browser = TwoRegions.Browser(host, cookie);
        var project = await (await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Ledger" })).Json();
        var projectId = project["id"]!.GetValue<string>();
        var verifier = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var challenge = AnchorKeys.Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        var query = $"response_type=code&client_id={clientId}&redirect_uri={Uri.EscapeDataString(Redirect)}&code_challenge={challenge}&code_challenge_method=S256&state=xyz&resource={Uri.EscapeDataString("http://localhost/mcp")}";

        var signedOut = await TwoRegions.Browser(host, null).GetAsync($"/oauth/authorize?{query}");
        Assert.Equal(HttpStatusCode.Redirect, signedOut.StatusCode);
        Assert.StartsWith("/login?next=", signedOut.Headers.Location!.ToString());
        Assert.Contains("oauth.js", await browser.GetStringAsync($"/oauth/authorize?{query}"));
        Assert.Contains("not one this application registered", await browser.GetStringAsync($"/oauth/authorize?{query.Replace("client.example", "evil.example")}"));
        var info = await (await browser.GetAsync($"/oauth/request?{query}")).Json();
        Assert.Equal("Test agent", info["client"]!["name"]!.GetValue<string>());
        Assert.Contains(info["projects"]!.AsArray(), p => p!["id"]!.GetValue<string>() == projectId);

        var approveRes = await browser.PostAsJsonAsync("/oauth/approve", new { query, projectId, access = "propose", name = "Test agent" });
        Assert.True(approveRes.IsSuccessStatusCode, $"{(int)approveRes.StatusCode} {await approveRes.Content.ReadAsStringAsync()}");
        var approved = await approveRes.Json();
        var back = new Uri(approved["redirect"]!.GetValue<string>());
        var returned = System.Web.HttpUtility.ParseQueryString(back.Query);
        Assert.Equal("xyz", returned["state"]);
        var code = returned["code"]!;

        // Tokens: the verifier must match, and a code works once.
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenAsync(anon, ("grant_type", "authorization_code"), ("code", code), ("client_id", clientId), ("redirect_uri", Redirect), ("code_verifier", "wrong"))).StatusCode);
        var tokens = await (await TokenAsync(anon, ("grant_type", "authorization_code"), ("code", code), ("client_id", clientId), ("redirect_uri", Redirect), ("code_verifier", verifier))).Json();
        Assert.True(tokens["access_token"] is not null, tokens.ToJsonString());
        var access = tokens["access_token"]!.GetValue<string>();
        Assert.Equal(3600, tokens["expires_in"]!.GetValue<int>());
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenAsync(anon, ("grant_type", "authorization_code"), ("code", code), ("client_id", clientId), ("redirect_uri", Redirect), ("code_verifier", verifier))).StatusCode);

        // It works as an agent key, listed under Access, whose writes wait for approval.
        var tools = await McpAsync(anon, access);
        Assert.Equal(200, tools["status"]!.GetValue<int>());
        Assert.Contains("submit_change", tools["body"]!.GetValue<string>());
        var keys = (await (await browser.GetAsync($"/v1/projects/{projectId}/keys")).Json()).AsArray();
        var key = keys.Single(k => k!["name"]!.GetValue<string>() == "Test agent")!;
        Assert.Equal("agent", key["kind"]!.GetValue<string>());

        // Refresh rotates: the old refresh token stops working.
        var refreshed = await (await TokenAsync(anon, ("grant_type", "refresh_token"), ("refresh_token", tokens["refresh_token"]!.GetValue<string>()), ("client_id", clientId))).Json();
        Assert.NotNull(refreshed["access_token"]);
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenAsync(anon, ("grant_type", "refresh_token"), ("refresh_token", tokens["refresh_token"]!.GetValue<string>()), ("client_id", clientId))).StatusCode);

        // Revoked in the studio: tokens stop at once, and refreshing fails.
        (await browser.DeleteAsync($"/v1/projects/{projectId}/keys/{key["id"]}")).EnsureSuccessStatusCode();
        var cut = await McpAsync(anon, refreshed["access_token"]!.GetValue<string>());
        Assert.Equal(401, cut["status"]!.GetValue<int>());
        Assert.Contains("invalid_token", cut["challenge"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.BadRequest, (await TokenAsync(anon, ("grant_type", "refresh_token"), ("refresh_token", refreshed["refresh_token"]!.GetValue<string>()), ("client_id", clientId))).StatusCode);
    }
}
