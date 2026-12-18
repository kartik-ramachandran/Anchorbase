using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Vectors;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Vector fields, the embeddings pipeline and similarity search.</summary>
public sealed class VectorTests(TestHost host) : IClassFixture<TestHost>
{
    private static readonly (string Id, string Title, string Body)[] Articles =
    [
        ("a1", "Raising a customer's credit limit", "Finance reviews the customer's payment history and trade references before it raises the credit limit for a large order."),
        ("a2", "Growing tomatoes in spring", "Plant seedlings after the last frost, water deeply and stake the vines as they grow."),
        ("a3", "Reading an aged debtors report", "An aged debtors report shows which customers owe money and for how long; finance chases the oldest invoices first."),
        ("a4", "Choosing a road bike", "Frame size, gearing and tyre width matter more than brand when you buy a road bike."),
        ("a5", "Cooking a slow roast", "Season the lamb, roast it low and slow, and rest the meat before carving."),
    ];

    private async Task<int> EmbedAllAsync()
    {
        var worker = host.Services.GetRequiredService<EmbeddingWorker>();
        var total = 0;
        for (var i = 0; i < 20; i++)
        {
            var n = await worker.RunOnceAsync(CancellationToken.None);
            total += n;
            if (n == 0 && i > 1) break;
        }

        return total;
    }

