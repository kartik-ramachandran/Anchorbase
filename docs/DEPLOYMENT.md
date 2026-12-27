# Running Anchorbase in several regions, on several servers and clouds

Anchorbase has two kinds of database:

| | What it holds | How many |
|---|---|---|
| **Control plane** (`ConnectionStrings:Control`) | People, organisations, memberships, sessions, SSO settings, who may open which project, the directory of every project and key (key hashes only), Data Protection keys | One, shared by every region |
| **Data plane** (`ConnectionStrings:Anchorbase`) | Projects and everything in them: rows, audit log, API keys, files' metadata, silver schemas, gold tables, lake state | One per region |

A single-region install leaves `ConnectionStrings:Control` unset; the control plane then lives in the regional database.

Both must be PostgreSQL in production. SQLite is for local development and tests: one server, one file, no silver.

## A region

```json
{
  "ConnectionStrings": {
    "Anchorbase": "Host=nz-db.internal;Database=anchorbase;Username=anchorbase;Password=…",
    "Control": "Host=control-db.internal;Database=anchorbase_control;Username=anchorbase;Password=…"
  },
  "Anchorbase": {
    "Region": "nz-north",
    "Cloud": "aws",
    "Regions": {
      "nz-north": "https://nz.anchorbase.example.com",
      "au-east": "https://au.anchorbase.example.com"
    },
    "RegionClouds": { "nz-north": "aws", "au-east": "azure" },
    "InterRegionKey": "<long random secret, the same in every region>",
    "CookieDomain": ".anchorbase.example.com",
    "Blobs": { "Provider": "s3", "S3Bucket": "anchorbase-nz", "S3Region": "ap-southeast-6" },
    "KeysCertificatePath": "/run/secrets/anchorbase-keys.pfx",
    "KeysCertificatePassword": "…",
    "Lake": { "ExportSeconds": 300 }
  }
}
```

- **Region** names this deployment. Every project created here is pinned to it.
- **Regions** lists every region's public address. Used to tell callers where a project lives (`421` with `endpoint`, and the `Anchorbase-Region-Endpoint` header) and for regions to call each other.
- **InterRegionKey** lets regions call each other's `/internal/v1` API: create a project there, move a project there, answer a cross-region gold report. Without it, each region stands alone. Send it only over TLS, on a private network if you can.
- **CookieDomain** shares the sign-in cookie across regional hosts. Sessions live in the control plane, so one sign-in works in every region.
- **KeysCertificatePath** encrypts the Data Protection keys at rest. They live in the control plane, so every server in every region reads the same keys. Without a certificate they are stored unencrypted (and the log says so).

## Building the image

`docker build -t anchorbase .` makes an image that listens on port 8080 and keeps files in `/data`. Give it the settings above as environment variables, with `__` for each level (`Anchorbase__Region`, `ConnectionStrings__Anchorbase`), and put a proxy that does TLS in front of it. Rebuild with `docker build --pull` regularly: that is how security fixes to .NET itself reach you.

`docker-compose.yml` is for trying Anchorbase on one machine, not for a server. It has published passwords and keys, and runs in development mode, where `/dev/outbox` shows anyone the sign-in emails.

## Tables per project

On PostgreSQL, rows and audit entries are partitioned by project: each project has its own `Records_<project>` and `AuditEntries_<project>` tables with their own indexes, created with the project and dropped with it. The first start of this version converts an existing database in one transaction: projects up to 200,000 rows move into their own tables (with their field indexes); bigger ones stay in a `*_legacy` partition, so no huge copy runs at start. On a database with 10 million rows in one project this took 13 seconds.

`Anchorbase:SilverByDefault` (default true) decides whether new projects keep a typed silver copy; each project can turn it on or off later.

`Anchorbase:DroppedTableDays` (default 7) is how long a dropped table can be restored. Until then its rows stay in the database, out of reach of every API and still covered by the audit check; afterwards a background job deletes them and records that in the project's audit log. Set it to 0 to delete dropped tables' rows at once.

A table whose rows are gone can still be **recovered**: the audit log keeps every row's history, so Anchorbase rebuilds the table as it was when it was dropped (fields, description, indexes, rows, following any renames of the table or its fields) and writes each row back as a new, audited change. The rows' data stays in the audit log for as long as the log does; that is what makes recovery possible, and worth knowing if you must erase data.

## A database for every project

