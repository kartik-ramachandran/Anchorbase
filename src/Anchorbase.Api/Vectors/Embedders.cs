using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Vectors;

/// <summary>Turns text into vectors of a given size.</summary>
public interface IEmbedder
{
    string Name { get; }

    /// <summary>Where the text goes, for the residency statement ("this server" for local embedders).</summary>
    string Destination { get; }

    Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, int dimensions, CancellationToken ct);
}

/// <summary>
/// Feature hashing: each word (and each pair of neighbouring words) is hashed into one of the vector's dimensions,
/// with a sign, and the vector is scaled to length one. Runs on this server with no model and no network, so it is
/// always available and never sends text anywhere. Texts that share words score close; it does not know synonyms.
/// </summary>
public sealed partial class HashingEmbedder : IEmbedder
{
    public string Name => "hashing";
    public string Destination => "this server (no text leaves it)";

    [GeneratedRegex(@"[\p{L}\p{N}]+")]
    private static partial Regex Word();

    public Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, int dimensions, CancellationToken ct) =>
        Task.FromResult(texts.Select(t => Embed(t, dimensions)).ToArray());

    public static float[] Embed(string text, int dimensions)
    {
        var v = new float[dimensions];
        var words = Word().Matches(text.ToLowerInvariant()).Select(m => m.Value).ToList();
        void Add(string token, float weight)
        {
            var h = SHA256.HashData(Encoding.UTF8.GetBytes(token));
            var index = (int)(BitConverter.ToUInt32(h, 0) % (uint)dimensions);
            v[index] += (h[4] & 1) == 0 ? weight : -weight;
        }

        for (var i = 0; i < words.Count; i++)
        {
            Add(words[i], 1f);
            if (i + 1 < words.Count) Add(words[i] + " " + words[i + 1], 0.5f);
        }

        var norm = MathF.Sqrt(v.Sum(x => x * x));
        if (norm > 0) for (var i = 0; i < v.Length; i++) v[i] /= norm;
        return v;
    }
}

/// <summary>
/// An OpenAI-style embeddings API: OpenAI itself, or anything that speaks it (Ollama, vLLM, LM Studio, Together), or
/// Azure OpenAI (a deployment URL and an api-key header).
/// </summary>
public sealed class OpenAiEmbedder(IHttpClientFactory httpFactory, IOptions<AnchorOptions> options) : IEmbedder
{
    public const string HttpClientName = "embeddings";
    private EmbeddingOptions O => options.Value.Embeddings;
    private bool Azure => string.Equals(O.Provider, "azure-openai", StringComparison.OrdinalIgnoreCase);

    public string Name => $"{O.Provider}:{O.Model}";
    public string Destination => O.Endpoint ?? "(no endpoint set)";

    public async Task<float[][]> EmbedAsync(IReadOnlyList<string> texts, int dimensions, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(O.Endpoint) || string.IsNullOrWhiteSpace(O.Model))
            throw new ApiError(501, "embeddings_not_configured", "Set Anchorbase:Embeddings:Endpoint and Model to use a model for embeddings.");
        var url = Azure
            ? $"{O.Endpoint.TrimEnd('/')}/openai/deployments/{Uri.EscapeDataString(O.Model)}/embeddings?api-version={O.AzureApiVersion}"
            : $"{O.Endpoint.TrimEnd('/')}/embeddings";
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            // dimensions asks models that can shorten their vectors (text-embedding-3) for exactly the field's size.
            Content = JsonContent.Create(new { model = O.Model, input = texts, dimensions }),
        };
        if (!string.IsNullOrEmpty(O.ApiKey))
        {
            if (Azure) request.Headers.Add("api-key", O.ApiKey);
            else request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", O.ApiKey);
        }

        var client = httpFactory.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(60);
        using var response = await client.SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new ApiError(502, "embedding_failed", $"The embedding provider answered {(int)response.StatusCode}: {text[..Math.Min(300, text.Length)]}");

        var data = JsonNode.Parse(text)?["data"]?.AsArray() ?? throw new ApiError(502, "embedding_failed", "The embedding provider sent no data.");
        var vectors = data.OrderBy(d => d!["index"]?.GetValue<int>() ?? 0)
            .Select(d => d!["embedding"]!.AsArray().Select(x => x!.GetValue<float>()).ToArray()).ToArray();
        if (vectors.Length != texts.Count) throw new ApiError(502, "embedding_failed", $"Asked for {texts.Count} embeddings, got {vectors.Length}.");
        if (vectors.FirstOrDefault(v => v.Length != dimensions) is { } wrong)
            throw new ApiError(502, "embedding_size", $"The model gives vectors of {wrong.Length} numbers; the field holds {dimensions}. Match the field to the model.");
        return vectors;
    }
}

public static class EmbedderFactory
{
    public static IEmbedder? Create(IServiceProvider sp)
    {
        var o = sp.GetRequiredService<IOptions<AnchorOptions>>().Value.Embeddings;
        return o.Provider.ToLowerInvariant() switch
        {
            "none" => null,
            "hashing" => new HashingEmbedder(),
            "openai" or "azure-openai" => new OpenAiEmbedder(sp.GetRequiredService<IHttpClientFactory>(), sp.GetRequiredService<IOptions<AnchorOptions>>()),
            var other => throw new InvalidOperationException($"Anchorbase:Embeddings:Provider is hashing, openai, azure-openai or none, not '{other}'."),
        };
    }
}
