# Contributing to Anchorbase

Thank you for helping. This page says how to build Anchorbase, how to run the tests, what the code expects of a
change, and how to propose one.

By taking part you agree to the [Code of Conduct](CODE_OF_CONDUCT.md). Report security problems privately, as
[SECURITY.md](SECURITY.md) describes, not in an issue.

## Build it

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). Docker is optional: it gives you PostgreSQL.

```
git clone https://github.com/kartik-ramachandran/Anchorbase.git
cd Anchorbase
dotnet build Anchorbase.slnx
```

Run it from source with PostgreSQL in Docker:

```
docker compose up -d postgres
dotnet run --project src/Anchorbase.Api
```

Then open http://localhost:5310. Without Docker, use a SQLite file instead:

```
# macOS, Linux, Git Bash
ConnectionStrings__Anchorbase="Data Source=anchorbase.db" dotnet run --project src/Anchorbase.Api

# Windows PowerShell
$env:ConnectionStrings__Anchorbase = "Data Source=anchorbase.db"; dotnet run --project src/Anchorbase.Api
```

[docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) has more: ports, regions, demo data and embeddings.

## Run the tests

The tests are integration tests: each test class starts a real host on a throwaway database and calls it over HTTP.
The Kafka tests use Confluent's client against Anchorbase's own Kafka listener, so they need nothing else.

**On SQLite** (the default, nothing to set up):

```
dotnet test Anchorbase.slnx
```

**On PostgreSQL.** Set `ANCHORBASE_TEST_PG` to a connection string **without** `Database=`. Each test host creates a
database of its own. The user needs `CREATEDB` and `CREATEROLE`. With the compose database:

```
docker compose up -d postgres

# macOS, Linux, Git Bash
ANCHORBASE_TEST_PG="Host=127.0.0.1;Port=5433;Username=anchorbase;Password=anchorbase-dev" dotnet test Anchorbase.slnx

# Windows PowerShell
$env:ANCHORBASE_TEST_PG = "Host=127.0.0.1;Port=5433;Username=anchorbase;Password=anchorbase-dev"; dotnet test Anchorbase.slnx
```

Some tests (silver, the SQL editor, two servers sharing a database) need PostgreSQL and return early on SQLite. Run
both if your change touches the database, migrations, realtime or anything that runs on several servers.

The compose database allows 400 connections. Your own PostgreSQL may need more than the default of 100, because every
test host has its own connection pool.

**The studio's JavaScript** has no build step. Check its syntax with:

```
for f in src/Anchorbase.Api/wwwroot/*.js; do node --check "$f"; done
```

CI runs all of these on every push and pull request, and builds the Docker image.

## What the code expects

Read some of the code near your change before writing. These rules hold everywhere:

- **One write path.** Every change to project data, whatever makes it (REST, GraphQL, MCP, sync, imports, edge
  functions, the SQL editor, Octa), goes through permissions, then approval if it needs one, then the audit log.
  Nothing writes rows around it. If your change needs a new way to change data, route it through that path.
- **Every change is audited.** If it changes data, schema, keys, grants or settings, it leaves an audit entry. If you
  add a kind of change, add the audit entry and a test that checks it, and make sure `GET /audit/verify` still passes.
- **Plain-language comments.** Comments and `<summary>` docs say what the code does and why, in short, plain
  sentences: "Keeps Data Protection keys in a folder rather than the control plane." Not how clever it is.
- **The same on PostgreSQL and SQLite,** unless the feature needs PostgreSQL (and then it says so, and its tests
  return early on SQLite).
- **Several servers.** Assume another server is running the same code against the same database. Use the database for
  locks, leases and coordination, not memory.
- **Settings** go in `Anchorbase:...` options with a sensible default, and in the README's Configuration table.
- **Tests** for each new behaviour, in the style of the tests around it: a real host, real HTTP calls.
- **Docs** in the same plain style: what a thing does, its limits, and nothing about how impressive it is.

## Propose a change

1. **Talk first for anything big.** Open an issue (bug or feature) and say what you want to change and why. For a
   small fix, go straight to a pull request.
2. **Fork, then branch** from `main`.
3. **Keep the change focused.** One problem per pull request. Do not mix refactoring with behaviour changes.
4. **Add or update tests and docs** with the code.
5. **Run the tests** on SQLite, and on PostgreSQL if you touched the database.
6. **Open a pull request** and fill in the template. Say what changed, why, and how you tested it.

A maintainer reviews it. CI must pass. Expect questions about the write path and the audit log: they are what
Anchorbase promises.

## License

Anchorbase is licensed under the [Apache License 2.0](LICENSE). By contributing, you agree that your contribution is
licensed under the same terms.
