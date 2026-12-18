import { test, before } from "node:test";
import assert from "node:assert/strict";
import { createClient } from "../dist/index.js";
import { newProject, url } from "./helpers.mjs";

let owner;
let agent;

before(async () => {
  let projectId;
  ({ client: owner, projectId } = await newProject("approvals"));
  const { data, error } = await owner.keys.create({
    name: "billing-agent", kind: "agent",
    grants: [{ collection: "customers", read: true, write: true, requireApproval: true }],
  });
  assert.equal(error, null);
  agent = createClient(url, data.secret, { projectId });
});

test("an agent's write is held: 202 with a proposal", async () => {
  const r = await agent.from("customers").insert({ name: "Held Ltd", credit: 10 }, { reason: "A new customer from the web form" });
  assert.equal(r.error, null);
  assert.equal(r.status, 202);
  assert.deepEqual(r.data, []);
  assert.equal(r.proposal.status, "pending");
  assert.equal(r.proposal.reason, "A new customer from the web form");
  assert.equal(r.proposals.length, 1);
});

test("the owner lists, approves and rejects proposals", async () => {
  const pending = await owner.proposals.list({ status: "pending" });
  assert.equal(pending.error, null);
  assert.equal(pending.data.length, 1);

  const approved = await owner.proposals.approve(pending.data[0].id, { note: "Looks right" });
  assert.equal(approved.error, null);
  assert.equal(approved.data.record.data.name, "Held Ltd");

  const second = await agent.from("customers").update({ credit: 999999 }, { reason: "Raise the limit" }).eq("id", approved.data.record.id);
  assert.equal(second.status, 202);
  const rejected = await owner.proposals.reject(second.proposal.id, { note: "Too high" });
  assert.equal(rejected.error, null);
  assert.equal(rejected.data.status, "rejected");

  const { data: row } = await owner.from("customers").get(approved.data.record.id);
  assert.equal(row.data.credit, 10);
});

test("an agent cannot approve", async () => {
  const held = await agent.from("customers").insert({ name: "Self Approve Ltd" }, { reason: "test" });
  const r = await agent.proposals.approve(held.proposal.id);
  assert.equal(r.status, 403);
  assert.equal(r.error.code, "forbidden");
});

test("an agent's key finds its project by itself", async () => {
  const bare = createClient(url, agent.core.key);
  assert.equal(await bare.projectId(), await agent.projectId());
});
