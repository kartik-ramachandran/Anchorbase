import { test, before } from "node:test";
import assert from "node:assert/strict";
import { createClient } from "../dist/index.js";
import { newProject, url } from "./helpers.mjs";

let client;
let projectId;

before(async () => {
  ({ client, projectId } = await newProject("rows"));
  const { error } = await client.from("customers").insert([
    { name: "Harbour Foods", credit: 5000, status: "active" },
    { name: "Kauri Timber", credit: 12000, status: "active" },
    { name: "Pukeko Print", credit: 800, status: "on_hold" },
    { name: "Tui Brewing", credit: 20000, status: "closed" },
    { name: "Weta Works" },
  ]);
  assert.equal(error, null);
});

test("insert one row returns it with id and version", async () => {
  const { data, error, status, proposal } = await client.from("customers").insert({ name: "Moa Bakery", credit: 100 }, { id: "cus-moa", reason: "new customer" }).single();
  assert.equal(error, null);
  assert.equal(status, 201);
  assert.equal(proposal, null);
  assert.equal(data.id, "cus-moa");
  assert.equal(data.version, 1);
  assert.equal(data.data.name, "Moa Bakery");
});

test("filters: eq, neq, gt, gte, lt, lte", async () => {
  const names = async (q) => (await q).data.map((r) => r.data.name).sort();
  assert.deepEqual(await names(client.from("customers").select().eq("status", "on_hold")), ["Pukeko Print"]);
  assert.ok(!(await names(client.from("customers").select().neq("status", "active"))).includes("Harbour Foods"));
  assert.deepEqual(await names(client.from("customers").select().gt("credit", 12000)), ["Tui Brewing"]);
  assert.deepEqual(await names(client.from("customers").select().gte("credit", 12000)), ["Kauri Timber", "Tui Brewing"]);
  assert.deepEqual(await names(client.from("customers").select().lt("credit", 800)), ["Moa Bakery"]);
  assert.deepEqual(await names(client.from("customers").select().lte("credit", 800)), ["Moa Bakery", "Pukeko Print"]);
});

test("filters: like, ilike, in, is, not, or", async () => {
  const names = async (q) => (await q).data.map((r) => r.data.name).sort();
  assert.deepEqual(await names(client.from("customers").select().like("name", "K*")), ["Kauri Timber"]);
  assert.deepEqual(await names(client.from("customers").select().ilike("name", "%BREW%")), ["Tui Brewing"]);
  assert.deepEqual(await names(client.from("customers").select().in("status", ["on_hold", "closed"])), ["Pukeko Print", "Tui Brewing"]);
  assert.deepEqual(await names(client.from("customers").select().in("name", ["Weta Works", "No, Such"])), ["Weta Works"]);
  assert.ok((await names(client.from("customers").select().is("credit", null))).includes("Weta Works"));
  assert.ok(!(await names(client.from("customers").select().is("credit", "not_null"))).includes("Weta Works"));
  assert.ok(!(await names(client.from("customers").select().not("status", "eq", "active"))).includes("Kauri Timber"));
  assert.deepEqual(await names(client.from("customers").select().or("credit.gte.20000,status.eq.on_hold")), ["Pukeko Print", "Tui Brewing"]);
});

test("order, limit, range and count", async () => {
  const { data, count, error } = await client.from("customers").select("*", { count: "exact" }).gte("credit", 100).order("credit", { ascending: false }).limit(2);
  assert.equal(error, null);
  assert.deepEqual(data.map((r) => r.data.credit), [20000, 12000]);
  assert.equal(count, 5);

  const page = await client.from("customers").select().gte("credit", 100).order("credit").range(1, 2);
  assert.deepEqual(page.data.map((r) => r.data.credit), [800, 5000]);
});

test("select picks fields", async () => {
  const { data } = await client.from("customers").select("name").eq("status", "closed");
  assert.deepEqual(data[0].data, { name: "Tui Brewing" });
});

