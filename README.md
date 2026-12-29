# Anchorbase

**Let AI agents change your business data, safely.**

An agent asks to change something. A person approves or rejects it. Every change is on the record, and if someone goes around the system and edits the database directly, Anchorbase tells you which field changed.

It's a backend on PostgreSQL (REST, GraphQL, MCP, Agent2Agent, realtime, Kafka-style streams, SQL, edge functions, and sign-in for your own app's users) with a browser studio for the people in charge.

![The demo: an agent tries to raise a customer's credit limit from $5,000 to $50,000, the change is held, a person rejects it, someone edits the database directly, and Anchorbase catches it](docs/images/demo.gif)

> **Early preview.** Fine to try and to build on; not yet proven in production. Read [Before you rely on it](#before-you-rely-on-it).

Open source: the server is [Apache 2.0](LICENSE), and the client libraries, CLI and VS Code extension are MIT. What changed in each version is in the [changelog](CHANGELOG.md).

**[The overview site](https://kartik-ramachandran.github.io/Anchorbase/)** explains why Anchorbase exists, how it works, and what it means for the people who would run it. **[The gallery](https://kartik-ramachandran.github.io/Anchorbase/gallery.html)** has every screen of the studio.

## Contents

- [What you get](#what-you-get)
- [Do I need to install PostgreSQL?](#do-i-need-to-install-postgresql)
- [Run it](#run-it): [with Docker](#1-with-docker-postgresql-included) · [from source](#2-from-source-with-your-own-postgresql) · [without a database](#3-without-a-database-sqlite-to-look-around)
- [The ideas in five minutes](#the-ideas-in-five-minutes)
- [Your first project, start to finish](#your-first-project-start-to-finish)
- [Connecting agents](#connecting-agents): MCP · REST · Agent2Agent
- [The API](#the-api): keys · rows and filters · GraphQL · realtime · streams and Kafka · storage · webhooks · SQL · functions · app sign-in · imports
- [The studio](#the-studio)
- [Octa, the assistant](#octa-the-assistant)
- [Configuration](#configuration)
- [Going to production](#going-to-production)
- [Is it for you?](#is-it-for-you) · [Speed](#speed) · [Before you rely on it](#before-you-rely-on-it)
- [More documentation](#more-documentation) · [Working on it](#working-on-it) · [License](#license)

## What you get

| | |
|---|---|
| **Approvals** | Per table, per key: an agent's change is applied, or held as a proposal with its reason until a person approves or rejects it. Agents can never approve, and nobody approves their own change. If someone changed the same fields while it waited, it is refused, so old proposals never overwrite newer work. If a row it points at changed (the customer on an invoice), the approver sees what changed, and a delete that would now take more rows with it needs a fresh confirmation. |
| **Rules for agents** | Policies decide by what a change does (`credit_limit increases_by_pct 20` needs two people; deleting a paid invoice is refused), and can stop a waiting change if a related field moves (`stopIfChanged: ["customer.status"]`). Changes go as one change set, can be tried first (dry run) and undone afterwards. Keys can see only some fields and rows, expire, rotate, have a daily budget, and are paused automatically if they run wild; one switch stops every agent. Agents can propose new tables and fields, and their file uploads can wait for approval too. Everything an agent reads is logged. |
| **A tamper-evident audit log** | Every change, with its before, after, author and reason, in a hash chain. It is checked on a schedule, its head is signed and published outside the database, and one click checks the chain and every row against it, naming any field edited directly in the database. A person's data can be erased without breaking the chain, and the log streams to Splunk, Datadog or any SIEM. |
| **An API agents can use** | REST (PostgREST-style filters, embedded related rows, keyset paging, idempotent retries), GraphQL (aggregates, keyset cursors, subscriptions), read-only SQL held to each key's grants, MCP for AI agents (with keys or OAuth), Agent2Agent for agent-to-agent handoffs, realtime, and sync for offline clients. SDKs for TypeScript, Python and .NET, and a CLI. |
| **A studio** | Tables and schemas, rows, approvals (also on a phone), agent activity, rules, audit log, storage, webhooks, imports, a SQL editor, edge functions, sign-in for your app's users, teams and SSO, regions, backups and branches, a command palette (Ctrl+K) that searches everything, an assistant (Octa), and an admin dashboard (`/admin`) for whoever runs the deployment. |
| **Streams, and the Kafka protocol** | Topics with partitions, retention, replay and consumer groups. Every table is also a stream of its changes. Kafka clients connect with a project key and get its grants; an agent's messages can wait for approval like its row changes; every message is hash-chained. Several servers make one Kafka cluster. |
| **Data layers** | *Silver*: a typed PostgreSQL copy of every table, for SQL and BI tools. *Gold*: aggregates kept up to date from the audit log, also over joined tables. *Lake*: the audit log exported to Parquet. |
| **The rest of a backend** | File storage (disk, S3, Azure Blob) with resumable uploads and image resizing, webhooks, imports from SQL dumps, CSV or live databases, vector search, edge functions in JavaScript or TypeScript with cron and jobs, constraints (unique, defaults, checks, cascades), preview branches, checked backups, and sign-in for your own app's users (email, magic links, phone codes, OAuth, MFA) with policies. |
| **Data residency** | Each project lives in one region, which can be on any cloud, and can move later. Organisations can be held to their regions, and a database refuses a server from the wrong region. |

## Do I need to install PostgreSQL?

**It depends on how you run it:**

| How you run Anchorbase | PostgreSQL |
|---|---|
| `docker compose up` (this repository's [docker-compose.yml](docker-compose.yml)) | **Included.** Compose starts PostgreSQL 17 with pgvector next to Anchorbase. Nothing to install but Docker. |
| The Docker image on its own (`Dockerfile`) | **Bring your own.** The image is the app only; point it at a PostgreSQL 15 or newer. |
| From source (`dotnet run`) | **Bring your own**, or start just the database from compose: `docker compose up -d postgres`. |
| From source, pointed at a SQLite file | **None needed**, and no Docker either: everything goes in one file (`anchorbase.db`). Good for a look around; not for real use ([how](#3-without-a-database-sqlite-to-look-around)). |

In production, use a managed PostgreSQL (Azure Database for PostgreSQL Flexible Server, Amazon RDS or Aurora, Google Cloud SQL or AlloyDB) or your own server, **version 15 or newer**. You create one empty database and a user for it. Anchorbase does the rest: it creates and upgrades its own tables on start, and **gives every new project a database of its own** on that server, like Supabase. For that, the user needs `CREATEDB`; without it, projects share the one database (and still keep their rows in their own tables). Two optional extras:

- **pgvector** (the `vector` extension) for fast similarity search. Without it, vectors are searched in memory.
- **`CREATEROLE`** for the database user, so each project can have its own read-only SQL login (the SQL editor and BI connections). Without it, everything else works and SQL access is off.

## Run it

### 1. With Docker (PostgreSQL included)

You need [Docker](https://docs.docker.com/get-docker/), nothing else. Download or clone this repository, then in its folder:

```
docker compose up -d
docker compose run --rm demo
```

The first start takes a minute or two to build. The second command runs the demo above for real, in about 30 seconds: a real agent call over MCP, and a real `UPDATE` in the database.

Then open **http://localhost:5310** and choose **Start your project**. Nothing is emailed: anything it would have sent is at [/dev/outbox](http://localhost:5310/dev/outbox). Stop it with `docker compose down`; add `-v` to delete its data too.

- Port 5310 taken? Put `ANCHORBASE_PORT=5400` in a file called `.env` in the same folder.
- The compose file's keys and passwords are published, so everything listens on this machine only. It is for trying Anchorbase, not for a server.

![The studio's project overview: two agent changes waiting for approval, and tiles for tables, the audit log, storage and agent keys](site/img/overview.webp)

### 2. From source, with your own PostgreSQL

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) and a PostgreSQL 15+ database.

```
docker compose up -d postgres          # or use your own PostgreSQL
cd src/Anchorbase.Api
dotnet run
```

`appsettings.Development.json` points at the compose database on port 5433. For your own, set the connection string:

```
ConnectionStrings__Anchorbase="Host=localhost;Database=anchorbase;Username=anchorbase;Password=…"
```

### 3. Without a database (SQLite, to look around)

No Docker and no PostgreSQL? You need only the [.NET 10 SDK](https://dotnet.microsoft.com/download). Point Anchorbase at a SQLite file and it keeps everything there:

```
cd src/Anchorbase.Api

# macOS, Linux, Git Bash
ConnectionStrings__Anchorbase="Data Source=anchorbase.db" dotnet run

# Windows PowerShell
$env:ConnectionStrings__Anchorbase = "Data Source=anchorbase.db"; dotnet run
```

Then open http://localhost:5310. (Plain `dotnet run` uses the development settings, which expect the compose PostgreSQL on port 5433; the variable overrides that.) Rows, approvals, the audit log and its check, the studio, REST, GraphQL, MCP, functions and app sign-in all work. What needs PostgreSQL: silver and the SQL editor, HNSW vector indexes, per-project table partitions, and several servers sharing one database.

## The ideas in five minutes

**Organisations and people.** People sign up and belong to organisations, with roles (owner, admin, member, viewer). An organisation can require single sign-on through its own identity provider (OpenID Connect or SAML 2.0).

**Projects.** A project is one app's or one team's data: its tables, rows, files, keys and audit log, **in a PostgreSQL database of its own** (a SQLite file of its own on SQLite), created when you make the project and dropped when you delete it. A project lives in one region. In a project, a person is an *admin* (everything), *editor* (change data and approve), *viewer* (read) or *custom* (exact grants per table).

**Tables and schemas.** Tables have typed fields: `string`, `integer`, `number`, `boolean`, `date`, `datetime`, `json`, `vector`, with optional allowed values, required fields and references to other tables. Group tables into schemas by name: `sales.orders` lives in `sales`. Change tables like `ALTER TABLE`: rename, retype (widening), require, drop. Dropped tables can be restored for 7 days and recovered from the audit log after that.

**Keys.** Programs use keys:

- An **owner key** has full control of one project.
- An **agent key** has *grants*: per table (or `schema.*`, or `*`), whether it may read, write and delete, and whether its changes **need approval**.

**Proposals.** A change by a key whose grant needs approval doesn't apply. It becomes a *proposal* (HTTP `202`) with the agent's reason, and waits in **Approvals**. A person approves (it applies, if the row hasn't changed since) or rejects it.

**The audit log.** Every applied change writes an entry: the action, table, row, before, after, who, why, when, and a hash that covers the entry before it. `GET /v1/projects/{id}/audit/verify` (or the button in the studio) checks the chain, then compares every row with what the log says it should be.

**Layers.** *Silver* keeps a typed PostgreSQL table per table, in step with every write, for SQL. *Gold* tables are aggregates (count, sum, average, min, max by group) built from the audit log and checkable against it. The *lake* exports the log to Parquet files.

**Regions.** A region is one deployment (one or more Anchorbase servers) with its own PostgreSQL and storage. A shared *control plane* holds people, organisations and a directory of where each project lives. Requests for a project in another region get `421` with the right address. Projects can move between regions.

## Your first project, start to finish

1. **Create a project.** In the studio: **Start your project**. Or with the platform admin key:
   ```
   curl -X POST http://localhost:5310/v1/projects -H "Authorization: Bearer <admin key>" \
        -H "content-type: application/json" -d '{"name":"Billing"}'
   ```
   The answer has the project id and an owner key. Keep the key: it is shown once.

2. **Make a table.** In the studio under **Database**, or:
   ```
   curl -X POST http://localhost:5310/v1/projects/<project>/collections -H "Authorization: Bearer <owner key>" \
        -H "content-type: application/json" -d '{
          "name": "customers",
          "fields": [
            { "name": "name", "type": "string", "required": true },
            { "name": "credit_limit", "type": "number" },
            { "name": "status", "type": "string", "values": ["active", "on_hold", "closed"] }
          ]}'
   ```
   Or install a ready-made **domain pack**, or **import** from a SQL dump, CSV or a live database.

3. **Give an agent a key.** Under **Access**, create an *agent* key: it may read `customers` and write it, and its changes **need approval**. Or:
   ```
   curl -X POST http://localhost:5310/v1/projects/<project>/keys -H "Authorization: Bearer <owner key>" \
        -H "content-type: application/json" -d '{
          "name": "billing-agent", "kind": "agent",
          "grants": [{ "collection": "customers", "read": true, "write": true, "requireApproval": true }]}'
   ```

4. **Let the agent work.** Connect it over MCP or REST (next section). Its change comes back `202` and appears in **Approvals**.

5. **Decide.** Approve or reject in the studio, or `POST /v1/projects/<project>/proposals/<id>/approve`.

6. **Check.** Open **Audit log** and check the chain, or `GET /v1/projects/<project>/audit/verify`.

## Connecting agents

### MCP (Claude, and any MCP client)

```
claude mcp add --transport http anchorbase http://localhost:5310/mcp --header "Authorization: Bearer <agent key>"
```

The endpoint is `/mcp` (streamable HTTP). The key decides which project and what it may do. Tools:

| Tool | What it does |
|---|---|
| `list_collections` | Tables it can read, with fields and allowed values |
| `query_records`, `get_record`, `get_record_history` | Read rows, a row as it was, and its history |
| `submit_change` | Create, update or delete a row, with a reason. Applies, or becomes a proposal |
| `list_my_proposals` | Its proposals and what happened to them |
| `semantic_search` | Rows most similar to a text or a vector |
| `list_gold`, `read_gold`, `verify_gold` | Ready-made aggregates, and proof they match the log |
| `list_agents`, `hand_off`, `get_handoff` | Hand work to another agent over Agent2Agent |

There is no approve tool: approving is for people.

### REST

```
PATCH /v1/projects/{project}/collections/customers/records/CUS-118
Authorization: Bearer <agent key>

{ "data": { "credit_limit": 50000 }, "reason": "The customer asked for a higher limit before a large order", "baseVersion": 3 }
```

`200` means applied, `202` means waiting for a person, `409` means the row changed since `baseVersion`.

### Agent2Agent

Each project publishes an agent card at `/a2a/{project}/.well-known/agent-card.json` and takes tasks at `POST /a2a/{project}`. A task whose change needs approval stays in `auth-required` until a person decides. Projects can also register other agents and hand work to them (**Agents (A2A)** in the studio).

## The API

All project endpoints are under `/v1/projects/{project}`. Send `Authorization: Bearer <key>` (or `X-Api-Key`). Errors are JSON: `{ "error": "code", "message": "…" }`. A description of the whole API is at `/openapi/v1.json`; [API notes](docs/API-NOTES.md) list where answers differ in shape.

### Keys and who can do what

| Caller | Sends | Can |
|---|---|---|
| Platform admin | the `AdminKey`, or a signed-in account listed in `Anchorbase:PlatformAdmins` | Create projects and run the platform from `/admin`; nothing inside projects |
| Project owner | an owner key | Everything in that project |
| Agent | an agent key | What its grants say; changes may need approval |
| Person in the studio | a session cookie | What their project role says |
| Your app's user | a user access token, or the publishable key | What the project's row rules say ([app sign-in](#sign-in-for-your-apps-users)) |

### Rows

| | |
|---|---|
| `GET /collections` | Tables you can read |
| `POST /collections` | Create a table (owner) |
| `GET /collections/{t}/records` | Rows, with filters (below) |
| `POST /collections/{t}/records` | Create `{ "id"?, "data", "reason"? }` |
| `GET /collections/{t}/records/{id}?asOf={seq}` | One row, now or as it was |
| `PATCH /collections/{t}/records/{id}` | Update `{ "data", "baseVersion"?, "reason"? }`; a `null` removes a field |
| `DELETE /collections/{t}/records/{id}?baseVersion=` | Delete |
| `GET /collections/{t}/records/{id}/history` | Every change to the row |
| `POST /collections/{t}/search` | Similarity search on a vector field |

Filters are PostgREST's: `?status=eq.active&credit_limit=gte.10000&order=credit_limit.desc&limit=50&offset=0&select=name,credit_limit`. Operators: `eq neq gt gte lt lte like ilike in is not`, with `or=(…)` and `and=(…)`. Send `Prefer: count=exact` for a `Content-Range` total.

Related rows come with `?embed=customer_id` (the row a reference points at) or `?embed=invoices.customer_id` (the rows of another table that point here). For deep paging use `?after=<cursor>` from the `Next-Cursor` header instead of `offset`. Send `Idempotency-Key: <anything unique>` with a write and a retry of it happens once. Add `"dryRun": true` to a write to see what it would do without doing it.

Several changes at once: `POST /sync/push` (each with its own outcome), or `POST /changesets` to have them approved or rejected together. Changes since a point: `GET /sync/pull?since={seq}`. Undo: `POST /audit/{seq}/undo`, or `POST /undo` with an agent and a time.

### GraphQL

`POST /v1/projects/{project}/graphql` (or `/graphql/v1` with a project key). The schema is built from the tables your key can read: collections with filters, ordering, keyset cursors, aggregates (count, sum, avg, min, max) and references both ways, mutations that go through approvals and the audit log like any other change, and subscriptions to row changes over WebSocket (`graphql-transport-ws`). See [GraphQL](docs/GRAPHQL.md).

### Realtime

`GET /v1/projects/{project}/realtime?collections=customers&channels=room-1` is a server-sent event stream: row changes (resumable from a cursor), broadcast messages (`POST /realtime/broadcast`) and presence.

### Streams and Kafka

Kafka-style topics in the project's own database. Publish over HTTP, from functions, from agents (MCP), or with any Kafka client:

```http
POST /v1/projects/{project}/streams/topics/orders.events/messages
{ "key": "order-42", "value": { "status": "paid" } }

POST /v1/projects/{project}/streams/groups/billing/poll
{ "topics": ["orders.events"], "member": "worker-1", "waitMs": 20000 }
```

Messages with the same key stay in order. A group shares the partitions among its consumers and remembers where they got to: a consumer that stops loses its partitions to the others, who carry on from its last commit, so nothing is skipped. `table.orders` is the orders table's stream of changes, read straight from the audit log, so an event can't disagree with the change. Agents need a grant on `topic:<name>`, and their messages can wait for approval. With `Anchorbase:Streams:Kafka:Enabled`, Kafka clients connect over SASL/PLAIN with a project key as the password. [The streams guide](docs/STREAMS.md).

### Storage

Buckets with size and type limits: `POST /buckets`, then `PUT`/`GET`/`DELETE /buckets/{bucket}/files/{path}`. Public buckets are served at `/storage/v1/public/…`; private files through signed links (`POST /buckets/{bucket}/sign`). Every upload is audited with its SHA-256. Large files go up with tus at `/storage/v1/upload/resumable`; images resize on read (`?width=300&format=webp`). An agent's upload can wait for approval (202, and a proposal). Files live on disk, in S3 (or anything that speaks S3) or Azure Blob. See [Storage](docs/STORAGE.md).

### Webhooks

`POST /webhooks { "url", "collections"? }`. Every change is posted in order, signed, and retried with back-off, never skipping one. Deliveries are listed at `/webhooks/{id}/deliveries`.

### SQL

`POST /v1/projects/{project}/sql { "query", "preview"? }` (PostgreSQL). Queries run with all of PostgreSQL on silver, as a role that can only read it. `INSERT`, `UPDATE`, `DELETE`, `TRUNCATE` and `CREATE`, `ALTER`, `DROP`, `COMMENT ON TABLE` run through Anchorbase: checked, audited, held for approval where a key needs it, at most 5,000 rows a statement. `preview: true` says what would change without changing it. Other statements are refused. For BI tools, the studio hands out a read-only connection string. Agents can query too, read-only, on views made from their grants (hidden fields left out, masked ones masked, only their rows).

### Edge functions, cron and jobs

JavaScript run in a sandbox, with `db`, `fetch`, `secrets`, `console`, `streams` and `jobs`:

```js
export default async (req, ctx) => {
  const { id } = await req.json();
  await db.table('orders').update(id, { status: 'closed' });   // audited, as "Function close-order"
  const { rows } = await db.table('orders').list({ filter: 'status=eq.open', limit: 10 });
  return { stillOpen: rows.length };
};
```

Manage them at `/functions` (project admins). Call one at `/v1/projects/{project}/functions/{name}/invoke` (any method; a key is needed unless the function is public). Give it a cron schedule (`0 9 * * 1-5`, in any time zone) to run it on its own. Each run's result and logs are kept. Its changes can be set to wait for approval.

**Jobs** run a function in the background: now, after a delay, or at a time, with its payload as the request body.

```http
POST /v1/projects/{project}/jobs
{ "function": "send-reminder", "payload": { "user": "u_42" }, "delaySeconds": 259200, "maxAttempts": 5, "key": "reminder-u_42" }
```

From a function: `await jobs.enqueue('send-reminder', { user }, { delay: '3d', key: 'reminder-' + user })`. Agents use the MCP tool `schedule_job`, with a grant on `function:<name>`; their jobs can wait for approval.

- **Retries:** a job that fails is tried again, waiting twice as long each time (10 s, 20 s, 40 s… up to an hour), until its attempts run out.
- **Failed jobs:** a job out of attempts is held as failed, for a person to retry or cancel in the studio. A key queues a job only once.
- **Scheduled runs** are jobs too, so they get the function's retries. Runs missed while every server was down are made up once (the default), each in turn, or skipped.
- **Time and concurrency:** jobs have their own time limit (5 minutes by default, up to 15), separate from a request's 60 seconds. Each function says how many of its jobs may run at once across all servers.
- **Recovery:** a server that dies mid-job loses its lease, and another server takes the job up.

### Sign-in for your app's users

Turn it on under **Authentication**. Your app then talks to `/v1/projects/{project}/auth`:

| | |
|---|---|
| `POST /auth/signup` | `{ email, password, data? }` |
| `POST /auth/token` | `{ grantType: "password", email, password }` or `{ grantType: "refresh_token", refreshToken }` |
| `POST /auth/otp` | Email a magic link, or `{ phone }` to text a six-digit code |
| `POST /auth/verify` | `{ type: "sms", phone, token }` signs in with the code |
| `POST /auth/recover` | Email a password reset link |
| `GET /auth/authorize?provider=google&redirect_to=…` | Sign in with Google, GitHub, Microsoft or any OpenID Connect provider |
| `GET`/`PUT /auth/user`, `POST /auth/logout` | The signed-in user |
| `POST /auth/factors`, `/auth/factors/verify`, `/auth/mfa/verify` | Authenticator (TOTP) codes |

Users get a short-lived access token (a JWT) and a refresh token that changes on every use. With it, they reach rows, GraphQL, realtime and functions, held to the project's **row rules**: per table, signed-in users read nothing, their own rows, or all rows, and may add, change and delete their own. The owner field is stamped on every new row. Before anyone signs in, your app sends the **publishable key**, which reads what the rules open to everyone.

### Imports

`POST /import/preview` then `POST /import/apply`: from a SQL dump (PostgreSQL, MySQL, SQL Server, SQLite), CSV, or a live database. Types, keys, enums and references are carried over, and every imported row is audited.

## The studio

<table>
<tr>
<td width="50%"><img src="site/img/approvals.webp" alt="Approvals: an agent asks to raise a customer's credit limit from 5,000 to 50,000, with its reason, waiting for a person"><br><sub><b>Approvals.</b> An agent's change waits, with its reason, until a person decides.</sub></td>
<td width="50%"><img src="site/img/audit.webp" alt="Audit log: the check finds a row changed outside Anchorbase and names the field and both values"><br><sub><b>Audit log.</b> The check names a field someone changed in the database directly.</sub></td>
</tr>
<tr>
<td><img src="site/img/tables.webp" alt="Database: the customers table with its typed fields and rows"><br><sub><b>Database.</b> Schemas as folders, typed tables, rows with their history.</sub></td>
<td><img src="site/img/access.webp" alt="Access: owner and agent keys, each agent's grants, and which need approval"><br><sub><b>Access.</b> Every agent key with exactly what it may do, and what needs approval.</sub></td>
</tr>
<tr>
<td><img src="site/img/streams.webp" alt="Streams: a topic with three partitions, its messages, and a consumer group's lag"><br><sub><b>Streams.</b> Topics, partitions, a live message browser and consumer groups.</sub></td>
<td><img src="site/img/functions.webp" alt="Edge functions: a function's jobs, one failed with Retry and Cancel, one queued for later, and recent runs"><br><sub><b>Jobs.</b> Queued, failed and finished jobs, with retry and cancel.</sub></td>
</tr>
<tr>
<td><img src="site/img/functions-editor.webp" alt="Edge functions: a scheduled function's JavaScript in the editor, with its URL and switches"><br><sub><b>Edge functions.</b> JavaScript in a sandbox, on request, on a schedule or on a topic.</sub></td>
<td><img src="site/img/layers.webp" alt="Data layers: a gold table of invoices by month and status, kept up to date from the audit log"><br><sub><b>Data layers.</b> Gold tables kept up to date from the audit log, and checkable against it.</sub></td>
</tr>
<tr>
<td><img src="site/img/overview-light.webp" alt="The project overview in the light theme"><br><sub><b>Light theme.</b> Every screen comes in both.</sub></td>
<td><img src="site/img/landing.webp" alt="The landing page: Let agents build. Stay in control."><br><sub><b>The landing page</b> your server shows before sign-in.</sub></td>
</tr>
</table>

Open your server's address and sign in. Down the side:

- **Project overview**: what's waiting, and counts.
- **Database**: schemas as folders, tables with their fields and indexes; rows with history and as-of views; table changes; dropped tables to restore or recover.
- **SQL editor**: highlighted SQL, tables and columns to click in, history, and a review of every change before it runs.
- **Approvals**: agents' proposals (rows, table changes and files), change sets and handoffs, with reasons; edit, comment, approve or reject one or many, from the keyboard (`j`/`k`, `a`, `r`, `x`) or a phone.
- **Agent activity**: what each agent read and changed. **Rules & safety**: approval policies, notifications, and the switch that stops every agent.
- **Streams**: topics, a live message browser, publishing, the chain check, tables' change streams, and consumer groups with their lag and replay.
- **Storage**, **Realtime**, **Agents (A2A)**, **Webhooks**, **Edge functions**, **Import data**.
- **Authentication**: your app's users, sign-in methods and providers, row rules, and what your app needs to connect.
- **Data layers** (silver, gold, lake), **Audit log** (the check, undo, anchors, downloads and SIEM sinks), **GraphQL** (an explorer), **API docs**, **Access** (keys and people, with field and row limits, expiry, rotation, budgets and pause), **Regions**, **Settings** (usage and limits, backups, branches), **Organisation** (members, invitations, SSO, activity log).
- **Ctrl+K** (⌘K, or `/`) anywhere: go to a screen, or search tables and rows.
- **Admin dashboard** (`/admin`): every project, organisation and person in the region, servers, backups and the admin log, with the controls to stop agents, suspend people and change limits. It never shows a project's data.

## Octa, the assistant

Bottom right of the studio. Ask it about your data, have it check the audit log, or tell it what to change. It reads only what you can read and changes nothing itself:

- A row change becomes a proposal from "Octa for *you*", which you approve like any agent's.
- A new table, field or index appears as a card you approve first.

It runs on Claude (Anthropic's API) or any OpenAI-style model, including one on your own machine through Ollama. It is off until you give it a model ([setting it up](docs/DEPLOYMENT.md#octa-the-assistant)).

## Configuration

Settings come from `appsettings.json`, environment variables (`Anchorbase__Region`, `ConnectionStrings__Anchorbase`; a double underscore for each level), or any other .NET configuration source.

| Setting | Default | What it does |
|---|---|---|
| `ConnectionStrings:Anchorbase` | SQLite `anchorbase.db` | This region's database. `Host=…` means PostgreSQL |
| `ConnectionStrings:Control` | the regional database | The shared control plane, when there are several regions |
| `Anchorbase:Region` | | This deployment's region name, e.g. `nz-north` |
| `Anchorbase:AdminKey` | | The platform admin key: creates projects only |
| `Anchorbase:SigningKey` | | Signs file links. Long and random |
| `Anchorbase:PublicUrl` | the request's host | The address agents and emails use |
| `Anchorbase:AllowSignup` | `true` | People may create accounts themselves |
| `Anchorbase:PasswordIterations` | `600000` | PBKDF2-SHA256 iterations |
| `Anchorbase:AuthRequestsPerMinute` | `30` | Sign-in requests per minute per address |
| `Anchorbase:Smtp:Host`, `Port`, `User`, `Password`, `From`, `UseTls` | no host | Outgoing email. With no host, emails go to `Smtp:OutboxFolder` |
| `Anchorbase:StorageRoot` | `data/files` | Files on disk |
| `Anchorbase:Blobs:Provider` | `disk` | `disk`, `s3` (`S3Bucket`, `S3Region`, `S3ServiceUrl`, `S3AccessKey`, `S3SecretKey`, `S3ForcePathStyle`) or `azure` (`AzureConnectionString`, `AzureContainer`) |
| `Anchorbase:AllowPrivateNetworkTargets` | `false` | Let webhooks, remote agents and functions call private addresses |
| `Anchorbase:SilverByDefault` | `true` | New projects keep a typed SQL copy |
| `Anchorbase:GoldRefreshSeconds` | `5` | How often gold tables catch up |
| `Anchorbase:Lake:ExportSeconds` | `0` (on request) | How often the log is exported to Parquet |
| `Anchorbase:Embeddings:Provider` | `hashing` | `hashing` (local), `openai`, `azure-openai` or `none`, with `Endpoint`, `ApiKey`, `Model` |
| `Anchorbase:Assistant:Provider` | `none` | Octa: `anthropic`, `openai`, `azure-openai`, with `Endpoint`, `ApiKey`, `Model`, `Effort` |
| `Anchorbase:DroppedTableDays` | `7` | How long a dropped table can be restored |
| `Anchorbase:FunctionMaxSeconds` | `60` | The longest an edge function may take to answer a request |
| `Anchorbase:Jobs:MaxSeconds`, `SlotsPerServer`, `BackoffSeconds`, `MaxBackoffSeconds`, `MaxAttempts`, `RetentionDays`, `MaxCatchUp` | `900`, `8`, `10`, `3600`, `25`, `7`, `100` | Jobs: the longest a job may run, jobs at once per server, the wait before the first retry and the longest wait, the most tries, how long finished jobs are kept, and the most missed runs made up at once |
| `Anchorbase:Streams:DefaultRetentionHours`, `MaxPartitions`, `MaxMessageBytes`, `MaxMessagesPerRequest`, `SessionSeconds` | `168`, `256`, 1 MiB, `1000`, `30` | Stream limits. [All stream settings](docs/STREAMS.md#settings) |
| `Anchorbase:Streams:Kafka:Enabled` | `false` | The Kafka protocol listener, with `Port` (`9092`), `AdvertisedHost`, `NodeId` and `CertificatePath` for TLS |
| `Anchorbase:Regions` | | Every region's address, e.g. `{ "nz-north": "https://nz.example.com" }` |
| `Anchorbase:InterRegionKey` | | Lets regions call each other (create, move, cross-region reports) |
| `Anchorbase:CookieDomain` | | Share sign-in across regional hosts, e.g. `.example.com` |
| `Anchorbase:KeysFolder`, `KeysCertificatePath`, `KeysCertificatePassword` | keys in the control plane | Where encryption keys live, and a certificate to encrypt them at rest |
| `Anchorbase:Cloud`, `RegionClouds` | | Which cloud each region runs on, reported with residency |
| `Anchorbase:Proxy:Enabled`, `KnownProxies`, `KnownNetworks`, `ForwardLimit` | off | Believe `X-Forwarded-For` from these proxies |
| `Anchorbase:RequestsPerMinutePerKey` | `6000` | Requests per minute per key or person, across REST, MCP and GraphQL |
| `Anchorbase:GovernanceWorkerSeconds` | `30` | How often approvers are told and reminded, stale proposals lapse, and scheduled audit checks run |
| `Anchorbase:AuditForwardSeconds` | `10` | How often audit logs go out to SIEM sinks |
| `Anchorbase:AccessLogDays` | `90` | How long agents' reads are kept |
| `Anchorbase:Anchors:Store`, `WebhookUrl` | `blobs` | Where signed audit anchors are kept, and who else is sent each one |
| `Anchorbase:Backups:EveryHours`, `KeepDays`, `Store` | `24`, `14`, `blobs` | Per-project backups, each read back and checked |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | | Send traces and metrics to an OpenTelemetry collector |

## Going to production

- [ ] PostgreSQL 15+, managed or your own, with point-in-time recovery turned on, and a restore rehearsed. Same cloud region as the servers.
- [ ] Your own `AdminKey`, `SigningKey` and database password, from a secret store. Never the compose file's.
- [ ] HTTPS in front (a load balancer or reverse proxy), and `PublicUrl` set to that address.
- [ ] SMTP set, so sign-ups, invitations, resets and app sign-in emails go out.
- [ ] Files on S3 or Azure Blob in the same region (or a backed-up disk).
- [ ] `KeysCertificatePath`, so encryption keys are encrypted at rest.
- [ ] `AllowPrivateNetworkTargets` left off.
- [ ] `Anchorbase:Proxy` set for your load balancer, and the websites that may call each project listed under Authentication.
- [ ] Audit anchors (`Anchorbase:Anchors`) kept where database admins can't reach them, such as a bucket with object lock. That is what proves the chain wasn't rebuilt.
- [ ] Scheduled audit checks on (Rules & safety), with approvers' email, Slack or Teams set, and an alert on failed checks.
- [ ] Backups going to the project's region, and `KeepDays` matched to your erasure promise.
- [ ] Telemetry to your collector (`OTEL_EXPORTER_OTLP_ENDPOINT`); `/health/ready` as the readiness probe.
- [ ] Two-step sign-in for every studio admin, and approvers required to use it.

[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) covers clouds, several servers, several regions and moves. [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md) covers rolling Anchorbase out in an organisation.

## Is it for you?

**Yes, if** you have an agent you're nervous about giving write access, and someone will one day ask who changed this, who approved it, and how you know: billing and credit, lending, insurance, HR.

**Not yet, if** you need a general app backend. [Supabase](https://supabase.com) is faster, far more mature and broader: phone sign-in, row-level security written in SQL, Postgres extensions, and edge functions on Deno with npm packages.

| | Supabase | Anchorbase |
|---|---|---|
| Agent changes wait for a person | Build it yourself | Built in, set per table |
| History of every row | Add it with triggers or an extension | Built in, hash-chained |
| Spotting edits made directly in the database | Triggers can log them; build the check yourself | One click |
| MCP | Aimed at developers managing projects | Aimed at agents working with data, with no approve tool |
| Where data lives | Choose a region per project | Choose a region per project, and move it later |
| Sign-in for your app's users | Yes | Yes: email, magic links, OAuth and OpenID Connect, MFA, owner-based row rules |
| Full SQL | Yes | A SQL editor; changes go through the audit log |
| Edge functions and cron | Yes, on Deno | Yes, JavaScript in a sandbox |
| Speed | Faster ([numbers](#speed)) | |
| Maturity | Proven, with a large community | Early preview |

From public documentation, December 2026. [The full comparison](docs/FEATURES.md#compared-with-supabase).

## Speed

Supabase is faster. Both served the same 10 million rows from one PostgreSQL server, on one machine, with 32 clients at once:

| | Anchorbase | Supabase's data API (PostgREST) |
|---|---|---|
| Get a row by id | 4,515 req/s | 5,686 req/s |
| Filter on two indexed fields | 2,493 req/s | 4,593 req/s |
| Newest 50 rows | 2,779 req/s | 5,023 req/s |
| Insert one row | 306 req/s | 4,725 req/s |
| Update one row | 298 req/s | 4,702 req/s |
| Insert 500 rows per request (4 clients) | about 7,500 rows/s | about 75,000 rows/s |

Anchorbase does more per write: it checks the row, records the change and updates a reporting copy, and one project's writes happen in order so its log stays in one chain. Some of the gap is also our own extra database round trips. We haven't measured the split, and a fairer test would give Supabase audit triggers too.

For scale, 300 writes a second is about 26 million a day, per project. [Method, raw results and how to reproduce](docs/BENCHMARKS.md).

Streams are lighter than row writes. On the same laptop, a Kafka client produced about 36,500 messages a second and consumed about 72,000, and a message reached a waiting consumer in 12 ms (median). [How streams were measured](docs/STREAMS.md#speed).

## Before you rely on it

- **It finds changes; it doesn't prevent them.** Someone with the database password can still edit rows, and you'll know at the next check. Someone with full control of the database who also rebuilds every hash could hide it, unless the signed anchors are kept somewhere they can't reach.
- **A full check reads everything,** so it takes longer as a project grows: 0.6 seconds for 3,400 rows and 3,800 log entries. Scheduled checks pick up where the last one stopped, with a full one now and then.
- **One project's writes go in order,** through one PostgreSQL primary. Many projects spread across servers and regions; one very large project does not.
- **Erasing someone's data** removes it from the rows and the log, but backups taken earlier keep it until they expire.
- **Streams are not Kafka's scale.** Messages are rows in the project's PostgreSQL database, and that database is what keeps them safe. [Measured speed](docs/STREAMS.md#speed). No transactions, no log compaction, gzip only.
- **No independent security review yet.** [SECURITY.md](SECURITY.md) says how to report a problem.

[All known limits](docs/FEATURES.md#known-limits).

## More documentation

| | |
|---|---|
| [docs/IMPLEMENTATION.md](docs/IMPLEMENTATION.md) | How it is built, and how to roll it out in an organisation |
| [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) | Servers, clouds, regions, moves, and the optional services |
| [docs/STREAMS.md](docs/STREAMS.md) | Streams, consumer groups, tables as streams, and Kafka clients |
| [docs/GRAPHQL.md](docs/GRAPHQL.md) | GraphQL: aggregates, keyset cursors, batched references and subscriptions |
| [docs/STORAGE.md](docs/STORAGE.md) | Files: resumable uploads, image transformations and held uploads |
| [docs/SAML.md](docs/SAML.md) | Single sign-on over SAML 2.0 for an organisation |
| [docs/FEATURES.md](docs/FEATURES.md) | Everything it does, the full Supabase comparison, known limits |
| [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) | Running from source, the tests, the demo data |
| [docs/BENCHMARKS.md](docs/BENCHMARKS.md) | Speed, and how to reproduce it |
| [docs/API-NOTES.md](docs/API-NOTES.md) | Where the API's answers differ in shape, for client authors |
| [CHANGELOG.md](CHANGELOG.md) | What changed in each version |
| [docs/ROADMAP.md](docs/ROADMAP.md) | What's next |
| [sdk](sdk) | Client libraries for TypeScript, Python and .NET |
| [tools/cli](tools/cli) | The `anchorbase` command-line tool |
| [tools/vscode](tools/vscode) | The VS Code extension |
| [deploy/helm](deploy/helm/anchorbase) | A Helm chart for Kubernetes |
| [CONTRIBUTING.md](CONTRIBUTING.md), [SECURITY.md](SECURITY.md) | Working on it, and reporting a vulnerability |

## Working on it

It's .NET 10, with 231 integration tests that run on both PostgreSQL and SQLite (including real Kafka clients against the Kafka listener), browser tests for the studio, and tests for each SDK and the CLI. [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) covers running it from source, the tests and the demo data.

## License

[Apache License 2.0](LICENSE): you may use, change, host and sell Anchorbase, in open or closed products. Keep the license and the [notice](NOTICE) with copies you pass on, and say which files you changed. The client libraries in [sdk/](sdk), the [CLI](tools/cli) and the [VS Code extension](tools/vscode) are [MIT](sdk/typescript/LICENSE). Icons by [Phosphor](https://phosphoricons.com); type is [Mona Sans](https://github.com/github/mona-sans) and [Geist Mono](https://github.com/vercel/geist-font) ([notices](THIRD-PARTY-NOTICES.md)). The server uses open-source libraries including Jint (BSD-2-Clause), Acornima (BSD-3-Clause) and Cronos (MIT), restored from NuGet.
