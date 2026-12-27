# What's next

Anchorbase is for teams whose business data is changed by AI agents. What it does today is in [FEATURES.md](FEATURES.md); this page is what it doesn't do yet. Nothing here has a date.

**Rules that hold for anything added**

- **One write path.** Every change, whatever makes it, goes through permissions, then approval if it needs one, then the audit log.
- **PostgreSQL does the heavy lifting.** Use its own features rather than reimplementing them.
- **Data stays in its region,** including files, queues and vectors.

## Working with data

- **Typed tables as the store itself.** Rows are JSON documents today, with a typed copy (silver) kept in step in the same transaction. Making the typed tables the store means every read, filter, index, constraint, embedding, backup and move reading them instead, and moving existing projects over; it is a project of its own.
- **Delta or Iceberg tables** in the lake, instead of Parquet files with JSON manifests.
- **Gold tables that update by delta over joins.** Joined gold tables are worked out again when either table changes today.
- **Moving a project without holding its writes** for the whole move.

## Agents

- **Batched child lists in GraphQL** (`customer { invoicesCollection }` is one query per parent today), and old values on subscription updates.
- **Held uploads that expire** cleaned up straight away rather than waiting in the blob store.

## Security and trust

- **An independent security review** of the code and a running deployment, with its findings published.
- **SAML extras:** encrypted assertions, signed requests, single logout and scheduled metadata refresh.
- **Published client libraries:** the SDKs on npm, NuGet and PyPI, and the CLI as a .NET tool. Container images are already published, signed, to GitHub's registry on every release tag.

## Running it

- **Creating database servers in the cloud** (Azure, AWS, Google Cloud) from Anchorbase, rather than registering servers made elsewhere, and moving a project between servers.
- **A hosted demo** anyone can try without installing anything.
- **One API shape everywhere** ([API notes](API-NOTES.md)), as a versioned change.
- **Admin dashboard across regions:** today it shows the region it runs in.

## For developers

- **Phone sign-in extras:** phone and password, removing a number, and more text message providers than Twilio.
- **A CDN** in front of public files and transformed images.
