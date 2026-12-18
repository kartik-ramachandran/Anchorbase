using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Anchorbase.Client;

/// <summary>What went wrong. <see cref="Code"/> is the server's error code, such as <c>conflict</c>, <c>invalid</c>, <c>forbidden</c> or <c>not_found</c>.</summary>
public sealed class AnchorbaseException : Exception
{
    /// <summary>Makes an error.</summary>
    public AnchorbaseException(string code, string message, int status, IReadOnlyList<string>? errors = null, JsonElement? current = null, JsonElement? body = null)
        : base(message)
    {
        Code = code;
        Status = status;
        Errors = errors;
        Current = current;
        Body = body;
    }

    /// <summary>The server's error code. <c>network_error</c> when the request did not reach the server.</summary>
    public string Code { get; }

    /// <summary>The HTTP status, or 0 when the request did not reach the server.</summary>
    public int Status { get; }

    /// <summary>For a 422: each problem with the values sent.</summary>
    public IReadOnlyList<string>? Errors { get; }

    /// <summary>For a 409: the row as it is now.</summary>
    public JsonElement? Current { get; }

    /// <summary>The whole error body, as sent.</summary>
    public JsonElement? Body { get; }

    /// <summary>For a 409: the row as it is now, read as <typeparamref name="T"/>.</summary>
    public Row<T>? CurrentAs<T>() => Current is { ValueKind: JsonValueKind.Object } c ? c.Deserialize<Row<T>>(Core.Json) : null;
}

/// <summary>Every call answers with this. It does not throw for HTTP errors: check <see cref="Error"/>, or call <see cref="EnsureSuccess"/>.</summary>
public class Result<T>
{
    /// <summary>What the server sent back, read as <typeparamref name="T"/>.</summary>
    public T? Data { get; init; }

    /// <summary>What went wrong, or null.</summary>
    public AnchorbaseException? Error { get; init; }

    /// <summary>The HTTP status. 202 means the change waits for approval; 0 means the request did not reach the server.</summary>
    public int Status { get; init; }

    /// <summary>With a counted select: how many rows match, before limit and offset.</summary>
    public long? Count { get; init; }

    /// <summary>The first change held for approval, if any.</summary>
    public Proposal? Proposal => Proposals.Count > 0 ? Proposals[0] : null;

    /// <summary>Every change held for approval.</summary>
    public IReadOnlyList<Proposal> Proposals { get; init; } = [];

    /// <summary>With a dry run: what each write would do (<c>wouldBe</c>, <c>after</c>, <c>current</c>). Nothing was saved.</summary>
    public IReadOnlyList<JsonElement> Previews { get; init; } = [];

    /// <summary>True when there is no error.</summary>
    public bool IsSuccess => Error is null;

    /// <summary>True when the change waits for a person to approve it.</summary>
    public bool IsPendingApproval => Status == 202;

    /// <summary>Throws the error, if there is one. Returns the data otherwise.</summary>
    public T? EnsureSuccess() => Error is null ? Data : throw Error;
}

/// <summary>What the server answered, before it is read as a type.</summary>
internal sealed record Raw(int Status, JsonElement? Json, byte[]? Bytes, HttpResponseMessage? Response, AnchorbaseException? Error)
{
    public Result<T> As<T>() => new()
    {
        Status = Status,
        Error = Error,
        Data = Error is null ? Core.Read<T>(Json) : default,
    };
}

/// <summary>Who a request is sent as.</summary>
internal enum AuthMode
{
    /// <summary>The signed-in user's token if there is one, else the key.</summary>
    User,

    /// <summary>Always the key.</summary>
    Key,

    /// <summary>No Authorization header.</summary>
    None,
}

