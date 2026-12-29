using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Endpoints;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Assistant;

/// <summary>A tool Octa can call: its name, what it is for, and its arguments as JSON Schema.</summary>
public sealed record ToolSpec(string Name, string Description, JsonObject Schema);

/// <summary>
/// Something Octa put in front of the person. proposal: a row change waiting in Approvals (approve or reject it).
/// schema: a table, field or index to create, which runs with the person's own rights only when they approve it.
/// open: a button to a screen in the studio.
/// </summary>
public sealed record AssistantAction(
    string Kind, string Title, string? Detail = null, string? ProposalId = null,
    string? Method = null, string? Path = null, JsonNode? Body = null, string? Screen = null, string? Table = null);

/// <summary>
/// Octa's tools. Reading uses the person's own rights. Octa changes nothing itself: a row change becomes a proposal
/// from Octa (an agent acting for the person, so it goes through approval like any agent's), and a schema change
/// comes back as a card the person approves, which then runs as them. Both are in the audit log.
/// </summary>
public sealed partial class AssistantToolbox(
    AnchorDb db, AdminService admin, QueryService query, RecordService records, ProposalService proposals, IntegrityService integrity)
{
    public const int MaxRows = 25;

    public static readonly string[] Screens =
        ["home", "tables", "approvals", "storage", "realtime", "agents", "webhooks", "import", "layers", "audit", "graphql", "docs", "keys", "regions", "settings"];

    private static JsonObject Schema(string json) => JsonNode.Parse(json)!.AsObject();

    public static IReadOnlyList<ToolSpec> Specs { get; } =
    [
        new("project_overview", "Counts for this project: tables, rows, changes waiting for approval, audit entries, and its region.",
            Schema("""{"type":"object","properties":{},"additionalProperties":false}""")),
        new("list_tables", "Every table the person can read, with its fields (name:type, * = required), indexes and row count. Names can include a schema, like crm.customers; tables without one are in public.",
            Schema("""{"type":"object","properties":{"schema":{"type":"string","description":"Only tables in this schema, e.g. public or crm."}},"additionalProperties":false}""")),
        new("query_rows", "Read rows from a table, newest first unless ordered. Filters are PostgREST-style, like a query string: status=eq.paid&qty=gt.2&name=ilike.*smith*&id=in.(a,b). Order like order=total.desc. Returns at most 25 rows and the total count.",
            Schema("""{"type":"object","properties":{"table":{"type":"string"},"filter":{"type":"string","description":"PostgREST-style filters, e.g. tier=eq.gold&balance=gt.1000"},"order":{"type":"string","description":"e.g. balance.desc"},"limit":{"type":"integer","minimum":1,"maximum":25}},"required":["table"],"additionalProperties":false}""")),
        new("get_row", "One row by id, with its version.",
            Schema("""{"type":"object","properties":{"table":{"type":"string"},"id":{"type":"string"}},"required":["table","id"],"additionalProperties":false}""")),
        new("row_history", "The audit entries for one row, newest first: who changed it, when, before and after.",
            Schema("""{"type":"object","properties":{"table":{"type":"string"},"id":{"type":"string"}},"required":["table","id"],"additionalProperties":false}""")),
        new("recent_changes", "The newest audit log entries in the project (or one table): who did what, when.",
            Schema("""{"type":"object","properties":{"table":{"type":"string"},"limit":{"type":"integer","minimum":1,"maximum":20}},"additionalProperties":false}""")),
        new("check_audit", "Check the hash-chained audit log, and every row against it. Finds changes made outside Anchorbase.",
            Schema("""{"type":"object","properties":{},"additionalProperties":false}""")),
        new("list_approvals", "Changes agents have proposed that wait for a person (or, with status, decided ones).",
            Schema("""{"type":"object","properties":{"status":{"type":"string","enum":["pending","applied","rejected","conflicted"]}},"additionalProperties":false}""")),
        new("propose_row_change", "Propose creating, updating or deleting one row. Nothing changes until the person approves it in the chat (it also appears in Approvals). For update, send only the fields that change.",
            Schema("""{"type":"object","properties":{"table":{"type":"string"},"operation":{"type":"string","enum":["create","update","delete"]},"id":{"type":"string","description":"The row's id. Needed for update and delete; optional for create."},"data":{"type":"object","description":"Field values."},"reason":{"type":"string","description":"One sentence on why, shown to the person."}},"required":["table","operation","reason"],"additionalProperties":false}""")),
        new("propose_table", "Propose a new table. The person approves it before it is created. Field types: string, number, integer, boolean, date, datetime, json. Use schema.table to put it in a schema.",
            Schema("""{"type":"object","properties":{"name":{"type":"string","description":"lowercase_with_underscores, optionally schema.table"},"description":{"type":"string"},"fields":{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"},"type":{"type":"string","enum":["string","number","integer","boolean","date","datetime","json"]},"required":{"type":"boolean"},"values":{"type":"array","items":{"type":"string"},"description":"Allowed values, for a fixed list."},"references":{"type":"string","description":"Another table this field holds ids of."}},"required":["name","type"],"additionalProperties":false}}},"required":["name","fields"],"additionalProperties":false}""")),
        new("propose_field", "Propose adding a field to a table. The person approves it first.",
            Schema("""{"type":"object","properties":{"table":{"type":"string"},"name":{"type":"string"},"type":{"type":"string","enum":["string","number","integer","boolean","date","datetime","json"]},"required":{"type":"boolean"},"values":{"type":"array","items":{"type":"string"}}},"required":["table","name","type"],"additionalProperties":false}""")),
        new("propose_index", "Propose an index on one to four fields of a table, so filters on them stay fast. The person approves it first.",
            Schema("""{"type":"object","properties":{"table":{"type":"string"},"fields":{"type":"array","items":{"type":"string"},"minItems":1,"maxItems":4}},"required":["table","fields"],"additionalProperties":false}""")),
        new("open_screen", "Give the person a button that opens a screen in the studio, optionally a table in the Database screen.",
            Schema("""{"type":"object","properties":{"screen":{"type":"string","enum":["home","tables","approvals","storage","realtime","agents","webhooks","import","layers","audit","graphql","docs","keys","regions","settings"]},"table":{"type":"string"},"label":{"type":"string","description":"Button text, e.g. Open crm.customers"}},"required":["screen"],"additionalProperties":false}""")),
    ];

    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}(\\.[a-z][a-z0-9_]{0,62})?$")]
    private static partial Regex TableName();

    /// <summary>Octa, acting for this person: an agent that can read what they read and propose what they could change.</summary>
    public static Principal OctaFor(Principal person, string projectId)
    {
        IReadOnlyList<Grant> grants = person.IsOwner
            ? [new Grant("*", Read: true, Write: true, Delete: true, RequireApproval: true)]
            : person.Grants.Select(g => g with { RequireApproval = true }).ToList();
        return new Principal($"octa:{person.KeyId}", $"Octa for {person.Name}", PrincipalKind.Agent, projectId, grants);
    }

    /// <summary>Runs one tool call. Errors come back as text for the model to read, never as exceptions.</summary>
    public async Task<string> RunAsync(Principal person, string projectId, string name, JsonObject args, List<AssistantAction> actions, CancellationToken ct)
    {
        try
        {
            var result = name switch
            {
                "project_overview" => await OverviewAsync(person, projectId, ct),
                "list_tables" => await TablesAsync(person, projectId, Str(args, "schema"), ct),
                "query_rows" => await QueryAsync(person, projectId, args, ct),
                "get_row" => await RowAsync(person, projectId, Need(args, "table"), Need(args, "id"), ct),
                "row_history" => await HistoryAsync(person, projectId, Need(args, "table"), Need(args, "id"), ct),
                "recent_changes" => await RecentAsync(person, projectId, Str(args, "table"), Int(args, "limit") ?? 10, ct),
                "check_audit" => await CheckAsync(person, projectId, ct),
                "list_approvals" => await ApprovalsAsync(person, projectId, Str(args, "status") ?? "pending", ct),
                "propose_row_change" => await ProposeRowAsync(person, projectId, args, actions, ct),
                "propose_table" => ProposeTable(person, args, actions),
                "propose_field" => await ProposeFieldAsync(person, projectId, args, actions, ct),
                "propose_index" => await ProposeIndexAsync(person, projectId, args, actions, ct),
                "open_screen" => OpenScreen(args, actions),
                _ => new JsonObject { ["error"] = $"There is no tool called {name}." },
            };
            var text = result.ToJsonString();
            return text.Length <= 14000 ? text : text[..14000] + "…(cut short)";
        }
        catch (ApiError e) { return new JsonObject { ["error"] = e.Message }.ToJsonString(); }
        catch (ToolInputError e) { return new JsonObject { ["error"] = e.Message }.ToJsonString(); }
    }

    private sealed class ToolInputError(string message) : Exception(message);

    private static string? Str(JsonObject a, string key) => a[key] switch
    {
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0 ? s : null,
        JsonValue v => v.ToJsonString().Trim('"') is { Length: > 0 } t && t != "null" ? t : null, // Small models send ids as numbers.
        _ => null,
    };

    /// <summary>
    /// Values as the table's fields expect them: small models often send "4" for 4 or "true" for true. Only
    /// unambiguous conversions; anything else is left for the table's own checks to report.
    /// </summary>
    private static JsonObject Coerce(JsonObject data, CollectionDto table)
    {
        var fixedUp = new JsonObject();
        foreach (var (key, value) in data)
        {
            var field = table.Fields.FirstOrDefault(f => f.Name == key);
            JsonNode? v = value?.DeepClone();
            if (field is not null && value is JsonValue jv && jv.TryGetValue<string>(out var text))
            {
                var t = text.Trim();
                v = field.Type switch
                {
                    "integer" when long.TryParse(t, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var l) => JsonValue.Create(l),
                    "number" when decimal.TryParse(t, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var d) => JsonValue.Create(d),
                    "boolean" when bool.TryParse(t, out var b) => JsonValue.Create(b),
                    _ => v,
                };
            }
            fixedUp[key] = v;
        }
        return fixedUp;
    }
    private static string Need(JsonObject a, string key) => Str(a, key) ?? throw new ToolInputError($"'{key}' is needed.");
    private static int? Int(JsonObject a, string key) => a[key] is JsonValue v ? v.TryGetValue<int>(out var i) ? i : v.TryGetValue<double>(out var d) ? (int)d : v.TryGetValue<string>(out var s) && int.TryParse(s, out var p) ? p : null : null;

    private async Task<CollectionDto> TableAsync(Principal person, string projectId, string table, CancellationToken ct)
    {
        var all = await admin.ListCollectionsAsync(person, projectId, ct);
        return all.FirstOrDefault(c => c.Name == table)
               ?? all.FirstOrDefault(c => c.Name.EndsWith("." + table, StringComparison.Ordinal))
               ?? throw new ToolInputError($"There is no table '{table}' that this person can read. Call list_tables to see them.");
    }

    private static JsonObject RowJson(RecordDto r) => new()
    {
        ["id"] = r.Id, ["version"] = r.Version, ["updated"] = r.UpdatedAt.ToString("u"), ["data"] = r.Data?.DeepClone(),
    };

    // ---------------------------------------------------------------- Reading

    private async Task<JsonObject> OverviewAsync(Principal person, string projectId, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().SingleAsync(p => p.Id == projectId, ct);
        var tables = await admin.ListCollectionsAsync(person, projectId, ct);
        return new JsonObject
        {
            ["project"] = project.Name,
            ["region"] = project.Region,
            ["tables"] = tables.Count,
            ["rows"] = await db.Records.CountAsync(r => r.ProjectId == projectId && !r.Deleted, ct),
            ["waiting_for_approval"] = await db.Proposals.CountAsync(p => p.ProjectId == projectId && p.Status == ProposalStatus.Pending, ct),
            ["audit_entries"] = project.LastSeq,
        };
    }

    private async Task<JsonObject> TablesAsync(Principal person, string projectId, string? schema, CancellationToken ct)
    {
        var tables = (await admin.ListCollectionsAsync(person, projectId, ct))
            .Where(c => schema is null || (schema == "public" ? !c.Name.Contains('.') : c.Name.StartsWith(schema + ".", StringComparison.Ordinal)))
            .ToList();
        var names = tables.Select(t => t.Name).ToList();
        var counts = await db.Records.Where(r => r.ProjectId == projectId && !r.Deleted && names.Contains(r.Collection))
            .GroupBy(r => r.Collection).Select(g => new { g.Key, Rows = g.LongCount() }).ToDictionaryAsync(x => x.Key, x => x.Rows, ct);
        var list = new JsonArray();
        foreach (var t in tables)
        {
            list.Add(new JsonObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["rows"] = counts.GetValueOrDefault(t.Name),
                ["fields"] = new JsonArray(t.Fields.Select(f => (JsonNode)JsonValue.Create(
                    $"{f.Name}:{(f.Values is { Length: > 0 } v ? "enum(" + string.Join("|", v) + ")" : f.Type)}{(f.Required ? "*" : "")}{(f.References is { } r ? " -> " + r : "")}")!).ToArray()),
                ["indexes"] = new JsonArray(t.Indexes.Select(i => (JsonNode)JsonValue.Create(string.Join(",", i.Fields))!).ToArray()),
            });
        }
        return new JsonObject { ["tables"] = list };
    }

    private async Task<JsonObject> QueryAsync(Principal person, string projectId, JsonObject args, CancellationToken ct)
    {
        var table = await TableAsync(person, projectId, Need(args, "table"), ct);
        var qs = new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>(StringComparer.Ordinal);
        if (Str(args, "filter") is { } filter) foreach (var (k, v) in QueryHelpers.ParseQuery(filter.TrimStart('?'))) qs[k] = v;
        if (Str(args, "order") is { } order) qs["order"] = order.StartsWith("order=", StringComparison.Ordinal) ? order[6..] : order;
        var limit = Math.Clamp(Int(args, "limit") ?? 10, 1, MaxRows);
        qs["limit"] = limit.ToString();
        var parsed = RestQuery.Parse(new QueryCollection(qs), limit);
        var order2 = parsed.Order.Count > 0 ? parsed.Order : [new Sort(QueryService.SeqField, Descending: true)];
        var page = await query.RunAsync(person, projectId, new RecordQuery(table.Name, parsed.Where, order2, 0, Math.Min(parsed.Limit, MaxRows), Count: true), ct);
        return new JsonObject
        {
            ["table"] = table.Name,
            ["total"] = page.Total,
            ["shown"] = page.Rows.Count,
            ["rows"] = new JsonArray(page.Rows.Select(r => (JsonNode)RowJson(r)).ToArray()),
        };
    }

    private async Task<JsonObject> RowAsync(Principal person, string projectId, string tableName, string id, CancellationToken ct)
    {
        var table = await TableAsync(person, projectId, tableName, ct);
        var row = await records.GetAsync(projectId, table.Name, id, null, ct) ?? throw new ToolInputError($"No row '{id}' in {table.Name}.");
        return RowJson(row);
    }

    private static JsonObject AuditJson(AuditDto e) => new()
    {
        ["seq"] = e.Seq, ["at"] = e.At.ToString("u"), ["who"] = e.ActorName, ["kind"] = e.ActorKind, ["action"] = e.Action,
        ["table"] = e.Collection, ["row"] = e.RecordId, ["before"] = e.Before?.DeepClone(), ["after"] = e.After?.DeepClone(), ["detail"] = e.Detail,
    };

    private async Task<JsonObject> HistoryAsync(Principal person, string projectId, string tableName, string id, CancellationToken ct)
    {
        var table = await TableAsync(person, projectId, tableName, ct);
        var history = await records.HistoryAsync(projectId, table.Name, id, ct);
        return new JsonObject { ["entries"] = new JsonArray(history.OrderByDescending(e => e.Seq).Take(15).Select(e => (JsonNode)AuditJson(e)).ToArray()) };
    }

    private async Task<JsonObject> RecentAsync(Principal person, string projectId, string? tableName, int limit, CancellationToken ct)
    {
        if (!person.CanReadAudit) throw new ToolInputError("This person cannot read the whole audit log.");
        var table = tableName is null ? null : (await TableAsync(person, projectId, tableName, ct)).Name;
        var entries = await db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == projectId && (table == null || e.Collection == table))
            .OrderByDescending(e => e.Seq).Take(Math.Clamp(limit, 1, 20)).ToListAsync(ct);
        return new JsonObject { ["entries"] = new JsonArray(entries.Select(e => (JsonNode)AuditJson(AuditDto.From(e))).ToArray()) };
    }

    private async Task<JsonObject> CheckAsync(Principal person, string projectId, CancellationToken ct)
    {
        if (!person.CanReadAudit) throw new ToolInputError("This person cannot check the audit log.");
        var r = await integrity.CheckAsync(projectId, ct);
        return new JsonObject
        {
            ["valid"] = r.Valid,
            ["entries"] = r.Entries,
            ["broken_at"] = r.BrokenAtSeq,
            ["problem"] = r.Problem,
            ["rows_checked"] = r.Rows?.Checked,
            ["row_problems"] = r.Rows is null ? null : new JsonArray(r.Rows.Problems.Take(10)
                .Select(p => (JsonNode)new JsonObject { ["table"] = p.Collection, ["id"] = p.Id, ["problem"] = p.Problem }).ToArray()),
        };
    }

    private async Task<JsonObject> ApprovalsAsync(Principal person, string projectId, string status, CancellationToken ct)
    {
        var list = await proposals.ListAsync(person, projectId, status, person.CanApprove ? null : person.KeyId, ct);
        return new JsonObject
        {
            ["status"] = status,
            ["count"] = list.Count,
            ["proposals"] = new JsonArray(list.OrderByDescending(p => p.CreatedAt).Take(15).Select(p => (JsonNode)new JsonObject
            {
                ["id"] = p.Id, ["table"] = p.Collection, ["row"] = p.RecordId, ["operation"] = p.Operation, ["data"] = p.Data?.DeepClone(),
                ["reason"] = p.Reason, ["by"] = p.ProposedByName, ["at"] = p.CreatedAt.ToString("u"),
            }).ToArray()),
        };
    }

    // ---------------------------------------------------------------- Proposing

    private async Task<JsonObject> ProposeRowAsync(Principal person, string projectId, JsonObject args, List<AssistantAction> actions, CancellationToken ct)
    {
        var table = await TableAsync(person, projectId, Need(args, "table"), ct);
        var op = Need(args, "operation");
        var id = Str(args, "id");
        if (op is "update" or "delete" && id is null) throw new ToolInputError($"An {op} needs the row's id.");
        var data = args["data"] as JsonObject;
        if (op is "create" or "update" && (data is null || data.Count == 0)) throw new ToolInputError("Send the field values in data.");

        var octa = OctaFor(person, projectId);
        var reason = Str(args, "reason") ?? "Asked for in the chat.";
        var outcome = await records.SubmitAsync(octa, projectId,
            new ChangeRequest(table.Name, op, id, data is null ? null : Coerce(data, table), null, $"{reason} (proposed by Octa for {person.Name})"), ct);
        switch (outcome)
        {
            case WriteOutcome.Pending p:
                var verb = op switch { "create" => "Add a row to", "update" => "Change", _ => "Delete" };
                actions.Add(new AssistantAction("proposal",
                    op == "create" ? $"{verb} {table.Name}" : $"{verb} {table.Name} / {p.Proposal.RecordId}",
                    reason, ProposalId: p.Proposal.Id, Body: p.Proposal.Data?.DeepClone(), Table: table.Name));
                return new JsonObject
                {
                    ["status"] = "waiting_for_approval",
                    ["proposal"] = p.Proposal.Id,
                    ["note"] = "Shown to the person as a card to approve or reject. It is not applied yet.",
                };
            case WriteOutcome.Invalid i: return new JsonObject { ["error"] = "The change does not fit the table: " + string.Join(" ", i.Errors) };
            case WriteOutcome.Forbidden f: return new JsonObject { ["error"] = f.Message };
            case WriteOutcome.NotFound n: return new JsonObject { ["error"] = n.Message };
            case WriteOutcome.Conflict c: return new JsonObject { ["error"] = c.Message };
            default: return new JsonObject { ["error"] = "Unexpected: the change was applied without approval." };
        }
    }

    private static void NeedAdmin(Principal person)
    {
        if (!person.IsOwner) throw new ToolInputError("Only a project admin can change the schema; this person is not one.");
    }

    private static JsonObject ProposeTable(Principal person, JsonObject args, List<AssistantAction> actions)
    {
        NeedAdmin(person);
        var name = Need(args, "name");
        if (!TableName().IsMatch(name)) throw new ToolInputError("Table names are lowercase letters, digits and underscores, optionally schema.table.");
        if (args["fields"] is not JsonArray fields || fields.Count == 0) throw new ToolInputError("A table needs at least one field.");
        var body = new JsonObject { ["name"] = name, ["description"] = Str(args, "description"), ["fields"] = fields.DeepClone() };
        var summary = string.Join(", ", fields.OfType<JsonObject>().Select(f => $"{f["name"]}: {f["type"]}{(f["required"]?.GetValue<bool>() == true ? " (required)" : "")}"));
        actions.Add(new AssistantAction("schema", $"Create table {name}", summary, Method: "POST", Path: "/collections", Body: body, Table: name));
        return new JsonObject { ["status"] = "waiting_for_approval", ["note"] = "Shown to the person as a card. The table is created only if they approve." };
    }

    private async Task<JsonObject> ProposeFieldAsync(Principal person, string projectId, JsonObject args, List<AssistantAction> actions, CancellationToken ct)
    {
        NeedAdmin(person);
        var table = await TableAsync(person, projectId, Need(args, "table"), ct);
        var name = Need(args, "name");
        var type = Need(args, "type");
        if (table.Fields.Any(f => f.Name == name)) throw new ToolInputError($"{table.Name} already has a field '{name}'.");
        var body = new JsonObject { ["name"] = name, ["type"] = type, ["required"] = args["required"]?.DeepClone(), ["values"] = args["values"]?.DeepClone() };
        actions.Add(new AssistantAction("schema", $"Add {name} to {table.Name}", $"{name}: {type}{(args["required"]?.GetValue<bool>() == true ? " (required)" : "")}",
            Method: "POST", Path: $"/collections/{Uri.EscapeDataString(table.Name)}/fields", Body: body, Table: table.Name));
        return new JsonObject { ["status"] = "waiting_for_approval", ["note"] = "Shown to the person as a card. The field is added only if they approve." };
    }

    private async Task<JsonObject> ProposeIndexAsync(Principal person, string projectId, JsonObject args, List<AssistantAction> actions, CancellationToken ct)
    {
        NeedAdmin(person);
        var table = await TableAsync(person, projectId, Need(args, "table"), ct);
        var fields = (args["fields"] as JsonArray)?.Select(f => f?.GetValue<string>() ?? "").Where(f => f.Length > 0).ToList() ?? [];
        if (fields.Count is 0 or > 4) throw new ToolInputError("Index one to four fields.");
        if (fields.FirstOrDefault(f => table.Fields.All(x => x.Name != f)) is { } unknown) throw new ToolInputError($"{table.Name} has no field '{unknown}'.");
        if (table.Indexes.Any(i => i.Fields.SequenceEqual(fields))) throw new ToolInputError($"{table.Name} already has that index.");
        actions.Add(new AssistantAction("schema", $"Index {table.Name} on {string.Join(", ", fields)}", "Filters on these fields stay fast at any size; each write costs a little more.",
            Method: "POST", Path: $"/collections/{Uri.EscapeDataString(table.Name)}/indexes", Body: new JsonObject { ["fields"] = new JsonArray(fields.Select(f => (JsonNode)JsonValue.Create(f)!).ToArray()) }, Table: table.Name));
        return new JsonObject { ["status"] = "waiting_for_approval", ["note"] = "Shown to the person as a card. The index is built only if they approve." };
    }

    private static JsonObject OpenScreen(JsonObject args, List<AssistantAction> actions)
    {
        var screen = Need(args, "screen");
        if (!Screens.Contains(screen)) throw new ToolInputError($"Screens are: {string.Join(", ", Screens)}.");
        var table = Str(args, "table");
        var label = Str(args, "label") ?? (table is null ? $"Open {screen}" : $"Open {table}");
        actions.Add(new AssistantAction("open", label, Screen: screen, Table: table));
        return new JsonObject { ["status"] = "button shown" };
    }
}
