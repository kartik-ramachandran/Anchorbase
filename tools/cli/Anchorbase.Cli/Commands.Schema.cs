using System.Text.Json.Nodes;

namespace Anchorbase.Cli;

public static partial class Cli
{
    public const string DefaultSchemaFile = "anchorbase.schema.json";

    private static async Task<int> SchemaAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var sub = Sub(args, "schema", "pull", "push", "diff");
        return sub == "pull" ? await SchemaPullAsync(args, ctx, ct) : await SchemaPushAsync(args, ctx, ct, diffOnly: sub == "diff");
    }

    private static async Task<int> SchemaPullAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var output = args.Option("output");
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        var collections = await conn.Api.GetAsync(conn.P("collections"), ct) as JsonArray ?? [];
        var text = Schema.Write(Schema.FromServer(collections));

        if (json || output == "-")
        {
            ctx.Out.Write(text);
            return Ok;
        }

        var path = ctx.Resolve(output ?? DefaultSchemaFile);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, text, ct);
        ctx.Out.WriteLine($"Wrote {Plural(collections.Count, "table")} to {path}.");
        return Ok;
    }

    private static async Task<int> SchemaPushAsync(Args args, CliContext ctx, CancellationToken ct, bool diffOnly)
    {
        var file = args.NextWord() ?? DefaultSchemaFile;
        var dryRun = diffOnly || args.Flag("dry-run");
        var allowDrop = args.Flag("allow-drop");
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        var path = ctx.Resolve(file);
        var wanted = Schema.Read(path);
        var server = Schema.FromServer(await conn.Api.GetAsync(conn.P("collections"), ct) as JsonArray ?? []);
        var plan = Schema.Plan(wanted, server, allowDrop);

        if (json)
        {
            var steps = new JsonArray();
            foreach (var s in plan.Steps) steps.Add(new JsonObject { ["kind"] = s.Kind.ToString(), ["table"] = s.Table, ["text"] = s.Text });
            var notes = new JsonArray();
            foreach (var n in plan.Notes) notes.Add(n);
            var result = new JsonObject { ["file"] = path, ["dryRun"] = dryRun, ["steps"] = steps, ["notes"] = notes };
            if (!dryRun)
            {
                var (applied, error) = await ApplyAsync(plan, conn, null, ct);
                result["applied"] = applied;
                if (error is not null) result["error"] = error;
                ctx.Out.WriteLine(Json.Pretty(result));
                return error is null ? Ok : Error;
            }
            ctx.Out.WriteLine(Json.Pretty(result));
            return Ok;
        }

        var target = conn.ProjectName is null ? conn.ProjectId : $"{conn.ProjectName} ({conn.ProjectId})";
        if (plan.Steps.Count == 0)
            ctx.Out.WriteLine($"Project {target} already matches {Path.GetFileName(path)}.");
        else
        {
            ctx.Out.WriteLine($"Plan for project {target}:");
            foreach (var s in plan.Steps) ctx.Out.WriteLine("  " + s.Text);
        }

        if (plan.Notes.Count > 0)
        {
            ctx.Out.WriteLine();
            ctx.Out.WriteLine("Left as they are:");
            foreach (var n in plan.Notes) ctx.Out.WriteLine("  " + n);
        }

        if (plan.Steps.Count == 0) return Ok;
        ctx.Out.WriteLine();
        if (dryRun)
        {
            ctx.Out.WriteLine($"Dry run: {Plural(plan.Steps.Count, "change")} not made.");
            return Ok;
        }

        var (done, failure) = await ApplyAsync(plan, conn, ctx.Out, ct);
        if (failure is not null)
        {
            ctx.Err.WriteLine($"Error: {failure}");
            ctx.Err.WriteLine($"Stopped after {Plural(done, "change")}. Fix the file or the server and push again.");
            return Error;
        }
        ctx.Out.WriteLine($"Done: {Plural(done, "change")} made.");
        return Ok;
    }

    private static async Task<(int Applied, string? Error)> ApplyAsync(SchemaPlan plan, Connection conn, TextWriter? log, CancellationToken ct)
    {
        var applied = 0;
        foreach (var step in plan.Steps)
        {
            try
            {
                await step.Apply(conn.Api, conn, ct);
            }
            catch (ApiException e)
            {
                return (applied, $"{step.Text.TrimStart('+', '-', '~', ' ')}: {e.Message} ({(int)e.Status} {e.Code})");
            }
            applied++;
            log?.WriteLine($"  done: {step.Text.TrimStart('+', '-', '~', ' ')}");
        }
        return (applied, null);
    }

    internal static string Plural(long n, string what) => $"{n} {(n == 1 ? what : what.EndsWith('h') ? what + "es" : what + "s")}";

    // ---- gen types

    private static async Task<int> GenAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        Sub(args, "gen", "types");
        var lang = (args.Option("lang") ?? "ts").ToLowerInvariant();
        var output = args.Option("output");
        var ns = args.Option("namespace") ?? "Anchorbase.Generated";
        var from = args.Option("from");
        if (lang is not ("ts" or "typescript" or "cs" or "csharp" or "c#"))
            throw new UsageException("--lang is ts or cs.");

        SchemaSpec spec;
        string source;
        if (from is not null)
        {
            args.Done();
            var path = ctx.Resolve(from);
            spec = Schema.Read(path);
            source = Path.GetFileName(path);
        }
        else
        {
            using var conn = await ConnectAsync(args, ctx, ct);
            args.Done();
            spec = Schema.FromServer(await conn.Api.GetAsync(conn.P("collections"), ct) as JsonArray ?? []);
            source = conn.ProjectName is null ? $"project {conn.ProjectId}" : $"project {conn.ProjectName} ({conn.ProjectId})";
        }

        var text = lang is "ts" or "typescript" ? TypeGen.TypeScript(spec, source) : TypeGen.CSharp(spec, source, ns);
        if (output is null || output == "-")
        {
            ctx.Out.Write(text);
            return Ok;
        }

        var target = ctx.Resolve(output);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllTextAsync(target, text, ct);
        ctx.Out.WriteLine($"Wrote types for {Plural(spec.Tables.Count, "table")} to {target}.");
        return Ok;
    }
}
