using System.Net.Http.Headers;
using System.Text.Json.Nodes;

namespace Anchorbase.Cli.Tests;

/// <summary>Every command against a real server. Each test makes a project of its own.</summary>
public sealed class LiveTests
{
    private const string Schema = """
        {
          "version": 1,
          "tables": [
            {
              "name": "orders",
              "description": "Things people bought",
              "fields": [
                { "name": "customer", "type": "string", "required": true, "references": "customers" },
                { "name": "total", "type": "number" },
                { "name": "paid", "type": "boolean" },
                { "name": "placed", "type": "datetime" }
              ],
              "indexes": [ { "fields": ["customer"] } ]
            },
            {
              "name": "customers",
              "description": "People who buy",
              "fields": [
                { "name": "name", "type": "string", "required": true, "description": "Full name" },
                { "name": "credit_limit", "type": "number" },
                { "name": "visits", "type": "integer" },
                { "name": "status", "type": "string", "values": ["active", "on_hold", "closed"] }
              ],
              "indexes": [ { "fields": ["status", "credit_limit"] } ]
            }
          ]
        }
        """;

    private static async Task<Sandbox> WithSchemaAsync()
    {
        var box = new Sandbox();
        await box.NewProjectAsync();
        box.File("anchorbase.schema.json", Schema);
        (await box.Run("schema", "push")).Ok();
        return box;
    }