    private async Task<TestHost.NewProject> LibraryAsync()
    {
        var p = await host.CreateProjectAsync("Library");
        var made = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "articles",
            fields = new object[]
            {
                new { name = "title", type = "string", required = true },
                new { name = "body", type = "string" },
                new { name = "topic", type = "string" },
                new { name = "embedding", type = "vector", dimensions = 256, embedFrom = new[] { "title", "body" } },
            },
        });
        Assert.True(made.IsSuccessStatusCode, await made.Content.ReadAsStringAsync());
        foreach (var (id, title, body) in Articles)
        {
            var topic = id is "a1" or "a3" ? "finance" : "life";
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/articles/records", new { id, data = new { title, body, topic } })).EnsureSuccessStatusCode();
        }

        return p;
    }

    [Fact]
    public async Task Embeddings_bulk_loads_and_single_writes_at_once_keep_one_chain()
    {
        // The embedding worker submits a batch of writes together; on SQLite they once shared one context across
        // threads, and a bulk load racing them ran out of retries.
        var p = await LibraryAsync();
        var rows = $"/v1/projects/{p.Id}/collections/articles/records";
        var pushes = Enumerable.Range(0, 4).Select(b => p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/sync/push", new
        {
            changes = Enumerable.Range(0, 100).Select(i => new
            {
                collection = "articles", operation = "create", id = $"b{b}-{i}",
                data = new { title = $"Invoice note {b}-{i}", body = "Paid late after two reminders.", topic = "finance" },
            }).ToArray(),
        })).ToList();
        var singles = Enumerable.Range(0, 20).Select(i =>
            p.Owner.PostAsJsonAsync(rows, new { id = $"s{i}", data = new { title = $"Single {i}", body = "A note." } })).ToList();
        var embedding = EmbedAllAsync();

        foreach (var push in await Task.WhenAll(pushes))
        {
            Assert.True(push.IsSuccessStatusCode, await push.Content.ReadAsStringAsync());
            Assert.All((await push.Json())["results"]!.AsArray(), r => Assert.Equal("applied", r!["status"]!.GetValue<string>()));
        }

        foreach (var single in await Task.WhenAll(singles))
            Assert.True(single.IsSuccessStatusCode, await single.Content.ReadAsStringAsync());
        await embedding;
        await EmbedAllAsync();

        var verify = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json();
        Assert.True(verify["valid"]!.GetValue<bool>(), verify.ToJsonString());
        var all = (await (await p.Owner.GetAsync($"{rows}?limit=1000")).Json()).AsArray();
        Assert.Equal(425, all.Count);
        Assert.All(all, r => Assert.Equal(256, r!["data"]!["embedding"]!.AsArray().Count));
    }

    private static async Task<JsonNode> SearchAsync(HttpClient c, string projectId, object body)
    {
        var res = await c.PostAsJsonAsync($"/v1/projects/{projectId}/collections/articles/search", body);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return await res.Json();
    }

    [Fact]
    public async Task Rows_are_embedded_through_the_audit_log_and_found_by_meaning_of_their_words()
    {
        var p = await LibraryAsync();
        Assert.Equal(5, await EmbedAllAsync());

        var row = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/articles/records/a1")).Json();
        Assert.Equal(256, row["data"]!["embedding"]!.AsArray().Count);
        var history = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/articles/records/a1/history")).Json()).AsArray();
        Assert.Equal("embeddings", history[^1]!["actorName"]!.GetValue<string>()); // Written like any other change.

        var found = await SearchAsync(p.Owner, p.Id, new { text = "will finance raise my credit limit after reviewing my payment history", limit = 3 });
        Assert.Equal("a1", found["hits"]![0]!["record"]!["id"]!.GetValue<string>());
        Assert.Equal(TestHost.OnPostgres ? "pgvector-exact" : "in-memory", found["method"]!.GetValue<string>());
        Assert.True(found["hits"]![0]!["score"]!.GetValue<double>() > found["hits"]![2]!["score"]!.GetValue<double>());

        // Filters narrow first; an explicit vector works too.
        var filtered = await SearchAsync(p.Owner, p.Id, new { text = "bike tyres", filter = new Dictionary<string, string> { ["topic"] = "finance" } });
        Assert.All(filtered["hits"]!.AsArray(), h => Assert.Equal("finance", h!["record"]!["data"]!["topic"]!.GetValue<string>()));
        var vector = HashingEmbedder.Embed("road bike gearing", 256);
        var byVector = await SearchAsync(p.Owner, p.Id, new { vector, limit = 1 });
        Assert.Equal("a4", byVector["hits"]![0]!["record"]!["id"]!.GetValue<string>());

        // When the text changes, the vector follows; when nothing in the source changes, it is left alone.
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/articles/records/a2",
            new { data = new { title = "Writing off a bad debt", body = "A bad debt write-off for an unpaid invoice, after every reminder failed." } })).EnsureSuccessStatusCode();
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/collections/articles/records/a4", new { data = new { topic = "sport" } })).EnsureSuccessStatusCode();
        Assert.Equal(1, await EmbedAllAsync());
        var again = await SearchAsync(p.Owner, p.Id, new { text = "bad debt write-off", limit = 1 });
        Assert.Equal("a2", again["hits"]![0]!["record"]!["id"]!.GetValue<string>());

        if (TestHost.OnPostgres)
        {
            // An HNSW index on the vector, in silver; searches then use it.
            (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/articles/indexes", new { fields = new[] { "embedding" } })).EnsureSuccessStatusCode();
            var indexed = await SearchAsync(p.Owner, p.Id, new { text = "aged debtors report: which customers owe money", limit = 2 });
            Assert.Equal("pgvector-hnsw", indexed["method"]!.GetValue<string>());
            Assert.Equal("a3", indexed["hits"]![0]!["record"]!["id"]!.GetValue<string>());
            var sql = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/silver/sql",
                new { query = "select _id from articles order by embedding <=> (select embedding from articles where _id = 'a1') limit 2" })).Json();
            Assert.Equal("a1", sql["rows"]![0]![0]!.GetValue<string>());
        }

        // Reads follow grants; agents reach search over MCP too.
        var outsider = await host.CreateAgentAsync(p, new { name = "other", kind = "agent", grants = new[] { new { collection = "nothing", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/articles/search", new { text = "x" })).StatusCode);
        var reader = await host.CreateAgentAsync(p, new { name = "reader", kind = "agent", grants = new[] { new { collection = "articles", read = true } } });
        var mcp = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = "semantic_search", arguments = new { collection = "articles", text = "slow roast lamb", limit = 1 } } }),
        };
        mcp.Headers.Accept.ParseAdd("application/json");
        mcp.Headers.Accept.ParseAdd("text/event-stream");
        var body = await (await reader.SendAsync(mcp)).Content.ReadAsStringAsync();
        var json = body.TrimStart().StartsWith('{') ? body : body.Split('\n').First(l => l.StartsWith("data:", StringComparison.Ordinal))["data:".Length..];
        var text = JsonNode.Parse(json)!["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Assert.Equal("a5", JsonNode.Parse(text)!["hits"]![0]!["record"]!["id"]!.GetValue<string>());

        var status = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/embeddings")).Json();
        Assert.Equal("hashing", status["provider"]!.GetValue<string>());
        Assert.False(status["fields"]![0]!["backfilling"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Vector_fields_are_checked_and_a_new_embedded_field_fills_existing_rows()
    {
        var p = await LibraryAsync();
        await EmbedAllAsync();
        var rows = $"/v1/projects/{p.Id}/collections/articles/records";
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PatchAsJsonAsync($"{rows}/a1", new { data = new { embedding = new[] { 1, 2, 3 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections",
            new { name = "bad", fields = new object[] { new { name = "v", type = "vector" } } })).StatusCode);

        // A second vector field, added later, embedded from the title only: the existing rows are filled in.
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/articles/fields",
            new { name = "title_vector", type = "vector", dimensions = 256, embedFrom = new[] { "title" } })).EnsureSuccessStatusCode();
        Assert.Equal(5, await EmbedAllAsync());
        var hit = await SearchAsync(p.Owner, p.Id, new { text = "growing tomatoes", field = "title_vector", limit = 1 });
        Assert.Equal("a2", hit["hits"]![0]!["record"]!["id"]!.GetValue<string>());
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());
    }
}
