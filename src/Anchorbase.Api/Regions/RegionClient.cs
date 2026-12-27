using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Regions;

/// <summary>
/// How one region asks another to act: make a project there, take in a project moving there, or report a shared gold
/// table. Calls carry the shared inter-region key and go to the addresses in <see cref="AnchorOptions.Regions"/>.
/// Project data only ever travels in a move, which the person asking for it chose.
/// </summary>
public sealed class RegionClient(IHttpClientFactory httpFactory, IOptions<AnchorOptions> options)
{
    public const string HttpClientName = "regions";
    public const string KeyHeader = "X-Anchorbase-Region-Key";
    public const string FromHeader = "X-Anchorbase-From-Region";

    public bool Enabled => !string.IsNullOrEmpty(options.Value.InterRegionKey);

    public static bool KeyMatches(string? sent, AnchorOptions options) =>
        !string.IsNullOrEmpty(options.InterRegionKey) && sent is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(sent), Encoding.UTF8.GetBytes(options.InterRegionKey));

    private string EndpointOf(string region)
    {
        if (!Enabled) throw new ApiError(501, "regions_off", "This deployment has no inter-region key, so it cannot work with other regions.");
        return options.Value.EndpointFor(region)
               ?? throw new ApiError(422, "unknown_region", $"No region '{region}'. Known regions: {string.Join(", ", options.Value.Regions.Keys)}.");
    }

    public async Task<JsonNode> SendAsync(string region, HttpMethod method, string path, object? body, CancellationToken ct, TimeSpan? timeout = null, HttpContent? content = null)
    {
        var url = EndpointOf(region) + path;
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Add(KeyHeader, options.Value.InterRegionKey);
        request.Headers.Add(FromHeader, options.Value.Region);
        if (content is not null) request.Content = content;
        else if (body is not null) request.Content = JsonContent.Create(body, options: Json.Web);

        var client = httpFactory.CreateClient(HttpClientName);
        client.Timeout = timeout ?? TimeSpan.FromSeconds(30);
        HttpResponseMessage response;
        try
        {
            response = await client.SendAsync(request, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new ApiError(502, "region_unreachable", $"Could not reach {region}: {e.Message}");
        }

        using (response)
        {
            var text = await response.Content.ReadAsStringAsync(ct);
            JsonNode? json = null;
            try { json = string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text); }
            catch (JsonException) { /* not JSON: reported below */ }

            if (!response.IsSuccessStatusCode)
            {
                var code = json?["error"]?.GetValue<string>() ?? "region_error";
                var message = json?["message"]?.GetValue<string>() ?? $"{region} answered {(int)response.StatusCode}.";
                throw new ApiError((int)response.StatusCode, code, $"{region}: {message}");
            }

            return json ?? new JsonObject();
        }
    }

    public async Task<ProjectDto> CreateProjectAsync(string region, Actor actor, string organizationId, string name, CancellationToken ct)
    {
        var json = await SendAsync(region, HttpMethod.Post, "/internal/v1/projects",
            new { actorId = actor.Id, actorName = actor.Name, actorKind = actor.Kind, organizationId, name }, ct);
        return json.Deserialize<ProjectDto>(Json.Web)!;
    }
}
