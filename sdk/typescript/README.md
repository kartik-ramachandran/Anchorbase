# @anchorbase/client

The JavaScript and TypeScript client for [Anchorbase](https://github.com/kartik-ramachandran/Anchorbase). It reads and writes rows, handles changes that wait for approval, signs your app's users in, and reaches storage, functions, jobs, streams, realtime and GraphQL.

It has no dependencies. It uses `fetch`, so it runs in browsers, Node 18 and later, Deno, Bun and edge runtimes.

```
npm install @anchorbase/client
```

## Connect

```ts
import { createClient } from "@anchorbase/client";

// A project key (owner or agent). The project is found from the key.
const client = createClient("http://localhost:5310", process.env.ANCHORBASE_KEY!);

// In an app: the project's address and its publishable key (pk_…).
const app = createClient("https://api.example.com/v1/projects/prj_123", "pk_…");
```

Every call returns `{ data, error, status }`. It does not throw for HTTP errors: check `error`. `error.code` is the server's code (`conflict`, `invalid`, `forbidden`, `not_found`, …). A status of `0` means the request never reached the server.

## Rows

```ts
const { data, error, count } = await client
  .from("customers")
  .select("name,credit", { count: "exact" })
  .eq("status", "active")
  .gte("credit", 1000)
  .order("credit", { ascending: false })
  .range(0, 9);
```

Each row is `{ id, version, seq, data, updatedAt, updatedBy }`. Your fields are in `data`.

Filters: `eq`, `neq`, `gt`, `gte`, `lt`, `lte`, `like`, `ilike` (`*` or `%` match anything), `in`, `is` (`null`, `"not_null"`, `true`, `false`), `not`, `or("credit.gt.5,status.eq.active")`, `and(...)`, `match({...})` and `filter(column, operator, value)`. Then `order`, `limit`, `offset`, `range`, and `single()` or `maybeSingle()` for one row.

```ts
const { data: row } = await client.from("customers").get("CUS-118");      // one row by id
const { data: then } = await client.from("customers").get("CUS-118", { asOf: 1042 }); // as it was
const { data: changes } = await client.from("customers").history("CUS-118");
```

### Writing, safely

Pass the version you read as `baseVersion`. If someone changed the row since, the write fails with a 409 and `error.current` holds the row as it is now. Pass a `reason`: the approver sees it, and the audit log keeps it.

```ts
const { data: row } = await client.from("customers").get("CUS-118");

const { data, error, status, proposal } = await client
  .from("customers")
  .update({ credit_limit: 50000 }, { baseVersion: row.version, reason: "Asked for a higher limit before a large order" })
  .eq("id", "CUS-118")
  .single();

if (status === 202) console.log("Waiting for approval:", proposal.id);
else if (error?.code === "conflict") console.log("Changed meanwhile:", error.current);
```

- `insert(values, { id?, reason? })` adds one row or a list of rows.
- `update(values, { baseVersion?, reason? })` changes the rows the filters pick. With `.eq("id", …)` it changes that row. With other filters it reads the matching rows and changes each at the version it read. A `null` value removes the field.
- `upsert(values, { id, baseVersion?, reason? })` changes the row, or adds it if there is none.
- `delete({ baseVersion?, reason? })` deletes the rows the filters pick.
- `update` and `delete` need a filter.

Writes return the rows written in `data` (one row with `.single()`). A change that waits for a person comes back with status `202`, no row, and the proposal in `proposal` (and all of them in `proposals`).

### Deciding

```ts
const { data: pending } = await owner.proposals.list({ status: "pending" });
await owner.proposals.approve(pending[0].id, { note: "Checked with finance" });
await owner.proposals.reject(pending[1].id, { note: "Too high" });
```

Agent keys see only their own proposals and cannot approve.

### Dry runs

Add `.dryRun()` to a write to see what would happen without saving anything. `previews` says, for each write, what it would be (`applied`, `pending_approval`, …), the row now, and the row after.

```ts
const { previews } = await agent.from("customers").update({ credit: 0 }).eq("id", "CUS-118").dryRun();
console.log(previews[0].wouldBe, previews[0].after);
```

### Change sets

Changes that belong together are approved or rejected together. A part of a set cannot be approved alone (409 `part_of_change_set`).

```ts
const { data: set } = await agent.changeSets.submit({
  reason: "Move the credit to the new account",
  changes: [
    { collection: "customers", operation: "create", id: "CUS-200", data: { name: "New Ltd", credit: 5000 } },
    { collection: "customers", operation: "update", id: "CUS-118", data: { credit: 0 }, baseVersion: 3 },
  ],
});
await owner.changeSets.approve(set.changeSet, { note: "Checked" }); // or reject
```

`submit({ ..., dryRun: true })` previews the whole set.

## Approvals and oversight

```ts
await owner.proposals.comment(id, "Is this the right account?");
await owner.proposals.approveMany([a, b], { note: "Month-end batch" }); // each on its own; each result says how it went
await owner.proposals.rejectMany([c]);

await owner.keys.update(keyId, { writesPerDay: 100 });   // also name, grants, expiresAt, noExpiry, noBudget
await owner.keys.pause(keyId, { reason: "Looking into it" }); // its requests answer 403 key_paused
await owner.keys.resume(keyId);
const { data: rotated } = await owner.keys.rotate(keyId, { graceMinutes: 60 }); // rotated.secret

await owner.audit.undo(seq, { reason: "Typed the wrong number" });            // one change, by its audit position
await owner.audit.undoSince({ actor: keyId, since: "2026-12-01T00:00:00Z" }); // everything one key did since then
await owner.audit.accessLog({ actor: keyId });   // what it read
await owner.audit.agentActivity({ days: 7 });    // each agent's reads, changes and proposals
await owner.audit.verify();                      // check the hash chain
```

## Your app's users

Turn on sign-in under **Authentication** in the studio. Then, with the publishable key:

```ts
await app.auth.signUp({ email, password, data: { plan: "free" } });
const { data, error } = await app.auth.signInWithPassword({ email, password });
if (data?.mfaToken) await app.auth.verifyMfa({ mfaToken: data.mfaToken, code });

await app.auth.signInWithOtp({ email, redirectTo: "https://app.example.com/welcome" }); // email a sign-in link
await app.auth.getSessionFromUrl(); // on the page the link opens: reads the tokens from the address

const { data: { user } } = await app.auth.getUser();
await app.auth.updateUser({ data: { plan: "pro" } });
await app.auth.signOut();

app.auth.onAuthStateChange((event, session) => console.log(event)); // SIGNED_IN, TOKEN_REFRESHED, SIGNED_OUT, …
```

Once signed in, every request carries the user's access token, and the project's row rules apply. The client refreshes the token shortly before it ends. Each refresh gives a new refresh token. Using an old one again ends the whole session, so a copied token stops working.

The session is kept in `localStorage` in a browser and in memory elsewhere. Pass `auth: { storage }` to keep it somewhere else, or `auth: { persistSession: false }` to not keep it.

Also: `resetPasswordForEmail`, `verifyOtp`, `signInWithOAuth({ provider })`, `refreshSession`, `setSession`, `getSession`, and `auth.mfa.enroll()`, `confirm(code)`, `unenroll()` for authenticator codes.

## Storage

```ts
await client.storage.createBucket("invoices", { maxBytes: 10_000_000, allowedTypes: ["application/pdf"] });
const invoices = client.storage.from("invoices");
await invoices.upload("2026/march.pdf", file, { contentType: "application/pdf" });
const { data: blob } = await invoices.download("2026/march.pdf");
const { data: link } = await invoices.createSignedUrl("2026/march.pdf", 600);   // link.signedUrl
const { data: files } = await invoices.list({ prefix: "2026/" });
await invoices.remove("2026/march.pdf");
```

Files in a public bucket: `(await client.storage.from("site").getPublicUrl("logo.svg")).data.publicUrl`.

## Functions and jobs

```ts
const { data } = await client.functions.invoke("close-order", { body: { id: "o1" } });
await client.functions.invoke("report", { method: "GET", path: "monthly", query: { year: "2026" } });

const { data: queued } = await client.jobs.enqueue("send-reminder", { user: "u_42" }, { delaySeconds: 3600, key: "reminder-u_42" });
const { data: job } = await client.jobs.wait(queued.job.id);
```

## Streams

```ts
await client.streams.publish("orders.events", { status: "paid" }, { key: "order-42" });
const { data } = await client.streams.read("orders.events", { from: "earliest", limit: 100 });
const more = await client.streams.read("orders.events", { offsets: data.next, wait: 20000 });

const worker = client.streams.group("billing");
for (;;) {
  const { data } = await worker.poll({ topics: ["orders.events"], waitMs: 20000 });
  for (const m of data.messages) handle(m.value); // the next poll commits these
}
```

With `commit: "manual"`, call `worker.commit(...)` or `worker.commitMessages(messages)` yourself.

## Realtime

```ts
const sub = client.realtime
  .subscribe({ collections: ["customers"], channels: ["room-1"], presence: { name: "Ada" } })
  .on("change", (row) => console.log(row.id, row.deleted ? "deleted" : row.data))
  .on("broadcast", (m) => console.log(m.event, m.payload))
  .on("presence", (p) => console.log(p.members));
await sub.ready;

await client.realtime.broadcast("room-1", "cursor", { x: 10, y: 20 });
sub.close();
```

If the connection drops, it connects again and carries on from the last change it saw. `since` starts from an earlier point in the audit log.

## GraphQL

```ts
const { data, errors } = await client.graphql(
  `query($s: String) { customersCollection(filter: { status: { eq: $s } }) { edges { node { name credit } } } }`,
  { s: "active" },
);
```

## Anything else

`client.request(method, path, options)` calls any route under `/v1/projects/{project}`, with the same key and result shape. `createProject(url, adminKey, name)` makes a project with the platform admin key.

## Tests

The tests run against a live server:

```
npm install
npm run build
ANCHORBASE_URL=http://localhost:5310 ANCHORBASE_ADMIN_KEY=<platform admin key> npm test
```

Each test file makes its own project. The sign-in tests make many sign-in requests from one address, so raise the server's limit for a test run (`Anchorbase__AuthRequestsPerMinute=10000`). The magic-link test reads the server's development outbox (`/dev/outbox`) and is skipped when there is none.

## License

MIT ([LICENSE](LICENSE)). The Anchorbase server itself is Apache 2.0.