Each new project gets a PostgreSQL database of its own on the region's server, named `ab_<project>_<suffix>`, with the full schema, created in a second or two. The region's own database keeps a `ProjectPlacements` table saying where each project lives; projects made before this, or on a server whose login lacks `CREATEDB`, share the region's database (their rows still sit in tables of their own). Deleting a project drops its database; moving it to another region drops it here and creates one there.

- **The login needs `CREATEDB`** (and `CREATEROLE` for SQL access). On Azure Flexible Server, RDS and Cloud SQL the admin login has both.
- **Connections.** Each project's database has its own small pool (at most 10, idle connections closed after 20 seconds). With many active projects, raise `max_connections` (the compose file sets 400) or put a pooler (PgBouncer in session mode, or the cloud's own) in front.
- **Background work** (webhooks, gold, cron, embeddings, the lake, dropped tables) runs over every project database in turn.
- Backups of the server cover every project's database; Anchorbase also takes checked backups of each project (below), and can put a project on a database server of its own.

## Several servers in one region

Point them all at the same regional database. Nothing else is needed:

- **Writes** to one project are serialised by a row lock on the project, so the audit chain stays linear whichever server takes the write. For the best throughput, send a project's writes to one server (for example, route by the project id in the path).
- **Realtime**: a write sends `NOTIFY` in its own transaction. Every server `LISTEN`s, so streams, webhook delivery and gold refresh wake straight away on every server. Broadcasts and presence use the same channel, and presence is kept in a table.
- **Webhooks** are leased: one server delivers each webhook at a time, in order, and a crashed server's lease expires after a minute.
- **Migrations** run on start under a PostgreSQL advisory lock, so servers starting together do not race.
- **Streams** are in the database, so every server serves every topic. Appends to one partition take turns on a row lock. HTTP consumer groups span servers, and long polls wake on whichever server took the message.

The `LISTEN` connection must reach PostgreSQL directly. PgBouncer in transaction-pooling mode drops `LISTEN`; use session pooling or a direct connection for Anchorbase.

## Streams and the Kafka listener

Streams are on by default. They need nothing beyond the database: topics, messages and consumer groups are tables in each project's database. Retention runs every minute.

The Kafka protocol listener is off by default. To let Kafka clients in, set on each server:

```bash
Anchorbase__Streams__Kafka__Enabled=true
Anchorbase__Streams__Kafka__AdvertisedHost=kafka-1.example.com    # what clients connect to: this server's own name
Anchorbase__Streams__Kafka__NodeId=1                               # one per server: 0, 1, 2...
Anchorbase__Streams__Kafka__CertificatePath=/certs/kafka.pfx       # TLS; leave out only on a private network
```

- **Open the port** (9092 by default) on each server, the way you would for Kafka brokers. Clients must reach each server by its advertised name. Don't put one load balancer address in front of several servers: Kafka clients need to reach particular brokers.
- **Servers find each other** through the home database. Each checks in every five seconds; one silent for 20 seconds drops out. Partition leadership and group coordination move to the live servers. Committed offsets are in the database, so a group that changes coordinator carries on where it was.
- **Clients sign in** with SASL/PLAIN: the project id as user name, a project key as password. Without a certificate, keys cross the network unencrypted, so use TLS anywhere but a private network.
- **Docker:** the compose file publishes port 9092 and advertises `localhost`, for clients on the same machine. Set `KAFKA_ADVERTISED_HOST` for others.