test("single and maybeSingle", async () => {
  const one = await client.from("customers").select().eq("name", "Kauri Timber").single();
  assert.equal(one.error, null);
  assert.equal(one.data.data.credit, 12000);

  const none = await client.from("customers").select().eq("name", "Nobody").maybeSingle();
  assert.equal(none.error, null);
  assert.equal(none.data, null);

  const many = await client.from("customers").select().eq("status", "active").single();
  assert.equal(many.error.code, "not_single");
});

test("get and history", async () => {
  const { data } = await client.from("customers").get("cus-moa");
  assert.equal(data.data.name, "Moa Bakery");
  const missing = await client.from("customers").get("nope");
  assert.equal(missing.status, 404);
  assert.equal(missing.error.code, "not_found");
  const history = await client.from("customers").history("cus-moa");
  assert.ok(history.data.length >= 1);
});

test("update with baseVersion, and a conflict returns the current row", async () => {
  const { data: row } = await client.from("customers").get("cus-moa");
  const updated = await client.from("customers").update({ credit: 150 }, { baseVersion: row.version, reason: "raise" }).eq("id", "cus-moa").single();
  assert.equal(updated.error, null);
  assert.equal(updated.status, 200);
  assert.equal(updated.data.version, row.version + 1);

  const stale = await client.from("customers").update({ credit: 999 }, { baseVersion: row.version }).eq("id", "cus-moa");
  assert.equal(stale.status, 409);
  assert.equal(stale.error.code, "conflict");
  assert.equal(stale.error.current.data.credit, 150);
});

test("update by filter changes each matching row at the version it read", async () => {
  const { data, error } = await client.from("customers").update({ status: "on_hold" }).eq("status", "closed");
  assert.equal(error, null);
  assert.equal(data.length, 1);
  assert.equal(data[0].data.status, "on_hold");
  const refuse = await client.from("customers").update({ status: "closed" });
  assert.equal(refuse.error.code, "invalid");
});

test("invalid values come back as a 422 with each problem", async () => {
  const { error, status } = await client.from("customers").insert({ credit: "lots" });
  assert.equal(status, 422);
  assert.equal(error.code, "invalid");
  assert.ok(error.errors.length >= 2);
});

test("upsert adds, then changes", async () => {
  const first = await client.from("customers").upsert({ name: "Kea Cafe", credit: 1 }, { id: "cus-kea" }).single();
  assert.equal(first.status, 201);
  const second = await client.from("customers").upsert({ credit: 2 }).eq("id", "cus-kea").single();
  assert.equal(second.status, 200);
  assert.equal(second.data.data.credit, 2);
  assert.equal(second.data.version, 2);
});

test("delete with baseVersion", async () => {
  const { data: row } = await client.from("customers").get("cus-kea");
  const { error, data } = await client.from("customers").delete({ baseVersion: row.version, reason: "gone" }).eq("id", "cus-kea").single();
  assert.equal(error, null);
  assert.equal(data.deleted, true);
  // The row is gone from reads; fetched by id it shows as deleted.
  const list = await client.from("customers").select().eq("id", "cus-kea");
  assert.deepEqual(list.data, []);
  const after = await client.from("customers").get("cus-kea");
  assert.equal(after.data.deleted, true);
});

test("the project id is read from a project URL", async () => {
  const { client: other } = await newProject("rows-url");
  const viaUrl = createClient(`${url}/v1/projects/${projectId}`, other.core.key);
  assert.equal(await viaUrl.projectId(), projectId);
  // A key from another project is refused for this one.
  const { error } = await viaUrl.from("customers").select();
  assert.ok(error);
});

test("a server that is not there gives a network error, not an exception", async () => {
  const offline = createClient("http://127.0.0.1:9", "ab_x", { projectId: "prj_x" });
  const { error, status } = await offline.from("customers").select();
  assert.equal(status, 0);
  assert.equal(error.code, "network_error");
});
