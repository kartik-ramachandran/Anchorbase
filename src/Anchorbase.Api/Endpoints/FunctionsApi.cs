using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Functions;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>Edge functions and their schedules: defining them (project admins), and calling them at their address.</summary>
public static class FunctionsApi
{
    public sealed record TestBody(string? Method, string? Path, Dictionary<string, string>? Query, Dictionary<string, string>? Headers, JsonNode? Body, string? Code, string? Language = null);

    public sealed record SecretBody(string? Value);

    private static readonly HashSet<string> Passed = new(StringComparer.OrdinalIgnoreCase)
    {
        "content-type", "cache-control", "location", "etag", "last-modified", "content-disposition", "access-control-allow-origin",
    };

    public static void MapFunctions(this WebApplication app)
    {
        var p = app.MapGroup("/v1/projects/{projectId}");

        Task<ProjectAccess> Access(HttpContext http, string projectId) =>
            Security.Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId);

        p.MapGet("/functions", async (string projectId, HttpContext http, FunctionService fns, CancellationToken ct) =>
            Results.Ok(await fns.ListAsync((await Access(http, projectId)).Principal, projectId, ct)));

        p.MapPost("/functions", async (string projectId, FunctionBody body, HttpContext http, FunctionService fns, CancellationToken ct) =>
            Results.Json(await fns.CreateAsync((await Access(http, projectId)).Principal, projectId, body, ct), statusCode: 201));

        p.MapGet("/functions/{name}", async (string projectId, string name, HttpContext http, FunctionService fns, CancellationToken ct) =>
            Results.Ok(await fns.GetAsync((await Access(http, projectId)).Principal, projectId, name, ct)));

        p.MapPatch("/functions/{name}", async (string projectId, string name, FunctionBody body, HttpContext http, FunctionService fns, CancellationToken ct) =>
            Results.Ok(await fns.UpdateAsync((await Access(http, projectId)).Principal, projectId, name, body, ct)));

        p.MapDelete("/functions/{name}", async (string projectId, string name, HttpContext http, FunctionService fns, CancellationToken ct) =>
        {
            await fns.DeleteAsync((await Access(http, projectId)).Principal, projectId, name, ct);
            return Results.NoContent();
        });

        p.MapGet("/functions/{name}/runs", async (string projectId, string name, HttpContext http, FunctionService fns, CancellationToken ct) =>
            Results.Ok(await fns.RunsAsync((await Access(http, projectId)).Principal, projectId, name, ct)));

        // A run from the studio, with a made-up request (and, to try a draft, code not saved yet).
        p.MapPost("/functions/{name}/test", async (string projectId, string name, TestBody body, HttpContext http, FunctionService fns, CancellationToken ct) =>
        {
            var a = await Access(http, projectId);
            var text = body.Body switch { null => null, JsonValue v when v.TryGetValue(out string? s) => s, var node => node.ToJsonString() };
            var request = new FunctionRequest((body.Method ?? "POST").ToUpperInvariant(), body.Path ?? "/", body.Query ?? [], body.Headers ?? [], text, "studio");
            var (result, run) = await fns.TestAsync(a.Principal, projectId, name, request, body.Code, ct, body.Language);
            return Results.Ok(new { run, result.Status, result.StatusCode, result.Headers, result.Body, result.Logs, result.Error, result.Ms });
        });

        // Jobs: run a function later, at a time, or now in the background, with retries.
        p.MapPost("/jobs", async (string projectId, JobBody body, HttpContext http, JobService jobs, CancellationToken ct) =>
        {
            var result = await jobs.EnqueueAsync((await Access(http, projectId)).Principal, projectId, body, ct);
            return Results.Json(result, statusCode: result.Status == "pending_approval" ? 202 : 201);
        });

        p.MapGet("/jobs", async (string projectId, string? function, string? status, int? limit, HttpContext http, JobService jobs, CancellationToken ct) =>
            Results.Ok(await jobs.ListAsync((await Access(http, projectId)).Principal, projectId, function, status, limit ?? 100, ct)));

        p.MapGet("/jobs/{id}", async (string projectId, string id, HttpContext http, JobService jobs, CancellationToken ct) =>
            Results.Ok(await jobs.GetAsync((await Access(http, projectId)).Principal, projectId, id, ct)));

