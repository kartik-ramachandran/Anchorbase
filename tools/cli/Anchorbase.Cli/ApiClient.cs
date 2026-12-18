using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Cli;

/// <summary>An error answer from the server: <c>{ "error": "code", "message": "…" }</c>.</summary>
public sealed class ApiException(HttpStatusCode status, string code, string message) : Exception(message)
{
    public HttpStatusCode Status { get; } = status;
    public string Code { get; } = code;
}

public sealed record ApiResponse(HttpStatusCode Status, JsonNode? Body, HttpResponseHeaders Headers, HttpContentHeaders? ContentHeaders);

/// <summary>A thin client for the Anchorbase REST API. Sends the key as a bearer token.</summary>
public sealed class ApiClient : IDisposable
{
    private readonly HttpClient _http;

    public ApiClient(string url, string? key, TimeSpan? timeout = null)
    {
        if (!Uri.TryCreate(url.TrimEnd('/') + "/", UriKind.Absolute, out var baseUri) || baseUri.Scheme is not ("http" or "https"))
            throw new CliException($"'{url}' is not a server address. Use something like http://localhost:5310.");
        BaseUrl = baseUri.ToString().TrimEnd('/');
        _http = new HttpClient { BaseAddress = baseUri, Timeout = timeout ?? TimeSpan.FromSeconds(100) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("anchorbase-cli", typeof(ApiClient).Assembly.GetName().Version?.ToString(3) ?? "0"));
        if (!string.IsNullOrEmpty(key)) _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
    }

    public string BaseUrl { get; }

    public Task<JsonNode?> GetAsync(string path, CancellationToken ct = default) => SendAsync(HttpMethod.Get, path, null, ct);

    public Task<JsonNode?> PostAsync(string path, object? body, CancellationToken ct = default) => SendAsync(HttpMethod.Post, path, body, ct);

    public Task<JsonNode?> PatchAsync(string path, object? body, CancellationToken ct = default) => SendAsync(HttpMethod.Patch, path, body, ct);

    public Task<JsonNode?> DeleteAsync(string path, CancellationToken ct = default) => SendAsync(HttpMethod.Delete, path, null, ct);

    public async Task<JsonNode?> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct = default) =>
        (await RawAsync(method, path, body, null, ct)).Body;

    /// <summary>Sends a request and returns the answer; throws <see cref="ApiException"/> for 4xx and 5xx.</summary>
    public async Task<ApiResponse> RawAsync(HttpMethod method, string path, object? body, IDictionary<string, string>? headers, CancellationToken ct = default)
    {
        using var request = new HttpRequestMessage(method, path.TrimStart('/'));
        if (body is not null)
        {
            var json = body is JsonNode node ? node.ToJsonString() : JsonSerializer.Serialize(body, Json.Web);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }
        foreach (var (name, value) in headers ?? new Dictionary<string, string>()) request.Headers.TryAddWithoutValidation(name, value);

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct);
        }
        catch (HttpRequestException e)
        {
            throw new CliException($"Could not reach {BaseUrl}: {e.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new CliException($"{BaseUrl} did not answer in time.");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonNode? parsed = null;
            if (text.Length > 0)
            {
                try { parsed = JsonNode.Parse(text); }
                catch (JsonException) { parsed = JsonValue.Create(text); }
            }

            if (!response.IsSuccessStatusCode)
            {
                var code = parsed is JsonObject o ? (string?)o["error"] : null;
                var message = parsed is JsonObject m ? (string?)m["message"] : null;
                throw new ApiException(response.StatusCode, code ?? ((int)response.StatusCode).ToString(),
                    message ?? (text.Length is > 0 and < 300 ? text : $"The server answered {(int)response.StatusCode} {response.ReasonPhrase}."));
            }

            return new ApiResponse(response.StatusCode, parsed, response.Headers, response.Content.Headers);
        }
    }

    public void Dispose() => _http.Dispose();
}

public static class Json
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string Pretty(JsonNode? node) => node is null ? "null" : node.ToJsonString(Indented);

    public static string? Str(this JsonNode? node, string name) => node is JsonObject o && o[name] is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    public static bool Bool(this JsonNode? node, string name) => node is JsonObject o && o[name] is JsonValue v && v.TryGetValue(out bool b) && b;

    public static long? Long(this JsonNode? node, string name) => node is JsonObject o && o[name] is JsonValue v && v.TryGetValue(out long l) ? l : null;

    public static JsonArray Arr(this JsonNode? node, string name) => node is JsonObject o && o[name] is JsonArray a ? a : [];

    /// <summary>A value as plain text for a table cell.</summary>
    public static string Text(JsonNode? node) => node switch
    {
        null => "",
        JsonValue v when v.TryGetValue(out string? s) => s ?? "",
        JsonValue v => v.ToJsonString(),
        _ => node.ToJsonString(),
    };
}
