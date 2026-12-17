using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;

namespace Anchorbase.Api.Mcp;

/// <summary>
/// The agent front door. Each MCP session is one project key, so an agent sees only what its
/// grants allow, and its writes go through the same approval gate as every other write.
/// There is deliberately no approve tool: deciding a proposal needs a person with an owner key.
/// </summary>
public static class AnchorMcp
{
    public const string Instructions =
        "Anchorbase is a backend whose main users are agents. Your key belongs to one project and its grants " +
        "decide what you can read and change. Start with list_collections to see the data model. Every write " +
        "goes through submit_change with a reason; depending on your grants it is applied at once or held as " +
        "a proposal for a person to approve. You cannot approve proposals. Pass baseVersion when updating so " +
        "you never overwrite a change you have not seen; a conflict returns the current record. For totals, averages " +
        "and counts use list_gold and read_gold: gold tables are kept up to date from the audit log and name the " +
        "exact entry they are built to. To find rows by meaning, use semantic_search on a table with a vector field. " +
        "Streams are Kafka-style topics of messages: list_topics shows those you can use (every table is one too, " +
        "table.<name>, carrying its changes). publish_message adds to a topic (held for approval if your grant says so); " +
        "consume reads a topic as a consumer group and remembers where you got to, so each call returns what is new.";

