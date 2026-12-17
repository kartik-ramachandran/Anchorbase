using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Mcp;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.A2a;

/// <summary>
/// The Agent2Agent (A2A) front door. Each project is an A2A agent: other agents discover it from its
/// agent card and send it tasks over JSON-RPC. A task runs one skill, the same skills MCP offers, with the
/// caller's key and grants. A write that needs approval leaves the task in "auth-required" until a
/// person approves or rejects the proposal behind it.
/// </summary>
public static class A2aServer
{
    public const string ProtocolVersion = "0.3.0";

    // JSON-RPC and A2A error codes.
    private const int ParseError = -32700, InvalidRequest = -32600, MethodNotFound = -32601, InvalidParams = -32602;
    private const int TaskNotFound = -32001, TaskNotCancelable = -32002, PushNotSupported = -32003, Unsupported = -32004;

    public static class States
    {
        public const string Submitted = "submitted", Working = "working", AuthRequired = "auth-required",
            Completed = "completed", Failed = "failed", Rejected = "rejected", Canceled = "canceled";

        public static bool IsFinal(string s) => s is Completed or Failed or Rejected or Canceled;
    }

    public static void MapA2a(this WebApplication app)
    {
        app.MapGet("/a2a/{projectId}/.well-known/agent-card.json", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt) =>
        {
            await Regions.Residency.RequireHereAsync(http.RequestServices, db, opt.Value, projectId, http.RequestAborted);
            return Results.Json(Card(BaseUrl(http, opt.Value), projectId));
        });

        app.MapPost("/a2a/{projectId}", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt) =>
        {
            var access = await Access.ForProjectAsync(http, db, opt.Value, projectId);

            JsonObject? request;
            try { request = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: http.RequestAborted) as JsonObject; }
            catch (JsonException) { return Results.Json(Error(null, ParseError, "The body is not valid JSON.")); }

            if (request is null || request["jsonrpc"]?.GetValue<string>() != "2.0" || request["method"] is null)
                return Results.Json(Error(request?["id"], InvalidRequest, "Expected a JSON-RPC 2.0 request."));

            var id = request["id"]?.DeepClone();
            var method = request["method"]!.GetValue<string>();
            var @params = request["params"] as JsonObject ?? [];
            var services = http.RequestServices;