    [LiveFact]
    public async Task Login_saves_a_profile_and_status_shows_the_project()
    {
        using var box = new Sandbox();
        var (project, key) = await box.NewProjectAsync("Login test");

        var login = (await box.Run("login", "--url", Live.Url!, "--key", key, "--profile", "work")).Ok();
        Assert.Contains("Login test", login.Out);
        Assert.Contains(project, login.Out);

        var config = File.ReadAllText(Path.Combine(box.ConfigDir, "config.json"));
        Assert.Contains("\"current\": \"work\"", config);
        Assert.Contains(key, config);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(box.ConfigDir, "config.json")));

        var profiles = (await box.Run("profiles")).Ok();
        Assert.Contains("work", profiles.Out);
        Assert.Contains("test", profiles.Out);
        Assert.DoesNotContain(key, profiles.Out); // Only the start of a key is ever shown.

        var status = (await box.Run("status")).Ok();
        Assert.Contains("Login test", status.Out);
        Assert.Contains("(ok)", status.Out);

        var json = (await box.Run("status", "--json")).Ok().Json;
        Assert.Equal(project, (string?)json["overview"]!["project"]!["id"]);

        (await box.Run("profiles", "use", "test")).Ok();
        (await box.Run("profiles", "remove", "work")).Ok();
        Assert.DoesNotContain("work", (await box.Run("profiles")).Ok().Out);
    }

    [LiveFact]
    public async Task A_wrong_key_is_refused_and_nothing_is_saved()
    {
        using var box = new Sandbox();
        var result = await box.Run("login", "--url", Live.Url!, "--key", "ab_not_a_real_key");
        Assert.Equal(1, result.Code);
        Assert.Contains("did not accept", result.Err);
        Assert.False(File.Exists(Path.Combine(box.ConfigDir, "config.json")));

        var noServer = await box.Run("login", "--url", "http://localhost:1", "--key", "x");
        Assert.Equal(1, noServer.Code);
        Assert.Contains("Could not reach", noServer.Err);
    }

    [LiveFact]
    public async Task Creating_a_project_needs_the_admin_key()
    {
        using var box = new Sandbox();
        await box.NewProjectAsync();
        var result = await box.Run("projects", "create", "Another"); // With the owner key of the profile.
        Assert.Equal(1, result.Code);
        Assert.Contains("admin key", result.Err);

        var human = (await box.Run("projects", "create", "Third", "--admin-key", Live.AdminKey!)).Ok();
        Assert.Contains("Owner key: ab_", human.Out);
        Assert.Contains("shown once", human.Out);
    }

    [LiveFact]
    public async Task Keys_from_the_environment_work_without_a_profile()
    {
        using var setup = new Sandbox();
        var (project, key) = await setup.NewProjectAsync("Env test");

        using var box = new Sandbox();
        box.Env["ANCHORBASE_URL"] = Live.Url!;
        box.Env["ANCHORBASE_KEY"] = key;
        var status = (await box.Run("status")).Ok();
        Assert.Contains(project, status.Out);
        Assert.Contains("No tables yet.", (await box.Run("tables", "list")).Ok().Out);
    }

    [LiveFact]
    public async Task Schema_push_creates_tables_fields_and_indexes_then_has_nothing_left_to_do()
    {
        using var box = new Sandbox();
        await box.NewProjectAsync();
        box.File("anchorbase.schema.json", Schema);

        var push = (await box.Run("schema", "push")).Ok();
        // customers first: orders refers to it.
        Assert.True(push.Out.IndexOf("create table customers", StringComparison.Ordinal) < push.Out.IndexOf("create table orders", StringComparison.Ordinal), push.Out);
        Assert.Contains("add index on customers (status, credit_limit)", push.Out);
        Assert.Contains("Done: 4 changes made.", push.Out);

        var again = (await box.Run("schema", "push")).Ok();
        Assert.Contains("already matches", again.Out);

        // What pull writes, push finds nothing to do with.
        (await box.Run("schema", "pull", "-o", "pulled.json")).Ok();
        var pulled = JsonNode.Parse(box.Read("pulled.json"))!;
        var customers = pulled["tables"]!.AsArray().Single(t => (string?)t!["name"] == "customers")!;
        Assert.Equal("People who buy", (string?)customers["description"]);
        Assert.Equal("Full name", (string?)customers["fields"]![0]!["description"]);
        Assert.Equal(["status", "credit_limit"], customers["indexes"]![0]!["fields"]!.AsArray().Select(f => (string)f!));
        Assert.Contains("already matches", (await box.Run("schema", "push", "pulled.json")).Ok().Out);

        var show = (await box.Run("tables", "show", "customers")).Ok();
        Assert.Contains("one of active, on_hold, closed", show.Out);
        var shown = (await box.Run("tables", "show", "orders", "--json")).Ok().Json;
        Assert.Equal("customers", (string?)shown["fields"]![0]!["references"]);
    }

    [LiveFact]
    public async Task Schema_push_adds_but_never_drops_unless_told_to()
    {
        using var box = await WithSchemaAsync();

        var changed = JsonNode.Parse(Schema)!;
        var customers = changed["tables"]![1]!;
        customers["fields"]!.AsArray().RemoveAt(2);                                  // visits: not in the file any more
        customers["fields"]!.AsArray().Add(new JsonObject { ["name"] = "email", ["type"] = "string" });
        customers["fields"]![1]!["type"] = "integer";                               // a change it reports, not makes
        customers["description"] = "Our buyers";
        changed["tables"]!.AsArray().RemoveAt(0);                                   // orders: not in the file any more
        box.File("next.json", changed.ToJsonString());

        var dry = (await box.Run("schema", "push", "next.json", "--dry-run")).Ok();
        Assert.Contains("+ add field customers.email (string)", dry.Out);
        Assert.Contains("~ describe table customers", dry.Out);
        Assert.Contains("Field customers.visits is not in the file: kept.", dry.Out);
        Assert.Contains("Table orders is not in the file: kept.", dry.Out);
        Assert.Contains("the type is number on the server, integer in the file", dry.Out);
        Assert.Contains("Dry run", dry.Out);
        Assert.DoesNotContain("email", (await box.Run("tables", "show", "customers")).Out); // The dry run changed nothing.

        (await box.Run("schema", "push", "next.json")).Ok();
        var tables = (await box.Run("tables", "list", "--json")).Ok().Json.AsArray();
        Assert.Equal(2, tables.Count);                                              // orders is still there
        var fields = tables.Single(t => (string?)t!["name"] == "customers")!["fields"]!.AsArray().Select(f => (string)f!["name"]!).ToList();
        Assert.Contains("visits", fields);
        Assert.Contains("email", fields);

        var drop = (await box.Run("schema", "push", "next.json", "--allow-drop")).Ok();
        Assert.Contains("- drop field customers.visits", drop.Out);
        Assert.Contains("- drop table orders", drop.Out);
        tables = (await box.Run("tables", "list", "--json")).Ok().Json.AsArray();
        Assert.Single(tables);
        Assert.DoesNotContain("visits", tables[0]!["fields"]!.ToJsonString());
    }

    [LiveFact]
    public async Task Schema_push_stops_at_the_first_error_and_exits_1()
    {
        using var box = await WithSchemaAsync();
        (await box.Run("seed", box.File("c.json", """[{ "id": "c1", "name": "Ann" }]"""), "--table", "customers")).Ok();

        // A new required field cannot be added while rows lack it.
        var next = JsonNode.Parse(Schema)!;
        next["tables"]![1]!["fields"]!.AsArray().Add(new JsonObject { ["name"] = "tax_id", ["type"] = "string", ["required"] = true });
        box.File("next.json", next.ToJsonString());
        var result = await box.Run("schema", "push", "next.json");
        Assert.Equal(1, result.Code);
        Assert.Contains("add field customers.tax_id", result.Err);
        Assert.Contains("Stopped after 0 changes", result.Err);
    }

    [LiveFact]
    public async Task Rows_list_filters_orders_and_prints_json()
    {
        using var box = await WithSchemaAsync();
        box.File("customers.json", """
            [
              { "id": "c1", "name": "Ann", "credit_limit": 500, "status": "active" },
              { "id": "c2", "name": "Bo", "credit_limit": 9000, "status": "on_hold" },
              { "id": "c3", "name": "Cy", "credit_limit": 20000, "status": "active" }
            ]
            """);
        (await box.Run("seed", "customers.json", "--table", "customers")).Ok();

        var active = (await box.Run("rows", "list", "customers", "--filter", "status=eq.active", "--order", "credit_limit.desc")).Ok();
        Assert.Contains("Rows 1-2 of 2.", active.Out);
        Assert.True(active.Out.IndexOf("Cy", StringComparison.Ordinal) < active.Out.IndexOf("Ann", StringComparison.Ordinal));
        Assert.DoesNotContain("Bo", active.Out);

        var json = (await box.Run("rows", "list", "customers", "--filter", "status=eq.active&credit_limit=gte.1000", "--json")).Ok().Json.AsArray();
        Assert.Equal("c3", (string?)Assert.Single(json)!["id"]);

        var two = (await box.Run("rows", "list", "customers", "--filter", "credit_limit=gt.100", "--filter", "status=in.(active,on_hold)", "--limit", "1", "--order", "name.asc")).Ok();
        Assert.Contains("Rows 1-1 of 3.", two.Out);

        var missing = await box.Run("rows", "list", "nope");
        Assert.Equal(1, missing.Code);
        var bad = await box.Run("rows", "list", "customers", "--filter", "nonsense");
        Assert.Equal(2, bad.Code);
    }

    [LiveFact]
    public async Task Seed_loads_json_in_batches_of_500_and_skips_or_updates_rows_already_there()
    {
        using var box = await WithSchemaAsync();
        var rows = new JsonArray();
        for (var i = 1; i <= 1201; i++)
            rows.Add(new JsonObject { ["id"] = $"c{i}", ["name"] = $"Customer {i}", ["visits"] = i });
        box.File("many.json", rows.ToJsonString());

        var first = (await box.Run("seed", "many.json", "--table", "customers")).Ok();
        var progress = first.Out.Split('\n').Where(l => l.StartsWith("customers: ", StringComparison.Ordinal)).ToList();
        Assert.Equal(3, progress.Count);
        Assert.StartsWith("customers: 500/1201 rows", progress[0]);
        Assert.StartsWith("customers: 1201/1201 rows (1201 added)", progress[2]);

        var count = (await box.Run("rows", "list", "customers", "--limit", "1")).Ok();
        Assert.Contains("of 1201.", count.Out);

        var again = (await box.Run("seed", "many.json", "--table", "customers", "--json")).Ok().Json;
        Assert.Equal(1201, (int?)again["conflict"]);

        box.File("change.json", """{ "rows": [ { "id": "c1", "name": "Renamed" } ] }""");
        var upsert = (await box.Run("seed", "change.json", "--table", "customers", "--upsert", "--json")).Ok().Json;
        Assert.Equal(1, (int?)upsert["updated"]);
        var c1 = (await box.Run("rows", "list", "customers", "--filter", "id=eq.c1", "--json")).Ok().Json.AsArray();
        Assert.Equal("Renamed", (string?)c1[0]!["data"]!["name"]);
        Assert.Equal(1, (int?)c1[0]!["data"]!["visits"]); // An update merges: other fields stay.

        box.File("bad.json", """[ { "name": "X", "status": "unknown" }, { "credit_limit": 1 } ]""");
        var bad = await box.Run("seed", "bad.json", "--table", "customers");
        Assert.Equal(1, bad.Code);
        Assert.Contains("Row 1: invalid", bad.Err);
        Assert.Contains("Row 2: invalid", bad.Err);
    }

    [LiveFact]
    public async Task Seed_reads_csv_and_turns_cells_into_each_fields_type()
    {
        using var box = await WithSchemaAsync();
        box.File("customers.csv", "id,name,credit_limit,visits,status\r\nk1,\"Kay, Ltd\",1500.5,3,active\r\nk2,\"Say \"\"hi\"\"\",,,\r\n");
        (await box.Run("seed", "customers.csv", "--table", "customers")).Ok();

        var rows = (await box.Run("rows", "list", "customers", "--order", "name.asc", "--json")).Ok().Json.AsArray();
        var k1 = rows.Single(r => (string?)r!["id"] == "k1")!["data"]!;
        Assert.Equal("Kay, Ltd", (string?)k1["name"]);
        Assert.Equal(1500.5, (double?)k1["credit_limit"]);
        Assert.Equal(3, (long?)k1["visits"]);
        var k2 = rows.Single(r => (string?)r!["id"] == "k2")!["data"]!.AsObject();
        Assert.Equal("Say \"hi\"", (string?)k2["name"]);
        Assert.False(k2.ContainsKey("credit_limit")); // Empty cells are left out.

        box.File("orders.csv", "customer,total,paid,placed\nk1,10,yes,2026-01-02T03:04:05Z\n");
        (await box.Run("seed", "orders.csv", "--table", "orders")).Ok();
        var order = (await box.Run("rows", "list", "orders", "--json")).Ok().Json.AsArray()[0]!["data"]!;
        Assert.True((bool?)order["paid"]);

        box.File("wrong.csv", "name,shoe_size\nA,9\n");
        var wrong = await box.Run("seed", "wrong.csv", "--table", "customers");
        Assert.Equal(1, wrong.Code);
        Assert.Contains("no field 'shoe_size'", wrong.Err);

        box.File("nan.csv", "name,visits\nA,many\n");
        Assert.Contains("'many' is not a integer", (await box.Run("seed", "nan.csv", "--table", "customers")).Err);

        var dry = (await box.Run("seed", "customers.csv", "--table", "customers", "--dry-run")).Ok();
        Assert.Contains("would load 2 rows into customers in 1 batch", dry.Out);
    }

    [LiveFact]
    public async Task Gen_types_writes_typescript_and_csharp()
    {
        using var box = await WithSchemaAsync();

        var ts = (await box.Run("gen", "types")).Ok().Out;
        Assert.Contains("export interface Customers {", ts);
        Assert.Contains("  name: string;", ts);
        Assert.Contains("  credit_limit?: number;", ts);
        Assert.Contains("  status?: \"active\" | \"on_hold\" | \"closed\";", ts);
        Assert.Contains("  paid?: boolean;", ts);
        Assert.Contains("  customers: Customers;", ts);
        Assert.Contains("/** Full name. */", ts);

        (await box.Run("gen", "types", "--lang", "cs", "--namespace", "Shop.Data", "-o", "gen/Tables.cs")).Ok();
        var cs = box.Read("gen/Tables.cs");
        Assert.Contains("namespace Shop.Data;", cs);
        Assert.Contains("public sealed record Customers", cs);
        Assert.Contains("[JsonPropertyName(\"credit_limit\")]", cs);
        Assert.Contains("public double? CreditLimit { get; init; }", cs);
        Assert.Contains("public long? Visits { get; init; }", cs);
        Assert.Contains("public required string Name { get; init; }", cs);
        Assert.Contains("public DateTimeOffset? Placed { get; init; }", cs);

        // From a file, without a server.
        using var offline = new Sandbox();
        offline.File("s.json", Schema);
        Assert.Contains("export interface Orders", (await offline.Run("gen", "types", "--from", "s.json")).Ok().Out);
        Assert.Equal(2, (await box.Run("gen", "types", "--lang", "go")).Code);
    }

    [LiveFact]
    public async Task Functions_deploy_creates_then_updates_only_what_changed_and_logs_show_runs()
    {
        using var box = new Sandbox();
        var (project, key) = await box.NewProjectAsync();
        box.File("functions/greet.js", "export default async (req, ctx) => {\n  console.log('hello from the cli test');\n  return { ok: true };\n};\n");
        box.File("functions/greet.json", """{ "description": "Says hello", "schedule": "0 9 * * 1-5", "timeZone": "UTC" }""");
        box.File("functions/answer.js", "export default async () => 42;\n");
        box.File("functions/README.md", "not a function");

        var dry = (await box.Run("functions", "deploy", "functions", "--dry-run")).Ok();
        Assert.Contains("would create  answer", dry.Out);
        Assert.Contains("No functions yet", (await box.Run("functions", "list")).Out);

        var deploy = (await box.Run("functions", "deploy", "functions")).Ok();
        Assert.Contains("created       greet", deploy.Out);
        Assert.Contains("Deployed 2 functions.", deploy.Out);

        var list = (await box.Run("functions", "list", "--json")).Ok().Json.AsArray();
        var greet = list.Single(f => (string?)f!["name"] == "greet")!;
        Assert.Equal("0 9 * * 1-5", (string?)greet["schedule"]);
        Assert.Equal("Says hello", (string?)greet["description"]);
        Assert.Contains("Weekdays at 9:00", (await box.Run("functions", "list")).Ok().Out);

        var same = (await box.Run("functions", "deploy", "functions")).Ok();
        Assert.Contains("unchanged     greet", same.Out);
        Assert.Contains("up to date", same.Out);

        box.File("functions/answer.js", "export default async () => 43;\n");
        var update = (await box.Run("functions", "deploy", "functions")).Ok();
        Assert.Contains("updated       answer", update.Out);
        Assert.Contains("unchanged     greet", update.Out);

        Assert.Contains("has not run yet", (await box.Run("functions", "logs", "greet")).Ok().Out);
        using (var http = new HttpClient())
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
            var invoke = await http.PostAsync($"{Live.Url!.TrimEnd('/')}/v1/projects/{project}/functions/greet/invoke", null);
            invoke.EnsureSuccessStatusCode();
        }
        var logs = (await box.Run("functions", "logs", "greet")).Ok();
        Assert.Contains("hello from the cli test", logs.Out);
        Assert.Contains("request  ok 200", logs.Out);
        var runs = (await box.Run("functions", "logs", "greet", "--json")).Ok().Json.AsArray();
        Assert.Single(runs);

        var missing = await box.Run("functions", "logs", "nope");
        Assert.Equal(1, missing.Code);
        Assert.Contains("No function 'nope'", missing.Err);

        box.File("bad/Upper.js", "export default async () => 1;");
        Assert.Equal(1, (await box.Run("functions", "deploy", "bad")).Code);
        box.File("bad2/ok.js", "export default async () => 1;");
        box.File("bad2/ok.json", """{ "cron": "* * * * *" }""");
        var unknown = await box.Run("functions", "deploy", "bad2");
        Assert.Equal(1, unknown.Code);
        Assert.Contains("unknown setting 'cron'", unknown.Err);
    }

    [LiveFact]
    public async Task Audit_verify_passes_on_an_intact_log()
    {
        using var box = await WithSchemaAsync();
        (await box.Run("seed", box.File("c.json", """[{ "name": "Ann" }]"""), "--table", "customers")).Ok();

        var verify = (await box.Run("audit", "verify")).Ok();
        Assert.Contains("The audit log is intact", verify.Out);
        Assert.Contains("Rows match the log: 1 checked.", verify.Out);
        Assert.True((bool?)(await box.Run("audit", "verify", "--json")).Ok().Json["valid"]);
    }

    [LiveFact]
    public async Task Tables_list_shows_row_counts()
    {
        using var box = await WithSchemaAsync();
        (await box.Run("seed", box.File("c.json", """[{ "name": "Ann" }, { "name": "Bo" }]"""), "--table", "customers")).Ok();
        var list = (await box.Run("tables", "list")).Ok();
        var line = list.Out.Split('\n').Single(l => l.StartsWith("customers", StringComparison.Ordinal));
        Assert.Matches(@"^customers\s+2\s+4\s+1\s+People who buy", line.TrimEnd());
        Assert.Equal(1, (await box.Run("tables", "show", "nope")).Code);
    }
}
