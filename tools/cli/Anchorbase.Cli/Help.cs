namespace Anchorbase.Cli;

public static partial class Cli
{
    private const string MainHelp = """
        anchorbase: the Anchorbase command line.

        Usage: anchorbase <command> [options]

        Signing in
          login --url <server> --key <key> [--profile <name>]   Check a key and save it as a profile
          profiles [use <name> | remove <name>]                List, switch or remove profiles
          status                                               The server, the key, and the project

        Projects
          projects create <name> [--admin-key <key>] [--save-as <profile>]
                                                               Create a project (platform admin key)

        Data
          tables list                                          Tables, with row counts
          tables show <table>                                  A table's fields and indexes
          rows list <table> [--filter f=op.v] [--limit n]      Rows, with PostgREST filters
          seed <file.json|file.csv> --table <table>            Load rows, 500 at a time

        Schema as code
          schema pull [-o anchorbase.schema.json]              Write the project's tables to a file
          schema push [file] [--dry-run] [--allow-drop]        Make the project match the file
          schema diff [file]                                   What push would do (same as --dry-run)
          gen types [--lang ts|cs] [-o file]                   TypeScript interfaces or C# records

        Functions
          functions deploy <dir> [--dry-run]                   Each <name>.js/.ts (or npm folder) becomes a function
          functions list                                       Functions and their triggers
          functions logs <name> [--limit n]                    Recent runs and their logs

        Local development
          dev up | down [--volumes] | logs [service] [-f]      docker compose in this folder

        Checks
          audit verify                                         Check the audit log; exits 1 if broken

        Options for every command
          --profile <name>    Use this profile (or ANCHORBASE_PROFILE)
          --url <server>      Use this server (or ANCHORBASE_URL)
          --key <key>         Use this key (or ANCHORBASE_KEY)
          --project <id>      Use this project (or ANCHORBASE_PROJECT)
          --json              JSON output, for scripts (read commands)
          --help              Help for a command

        Exit codes: 0 ok, 1 error, 2 wrong usage.
        """;

    private static readonly Dictionary<string, string> CommandHelp = new(StringComparer.Ordinal)
    {
        ["login"] = """
            anchorbase login --url <server> --key <key> [--profile <name>]

            Checks the key with the server, then saves the server, the key and its project as a profile
            (default: "default") in ~/.anchorbase/config.json, readable only by you. The profile becomes the current one.
            A project key (owner or agent) works for everything in its project. The platform admin key creates projects.

            Example:
              anchorbase login --url http://localhost:5310 --key ab_o1lr2...
            """,
        ["profiles"] = """
            anchorbase profiles               List profiles; * marks the current one
            anchorbase profiles use <name>    Make a profile the current one
            anchorbase profiles remove <name> Forget a profile and its key
            """,
        ["status"] = """
            anchorbase status [--json]

            Shows the server, whether it is up, the key, and the project: tables, rows, changes waiting for approval.
            """,
        ["projects"] = """
            anchorbase projects create <name> [--admin-key <key>] [--url <server>] [--save-as <profile>] [--json]

            Creates a project and prints its owner key, once. Needs the platform admin key: --admin-key,
            ANCHORBASE_ADMIN_KEY, or a profile signed in with it. --save-as saves the owner key as a profile.
            """,
        ["tables"] = """
            anchorbase tables list [--json]
            anchorbase tables show <table> [--json]
            """,
        ["rows"] = """
            anchorbase rows list <table> [--filter <f>]... [--limit 50] [--offset 0] [--order <f>] [--select <a,b>] [--json]

            Filters are PostgREST's: field=op.value, with eq neq gt gte lt lte like ilike in is not.
            Give --filter more than once, or join filters with '&'.

            Examples:
              anchorbase rows list customers --filter "status=eq.active" --order credit_limit.desc
              anchorbase rows list orders --filter "total=gte.100&status=in.(open,held)" --limit 10 --json
            """,
        ["schema"] = """
            anchorbase schema pull [-o anchorbase.schema.json]
            anchorbase schema push [file] [--dry-run] [--allow-drop] [--json]
            anchorbase schema diff [file]

            pull writes every table, field, index and description to a file you can keep in git.
            push compares the file with the project, prints the plan, then makes it: creates tables, adds fields and
            indexes, and updates descriptions. It never drops anything unless you pass --allow-drop. Changes to a
            field's type, required or allowed values are reported, not made.
            """,
        ["gen"] = """
            anchorbase gen types [--lang ts|cs] [-o file] [--namespace Name] [--from anchorbase.schema.json]

            TypeScript interfaces (the default) or C# records for the project's tables, to the screen or a file.
            --from reads a schema file instead of the server.
            """,
        ["functions"] = """
            anchorbase functions deploy <dir> [--dry-run] [--json]
            anchorbase functions list [--json]
            anchorbase functions logs <name> [--limit 10] [--json]

            deploy turns each <name>.js or <name>.ts in the folder into a function called <name>, creating or
            updating it; TypeScript is compiled by the server. A folder <name>/ with a package.json is a function
            with npm packages: run npm install in it, and deploy bundles it with esbuild (through npx, so Node.js
            must be installed) from index.ts, index.js or package.json's main. Packages that need Node itself (fs,
            net, child_process) cannot run in a function; pure JavaScript ones can.
            A <name>.json next to it may hold settings: description, enabled, public, approval, timeoutSeconds,
            schedule, timeZone, topic, retries, missedRuns, jobTimeoutSeconds, concurrency. Settings left out keep
            their current values. Functions on the server that are not in the folder are left alone.
            """,
        ["seed"] = """
            anchorbase seed <file.json|file.csv> --table <table> [--upsert] [--dry-run] [--reason <text>] [--json]

            Loads rows through /sync/push, 500 at a time. JSON: an array of objects (or { "rows": [...] }).
            CSV: a header row of field names; values are turned into each field's type, and an empty cell is left
            out. An "id" key or column becomes the row's id. Rows that exist already are skipped; --upsert
            updates them instead. Every row is audited with the reason.
            """,
        ["dev"] = """
            anchorbase dev up              docker compose up -d
            anchorbase dev down [--volumes] docker compose down (-v deletes the data too)
            anchorbase dev logs [service] [--tail 200] [-f]

            Runs docker compose in the current folder, which must hold the Anchorbase docker-compose.yml.
            """,
        ["audit"] = """
            anchorbase audit verify [--json]

            Checks the project's audit log hash chain, and every row against the log. Exits 1 if anything does
            not match, so it can gate a CI job.
            """,
    };

    private static void WriteHelp(TextWriter output, string? topic = null)
    {
        if (topic is not null && CommandHelp.TryGetValue(topic, out var text))
        {
            output.WriteLine(text);
            return;
        }
        output.WriteLine(MainHelp);
    }
}