All the settings are in [STREAMS.md](STREAMS.md#settings).

## Clouds

Each region chooses its own cloud. The application needs only:

| Need | Azure | AWS | Google Cloud | Anywhere |
|---|---|---|---|---|
| PostgreSQL 15+ | Azure Database for PostgreSQL (Flexible Server) | RDS or Aurora PostgreSQL | Cloud SQL or AlloyDB | Self-hosted PostgreSQL |
| Files and lake (`Blobs:Provider`) | `azure` (Blob storage) | `s3` | `s3` with `S3ServiceUrl: https://storage.googleapis.com` and HMAC keys | `disk`, or `s3` against MinIO, Cloudflare R2… |
| Role creation for silver's SQL login | member of `azure_pg_admin` | member of `rds_superuser` | `cloudsqlsuperuser` | `CREATEROLE` |

Keep each region's database and storage in the same cloud region as its servers. That is the residency promise in `GET /v1/residency`. The control plane can sit on any cloud. It holds names, emails and settings, never project data, so choose its location for your privacy obligations: GDPR, the NZ Privacy Act 2020, the Australian Privacy Act.

If the app's database user may not create roles, silver still works (typed tables kept in step with every write). Only the SQL endpoint and the BI login are off.

## Moving a project between regions

`POST /v1/projects/{id}/move { "region": "au-east" }`, as a project admin. Writes to the project wait while it moves. The receiving region checks the whole audit chain, adds a `project.moved_in` entry to it, rebuilds silver and gold, and takes over the project's keys. Only then does the sending region delete its copy, leaving a stub that answers `421` with the new address. The project goes in parts: what it is first, then its rows, audit log and stream messages in batches of `Anchorbase:MoveBatchSize` (2,000), then its files and the raw files of its imports one at a time. The receiving region keeps the parts under `<StorageRoot>/.incoming` until the last one arrives, then checks and takes the project in one transaction; a move that fails part way is dropped there, and parts left unfinished for a day are cleared. The lake is not moved: the new region exports its own. Unfinished resumable uploads and cached transformed images stay behind.

## SQL editor, edge functions and app sign-in

- **SQL editor** needs PostgreSQL and silver (on by default). Queries run as the project's read-only silver role; changes are written through Anchorbase, at most 5,000 rows per statement.
- **Edge functions** run in-process in a JavaScript sandbox (Jint): no file system, no .NET, `fetch` only to addresses the network guard allows (`Anchorbase:AllowPrivateNetworkTargets`), a stop if one allocates more than 256 MB in a second or the server runs short of memory, and a time limit per function: up to `Anchorbase:FunctionMaxSeconds` (default 60) for requests, and up to `Anchorbase:Jobs:MaxSeconds` (default 900) for jobs. At most 32 run at once per server, of which at most `Anchorbase:Jobs:SlotsPerServer` (default 8) are jobs. Cron schedules are claimed in the database, so with several servers each occurrence is queued once, as a job. Jobs are leased: one server runs each, and if it dies another takes the job up once the lease (the job's time limit plus a minute) runs out. A function's limit on jobs at once holds across servers (on PostgreSQL the claim takes a lock per function).
- **Sign-in for app users** sends confirmation, magic-link, recovery and invitation emails, so set `Anchorbase:Smtp` in production (without it they go to the outbox, as for the studio). The sign-in endpoints are rate-limited per address with `Anchorbase:AuthRequestsPerMinute`. User tokens are HS256 JWTs signed with a secret per project, kept encrypted with the data protection keys; rotating it signs every user out. For OAuth providers, register the callback address the Authentication page shows.

## Text messages for phone sign-in

App users can sign in by phone once a project turns it on (Authentication, Sign-in methods, Phone). A six-digit code goes to the number by text message. `Anchorbase:Sms:Provider` picks how:

- `outbox` (the default) sends nothing. Messages are written to `Anchorbase:Sms:OutboxFolder` (default `data/sms-outbox`) and, in development, shown at `/dev/outbox`. Use it for local work and tests only.
- `twilio` sends them with Twilio's Messages API over HTTPS. No Twilio SDK is needed.

```json
"Anchorbase": {
  "Sms": {
    "Provider": "twilio",
    "Twilio": {
      "AccountSid": "AC…",
      "AuthToken": "from your secret store",
      "From": "+15005550006"
    }
  }
}
```

Set `MessagingServiceSid` (MG…) instead of `From` to let a messaging service choose the sending number. Keep the auth token in a secret store or an environment variable (`Anchorbase__Sms__Twilio__AuthToken`), not in `appsettings.json`. No API returns these settings; the studio shows only the provider's name.

Codes are kept as salted hashes, work for `CodeMinutes` (default 5) and once only, and stop working after `MaxAttempts` wrong tries (default 5). A new code replaces the one before it. Sending is limited per project: one code per number every `ResendSeconds` (default 60), `SendsPerPhonePerHour` (default 5), `SendsPerIpPerHour` from one client address (default 20), and `SendsPerProjectPerHour` in all (default 1000), which caps the bill if someone tries to send codes to many numbers. Behind a proxy, set `Anchorbase:Proxy` so the client address is the real one. Numbers must be in international form (`+64 21 000 0000`); they are stored in E.164 (`+64210000000`).

## Octa, the assistant

Octa is off until you give it a model, under `Anchorbase:Assistant` (or environment variables such as `Anchorbase__Assistant__Provider`).

A model on your own machine, through [Ollama](https://ollama.com) or anything else with an OpenAI-style API (LM Studio, vLLM). Nothing Octa reads leaves the machine:

```json
"Assistant": { "Provider": "openai", "Endpoint": "http://localhost:11434/v1", "Model": "llama3.2:3b" }
```

Claude, through Anthropic's API. The model defaults to `claude-opus-5-5`. The key comes from `ApiKey`, else `ANTHROPIC_API_KEY`, else an `ant auth login` sign-in on the server:

```json
"Assistant": { "Provider": "anthropic", "Model": "claude-opus-5-5", "Effort": "medium" }
```

OpenAI and Azure OpenAI work too: `"Provider": "openai"` with `https://api.openai.com/v1` and an `ApiKey`, or `"Provider": "azure-openai"` with your resource as the endpoint and the deployment as the model.

- **What the model sees:** the rows, schema and audit entries Octa looks up for the person asking. With a hosted model, those leave the deployment. A model in the same region keeps the residency promise; one in another region doesn't.
- **What Octa can do:** read what the person can read. A row change becomes a proposal from "Octa for <name>" in Approvals. A table, field or index becomes a card that runs as the person only once they approve it. Agent keys can't use Octa.
- **Which model:** small local models (3B) answer simple questions and propose simple changes, but sometimes need asking twice. Claude handles longer, multi-step requests well. On Claude Opus 5.5, Opus 5, Sonnet 5.5 and Fable 5.1 or 5.2, Octa turns on Anthropic's server-side fallback, so a request a safety check declines can be answered by a fallback model.
- **Limits:** each person gets 20 messages a minute. `MaxSteps` (default 10) caps the tool calls per answer, and `TimeoutSeconds` (default 240) caps the wait for a slow local model.

## Behind a proxy: addresses, CORS and headers

Put a proxy or load balancer that does TLS in front. So that rate limits, lockouts and audit entries see the real client address, tell Anchorbase which proxies to believe:

```json
"Anchorbase": { "Proxy": { "Enabled": true, "KnownNetworks": ["10.0.0.0/8"], "ForwardLimit": 1 } }
```

Without it, `X-Forwarded-For` is ignored (anyone can send one). Browsers on other websites may call a project's API only from the websites listed under **Authentication → Websites that may call this project**; the studio's own header is never allowed from elsewhere. Every response carries security headers (a content security policy on pages, `X-Content-Type-Options`, `Referrer-Policy` and frame denial), and HSTS outside development. `RequestsPerMinutePerKey` (default 6,000) limits each key or person across REST, MCP and GraphQL; `AuthRequestsPerMinute` (default 30) limits sign-in, sign-up and reset per address.

Secrets the server must read back (webhook signing secrets, remote agents' credentials, Slack and Teams addresses, SIEM tokens, database server passwords) are encrypted with ASP.NET Data Protection. Keep its keys (`Anchorbase:KeysFolder`, or the control plane by default) safe and backed up: without them those secrets cannot be read.

## Backups and point-in-time recovery

Two layers, for two kinds of loss:

- **PostgreSQL's own**, for losing the server: turn on continuous archiving (WAL) and base backups, which is point-in-time recovery of the whole server. On Azure Flexible Server, RDS and Cloud SQL this is a setting (pick the retention, often 7 to 35 days); self-hosted, use pgBackRest, WAL-G or Barman, or at least `archive_mode = on` with `archive_command` copying WAL off the machine, plus a nightly `pg_basebackup`. Rehearse a restore: a backup never restored is a hope.
- **Anchorbase's per project**, for losing one project (deleted, damaged, or needed as it was): every `Anchorbase:Backups:EveryHours` (default 24) each project is written as one gzipped file with a manifest to `Anchorbase:Backups:Store` (`blobs`, the region's own store, by default; or `disk`, `s3`, `azure`), **read back and checked** against its audit chain, and kept for `KeepDays` (default 14; the newest is always kept). The owner sees them under **Settings → Backups**. The platform admin brings a deleted project back under its own id with `POST /v1/admin/restore`; anyone who owns a project can copy it as it was at a moment with `POST /v1/projects/{id}/restore-copy`. Keep backups in the project's region.

## Database servers and organisation limits

By default every project's database lives on the region's server. The platform admin can register more servers, then create projects on them:

```bash
curl -X POST $URL/v1/admin/servers -H "Authorization: Bearer $ADMIN_KEY" -H "Content-Type: application/json" \
  -d '{"name":"big-1","host":"pg-big-1.internal","port":5432,"adminUsername":"anchorbase","adminPassword":"…","sslMode":"require","provider":"azure"}'
curl -X POST $URL/v1/projects -H "Authorization: Bearer $ADMIN_KEY" -d '{"name":"Ledger","server":"big-1"}'
```

Anchorbase signs in to a server before it keeps it, and keeps the password encrypted. A server can be kept for one organisation (`organizationId`); a server with projects on it cannot be removed. Anchorbase does not create cloud servers itself; make them with your cloud's tools or infrastructure code, in the region they serve.

Each organisation can be held to limits with `PUT /v1/admin/orgs/{orgId}/limits`: `allowedRegions` (its projects can be created in, or moved to, only these), `maxProjects`, `maxRowsPerProject` and `maxStorageBytesPerProject`. Leave one out for no limit. Projects made with the admin key belong to no organisation and have no limits.

Every database records the region that first used it. A server whose `Anchorbase:Region` differs refuses to start (or to open that project's database) instead of serving data from the wrong region.

## The admin dashboard

`/admin` shows the region's projects, organisations, people, database servers, backups and the admin's own log, with the controls to run them: pause a project's agents or one key, stop every agent in the region, check a project's audit chain, back up or delete a project, restore a deleted one, suspend a person, sign someone out everywhere, and change an organisation's limits. Every action is kept in the admin log (`GET /v1/admin/log`) with who did it and from where. It never shows a project's rows, files or audit entries.

Open it with the admin key (kept in the browser tab only), or let named people in with their own accounts:

```json
"Anchorbase": {
  "PlatformAdmins": [ "ops@example.com" ],
  "PlatformAdminsNeedStrongSignIn": true
}
```

Those accounts must have signed in with an authenticator code or SSO, unless `PlatformAdminsNeedStrongSignIn` is false. A suspended account cannot sign in by any route, and its sessions end at once.

## Telemetry and health

Set `OTEL_EXPORTER_OTLP_ENDPOINT` (and, if needed, `OTEL_EXPORTER_OTLP_HEADERS` and `OTEL_SERVICE_NAME`) to send traces and metrics to any OpenTelemetry collector: Azure Monitor, Grafana, Honeycomb, Datadog. Metrics include `anchorbase.audit.entries`, `anchorbase.writes.refused` (by reason), `anchorbase.write.duration`, function runs, rate-limited requests and audit check results. `/health` says the process is up; `/health/ready` checks the databases and the file store, for a load balancer or Kubernetes readiness probe.

## Audit anchors and SIEM

The governance worker checks each project's audit chain every `VerifyEveryHours` (per project, under **Rules & safety**), from where the last check stopped, with a full check now and then. After a check it signs the chain's head and stores the anchor in `Anchorbase:Anchors:Store` (the region's blob store by default), and posts it to `Anchors:WebhookUrl` if set. Keep anchors somewhere the database's administrators cannot rewrite (a bucket with object lock, another organisation, a transparency log): that is what makes a rewritten history detectable. The public keys are at `/.well-known/anchorbase-anchor-keys`.

Audit sinks (per project, and per organisation) are sent every `AuditForwardSeconds` (default 10). A sink that fails keeps its place and catches up when it comes back.

## Kubernetes

A Helm chart is in [deploy/helm/anchorbase](../deploy/helm/anchorbase): two replicas by default, probes on `/health` and `/health/ready`, a disruption budget, a non-root read-only container, settings in a ConfigMap and secrets in a Secret (or your own, with `existingSecret`), an optional Kafka listener service and ingress. See its README for values. Releases are built by `.github/workflows/release.yml` when a `v*` tag is pushed.

## Upgrading to this version

The first start upgrades the databases in place. Before you upgrade, know that:

- **SSO domains must be proved.** An organisation's SSO now signs people in only for domains proved with a DNS TXT record (**Organisation → Single sign-on**). Until an admin proves them, people sign in with a password or an invitation.
- **CORS is closed by default.** Browser apps on other websites need their addresses listed under **Authentication → Websites that may call this project**.
- **Behind a proxy**, set `Anchorbase:Proxy` (above), or every request seems to come from the proxy and shares its rate limit.
- **Approvals.** Nobody can approve their own change. A project can now require that approvers are people and used a second factor; each person turns on two-step sign-in under **Organisation → Your account**.
- **Secrets** stored before this version are encrypted on the first start, database by database.
- **Audit entries** written from now on are hashed over digests of their data (format 1), so they can be erased without breaking the chain; older entries verify as before.
- **Background work** now upgrades project databases a few at a time after start, rather than all before it.

## Local development

`docker compose up -d postgres`, then `dotnet run --project src/Anchorbase.Api` uses PostgreSQL on `127.0.0.1:5433` (not `localhost`: on Windows, Docker Desktop's IPv6 forwarding adds about 40 ms to every larger upload). Remove the connection string from `appsettings.Development.json` to use a SQLite file instead. The first start of a new build upgrades the existing database (PostgreSQL or SQLite) in place.
