using System.Text.Json.Nodes;

namespace Anchorbase.Cli;

/// <summary>Where a command runs: its output, environment, folder and saved profiles. Tests make their own.</summary>
public sealed class CliContext
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;
    public Func<string, string?> Env { get; init; } = Environment.GetEnvironmentVariable;
    public string WorkingDirectory { get; init; } = Environment.CurrentDirectory;
    public ConfigStore? ConfigOverride { get; init; }

    /// <summary>Runs an outside program (docker) and returns its exit code. Tests replace it.</summary>
    public Func<string, IReadOnlyList<string>, string, Task<int>>? RunProcess { get; init; }

    public ConfigStore Config => ConfigOverride ?? new ConfigStore(ConfigStore.DefaultFolder(Env));

    public string Resolve(string path) => Path.GetFullPath(path, WorkingDirectory);
}

/// <summary>A server, a key, and the project the key belongs to (if any).</summary>
public sealed class Connection(ApiClient api, string? project, string? projectName, string profileName) : IDisposable
{
    public ApiClient Api { get; } = api;
    public string? Project { get; } = project;
    public string? ProjectName { get; } = projectName;
    public string ProfileName { get; } = profileName;

    public string ProjectId => Project ?? throw new CliException(
        "This key does not belong to a project. Sign in with a project key, or pass --project <id>.");

    /// <summary>The path of something in the project, e.g. P("collections").</summary>
    public string P(string rest) => $"v1/projects/{Uri.EscapeDataString(ProjectId)}/{rest}";

    public void Dispose() => Api.Dispose();
}

public static partial class Cli
{
    public const int Ok = 0, Error = 1, Usage = 2;

    public static Task<int> RunAsync(string[] argv) => RunAsync(argv, new CliContext());

    public static async Task<int> RunAsync(string[] argv, CliContext ctx, CancellationToken ct = default)
    {
        try
        {
            var args = new Args(argv);
            if (args.Words.Count == 0)
            {
                if (args.Flag("version")) { ctx.Out.WriteLine(Version); return Ok; }
                WriteHelp(ctx.Out);
                return args.Flag("help") ? Ok : Usage;
            }

            var command = args.NextWord()!;
            if (args.Flag("help") || command == "help")
            {
                var topic = command == "help" ? args.NextWord() : command;
                WriteHelp(ctx.Out, topic);
                return Ok;
            }

            return command switch
            {
                "login" => await LoginAsync(args, ctx, ct),
                "profiles" => Profiles(args, ctx),
                "status" => await StatusAsync(args, ctx, ct),
                "projects" => await ProjectsAsync(args, ctx, ct),
                "tables" => await TablesAsync(args, ctx, ct),
                "rows" => await RowsAsync(args, ctx, ct),
                "schema" => await SchemaAsync(args, ctx, ct),
                "gen" => await GenAsync(args, ctx, ct),
                "functions" => await FunctionsAsync(args, ctx, ct),
                "seed" => await SeedAsync(args, ctx, ct),
                "dev" => await DevAsync(args, ctx, ct),
                "audit" => await AuditAsync(args, ctx, ct),
                "version" => Done(args, () => ctx.Out.WriteLine(Version)),
                _ => throw new UsageException($"Unknown command '{command}'. Run anchorbase --help to see them all."),
            };
        }
        catch (UsageException e)
        {
            ctx.Err.WriteLine($"Error: {e.Message}");
            return Usage;
        }
        catch (ApiException e)
        {
            ctx.Err.WriteLine($"Error: {e.Message} ({(int)e.Status} {e.Code})");
            return Error;
        }
        catch (CliException e)
        {
            ctx.Err.WriteLine($"Error: {e.Message}");
            return Error;
        }
        catch (IOException e)
        {
            ctx.Err.WriteLine($"Error: {e.Message}");
            return Error;
        }
        catch (UnauthorizedAccessException e)
        {
            ctx.Err.WriteLine($"Error: {e.Message}");
            return Error;
        }
    }

    public static string Version =>
        typeof(Cli).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    private static int Done(Args args, Action action)
    {
        args.Done();
        action();
        return Ok;
    }

    private static string Sub(Args args, string group, params string[] allowed)
    {
        var sub = args.NextWord() ?? throw new UsageException($"Missing what to do. Try: {string.Join(", ", allowed.Select(a => $"{group} {a}"))}.");
        if (!allowed.Contains(sub)) throw new UsageException($"Unknown command '{group} {sub}'. Try: {string.Join(", ", allowed.Select(a => $"{group} {a}"))}.");
        return sub;
    }

