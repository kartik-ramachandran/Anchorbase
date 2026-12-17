# Design: a database for every project

Goal: work like Supabase. "New project" gives the project a PostgreSQL of its own, in the region the person picks, with backups; locally a CLI runs the stack; self-hosting is Docker Compose.

## Placements

Every project has a **placement**: where its data lives.

| Kind | What it is | Created by |
|---|---|---|
| `shared` | The region's own database (how every project worked before). Existing projects stay here. | Nothing to create |
| `database` | A PostgreSQL database and login of its own, on the region's server (`ab_<project>`). On SQLite, a file of its own. The default for new projects. | Anchorbase, in seconds (`CREATE ROLE`, `CREATE DATABASE`; needs `CREATEDB` and `CREATEROLE`) |
| `dedicated` | A managed PostgreSQL server of its own, on Azure, AWS or Google Cloud, in a size the person picks | Anchorbase, through the cloud's API, in minutes; the project is `provisioning` until it is ready |

The region's own database (the **home** database) keeps a `ProjectPlacements` table: project, kind, cloud, server, database, login, password (encrypted), status, detail. The control plane's key directory already maps every key to its project.

A project's database holds the full regional schema and only that project's rows: its `Projects` row (still the write lock and the audit head), tables, rows, audit log, keys, proposals, files' metadata, functions, app users, silver schema.

## Routing

- `ProjectScope` (scoped) says which project a request is about. A middleware right after routing sets it from the `projectId` route value (`/v1/projects/{projectId}/…`, `/a2a/{projectId}…`, `/storage/v1/…/{projectId}/…`).
- `AnchorDb` is built per scope from `ProjectDatabases.ConnectionFor(scope.ProjectId)`: the project's database when it has one, else the home database. Code that serves one project does not change.
- Requests named by key only (`/mcp`, `/graphql/v1`): the key directory gives the project; the scope is set before anything opens `AnchorDb`.
- Code that works across projects (background workers, the region mover, organisation reports, creating a project) uses `ProjectDatabases.Open(projectId)` for each project, from the placements table.
- Servers tell each other about writes through `NOTIFY` on the home database, after the project's commit.

## Provisioning

- `database`: `CREATE ROLE ab_<id> LOGIN PASSWORD …`, `CREATE DATABASE ab_<id> OWNER ab_<id>`, then the schema upgrade on it, then the project row. Deleting the project drops both.
- `dedicated`: a provider per cloud (`azure`: Azure Database for PostgreSQL Flexible Server through Resource Manager; `aws`: RDS; `gcp`: Cloud SQL), each configured per region with its credentials and allowed sizes. A background job creates the server, waits, creates the database and login, upgrades the schema, then marks the project `ready`. Failures are shown with the cloud's message.
- The person picks the cloud and size among those the region offers.

## Later steps

Backups (scheduled snapshots per project, restore into a new project, the cloud's own backups for dedicated servers), the `anchorbase` CLI, deploy templates, and region safeguards (allowed regions per organisation; a database that knows its region).
