# API notes for client authors

Anchorbase's API grew one feature at a time, and some answers are shaped differently from others. The SDKs in [sdk/](../sdk) smooth these over; if you call the API yourself, this is what to expect. Each of these is a candidate for a later, versioned clean-up, not a promise that it will stay this way.

## Status 202: waiting for a person

A 202 always means "nothing happened yet: a person has to decide". What comes with it depends on what was asked for:

| Request | Body with 202 |
|---|---|
| A row write (`POST`, `PATCH`, `PUT`, `DELETE` on records, or a batch) | `{ "status": "pending_approval", "proposal": { … } }` |
| A change set (`POST /changesets`) | `{ "changeSet": "<id>", "status": "pending", "proposals": [ … ] }` |
| An approval that needs a second person | `{ "status": "needs_more_approvals", "proposal": { … } }` |
| A schema change an agent asks for (`POST /schema/proposals`) | `{ "status": "pending", "proposal": { … } }`, the proposal's operation `schema.create_table`, `schema.add_field` and so on |
| A file upload or delete that needs approval (`PUT`/`DELETE` on `/buckets/{b}/files/…`) | `{ "status": "pending", "proposal": { … } }` (an upload also has `file`: its size, type and SHA-256). A resumable upload finishes with 204 and an `X-Anchorbase-Proposal` header instead |
| A job, a stream message, an undo, a handoff | The job, message, undo or handoff itself, with its own `status` |

Read `status` first; the proposal (or proposals) are where their ids are.

## Approving when something moved

A pending proposal from `GET /proposals` may carry `parentChanges` (rows it points at that changed since, limited to what the caller may read), and for a delete, `cascade` (`rows`, `whenProposed`, `tables`, `grown`, `token`) and `pendingProposals`.

- `parentChanges` is a warning, unless an entry has `stops`: then a policy ends the proposal, and approving answers `409` with it marked `conflicted`.
- When `cascade.grown` is true, approving answers `409 cascade_grown` and the proposal stays pending. Show it to the person again, then approve with `{ "confirmCascade": ["<token>"] }`. The token stands for exactly those rows; if more join, it no longer works.

## Dry runs answer 200

A write with `dryRun: true` answers **200** whatever it would have done, with `status` saying what that is: `applied`, `pending_approval` or `denied`, plus the row as it would be. Don't read 200 as "it was applied" on a dry run.

## A deleted row is still found

`GET` on a row that was deleted answers **200** with `"deleted": true` (and its last version), not 404, so a client can tell "deleted" from "never existed". Lists leave deleted rows out. A row that never existed is 404.

## Errors

Almost every error is `{ "error": "<code>", "message": "<sentence for a person>" }`, and the code is the thing to branch on (`forbidden`, `not_found`, `conflict`, `quota`, `region_not_allowed`, `rate_limited`, `invalid`…). Some add fields: a project in another region answers **421** with `region` and `endpoint`; a write conflict carries the server's current row. A request whose JSON cannot be read at all answers 400 with `error: "bad_request"` and the parser's message. GraphQL errors follow GraphQL's own `errors` array.

## Times

Times are UTC. On PostgreSQL they carry a zone (`…Z`); on SQLite some come back without one (`2026-12-18T09:30:00`). Read a time without a zone as UTC.

## `select=` narrows the data, not the row

`?select=name,total` trims each row's `data` to those fields; the row's `id`, `version`, `updatedAt` and `updatedBy` always come back. Fields a key may not see are left out whatever `select` asks for, and masked fields come back masked.

## Writes from people and keys

The same endpoints serve a project key (`Authorization: Bearer …`), a signed-in studio person (cookie plus the `X-Anchorbase-Studio: 1` header) and an app user's token. The studio header is never allowed from other websites (CORS), so a page elsewhere cannot act with someone's studio sign-in.
