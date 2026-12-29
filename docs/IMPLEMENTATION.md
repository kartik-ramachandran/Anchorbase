# Implementing Anchorbase

For the people who will run Anchorbase and connect agents and apps to it: how it is built, which way to deploy it, how to roll it out in an organisation, and how to operate it. The [README](../README.md) is the place to start; [DEPLOYMENT.md](DEPLOYMENT.md) has the server and cloud details.

- [1. How it is built](#1-how-it-is-built)
- [2. Choosing a deployment](#2-choosing-a-deployment)
- [3. Rolling it out](#3-rolling-it-out)
- [4. Designing access](#4-designing-access)
- [5. Operating it](#5-operating-it)
- [6. Known gaps](#6-known-gaps)
- [7. Troubleshooting](#7-troubleshooting)

## 1. How it is built

### The parts

```mermaid
flowchart LR
  subgraph Callers
    A[Agents<br/>MCP · REST · A2A]
    P[People<br/>the studio]
    U[Your app's users<br/>REST · GraphQL · realtime]
  end
  subgraph Region["A region (e.g. nz-north)"]
    S1[Anchorbase server]
    S2[Anchorbase server]
    DB[(PostgreSQL<br/>data plane)]
    F[(Files<br/>disk · S3 · Azure Blob)]
  end
  C[(Control plane<br/>people · organisations · project directory)]
  A --> S1
  P --> S1
  U --> S2
  S1 --> DB
  S2 --> DB
  S1 --> F
  S1 --> C
  S2 --> C
```

| Part | What it is | Holds |
|---|---|---|
| **Anchorbase server** | One .NET 10 process: the API, the studio (static files), and background workers. Stateless: run as many as you need behind a load balancer. | Nothing of its own |
| **Data plane** | Per region: the region's own (home) database, plus **a database of its own for every project** on the same server | The home database: where each project lives, and projects made before per-project databases. Each project's database: its tables, rows, audit log, keys (hashed), proposals, files' metadata, functions, app users, silver schema, gold tables |
| **Control plane** | One PostgreSQL database shared by every region (in a single-region install, it is the data plane) | People, organisations, memberships, sessions, SSO settings, the directory of where each project and key lives, encryption keys |
| **File store** | Disk, S3 (or anything that speaks S3) or Azure Blob, in the region | Uploaded files, lake exports, kept import sources |

The background workers run in every server and coordinate through the database, so any number of servers can run them:

| Worker | Does |
|---|---|
| Webhook dispatcher | Delivers changes to webhooks in order, with retries; a lease keeps each webhook on one server |
| Gold refresher | Brings gold tables up to date from the audit log |
| Lake exporter | Exports new audit entries to Parquet (when set to run on a timer) |
| Embedding worker | Computes vectors for rows whose text changed |
| Cluster bus | PostgreSQL `LISTEN`/`NOTIFY` between servers, for realtime and presence |
| Function scheduler | Queues a job for each cron occurrence that is due, once whichever server sees it, and makes up missed runs as the function says |
| Job runner | Runs due jobs under a lease, at most each function's concurrency at once across servers; retries with back-off; holds jobs out of attempts as failed |
| Dropped-table purger | Deletes dropped tables' rows when their restore window ends |
| Stream retention | Removes expired messages from the front of each partition, every minute |
| Topic triggers | Runs functions on their topic's new messages, as members of one consumer group across servers |
| Kafka listener (when on) | Speaks the Kafka protocol on port 9092; servers register in the home database and share partitions and group coordination |

On start, each server upgrades its databases' tables (numbered migrations, under a PostgreSQL advisory lock so several servers starting at once never run one twice), and creates anything new.

### How a write happens

Every change, from any door (REST, GraphQL, MCP, A2A, SQL, a function, an import, the studio, Octa), goes the same way:

1. **Who is asking.** The key, session or app-user token becomes a *principal*: owner, agent, person (with a project role) or app user (with row rules).
2. **May they.** The principal's grant for the table decides: refused, applied, or held for approval. App users are also held to their row rules (a new row gets their id; they touch only their own).
3. **Is it valid.** The row is checked against the table's fields: types, required fields, allowed values, and references to rows that exist. An update or delete with a `baseVersion` is refused if the row has moved on.
4. **Held, or applied.** If the grant needs approval, the change becomes a *proposal* and nothing else happens until a person decides. Otherwise:
5. **One transaction.** Under the project's lock (its project row, with an optimistic concurrency stamp), Anchorbase writes the row, its silver copy and an audit entry, and commits them together. Concurrent changes to one project are put in order, so the audit log is a single chain.
6. **Afterwards.** Realtime listeners, webhooks, gold tables and embeddings pick the change up from the log.

### The audit chain

Each audit entry records its sequence number, time, actor (id, name, kind), action, table, row, the row before and after, and a detail. Its hash is SHA-256 over all of those fields, length-prefixed, *and the previous entry's hash*. So:

- Editing or deleting any entry breaks the hash of every entry after it.
- The project keeps the head of the chain (its latest sequence number and hash). Removing entries from the end shows as a mismatch with the head.
- **The check** (`GET /v1/projects/{id}/audit/verify`) walks the chain, then compares every row with the state the log says it should have. A row edited directly in the database, added, deleted or rolled back around Anchorbase is reported with the field that differs. Later legitimate changes don't hide it: it stays reported until a person sets that field through Anchorbase.

What the check cannot catch: someone with full control of the database who rewrites the rows *and* recomputes every hash. Keep the head hash (or the lake's Parquet copy of the log) somewhere they can't reach, and compare.

### The data layers

- **Silver.** Per project, a PostgreSQL schema with a typed table per table (`sales.orders` becomes `sales__orders`), written in the same transaction as each change. The project's own database role may only read it. It powers the SQL editor, BI connections, and fast filters.
- **Gold.** Aggregates (count, sum, average, min, max by group) maintained incrementally from the audit log. Each one says which audit entry it is built to, and can be rebuilt from the chain and compared.
- **Lake.** The audit log exported as Parquet files, to the file store. A copy of the history outside the database, which also serves as the outside record of the chain.

### Regions

A region is a deployment with its own data plane and file store. The control plane's directory says which region each project lives in.

- A request that reaches the wrong region is refused with `421` and the right address (also in the `Anchorbase-Region-Endpoint` header). Data is never served from, or written to, a region that doesn't hold it.
- IDs are prefixed random 128-bit values (`prj_…`, `usr_…`), unique across regions.
- A move (`POST /v1/projects/{id}/move`) pauses the project's writes, copies it, has the receiving region check the whole chain and record the move in it, rebuilds silver and gold there, and only then removes the old copy.

### Security model

| | |
|---|---|
| **Keys** | Random 256-bit, shown once, stored as SHA-256 hashes |
| **Passwords** | PBKDF2-SHA256, 600,000 iterations by default; lockout after repeated failures; sign-in endpoints rate-limited per address |
| **Sessions** | HTTP-only cookies; every cookie-authenticated change must carry the studio header, so other sites cannot forge requests |
| **Secrets at rest** | SSO client secrets, silver passwords, function secrets and app-user signing secrets are encrypted with ASP.NET Core Data Protection; the keys live in the control plane, optionally encrypted with a certificate |
| **Outbound calls** | Webhooks, remote agents, functions' `fetch` and providers go through a network guard that refuses private and local addresses, unless the deployment allows them |
| **Edge functions** | A JavaScript engine with no file system and no .NET access, a memory guard (a run that allocates more than 256 MB in a second, or meets a server short of memory, is stopped), a time limit and a recursion limit; changes go through the normal write path as the function's own agent identity |
| **SQL** | Queries run as a per-project role that can only read silver; writes are re-run through Anchorbase |
| **App users** | HS256 JWTs signed per project; refresh tokens rotate, and reusing one ends the session; app users reach only rows, GraphQL, realtime, sync, functions and sign-in, never history, the audit log or administration |

## 2. Choosing a deployment

### What you need

- **PostgreSQL 15 or newer.** Managed (Azure Database for PostgreSQL Flexible Server, Amazon RDS or Aurora, Google Cloud SQL or AlloyDB) or your own. Create an empty database and a user that owns it; Anchorbase creates its tables. Optional: the `vector` extension (pgvector), and `CREATEROLE` for the user (per-project read-only SQL logins). On Azure, allow-list `vector` in `azure.extensions`.
- **Somewhere to run a container or .NET 10**: a VM, Kubernetes, Azure Container Apps or App Service, AWS ECS or App Runner, Google Cloud Run. Build the image from the repository's `Dockerfile`.
- **A file store** in the same region: S3, Azure Blob, or a backed-up disk.
- **HTTPS** in front, **SMTP** for email.

PostgreSQL is **not** inside the Anchorbase image. `docker compose up` starts one next to it for trying things out; in production you provide it.

### Five shapes

| Shape | When | How |
|---|---|---|
| **One server** | A team, a pilot | One Anchorbase container and one PostgreSQL (its login needs `CREATEDB`, so each project gets a database of its own). Back up the server and the file store. |
| **Several servers, one region** | More traffic, no downtime for upgrades | Run more Anchorbase containers against the same database, behind a load balancer. Nothing else to set: background work coordinates through PostgreSQL. `LISTEN` needs a direct connection or session pooling (not PgBouncer's transaction pooling). |
| **Several regions** | Data must stay in a country | One deployment (servers, PostgreSQL, file store) per region, plus a shared control plane. Set `Regions`, `InterRegionKey` and `CookieDomain`. People sign in once and work in every region. |
| **A dedicated region for one organisation** | A large customer wants its own database | Treat a region as a *cell*: give the organisation its own deployment (`acme-nz`), joined to the shared control plane. Their data shares no database with anyone's; load, backups and maintenance windows are theirs. Move their existing projects over with a project move. See [the gap below](#6-known-gaps) about reserving the region. |
| **Self-hosted by the customer** | Banks, insurers, government: nothing may leave their network | They run Anchorbase themselves (Apache 2.0): their PostgreSQL, their keys, their own control plane. You support it instead of hosting it. |

### Sizing

Measured on one machine with one PostgreSQL ([BENCHMARKS.md](BENCHMARKS.md)): around 4,500 reads and 300 single-row writes a second per project, and about 7,500 rows a second in batches. Writes to one project are in order, so one project's write rate is bounded by one PostgreSQL primary; different projects write in parallel. Reads scale with more Anchorbase servers. Large deployments haven't been measured: test with your own data before you promise numbers.

## 3. Rolling it out

A path that has worked well: start with agents that only read, add approval-gated writes, and loosen only what has earned it.

### Phase 1: Set up (a day)

- [ ] Deploy (one server is fine), with your own secrets, HTTPS, SMTP and backups ([Going to production](../README.md#going-to-production)).
- [ ] Create the organisation; invite the people who will approve changes. Turn on SSO if you have an identity provider, and require it.
- [ ] Decide regions. If data must stay in a country, set up that region first: moving later works, but starting right is simpler.

### Phase 2: Model the data (days)

- [ ] Create a project per application or team. Keep unrelated data in separate projects: separate keys, separate audit chains.
- [ ] Import from what exists (SQL dump, CSV or a live database), or create tables, or start from a domain pack. Check the fields' types, required fields, allowed values and references: these are what stop an agent writing nonsense.
- [ ] Group tables into schemas (`sales.orders`) where it helps grant them together.
- [ ] Add indexes on the fields agents and apps filter by.

### Phase 3: Connect agents, read-only (a week)

- [ ] One agent key per agent, never shared: each key's actions are signed with its name in the audit log.
- [ ] Grant reads only, on the tables the agent needs.
- [ ] Connect over MCP (or REST, or A2A). Watch what the agent asks for in the audit log.

### Phase 4: Writes with approval (weeks)

- [ ] Grant writes on the tables the agent should change, with **needs approval** on.
- [ ] Make sure the agent sends a reason with every change: approvers see it.
- [ ] Agree who approves what, and how quickly. Proposals for rows that changed meanwhile are refused at approval, so stale ones are safe to leave.
- [ ] Run the audit check on a schedule from the start.

### Phase 5: Loosen what has earned it

- [ ] Where an agent's proposals are approved as a matter of routine, turn off approval for that table (and only that table). Keep it on where mistakes are expensive.
- [ ] Add webhooks, realtime or functions to react to changes.
- [ ] If your own app's users need to sign in, turn on Authentication and write row rules (start closed; open table by table).

### Before go-live

- [ ] Restore a backup to a scratch database and run the audit check on it.
- [ ] Rotate any key that was ever shared in a chat or a ticket.
- [ ] Write down where the head hash (or lake copy) is kept, and who can reach it.
- [ ] Check `GET /v1/residency` says what you promise customers.

## 4. Designing access

### Agent keys

| Pattern | Grant |
|---|---|
| A researcher that reads and reports | `read` on the tables it needs |
| A clerk whose changes a person checks | `read`, `write`, **needs approval** |
| A trusted, narrow job (fix postcodes) | `write` without approval, on one table |
| Never deletes | leave `delete` off: deletes are refused outright |
| A whole area | grant `sales.*` instead of each table |

Agents can't approve, can't change tables, and can't read the audit log.

### People

| Role in a project | Can |
|---|---|
| admin | Everything, including tables, keys and settings |
| editor | Change data directly, approve proposals |
| viewer | Read |
| custom | Exactly the grants listed (and optionally approve) |

A custom grant can say a person's own changes need approval too, for junior staff.

### Your app's users (row rules)

| Want | Rule on the table |
|---|---|
| Each user's own notes | read **own rows**; add, change, delete own; owner field `owner_id` |
| A public catalogue | anyone reads **all rows**; no writes |
| A shared board everyone signed in can read, each posts their own | read **all rows**; add; change and delete own |
| Admin-only data | no rule: closed to app users |

Turn on **Require an authenticator for data** where accounts need MFA.

## 5. Operating it

| Task | How |
|---|---|
| **Health** | `GET /health` (200 when the server answers). Watch the logs for warnings from the workers. |
| **The audit check** | Call `GET /v1/projects/{id}/audit/verify` with an owner key on a schedule (any scheduler, or a CI job); alert when `valid` is false. It reads every row, so run it off-peak on large projects. |
| **Backups** | PostgreSQL point-in-time restore, plus the file store. Restoring a backup rolls the audit log back too: your outside copy of the head hash will then be ahead of the database. That is expected; record that a restore happened, and why. |
| **Upgrades** | Back up, then replace the containers. Migrations run on start, once, under a lock. Roll servers one at a time. |
| **Keys** | Revoke and replace agent keys from **Access**. Revoking takes effect at once on that server and within 10 seconds on others. |
| **Encryption keys** | Kept in the control plane; set `KeysCertificatePath` to encrypt them at rest. Losing them means re-entering SSO secrets, function secrets, and silver passwords (turn silver off and on). |
| **App-user secrets** | **New signing secret** under Authentication signs every app user out. |
| **Jobs** | Failed jobs wait for a person: the studio's **Jobs** (under Edge functions) shows how many, with Retry and Cancel. Alert on `GET /jobs?status=failed` if nobody looks at the studio daily. Finished jobs are deleted after `Anchorbase:Jobs:RetentionDays`. |
| **Streams** | Watch consumer-group lag in the studio (**Streams**, or `GET /streams/groups`). Lag that keeps growing means consumers are too few or failing. **Check chain** on a topic (or `/verify`) belongs in the same schedule as the audit check. Retention keeps topics' size in hand; a topic kept forever grows forever. |
| **Kafka listener** | Give it TLS outside a private network. Each server needs its own `NodeId` and advertised name, reachable by clients. Kafka keys are checked again every minute, so a revoked key's connections close within a minute. |
| **Dropped tables** | Restorable for `DroppedTableDays`, then their rows are deleted. They can still be rebuilt from the audit log. |
| **Erasing data** | Deleting a row keeps its history; **erasing** it (`POST /erase`, or **Erase…** in the row's drawer) removes the row and the data in its audit entries for good, and the chain still verifies. Backups taken earlier keep the data until they expire, so set `Backups:KeepDays` to what your erasure promise allows. |
| **Backups** | Each project is backed up daily and every backup is read back and checked (**Settings → Backups**). Turn on PostgreSQL's own point-in-time recovery as well, and rehearse a restore ([DEPLOYMENT.md](DEPLOYMENT.md#backups-and-point-in-time-recovery)). |
| **Approvals that don't wait forever** | Set who is told about new proposals and how soon they are reminded under **Rules & safety**. Proposals lapse after `ProposalLifetimeHours` (default a week), so a forgotten one never applies months later. |
| **Watching agents** | **Agent activity** shows each agent's reads and changes. Give agent keys an expiry and a daily write budget; a key far over its usual rate is paused automatically, and **Stop all agents** (under **Rules & safety**) stops every one at once. |
| **Telemetry** | Point `OTEL_EXPORTER_OTLP_ENDPOINT` at your collector; alert on `anchorbase.writes.refused` rising and on failed audit checks. |

## 6. Known gaps

Things to know before promising them to anyone:

- **Database servers are registered, not created.** Anchorbase places projects on servers you register; it doesn't create cloud servers, and a project stays on the server it was made on.
- **One project, one primary.** A single project can't be spread across database servers.
- **App sign-in:** no phone sign-in; policies are filters over the row, the user and their claims, not arbitrary SQL.
- **Functions:** a JavaScript sandbox, not Node: TypeScript is compiled without type checks, and npm packages must bundle into one file without Node's own modules.
- **No independent security review yet.** Read [SECURITY.md](../SECURITY.md) for how to report a problem.
- **Streams:** PostgreSQL rows, not Kafka's log files, so tens of thousands of messages a second per server, not millions. At least once, no transactions, no compaction, gzip only. See [STREAMS.md](STREAMS.md#what-it-is-not).
- **SQL:** no SQL functions, triggers, extensions or `GRANT`.

[All known limits](FEATURES.md#known-limits).

## 7. Troubleshooting

| You see | It means |
|---|---|
| `202 Accepted` on a write | It needs approval: it is in **Approvals** |
| `409 Conflict` | The row changed since your `baseVersion`, or a proposal's row changed before it was approved. Read it again |
| `421` with an `endpoint` | The project lives in another region: call that address |
| `403` "App users reach rows, GraphQL…" | An app user's token on an admin endpoint |
| `403` with `mfa_required` | The project requires an authenticator and the user hasn't used one this session |
| `403` with `quota` | The organisation's limit on projects, rows or file bytes is reached: see **Settings → Usage and limits** |
| `403` with `region_not_allowed` | The organisation keeps its data in other regions |
| `403` "This key has been paused" | The key was paused by a person or for going far over its usual rate: resume it under **Access** |
| `423` "agents paused" | Someone pressed **Stop all agents** under **Rules & safety**; people and owner keys carry on |
| `409` `part_of_change_set` | The change belongs to a change set, which is approved or rejected whole |
| The server stops at start, "belongs to region" | `Anchorbase:Region` doesn't match the region recorded in the database: check the connection string |
| "silver has no SQL access" | The database user may not create roles. Grant `CREATEROLE`, then turn silver off and on under Data layers |
| Vector search is slow | pgvector isn't available: install or allow-list the `vector` extension and restart |
| Emails don't arrive | No SMTP host: they are in the outbox (`/dev/outbox` in Development) |
| SSO or a sign-in provider fails at the callback | The callback address registered with the provider doesn't match the one the studio shows |
| `docker compose up` fails on the port | Something else uses 5310 or 5433: set `ANCHORBASE_PORT` or `ANCHORBASE_PG_PORT` in `.env` |