        p.MapPost("/jobs/{id}/retry", async (string projectId, string id, HttpContext http, JobService jobs, CancellationToken ct) =>
            Results.Ok(await jobs.RetryAsync((await Access(http, projectId)).Principal, projectId, id, ct)));

        p.MapPost("/jobs/{id}/cancel", async (string projectId, string id, HttpContext http, JobService jobs, CancellationToken ct) =>
            Results.Ok(await jobs.CancelAsync((await Access(http, projectId)).Principal, projectId, id, ct)));

        p.MapGet("/function-secrets", async (string projectId, HttpContext http, FunctionService fns, CancellationToken ct) =>
            Results.Ok(await fns.SecretsAsync((await Access(http, projectId)).Principal, projectId, ct)));

        p.MapPut("/function-secrets/{name}", async (string projectId, string name, SecretBody body, HttpContext http, FunctionService fns, CancellationToken ct) =>
        {
            await fns.SetSecretAsync((await Access(http, projectId)).Principal, projectId, name, body.Value, ct);
            return Results.NoContent();
        });

        p.MapDelete("/function-secrets/{name}", async (string projectId, string name, HttpContext http, FunctionService fns, CancellationToken ct) =>
        {
            await fns.RemoveSecretAsync((await Access(http, projectId)).Principal, projectId, name, ct);
            return Results.NoContent();
        });

        // The function's own address: any method, and any path after it.
        async Task<IResult> Invoke(string projectId, string name, string? rest, HttpContext http, FunctionService fns, CancellationToken ct)
        {
            // A key is optional here: public functions take calls without one.
            // A key, or a studio session (which always sends the studio header, so other sites cannot ride on its cookie).
            var signedIn = http.Request.Headers.Authorization.Count > 0 || http.Request.Headers.ContainsKey("X-Anchorbase-Studio");
            Principal? caller = signedIn ? (await Access(http, projectId)).Principal : null;
            string? body = null;
            if (http.Request.ContentLength is > 0 || http.Request.Headers.TransferEncoding.Count > 0)
            {
                using var reader = new StreamReader(http.Request.Body);
                var buffer = new char[1024 * 1024 + 1];
                var read = await reader.ReadBlockAsync(buffer, ct);
                if (read > 1024 * 1024) throw new ApiError(413, "too_large", "A function takes at most 1 MB of body.");
                body = new string(buffer, 0, read);
            }

            var request = new FunctionRequest(http.Request.Method, "/" + (rest ?? ""),
                http.Request.Query.ToDictionary(q => q.Key, q => q.Value.ToString()),
                http.Request.Headers.Where(h => !string.Equals(h.Key, "Authorization", StringComparison.OrdinalIgnoreCase) && !string.Equals(h.Key, "Cookie", StringComparison.OrdinalIgnoreCase))
                    .ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value.ToString()),
                body, "request");
            var result = await fns.InvokeAsync(projectId, name, caller, request, ct);
            if (result.Error is not null) return Results.Json(new { error = result.Status == "timeout" ? "timeout" : "function_error", message = result.Error }, statusCode: result.StatusCode);
            foreach (var (k, v) in result.Headers.Where(h => Passed.Contains(h.Key) || h.Key.StartsWith("x-", StringComparison.OrdinalIgnoreCase)))
            {
                if (!string.Equals(k, "content-type", StringComparison.OrdinalIgnoreCase)) http.Response.Headers[k] = v;
            }

            return Results.Text(result.Body, result.Headers.TryGetValue("content-type", out var type) ? type : "text/plain; charset=utf-8", System.Text.Encoding.UTF8, result.StatusCode);
        }

        string[] methods = ["GET", "POST", "PUT", "PATCH", "DELETE"];
        p.MapMethods("/functions/{name}/invoke", methods, (string projectId, string name, HttpContext http, FunctionService fns, CancellationToken ct) => Invoke(projectId, name, null, http, fns, ct));
        p.MapMethods("/functions/{name}/invoke/{**rest}", methods, (string projectId, string name, string rest, HttpContext http, FunctionService fns, CancellationToken ct) => Invoke(projectId, name, rest, http, fns, ct));
    }
}
