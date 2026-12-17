using Anchorbase.Api.Assistant;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>Octa, the studio's assistant: whether it is on, and the chat itself. For people; agents use MCP or A2A.</summary>
public static class AssistantApi
{
    public sealed record ChatBody(IReadOnlyList<ChatTurn>? Messages);

    public static void MapAssistant(this WebApplication app)
    {
        var p = app.MapGroup("/v1/projects/{projectId}/assistant");

        async Task<ProjectAccess> PersonAsync(HttpContext http, string projectId)
        {
            var a = await Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId);
            if (a.Principal.IsAgent) throw new ApiError(403, "forbidden", "Octa is for people in the studio. Agents work with the project over MCP or A2A.");
            return a;
        }

        p.MapGet("", async (string projectId, HttpContext http, AssistantService octa) =>
        {
            await PersonAsync(http, projectId);
            var model = octa.Model;
            return Results.Ok(new { enabled = model is not null, model = model?.Label, local = model?.Local ?? false });
        });

        p.MapPost("/chat", async (string projectId, ChatBody body, HttpContext http, AssistantService octa, CancellationToken ct) =>
        {
            var a = await PersonAsync(http, projectId);
            return Results.Ok(await octa.ChatAsync(a, body.Messages ?? [], ct));
        }).RequireRateLimiting("assistant");
    }
}
