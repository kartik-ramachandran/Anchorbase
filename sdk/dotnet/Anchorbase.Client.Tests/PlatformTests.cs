using System.Text;
using System.Text.Json;
using Xunit;

namespace Anchorbase.Client.Tests;

public sealed class ApprovalAndAuthTests(ProjectFixture fx) : IClassFixture<ProjectFixture>
{
    private const string Password = "Correct-Horse-Battery-9";

    private async Task<string> PublishableKeyAsync()
    {
        var r = await fx.Owner.RequestAsync<JsonElement>(HttpMethod.Put, "/auth-config", new
        {
            enabled = true, confirmEmail = false,
            rules = new[] { new { table = "customers", read = "own", insert = true, update = true, ownerField = "owner", anonRead = "none" } },
        });
        return r.EnsureSuccess().GetProperty("publicKey").GetString()!;
    }

    private async Task<AnchorbaseClient> AppAsync() => new($"{ProjectFixture.Url}/v1/projects/{fx.ProjectId}", await PublishableKeyAsync());

    [Fact]
    public async Task Agent_writes_wait_for_approval()
    {
        var made = (await fx.Owner.Keys.CreateAsync("agent", "agent", [new Grant("customers", Read: true, Write: true, RequireApproval: true)])).EnsureSuccess()!;
        using var agent = new AnchorbaseClient(ProjectFixture.Url, made.Secret);
        var held = await agent.From("customers").InsertAsync(new Customer { Name = "Held Ltd", Credit = 10 }, reason: "From the web form");
        Assert.Equal(202, held.Status);
        Assert.True(held.IsPendingApproval);
        Assert.Null(held.Data);
        Assert.Equal("pending", held.Proposal!.Status);
        Assert.Equal("From the web form", held.Proposal.Reason);

        Assert.Contains((await fx.Owner.Proposals.ListAsync("pending")).Data!, p => p.Id == held.Proposal.Id);
        var approved = (await fx.Owner.Proposals.ApproveAsync(held.Proposal.Id, "Checked")).EnsureSuccess()!;
        Assert.Equal("Held Ltd", approved.Record!.Data.GetProperty("name").GetString());

        var second = await agent.From("customers").UpdateAsync<Customer>(approved.Record.Id, new { credit = 999999 }, reason: "Raise");
        Assert.Equal(202, second.Status);
        Assert.Equal(403, (await agent.Proposals.ApproveAsync(second.Proposal!.Id)).Status);
        Assert.Equal("rejected", (await fx.Owner.Proposals.RejectAsync(second.Proposal.Id, "Too high")).Data!.Status);
        Assert.Equal(10m, (await fx.Owner.From("customers").FindAsync<Customer>(approved.Record.Id)).Data!.Data!.Credit);
    }