            try
            {
                JsonNode result = method switch
                {
                    "message/send" => await SendAsync(access, @params, services, http.RequestAborted),
                    "tasks/get" => await GetAsync(access, @params, services, http.RequestAborted),
                    "tasks/cancel" => await CancelAsync(access, @params, services, http.RequestAborted),
                    "message/stream" or "tasks/resubscribe" => throw new RpcError(Unsupported,
                        "Streaming is not supported; send with message/send and poll tasks/get."),
                    _ when method.StartsWith("tasks/pushNotificationConfig", StringComparison.Ordinal) =>
                        throw new RpcError(PushNotSupported, "Push notifications are not supported; poll tasks/get."),
                    _ => throw new RpcError(MethodNotFound, $"No method '{method}'."),
                };
                return Results.Json(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
            }
            catch (RpcError e)
            {
                return Results.Json(Error(id, e.Code, e.Message));
            }
        });
    }

    private sealed class RpcError(int code, string message) : Exception(message)
    {
        public int Code { get; } = code;
    }

    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0",
        ["id"] = id?.DeepClone(),
        ["error"] = new JsonObject { ["code"] = code, ["message"] = message },
    };

    public static string BaseUrl(HttpContext http, AnchorOptions options) =>
        (options.PublicUrl ?? $"{http.Request.Scheme}://{http.Request.Host}").TrimEnd('/');

    // ---------------------------------------------------------------- Agent card

    public static JsonObject Card(string baseUrl, string projectId)
    {
        var skills = new JsonArray();
        foreach (var tool in AnchorMcp.Tools)
        {
            var readOnly = tool.Annotations?.ReadOnlyHint == true;
            skills.Add(new JsonObject
            {
                ["id"] = tool.Name,
                ["name"] = tool.Name.Replace('_', ' '),
                ["description"] = tool.Description,
                ["tags"] = new JsonArray("anchorbase", readOnly ? "read" : "write"),
                ["inputModes"] = new JsonArray("application/json"),
                ["outputModes"] = new JsonArray("application/json"),
                ["examples"] = new JsonArray($"{{\"skill\":\"{tool.Name}\",\"input\":{{...}}}}"),
            });
        }

        return new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            ["name"] = "Anchorbase project",
            ["description"] =
                "A governed data backend. Send a data part {\"skill\": \"<skill id>\", \"input\": {...}}. Reads answer at once; " +
                "writes your grants hold for approval leave the task in auth-required until a person decides. Poll tasks/get.",
            ["url"] = $"{baseUrl}/a2a/{projectId}",
            ["preferredTransport"] = "JSONRPC",
            ["version"] = "0.2.0",
            ["provider"] = new JsonObject { ["organization"] = "Anchorbase", ["url"] = baseUrl },
            ["capabilities"] = new JsonObject
            {
                ["streaming"] = false,
                ["pushNotifications"] = false,
                ["stateTransitionHistory"] = false,
            },
            ["defaultInputModes"] = new JsonArray("application/json", "text/plain"),
            ["defaultOutputModes"] = new JsonArray("application/json"),
            ["skills"] = skills,
            ["securitySchemes"] = new JsonObject
            {
                ["bearer"] = new JsonObject
                {
                    ["type"] = "http",
                    ["scheme"] = "bearer",
                    ["description"] = "An Anchorbase project key (agent or owner).",
                },
            },
            ["security"] = new JsonArray(new JsonObject { ["bearer"] = new JsonArray() }),
        };
    }

    // ---------------------------------------------------------------- message/send

    private static async Task<JsonNode> SendAsync(ProjectAccess access, JsonObject @params, IServiceProvider services, CancellationToken ct)
    {
        var message = @params["message"] as JsonObject
            ?? throw new RpcError(InvalidParams, "params.message is required.");
        var db = services.GetRequiredService<AnchorDb>();

        // A follow-up message on an existing task: we take no further input, so answer with its current state.
        if (message["taskId"]?.GetValue<string>() is { Length: > 0 } existingId)
        {
            var existing = await LoadAsync(db, access, existingId, ct);
            await RefreshAsync(existing, db, services, ct);
            return ToTask(existing, HistoryLength(@params));
        }

        var task = new A2aTask
        {
            Id = Ids.New("task"),
            ProjectId = access.Project.Id,
            ContextId = message["contextId"]?.GetValue<string>() is { Length: > 0 } ctx ? ctx : Ids.New("ctx"),
            KeyId = access.Principal.KeyId,
            State = States.Working,
            RequestMessageJson = message.ToJsonString(),
            CreatedAt = Clock.Now(),
        };
        task.UpdatedAt = task.CreatedAt;

        var (skill, input, problem) = ReadSkill(message);
        if (problem is not null)
        {
            task.Skill = "";
            Finish(task, States.Rejected, problem, null);
        }
        else
        {
            task.Skill = skill!;
            task.InputJson = input!.ToJsonString();
            await RunAsync(task, access.Principal, input, services, ct);
        }

        db.A2aTasks.Add(task);
        await db.SaveChangesAsync(ct);
        return ToTask(task, HistoryLength(@params));
    }

    /// <summary>
    /// Finds the skill to run. The usual form is a data part {"skill": "...", "input": {...}}; a data part
    /// whose own fields are the input with message.metadata.skill, or a text part holding that JSON, also work.
    /// </summary>
    internal static (string? Skill, JsonObject? Input, string? Problem) ReadSkill(JsonObject message)
    {
        var parts = message["parts"] as JsonArray ?? [];
        var metaSkill = (message["metadata"] as JsonObject)?["skill"]?.GetValue<string>();

        foreach (var part in parts.OfType<JsonObject>())
        {
            var kind = part["kind"]?.GetValue<string>() ?? part["type"]?.GetValue<string>();
            JsonObject? data = kind switch
            {
                "data" => part["data"] as JsonObject,
                "text" => TryParseObject(part["text"]?.GetValue<string>()),
                _ => null,
            };
            if (data is null) continue;

            if (data["skill"]?.GetValueKind() == JsonValueKind.String)
            {
                var input = data["input"] as JsonObject ?? new JsonObject();
                return (data["skill"]!.GetValue<string>(), (JsonObject)input.DeepClone(), null);
            }

            if (metaSkill is not null) return (metaSkill, (JsonObject)data.DeepClone(), null);
        }

        if (metaSkill is not null) return (metaSkill, new JsonObject(), null);

        var known = string.Join(", ", AnchorMcp.Tools.Select(t => t.Name));
        return (null, null,
            "I run one skill per task and do not interpret free text. Send a data part " +
            $"{{\"skill\": \"<skill>\", \"input\": {{...}}}}. Skills: {known}.");
    }

    private static JsonObject? TryParseObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || !text.TrimStart().StartsWith('{')) return null;
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (JsonException) { return null; }
    }

    private static async Task RunAsync(A2aTask task, Principal principal, JsonObject input, IServiceProvider services, CancellationToken ct)
    {
        if (AnchorMcp.Tools.All(t => t.Name != task.Skill))
        {
            Finish(task, States.Rejected, $"No skill '{task.Skill}'. Skills: {string.Join(", ", AnchorMcp.Tools.Select(t => t.Name))}.", null);
            return;
        }

        object result;
        try
        {
            var args = input.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value));
            result = await AnchorMcp.ExecuteAsync(principal, task.ProjectId, task.Skill, args, services, ct);
        }
        catch (ApiError e)
        {
            Finish(task, e.Status == 403 ? States.Rejected : States.Failed, e.Message,
                new JsonObject { ["error"] = e.Code, ["message"] = e.Message });
            return;
        }

        var node = JsonSerializer.SerializeToNode(result, Json.Web);
        var status = (node as JsonObject)?["status"]?.GetValue<string>();

        switch (status)
        {
            case "pending_approval":
                task.ProposalId = node!["proposal"]?["id"]?.GetValue<string>();
                task.State = States.AuthRequired;
                task.StatusText = $"Waiting for a person to approve proposal {task.ProposalId}. Poll tasks/get for the decision.";
                task.ResultJson = node.ToJsonString();
                break;
            case "conflict" or "invalid" or "not_found":
                Finish(task, States.Failed, (node as JsonObject)?["message"]?.GetValue<string>() ?? $"The change was {status}.", node);
                break;
            case "forbidden":
                Finish(task, States.Rejected, (node as JsonObject)?["message"]?.GetValue<string>() ?? "Not allowed.", node);
                break;
            default:
                Finish(task, States.Completed, null, node);
                break;
        }
    }

    private static void Finish(A2aTask task, string state, string? text, JsonNode? result)
    {
        task.State = state;
        task.StatusText = text;
        // A2A data parts hold objects, so a list result is wrapped.
        if (result is JsonArray) result = new JsonObject { ["items"] = result.DeepClone() };
        task.ResultJson = result?.ToJsonString();
        task.UpdatedAt = Clock.Now();
    }

    /// <summary>Moves a task waiting on a proposal forward once a person has decided it.</summary>
    private static async Task RefreshAsync(A2aTask task, AnchorDb db, IServiceProvider services, CancellationToken ct)
    {
        if (task.State != States.AuthRequired || task.ProposalId is null) return;

        var proposal = await db.Proposals.AsNoTracking()
            .SingleOrDefaultAsync(p => p.ProjectId == task.ProjectId && p.Id == task.ProposalId, ct);
        if (proposal is null || proposal.Status == ProposalStatus.Pending) return;

        var result = new JsonObject { ["proposal"] = JsonSerializer.SerializeToNode(ProposalDto.From(proposal), Json.Web) };
        switch (proposal.Status)
        {
            case ProposalStatus.Applied:
                var record = await services.GetRequiredService<RecordService>()
                    .GetAsync(task.ProjectId, proposal.Collection, proposal.RecordId, null, ct);
                result["status"] = "applied";
                result["record"] = JsonSerializer.SerializeToNode(record, Json.Web);
                Finish(task, States.Completed, $"Approved by {proposal.DecidedBy} and applied.", result);
                break;
            case ProposalStatus.Rejected:
                result["status"] = "rejected";
                Finish(task, States.Rejected,
                    $"Rejected by {proposal.DecidedBy}" + (proposal.DecisionNote is null ? "." : $": {proposal.DecisionNote}"), result);
                break;
            default:
                result["status"] = proposal.Status;
                Finish(task, States.Failed,
                    $"Approved, but the record had changed since you proposed it, so nothing was applied. {proposal.DecisionNote}", result);
                break;
        }

        db.A2aTasks.Update(task);
        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- tasks/get and tasks/cancel

    private static async Task<JsonNode> GetAsync(ProjectAccess access, JsonObject @params, IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AnchorDb>();
        var task = await LoadAsync(db, access, TaskId(@params), ct);
        await RefreshAsync(task, db, services, ct);
        return ToTask(task, HistoryLength(@params));
    }

    private static async Task<JsonNode> CancelAsync(ProjectAccess access, JsonObject @params, IServiceProvider services, CancellationToken ct)
    {
        var db = services.GetRequiredService<AnchorDb>();
        var task = await LoadAsync(db, access, TaskId(@params), ct);
        await RefreshAsync(task, db, services, ct);
        if (States.IsFinal(task.State) || task.ProposalId is null)
            throw new RpcError(TaskNotCancelable, $"Task {task.Id} is {task.State} and cannot be canceled.");

        // Withdraw the proposal behind it, so a person is not asked to approve something nobody wants any more.
        await services.GetRequiredService<ProposalService>()
            .WithdrawAsync(access.Principal, task.ProjectId, task.ProposalId, ct);
        Finish(task, States.Canceled, "Canceled by the agent that sent it; its proposal was withdrawn.", null);
        db.A2aTasks.Update(task);
        await db.SaveChangesAsync(ct);
        return ToTask(task, HistoryLength(@params));
    }

    private static string TaskId(JsonObject @params) =>
        @params["id"]?.GetValue<string>() ?? throw new RpcError(InvalidParams, "params.id is required.");

    private static int? HistoryLength(JsonObject @params) =>
        (@params["historyLength"] ?? (@params["configuration"] as JsonObject)?["historyLength"]) is JsonValue v
        && v.TryGetValue<int>(out var n) ? n : null;

    private static async Task<A2aTask> LoadAsync(AnchorDb db, ProjectAccess access, string id, CancellationToken ct)
    {
        var task = await db.A2aTasks.SingleOrDefaultAsync(t => t.ProjectId == access.Project.Id && t.Id == id, ct);
        // An agent sees only its own tasks; an owner sees them all.
        if (task is null || (!access.Principal.IsOwner && task.KeyId != access.Principal.KeyId))
            throw new RpcError(TaskNotFound, $"No task '{id}'.");
        return task;
    }

    // ---------------------------------------------------------------- Wire format

    public static JsonObject ToTask(A2aTask t, int? historyLength = null)
    {
        var status = new JsonObject { ["state"] = t.State, ["timestamp"] = Clock.Format(t.UpdatedAt) };
        if (t.StatusText is not null)
        {
            status["message"] = new JsonObject
            {
                ["kind"] = "message",
                ["role"] = "agent",
                ["messageId"] = $"{t.Id}-status-{t.UpdatedAt.Ticks}",
                ["taskId"] = t.Id,
                ["contextId"] = t.ContextId,
                ["parts"] = new JsonArray(new JsonObject { ["kind"] = "text", ["text"] = t.StatusText }),
            };
        }

        var task = new JsonObject
        {
            ["kind"] = "task",
            ["id"] = t.Id,
            ["contextId"] = t.ContextId,
            ["status"] = status,
            ["metadata"] = new JsonObject { ["skill"] = t.Skill, ["proposalId"] = t.ProposalId },
        };

        if (t.ResultJson is not null)
        {
            task["artifacts"] = new JsonArray(new JsonObject
            {
                ["artifactId"] = $"{t.Id}-result",
                ["name"] = "result",
                ["parts"] = new JsonArray(new JsonObject { ["kind"] = "data", ["data"] = JsonNode.Parse(t.ResultJson) }),
            });
        }

        if (historyLength is not 0 && t.RequestMessageJson is not null)
            task["history"] = new JsonArray(JsonNode.Parse(t.RequestMessageJson));

        return task;
    }
}
