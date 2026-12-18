import { test, before } from "node:test";
import assert from "node:assert/strict";
import { createClient } from "../dist/index.js";
import { newProject, url } from "./helpers.mjs";

let client;
let projectId;

before(async () => {
  ({ client, projectId } = await newProject("platform"));
});

// ---------------------------------------------------------------- Storage

test("storage: buckets, upload, list, download, signed link, remove", async () => {
  const bucket = await client.storage.createBucket("docs", { maxBytes: 1024 * 1024 });
  assert.equal(bucket.error, null);
  assert.ok((await client.storage.listBuckets()).data.some((b) => b.name === "docs"));

  const docs = client.storage.from("docs");
  const up = await docs.upload("invoices/2026 march.txt", "hello, files", { contentType: "text/plain" });
  assert.equal(up.error, null);
  assert.equal(up.status, 201);
  assert.equal(up.data.size, 12);
  const again = await docs.upload("invoices/2026 march.txt", new Blob(["hello again"], { type: "text/plain" }));
  assert.equal(again.status, 200);
  assert.equal(again.data.version, 2);

  const list = await docs.list({ prefix: "invoices/" });
  assert.deepEqual(list.data.map((f) => f.path), ["invoices/2026 march.txt"]);

  const down = await docs.download("invoices/2026 march.txt");
  assert.equal(await down.data.text(), "hello again");

  const signed = await docs.createSignedUrl("invoices/2026 march.txt", 60);
  assert.equal(signed.error, null);
  assert.equal(await (await fetch(signed.data.signedUrl)).text(), "hello again");

  const removed = await docs.remove("invoices/2026 march.txt");
  assert.equal(removed.error, null);
  assert.equal((await docs.download("invoices/2026 march.txt")).status, 404);
});

test("storage: public bucket address", async () => {
  await client.storage.createBucket("site", { public: true });
  await client.storage.from("site").upload("logo.svg", "<svg/>", { contentType: "image/svg+xml" });
  const { data } = await client.storage.from("site").getPublicUrl("logo.svg");
  const res = await fetch(data.publicUrl);
  assert.equal(res.status, 200);
  assert.equal(await res.text(), "<svg/>");
});

// ---------------------------------------------------------------- Functions and jobs

test("functions: invoke with JSON, a path and a query", async () => {
  const made = await client.request("POST", "/functions", {
    body: {
      name: "echo",
      code: `export default async (req) => {
        const body = req.method === "GET" ? null : await req.json();
        return { method: req.method, path: req.path, q: req.query.q, body };
      };`,
    },
  });
  assert.equal(made.error, null);

  const post = await client.functions.invoke("echo", { body: { name: "Ada" } });
  assert.equal(post.error, null);
  assert.deepEqual(post.data.body, { name: "Ada" });
  assert.equal(post.data.method, "POST");

  const get = await client.functions.invoke("echo", { method: "GET", path: "orders/42", query: { q: "x" } });
  assert.equal(get.error, null);
  assert.equal(get.data.method, "GET");
  assert.match(get.data.path, /orders\/42$/);
  assert.equal(get.data.q, "x");
});

test("functions: an error inside the function comes back as an error", async () => {
  await client.request("POST", "/functions", { body: { name: "boom", code: "export default async () => { throw new Error('no'); };" } });
  const r = await client.functions.invoke("boom");
  assert.ok(r.status >= 500);
  assert.equal(r.error.code, "function_error");
});

test("jobs: enqueue, get, wait, list", async () => {
  await client.request("POST", "/functions", { body: { name: "remember", code: "export default async (req) => ({ got: (await req.json()).n });" } });
  const q = await client.jobs.enqueue("remember", { n: 7 }, { key: "remember-7", maxAttempts: 2 });
  assert.equal(q.error, null);
  assert.equal(q.status, 201);
  assert.equal(q.data.status, "queued");
  const done = await client.jobs.wait(q.data.job.id, { timeoutMs: 15000 });
  assert.equal(done.data.status, "succeeded");
  const list = await client.jobs.list({ function: "remember" });
  assert.ok(list.data.some((j) => j.id === q.data.job.id));

  const later = await client.jobs.enqueue("remember", { n: 8 }, { delaySeconds: 3600 });
  const cancelled = await client.jobs.cancel(later.data.job.id);
  assert.equal(cancelled.error, null);
  assert.equal((await client.jobs.get(later.data.job.id)).data.status, "cancelled");
});

// ---------------------------------------------------------------- Streams