    // ---- Connecting

    /// <summary>
    /// Finds the server and key: --url and --key, then ANCHORBASE_URL and ANCHORBASE_KEY, then the profile
    /// (--profile, ANCHORBASE_PROFILE, or the current one). The project is --project, ANCHORBASE_PROJECT, the
    /// profile's, or whatever the key belongs to.
    /// </summary>
    internal static async Task<Connection> ConnectAsync(Args args, CliContext ctx, CancellationToken ct, bool needProject = true)
    {
        var config = ctx.Config.Load();
        var explicitProfile = args.Option("profile") ?? ctx.Env("ANCHORBASE_PROFILE");
        var urlOption = args.Option("url");
        var keyOption = args.Option("key");
        var projectOption = args.Option("project");
        args.Done(); // Commands read their own options first, so a typo is a usage error before anything is sent.

        var profileName = explicitProfile ?? config.Current ?? "default";
        config.Profiles.TryGetValue(profileName, out var profile);
        if (explicitProfile is not null && profile is null)
            throw new CliException($"No profile '{explicitProfile}'. Run anchorbase profiles to see them.");

        var url = urlOption ?? Nonempty(ctx.Env("ANCHORBASE_URL")) ?? profile?.Url;
        var key = keyOption ?? Nonempty(ctx.Env("ANCHORBASE_KEY")) ?? profile?.Key;
        var project = projectOption ?? Nonempty(ctx.Env("ANCHORBASE_PROJECT"));
        if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(key))
            throw new CliException("Not signed in. Run anchorbase login --url <server> --key <key>.");

        var api = new ApiClient(url, key);
        string? projectName = null;
        var sameKey = profile is not null && key == profile.Key && url == profile.Url;
        if (project is null && sameKey)
        {
            project = profile!.Project;
            projectName = profile.ProjectName;
        }
        else if (project is null && needProject)
        {
            var me = await api.GetAsync("v1/me", ct);
            project = me?["project"].Str("id");
            projectName = me?["project"].Str("name");
        }

