using System.Security.Cryptography;
using System.Text;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using GraphQL;
using GraphQL.SystemTextJson;
using GraphQL.Transport;
using GraphQL.Types;
using GraphQL.Validation;
using GraphQL.Validation.Complexity;
using GraphQL.Validation.Rules.Custom;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Graph;

/// <summary>
/// GraphQL over HTTP. <c>POST /graphql/v1</c> with a project key (the path Supabase uses), or
/// <c>POST /v1/projects/{id}/graphql</c> with a key or a signed-in session. Schemas are built from the project's
/// tables for what the caller may read, and cached until the tables or the caller's access change.
/// </summary>
public static class GraphApi
{
    // Fields are resolved one after another, not in parallel: resolvers share the request's database context,
    // which cannot run two queries at once.
    private static readonly DocumentExecuter Executer = new(
        new GraphQL.Execution.GraphQLDocumentBuilder(),
        new DocumentValidator(),
        new GraphQL.Execution.DefaultExecutionStrategySelector(
        [
            new GraphQL.Execution.ExecutionStrategyRegistration(GraphQL.Execution.SerialExecutionStrategy.Instance, GraphQLParser.AST.OperationType.Query),
            new GraphQL.Execution.ExecutionStrategyRegistration(GraphQL.Execution.SerialExecutionStrategy.Instance, GraphQLParser.AST.OperationType.Mutation),
        ]),
        []);
    private static readonly GraphQLSerializer Serializer = new();

    public static void MapGraphQL(this WebApplication app)
    {
        app.MapPost("/graphql/v1", async (HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, IMemoryCache cache) =>
        {
            var principal = http.GetPrincipal();
            if (principal?.ProjectId is null)
                throw new ApiError(401, "unauthorized", "Send a project key: 'Authorization: Bearer <key>'. Signed-in people use /v1/projects/{id}/graphql.");
            var access = await Access.ForProjectAsync(http, db, opt.Value, principal.ProjectId);
            await RunAsync(http, access, db, cache);
        });

        app.MapPost("/v1/projects/{projectId}/graphql", async (string projectId, HttpContext http, AnchorDb db, IOptions<AnchorOptions> opt, IMemoryCache cache) =>
        {
            var access = await Access.ForProjectAsync(http, db, opt.Value, projectId);
            await RunAsync(http, access, db, cache);
        });
    }

    private static async Task RunAsync(HttpContext http, ProjectAccess access, AnchorDb db, IMemoryCache cache)
    {
        var ct = http.RequestAborted;
        GraphQLRequest? request;
        try
        {
            request = await Serializer.ReadAsync<GraphQLRequest>(http.Request.Body, ct);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException)
        {
            throw new ApiError(400, "bad_request", $"Send JSON: {{\"query\": \"…\", \"variables\": {{…}}}}. {e.Message}");
        }

        if (string.IsNullOrWhiteSpace(request?.Query)) throw new ApiError(400, "bad_request", "The request has no query.");

        var result = await ExecuteAsync(access, db, cache, http.RequestServices, request.Query, request.Variables, request.OperationName, ct);
        http.Response.ContentType = "application/json; charset=utf-8";
        await Serializer.WriteAsync(http.Response.Body, result, ct);
    }

    /// <summary>A GraphQL query or mutation as JSON text ({ data, errors }): for MCP and Agent2Agent, whose agents ask in GraphQL to follow references.</summary>
    public static async Task<string> ExecuteToJsonAsync(ProjectAccess access, AnchorDb db, IMemoryCache cache, IServiceProvider services, string query,
        string? variablesJson, CancellationToken ct)
    {
        var variables = string.IsNullOrWhiteSpace(variablesJson) ? null : Serializer.Deserialize<Inputs>(variablesJson);
        var result = await ExecuteAsync(access, db, cache, services, query, variables, null, ct);
        return Serializer.Serialize(result);
    }

    private static async Task<ExecutionResult> ExecuteAsync(ProjectAccess access, AnchorDb db, IMemoryCache cache, IServiceProvider services, string query,
        Inputs? variables, string? operationName, CancellationToken ct)
    {
        var schema = await SchemaAsync(access, db, cache, ct);
        return await Executer.ExecuteAsync(o =>
        {
            o.Schema = schema;
            o.Query = query;
            o.OperationName = operationName;
            o.Variables = variables;
            o.UserContext = new Dictionary<string, object?> { ["anchorbase"] = new GraphContext(access.Principal, access.Project.Id, services) };
            o.RequestServices = services;
            o.CancellationToken = ct;
            // Guard against queries that are too deep or too big to answer cheaply.
            o.ValidationRules = DocumentValidator.CoreRules.Append(new ComplexityValidationRule(new ComplexityOptions { MaxDepth = 12, MaxComplexity = 50_000 }));
            o.UnhandledExceptionDelegate = c =>
            {
                var dev = services.GetRequiredService<IWebHostEnvironment>().IsDevelopment();
                c.ErrorMessage = c.OriginalException is ApiError e ? e.Message
                    : dev ? $"{c.OriginalException.GetType().Name}: {c.OriginalException.Message}"
                    : "Something went wrong answering this part of the query.";
                return Task.CompletedTask;
            };
        });
    }

    /// <summary>The schema for this project and this caller's access, cached by a fingerprint of both.</summary>
    private static async Task<ISchema> SchemaAsync(ProjectAccess access, AnchorDb db, IMemoryCache cache, CancellationToken ct)
    {
        var collections = await db.Collections.AsNoTracking().Where(c => c.ProjectId == access.Project.Id).ToListAsync(ct);
        var p = access.Principal;
        var fingerprint = new StringBuilder(access.Project.Id).Append('|').Append(p.Kind).Append('|').Append(p.ProjectRole)
            .Append('|').Append(p.IsOwner).Append('|').Append(Json.Write(p.Grants));
        foreach (var c in collections.OrderBy(c => c.Name, StringComparer.Ordinal))
            fingerprint.Append('|').Append(c.Name).Append(':').Append(c.FieldsJson).Append(':').Append(c.Description);
        var key = "graphql:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(fingerprint.ToString())));

        return (await cache.GetOrCreateAsync(key, entry =>
        {
            entry.SlidingExpiration = TimeSpan.FromMinutes(10);
            ISchema schema = GraphSchema.Build(collections, p);
            schema.Initialize();
            return Task.FromResult(schema);
        }))!;
    }
}
