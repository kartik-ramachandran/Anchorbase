# What's next

Anchorbase is for teams whose business data is changed by AI agents. What it does today is in [FEATURES.md](FEATURES.md); this page is what it doesn't do yet. Nothing here has a date.

**Rules that hold for anything added**

- **One write path.** Every change, whatever makes it, goes through permissions, then approval if it needs one, then the audit log.
- **PostgreSQL does the heavy lifting.** Use its own features rather than reimplementing them.
- **Data stays in its region,** including files, queues and vectors.

## Working with data

- **Typed tables as the store itself.** Rows are JSON documents today, with a typed copy kept in step.
- **More SQL:** SQL for agents, limited to the tables they may read, and full SQL for owners that still goes through the audit log.
- **Gold tables over joins,** and Delta or Iceberg tables in the lake.
- **Moving very large projects between regions** as a stream, and taking the raw files of imports along.
- **GraphQL subscriptions, aggregates and keyset cursors.**

## Agents

- **Approval for file uploads.** Today an agent may either upload freely or not at all.
- **Agents proposing schema changes** for a person to approve.

## Security and trust

- **An independent security review** of the code and a running deployment, with its findings published.
- **SAML single sign-on.** OpenID Connect works today.
- **Signed releases:** container images and binaries signed in CI, with provenance. The release workflow is written; it needs signing keys and a registry.

## Running it

- **Creating database servers in the cloud** (Azure, AWS, Google Cloud) from Anchorbase, rather than registering servers made elsewhere, and moving a project between servers.
- **A hosted demo** anyone can try without installing anything.
- **One API shape everywhere** ([API notes](API-NOTES.md)), as a versioned change.

## For developers

- **Resumable uploads and image resizing.**
- **Phone sign-in** for apps' users.
