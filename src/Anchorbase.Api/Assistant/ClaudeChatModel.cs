using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Infrastructure;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Assistant;

/// <summary>
/// Claude, through Anthropic's API and the official SDK. Credentials: Anchorbase:Assistant:ApiKey, else
/// ANTHROPIC_API_KEY or an `ant auth login` sign-in on this machine. Claude's turns go back to it unchanged on
/// every round of tool calls, thinking included, as the API expects.
/// </summary>
public sealed class ClaudeChatModel : IChatModel
{
    public const string DefaultModel = "claude-opus-5-5";

    // Models that accept the server-side fallback: if a safety classifier declines a request, a fallback model answers.
    private static readonly HashSet<string> FallbackModels = ["claude-fable-5-2", "claude-fable-5-1", "claude-opus-5-5", "claude-opus-5", "claude-sonnet-5-5"];

    private readonly IOptions<AnchorOptions> options;
    private readonly Lazy<AnthropicClient> client;

    public ClaudeChatModel(IOptions<AnchorOptions> options)
    {
        this.options = options;
        client = new(() => string.IsNullOrWhiteSpace(O.ApiKey) ? new AnthropicClient() : new AnthropicClient { ApiKey = O.ApiKey });
    }

    private AssistantOptions O => options.Value.Assistant;
    private string Model => string.IsNullOrWhiteSpace(O.Model) ? DefaultModel : O.Model!;
    public string Label => $"Claude · {Model}";
    public bool Local => false;

    public async Task<string> AnswerAsync(string system, IReadOnlyList<ChatTurn> conversation, IReadOnlyList<ToolSpec> tools, ToolRunner runTool, CancellationToken ct)
    {
        var toolList = tools.Select(t => (BetaToolUnion)new BetaTool
        {
            Name = t.Name,
            Description = t.Description,
            InputSchema = new()
            {
                Properties = (t.Schema["properties"] as JsonObject ?? []).ToDictionary(p => p.Key, p => JsonSerializer.SerializeToElement(p.Value)),
                Required = (t.Schema["required"] as JsonArray)?.Select(r => r!.GetValue<string>()).ToList() ?? [],
            },
        }).ToList();

        List<BetaMessageParam> messages = conversation
            .Select(turn => turn.Role == "assistant"
                ? (BetaMessageParam)new BetaAssistantMessageParam { Content = turn.Content }
                : new BetaUserMessageParam { Content = turn.Content })
            .ToList();

        for (var step = 0; step < Math.Max(1, O.MaxSteps); step++)
        {
            var request = new MessageCreateParams
            {
                Model = Model,
                MaxTokens = O.MaxTokens,
                System = new List<BetaTextBlockParam> { new() { Text = system, CacheControl = new BetaCacheControlEphemeral() } },
                Messages = messages,
                Tools = toolList,
                OutputConfig = new BetaOutputConfig { Effort = EffortOf(O.Effort) },
            };
            if (FallbackModels.Contains(Model))
            {
                request = request with { Betas = ["server-side-fallback-2026-07-01"], Fallbacks = new Default() };
            }

            BetaMessage response;
            try { response = await client.Value.Beta.Messages.Create(request, ct); }
            catch (AnthropicRateLimitException) { throw new ApiError(429, "assistant_busy", "Claude is busy right now (rate limited). Try again in a moment."); }
            catch (AnthropicApiException e) { throw new ApiError(502, "assistant_failed", $"Claude answered with an error: {e.Message}"); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception e) when (e is not ApiError)
            {
                throw new ApiError(502, "assistant_unreachable", $"Octa could not reach Claude: {e.Message} (set Anchorbase:Assistant:ApiKey or ANTHROPIC_API_KEY, or run `ant auth login`).");
            }

            var stop = response.StopReason?.Raw();
            if (stop == "refusal") return "I can't help with that one.";

            var text = string.Join("\n\n", response.Content.Select(b => b.TryPickText(out var t) ? t.Text : null).Where(t => !string.IsNullOrWhiteSpace(t)));
            var uses = response.Content.Select(b => b.TryPickToolUse(out var u) ? u : null).Where(u => u is not null).Select(u => u!).ToList();
            if (stop != "tool_use" || uses.Count == 0) return text;
            if (stop == "max_tokens") return text.Length > 0 ? text : "My answer ran too long. Could you narrow the question?";

            // Send Claude's turn back exactly as it came, then one result per tool call, together in one message.
            messages.Add(new BetaAssistantMessageParam { Content = response.Content.Select(b => new BetaContentBlockParam(b.Json)).ToList() });
            var results = new List<BetaContentBlockParam>();
            foreach (var use in uses)
            {
                var args = JsonSerializer.SerializeToNode(use.Input) as JsonObject ?? [];
                var result = await runTool(use.Name, args, ct);
                results.Add(new BetaToolResultBlockParam { ToolUseID = use.ID, Content = result, IsError = result.StartsWith("{\"error\"", StringComparison.Ordinal) });
            }
            messages.Add(new BetaUserMessageParam { Content = results });
        }

        return "I went round in circles there and stopped. Could you ask that a different way?";
    }

    private static Effort EffortOf(string? effort) => (effort ?? "").ToLowerInvariant() switch
    {
        "low" => Effort.Low,
        "high" => Effort.High,
        "xhigh" => Effort.Xhigh,
        "max" => Effort.Max,
        _ => Effort.Medium,
    };
}