    public static readonly IReadOnlyList<Tool> Tools =
    [
        Tool("list_collections", "List collections you can read, with their fields and allowed values.", true,
            """{"type":"object","properties":{}}"""),
        Tool("query_records", "List live records in a collection, optionally filtered by exact field values.", true,
            """
            {"type":"object","properties":{
              "collection":{"type":"string"},
              "filter":{"type":"object","description":"Field name to exact value, e.g. {\"status\":\"in_review\"}."},
              "limit":{"type":"integer","default":50}},
             "required":["collection"]}
            """),
        Tool("get_record", "Get one record, now or as it stood at an earlier sequence number (asOf).", true,
            """
            {"type":"object","properties":{
              "collection":{"type":"string"},"id":{"type":"string"},"asOf":{"type":"integer"}},
             "required":["collection","id"]}
            """),
        Tool("get_record_history", "Every change to a record from the audit log: who, when, before and after.", true,
            """
            {"type":"object","properties":{"collection":{"type":"string"},"id":{"type":"string"}},
             "required":["collection","id"]}
            """),
        Tool("submit_change",
            "Create, update or delete a record. Update merges the fields you send; a null removes a field. " +
            "Returns status applied, pending_approval (with a proposal id), conflict, invalid or forbidden.", false,
            """
            {"type":"object","properties":{
              "collection":{"type":"string"},
              "operation":{"type":"string","enum":["create","update","delete"]},
              "id":{"type":"string","description":"Required for update and delete; optional for create."},
              "data":{"type":"object"},
              "baseVersion":{"type":"integer","description":"The version you read. Strongly recommended for update and delete."},
              "reason":{"type":"string","description":"Why you are making this change. Shown to the person who approves it."}},
             "required":["collection","operation","reason"]}
            """),
        Tool("list_my_proposals", "Your proposals and what happened to them.", true,
            """
            {"type":"object","properties":{"status":{"type":"string","enum":["pending","applied","rejected","conflicted"]}}}
            """),
        Tool("list_agents", "Other agents (Agent2Agent) this project can hand work to, with the skills each one offers.", true,
            """{"type":"object","properties":{}}"""),
        Tool("hand_off",
            "Hand a task to another agent over Agent2Agent. Depending on the project's settings it is sent at once " +
            "or waits for a person to approve. Returns the handoff with its status and, once sent, the remote task.", false,
            """
            {"type":"object","properties":{
              "agent":{"type":"string","description":"Name of a registered agent, from list_agents."},
              "text":{"type":"string","description":"What you want the other agent to do."},
              "data":{"type":"object","description":"Structured input for the other agent, if it takes any."},
              "reason":{"type":"string","description":"Why you are handing this off. Shown to the person who approves it."}},
             "required":["agent","reason"]}
            """),
        Tool("get_handoff", "Check a handoff you made: its status and the other agent's latest answer.", true,
            """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
        Tool("list_gold", "List gold tables you can read: ready-made aggregates (counts, sums, averages, min, max by group) kept up to date from the audit log. Prefer them to adding up records yourself.", true,
            """{"type":"object","properties":{}}"""),
        Tool("read_gold", "Read a gold table's rows. Each answer says which audit entry it is built to, so you can cite exactly what a figure is based on.", true,
            """
            {"type":"object","properties":{
              "name":{"type":"string"},
              "filter":{"type":"object","description":"Group field to exact value, e.g. {\"status\":\"overdue\"}."},
              "order":{"type":"string","description":"A column, optionally .desc, e.g. average_value.desc."},
              "limit":{"type":"integer","default":100}},
             "required":["name"]}
            """),
        Tool("semantic_search", "Find the rows most similar to a piece of text (or a vector), using a table's vector field. Results come closest first, with a score; filter narrows them by exact field values first.", true,
            """
            {"type":"object","properties":{
              "collection":{"type":"string"},
              "text":{"type":"string","description":"What to look for, in words."},
              "vector":{"type":"array","items":{"type":"number"},"description":"Or a vector of the field's size."},
              "field":{"type":"string","description":"The vector field, when the table has more than one."},
              "filter":{"type":"object","description":"Field name to exact value."},
              "limit":{"type":"integer","default":10}},
             "required":["collection"]}
            """),
        Tool("verify_gold", "Rebuild a gold table from the audit chain and compare: proof its figures match the recorded changes.", true,
            """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}"""),
        Tool("schedule_job",
            "Run a function later, at a time, or now in the background, with retries. Returns status queued (with the job) " +
            "or pending_approval (with a proposal id) when your grant on function:<name> needs a person to approve.", false,
            """
            {"type":"object","properties":{
              "function":{"type":"string"},
              "payload":{"description":"What the function gets as its request body: any JSON."},
              "delaySeconds":{"type":"integer","description":"Run this many seconds from now."},
              "runAt":{"type":"string","description":"Or run at this time (ISO 8601, e.g. 2026-12-24T09:00:00+13:00)."},
              "maxAttempts":{"type":"integer","description":"Tries in all, if it fails. Defaults to the function's own setting."},
              "key":{"type":"string","description":"A second job with the same key is not queued again: safe to retry the call."},
              "reason":{"type":"string","description":"Why. Shown to the person who approves it."}},
             "required":["function","reason"]}
            """),
        Tool("get_job", "Check a job you queued: its status, attempts and last error.", true,
            """{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}"""),
        Tool("list_topics", "List the stream topics you can read or publish to, including each table's change stream (table.<name>).", true,
            """{"type":"object","properties":{}}"""),
        Tool("publish_message",
            "Publish a message to a topic. Messages with the same key stay in order. Returns status published (with partition and " +
            "offset) or pending_approval (with a proposal id) when your grant needs a person to approve.", false,
            """
            {"type":"object","properties":{
              "topic":{"type":"string"},
              "key":{"type":"string","description":"Keeps related messages in order, e.g. an order id."},
              "value":{"description":"The message: any JSON."},
              "headers":{"type":"object","description":"Text headers, e.g. {\"source\":\"crm\"}."},
              "reason":{"type":"string","description":"Why you are publishing this. Shown to the person who approves it."}},
             "required":["topic","value","reason"]}
            """),
        Tool("read_topic", "Read a topic's messages from the start, from an offset, or the last few (from=tail). Does not remember where you got to: use consume for that.", true,
            """
            {"type":"object","properties":{
              "topic":{"type":"string"},
              "partition":{"type":"integer"},
              "offset":{"type":"integer","description":"Start here (with partition)."},
              "from":{"type":"string","enum":["earliest","latest","tail"],"default":"earliest"},
              "limit":{"type":"integer","default":50}},
             "required":["topic"]}
            """),
        Tool("consume",
            "Read what is new on topics as a consumer group. The group remembers where you got to: each call commits what the " +
            "previous call returned and gives you the next messages. A new group starts at the oldest message kept.", false,
            """
            {"type":"object","properties":{
              "group":{"type":"string","description":"Your group's name, e.g. invoice-agent. Other keys cannot use it."},
              "topics":{"type":"array","items":{"type":"string"}},
              "max":{"type":"integer","default":50}},
             "required":["group","topics"]}
            """),
    ];

    public static async Task<CallToolResult> CallAsync(string name, IDictionary<string, JsonElement>? args, IServiceProvider services, CancellationToken ct)
    {
        try
        {
            var http = services.GetRequiredService<IHttpContextAccessor>().HttpContext
                ?? throw new ApiError(401, "unauthorized", "No request context.");
            var access = await Access.ForProjectAsync(http, services.GetRequiredService<AnchorDb>(),
                services.GetRequiredService<IOptions<AnchorOptions>>().Value, http.GetPrincipal()?.ProjectId ?? "");
            var result = await ExecuteAsync(access.Principal, access.Project.Id, name, args, services, ct);
            var text = JsonSerializer.Serialize(result, Json.Web);
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = text }],
                IsError = text.StartsWith("{\"error\"", StringComparison.Ordinal),
            };
        }
        catch (ApiError e)
        {
            return new CallToolResult
            {
                Content = [new TextContentBlock { Text = JsonSerializer.Serialize(new { error = e.Code, message = e.Message }, Json.Web) }],
                IsError = true,
            };
        }
    }

    /// <summary>
    /// Runs one skill for a principal. Shared by MCP and Agent2Agent, so both front doors give an agent
    /// exactly the same powers. Throws <see cref="ApiError"/> for anything the caller got wrong.
    /// </summary>
    public static async Task<object> ExecuteAsync(
        Principal principal, string projectId, string name, IDictionary<string, JsonElement>? args,
        IServiceProvider services, CancellationToken ct)
    {
        var records = services.GetRequiredService<RecordService>();
        return name switch
            {
                "list_collections" => await services.GetRequiredService<AdminService>().ListCollectionsAsync(principal, projectId, ct),

                "query_records" => await Readable(principal, Str(args, "collection"), c =>
                    records.ListAsync(projectId, c, Filter(args), (int?)Long(args, "limit") ?? 50, ct)),

                "get_record" => await Readable(principal, Str(args, "collection"), async c =>
                    (object?)await records.GetAsync(projectId, c, Str(args, "id"), Long(args, "asOf"), ct)
                    ?? new { error = "not_found" }),

                "get_record_history" => await Readable(principal, Str(args, "collection"), c =>
                    records.HistoryAsync(projectId, c, Str(args, "id"), ct)),

                "submit_change" => Describe(await records.SubmitAsync(principal, projectId, new ChangeRequest(
                    Str(args, "collection"), Str(args, "operation"), OptStr(args, "id"), Obj(args, "data"),
                    Long(args, "baseVersion"), OptStr(args, "reason")), ct)),

                "list_my_proposals" => await services.GetRequiredService<ProposalService>()
                    .ListAsync(projectId, OptStr(args, "status"), principal.KeyId, ct),

                "list_agents" => await services.GetRequiredService<A2a.HandoffService>().ListAgentsAsync(projectId, ct),

                "hand_off" => await services.GetRequiredService<A2a.HandoffService>().RequestAsync(
                    principal, projectId, Str(args, "agent"), OptStr(args, "text"), Obj(args, "data"), OptStr(args, "reason"), ct),

                "get_handoff" => await services.GetRequiredService<A2a.HandoffService>().GetAsync(
                    principal, projectId, Str(args, "id"), ct),

                "list_gold" => await services.GetRequiredService<Gold.GoldService>().ListAsync(principal, projectId, ct),

                "read_gold" => await services.GetRequiredService<Gold.GoldService>().ReadAsync(principal, projectId, Str(args, "name"),
                    Filter(args), OptStr(args, "order"), (int?)Long(args, "limit") ?? 100, refresh: true, ct),

                "semantic_search" => await services.GetRequiredService<Vectors.VectorService>().SearchAsync(principal, projectId, Str(args, "collection"),
                    new Vectors.SearchRequest(OptStr(args, "text"), Floats(args, "vector"), OptStr(args, "field"), (int?)Long(args, "limit"), Filter(args), null), ct),

                "verify_gold" => await services.GetRequiredService<Gold.GoldService>().VerifyAsync(principal, projectId, Str(args, "name"), ct),

                "schedule_job" => await services.GetRequiredService<Functions.JobService>().EnqueueAsync(principal, projectId, new Functions.JobBody(
                    Str(args, "function"), Node(args, "payload"),
                    OptStr(args, "runAt") is { } at ? DateTime.Parse(at, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal) : null,
                    (int?)Long(args, "delaySeconds"), (int?)Long(args, "maxAttempts"), OptStr(args, "key"), OptStr(args, "reason")), ct),

                "get_job" => await services.GetRequiredService<Functions.JobService>().GetAsync(principal, projectId, Str(args, "id"), ct),

                "list_topics" => await services.GetRequiredService<Streams.StreamService>().ListAsync(principal, projectId, ct),

                "publish_message" => await services.GetRequiredService<Streams.StreamService>().PublishAsync(principal, projectId, Str(args, "topic"),
                    [new Streams.PublishItem(OptStr(args, "key"), Node(args, "value"), null,
                        Obj(args, "headers")?.Where(h => h.Value is not null).ToDictionary(h => h.Key, h => h.Value!.ToString()), null)],
                    OptStr(args, "reason"), ct),

                "read_topic" => await services.GetRequiredService<Streams.StreamService>().ReadAsync(principal, projectId, Str(args, "topic"),
                    (int?)Long(args, "partition"), Long(args, "offset"), OptStr(args, "from"), null, (int?)Long(args, "limit") ?? 50, 0, ct),

                // One member per key: an agent's calls carry on from each other, and a second copy of it shares the work.
                "consume" => await services.GetRequiredService<Streams.ConsumerGroups>().PollAsync(principal, projectId, Str(args, "group"),
                    new Streams.PollBody(Strings(args, "topics"), "mcp:" + principal.KeyId, principal.Name, (int?)Long(args, "max") ?? 50, 0, "earliest", "auto", 300), ct),

                _ => throw new ApiError(404, "unknown_tool", $"No tool '{name}'."),
            };
    }

    private static object Describe(WriteOutcome outcome) => outcome switch
    {
        WriteOutcome.Applied a => new { status = outcome.Status, record = a.Record },
        WriteOutcome.Pending p => new { status = outcome.Status, proposal = p.Proposal, note = "A person must approve this before it takes effect." },
        WriteOutcome.Conflict c => new { status = outcome.Status, message = c.Message, current = c.Current },
        WriteOutcome.Invalid i => new { status = outcome.Status, errors = i.Errors },
        WriteOutcome.Forbidden f => new { status = outcome.Status, message = f.Message },
        WriteOutcome.NotFound n => new { status = outcome.Status, message = n.Message },
        _ => new { status = outcome.Status },
    };

    private static async Task<object> Readable<T>(Principal principal, string collection, Func<string, Task<T>> read)
    {
        if (!principal.CanRead(collection)) throw new ApiError(403, "forbidden", $"This key may not read '{collection}'.");
        return (await read(collection))!;
    }

    private static Tool Tool(string name, string description, bool readOnly, string schema) => new()
    {
        Name = name,
        Description = description,
        InputSchema = JsonSerializer.Deserialize<JsonElement>(schema),
        Annotations = new ToolAnnotations { ReadOnlyHint = readOnly, DestructiveHint = !readOnly },
    };

    private static string? OptStr(IDictionary<string, JsonElement>? args, string key)
    {
        if (args is null || !args.TryGetValue(key, out var v) || v.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return null;
        var s = v.ValueKind == JsonValueKind.String ? v.GetString() : v.ToString();
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static string Str(IDictionary<string, JsonElement>? args, string key) =>
        OptStr(args, key) ?? throw new ApiError(422, "invalid", $"'{key}' is required.");

    private static long? Long(IDictionary<string, JsonElement>? args, string key)
    {
        if (args is null || !args.TryGetValue(key, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n)) return n;
        return v.ValueKind == JsonValueKind.String && long.TryParse(v.GetString(), out var s) ? s : null;
    }

    /// <summary>Some clients send nested objects as JSON strings; accept both.</summary>
    private static JsonObject? Obj(IDictionary<string, JsonElement>? args, string key)
    {
        if (args is null || !args.TryGetValue(key, out var v)) return null;
        if (v.ValueKind == JsonValueKind.Object) return JsonNode.Parse(v.GetRawText()) as JsonObject;
        if (v.ValueKind == JsonValueKind.String)
        {
            try { return JsonNode.Parse(v.GetString() ?? "") as JsonObject; }
            catch (JsonException) { throw new ApiError(422, "invalid", $"'{key}' must be an object."); }
        }

        return null;
    }

    private static JsonNode? Node(IDictionary<string, JsonElement>? args, string key) =>
        args is not null && args.TryGetValue(key, out var v) && v.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null) ? JsonNode.Parse(v.GetRawText()) : null;

    private static string[] Strings(IDictionary<string, JsonElement>? args, string key) =>
        args is not null && args.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.ToString()).ToArray()
            : OptStr(args, key) is { } one ? [one] : [];

    private static float[]? Floats(IDictionary<string, JsonElement>? args, string name) =>
        args is not null && args.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetSingle()).ToArray()
            : null;

    private static Dictionary<string, string> Filter(IDictionary<string, JsonElement>? args)
    {
        var filter = Obj(args, "filter");
        if (filter is null) return [];
        return filter.Where(kv => kv.Value is not null).ToDictionary(
            kv => kv.Key,
            kv => kv.Value!.GetValueKind() == JsonValueKind.String ? kv.Value.GetValue<string>() : kv.Value.ToJsonString());
    }
}
