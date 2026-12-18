import { test, before } from "node:test";
import assert from "node:assert/strict";
import { randomUUID } from "node:crypto";
import { createClient } from "../dist/index.js";
import { linkToken, newProject, totp, url } from "./helpers.mjs";

let owner;
let projectId;
let publishableKey;
const email = `ada-${randomUUID().slice(0, 8)}@example.com`;
const password = "Correct-Horse-Battery-9";

function appClient(storage) {
  return createClient(`${url}/v1/projects/${projectId}`, publishableKey, { auth: storage ? { storage } : {} });
}

before(async () => {
  ({ client: owner, projectId } = await newProject("auth"));
  const r = await owner.request("PUT", "/auth-config", {
    body: { enabled: true, confirmEmail: false, rules: [{ table: "customers", read: "own", insert: true, update: true, ownerField: "owner", anonRead: "none" }] },
  });
  assert.equal(r.error, null);
  publishableKey = r.data.publicKey;
  await owner.from("customers").insert({ name: "Someone else's", owner: "usr_other" });
});

test("settings are public", async () => {
  const { data } = await appClient().auth.getSettings();
  assert.equal(data.enabled, true);
});

test("sign up signs in, and onAuthStateChange hears it", async () => {
  const app = appClient();
  const events = [];
  const { data: { subscription } } = app.auth.onAuthStateChange((event) => events.push(event));
  const { data, error } = await app.auth.signUp({ email, password, data: { plan: "free" } });
  assert.equal(error, null);
  assert.ok(data.session.accessToken);
  assert.equal(data.user.email, email);
  await new Promise((r) => setTimeout(r, 10));
  assert.deepEqual(events, ["INITIAL_SESSION", "SIGNED_IN"]);
  subscription.unsubscribe();
});

test("sign in with password, read the user, change their data", async () => {
  const app = appClient();
  const { data, error } = await app.auth.signInWithPassword({ email, password });
  assert.equal(error, null);
  assert.equal(data.user.email, email);
  const me = await app.auth.getUser();
  assert.equal(me.data.user.metadata.plan, "free");
  const changed = await app.auth.updateUser({ data: { plan: "pro" } });
  assert.equal(changed.data.user.metadata.plan, "pro");
});

test("wrong password", async () => {
  const { error, status } = await appClient().auth.signInWithPassword({ email, password: "nope-nope-nope" });
  assert.equal(status, 400);
  assert.equal(error.code, "invalid_credentials");
});

test("the user's token is held to the row rules", async () => {
  const app = appClient();
  await app.auth.signInWithPassword({ email, password });
  const userId = (await app.auth.getSession()).data.session.user.id;
  const mine = await app.from("customers").insert({ name: "My own row", owner: userId });
  assert.equal(mine.error, null);
  const seen = await app.from("customers").select();
  assert.deepEqual(seen.data.map((r) => r.data.name), ["My own row"]);
});

test("the publishable key alone reads only what the rules open to everyone", async () => {
  const { data, error } = await appClient().from("customers").select();
  assert.ok(error || data.length === 0);
});

test("refresh rotates the refresh token, and reusing an old one ends the session", async () => {
  const app = appClient();
  const { data } = await app.auth.signInWithPassword({ email, password });
  const first = data.session.refreshToken;
  const refreshed = await app.auth.refreshSession();
  assert.equal(refreshed.error, null);
  assert.notEqual(refreshed.data.refreshToken, first);

  const stolen = await app.auth.refreshSession(first);
  assert.equal(stolen.status, 401);
  // The whole sign-in ended, the new refresh token too.
  const after = await appClient().auth.refreshSession(refreshed.data.refreshToken);
  assert.equal(after.status, 401);
});

test("an access token about to end is refreshed before a request", async () => {
  const store = new Map();
  const storage = { getItem: (k) => store.get(k) ?? null, setItem: (k, v) => store.set(k, v), removeItem: (k) => store.delete(k) };
  const app = appClient(storage);
  await app.auth.signInWithPassword({ email, password });
  const key = [...store.keys()][0];
  const saved = JSON.parse(store.get(key));
  store.set(key, JSON.stringify({ ...saved, expiresAt: Math.floor(Date.now() / 1000) }));

  // A new client reads the stored session and refreshes it on first use.
  const later = appClient(storage);
  const events = [];
  later.auth.onAuthStateChange((e) => events.push(e));
  const me = await later.auth.getUser();
  assert.equal(me.error, null);
  assert.ok(events.includes("TOKEN_REFRESHED"));
  assert.notEqual(JSON.parse(store.get(key)).refreshToken, saved.refreshToken);
});

test("sign out ends the session", async () => {
  const app = appClient();
  const { data } = await app.auth.signInWithPassword({ email, password });
  const token = data.session.accessToken;
  await app.auth.signOut();
  assert.equal((await app.auth.getSession()).data.session, null);
  const reuse = await appClient().auth.refreshSession(data.session.refreshToken);
  assert.equal(reuse.status, 401);
  assert.ok(token);
});

test("a magic link signs in", async (t) => {
  const other = `link-${randomUUID().slice(0, 8)}@example.com`;
  const app = appClient();
  const sent = await app.auth.signInWithOtp({ email: other });
  assert.equal(sent.data.sent, true);
  const token = await linkToken(other, "magiclink");
  if (!token) return t.skip("No development outbox on this server.");
  const { data, error } = await app.auth.verifyOtp({ type: "magiclink", token });
  assert.equal(error, null);
  assert.equal(data.user.email, other);
});

test("tokens from a link's address", async () => {
  const app = appClient();
  const { data } = await app.auth.signInWithPassword({ email, password });
  const fresh = appClient();
  const r = await fresh.auth.getSessionFromUrl(`https://app.example.com/#access_token=${data.session.accessToken}&refresh_token=${data.session.refreshToken}&expires_in=3600&token_type=bearer&type=magiclink`);
  assert.equal(r.error, null);
  assert.equal(r.data.user.email, email);
});

test("an authenticator code as a second factor", async () => {
  const app = appClient();
  await app.auth.signInWithPassword({ email, password });
  const enrolled = await app.auth.mfa.enroll();
  assert.equal(enrolled.error, null);
  const confirmed = await app.auth.mfa.confirm(totp(enrolled.data.secret));
  assert.equal(confirmed.error, null);

  const again = appClient();
  const first = await again.auth.signInWithPassword({ email, password });
  assert.equal(first.data.session, null);
  assert.ok(first.data.mfaToken);
  const second = await again.auth.verifyMfa({ mfaToken: first.data.mfaToken, code: totp(enrolled.data.secret) });
  assert.equal(second.error, null);
  assert.equal(second.data.user.mfa, true);

  const removed = await again.auth.mfa.unenroll();
  assert.equal(removed.error, null);
});

test("signInWithOAuth gives the provider's start address", async () => {
  const { data } = await appClient().auth.signInWithOAuth({ provider: "github", redirectTo: "https://app.example.com/done", skipBrowserRedirect: true });
  assert.match(data.url, /\/auth\/authorize\?provider=github&redirect_to=/);
});
