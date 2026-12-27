# GraphQL

Every project has a GraphQL API built from its tables, in the style of Supabase's pg_graphql.

- `POST /graphql/v1` with a project key (`Authorization: Bearer <key>`).
- `POST /v1/projects/{id}/graphql` with a key, an app user's token, or a signed-in session.
- `GET` on either path opens a WebSocket for subscriptions (see below).

The schema holds only the tables the caller may read, only the fields they may see, and only the mutations their
grants allow. Writes go through the same path as REST: approvals, policies and the audit log all apply, and a change
held for approval comes back under `proposals`.

## Tables

Each table `invoices` gets:

| Field | What it is |
|---|---|
| `invoicesCollection(filter, orderBy, first, after, offset)` | A page of rows, with `edges`, `pageInfo`, `totalCount` and `aggregate`. |
| `invoices(id)` | One row by id. |
| `insertIntoInvoicesCollection(objects)` | Adds rows, all or nothing. |
| `updateInvoicesCollection(set, filter, atMost)` | Changes the rows the filter matches (at most `atMost`, default 1). |
| `deleteFromInvoicesCollection(filter, atMost)` | Deletes them. |
| `invoicesChanges(filter, operations)` | A subscription: rows as they are added, changed and deleted. |

A reference field (`customer_id` pointing at `customers`) also gives the row it points at (`customer { name }`), and the
table it points at gets the rows pointing back (`customers { invoicesCollection { … } }`).

## Paging

Cursors are keyset cursors: `pageInfo.endCursor` holds the last row's place in the order, and `after` continues from
there. Rows added or deleted meanwhile do not shift the pages, and a deep page costs what the first does. The cursor
has the same form as the REST API's `Next-Cursor`.

```graphql
query ($after: String) {
  invoicesCollection(first: 50, after: $after, orderBy: [{ due: AscNullsLast }]) {
    edges { cursor node { id amount due } }
    pageInfo { hasNextPage endCursor }
  }
}
```

- Send the same `orderBy` with the cursor, or none. A cursor made for another order is refused.
- Without an `orderBy`, rows come oldest first. The row id breaks ties, so every row has one place.
- Ordering on a field some rows leave empty works: those rows come first or last, as the direction says.
- `totalCount` counts every row the filter matches, not only those after the cursor.
- `offset` still works, and so do cursors from before keyset paging.

## Aggregates

`aggregate` counts, sums, averages and finds the smallest and largest values over every row the filter matches, not
just the page. It is worked out in the database (PostgreSQL over the JSONB data; SQLite with `json_extract`).

```graphql
{
  invoicesCollection(filter: { status: { eq: "open" } }) {
    aggregate {
      count
      sum { amount lines }
      avg { amount }
      min { due }
      max { amount due }
    }
  }
}
```

- `sum` and `avg` cover number and integer fields. `min` and `max` also cover dates, times and text.
- A sum of whole numbers is whole; an average is a decimal. With no rows, `count` is 0 and the rest are null.
- Asking only for `aggregate` reads no rows.
- The caller's row filter and app-user policies apply. A field the caller sees masked or not at all is not in their
  schema, so it cannot be summed, averaged or ranged, and it cannot be filtered on either.
- An agent's aggregates show in the access log as `aggregate`.

On SQLite, a filter with text patterns (`like`, `ilike`, `startsWith`), text ranges or times is applied in memory, as
SQLite lists are.

## References

A reference followed from a page of rows is loaded once per table for the whole page, not once per row. The loaded
rows are read as the caller, so the referenced table's grant, row filter, masking and app-user policies apply: a row
the caller may not see comes back as null.

## Subscriptions

Subscriptions use the graphql-transport-ws protocol (the `graphql-ws` library's). Connect a WebSocket with the
subprotocol `graphql-transport-ws` to `/graphql/v1` or `/v1/projects/{id}/graphql`.

```js
import { createClient } from 'graphql-ws';

const client = createClient({
  url: 'wss://your-server/graphql/v1',
  connectionParams: { Authorization: `Bearer ${key}` },
});

client.subscribe(
  { query: 'subscription { invoicesChanges(filter: { amount: { gt: 1000 } }) { operation id record { id amount status } } }' },
  { next: (m) => console.log(m.data.invoicesChanges), error: console.error, complete: () => {} },
);
```

Each change has `operation` (`INSERT`, `UPDATE` or `DELETE`), `id`, `seq` (its place in the audit log) and `record`:
the row after the change, or for a delete, the row as it was. `operations: [UPDATE]` limits which kinds arrive.
The filter is tested on the row after the change (before it, for a delete).

Signing in:

- A key in the `Authorization` header of the upgrade request, checked before the socket opens.
- Or, from a browser (which cannot set headers on a WebSocket), in `connection_init`:
  `{"Authorization": "Bearer <key>"}`, `{"apikey": "<key>"}` or `{"headers": {"Authorization": "…"}}`.
- App users connect to `/v1/projects/{id}/graphql` with their token. People signed in to the studio use their session
  there, from the studio's own site.

What is checked:

- Every change is checked as it goes out, as the caller is at that moment: their grant, row filter, hidden and masked
  fields, and app-user policies. A row they could not read is never sent, and a row that moves out of their filter
  stops being sent.
- The socket checks its key again every minute. A key that has been revoked, paused or expired closes the socket
  (4403). When a key's grants change, its subscriptions end with an error, and the client subscribes again.
- An agent's subscriptions show in the access log as `subscription`, with the rows it was sent.

Limits (per server, under `Anchorbase:GraphQL`):

| Setting | Default | |
|---|---|---|
| `MaxSubscriptionsPerConnection` | 25 | More are refused with an `error` message. |
| `MaxConnectionsPerKey` | 10 | More are closed with 4403. App users count per user; visitors not signed in, per address. |
| `InitSeconds` | 10 | A socket that sends no `connection_init` in time is closed with 4408. |
| `RecheckSeconds` | 60 | How often an open socket checks its key. |

How it works: changes are read from the audit log, so each one arrives, not just each row's latest state. Each
project with someone subscribed has one reader. It wakes on the same change signal as the realtime stream (raised
on other servers through the cluster bus), reads the new entries once, and hands them to every connection. A
connection that falls far behind is closed (4500) rather than skipping changes.

Queries and mutations can also be sent over the socket, as `subscribe` messages; they answer once and complete.
