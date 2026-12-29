# Changelog

What changes for people who use or run Anchorbase. The format follows [Keep a Changelog](https://keepachangelog.com/en/1.1.0/).

## [0.2.0] - 2026-12-29

### Added

- **Changed parents are shown.** A pending proposal remembers the version of every row it points at. If one changes before approval, the approver sees which fields changed, then and now, limited to what they may read. Going ahead is noted in the audit log. In the API: `parentChanges` on `GET /proposals`.
- **Policies can stop a proposal when a parent changes.** `stopIfChanged: ["customer.status"]` (or `"customer.*"`) in a policy, also under **Rules & safety** in the studio. A field that does not exist is refused when the policy is saved.
- **A pending delete remembers what goes with it.** If other rows have joined since it was proposed, approving needs a fresh confirmation of exactly those rows (`cascade` on the proposal, `confirmCascade` when approving).
- **Deleting a row says which pending proposals depend on it:** in the studio before you confirm, in a dry run, and in the answer to the delete.

### Changed

- **The license is now Apache 2.0** instead of AGPL-3.0, for the server and everything not already MIT (the SDKs, the CLI and the VS Code extension stay MIT). Version 0.1.0 stays available under AGPL-3.0.
- Approving a delete that has grown now answers `409 cascade_grown` and leaves the proposal pending. Before, it deleted the new rows too. Clients that approve deletes should send `confirmCascade`.
- A dry run of a delete also returns `cascade` and `pendingProposals`.

### Fixed

- A change set that creates a row and others that point at it is accepted. It was refused because the new row was not there yet. List the parent first.
- The changes in a set are always applied in the order they were sent.
- A change set can no longer add a row that points at one the same set deletes.
- The server reports its real version in the admin dashboard and over MCP.

### Upgrading

- The database is upgraded on start (regional migration 13, one new column on proposals). Proposals already waiting do not get the new checks.

## [0.1.0] - 2026-12-27

The first release: a backend on PostgreSQL (or SQLite, to try it) where AI agents propose changes to business data, people approve them, and every change is in a hash-chained audit log. [FEATURES.md](docs/FEATURES.md) has the full list.

- **Agents and approvals:** grants down to fields and rows, approval policies, two-person approval, change sets, dry runs, undo, proposed table changes, held file uploads, read-only SQL for agents, budgets, pausing and a stop-all switch.
- **Audit:** scheduled checks, signed anchors, erasure that keeps the chain verifiable, and export to a SIEM.
- **APIs:** REST, GraphQL with aggregates and subscriptions, MCP, Agent2Agent, realtime, streams and the Kafka protocol.
- **Backend:** storage with resumable uploads and image resizing, edge functions and jobs, webhooks, imports, vector search, app sign-in, silver, gold and lake layers.
- **Running it:** the studio, the admin dashboard, organisations with OpenID Connect and SAML sign-in, regions, backups, preview branches, a Helm chart and a signed container image.
- **Clients:** SDKs for TypeScript, Python and .NET, a CLI and a VS Code extension, all MIT. The server was released under AGPL-3.0.

[0.2.0]: https://github.com/kartik-ramachandran/Anchorbase/compare/v0.1.0...v0.2.0
[0.1.0]: https://github.com/kartik-ramachandran/Anchorbase/releases/tag/v0.1.0