test("streams: publish, read, carry on from next", async () => {
  const topic = await client.streams.createTopic({ name: "orders.events", partitions: 2 });
  assert.equal(topic.error, null);
  const one = await client.streams.publish("orders.events", { status: "paid" }, { key: "order-1", headers: { source: "test" } });
  assert.equal(one.status, 201);
  assert.equal(one.data.status, "published");
  const batch = await client.streams.publishBatch("orders.events", [{ key: "order-1", value: { status: "shipped" } }, { key: "order-2", value: "text" }]);
  assert.equal(batch.data.offsets.length, 2);

  const read = await client.streams.read("orders.events", { from: "earliest", limit: 10 });
  assert.equal(read.error, null);
  assert.equal(read.data.messages.length, 3);
  const order1 = read.data.messages.filter((m) => m.key === "order-1").map((m) => m.value.status);
  assert.deepEqual(order1, ["paid", "shipped"]);

  await client.streams.publish("orders.events", { status: "delivered" }, { key: "order-1" });
  const more = await client.streams.read("orders.events", { offsets: read.data.next });
  assert.deepEqual(more.data.messages.map((m) => m.value.status), ["delivered"]);
  assert.equal((await client.streams.verify("orders.events")).data.valid, true);
});

test("streams: a consumer group polls and commits", async () => {
  await client.streams.createTopic({ name: "work", partitions: 1 });
  await client.streams.publishBatch("work", [{ value: 1 }, { value: 2 }, { value: 3 }]);
  const worker = client.streams.group("workers");
  const first = await worker.poll({ topics: ["work"], max: 2, commit: "manual" });
  assert.equal(first.error, null);
  assert.ok(worker.member);
  assert.deepEqual(first.data.messages.map((m) => m.value), [1, 2]);
  const c = await worker.commitMessages(first.data.messages);
  assert.equal(c.error, null);
  const second = await worker.poll({ topics: ["work"], max: 10, commit: "manual" });
  assert.deepEqual(second.data.messages.map((m) => m.value), [3]);
  // Leave without committing what the last poll gave: those messages go to the next member.
  assert.equal((await worker.leave({ commit: "manual" })).error, null);

  // Another member of the group carries on from the last commit.
  const next = client.streams.group("workers", "worker-2");
  const resumed = await next.poll({ topics: ["work"], max: 10 });
  assert.deepEqual(resumed.data.messages.map((m) => m.value), [3]);
});

// ---------------------------------------------------------------- GraphQL

test("graphql: query and a bad query", async () => {
  await client.from("customers").insert({ name: "Graph Ltd", credit: 3 });
  const ok = await client.graphql("query($n: String) { customersCollection(filter: { name: { eq: $n } }) { edges { node { name credit } } } }", { n: "Graph Ltd" });
  assert.equal(ok.error, null);
  assert.deepEqual(ok.data.customersCollection.edges[0].node, { name: "Graph Ltd", credit: 3 });

  const bad = await client.graphql("{ nothingHere }");
  assert.equal(bad.error.code, "graphql");
  assert.ok(bad.errors.length > 0);
});

// ---------------------------------------------------------------- Realtime

test("realtime: row changes, broadcast and presence", async () => {
  const sub = client.realtime.subscribe({ collections: ["customers"], channels: ["room-1"], presence: { name: "tester" } });
  const changes = [];
  const broadcasts = [];
  const presence = [];
  sub.on("change", (row) => changes.push(row)).on("broadcast", (m) => broadcasts.push(m)).on("presence", (p) => presence.push(p));
  const ready = await sub.ready;
  assert.ok(ready.connectionId);

  await client.from("customers").insert({ name: "Live Ltd" });
  await client.realtime.broadcast("room-1", "cursor", { x: 1 });
  const members = await client.realtime.presence("room-1");
  assert.equal(members.data[0].state.name, "tester");

  const deadline = Date.now() + 5000;
  while ((changes.length < 1 || broadcasts.length < 1 || presence.length < 1) && Date.now() < deadline) await new Promise((r) => setTimeout(r, 50));
  sub.close();
  assert.equal(changes[0].data.name, "Live Ltd");
  assert.deepEqual(broadcasts[0].payload, { x: 1 });
  assert.equal(presence[0].event, "join");
  assert.ok(sub.cursor >= changes[0].seq);
});

test("realtime: a bad key fails ready instead of retrying for ever", async () => {
  const bad = createClient(url, "ab_not_a_key", { projectId });
  const sub = bad.realtime.subscribe({});
  await assert.rejects(sub.ready, (e) => e.status === 401);
});

test("realtime: since replays changes from an earlier point", async () => {
  const sub = client.realtime.subscribe({ collections: ["customers"], since: 0, reconnect: false });
  const names = [];
  sub.on("change", (row) => names.push(row.data?.name));
  await sub.ready;
  const deadline = Date.now() + 5000;
  while (!names.includes("Live Ltd") && Date.now() < deadline) await new Promise((r) => setTimeout(r, 50));
  sub.close();
  assert.ok(names.includes("Graph Ltd"));
  assert.ok(names.includes("Live Ltd"));
});