    [Fact]
    public async Task Sign_up_sign_in_refresh_and_sign_out()
    {
        using var app = await AppAsync();
        var email = $"ada-{Guid.NewGuid():N}"[..12] + "@example.com";
        var events = new List<AuthEvent>();
        app.Auth.StateChanged += (e, _) => events.Add(e);

        var up = await app.Auth.SignUpAsync(email, Password, new { plan = "free" });
        Assert.Null(up.Error);
        Assert.Equal(email, up.Data!.User!.Email);
        Assert.NotNull(up.Data.Session);

        var wrong = await app.Auth.SignInWithPasswordAsync(email, "nope-nope-nope");
        Assert.Equal("invalid_credentials", wrong.Error!.Code);

        var signedIn = (await app.Auth.SignInWithPasswordAsync(email, Password)).EnsureSuccess()!;
        Assert.Equal("free", (await app.Auth.GetUserAsync()).Data!.Metadata!.Value.GetProperty("plan").GetString());
        Assert.Equal("pro", (await app.Auth.UpdateUserAsync(data: new { plan = "pro" })).Data!.Metadata!.Value.GetProperty("plan").GetString());

        // Row rules: the user sees only their own rows.
        await fx.Owner.From("customers").InsertAsync(new Customer { Name = "Someone else's", OwnerId = "usr_other" });
        (await app.From("customers").InsertAsync(new Customer { Name = "My own row", OwnerId = signedIn.User!.Id })).EnsureSuccess();
        Assert.Equal(["My own row"], (await app.From("customers").GetAsync<Customer>()).Data!.Select(r => r.Data!.Name));

        // Refresh turns the refresh token over; the old one then ends the session.
        var old = app.Auth.Session!.RefreshToken;
        var refreshed = (await app.Auth.RefreshSessionAsync()).EnsureSuccess()!;
        Assert.NotEqual(old, refreshed.RefreshToken);
        Assert.Equal(401, (await app.Auth.RefreshSessionAsync(old)).Status);
        Assert.Equal(401, (await app.Auth.RefreshSessionAsync(refreshed.RefreshToken)).Status);

        // An access token about to end is refreshed before the next request.
        await app.Auth.SignInWithPasswordAsync(email, Password);
        app.Auth.SetSession(app.Auth.Session! with { ExpiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        var before = app.Auth.Session!.RefreshToken;
        Assert.Null((await app.Auth.GetUserAsync()).Error);
        Assert.NotEqual(before, app.Auth.Session!.RefreshToken);

        await app.Auth.SignOutAsync();
        Assert.Null(app.Auth.Session);
        Assert.Contains(AuthEvent.SignedIn, events);
        Assert.Contains(AuthEvent.TokenRefreshed, events);
        Assert.Contains(AuthEvent.SignedOut, events);
    }

    [Fact]
    public async Task Magic_link_and_second_factor()
    {
        using var app = await AppAsync();
        var email = $"link-{Guid.NewGuid():N}"[..13] + "@example.com";
        Assert.True((await app.Auth.SignInWithOtpAsync(email)).Data.GetProperty("sent").GetBoolean());
        var token = await ProjectFixture.LinkTokenAsync(email, "magiclink");
        Assert.NotNull(token); // The test server keeps emails in its development outbox.
        var linked = await app.Auth.VerifyOtpAsync("magiclink", token!);
        Assert.Null(linked.Error);
        Assert.Equal(email, linked.Data!.User!.Email);

        var enrolled = (await app.Auth.Mfa.EnrollAsync()).EnsureSuccess()!;
        (await app.Auth.Mfa.ConfirmAsync(ProjectFixture.Totp(enrolled.Secret))).EnsureSuccess();
        var url = await app.Auth.GetOAuthUrlAsync("github", "https://app.example.com/done");
        Assert.Contains("/auth/authorize?provider=github&redirect_to=", url);
    }
}

public sealed class PlatformTests(ProjectFixture fx) : IClassFixture<ProjectFixture>
{
    private AnchorbaseClient Client => fx.Owner;

    [Fact]
    public async Task Storage()
    {
        Assert.Null((await Client.Storage.CreateBucketAsync("docs", maxBytes: 1024 * 1024)).Error);
        Assert.Contains((await Client.Storage.ListBucketsAsync()).Data!, b => b.Name == "docs");
        var docs = Client.Storage.From("docs");
        var up = await docs.UploadAsync("invoices/2026 march.txt", Encoding.UTF8.GetBytes("hello, files"), "text/plain");
        Assert.Equal(201, up.Status);
        Assert.Equal(12, up.Data!.Size);
        Assert.Equal(2, (await docs.UploadAsync("invoices/2026 march.txt", Encoding.UTF8.GetBytes("hello again"), "text/plain")).Data!.Version);
        Assert.Equal(["invoices/2026 march.txt"], (await docs.ListAsync("invoices/")).Data!.Select(f => f.Path));
        Assert.Equal("hello again", Encoding.UTF8.GetString((await docs.DownloadAsync("invoices/2026 march.txt")).Data!));
        var signed = (await docs.CreateSignedUrlAsync("invoices/2026 march.txt", 60)).EnsureSuccess()!;
        using var http = new HttpClient();
        Assert.Equal("hello again", await http.GetStringAsync(signed.Url));
        Assert.Null((await docs.RemoveAsync("invoices/2026 march.txt")).Error);
        Assert.Equal(404, (await docs.DownloadAsync("invoices/2026 march.txt")).Status);

        await Client.Storage.CreateBucketAsync("site", isPublic: true);
        await Client.Storage.From("site").UploadAsync("logo.svg", Encoding.UTF8.GetBytes("<svg/>"), "image/svg+xml");
        Assert.Equal("<svg/>", await http.GetStringAsync(await Client.Storage.From("site").GetPublicUrlAsync("logo.svg")));
    }

    private sealed record Echo(string Method, string Path, string? Q, JsonElement? Body);

    [Fact]
    public async Task Functions_and_jobs()
    {
        (await Client.RequestAsync<JsonElement>(HttpMethod.Post, "/functions", new
        {
            name = "echo",
            code = "export default async (req) => ({ method: req.method, path: req.path, q: req.query.q, body: req.method === 'GET' ? null : await req.json() });",
        })).EnsureSuccess();
        var post = await Client.Functions.InvokeAsync<Echo>("echo", new { name = "Ada" });
        Assert.Null(post.Error);
        Assert.Equal("Ada", post.Data!.Body!.Value.GetProperty("name").GetString());
        var get = await Client.Functions.InvokeAsync<Echo>("echo", method: HttpMethod.Get, path: "orders/42", query: new Dictionary<string, string> { ["q"] = "x" });
        Assert.Equal("GET", get.Data!.Method);
        Assert.EndsWith("orders/42", get.Data.Path);
        Assert.Equal("x", get.Data.Q);

        await Client.RequestAsync<JsonElement>(HttpMethod.Post, "/functions", new { name = "boom", code = "export default async () => { throw new Error('no'); };" });
        var boom = await Client.Functions.InvokeAsync<JsonElement>("boom");
        Assert.True(boom.Status >= 500);
        Assert.Equal("function_error", boom.Error!.Code);

        var q = (await Client.Jobs.EnqueueAsync("echo", new { n = 7 }, key: "echo-7", maxAttempts: 2)).EnsureSuccess()!;
        Assert.Equal("queued", q.Status);
        Assert.Equal("succeeded", (await Client.Jobs.WaitAsync(q.Job!.Id, TimeSpan.FromSeconds(15))).Data!.Status);
        Assert.Contains((await Client.Jobs.ListAsync("echo")).Data!, j => j.Id == q.Job.Id);
        var later = (await Client.Jobs.EnqueueAsync("echo", new { n = 8 }, delaySeconds: 3600)).Data!.Job!.Id;
        await Client.Jobs.CancelAsync(later);
        Assert.Equal("cancelled", (await Client.Jobs.GetAsync(later)).Data!.Status);
    }

    [Fact]
    public async Task Streams()
    {
        (await Client.Streams.CreateTopicAsync("orders.events", partitions: 2)).EnsureSuccess();
        var one = await Client.Streams.PublishAsync("orders.events", new { status = "paid" }, key: "order-1");
        Assert.Equal(201, one.Status);
        Assert.Equal("published", one.Data!.Status);
        await Client.Streams.PublishBatchAsync("orders.events", [new PublishItem(new { status = "shipped" }, "order-1"), new PublishItem("text", "order-2")]);
        var read = (await Client.Streams.ReadAsync("orders.events", from: "earliest", limit: 10)).EnsureSuccess()!;
        Assert.Equal(3, read.Messages.Count);
        Assert.Equal(["paid", "shipped"], read.Messages.Where(m => m.Key == "order-1").Select(m => m.Value!.Value.GetProperty("status").GetString()));
        await Client.Streams.PublishAsync("orders.events", new { status = "delivered" }, key: "order-1");
        var more = (await Client.Streams.ReadAsync("orders.events", offsets: read.Next)).Data!;
        Assert.Equal(["delivered"], more.Messages.Select(m => m.Value!.Value.GetProperty("status").GetString()));

        await Client.Streams.CreateTopicAsync("work", partitions: 1);
        await Client.Streams.PublishBatchAsync("work", [new PublishItem(1), new PublishItem(2), new PublishItem(3)]);
        var worker = Client.Streams.Group("workers");
        var first = (await worker.PollAsync(["work"], max: 2, commit: "manual")).EnsureSuccess()!;
        Assert.NotNull(worker.Member);
        Assert.Equal([1, 2], first.Messages.Select(m => m.Value!.Value.GetInt32()));
        (await worker.CommitMessagesAsync(first.Messages)).EnsureSuccess();
        Assert.Equal([3], (await worker.PollAsync(["work"], max: 10, commit: "manual")).Data!.Messages.Select(m => m.Value!.Value.GetInt32()));
        (await worker.LeaveAsync("manual")).EnsureSuccess();
        var resumed = (await Client.Streams.Group("workers", "worker-2").PollAsync(["work"], max: 10)).Data!;
        Assert.Equal([3], resumed.Messages.Select(m => m.Value!.Value.GetInt32()));
    }

    [Fact]
    public async Task GraphQL()
    {
        await Client.From("customers").InsertAsync(new Customer { Name = "Graph Ltd", Credit = 3 });
        var r = await Client.GraphQLAsync("query($n: String) { customersCollection(filter: { name: { eq: $n } }) { edges { node { name credit } } } }", new { n = "Graph Ltd" });
        Assert.Null(r.Error);
        Assert.Equal("Graph Ltd", r.Data.GetProperty("customersCollection").GetProperty("edges")[0].GetProperty("node").GetProperty("name").GetString());
        Assert.Equal("graphql", (await Client.GraphQLAsync("{ nothingHere }")).Error!.Code);
    }

    [Fact]
    public async Task Realtime()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var events = new List<RealtimeEvent>();
        var ready = new TaskCompletionSource();
        var listening = Task.Run(async () =>
        {
            await foreach (var e in Client.Realtime.ListenAsync(["customers"], ["room-1"], new { name = "tester" }, ct: cts.Token))
            {
                lock (events) events.Add(e);
                if (e.Event == "ready") ready.TrySetResult();
                lock (events)
                {
                    if (events.Any(x => x.Event == "change") && events.Any(x => x.Event == "broadcast")) return;
                }
            }
        });
        await ready.Task.WaitAsync(cts.Token);
        (await Client.From("customers").InsertAsync(new Customer { Name = "Live Ltd" })).EnsureSuccess();
        (await Client.Realtime.BroadcastAsync("room-1", "cursor", new { x = 1 })).EnsureSuccess();
        await listening.WaitAsync(cts.Token);
        Assert.Contains(events, e => e.Event == "presence");
        Assert.Equal("Live Ltd", events.First(e => e.Event == "change").Data.GetProperty("data").GetProperty("name").GetString());
        Assert.Equal(1, events.First(e => e.Event == "broadcast").Data.GetProperty("payload").GetProperty("x").GetInt32());
    }
}
