using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Assistant;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Octa, the studio's assistant: it reads with the person's rights and changes nothing without approval.</summary>
public sealed class AssistantTests
{
    /// <summary>A stand-in model that runs a fixed script of tool calls, so the tests check Octa's rules, not a model.</summary>
    private sealed class ScriptedModel : IChatModel
    {
        public Func<ToolRunner, CancellationToken, Task<string>> Script { get; set; } = (_, _) => Task.FromResult("Hello.");
        public string Label => "Scripted";
        public bool Local => true;
        public Task<string> AnswerAsync(string system, IReadOnlyList<ChatTurn> conversation, IReadOnlyList<ToolSpec> tools, ToolRunner runTool, CancellationToken ct) =>
            Script(runTool, ct);
    }

    private static async Task<TestHost.NewProject> ShopAsync(TestHost host)
    {
        var p = await host.CreateProjectAsync("Shop");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "customers", fields = new object[] { new { name = "full_name", type = "string", required = true }, new { name = "tier", type = "string" } },
        })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/customers/records", new { id = "c1", data = new { full_name = "Aroha", tier = "gold" } })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/customers/records", new { id = "c2", data = new { full_name = "Tama", tier = "silver" } })).EnsureSuccessStatusCode();
        return p;
    }

    private static Task<HttpResponseMessage> AskAsync(HttpClient c, string projectId, string text) =>
        c.PostAsJsonAsync($"/v1/projects/{projectId}/assistant/chat", new { messages = new[] { new { role = "user", content = text } } });

    [Fact]
    public async Task Octa_reads_the_project_and_its_changes_wait_for_a_person()
    {
        var model = new ScriptedModel();
        using var host = new TestHost { ExtraServices = s => s.AddSingleton<IChatModel>(model) };
        var p = await ShopAsync(host);

        var status = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/assistant")).Json();
        Assert.True(status["enabled"]!.GetValue<bool>());

        var seen = new List<JsonNode>();
        model.Script = async (run, ct) =>
        {
            seen.Add(JsonNode.Parse(await run("list_tables", [], ct))!);
            seen.Add(JsonNode.Parse(await run("query_rows", new JsonObject { ["table"] = "customers", ["filter"] = "tier=eq.gold" }, ct))!);
            seen.Add(JsonNode.Parse(await run("propose_row_change", new JsonObject
            {
                ["table"] = "customers", ["operation"] = "update", ["id"] = "c1", ["data"] = new JsonObject { ["tier"] = "platinum" }, ["reason"] = "Asked for in the chat.",
            }, ct))!);
            seen.Add(JsonNode.Parse(await run("propose_table", new JsonObject
            {
                ["name"] = "crm.tickets", ["fields"] = new JsonArray(new JsonObject { ["name"] = "subject", ["type"] = "string", ["required"] = true }),
            }, ct))!);
            seen.Add(JsonNode.Parse(await run("query_rows", new JsonObject { ["table"] = "nope" }, ct))!);
            await run("open_screen", new JsonObject { ["screen"] = "tables", ["table"] = "customers" }, ct);
            return "Aroha is gold. I proposed moving her to platinum and a tickets table; both wait for you.";
        };

        var res = await AskAsync(p.Owner, p.Id, "Move Aroha to platinum and add a tickets table");
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        var reply = await res.Json();
        Assert.Contains("platinum", reply["reply"]!.GetValue<string>());

        // It read what the person can read.
        Assert.Contains("customers", seen[0].ToJsonString());
        Assert.Equal(1, seen[1]["total"]!.GetValue<long>());
        Assert.Equal("c1", seen[1]["rows"]![0]!["id"]!.GetValue<string>());
        Assert.Contains("no table", seen[4]["error"]!.GetValue<string>());

        // The row change is a proposal from Octa, not applied.
        var actions = reply["actions"]!.AsArray();
        var proposal = actions.Single(a => a!["kind"]!.GetValue<string>() == "proposal")!;
        var proposalId = proposal["proposalId"]!.GetValue<string>();
        var row = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/customers/records/c1")).Json();
        Assert.Equal("gold", row["data"]!["tier"]!.GetValue<string>());
        var pending = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray();
        var listed = pending.Single(x => x!["id"]!.GetValue<string>() == proposalId)!;
        Assert.StartsWith("Octa for", listed["proposedByName"]!.GetValue<string>());

        // The schema change is only a card: nothing is created until the person approves it.
        var schema = actions.Single(a => a!["kind"]!.GetValue<string>() == "schema")!;
        Assert.Equal("POST", schema["method"]!.GetValue<string>());
        Assert.Equal("/collections", schema["path"]!.GetValue<string>());
        var tables = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections")).Json()).AsArray();
        Assert.DoesNotContain(tables, t => t!["name"]!.GetValue<string>() == "crm.tickets");
        Assert.Contains(actions, a => a!["kind"]!.GetValue<string>() == "open");

        // The person approves: the change applies, as theirs to approve.
        Assert.Equal(HttpStatusCode.OK, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/proposals/{proposalId}/approve", new { })).StatusCode);
        row = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/customers/records/c1")).Json();
        Assert.Equal("platinum", row["data"]!["tier"]!.GetValue<string>());
    }

    [Fact]
    public async Task Octa_is_for_people_and_reports_bad_tool_calls_to_the_model()
    {
        var model = new ScriptedModel();
        using var host = new TestHost { ExtraServices = s => s.AddSingleton<IChatModel>(model) };
        var p = await ShopAsync(host);

        // Agents use MCP or A2A, not Octa.
        var agent = await host.CreateAgentAsync(p, new { name = "bot", kind = "agent", grants = new[] { new { collection = "*", read = true, write = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await AskAsync(agent, p.Id, "hi")).StatusCode);

        // A conversation has to end with the person.
        var bad = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/assistant/chat", new { messages = new[] { new { role = "assistant", content = "hi" } } });
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);

        // A signed-in person can use it in their own project; a bad tool call comes back to the model as an error.
        var (browser, orgId) = await host.SignUpAsync("person@acme.test");
        var project = await (await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Theirs" })).Json();
        var projectId = project["id"]?.GetValue<string>() ?? project["project"]!["id"]!.GetValue<string>();
        string? schemaResult = null;
        model.Script = async (run, ct) =>
        {
            schemaResult = await run("propose_index", new JsonObject { ["table"] = "missing", ["fields"] = new JsonArray("a") }, ct);
            return "Done.";
        };
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(browser, projectId, "index it")).StatusCode);
        Assert.Contains("error", schemaResult!);
    }

    /// <summary>An OpenAI-style server: first asks for a tool, then answers using its result.</summary>
    private sealed class FakeOpenAi : HttpMessageHandler
    {
        public List<JsonObject> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
            Requests.Add(body);
            var hasToolResult = body["messages"]!.AsArray().Any(m => m!["role"]!.GetValue<string>() == "tool");
            var message = hasToolResult
                ? new JsonObject { ["role"] = "assistant", ["content"] = "You have 1 table: customers." }
                : new JsonObject
                {
                    ["role"] = "assistant", ["content"] = null,
                    ["tool_calls"] = new JsonArray(new JsonObject
                    {
                        ["id"] = "call_1", ["type"] = "function",
                        ["function"] = new JsonObject { ["name"] = "list_tables", ["arguments"] = "{}" },
                    }),
                };
            var answer = new JsonObject { ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message }) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToJsonString(), Encoding.UTF8, "application/json") };
        }
    }

    [Fact]
    public async Task An_OpenAI_style_model_gets_the_tools_and_their_results()
    {
        var fake = new FakeOpenAi();
        using var host = new TestHost
        {
            ExtraServices = s => s.AddHttpClient(OpenAiChatModel.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => fake),
        };
        host.Settings["Anchorbase:Assistant:Provider"] = "openai";
        host.Settings["Anchorbase:Assistant:Endpoint"] = "http://localhost:11434/v1";
        host.Settings["Anchorbase:Assistant:Model"] = "llama3.2:3b";
        var p = await ShopAsync(host);

        var status = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/assistant")).Json();
        Assert.Equal("Local · llama3.2:3b", status["model"]!.GetValue<string>());
        Assert.True(status["local"]!.GetValue<bool>());

        var reply = await (await AskAsync(p.Owner, p.Id, "What tables do I have?")).Json();
        Assert.Equal("You have 1 table: customers.", reply["reply"]!.GetValue<string>());
        Assert.Equal(2, fake.Requests.Count);
        Assert.Equal("llama3.2:3b", fake.Requests[0]["model"]!.GetValue<string>());
        Assert.Contains(fake.Requests[0]["tools"]!.AsArray(), t => t!["function"]!["name"]!.GetValue<string>() == "propose_row_change");
        var toolMessage = fake.Requests[1]["messages"]!.AsArray().Single(m => m!["role"]!.GetValue<string>() == "tool")!;
        Assert.Equal("call_1", toolMessage["tool_call_id"]!.GetValue<string>());
        Assert.Contains("customers", toolMessage["content"]!.GetValue<string>());
        Assert.Equal("system", fake.Requests[0]["messages"]![0]!["role"]!.GetValue<string>());
    }

    [Fact]
    public async Task Small_model_slips_are_forgiven_text_numbers_and_typed_out_calls()
    {
        // A tool call written out as text is recognised; prose and unknown tools are not.
        var typed = OpenAiChatModel.TypedCall("Here you go:\n```json\n{\"name\": \"get_row\", \"parameters\": {\"table\": \"orders\", \"id\": 7}}\n```", AssistantToolbox.Specs);
        Assert.Equal("get_row", typed!.Value.Name);
        Assert.Null(OpenAiChatModel.TypedCall("You have 3 tables.", AssistantToolbox.Specs));
        Assert.Null(OpenAiChatModel.TypedCall("{\"name\": \"drop_everything\", \"parameters\": {}}", AssistantToolbox.Specs));

        // "3" for an integer field and 7 for an id still make a valid proposal.
        var model = new ScriptedModel();
        using var host = new TestHost { ExtraServices = s => s.AddSingleton<IChatModel>(model) };
        var p = await host.CreateProjectAsync("Orders");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "orders", fields = new object[] { new { name = "qty", type = "integer", required = true }, new { name = "paid", type = "boolean" } },
        })).EnsureSuccessStatusCode();
        string? result = null;
        model.Script = async (run, ct) =>
        {
            result = await run("propose_row_change", new JsonObject
            {
                ["table"] = "orders", ["operation"] = "create", ["id"] = 7, ["data"] = new JsonObject { ["qty"] = "3", ["paid"] = "false" }, ["reason"] = "test",
            }, ct);
            return "Proposed.";
        };
        Assert.Equal(HttpStatusCode.OK, (await AskAsync(p.Owner, p.Id, "add an order")).StatusCode);
        Assert.Contains("waiting_for_approval", result!);
        var pending = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/proposals?status=pending")).Json()).AsArray().Single()!;
        Assert.Equal(3, pending["data"]!["qty"]!.GetValue<int>());
        Assert.False(pending["data"]!["paid"]!.GetValue<bool>());
        Assert.Equal("7", pending["recordId"]!.GetValue<string>());
    }
}
