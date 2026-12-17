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

105 integration tests run the real HTTP pipeline, on SQLite by default or on the PostgreSQL container when `ANCHORBASE_TEST_PG` is set. They cover approvals, conflicts, tamper detection (edits to the log, and to rows around it), concurrent writes, sync, region pinning, MCP, A2A (including a handoff between two running instances), storage, realtime, webhooks, schemas, every import source, and accounts: sign-up, confirmation, lockout, reset, invitations, CSRF protection, SSO against a fake identity provider that signs real RS256 tokens, roles and grants for people, field indexes, group commit, GraphQL (filters, paging, references, mutations, per-key schemas) and the REST filters. Newer ones cover silver tables and SQL access, gold tables (deltas, min/max repair, tamper checks), kept import sources, lake export and verification, two regions sharing a control plane (cross-region projects, 421 with the right address, moves, cross-region gold) two servers sharing one database (realtime, broadcast, presence, webhooks delivered once), changing tables and projects (checks against the rows, renames that carry history, grants and gold along, drops that can be restored for a week, and tables rebuilt from the audit log after their rows are gone), the SQL editor (queries on silver, writes and schema changes through the audit log, statements it refuses), edge functions and cron (audited writes, approval, secrets, time and memory limits, a run claimed once when due), jobs (delays, payloads, keys, retries with back-off, failed jobs retried by a person, scheduled retries, missed runs made up once, each or skipped, concurrency across the runner, a dead server's job taken up, agents' jobs held for approval, jobs queued from code), and sign-in for app users (row rules on REST and sync, the publishable key, refresh-token reuse, email confirmation, magic links, recovery, TOTP MFA, an OpenID Connect provider), vectors (the embeddings pipeline through the audit log, search by text and vector, filters, HNSW on PostgreSQL, MCP, embeddings racing a bulk load), streams (ordering by key, long polling, tamper checks, concurrent publishers, consumer groups handing partitions on, approval-held messages, tables as streams, retention, functions on a topic, MCP), the Kafka protocol with Confluent's client (producing, consumer groups, grants and approval, admin tools, table streams, and two servers as one cluster), and Octa (reads with the person's rights, row changes become proposals, schema changes wait for approval, agent keys refused, the OpenAI-style tool loop, small-model slips forgiven). The silver and two-server tests need PostgreSQL and return early on SQLite.
