import { test, before } from "node:test";
import assert from "node:assert/strict";
import { createClient } from "../dist/index.js";
import { newProject, url } from "./helpers.mjs";

let owner;
let agent;
let agentKeyId;
let projectId;

before(async () => {
  ({ client: owner, projectId } = await newProject("governance"));
  const { data } = await owner.keys.create({ name: "billing-agent", kind: "agent", grants: [{ collection: "customers", read: true, write: true, requireApproval: true }] });
  agentKeyId = data.key.id;
  agent = createClient(url, data.secret, { projectId });
  await owner.from("customers").insert({ name: "Base Ltd", credit: 1 }, { id: "cus-base" });
});

test("a dry run says what would happen and saves nothing", async () => {
  const own = await owner.from("customers").insert({ name: "Maybe Ltd" }).dryRun();
  assert.equal(own.error, null);
  assert.deepEqual(own.data, []);
  assert.equal(own.previews[0].wouldBe, "applied");
  const held = await agent.from("customers").update({ credit: 2 }).eq("id", "cus-base").dryRun();
  assert.equal(held.previews[0].wouldBe, "pending_approval");
  assert.equal(held.previews[0].after.credit, 2);
  assert.equal((await owner.from("customers").select().eq("name", "Maybe Ltd")).data.length, 0);
  assert.equal((await owner.proposals.list({ status: "pending" })).data.length, 0);
});

test("a change set is decided as a whole", async () => {
  const set = await agent.changeSets.submit({
    reason: "Move the credit to the new account",
    changes: [
      { collection: "customers", operation: "create", id: "cus-new", data: { name: "New Ltd", credit: 1 } },
      { collection: "customers", operation: "update", id: "cus-base", data: { credit: 0 }, baseVersion: 1 },
    ],
  });
  assert.equal(set.status, 202);
  assert.equal(set.data.status, "pending_approval");
  assert.ok(set.data.changeSet);
  const part = set.data.results[0].proposal.id;

  const alone = await owner.proposals.approve(part);
  assert.equal(alone.status, 409);
  assert.equal(alone.error.code, "part_of_change_set");

  const comment = await owner.proposals.comment(part, "Checked with finance");
  assert.equal(comment.status, 201);
  assert.equal(comment.data.text, "Checked with finance");

  const approved = await owner.changeSets.approve(set.data.changeSet, { note: "ok" });
  assert.equal(approved.error, null);
  assert.equal(approved.data.status, "applied");
  assert.equal((await owner.from("customers").get("cus-base")).data.data.credit, 0);

  const dry = await owner.changeSets.submit({ dryRun: true, changes: [{ collection: "customers", operation: "delete", id: "cus-new" }] });
  assert.equal(dry.data.status, "dry_run");
});

test("rejecting a change set", async () => {
  const set = await agent.changeSets.submit({ reason: "r", changes: [{ collection: "customers", operation: "create", data: { name: "No Ltd" } }] });
  const rejected = await owner.changeSets.reject(set.data.changeSet, { note: "no" });
  assert.equal(rejected.error, null);
  assert.equal(rejected.data.proposals[0].status, "rejected");
});

test("approve and reject many at once", async () => {
  const a = (await agent.from("customers").insert({ name: "One" }, { reason: "r" })).proposal.id;
  const b = (await agent.from("customers").insert({ name: "Two" }, { reason: "r" })).proposal.id;
  const approved = await owner.proposals.approveMany([a, "chg_missing"], { note: "bulk" });
  assert.equal(approved.data.results[0].status, "applied");
  assert.equal(approved.data.results[1].status, "error");
  const rejected = await owner.proposals.rejectMany([b]);
  assert.equal(rejected.data.results[0].status, "rejected");
});

test("keys: change, pause, resume, rotate", async () => {
  const changed = await owner.keys.update(agentKeyId, { name: "billing-agent-2", writesPerDay: 100 });
  assert.equal(changed.data.name, "billing-agent-2");
  await owner.keys.pause(agentKeyId, { reason: "Looking into it" });
  const paused = await agent.from("customers").select();
  assert.equal(paused.status, 403);
  assert.equal(paused.error.code, "key_paused");
  await owner.keys.resume(agentKeyId);
  assert.equal((await agent.from("customers").select()).error, null);

  const rotated = await owner.keys.rotate(agentKeyId);
  assert.equal(rotated.status, 201);
  assert.notEqual(rotated.data.key.id, agentKeyId);
  const fresh = createClient(url, rotated.data.secret, { projectId });
  assert.equal((await fresh.from("customers").select()).error, null);
  // The old secret stopped working at once.
  assert.equal((await agent.from("customers").select()).status, 401);
  agent = fresh;
});

test("undo a change, read the access log and agent activity", async () => {
  const { data: row } = await owner.from("customers").update({ credit: 99 }).eq("id", "cus-base").single();
  const undone = await owner.audit.undo(row.seq, { reason: "Typed the wrong number" });
  assert.equal(undone.error, null);
  assert.equal(undone.data.status, "undone");
  assert.equal((await owner.from("customers").get("cus-base")).data.data.credit, 0);

  const since = await owner.audit.undoSince({ actor: "key_nobody", since: new Date(Date.now() - 3600_000) });
  assert.equal(since.data.undone, 0);

  assert.ok(Array.isArray((await owner.audit.list({ limit: 5 })).data));
  assert.ok(Array.isArray((await owner.audit.accessLog({ limit: 5 })).data));
  const activity = await owner.audit.agentActivity({ days: 1 });
  assert.ok(activity.data.some((a) => a.key.id === agentKeyId));
  assert.equal((await agent.audit.undo(row.seq)).status, 403);
});
