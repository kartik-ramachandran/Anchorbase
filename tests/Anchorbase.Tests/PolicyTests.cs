using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Tests;

/// <summary>App users held to row policies (with claims the project sets) and to storage rules.</summary>
public sealed class PolicyTests(TestHost host) : IClassFixture<TestHost>
{
    private const string Password = "a long enough passphrase";

    private HttpClient As(string token)
    {
        var c = host.CreateClient();
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    private async Task<(string Id, HttpClient Client)> UserAsync(string projectId, string email)
    {
        var res = await host.CreateClient().PostAsJsonAsync($"/v1/projects/{projectId}/auth/signup", new { email, password = Password });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        var body = await res.Json();
        return (body["user"]!["id"]!.GetValue<string>(), As(body["accessToken"]!.GetValue<string>()));
    }

    [Fact]
    public async Task Teams_see_and_change_only_their_own_rows_and_visitors_only_published_ones()
    {
        var p = await host.CreateProjectAsync("Policies");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "docs", fields = new object[] { new { name = "team", type = "string" }, new { name = "title", type = "string" }, new { name = "published", type = "boolean" } },
        })).EnsureSuccessStatusCode();
        foreach (var (id, team, published) in new[] { ("d1", "red", true), ("d2", "red", false), ("d3", "blue", false) })
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/docs/records", new { id, data = new { team, title = id, published } })).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", new
        {
            enabled = true, rules = new[] { new { table = "docs", read = "all", readWhere = "team={claims.team}" } },
        })).StatusCode);
        var config = await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", new
        {
            enabled = true, confirmEmail = false,
            rules = new[]
            {
                new
                {
                    table = "docs", read = "all", insert = true, update = true, delete = false, anonRead = "all",
                    readWhere = "team=eq.{claims.team}", checkWhere = "team=eq.{claims.team}", anonWhere = "published=eq.true",
                },
            },
        });
        Assert.True(config.IsSuccessStatusCode, await config.Content.ReadAsStringAsync());
        var publicKey = (await config.Json())["publicKey"]!.GetValue<string>();

        var (aliceId, alice) = await UserAsync(p.Id, "alice@red.test");
        var (bobId, bob) = await UserAsync(p.Id, "bob@blue.test");
        var (_, nobody) = await UserAsync(p.Id, "new@nowhere.test");
        (await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/app-users/{aliceId}/claims", new { team = "red" })).EnsureSuccessStatusCode();
        (await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/app-users/{bobId}/claims", new { team = "blue" })).EnsureSuccessStatusCode();

        async Task<List<string>> Ids(HttpClient c) =>
            (await (await c.GetAsync($"/v1/projects/{p.Id}/collections/docs/records?order=id")).Json()).AsArray().Select(r => r!["id"]!.GetValue<string>()).ToList();
        Assert.Equal(["d1", "d2"], await Ids(alice));
        Assert.Equal(["d3"], await Ids(bob));
        Assert.Empty(await Ids(nobody)); // No team claim: no rows.
        Assert.Equal(["d1"], await Ids(As(publicKey)));

        // Rows outside the policy are not there for them, to read or change; new rows must meet the check.
        Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync($"/v1/projects/{p.Id}/collections/docs/records/d3")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await alice.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/docs/records/d3", new { data = new { title = "mine now" } })).StatusCode);
        var wrongTeam = await alice.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/docs/records", new { id = "d4", data = new { team = "blue", title = "x" } });
        Assert.Equal(HttpStatusCode.Forbidden, wrongTeam.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/docs/records/d2", new { data = new { team = "blue" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await alice.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/docs/records", new { id = "d5", data = new { team = "red", title = "ok" } })).StatusCode);

        // The same holds over GraphQL and sync.
        var gql = await (await alice.PostAsJsonAsync($"/v1/projects/{p.Id}/graphql", new { query = "{ docsCollection { edges { node { id } } } }" })).Json();
        Assert.True(gql["data"]?["docsCollection"] is not null, gql.ToJsonString());
        Assert.Equal(3, gql["data"]!["docsCollection"]!["edges"]!.AsArray().Count);
        var pulled = (await (await bob.GetAsync($"/v1/projects/{p.Id}/sync/pull?collections=docs")).Json())["changes"]!.AsArray();
        Assert.All(pulled, c => Assert.Equal("d3", c!["id"]!.GetValue<string>()));
    }

    [Fact]
    public async Task App_users_keep_files_in_their_own_folder()
    {
        var p = await host.CreateProjectAsync("Storage rules");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets", new { name = "avatars" })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets", new { name = "handbook" })).EnsureSuccessStatusCode();
        (await p.Owner.PutAsync($"/v1/projects/{p.Id}/buckets/handbook/files/welcome.txt", new StringContent("hello"))).EnsureSuccessStatusCode();
        var config = await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", new
        {
            enabled = true, confirmEmail = false,
            storageRules = new object[]
            {
                new { bucket = "avatars", read = "own", write = "own" },
                new { bucket = "handbook", read = "all", write = "none", anonRead = true },
            },
        });
        Assert.True(config.IsSuccessStatusCode, await config.Content.ReadAsStringAsync());
        var publicKey = (await config.Json())["publicKey"]!.GetValue<string>();
        var (aliceId, alice) = await UserAsync(p.Id, "alice@files.test");
        var (bobId, bob) = await UserAsync(p.Id, "bob@files.test");
        var files = $"/v1/projects/{p.Id}/buckets";

        Assert.Equal(HttpStatusCode.Created, (await alice.PutAsync($"{files}/avatars/files/{aliceId}/me.png", new StringContent("alice"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PutAsync($"{files}/avatars/files/{bobId}/me.png", new StringContent("not bob"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await bob.PutAsync($"{files}/avatars/files/{bobId}/me.png", new StringContent("bob"))).StatusCode);

        var listed = (await (await alice.GetAsync($"{files}/avatars/files")).Json()).AsArray();
        Assert.Equal([$"{aliceId}/me.png"], listed.Select(f => f!["path"]!.GetValue<string>()));
        Assert.Equal(HttpStatusCode.NotFound, (await alice.GetAsync($"{files}/avatars/files/{bobId}/me.png")).StatusCode);
        Assert.Equal("alice", await alice.GetStringAsync($"{files}/avatars/files/{aliceId}/me.png"));
        Assert.Equal(HttpStatusCode.NotFound, (await alice.DeleteAsync($"{files}/avatars/files/{bobId}/me.png")).StatusCode);

        // A shared handbook: everyone reads, nobody but the project writes; buckets themselves stay the project's.
        Assert.Equal("hello", await alice.GetStringAsync($"{files}/handbook/files/welcome.txt"));
        Assert.Equal("hello", await As(publicKey).GetStringAsync($"{files}/handbook/files/welcome.txt"));
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PutAsync($"{files}/handbook/files/{aliceId}/x.txt", new StringContent("x"))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await As(publicKey).GetAsync($"{files}/avatars/files/{aliceId}/me.png")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await alice.PostAsJsonAsync(files, new { name = "mine" })).StatusCode);
    }
}