        return new Connection(api, project, projectName, profileName);
    }

    private static string? Nonempty(string? s) => string.IsNullOrEmpty(s) ? null : s;

    // ---- login, profiles, status

    private static async Task<int> LoginAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var url = args.Option("url") ?? throw new UsageException("Missing --url, the server address, e.g. http://localhost:5310.");
        var key = args.Option("key") ?? throw new UsageException("Missing --key, a project key or the platform admin key.");
        var name = args.Option("profile") ?? "default";
        var json = args.Flag("json");
        args.Done();
        if (!ValidProfileName(name)) throw new UsageException("A profile name is letters, digits, '-' and '_'.");

        using var api = new ApiClient(url, key);
        JsonNode? me;
        try
        {
            me = await api.GetAsync("v1/me", ct);
        }
        catch (ApiException e) when (e.Status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
        {
            throw new CliException($"The server did not accept that key: {e.Message}");
        }

        var profile = new Profile
        {
            Url = api.BaseUrl,
            Key = key,
            Kind = me.Str("kind"),
            KeyName = me.Str("name"),
            Project = me?["project"].Str("id"),
            ProjectName = me?["project"].Str("name"),
        };

        var store = ctx.Config;
        var config = store.Load();
        config.Profiles[name] = profile;
        config.Current = name;
        store.Save(config);

        if (json)
        {
            ctx.Out.WriteLine(Json.Pretty(new JsonObject
            {
                ["profile"] = name, ["url"] = profile.Url, ["kind"] = profile.Kind, ["keyName"] = profile.KeyName,
                ["project"] = profile.Project, ["projectName"] = profile.ProjectName, ["config"] = store.FilePath,
            }));
            return Ok;
        }

        ctx.Out.WriteLine($"Signed in to {profile.Url} with the {profile.Kind} key '{profile.KeyName}'.");
        if (profile.Project is not null) ctx.Out.WriteLine($"Project: {profile.ProjectName} ({profile.Project}).");
        else if (profile.Kind == "admin") ctx.Out.WriteLine("This is the platform admin key: it creates projects. Use a project key for the rest.");
        ctx.Out.WriteLine($"Saved as profile '{name}' in {store.FilePath}.");
        return Ok;
    }

    internal static bool ValidProfileName(string name) =>
        name.Length is > 0 and <= 64 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static int Profiles(Args args, CliContext ctx)
    {
        var sub = args.NextWord() ?? "list";
        var store = ctx.Config;
        var config = store.Load();
        switch (sub)
        {
            case "list":
            {
                var json = args.Flag("json");
                args.Done();
                if (json)
                {
                    var list = new JsonArray();
                    foreach (var (name, p) in config.Profiles)
                        list.Add(new JsonObject
                        {
                            ["name"] = name, ["current"] = name == config.Current, ["url"] = p.Url, ["kind"] = p.Kind,
                            ["keyName"] = p.KeyName, ["project"] = p.Project, ["projectName"] = p.ProjectName, ["keyPrefix"] = Mask(p.Key),
                        });
                    ctx.Out.WriteLine(Json.Pretty(list));
                    return Ok;
                }

                if (config.Profiles.Count == 0)
                {
                    ctx.Out.WriteLine("No profiles yet. Run anchorbase login --url <server> --key <key>.");
                    return Ok;
                }

                var table = new TextTable("", "PROFILE", "SERVER", "KEY", "PROJECT") { MaxCellWidth = 80 };
                foreach (var (name, p) in config.Profiles)
                    table.Add(name == config.Current ? "*" : "", name, p.Url, $"{p.Kind} {Mask(p.Key)}",
                        p.Project is null ? "" : $"{p.ProjectName} ({p.Project})");
                table.Write(ctx.Out);
                return Ok;
            }

            case "use":
            {
                var name = args.Required("a profile name");
                args.Done();
                if (!config.Profiles.ContainsKey(name)) throw new CliException($"No profile '{name}'.");
                config.Current = name;
                store.Save(config);
                ctx.Out.WriteLine($"Now using profile '{name}'.");
                return Ok;
            }

            case "remove":
            {
                var name = args.Required("a profile name");
                args.Done();
                if (!config.Profiles.Remove(name)) throw new CliException($"No profile '{name}'.");
                if (config.Current == name) config.Current = config.Profiles.Keys.FirstOrDefault();
                store.Save(config);
                ctx.Out.WriteLine($"Removed profile '{name}'.");
                return Ok;
            }

            default:
                throw new UsageException($"Unknown command 'profiles {sub}'. Try: profiles, profiles use <name>, profiles remove <name>.");
        }
    }

    /// <summary>
    /// The start of a key, enough to tell keys apart, never the whole of it. Project keys show the same 10 characters
    /// the server shows as their prefix; any other key (the admin key) only 4.
    /// </summary>
    internal static string Mask(string key)
    {
        var show = key.StartsWith("ab_", StringComparison.Ordinal) ? 10 : 4;
        return key.Length <= show * 2 ? "…" : key[..show] + "…";
    }

    private static async Task<int> StatusAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct, needProject: false);
        args.Done();

        var health = await conn.Api.GetAsync("health", ct);
        var me = await conn.Api.GetAsync("v1/me", ct);
        var project = conn.Project ?? me?["project"].Str("id");
        JsonNode? overview = null;
        if (project is not null)
            overview = await conn.Api.GetAsync($"v1/projects/{Uri.EscapeDataString(project)}/overview", ct);

        if (json)
        {
            ctx.Out.WriteLine(Json.Pretty(new JsonObject
            {
                ["url"] = conn.Api.BaseUrl, ["profile"] = conn.ProfileName, ["health"] = health?.DeepClone(),
                ["key"] = me?.DeepClone(), ["overview"] = overview?.DeepClone(),
            }));
            return Ok;
        }

        ctx.Out.WriteLine($"Server:   {conn.Api.BaseUrl} ({health.Str("status") ?? "unknown"})");
        ctx.Out.WriteLine($"Profile:  {conn.ProfileName}");
        ctx.Out.WriteLine($"Key:      {me.Str("name")} ({me.Str("kind")})");
        if (overview is not null)
        {
            var p = overview["project"];
            ctx.Out.WriteLine($"Project:  {p.Str("name")} ({p.Str("id")}), region {p.Str("region")}");
            ctx.Out.WriteLine($"Tables:   {overview.Long("collections") ?? 0}, rows {overview.Long("records") ?? 0}");
            ctx.Out.WriteLine($"Waiting:  {overview.Long("pendingProposals") ?? 0} changes for approval");
            ctx.Out.WriteLine($"Audit:    {overview.Long("auditEntries") ?? 0} entries");
            if (overview["endpoints"].Str("rest") is { } rest) ctx.Out.WriteLine($"REST:     {rest}");
            if (overview["endpoints"].Str("mcp") is { } mcp) ctx.Out.WriteLine($"MCP:      {mcp}");
        }
        else
        {
            ctx.Out.WriteLine("Project:  none (this key creates projects only)");
        }
        return Ok;
    }

    // ---- projects

    private static async Task<int> ProjectsAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        Sub(args, "projects", "create");
        var name = args.Required("a project name");
        var json = args.Flag("json");
        var saveAs = args.Option("save-as");
        var adminKey = args.Option("admin-key") ?? Nonempty(ctx.Env("ANCHORBASE_ADMIN_KEY"));
        if (saveAs is not null && !ValidProfileName(saveAs)) throw new UsageException("A profile name is letters, digits, '-' and '_'.");

        ApiClient api;
        if (adminKey is not null)
        {
            var config = ctx.Config.Load();
            var profileName = args.Option("profile") ?? ctx.Env("ANCHORBASE_PROFILE") ?? config.Current ?? "default";
            config.Profiles.TryGetValue(profileName, out var profile);
            var url = args.Option("url") ?? Nonempty(ctx.Env("ANCHORBASE_URL")) ?? profile?.Url
                ?? throw new CliException("Which server? Pass --url, or sign in first.");
            api = new ApiClient(url, adminKey);
        }
        else
        {
            var conn = await ConnectAsync(args, ctx, ct, needProject: false);
            api = conn.Api;
        }
        args.Done();

        using (api)
        {
            JsonNode? result;
            try
            {
                result = await api.PostAsync("v1/projects", new { name }, ct);
            }
            catch (ApiException e) when (e.Status is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            {
                throw new CliException($"Creating a project needs the platform admin key (--admin-key or ANCHORBASE_ADMIN_KEY). The server said: {e.Message}");
            }

            var id = result?["project"].Str("id") ?? throw new CliException("The server did not return a project id.");
            var secret = result?["ownerKey"].Str("secret");

            if (saveAs is not null && secret is not null)
            {
                var store = ctx.Config;
                var config = store.Load();
                config.Profiles[saveAs] = new Profile
                {
                    Url = api.BaseUrl, Key = secret, Kind = "owner", KeyName = result?["ownerKey"]?["key"].Str("name") ?? "owner",
                    Project = id, ProjectName = result?["project"].Str("name"),
                };
                config.Current = saveAs;
                store.Save(config);
            }

            if (json)
            {
                ctx.Out.WriteLine(Json.Pretty(result));
                return Ok;
            }

            ctx.Out.WriteLine($"Created project {result?["project"].Str("name")} ({id}) in region {result?["project"].Str("region")}.");
            ctx.Out.WriteLine($"Owner key: {secret}");
            ctx.Out.WriteLine("Keep the key somewhere safe: it is shown once.");
            if (saveAs is not null) ctx.Out.WriteLine($"Saved as profile '{saveAs}' and made it the current one.");
            else ctx.Out.WriteLine($"To use it: anchorbase login --url {api.BaseUrl} --key <owner key> --profile {Slug(name)}");
            return Ok;
        }
    }

    private static string Slug(string name)
    {
        var s = new string(name.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) ? c : '-').ToArray()).Trim('-');
        return s.Length == 0 ? "project" : s;
    }

    // ---- audit

    private static async Task<int> AuditAsync(Args args, CliContext ctx, CancellationToken ct)
    {
        Sub(args, "audit", "verify");
        var json = args.Flag("json");
        using var conn = await ConnectAsync(args, ctx, ct);
        args.Done();

        var result = await conn.Api.GetAsync(conn.P("audit/verify"), ct);
        var valid = result.Bool("valid");
        var rows = result?["rows"];
        var rowsValid = rows is null || rows.Bool("valid");

        if (json)
        {
            ctx.Out.WriteLine(Json.Pretty(result));
            return valid && rowsValid ? Ok : Error;
        }

        if (valid)
            ctx.Out.WriteLine($"The audit log is intact: {result.Long("entries")} entries, head {Short(result.Str("head"))}.");
        else
            ctx.Err.WriteLine($"The audit log is broken at entry {result.Long("brokenAtSeq")}: {result.Str("problem")}");

        if (rows is not null)
        {
            if (rowsValid)
                ctx.Out.WriteLine($"Rows match the log: {rows.Long("checked")} checked{(rows.Bool("more") ? ", more not checked" : "")}.");
            else
            {
                var problems = rows.Arr("problems");
                ctx.Err.WriteLine($"{problems.Count} rows do not match the log:");
                foreach (var p in problems.Take(50))
                    ctx.Err.WriteLine($"  {p.Str("collection")}/{p.Str("id")}: {p.Str("problem")}");
            }
        }

        return valid && rowsValid ? Ok : Error;
    }

    private static string Short(string? hash) => hash is { Length: > 12 } ? hash[..12] + "…" : hash ?? "";
}
