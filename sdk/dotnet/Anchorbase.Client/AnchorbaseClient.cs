using System.Text.Json;

namespace Anchorbase.Client;

/// <summary>How to connect.</summary>
public sealed class AnchorbaseClientOptions
{
    /// <summary>The project's id. Not needed when the URL ends in <c>/v1/projects/&lt;id&gt;</c>, or with a project key (it is looked up once).</summary>
    public string? ProjectId { get; init; }

    /// <summary>Your own HttpClient, for example from IHttpClientFactory. The client does not dispose it.</summary>
    public HttpClient? HttpClient { get; init; }

    /// <summary>Refresh a signed-in user's access token shortly before it ends (default: true).</summary>
    public bool AutoRefreshToken { get; init; } = true;
}

/// <summary>
/// A client for one Anchorbase project.
/// <code>
/// using var client = new AnchorbaseClient("http://localhost:5310", "ab_…");
/// var customers = await client.From("customers").Eq("status", "active").GetAsync&lt;Customer&gt;();
/// </code>
/// Calls never throw for HTTP errors: check <see cref="Result{T}.Error"/>, or call <see cref="Result{T}.EnsureSuccess"/>.
/// </summary>
public sealed class AnchorbaseClient : IDisposable
{
    private readonly Core _core;

    /// <summary>
    /// Connects with a project key (<c>ab_…</c>; the project is found from it) or a publishable key (<c>pk_…</c>; give the
    /// project in the URL or the options).
    /// </summary>
    public AnchorbaseClient(string url, string key, AnchorbaseClientOptions? options = null)
    {
        options ??= new();
        _core = new Core(url, key, options.ProjectId, options.HttpClient);
        Auth = new AuthClient(_core, options.AutoRefreshToken);
        Storage = new StorageClient(_core);
        Functions = new FunctionsClient(_core);
        Jobs = new JobsClient(_core);
        Streams = new StreamsClient(_core);
        Realtime = new RealtimeClient(_core);
        Proposals = new ProposalsClient(_core);
        Collections = new CollectionsClient(_core);
        Keys = new KeysClient(_core);
        ChangeSets = new ChangeSetsClient(_core);
        Audit = new AuditClient(_core);
    }

    /// <summary>Sign-in for your app's users.</summary>
    public AuthClient Auth { get; }

    /// <summary>Buckets and files.</summary>
    public StorageClient Storage { get; }

    /// <summary>Edge functions.</summary>
    public FunctionsClient Functions { get; }

    /// <summary>Background jobs.</summary>
    public JobsClient Jobs { get; }

    /// <summary>Kafka-style topics.</summary>
    public StreamsClient Streams { get; }

    /// <summary>Row changes, broadcast and presence.</summary>
    public RealtimeClient Realtime { get; }

    /// <summary>Changes held for approval.</summary>
    public ProposalsClient Proposals { get; }

    /// <summary>Tables.</summary>
    public CollectionsClient Collections { get; }

    /// <summary>Project keys.</summary>
    public KeysClient Keys { get; }

    /// <summary>Changes approved or rejected together.</summary>
    public ChangeSetsClient ChangeSets { get; }

    /// <summary>The audit log, undo, and what agents read.</summary>
    public AuditClient Audit { get; }

    /// <summary>The key this client sends.</summary>
    public string Key => _core.Key;

    /// <summary>Reads and writes one table.</summary>
    public TableQuery From(string table) => new(_core, table);

    /// <summary>The project id (looked up from the key the first time if it was not given).</summary>
    public Task<string> GetProjectIdAsync(CancellationToken ct = default) => _core.ProjectAsync(ct);

    /// <summary>Runs a GraphQL query or mutation. Data is the query's <c>data</c>; GraphQL errors come back in Error.</summary>
    public async Task<Result<JsonElement>> GraphQLAsync(string query, object? variables = null, string? operationName = null, CancellationToken ct = default)
    {
        var r = await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/graphql", ct), new { query, variables, operationName }, ct: ct);
        if (r.Error is not null) return new() { Status = r.Status, Error = r.Error };
        var body = r.Json!.Value;
        AnchorbaseException? error = null;
        if (body.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0)
            error = new AnchorbaseException("graphql", string.Join(" ", errors.EnumerateArray().Select(e => e.TryGetProperty("message", out var m) ? m.GetString() : e.ToString())), r.Status, body: body);
        return new() { Status = r.Status, Error = error, Data = body.TryGetProperty("data", out var d) ? d : default };
    }

    /// <summary>Any other call under <c>/v1/projects/{project}</c>: <c>RequestAsync&lt;JsonElement&gt;(HttpMethod.Get, "/audit/verify")</c>.</summary>
    public async Task<Result<T>> RequestAsync<T>(HttpMethod method, string path, object? body = null, CancellationToken ct = default) =>
        (await _core.SendAsync(method, await _core.ProjectPathAsync(path, ct), body, ct: ct)).As<T>();

    /// <summary>Makes a project with the platform admin key. The owner key's secret is shown only here.</summary>
    public static async Task<Result<CreatedProject>> CreateProjectAsync(string url, string adminKey, string name, HttpClient? http = null, CancellationToken ct = default)
    {
        var core = new Core(url, adminKey, "-", http);
        try
        {
            return (await core.SendAsync(HttpMethod.Post, "/v1/projects", new { name }, ct: ct)).As<CreatedProject>();
        }
        finally
        {
            core.Dispose();
        }
    }

    /// <summary>Releases the HttpClient, if the client made it.</summary>
    public void Dispose() => _core.Dispose();
}
