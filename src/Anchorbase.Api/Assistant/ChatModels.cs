using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Assistant;

/// <summary>One turn of the conversation as the person sees it.</summary>
public sealed record ChatTurn(string Role, string Content);

/// <summary>Runs a tool by name with its arguments and returns its result as text.</summary>
public delegate Task<string> ToolRunner(string name, JsonObject args, CancellationToken ct);

/// <summary>A chat model with tools: given the conversation, it calls tools as it needs and returns its answer.</summary>
public interface IChatModel
{
    /// <summary>For the studio: e.g. "Claude · claude-opus-5-5" or "Local · llama3.2:3b".</summary>
    string Label { get; }

    /// <summary>True when the model runs on this machine or network, so nothing it reads leaves.</summary>
    bool Local { get; }

    Task<string> AnswerAsync(string system, IReadOnlyList<ChatTurn> conversation, IReadOnlyList<ToolSpec> tools, ToolRunner runTool, CancellationToken ct);
}

/// <summary>
/// Any OpenAI-style chat API with function calling: OpenAI, Ollama, LM Studio, vLLM, or Azure OpenAI.
/// </summary>
public sealed class OpenAiChatModel(IHttpClientFactory httpFactory, IOptions<AnchorOptions> options) : IChatModel
{
    public const string HttpClientName = "assistant";
    private AssistantOptions O => options.Value.Assistant;
    private bool Azure => string.Equals(O.Provider, "azure-openai", StringComparison.OrdinalIgnoreCase);

    public bool Local
    {
        get
        {
            if (!Uri.TryCreate(O.Endpoint, UriKind.Absolute, out var uri)) return false;
            return uri.IsLoopback || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase)
                   || (System.Net.IPAddress.TryParse(uri.Host, out var ip) && A2a.NetworkGuard.IsPrivate(ip));
        }
    }

    public string Label => $"{(Azure ? "Azure OpenAI" : Local ? "Local" : "OpenAI-style")} · {O.Model}";

    public async Task<string> AnswerAsync(string system, IReadOnlyList<ChatTurn> conversation, IReadOnlyList<ToolSpec> tools, ToolRunner runTool, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(O.Endpoint) || string.IsNullOrWhiteSpace(O.Model))
            throw new ApiError(501, "assistant_not_configured", "Set Anchorbase:Assistant:Endpoint and Model to use Octa.");

        var messages = new JsonArray { new JsonObject { ["role"] = "system", ["content"] = system } };
        foreach (var turn in conversation) messages.Add(new JsonObject { ["role"] = turn.Role, ["content"] = turn.Content });
        var toolList = new JsonArray(tools.Select(t => (JsonNode)new JsonObject
        {
            ["type"] = "function",
            ["function"] = new JsonObject { ["name"] = t.Name, ["description"] = t.Description, ["parameters"] = t.Schema.DeepClone() },
        }).ToArray());

        var url = Azure
            ? $"{O.Endpoint!.TrimEnd('/')}/openai/deployments/{Uri.EscapeDataString(O.Model!)}/chat/completions?api-version={O.AzureApiVersion}"
            : $"{O.Endpoint!.TrimEnd('/')}/chat/completions";
        var http = httpFactory.CreateClient(HttpClientName);

        for (var step = 0; step < Math.Max(1, O.MaxSteps); step++)
        {
            var body = new JsonObject
            {
                ["model"] = O.Model,
                ["messages"] = messages.DeepClone(),
                ["tools"] = toolList.DeepClone(),
                ["tool_choice"] = "auto",
                ["max_tokens"] = Math.Min(O.MaxTokens, 4096),
            };
            using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            if (!string.IsNullOrEmpty(O.ApiKey))
            {
                if (Azure) request.Headers.Add("api-key", O.ApiKey);
                else request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", O.ApiKey);
            }

            HttpResponseMessage response;
            try { response = await http.SendAsync(request, ct); }
            catch (HttpRequestException e) { throw new ApiError(502, "assistant_unreachable", $"Octa could not reach the model at {O.Endpoint}: {e.Message}"); }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested) { throw new ApiError(504, "assistant_timeout", "The model took too long to answer."); }
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(ct);
                if (!response.IsSuccessStatusCode)
                    throw new ApiError(502, "assistant_failed", $"The model answered {(int)response.StatusCode}: {text[..Math.Min(300, text.Length)]}");

                var message = JsonNode.Parse(text)?["choices"]?[0]?["message"] as JsonObject
                              ?? throw new ApiError(502, "assistant_failed", "The model's answer had no message in it.");
                var calls = message["tool_calls"] as JsonArray;
                if (calls is null || calls.Count == 0)
                {
                    var content = message["content"]?.GetValue<string>() ?? "";
                    // Some local models write the call out as JSON instead of making it. Run it, and carry on.
                    if (TypedCall(content, tools) is { } typed)
                    {
                        var typedResult = await runTool(typed.Name, typed.Args, ct);
                        messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = content });
                        messages.Add(new JsonObject { ["role"] = "user", ["content"] = $"[Result of {typed.Name}] {typedResult}\nNow answer me in plain sentences, without JSON." });
                        continue;
                    }
                    return content;
                }

                // Keep the assistant's tool calls in the conversation, then answer each one.
                messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = message["content"]?.DeepClone(), ["tool_calls"] = calls.DeepClone() });
                foreach (var call in calls.OfType<JsonObject>())
                {
                    var id = call["id"]?.GetValue<string>() ?? Guid.NewGuid().ToString("n");
                    var name = call["function"]?["name"]?.GetValue<string>() ?? "";
                    var rawArgs = call["function"]?["arguments"];
                    string result;
                    JsonObject? args = null;
                    try
                    {
                        args = rawArgs switch
                        {
                            JsonObject o => o,
                            JsonValue v when v.TryGetValue<string>(out var s) => string.IsNullOrWhiteSpace(s) ? new JsonObject() : JsonNode.Parse(s) as JsonObject,
                            _ => new JsonObject(),
                        };
                    }
                    catch (System.Text.Json.JsonException) { args = null; }
                    result = args is null
                        ? new JsonObject { ["error"] = "The arguments were not valid JSON. Call the tool again with a JSON object." }.ToJsonString()
                        : await runTool(name, args, ct);
                    messages.Add(new JsonObject { ["role"] = "tool", ["tool_call_id"] = id, ["content"] = result });
                }
            }
        }

        return "I went round in circles there and stopped. Could you ask that a different way?";
    }

    /// <summary>A tool call written out as text: {"name": "...", "parameters": {...}} (or "arguments"), alone or in a code block.</summary>
    public static (string Name, JsonObject Args)? TypedCall(string content, IReadOnlyList<ToolSpec> tools)
    {
        var text = content.Trim();
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return null;
        try
        {
            if (JsonNode.Parse(text[start..(end + 1)]) is not JsonObject call) return null;
            var name = call["name"] is JsonValue n && n.TryGetValue<string>(out var s) ? s : null;
            if (name is null || tools.All(t => t.Name != name)) return null;
            var args = (call["parameters"] ?? call["arguments"]) switch
            {
                JsonObject o => (JsonObject)o.DeepClone(),
                JsonValue v when v.TryGetValue<string>(out var raw) => JsonNode.Parse(raw) as JsonObject,
                null => new JsonObject(),
                _ => null,
            };
            return args is null ? null : (name, args);
        }
        catch (System.Text.Json.JsonException) { return null; }
    }
}
