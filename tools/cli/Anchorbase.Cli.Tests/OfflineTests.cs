using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Anchorbase.Cli.Tests;

/// <summary>What needs no server: the command line, CSV, plans, types, dev, and a stub for a broken audit log.</summary>
public sealed class OfflineTests
{
    [Fact]
    public async Task Usage_errors_exit_2_and_help_exits_0()
    {
        using var box = new Sandbox();
        Assert.Equal(2, (await box.Run()).Code);
        Assert.Equal(2, (await box.Run("frobnicate")).Code);
        Assert.Equal(2, (await box.Run("tables")).Code);
        Assert.Equal(2, (await box.Run("tables", "drop")).Code);
        Assert.Equal(2, (await box.Run("login", "--url", "http://x")).Code);
        Assert.Equal(2, (await box.Run("rows", "list", "t", "--limit", "zero")).Code);
        Assert.Equal(2, (await box.Run("rows", "list", "t", "--colour", "red")).Code);
        Assert.Equal(2, (await box.Run("rows", "list", "t", "--limit")).Code);

        var help = (await box.Run("--help")).Ok();
        Assert.Contains("schema push", help.Out);
        Assert.Contains("--allow-drop", (await box.Run("schema", "--help")).Ok().Out);
        Assert.Contains("PostgREST", (await box.Run("help", "rows")).Ok().Out);
        Assert.Matches(@"^\d+\.\d+\.\d+", (await box.Run("--version")).Ok().Out);
    }

    [Fact]
    public async Task Commands_that_need_a_server_say_how_to_sign_in()
    {
        using var box = new Sandbox();
        var result = await box.Run("tables", "list");
        Assert.Equal(1, result.Code);
        Assert.Contains("anchorbase login", result.Err);
        Assert.Contains("No profiles yet", (await box.Run("profiles")).Ok().Out);
        Assert.Equal(1, (await box.Run("tables", "list", "--profile", "missing")).Code);
    }

    [Fact]
    public void Options_take_values_and_flags_do_not()
    {
        var args = new Args(["rows", "list", "t", "--filter", "a=eq.1", "--filter=b=gt.2", "--json", "-o", "out.txt", "--", "--literal"]);
        Assert.Equal("rows", args.NextWord());
        Assert.Equal("list", args.NextWord());
        Assert.Equal("t", args.NextWord());
        Assert.Equal(["a=eq.1", "b=gt.2"], args.Options("filter"));
        Assert.True(args.Flag("json"));
        Assert.Equal("out.txt", args.Option("output"));
        Assert.Equal("--literal", args.NextWord());
        args.Done();

        Assert.Throws<UsageException>(() => new Args(["--json=maybe"]));
        var unused = new Args(["x", "--extra", "1"]);
        unused.NextWord();
        Assert.Throws<UsageException>(unused.Done);
    }

    [Fact]
    public void Csv_handles_quotes_commas_and_line_breaks()
    {
        var rows = Csv.Parse("a,b,c\r\n\"x, y\",\"he said \"\"hi\"\"\",\r\n\"two\nlines\",2,3\n\n");
        Assert.Equal(3, rows.Count);
        Assert.Equal(["x, y", "he said \"hi\"", ""], rows[1]);
        Assert.Equal("two\nlines", rows[2][0]);
        Assert.Throws<CliException>(() => Csv.Parse("a\n\"open"));
    }