/// <summary>Sends requests to one Anchorbase server for one project, with the right key or user token.</summary>
internal sealed partial class Core
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    private readonly bool _ownsHttp;
    private string? _projectId;
    private readonly SemaphoreSlim _lookup = new(1, 1);

    public Core(string url, string key, string? projectId, HttpClient? http)
    {
        var trimmed = url.TrimEnd('/');
        var m = ProjectUrl().Match(trimmed);
        Url = m.Success ? m.Groups[1].Value : trimmed;
        Key = key;
        _projectId = projectId ?? (m.Success ? Uri.UnescapeDataString(m.Groups[2].Value) : null);
        _ownsHttp = http is null;
        Http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(100) };
    }

    [GeneratedRegex("^(.*?)/v1/projects/([^/]+)$")]
    private static partial Regex ProjectUrl();

    public string Url { get; }
    public string Key { get; }
    public HttpClient Http { get; }

    /// <summary>Set by the auth client: the signed-in user's access token, refreshed first if needed.</summary>
    public Func<CancellationToken, Task<string?>>? UserToken { get; set; }

    public string? ProjectId => _projectId;

    public void Dispose()
    {
        if (_ownsHttp) Http.Dispose();
    }

    /// <summary>The project id: given, read from the URL, or looked up once from a project key with GET /v1/me.</summary>
    public async Task<string> ProjectAsync(CancellationToken ct)
    {
        if (_projectId is not null) return _projectId;
        if (!Key.StartsWith("ab_", StringComparison.Ordinal))
            throw new AnchorbaseException("project_unknown", "Give the project id: new AnchorbaseClient(url, key, new() { ProjectId = ... }) or a URL ending in /v1/projects/<id>.", 0);
        await _lookup.WaitAsync(ct);
        try
        {
            if (_projectId is not null) return _projectId;
            var r = await SendAsync(HttpMethod.Get, "/v1/me", auth: AuthMode.Key, ct: ct);
            if (r.Json is { } j && j.TryGetProperty("project", out var p) && p.ValueKind == JsonValueKind.Object)
                return _projectId = p.GetProperty("id").GetString()!;
            throw r.Error ?? new AnchorbaseException("project_unknown", "This key does not belong to a project. Set ProjectId.", r.Status);
        }
        finally
        {
            _lookup.Release();
        }
    }

    public async Task<string> ProjectPathAsync(string rest, CancellationToken ct) =>
        $"/v1/projects/{Uri.EscapeDataString(await ProjectAsync(ct))}{rest}";

    public static string Encode(string part) => Uri.EscapeDataString(part);

    /// <summary>Encodes each part of a file path, keeping the slashes.</summary>
    public static string EncodePath(string path) => string.Join('/', path.TrimStart('/').Split('/').Select(Uri.EscapeDataString));

    public string BuildUrl(string path, IEnumerable<KeyValuePair<string, string?>>? query = null)
    {
        var sb = new StringBuilder(path.StartsWith("http://", StringComparison.Ordinal) || path.StartsWith("https://", StringComparison.Ordinal) ? path : Url + path);
        var first = !path.Contains('?');
        foreach (var (k, v) in query ?? [])
        {
            if (v is null) continue;
            sb.Append(first ? '?' : '&').Append(Uri.EscapeDataString(k)).Append('=').Append(Uri.EscapeDataString(v));
            first = false;
        }

        return sb.ToString();
    }

    private async Task<string?> BearerAsync(AuthMode auth, CancellationToken ct)
    {
        if (auth == AuthMode.None) return null;
        if (auth == AuthMode.User && UserToken is not null && await UserToken(ct) is { Length: > 0 } token) return token;
        return string.IsNullOrEmpty(Key) ? null : Key;
    }

    /// <summary>Sends a request and returns the response as it is, for streaming. The caller disposes it.</summary>
    public async Task<HttpResponseMessage> OpenAsync(HttpRequestMessage request, AuthMode auth, CancellationToken ct)
    {
        if (request.Headers.Authorization is null && await BearerAsync(auth, ct) is { } token)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    /// <summary>One request. Never throws for HTTP or network errors: they come back in <see cref="Raw.Error"/>.</summary>
    public async Task<Raw> SendAsync(
        HttpMethod method, string path, object? body = null, HttpContent? content = null,
        IEnumerable<KeyValuePair<string, string?>>? query = null, IDictionary<string, string>? headers = null,
        AuthMode auth = AuthMode.User, bool binary = false, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, BuildUrl(path, query));
        request.Headers.Accept.ParseAdd("application/json");
        if (content is not null) request.Content = content;
        else if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json);
        foreach (var (k, v) in headers ?? new Dictionary<string, string>())
        {
            if (k.Equals("authorization", StringComparison.OrdinalIgnoreCase)) request.Headers.Authorization = AuthenticationHeaderValue.Parse(v);
            else if (!request.Headers.TryAddWithoutValidation(k, v)) request.Content?.Headers.TryAddWithoutValidation(k, v);
        }

        HttpResponseMessage response;
        try
        {
            response = await OpenAsync(request, auth, ct);
        }
        catch (AnchorbaseException e)
        {
            return new Raw(e.Status, null, null, null, e);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new Raw(0, null, null, null, new AnchorbaseException("network_error", e.Message, 0));
        }

        using (response)
        {
            var status = (int)response.StatusCode;
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (binary && response.IsSuccessStatusCode) return new Raw(status, null, bytes, response, null);
            var json = Parse(bytes, response.Content.Headers.ContentType?.MediaType);
            if (!response.IsSuccessStatusCode) return new Raw(status, json, bytes, response, ToError(status, json, bytes, response.ReasonPhrase));
            return new Raw(status, json, bytes, response, null);
        }
    }

    /// <summary>JSON as a JsonElement; text as a JSON string; nothing as null.</summary>
    private static JsonElement? Parse(byte[] bytes, string? mediaType)
    {
        if (bytes.Length == 0) return null;
        try
        {
            using var doc = JsonDocument.Parse(bytes);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(Encoding.UTF8.GetString(bytes));
        }
    }

    public static AnchorbaseException ToError(int status, JsonElement? json, byte[]? bytes, string? reason)
    {
        string code = status == 0 ? "network_error" : $"http_{status}";
        string? message = null;
        List<string>? errors = null;
        JsonElement? current = null;
        if (json is { ValueKind: JsonValueKind.Object } o)
        {
            if (o.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) code = e.GetString()!;
            if (o.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String) message = m.GetString();
            if (o.TryGetProperty("errors", out var es) && es.ValueKind == JsonValueKind.Array)
                errors = es.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString()! : x.ToString()).ToList();
            if (o.TryGetProperty("current", out var c)) current = c;
        }
        else if (json is { ValueKind: JsonValueKind.String } s)
        {
            message = s.GetString();
        }

        message ??= errors is { Count: > 0 } ? string.Join(" ", errors) : reason ?? $"The server answered {status}.";
        return new AnchorbaseException(code, message, status, errors, current, json);
    }

    public static T? Read<T>(JsonElement? json)
    {
        if (json is null) return default;
        if (typeof(T) == typeof(JsonElement)) return (T)(object)json.Value;
        return json.Value.Deserialize<T>(Json);
    }
}
