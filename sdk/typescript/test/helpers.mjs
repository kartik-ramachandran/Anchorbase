// Shared setup for the tests. They run against a live server:
//   ANCHORBASE_URL        (default http://localhost:5310)
//   ANCHORBASE_ADMIN_KEY  the platform admin key (required)
import { createHmac, randomUUID } from "node:crypto";
import { createClient, createProject } from "../dist/index.js";

export const url = process.env.ANCHORBASE_URL ?? "http://localhost:5310";
export const adminKey = process.env.ANCHORBASE_ADMIN_KEY;
if (!adminKey) throw new Error("Set ANCHORBASE_ADMIN_KEY to the server's platform admin key.");

/** A new project with a `customers` table, and a client holding its owner key. */
export async function newProject(name = "sdk-ts") {
  const { data, error } = await createProject(url, adminKey, `${name}-${randomUUID().slice(0, 8)}`);
  if (error) throw error;
  const client = createClient(url, data.ownerKey.secret, { auth: { persistSession: false } });
  const made = await client.collections.create({
    name: "customers",
    fields: [
      { name: "name", type: "string", required: true },
      { name: "credit", type: "number" },
      { name: "status", type: "string", values: ["active", "on_hold", "closed"] },
      { name: "owner", type: "string" },
    ],
  });
  if (made.error) throw made.error;
  return { projectId: data.project.id, ownerKey: data.ownerKey.secret, client };
}

/** A six-digit authenticator code for a base32 secret, as an authenticator app makes it. */
export function totp(secret, at = Date.now()) {
  const alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
  let bits = "";
  for (const ch of secret.replace(/=+$/, "").toUpperCase()) bits += alphabet.indexOf(ch).toString(2).padStart(5, "0");
  const key = Buffer.from(bits.match(/.{8}/g).map((b) => parseInt(b, 2)));
  const counter = Buffer.alloc(8);
  counter.writeBigUInt64BE(BigInt(Math.floor(at / 1000 / 30)));
  const h = createHmac("sha1", key).update(counter).digest();
  const o = h[h.length - 1] & 0xf;
  return String((h.readUInt32BE(o) & 0x7fffffff) % 1_000_000).padStart(6, "0");
}

/** The token from the newest emailed link to this address, read from the server's development outbox page. */
export async function linkToken(email, type) {
  for (let i = 0; i < 20; i++) {
    const res = await fetch(`${url}/dev/outbox`);
    if (res.status === 404) return null;
    const html = await res.text();
    for (const article of html.split("<article").slice(1)) {
      if (!article.includes(email)) continue;
      const m = new RegExp(`type=${type}&amp;token=([^&"<]+)`).exec(article);
      if (m) return decodeURIComponent(m[1]);
    }
    await new Promise((r) => setTimeout(r, 100));
  }
  return null;
}

export const sleep = (ms) => new Promise((r) => setTimeout(r, ms));