    [Fact]
    public void A_plan_creates_referenced_tables_first_and_matches_indexes_by_fields()
    {
        var file = new SchemaSpec
        {
            Tables =
            [
                new TableSpec { Name = "lines", Fields = [new FieldSpec { Name = "order", Type = "string", References = "orders" }] },
                new TableSpec { Name = "orders", Fields = [new FieldSpec { Name = "customer", Type = "string", References = "customers" }] },
                new TableSpec
                {
                    Name = "customers",
                    Fields = [new FieldSpec { Name = "name", Type = "string" }, new FieldSpec { Name = "status", Type = "string" }],
                    Indexes = [new IndexSpec { Fields = ["status"] }, new IndexSpec { Fields = ["name", "status"] }],
                },
            ],
        };
        var server = new SchemaSpec();
        var plan = Schema.Plan(file, server, allowDrop: false);
        var creates = plan.Steps.Where(s => s.Kind == StepKind.CreateTable).Select(s => s.Table).ToList();
        Assert.Equal(["customers", "orders", "lines"], creates);
        Assert.Equal(2, plan.Steps.Count(s => s.Kind == StepKind.AddIndex));

        // The server's index has its own name; the same fields mean the same index.
        var existing = new SchemaSpec
        {
            Tables =
            [
                new TableSpec
                {
                    Name = "customers",
                    Fields = [new FieldSpec { Name = "name", Type = "string" }, new FieldSpec { Name = "status", Type = "string" }, new FieldSpec { Name = "old", Type = "json" }],
                    Indexes = [new IndexSpec { Name = "ix_1", Fields = ["status"] }, new IndexSpec { Name = "ix_2", Fields = ["old"] }],
                },
            ],
        };
        var onlyCustomers = new SchemaSpec { Tables = [file.Tables[2]] };
        var next = Schema.Plan(onlyCustomers, existing, allowDrop: false);
        Assert.Equal(["+ add index on customers (name, status)"], next.Steps.Select(s => s.Text));
        Assert.Equal(2, next.Notes.Count); // The extra field and index are kept and mentioned.

        var dropping = Schema.Plan(onlyCustomers, existing, allowDrop: true);
        Assert.Equal([StepKind.AddIndex, StepKind.DropIndex, StepKind.DropField], dropping.Steps.Select(s => s.Kind));
    }

    [Fact]
    public void Type_names_are_pascal_case_and_never_clash()
    {
        var spec = new SchemaSpec
        {
            Tables =
            [
                new TableSpec { Name = "order_lines", Fields = [new FieldSpec { Name = "2nd-choice", Type = "json" }] },
                new TableSpec { Name = "order-lines", Fields = [new FieldSpec { Name = "x", Type = "vector", Dimensions = 3 }] },
                new TableSpec { Name = "row", Fields = [] },
            ],
        };
        var ts = TypeGen.TypeScript(spec, "test");
        Assert.Contains("export interface OrderLines {", ts);
        Assert.Contains("export interface OrderLines2 {", ts);
        Assert.Contains("export interface Row2 {", ts);
        Assert.Contains("\"2nd-choice\"?: unknown;", ts);
        Assert.Contains("x?: number[];", ts);
        Assert.Contains("\"order-lines\": OrderLines2;", ts);

        var cs = TypeGen.CSharp(spec, "test", "N");
        Assert.Contains("public JsonNode? _2ndChoice { get; init; }", cs);
        Assert.Contains("public float[]? X { get; init; }", cs);
    }

    [Fact]
    public void Schema_files_are_checked_before_anything_is_sent()
    {
        using var box = new Sandbox();
        var bad = box.File("bad.json", """{ "tables": [ { "name": "t", "fields": [ { "name": "a", "type": "text" } ] } ] }""");
        Assert.Contains("Use one of", Assert.Throws<CliException>(() => Schema.Read(bad)).Message);
        var index = box.File("index.json", """{ "tables": [ { "name": "t", "fields": [ { "name": "a", "type": "string" } ], "indexes": [ { "fields": ["b"] } ] } ] }""");
        Assert.Contains("not one of its fields", Assert.Throws<CliException>(() => Schema.Read(index)).Message);
        var twice = box.File("twice.json", """{ "tables": [ { "name": "t" }, { "name": "t" } ] }""");
        Assert.Contains("twice", Assert.Throws<CliException>(() => Schema.Read(twice)).Message);
    }

