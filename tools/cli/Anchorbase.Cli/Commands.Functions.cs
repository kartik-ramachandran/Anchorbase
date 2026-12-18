using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Anchorbase.Cli;

public static partial class Cli
{
    /// <summary>The settings a function's .json file may hold, as the API names them.</summary>
    private static readonly string[] FunctionSettings =
    [
        "description", "enabled", "public", "approval", "timeoutSeconds", "schedule", "timeZone", "topic",
        "retries", "missedRuns", "jobTimeoutSeconds", "concurrency",
    ];

    private static readonly Regex FunctionName = new("^[a-z][a-z0-9_-]{0,62}$", RegexOptions.Compiled);

    private static async Task<int> FunctionsAsync(Args args, CliContext ctx, CancellationToken ct) =>
        Sub(args, "functions", "list", "deploy", "logs") switch
        {
            "list" => await FunctionsListAsync(args, ctx, ct),
            "deploy" => await FunctionsDeployAsync(args, ctx, ct),
            _ => await FunctionsLogsAsync(args, ctx, ct),
        };

    private static async Task<int> FunctionsListAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        var list = await conn.Api.GetAsync(conn.P("functions"), ct) as JsonArray ?? [];
        if (json)
        {
            ctx.Out.WriteLine(Json.Pretty(list));
            return Ok;
        }
        if (list.Count == 0)
        {
            ctx.Out.WriteLine("No functions yet. Deploy some with anchorbase functions deploy <dir>.");
            return Ok;
        }

