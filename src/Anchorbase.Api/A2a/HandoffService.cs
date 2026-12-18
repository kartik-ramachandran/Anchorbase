using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.A2a;

public sealed record RemoteAgentDto(
    string Id, string Name, string Url, bool RequireApproval, string? Description,
    IReadOnlyList<RemoteSkill> Skills, DateTime CreatedAt)
{
    public static RemoteAgentDto From(RemoteAgent a)
    {
        var card = Json.Parse(a.CardJson) as JsonObject;
        var skills = (card?["skills"] as JsonArray ?? []).OfType<JsonObject>()
            .Select(s => new RemoteSkill(s["id"]?.ToString() ?? "", s["name"]?.ToString(), s["description"]?.ToString()))
            .ToList();
        return new(a.Id, a.Name, a.Url, a.RequireApproval, card?["description"]?.ToString(), skills, a.CreatedAt);
    }
}

public sealed record RemoteSkill(string Id, string? Name, string? Description);

public sealed record HandoffDto(
    string Id, string Agent, string RequestedByName, string Status, string? Reason, JsonNode? Message,
    string? RemoteTaskId, string? RemoteState, JsonNode? Response, string? Error, string? DecidedBy,
    DateTime CreatedAt, DateTime? SentAt)
{
    public static HandoffDto From(Handoff h) => new(
        h.Id, h.RemoteAgentName, h.RequestedByName, h.Status, h.Reason, Json.Parse(h.MessageJson),
        h.RemoteTaskId, h.RemoteState, Json.Parse(h.ResponseJson), h.Error, h.DecidedBy, h.CreatedAt, h.SentAt);
}

public static class HandoffStatus
{
    public const string Pending = "pending", Sent = "sent", Failed = "failed", Rejected = "rejected";
}

