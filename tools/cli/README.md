# The Anchorbase command line

`anchorbase` works with an Anchorbase server from your terminal and from CI: sign in, create projects, keep your tables in a file next to your code, generate types, deploy edge functions, load seed data, and check the audit log.

It is a .NET global tool. You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

## Install

From this repository:

```
cd tools/cli
dotnet pack Anchorbase.Cli -c Release -o ./nupkg
dotnet tool install -g --add-source ./nupkg Anchorbase.Cli
anchorbase --help
```

To update it after a change, pack again and run `dotnet tool update -g --add-source ./nupkg Anchorbase.Cli`. To remove it: `dotnet tool uninstall -g Anchorbase.Cli`.

Without installing: `dotnet run --project tools/cli/Anchorbase.Cli -- status`.

## Sign in

```
anchorbase login --url http://localhost:5310 --key ab_o1lr2...
anchorbase status
```

`login` checks the key with the server and saves it as a profile in `~/.anchorbase/config.json`. The file holds keys, so only you can read it (mode 600 on Linux and macOS; on Windows, an access list with only your account). Use `--profile <name>` to keep several, `anchorbase profiles` to list them, and `anchorbase profiles use <name>` to switch.

A project key (owner or agent) works for everything in its project. The platform admin key only creates projects.

In CI, skip `login` and set the environment instead:

| Variable | What it is |
|---|---|
| `ANCHORBASE_URL` | The server |
| `ANCHORBASE_KEY` | A project key |
| `ANCHORBASE_PROJECT` | The project, if the key does not say (optional) |
| `ANCHORBASE_PROFILE` | A saved profile to use |
| `ANCHORBASE_ADMIN_KEY` | The platform admin key, for `projects create` |
| `ANCHORBASE_CONFIG_DIR` | Where profiles are kept, instead of `~/.anchorbase` |

`--url`, `--key`, `--project` and `--profile` on any command win over both.

## Commands

| Command | What it does |
|---|---|
| `login --url <u> --key <k> [--profile name]` | Check a key and save it |
| `profiles [use <name> \| remove <name>]` | List, switch or forget profiles |
| `status` | The server, the key, and the project |
| `projects create <name> [--admin-key k] [--save-as profile]` | Create a project; prints the owner key once |
| `tables list` / `tables show <t>` | Tables with row counts; a table's fields and indexes |
| `rows list <t> [--filter f=op.v] [--limit n] [--order f.desc] [--select a,b]` | Rows, with PostgREST filters |
| `schema pull [-o file]` | Write every table, field, index and description to `anchorbase.schema.json` |
| `schema push [file] [--dry-run] [--allow-drop]` | Make the project match the file, plan first |
| `schema diff [file]` | The plan only |
| `gen types [--lang ts\|cs] [-o file]` | TypeScript interfaces or C# records |
| `functions deploy <dir> [--dry-run]` | Each `<name>.js` becomes a function |
| `functions list` / `functions logs <name>` | Functions; a function's recent runs and logs |
| `seed <file.json\|file.csv> --table <t> [--upsert]` | Load rows, 500 at a time |
| `dev up \| down \| logs` | `docker compose` in the repository folder |
| `audit verify` | Check the audit log; exits 1 if it is broken |

Read commands take `--json`. `anchorbase <command> --help` explains each one.

Exit codes: `0` ok, `1` error (including a broken audit log), `2` wrong usage.

## Examples

### A project from nothing

```
anchorbase projects create Billing --url http://localhost:5310 --admin-key dev-admin-key --save-as billing
anchorbase schema push
anchorbase seed customers.csv --table customers
anchorbase rows list customers --filter "status=eq.active" --order credit_limit.desc --limit 10
```

### Schema as code

```
anchorbase schema pull                 # writes anchorbase.schema.json; commit it
# edit the file: add a table, a field, an index
anchorbase schema push --dry-run       # see the plan
anchorbase schema push                 # make it
```

The file looks like this:

```json
{
  "version": 1,
  "tables": [
    {
      "name": "customers",
      "description": "People who buy",
      "fields": [
        { "name": "name", "type": "string", "required": true },
        { "name": "credit_limit", "type": "number" },
        { "name": "status", "type": "string", "values": ["active", "on_hold", "closed"] }
      ],
      "indexes": [ { "fields": ["status", "credit_limit"] } ]
    }
  ]
}
```

Field types: `string`, `number`, `integer`, `boolean`, `date`, `datetime`, `json`, `vector`. A field may also have `values`, `description`, `references` (another table), and for vectors `dimensions` and `embedFrom`.

`push` creates tables (tables others refer to first), adds fields and indexes, and updates descriptions. It never drops a table, field or index unless you pass `--allow-drop`; without it, what is on the server but not in the file is listed and kept. A change to a field's type, `required` or `values` is reported, not made: it can fail on existing rows, so do it in the studio or with `PATCH /collections/{t}/fields/{f}`. Indexes are matched by their fields; the server names them. If a step fails, `push` stops there and exits 1.

### Types

```
anchorbase gen types -o src/anchorbase.ts
anchorbase gen types --lang cs --namespace Shop.Data -o Data/Tables.cs
anchorbase gen types --from anchorbase.schema.json     # from the file, no server needed
```

### Functions

```
functions/
  close-order.js        export default async (req, ctx) => { ... }
  nightly-report.js
  nightly-report.json   { "schedule": "0 2 * * *", "timeZone": "Pacific/Auckland", "description": "..." }
```

```
anchorbase functions deploy functions
anchorbase functions logs nightly-report --limit 5
```

A `<name>.json` may hold `description`, `enabled`, `public`, `approval`, `timeoutSeconds`, `schedule`, `timeZone`, `topic`, `retries`, `missedRuns`, `jobTimeoutSeconds` and `concurrency`. Settings left out keep their current values. Functions that are already the same are left alone, and functions on the server that are not in the folder are never deleted.

### Seed data

JSON is an array of objects (or `{ "rows": [...] }`). CSV has a header row of field names; cells are turned into each field's type, and an empty cell is left out. An `id` key or column becomes the row's id. Rows load through `/sync/push`, 500 at a time, each audited with a reason (`--reason` to set it). Rows that exist already are skipped; `--upsert` updates them instead. If the key's changes need approval, the rows wait in Approvals.

### CI

```yaml
- run: |
    dotnet pack tools/cli/Anchorbase.Cli -c Release -o ./nupkg
    dotnet tool install -g --add-source ./nupkg Anchorbase.Cli
- run: |
    anchorbase schema diff
    anchorbase audit verify
  env:
    ANCHORBASE_URL: ${{ secrets.ANCHORBASE_URL }}
    ANCHORBASE_KEY: ${{ secrets.ANCHORBASE_KEY }}
```

### Local server

In a clone of this repository:

```
anchorbase dev up          # docker compose up -d: PostgreSQL and the server on http://localhost:5310
anchorbase dev logs app -f
anchorbase dev down        # add --volumes to delete the data too
```

## Tests

The tests run every command in-process. Most need a running server:

```
ANCHORBASE_TEST_URL=http://localhost:5310 ANCHORBASE_TEST_ADMIN_KEY=dev-admin-key dotnet test tools/cli/Anchorbase.Cli.Tests
```

Each test creates projects of its own. Without the two variables, the server tests are skipped and the rest still run.

## License

MIT ([LICENSE](LICENSE)). The Anchorbase server itself is Apache 2.0.
