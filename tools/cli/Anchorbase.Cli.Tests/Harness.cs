using System.Text.Json.Nodes;

namespace Anchorbase.Cli.Tests;

/// <summary>
/// A test that needs a running Anchorbase server: ANCHORBASE_TEST_URL (e.g. http://localhost:5402) and
/// ANCHORBASE_TEST_ADMIN_KEY, the server's platform admin key. Skipped when they are not set.
/// </summary>
public sealed class LiveFactAttribute : FactAttribute
{
    public LiveFactAttribute()
    {
        if (string.IsNullOrEmpty(Live.Url) || string.IsNullOrEmpty(Live.AdminKey))
            Skip = "Set ANCHORBASE_TEST_URL and ANCHORBASE_TEST_ADMIN_KEY to run the tests against a live server.";
    }
}

public static class Live
{
    public static string? Url => Environment.GetEnvironmentVariable("ANCHORBASE_TEST_URL");
    public static string? AdminKey => Environment.GetEnvironmentVariable("ANCHORBASE_TEST_ADMIN_KEY");
}

public sealed record Result(int Code, string Out, string Err)
{
    public string All => Out + Err;

    public JsonNode Json => JsonNode.Parse(Out) ?? throw new InvalidOperationException("No JSON in: " + Out);

    public Result Ok()
    {
        Assert.True(Code == 0, $"Exit {Code}.\nOut: {Out}\nErr: {Err}");
        return this;
    }
}

/// <summary>
/// Runs the CLI in this process with a folder of its own: its own config (profiles), its own working folder, and
/// only the environment the test gives it, so nothing leaks in from the machine running the tests.
/// </summary>
public sealed class Sandbox : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "anchorbase-cli-tests", Guid.NewGuid().ToString("n"));
    public string ConfigDir => Path.Combine(Root, "config");
    public string Work => Path.Combine(Root, "work");
    public Dictionary<string, string> Env { get; } = new(StringComparer.Ordinal);
    public Func<string, IReadOnlyList<string>, string, Task<int>>? RunProcess { get; set; }

    public Sandbox()
    {
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(Work);
        Env["ANCHORBASE_CONFIG_DIR"] = ConfigDir;
    }

    public async Task<Result> Run(params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var ctx = new CliContext
        {
            Out = output,
            Err = error,
            Env = name => Env.TryGetValue(name, out var v) ? v : null,
            WorkingDirectory = Work,
            RunProcess = RunProcess,
        };
        var code = await Cli.RunAsync(args, ctx);
        return new Result(code, output.ToString(), error.ToString());
    }

    public string File(string name, string content)
    {
        var path = Path.Combine(Work, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        System.IO.File.WriteAllText(path, content);
        return path;
    }

    public string Read(string name) => System.IO.File.ReadAllText(Path.Combine(Work, name));

    /// <summary>A new project on the live server, signed in as its owner (profile "test").</summary>
    public async Task<(string Project, string OwnerKey)> NewProjectAsync(string name = "CLI test")
    {
        var created = (await Run("projects", "create", name, "--url", Live.Url!, "--admin-key", Live.AdminKey!, "--save-as", "test", "--json")).Ok();
        var json = created.Json;
        return ((string)json["project"]!["id"]!, (string)json["ownerKey"]!["secret"]!);
    }

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