        var table = new TextTable("FUNCTION", "ENABLED", "PUBLIC", "TRIGGER", "LAST RUN", "STATUS") { MaxCellWidth = 50 };
        foreach (var f in list)
        {
            var trigger = new List<string>();
            if (f.Str("schedule") is { } s) trigger.Add(f.Str("scheduleText") ?? s);
            if (f.Str("topic") is { Length: > 0 } topic) trigger.Add("topic " + topic);
            table.Add(f.Str("name"), f.Bool("enabled") ? "yes" : "no", f.Bool("public") ? "yes" : "no",
                trigger.Count == 0 ? "request" : string.Join("; ", trigger), f.Str("lastRunAt") ?? "", f.Str("lastStatus") ?? "");
        }
        table.Write(ctx.Out);
        return Ok;
    }

    private static async Task<int> FunctionsLogsAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var name = args.Required("a function name");
        var limit = args.Int("limit", 1, 200) ?? 10;
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        var runs = (await conn.Api.GetAsync(conn.P($"functions/{Uri.EscapeDataString(name)}/runs"), ct) as JsonArray ?? [])
            .Take(limit).ToList();
        if (json)
        {
            ctx.Out.WriteLine(Json.Pretty(new JsonArray(runs.Select(r => r?.DeepClone()).ToArray())));
            return Ok;
        }
        if (runs.Count == 0)
        {
            // The runs of a function that does not exist come back empty, so ask for the function itself.
            await conn.Api.GetAsync(conn.P($"functions/{Uri.EscapeDataString(name)}"), ct);
            ctx.Out.WriteLine($"{name} has not run yet.");
            return Ok;
        }

        // Oldest first, so the newest run is at the bottom, next to the prompt.
        foreach (var run in Enumerable.Reverse(runs))
        {
            var code = run.Long("statusCode") is { } sc ? $" {sc}" : "";
            ctx.Out.WriteLine($"{run.Str("startedAt")}  {run.Str("trigger")}  {run.Str("status")}{code}  {run.Long("ms")} ms  {run.Str("id")}");
            if (run.Str("logs") is { Length: > 0 } logs)
                foreach (var line in logs.TrimEnd('\n').Split('\n')) ctx.Out.WriteLine("    " + line.TrimEnd('\r'));
            if (run.Str("error") is { Length: > 0 } error) ctx.Out.WriteLine("    error: " + error);
        }
        return Ok;
    }

    /// <summary>
    /// A function with npm packages: its folder bundled into one ES module with esbuild (run with npx). Packages that need
    /// Node itself (fs, net, child_process) cannot run in the function sandbox; pure JavaScript ones can.
    /// </summary>
    private static async Task<string> BundleAsync(string folder, CliContext ctx, CancellationToken ct)
    {
        var entry = new[] { "index.ts", "index.js", "src/index.ts", "src/index.js" }.Select(e => Path.Combine(folder, e)).FirstOrDefault(File.Exists);
        if (JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(folder, "package.json"), ct))?["main"]?.GetValue<string>() is { } main)
            entry = Path.Combine(folder, main);
        if (entry is null || !File.Exists(entry))
            throw new CliException($"{Path.GetFileName(folder)}: no entry file. Add index.ts or index.js, or set \"main\" in package.json.");
        if (!Directory.Exists(Path.Combine(folder, "node_modules")))
            throw new CliException($"{Path.GetFileName(folder)}: run npm install in that folder first, so its packages can be bundled.");

        var esbuildArgs = $"--yes esbuild@0.25 \"{entry}\" --bundle --format=esm --platform=neutral --main-fields=module,main --target=es2022 --log-level=error";
        var info = OperatingSystem.IsWindows()
            ? new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c npx {esbuildArgs}")
            : new System.Diagnostics.ProcessStartInfo("npx", esbuildArgs);
        info.WorkingDirectory = folder;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.UseShellExecute = false;
        System.Diagnostics.Process process;
        try { process = System.Diagnostics.Process.Start(info) ?? throw new CliException("Could not start npx."); }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new CliException($"{Path.GetFileName(folder)} has npm packages, which are bundled with esbuild through npx. Install Node.js (it brings npx), then deploy again.");
        }

        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync(ct);
            var errors = process.StandardError.ReadToEndAsync(ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new CliException($"{Path.GetFileName(folder)} did not bundle:\n{(await errors).Trim()}");
            ctx.Err.WriteLine($"  bundled       {Path.GetFileName(folder)} ({(await output).Length / 1024.0:0.#} KB)");
            return await output;
        }
    }

    private static async Task<int> FunctionsDeployAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var dir = ctx.Resolve(args.Required("a folder of functions"));
        var dryRun = args.Flag("dry-run");
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        if (!Directory.Exists(dir)) throw new CliException($"No folder {dir}.");
        // Each name.js or name.ts is a function; so is each folder with a package.json (bundled with its npm packages).
        var files = Directory.GetFiles(dir, "*.js").Concat(Directory.GetFiles(dir, "*.ts").Where(f => !f.EndsWith(".d.ts", StringComparison.Ordinal)))
            .Concat(Directory.GetDirectories(dir).Where(d => File.Exists(Path.Combine(d, "package.json"))))
            .OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (files.Count == 0) throw new CliException($"No .js or .ts files, and no folders with a package.json, in {dir}. Each becomes a function named after it.");

        // Read and check every file before changing anything.
        var wanted = new List<(string Name, JsonObject Body)>();
        foreach (var file in files)
        {
            var isFolder = Directory.Exists(file);
            var name = isFolder ? Path.GetFileName(file) : Path.GetFileNameWithoutExtension(file);
            if (!FunctionName.IsMatch(name))
                throw new CliException($"{Path.GetFileName(file)}: a function name is lowercase letters, digits, '-' and '_', starting with a letter.");
            if (wanted.Any(w => w.Name == name)) throw new CliException($"'{name}' is defined twice (as .js, .ts or a folder). Keep one.");
            var body = isFolder
                ? new JsonObject { ["name"] = name, ["code"] = await BundleAsync(file, ctx, ct), ["language"] = "javascript" }
                : new JsonObject
                {
                    ["name"] = name, ["code"] = await File.ReadAllTextAsync(file, ct),
                    ["language"] = file.EndsWith(".ts", StringComparison.Ordinal) ? "typescript" : "javascript",
                };

            var settingsPath = isFolder ? file + ".json" : Path.ChangeExtension(file, ".json");
            if (File.Exists(settingsPath))
            {
                JsonObject settings;
                try
                {
                    settings = JsonNode.Parse(await File.ReadAllTextAsync(settingsPath, ct),
                        documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject
                        ?? throw new CliException($"{Path.GetFileName(settingsPath)} must be a JSON object.");
                }
                catch (JsonException e)
                {
                    throw new CliException($"{Path.GetFileName(settingsPath)} is not valid JSON: {e.Message}");
                }
                foreach (var (key, value) in settings)
                {
                    if (!FunctionSettings.Contains(key))
                        throw new CliException($"{Path.GetFileName(settingsPath)}: unknown setting '{key}'. Use: {string.Join(", ", FunctionSettings)}.");
                    body[key] = value?.DeepClone();
                }
            }
            wanted.Add((name, body));
        }

        var existing = (await conn.Api.GetAsync(conn.P("functions"), ct) as JsonArray ?? [])
            .Where(f => f.Str("name") is not null).ToDictionary(f => f.Str("name")!, StringComparer.Ordinal);

        var results = new JsonArray();
        var failed = 0;
        foreach (var (name, body) in wanted)
        {
            string action;
            existing.TryGetValue(name, out var current);
            if (current is null) action = "create";
            else if (Same(body, current)) action = "unchanged";
            else action = "update";

            string? error = null;
            if (!dryRun && action != "unchanged")
            {
                try
                {
                    if (action == "create") await conn.Api.PostAsync(conn.P("functions"), body, ct);
                    else
                    {
                        var patch = (JsonObject)body.DeepClone();
                        patch.Remove("name");
                        await conn.Api.PatchAsync(conn.P($"functions/{Uri.EscapeDataString(name)}"), patch, ct);
                    }
                }
                catch (ApiException e)
                {
                    error = $"{e.Message} ({(int)e.Status} {e.Code})";
                    failed++;
                }
            }

            results.Add(new JsonObject { ["name"] = name, ["action"] = action, ["error"] = error });
            if (!json)
            {
                var verb = action switch
                {
                    "create" => dryRun ? "would create" : "created",
                    "update" => dryRun ? "would update" : "updated",
                    _ => "unchanged",
                };
                if (error is null) ctx.Out.WriteLine($"  {verb,-13} {name}");
                else ctx.Err.WriteLine($"  failed        {name}: {error}");
            }
        }

        var others = existing.Keys.Except(wanted.Select(w => w.Name)).OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (json)
        {
            ctx.Out.WriteLine(Json.Pretty(new JsonObject { ["dryRun"] = dryRun, ["functions"] = results, ["notInFolder"] = new JsonArray(others.Select(o => (JsonNode)o).ToArray()) }));
        }
        else
        {
            if (others.Count > 0) ctx.Out.WriteLine($"On the server but not in the folder, left alone: {string.Join(", ", others)}.");
            var changed = results.Count(r => r.Str("action") != "unchanged");
            ctx.Out.WriteLine(dryRun ? "Dry run: nothing changed."
                : failed > 0 ? $"{failed} of {wanted.Count} failed."
                : changed == 0 ? "Every function is up to date."
                : $"Deployed {Plural(changed, "function")}.");
        }
        return failed == 0 ? Ok : Error;
    }

    /// <summary>True when every setting the folder gives already has that value on the server.</summary>
    private static bool Same(JsonObject wanted, JsonNode current)
    {
        foreach (var (key, value) in wanted)
        {
            var have = current[key];
            if (Blank(value) && Blank(have)) continue;
            if (key == "code" && Json.Text(value).ReplaceLineEndings("\n") == Json.Text(have).ReplaceLineEndings("\n")) continue;
            if (!JsonNode.DeepEquals(value, have)) return false;
        }
        return true;
    }

    private static bool Blank(JsonNode? node) => node is null || (node is JsonValue v && v.TryGetValue(out string? s) && s.Length == 0);
}
