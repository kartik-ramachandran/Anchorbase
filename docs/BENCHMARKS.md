# Anchorbase and Supabase's data API, side by side

Measured on 10 December 2026. Both systems serve the same 10 million rows from the same PostgreSQL server on the same machine, and the same load generator (`tools/bench`) drives both. The raw results are in [benchmarks/2026-12-10](benchmarks/2026-12-10).

**In short:** Supabase's data API (PostgREST) reads about 1.3 to 1.8 times faster and writes single rows about 15 times faster. Two things make up the write gap, and we have not measured the split. Anchorbase does more on every write: it checks the row against its table, writes it, appends a hash-chained audit entry, and keeps a typed copy (silver) in step, all in one transaction, with every write to a project in one ordered queue so the audit chain stays linear. It also makes extra round trips to the database that it need not.

**This compares different amounts of work.** PostgREST ran with no audit trail, which is how it comes; Supabase can add one with triggers or an extension. A fairer test of the write path would turn that on. We have not run it.

## What was measured

| | Anchorbase | PostgREST (Supabase's data API) |
|---|---|---|
| Version | this repository, 10 December 2026, Release build | PostgREST 16.7 (Docker image `postgrest/postgrest:latest`) |
| Data | 10.05 million invoices in one project (JSONB rows, in the shared `Records_legacy` partition, where projects this big stay), with a typed silver copy of all 10 million | 10.1 million invoices in a plain typed table |
| Indexes | primary key, plus a field index on region and lines | primary key, plus an index on region and lines |
| Per write | validation, the row, a SHA-256 hash-chained audit entry, the silver row | the row |
| Database connections | the app's pool | 32 |

**Machine:** AMD Ryzen AI MAX+ PRO 395 (16 cores, 32 threads), 96 GB RAM, Windows 11 Enterprise. PostgreSQL 17.12 with pgvector, in Docker Desktop 29.10 (default settings: `shared_buffers` 128 MB, `synchronous_commit` on). Anchorbase runs on .NET 10 on Windows; PostgREST runs in Docker. Both are reached on `127.0.0.1`, and each scenario runs for 15 seconds after a 2-second warm-up.

## Requests one at a time (32 clients at once)

| Scenario | Anchorbase | PostgREST | PostgREST ahead by |
|---|---|---|---|
| Get a row by id | 4,515 req/s · p50 6.6 ms · p99 14.4 ms | 5,686 req/s · p50 4.9 ms · p99 16.3 ms | 1.3× |
| Filter on two indexed fields (50 rows) | 2,493 req/s · p50 12.1 ms · p99 25.6 ms | 4,593 req/s · p50 6.3 ms · p99 15.7 ms | 1.8× |
| Newest 50 rows | 2,779 req/s · p50 11.0 ms · p99 20.4 ms | 5,023 req/s · p50 5.9 ms · p99 13.6 ms | 1.8× |
| Insert one row | 306 req/s · p50 99.5 ms · p99 159.8 ms | 4,725 req/s · p50 6.3 ms · p99 12.5 ms | 15× |
| Update one row | 298 req/s · p50 101.7 ms · p99 171.7 ms | 4,702 req/s · p50 6.4 ms · p99 12.5 ms | 16× |

No request failed in any scenario.

## Many rows at once (500 rows per request, 4 clients at once)

| | Anchorbase (`/sync/push`) | PostgREST (array insert) |
|---|---|---|
| Requests | 15 req/s · p50 253 ms · p99 394 ms | 150 req/s · p50 24 ms · p99 55 ms |
| Rows | about 7,500 rows/s | about 75,000 rows/s |

Into a small project (its own partition, a few thousand rows) a 500-row push takes about 105 ms, about 4,500 rows a second, or 5,000 with silver off. A demo seed of 3,353 rows across four tables loaded in 1.6 seconds.

## Reporting tables and SQL (Anchorbase only)

| | Time |
|---|---|
| Define a gold table over 10 million rows (count, average, min and max by region) and build it | 7.9 s, once; after that it follows the audit log |
| Read a gold figure, 32 clients at once | 1,806 req/s · p50 16.3 ms · p99 49.7 ms |
| Silver SQL: `count(*)` over 10 million rows | 191 ms |
| Silver SQL: group by region, average amount, over 10 million rows | 518 to 597 ms |
| Silver SQL: filter on region and lines, top 10 by amount | 239 to 327 ms |

PostgREST was not measured on these: it needs a view, a function or its aggregate setting turned on, and Supabase also gives you the SQL itself.

## Why single-row writes cost more, and what comes next

- **One ordered queue per project.** Each project's audit log is a hash chain, so its writes are applied one after another. Concurrent writes are grouped into one transaction and one commit, but each still makes about two round trips (read the row, save it). PostgREST writes over 32 independent connections with no chain to keep. Writes to different projects do run in parallel.
- **Three writes per row:** the row, its audit entry and its silver copy. Turning silver off (per project, or `Anchorbase:SilverByDefault`) removes the third, which made a 500-row push about 10% faster.
- **Since this run** (not yet measured against PostgREST again): a group of writes now reads the project's approval rules once rather than once per write, and a row whose id the server makes is not looked up first. On a local PostgreSQL with a small project (Release build, 32 clients) that took single-row writes from about 4 database commands each to about 2.3, at 318 to 413 writes a second. Those figures are from a different machine and table than the ones above, so they are not comparable with them; rerun `tools/bench` for that.
- **Next:** save a whole group of writes at once (one round trip for the group, not one per write), which we expect to roughly double single-row write throughput (an estimate), and keep typed tables as the store itself (Phase 1), which removes the JSONB layer.

## How the numbers moved today

Same machine, Anchorbase only.

| | Start of the day | End of the day |
|---|---|---|
| Demo seed, 3,353 rows | 43 s | 1.6 s |
| Push of 500 rows into a small project | about 800 ms | about 105 ms |
| Push of 100 rows | about 190 ms | about 50 ms |

The biggest single change was the connection customer: on Windows, `localhost` resolves to IPv6 first, and Docker Desktop's IPv6 port forwarding holds back every upload larger than one network packet for about 40 ms. Connecting to `127.0.0.1` removes it. A Linux server next to its database never has this problem.

## Caveats

- One machine, one run per scenario, Docker Desktop on Windows, PostgreSQL with its default settings. Production numbers on Linux, with PostgreSQL tuned and next to the app, will differ for both systems.
- The 10 million benchmark rows were loaded straight into the database by `tools/bench/seed-*.sql`, not through the API, so the benchmark project's audit log does not cover them, and its audit check fails. Nothing here measures that check.
- PostgREST was run with its defaults and a 32-connection pool; Supabase's hosted platform adds its own gateway in front of PostgREST.

## Reproduce

In PowerShell 7, from the repository's folder. Needs Docker and the .NET 10 SDK.

```powershell
# Start Anchorbase from source, with only PostgreSQL in Docker. Leave this running and use a second window.
docker compose up -d postgres
$env:ASPNETCORE_ENVIRONMENT = 'Development'; $env:ASPNETCORE_URLS = 'http://localhost:5310'
dotnet run -c Release --no-launch-profile --project src/Anchorbase.Api

# Load 10 million rows on each side.
$project = ./tools/bench/new-project.ps1 6>&1 | Select-Object -Last 1
Get-Content tools/bench/seed-anchorbase.sql | docker compose exec -T postgres psql -U anchorbase -v project=$project -v rows=10000000
docker compose exec -T postgres createdb -U anchorbase benchref
Get-Content tools/bench/seed-postgrest.sql | docker compose exec -T postgres psql -U anchorbase -d benchref -v rows=10000000

# Start PostgREST on the same server.
docker run -d --name postgrest-bench --network anchorbase_default -p 127.0.0.1:3001:3000 `
  -e PGRST_DB_URI=postgres://anchorbase:anchorbase-dev@postgres:5432/benchref -e PGRST_DB_ANON_ROLE=anon `
  -e PGRST_DB_SCHEMAS=public -e PGRST_DB_POOL=32 postgrest/postgrest:latest

# Measure.
cd tools/bench/Bench
dotnet run -c Release -- --label main --seconds 15 --concurrency 32 --targets anchorbase,postgrest --scenarios get,filter,latest,insert,update
dotnet run -c Release -- --label bulk --seconds 15 --concurrency 4 --targets anchorbase,postgrest --scenarios bulk
```

The network name starts with the name of the folder: `anchorbase_default` here. `new-project.ps1` writes the project's id and owner key to `data/bench/project.json`, which is not committed. The published numbers were taken with silver on over all 10 million rows; a project seeded this way has silver only for rows written through Anchorbase, unless you turn it off and on again (about 8 minutes).

While PostgREST holds its 32 connections, stop it before running the test suite against the same server: the suite needs more than the connections left.
