# Working on Anchorbase

Needs Docker, the .NET 10 SDK and PowerShell 7.

```powershell
docker compose up -d postgres
dotnet run --project src/Anchorbase.Api
```

This runs the app from source, and only PostgreSQL in Docker. If you have already started everything with `docker compose up -d`, stop the app first (`docker compose stop app`): both use port 5310. The two also call themselves different regions (`local` in Docker, `nz-north` from source), and a project only opens in the region that made it: to open projects made from source in Docker, set `ANCHORBASE_REGION=nz-north` in `.env`. Uploaded files are kept apart too, so those won't be there.

PostgreSQL (with pgvector) runs on port 5433. The app listens on `http://localhost:5310` with the dev admin key and signing key from `appsettings.Development.json` (local use only). Without Docker, remove the connection string from that file and it falls back to a SQLite file. Starting a new build upgrades an existing database in place (numbered migrations), on PostgreSQL or SQLite.

## Demo data

- `./scripts/seed-billing.ps1 -FromTestAccounts` fills the **Billing demo** project with billing data: 1,000 customers in six countries, about 3,200 invoices with notes, 1,400 payments and 300 credit reviews. It installs the billing pack, turns silver on (on PostgreSQL) and adds `invoices.notes_vector`, then loads everything through the normal write path, so every row is checked and audited, copied into silver, counted in the pack's gold tables and embedded for search. Change the size with `-Customers 5000`, the project with `-Project`, or sign in as someone else with `-Email` and `-Password`. 1,000 customers (5,955 rows) take about 4.5 seconds on SQLite.
- `docker compose run --rm demo` runs [scripts/demo/demo.sh](../scripts/demo/demo.sh), the demo in the README. `./scripts/demo/demo.sh` also runs it against an app started from source (needs bash, curl, jq and psql).
- `./scripts/demo.ps1` creates a demo project, exercises approvals, conflicts, history and sync, and prints its keys.
- `tools/bench` loads 10 million rows and measures the REST API under load ([BENCHMARKS.md](BENCHMARKS.md)).

## Embeddings

Vector fields with `embedFrom` are filled by a background worker. The default embedder, `hashing`, runs on the server: no text leaves it, and it matches shared words rather than meaning. For semantic search, point it at a model:

```json
"Anchorbase": {
  "Embeddings": { "Provider": "openai", "Endpoint": "https://api.openai.com/v1", "Model": "text-embedding-3-small", "ApiKey": "..." }
}
```

`openai` covers any OpenAI-compatible API (Ollama at `http://localhost:11434/v1`, vLLM, LM Studio); `azure-openai` takes the resource address and the deployment name as `Model`. Text sent to a model leaves the deployment, so use an endpoint in the same region. `GET /v1/residency` and the project's `/embeddings` say where it goes.

## Run the tests

```powershell
dotnet test
$env:ANCHORBASE_TEST_PG = "Host=127.0.0.1;Port=5433;Username=anchorbase;Password=anchorbase-dev"; dotnet test
```

226 integration tests run the real HTTP pipeline, on SQLite by default or on the PostgreSQL container when `ANCHORBASE_TEST_PG` is set; the ones that need PostgreSQL (silver, two servers, database servers, partitions) return early on SQLite. Besides everything below, they cover the agent-safety features: approval policies, two-person approvals, change sets, edits before approving, self-approval refused, dry runs, undo, key expiry, rotation, budgets and pausing, field and row limits, read logging; the audit chain's scheduled and incremental checks, signed anchors, erasure that keeps the chain whole, and SIEM sinks; OAuth for MCP; constraints; app-user policies, claims and storage rules; TypeScript functions; idempotent retries, embeds and keyset paging; preview branches; backups, restores and copies as of a moment; telemetry and health; database servers, organisation limits and the region guard; and the studio search.

Older ones cover approvals, conflicts, tamper detection (edits to the log, and to rows around it), concurrent writes, sync, region pinning, MCP, A2A (including a handoff between two running instances), storage, realtime, webhooks, schemas, every import source, and accounts: sign-up, confirmation, lockout, reset, invitations, CSRF protection, SSO against a fake identity provider that signs real RS256 tokens, roles and grants for people, field indexes, group commit, GraphQL and the REST filters; silver, gold, the lake, two regions sharing a control plane, two servers sharing one database, changing tables and projects, the SQL editor, edge functions, cron and jobs, sign-in for app users, vectors, streams, the Kafka protocol with Confluent's client, and Octa.

### The studio in a browser

[tests/studio](../tests/studio) drives the studio in headless Chromium against a running server: every screen on a desktop and a phone, change sets, edits before approving, two-person approvals, bulk and keyboard approvals, policies and the kill switch, pausing a key, undo, agent activity, erasure, anchors and sinks, the MCP consent page, constraints, app-user policies, resumable uploads through a dropped connection and image thumbnails, branches, backups, the command palette, approvals on a phone, GraphQL totals and live changes, and the admin dashboard. See its README; CI runs them too.

### SDKs and the CLI

Each SDK in [sdk/](../sdk) and the CLI in [tools/cli](../tools/cli) has tests that run against a live server: set `ANCHORBASE_URL` and `ANCHORBASE_ADMIN_KEY`, then `npm test` (TypeScript), `pytest` (Python) or `dotnet test` (.NET and the CLI).
