using System.ComponentModel;
using System.Diagnostics;

namespace Anchorbase.Cli;

public static partial class Cli
{
    private static readonly string[] ComposeFiles = ["docker-compose.yml", "docker-compose.yaml", "compose.yml", "compose.yaml"];

    /// <summary>docker compose, run in the current folder: up -d, down, logs.</summary>
    private static async Task<int> DevAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var sub = Sub(args, "dev", "up", "down", "logs");
        var follow = sub == "logs" && args.Flag("follow");
        var tail = sub == "logs" ? args.Int("tail", 0) : null;
        var volumes = sub == "down" && args.Flag("volumes");
        var service = sub == "logs" ? args.NextWord() : null;
        args.Done();

        var compose = ComposeFiles.Select(f => Path.Combine(ctx.WorkingDirectory, f)).FirstOrDefault(File.Exists);
        if (compose is null)
        {
            ctx.Err.WriteLine($"There is no docker-compose.yml in {ctx.WorkingDirectory}.");
            ctx.Err.WriteLine("anchorbase dev runs the Anchorbase repository's compose file: PostgreSQL and the server, on this machine.");
            ctx.Err.WriteLine("Clone https://github.com/kartik-ramachandran/Anchorbase, cd into it, and run anchorbase dev up again.");
            return Error;
        }

        List<string> dockerArgs = sub switch
        {
            "up" => ["compose", "up", "-d"],
            "down" => volumes ? ["compose", "down", "-v"] : ["compose", "down"],
            _ => ["compose", "logs", "--tail", (tail ?? 200).ToString()],
        };
        if (follow) dockerArgs.Add("--follow");
        if (service is not null) dockerArgs.Add(service);

        ctx.Out.WriteLine($"docker {string.Join(' ', dockerArgs)}");
        var run = ctx.RunProcess ?? RunDockerAsync;
        int code;
        try
        {
            code = await run("docker", dockerArgs, ctx.WorkingDirectory);
        }
        catch (Win32Exception)
        {
            throw new CliException("Docker was not found. Install Docker (https://docs.docker.com/get-docker/) and try again.");
        }

        if (code != 0) return Error;
        if (sub == "up")
        {
            ctx.Out.WriteLine("Started. The studio is at http://localhost:5310 (or the ANCHORBASE_PORT in .env).");
            ctx.Out.WriteLine("The compose file's admin key is dev-admin-key: anchorbase projects create <name> --admin-key dev-admin-key --url http://localhost:5310");
        }
        return Ok;
    }

    private static async Task<int> RunDockerAsync(string file, IReadOnlyList<string> arguments, string folder)
    {
        var start = new ProcessStartInfo(file) { WorkingDirectory = folder, UseShellExecute = false };
        foreach (var a in arguments) start.ArgumentList.Add(a);
        using var process = Process.Start(start) ?? throw new CliException("Could not start docker.");
        await process.WaitForExitAsync();
        return process.ExitCode;
    }
}