/// <summary>
/// Hands work from this project to other A2A agents. An owner registers the agents; an agent here asks
/// for a handoff, which waits for a person's approval unless the registration waives it. Every request,
/// decision, send and answer is written to the audit log.
/// </summary>
public sealed partial class HandoffService(
    AnchorDb db, ProjectWriter writer, IHttpClientFactory httpFactory, IOptions<AnchorOptions> options, Security.SecretBox secrets)
{
    public const string HttpClientName = "a2a";

    [GeneratedRegex("^[a-z][a-z0-9-]{0,62}$")]
    private static partial Regex NamePattern();

    // ---------------------------------------------------------------- Registry

    public async Task<IReadOnlyList<RemoteAgentDto>> ListAgentsAsync(string projectId, CancellationToken ct) =>
        (await db.RemoteAgents.AsNoTracking()
            .Where(a => a.ProjectId == projectId && a.RemovedAt == null)
            .OrderBy(a => a.Name).ToListAsync(ct))
        .Select(RemoteAgentDto.From).ToList();

    /// <summary>
    /// Registers an agent from its card address, or its JSON-RPC endpoint (the card is then looked for
    /// under /.well-known/agent-card.json). The card is stored so people can see what it offers.
    /// </summary>
    public async Task<RemoteAgentDto> RegisterAsync(
        Principal owner, string projectId, string name, string url, string? authHeader, bool requireApproval, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only an owner can register agents.");
        name = name?.Trim().ToLowerInvariant() ?? "";
        if (!NamePattern().IsMatch(name))
            throw new ApiError(422, "invalid", "Name the agent with lowercase letters, digits and dashes, starting with a letter.");

        var given = await NetworkGuard.CheckAsync(url, options.Value, ct);
        var (endpoint, card) = await DiscoverAsync(given, authHeader, ct);
        await NetworkGuard.CheckAsync(endpoint, options.Value, ct);

        return await writer.WriteAsync(projectId, async scope =>
        {
            if (await scope.Db.RemoteAgents.AnyAsync(a => a.ProjectId == projectId && a.Name == name && a.RemovedAt == null, ct))
                throw new ApiError(409, "exists", $"An agent named '{name}' is already registered.");

            var agent = new RemoteAgent
            {
                Id = Ids.New("agt"),
                ProjectId = projectId,
                Name = name,
                Url = endpoint,
                CardJson = card?.ToJsonString(),
                AuthHeader = string.IsNullOrWhiteSpace(authHeader) ? null : secrets.Protect(authHeader.Trim()), // Encrypted at rest.
                RequireApproval = requireApproval,
                CreatedAt = Clock.Now(),
            };
            scope.Db.RemoteAgents.Add(agent);
            scope.Audit(owner.Actor, "agent.registered", detail:
                $"{name} at {endpoint}" + (requireApproval ? "; handoffs need approval" : "; handoffs are sent without approval"));
            return RemoteAgentDto.From(agent);
        }, ct);
    }

    public Task<RemoteAgentDto> RemoveAsync(Principal owner, string projectId, string agentId, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only an owner can remove agents.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var agent = await scope.Db.RemoteAgents.SingleOrDefaultAsync(
                            a => a.ProjectId == projectId && a.Id == agentId && a.RemovedAt == null, ct)
                        ?? throw new ApiError(404, "not_found", "No such agent.");
            agent.RemovedAt = Clock.Now();
            scope.Audit(owner.Actor, "agent.removed", detail: agent.Name);
            return RemoteAgentDto.From(agent);
        }, ct);
    }

    private async Task<(string Endpoint, JsonObject? Card)> DiscoverAsync(Uri given, string? authHeader, CancellationToken ct)
    {
        var path = given.AbsolutePath;
        var candidates = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
            ? new[] { given }
            : [new Uri(given, given.AbsolutePath.TrimEnd('/') + "/.well-known/agent-card.json"),
               new Uri(given, given.AbsolutePath.TrimEnd('/') + "/.well-known/agent.json")];

        foreach (var cardUri in candidates)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, cardUri);
                if (authHeader is not null) req.Headers.TryAddWithoutValidation("Authorization", authHeader);
                using var res = await Client().SendAsync(req, ct);
                if (!res.IsSuccessStatusCode) continue;
                if (await res.Content.ReadFromJsonAsync<JsonObject>(ct) is { } card && card["url"]?.ToString() is { Length: > 0 } u)
                    return (u, card);
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or NotSupportedException)
            {
                // Try the next place, then fall back to using the address as the endpoint.
            }
        }

        if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            throw new ApiError(422, "invalid", "Could not read an agent card at that address.");
        return (given.ToString(), null);
    }

    private HttpClient Client()
    {
        var client = httpFactory.CreateClient(HttpClientName);
        client.Timeout = TimeSpan.FromSeconds(30);
        return client;
    }

    // ---------------------------------------------------------------- Handoffs

    public async Task<IReadOnlyList<HandoffDto>> ListAsync(Principal principal, string projectId, string? status, CancellationToken ct)
    {
        var q = db.Handoffs.AsNoTracking().Where(h => h.ProjectId == projectId);
        if (!principal.IsOwner) q = q.Where(h => h.RequestedBy == principal.KeyId);
        if (!string.IsNullOrWhiteSpace(status)) q = q.Where(h => h.Status == status);
        return (await q.OrderByDescending(h => h.CreatedAt).Take(200).ToListAsync(ct)).Select(HandoffDto.From).ToList();
    }

    public async Task<HandoffDto> RequestAsync(
        Principal principal, string projectId, string agentName, string? text, JsonObject? data, string? reason, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(text) && data is null)
            throw new ApiError(422, "invalid", "Send text, data or both for the other agent.");

        var agent = await db.RemoteAgents.AsNoTracking()
                        .SingleOrDefaultAsync(a => a.ProjectId == projectId && a.Name == agentName && a.RemovedAt == null, ct)
                    ?? throw new ApiError(404, "not_found", $"No registered agent named '{agentName}'. Use list_agents.");

        // Agents need a grant on "agent:<name>" (or "*") with write; the registration or the grant can require approval.
        var grantName = $"agent:{agent.Name}";
        if (!principal.CanDo(grantName, "create"))
            throw new ApiError(403, "forbidden", $"This key may not hand work to '{agent.Name}'. It needs a write grant on '{grantName}'.");
        var needsApproval = principal.IsAgent && (agent.RequireApproval || principal.NeedsApproval(grantName));

        var parts = new JsonArray();
        if (!string.IsNullOrWhiteSpace(text)) parts.Add(new JsonObject { ["kind"] = "text", ["text"] = text });
        if (data is not null) parts.Add(new JsonObject { ["kind"] = "data", ["data"] = data.DeepClone() });

        var handoff = await writer.WriteAsync(projectId, scope =>
        {
            var h = new Handoff
            {
                Id = Ids.New("hof"),
                ProjectId = projectId,
                RemoteAgentId = agent.Id,
                RemoteAgentName = agent.Name,
                RequestedBy = principal.KeyId,
                RequestedByName = principal.Name,
                Reason = reason,
                Status = HandoffStatus.Pending,
                CreatedAt = Clock.Now(),
            };
            h.MessageJson = new JsonObject
            {
                ["kind"] = "message",
                ["role"] = "user",
                ["messageId"] = h.Id,
                ["parts"] = parts,
                ["metadata"] = new JsonObject { ["handoffId"] = h.Id, ["from"] = "anchorbase", ["reason"] = reason },
            }.ToJsonString();
            scope.Db.Handoffs.Add(h);
            scope.Audit(principal.Actor, "handoff.requested", grantName, h.Id, after: h.MessageJson,
                detail: $"to {agent.Name}" + (reason is null ? "" : $" ({reason})") + (needsApproval ? "; waiting for approval" : ""));
            return Task.FromResult(h);
        }, ct);

        return needsApproval ? HandoffDto.From(handoff) : await SendAsync(principal.Actor, projectId, handoff.Id, ct);
    }

    public async Task<HandoffDto> ApproveAsync(Principal owner, string projectId, string handoffId, string? note, CancellationToken ct)
    {
        RequireOwner(owner);
        await writer.WriteAsync(projectId, async scope =>
        {
            var h = await LoadPendingAsync(scope, handoffId, ct);
            if (h.RequestedBy == owner.KeyId)
                throw new ApiError(403, "own_proposal", "You asked for this handoff, so someone else must approve it.");
            h.DecidedBy = owner.Name;
            scope.Audit(owner.Actor, "handoff.approved", $"agent:{h.RemoteAgentName}", h.Id,
                detail: $"requested by {h.RequestedByName}" + (note is null ? "" : $": {note}"));
            return true;
        }, ct);
        return await SendAsync(owner.Actor, projectId, handoffId, ct);
    }

    public Task<HandoffDto> RejectAsync(Principal owner, string projectId, string handoffId, string? note, CancellationToken ct)
    {
        RequireOwner(owner);
        return writer.WriteAsync(projectId, async scope =>
        {
            var h = await LoadPendingAsync(scope, handoffId, ct);
            h.DecidedBy = owner.Name;
            h.Status = HandoffStatus.Rejected;
            h.Error = note;
            scope.Audit(owner.Actor, "handoff.rejected", $"agent:{h.RemoteAgentName}", h.Id, detail: note);
            return HandoffDto.From(h);
        }, ct);
    }

    private static void RequireOwner(Principal p)
    {
        if (!p.CanApprove) throw new ApiError(403, "forbidden", "You cannot decide handoffs in this project. Agents can never approve.");
    }

    private static async Task<Handoff> LoadPendingAsync(WriteScope scope, string id, CancellationToken ct)
    {
        var h = await scope.Db.Handoffs.SingleOrDefaultAsync(x => x.ProjectId == scope.Project.Id && x.Id == id, ct)
                ?? throw new ApiError(404, "not_found", $"No handoff '{id}'.");
        if (h.Status != HandoffStatus.Pending || h.SentAt is not null)
            throw new ApiError(409, "already_decided", $"Handoff '{id}' is already {h.Status}.");
        return h;
    }

    /// <summary>Sends an approved handoff with message/send and records the answer. The call happens outside any write lock.</summary>
    private async Task<HandoffDto> SendAsync(Actor actor, string projectId, string handoffId, CancellationToken ct)
    {
        var h = await db.Handoffs.AsNoTracking().SingleAsync(x => x.ProjectId == projectId && x.Id == handoffId, ct);
        var agent = await db.RemoteAgents.AsNoTracking().SingleAsync(a => a.Id == h.RemoteAgentId, ct);

        JsonNode? result = null;
        string? error = null;
        try
        {
            await NetworkGuard.CheckAsync(agent.Url, options.Value, ct);
            result = await CallAsync(agent, "message/send", new JsonObject { ["message"] = JsonNode.Parse(h.MessageJson) }, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or ApiError or RemoteError)
        {
            error = e.Message;
        }

        return await writer.WriteAsync(projectId, async scope =>
        {
            var row = await scope.Db.Handoffs.SingleAsync(x => x.Id == handoffId, ct);
            row.SentAt = Clock.Now();
            Absorb(row, result, error);
            scope.Audit(actor, error is null ? "handoff.sent" : "handoff.failed", $"agent:{row.RemoteAgentName}", row.Id,
                after: row.ResponseJson, detail: error ?? $"remote task {row.RemoteTaskId ?? "(message)"} is {row.RemoteState}");
            return HandoffDto.From(row);
        }, ct);
    }

    /// <summary>A handoff as it stands, asking the remote agent for news if its task is still open.</summary>
    public async Task<HandoffDto> GetAsync(Principal principal, string projectId, string handoffId, CancellationToken ct)
    {
        var h = await db.Handoffs.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Id == handoffId, ct);
        if (h is null || (!principal.IsOwner && h.RequestedBy != principal.KeyId))
            throw new ApiError(404, "not_found", $"No handoff '{handoffId}'.");

        if (h.Status != HandoffStatus.Sent || h.RemoteTaskId is null || A2aServer.States.IsFinal(h.RemoteState ?? "")) return HandoffDto.From(h);

        var agent = await db.RemoteAgents.AsNoTracking().SingleAsync(a => a.Id == h.RemoteAgentId, ct);
        JsonNode? result;
        try
        {
            result = await CallAsync(agent, "tasks/get", new JsonObject { ["id"] = h.RemoteTaskId }, ct);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or RemoteError)
        {
            return HandoffDto.From(h) with { Error = $"Could not reach {agent.Name}: {e.Message}" };
        }

        var previous = h.RemoteState;
        return await writer.WriteAsync(projectId, async scope =>
        {
            var row = await scope.Db.Handoffs.SingleAsync(x => x.Id == handoffId, ct);
            Absorb(row, result, null);
            if (row.RemoteState != previous)
                scope.Audit(principal.Actor, "handoff.updated", $"agent:{row.RemoteAgentName}", row.Id,
                    after: row.ResponseJson, detail: $"remote task {row.RemoteTaskId} is {row.RemoteState}");
            return HandoffDto.From(row);
        }, ct);
    }

    private static void Absorb(Handoff row, JsonNode? result, string? error)
    {
        if (error is not null)
        {
            row.Status = HandoffStatus.Failed;
            row.Error = error;
            return;
        }

        row.Status = HandoffStatus.Sent;
        row.ResponseJson = result?.ToJsonString();
        if (result?["kind"]?.ToString() == "task")
        {
            row.RemoteTaskId = result["id"]?.ToString();
            row.RemoteState = result["status"]?["state"]?.ToString();
        }
        else
        {
            row.RemoteState = A2aServer.States.Completed; // A plain message answer ends the exchange.
        }
    }

    private sealed class RemoteError(string message) : Exception(message);

    private async Task<JsonNode?> CallAsync(RemoteAgent agent, string method, JsonObject @params, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Post, agent.Url)
        {
            Content = JsonContent.Create(new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = Guid.NewGuid().ToString("N"),
                ["method"] = method,
                ["params"] = @params,
            }),
        };
        if (agent.AuthHeader is not null) req.Headers.TryAddWithoutValidation("Authorization", secrets.Unprotect(agent.AuthHeader));

        using var res = await Client().SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) throw new RemoteError($"{agent.Name} answered HTTP {(int)res.StatusCode}.");
        var body = await res.Content.ReadFromJsonAsync<JsonObject>(ct) ?? throw new RemoteError($"{agent.Name} sent an empty answer.");
        if (body["error"] is JsonObject err)
            throw new RemoteError($"{agent.Name} refused: {err["message"]} ({err["code"]}).");
        return body["result"];
    }
}
