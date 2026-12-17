# What's next

Anchorbase is for teams whose business data is changed by AI agents. What it does today is in [FEATURES.md](FEATURES.md); this page is what it doesn't do yet. Nothing here has a date.

**Rules that hold for anything added**

- **One write path.** Every change, whatever makes it, goes through permissions, then approval if it needs one, then the audit log.
- **PostgreSQL does the heavy lifting.** Use its own features rather than reimplementing them.
- **Data stays in its region,** including files, queues and vectors.

## Working with data

- **Faster single writes.** They are the slowest part today ([BENCHMARKS.md](BENCHMARKS.md)).
- **Typed tables as the store itself.** Rows are JSON documents today, with a typed copy kept in step.
- **More SQL:** SQL for agents, limited to the tables they may read, and full SQL for owners that still goes through the audit log.
- **Related rows in REST.** GraphQL has them already.
- **Gold tables over joins,** and Delta or Iceberg tables in the lake.
- **Moving very large projects between regions** as a stream, and taking the raw files of imports along.

## Agents

- **Approval for file uploads.** Today an agent may either upload freely or not at all.
- **Agents proposing schema changes** for a person to approve.

## Security

- **Sign-in for your app's own users:** email, magic links, Google, Microsoft and GitHub, multi-factor, and row-level security.
- **An audit log for organisation changes** (members, roles, single sign-on), as projects have.
- **Encrypting webhook secrets and remote agents' credentials** at rest.
- **SAML single sign-on.** OpenID Connect works today.

## For developers

- **Functions, scheduled jobs and queues,** running with permissions of their own so approvals apply to them too.
- **Client libraries** (TypeScript, then .NET) and a command-line tool.
- **Branching and point-in-time restore.**
- **Resumable uploads and image resizing.**