    [Fact]
    public async Task Dev_explains_when_there_is_no_compose_file_and_runs_docker_compose_when_there_is()
    {
        using var box = new Sandbox();
        var calls = new List<string>();
        box.RunProcess = (file, args, folder) =>
        {
            calls.Add($"{file} {string.Join(' ', args)} @ {folder}");
            return Task.FromResult(0);
        };

        var none = await box.Run("dev", "up");
        Assert.Equal(1, none.Code);
        Assert.Contains("no docker-compose.yml", none.Err);
        Assert.Empty(calls);

        box.File("docker-compose.yml", "services: {}\n");
        (await box.Run("dev", "up")).Ok();
        (await box.Run("dev", "down", "--volumes")).Ok();
        (await box.Run("dev", "logs", "app", "-f", "--tail", "50")).Ok();
        Assert.Equal(
        [
            $"docker compose up -d @ {box.Work}",
            $"docker compose down -v @ {box.Work}",
            $"docker compose logs --tail 50 --follow app @ {box.Work}",
        ], calls);

        box.RunProcess = (_, _, _) => Task.FromResult(3);
        Assert.Equal(1, (await box.Run("dev", "up")).Code);
        box.RunProcess = (_, _, _) => throw new System.ComponentModel.Win32Exception("not found");
        Assert.Contains("Docker was not found", (await box.Run("dev", "up")).Err);
    }

    [Fact]
    public async Task Audit_verify_exits_1_when_the_log_is_broken()
    {
        const string body = """
            {"valid":false,"entries":12,"head":"abc","brokenAtSeq":7,"problem":"Entry 7 does not hash to what entry 8 says.",
             "rows":{"valid":false,"checked":3,"problems":[{"collection":"customers","id":"c1","problem":"Differs from the log."}],"more":false}}
            """;
        using var stub = new StubServer(path => path.EndsWith("/audit/verify", StringComparison.Ordinal) ? body : "{}");
        using var box = new Sandbox();
        box.Env["ANCHORBASE_URL"] = stub.Url;
        box.Env["ANCHORBASE_KEY"] = "ab_stub";
        box.Env["ANCHORBASE_PROJECT"] = "prj_stub";

        var result = await box.Run("audit", "verify");
        Assert.Equal(1, result.Code);
        Assert.Contains("broken at entry 7", result.Err);
        Assert.Contains("customers/c1: Differs from the log.", result.Err);
        Assert.Equal(1, (await box.Run("audit", "verify", "--json")).Code);
        Assert.Contains("GET /v1/projects/prj_stub/audit/verify", stub.Requests);
        Assert.Contains("Bearer ab_stub", stub.Authorizations);
    }

    /// <summary>A tiny HTTP server on a free port that answers every request with JSON.</summary>
    private sealed class StubServer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();

        public List<string> Requests { get; } = [];
        public List<string> Authorizations { get; } = [];
        public string Url { get; }

        public StubServer(Func<string, string> answer)
        {
            _listener.Start();
            Url = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
            _ = Task.Run(async () =>
            {
                while (!_stop.IsCancellationRequested)
                {
                    TcpClient client;
                    try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                    catch (Exception) { return; }
                    using (client)
                    {
                        var stream = client.GetStream();
                        var reader = new StreamReader(stream, Encoding.ASCII);
                        var first = await reader.ReadLineAsync() ?? "";
                        string? line;
                        while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync()))
                            if (line.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)) lock (Authorizations) Authorizations.Add(line[14..].Trim());
                        var parts = first.Split(' ');
                        lock (Requests) Requests.Add($"{parts[0]} {parts[1]}");
                        var json = Encoding.UTF8.GetBytes(answer(parts[1]));
                        var head = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {json.Length}\r\nConnection: close\r\n\r\n");
                        await stream.WriteAsync(head);
                        await stream.WriteAsync(json);
                    }
                }
            });
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
        }
    }
}
