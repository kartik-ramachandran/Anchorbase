// Browser tests for the studio. They drive a real server: start one, then
//   ANCHORBASE_URL=http://127.0.0.1:5390 ANCHORBASE_ADMIN_KEY=... node --test
// Each test makes its own project. CHROME may name a Chromium to use; otherwise Playwright's own is used.
import { test, before, after } from 'node:test';
import assert from 'node:assert/strict';
import { chromium } from 'playwright-core';

const base = (process.env.ANCHORBASE_URL || 'http://127.0.0.1:5390').replace(/\/$/, '');
const admin = process.env.ANCHORBASE_ADMIN_KEY;
if (!admin) throw new Error('Set ANCHORBASE_ADMIN_KEY (and ANCHORBASE_URL) to run the studio tests.');

let browser;
before(async () => { browser = await chromium.launch({ executablePath: process.env.CHROME || undefined, headless: true }); });
after(async () => { await browser?.close(); });

async function call(key, method, path, body) {
  const res = await fetch(base + path, {
    method, headers: { Authorization: `Bearer ${key}`, 'Content-Type': 'application/json' }, body: body === undefined ? undefined : JSON.stringify(body),
  });
  const text = await res.text();
  const data = text ? JSON.parse(text) : null;
  if (!res.ok) throw new Error(`${method} ${path}: ${res.status} ${text.slice(0, 300)}`);
  return data;
}

/** A project with a customers table, three rows and an agent whose changes need approval. */
async function project(name) {
  const created = await call(admin, 'POST', '/v1/projects', { name });
  const id = created.project.id;
  const owner = created.ownerKey.secret;
  const P = (p) => `/v1/projects/${id}${p}`;
  await call(owner, 'POST', P('/collections'), {
    name: 'customers',
    fields: [{ name: 'name', type: 'string', required: true }, { name: 'region', type: 'string' },
      { name: 'credit_limit', type: 'number' }, { name: 'status', type: 'string' }],
  });
  for (const [cid, region, limit] of [['c1', 'nz', 5000], ['c2', 'nz', 8000], ['c3', 'au', 9000]])
    await call(owner, 'POST', P('/collections/customers/records'), { id: cid, data: { name: `Customer ${cid}`, region, credit_limit: limit, status: 'active' } });
  const key = await call(owner, 'POST', P('/keys'), { name: 'billing agent', kind: 'agent', grants: [{ collection: 'customers', read: true, write: true, requireApproval: true }] });
  const agent = (method, path, body) => call(key.secret, method, P(path), body);
  return { id, owner, P, agent, agentKeyId: key.key.id, api: (method, path, body) => call(owner, method, P(path), body), cleanup: () => call(owner, 'DELETE', `/v1/projects/${id}?confirm=${encodeURIComponent(name)}`).catch(() => {}) };
}

/** A signed-in studio page on a view, failing the test on any script error. */
async function studio(t, p, view, viewport = { width: 1440, height: 900 }) {
  const page = await browser.newPage({ viewport });
  const errors = [];
  page.on('pageerror', (e) => errors.push(e.message));
  // Answers the studio expects, and the connection the storage test cuts on purpose, are not script errors.
  page.on('console', (m) => { if (m.type() === 'error' && !/status of (404|409|422|423)|ERR_CONNECTION_RESET/.test(m.text())) errors.push(m.text()); });
  await page.addInitScript((key) => sessionStorage.setItem('anchorbase.key', key), p.owner);
  await page.goto(`${base}/app#${view}`, { waitUntil: 'networkidle' });
  await page.waitForSelector('.main .page', { state: 'attached' });
  t.after(async () => { await page.close(); assert.deepEqual(errors, [], 'script errors in the studio'); });
  return page;
}

test('every view renders, on a desktop and on a phone', async (t) => {
  const p = await project('Studio views');
  t.after(p.cleanup);
  await p.agent('PATCH', '/collections/customers/records/c1', { data: { credit_limit: 6000 }, reason: 'Paid early' });
  const views = ['home', 'tables', 'sql', 'approvals', 'activity', 'storage', 'realtime', 'agents', 'webhooks', 'functions', 'streams', 'auth',
    'import', 'layers', 'audit', 'graphql', 'docs', 'keys', 'governance', 'regions', 'settings', 'start'];
  for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    const page = await studio(t, p, 'home', viewport);
    for (const view of views) {
      await page.evaluate((v) => { location.hash = v; }, view);
      await page.waitForLoadState('networkidle');
      await page.waitForTimeout(150);
      const text = await page.locator('.main').innerText();
      assert.ok(!text.includes('Something went wrong'), `${view} at ${viewport.width}px: ${text.slice(0, 200)}`);
    }
  }
});

test('a change set is one card, approved whole', async (t) => {
  const p = await project('Studio change set');
  t.after(p.cleanup);
  await p.agent('POST', '/changesets', { reason: 'Merge two accounts', changes: [
    { collection: 'customers', operation: 'update', id: 'c1', data: { status: 'merged' } },
    { collection: 'customers', operation: 'update', id: 'c2', data: { credit_limit: 13000 } }] });
  const page = await studio(t, p, 'approvals');
  const card = page.locator('article.change-set');
  await assert.doesNotReject(card.waitFor());
  assert.match(await card.innerText(), /Change set · 2 changes/);
  await card.getByRole('button', { name: 'Approve all' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Applied all 2'));
  const c2 = await p.api('GET', '/collections/customers/records/c2');
  assert.equal(c2.data.credit_limit, 13000);
});

test('an approver can change the figure before approving', async (t) => {
  const p = await project('Studio edit');
  t.after(p.cleanup);
  await p.agent('PATCH', '/collections/customers/records/c1', { data: { credit_limit: 7000 }, reason: 'Order of 6,800' });
  const page = await studio(t, p, 'approvals');
  await page.getByRole('button', { name: 'Edit before approving' }).click();
  await page.getByLabel('New value for credit_limit').fill('6800');
  await page.locator('article.proposal').getByRole('button', { name: 'Approve', exact: true }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Approved'));
  assert.equal((await p.api('GET', '/collections/customers/records/c1')).data.credit_limit, 6800);
});

test('a change that needs two people says so, and waits for the second', async (t) => {
  const p = await project('Studio two people');
  t.after(p.cleanup);
  await p.api('PUT', '/governance', { policies: [{ name: 'Big rises need two', table: 'customers', operation: 'update',
    when: [{ field: 'credit_limit', op: 'increases_by_pct', value: 50 }], action: 'two_people' }] });
  await p.agent('PATCH', '/collections/customers/records/c2', { data: { credit_limit: 50000 }, reason: 'Large order' });
  const page = await studio(t, p, 'approvals');
  const card = page.locator('article.proposal').first();
  assert.match(await card.innerText(), /0 of 2 approvals/);
  assert.match(await card.innerText(), /Big rises need two/);
  await card.getByRole('button', { name: 'Approve', exact: true }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes("someone else's approval"));
  await page.waitForFunction(() => document.querySelector('.approvals-count')?.textContent.includes('1 of 2'));
  assert.equal((await p.api('GET', '/collections/customers/records/c2')).data.credit_limit, 8000);
});

test('several changes are approved at once, and the keyboard moves between them', async (t) => {
  const p = await project('Studio bulk');
  t.after(p.cleanup);
  await p.agent('PATCH', '/collections/customers/records/c1', { data: { status: 'vip' }, reason: 'a' });
  await p.agent('PATCH', '/collections/customers/records/c2', { data: { status: 'vip' }, reason: 'b' });
  const page = await studio(t, p, 'approvals');
  await page.keyboard.press('j');
  assert.equal(await page.evaluate(() => document.activeElement?.matches('article.proposal')), true);
  await page.keyboard.press('x');
  await page.keyboard.press('j');
  await page.keyboard.press('x');
  assert.match(await page.locator('.bulk-bar').innerText(), /2 changes selected/);
  await page.getByRole('button', { name: 'Approve selected' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Approved 2'));
  assert.equal((await p.api('GET', '/proposals?status=pending')).length, 0);
});

test('policies are written in the studio, and the kill switch stops agents', async (t) => {
  const p = await project('Studio rules');
  t.after(p.cleanup);
  const page = await studio(t, p, 'governance');
  await page.getByRole('button', { name: 'Add policy' }).click();
  await page.getByLabel('Policy name').fill('Never close accounts');
  await page.getByRole('button', { name: 'Save policies' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Policies saved'));
  const g = await p.api('GET', '/governance');
  assert.equal(g.policies[0].name, 'Never close accounts');

  await page.getByRole('button', { name: 'Stop all agents' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Every agent is stopped'));
  await assert.rejects(p.agent('GET', '/collections/customers/records'), /423/);
  await page.getByRole('button', { name: 'Start agents again' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('can work again'));
  await p.agent('GET', '/collections/customers/records');
});

test('a key is paused from Access, and a change is undone from the audit log', async (t) => {
  const p = await project('Studio keys and undo');
  t.after(p.cleanup);
  const page = await studio(t, p, 'keys');
  const row = page.locator('tr', { hasText: 'billing agent' });
  await row.getByRole('button', { name: 'Pause' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('is paused'));
  await page.locator('tr', { hasText: 'billing agent' }).getByText(/^Paused/).waitFor();
  await assert.rejects(p.agent('GET', '/collections/customers/records'), /403/);

  await p.api('PATCH', '/collections/customers/records/c3', { data: { credit_limit: 1 } });
  await page.evaluate(() => { location.hash = 'audit'; });
  await page.waitForLoadState('networkidle');
  const entry = page.locator('tr', { hasText: 'record.updated' }).first();
  await entry.getByRole('button', { name: 'Undo' }).click();
  await entry.getByRole('button', { name: 'Undo this change' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Undone'));
  assert.equal((await p.api('GET', '/collections/customers/records/c3')).data.credit_limit, 9000);
});

test('agent activity shows what an agent read and changed', async (t) => {
  const p = await project('Studio activity');
  t.after(p.cleanup);
  await p.agent('GET', '/collections/customers/records');
  await p.agent('PATCH', '/collections/customers/records/c1', { data: { status: 'vip' }, reason: 'x' });
  await new Promise((r) => setTimeout(r, 6000)); // The read log is written every few seconds.
  const page = await studio(t, p, 'activity');
  const card = page.locator('.agent-card', { hasText: 'billing agent' });
  await card.waitFor();
  assert.match(await card.innerText(), /3\s*rows read/);
  assert.match(await card.innerText(), /1\s*waiting/);
  assert.match(await page.locator('.main').innerText(), /What agents read/);
});

test('a record is erased from its drawer, and the audit log is anchored and streamed', async (t) => {
  const p = await project('Studio erase and proof');
  t.after(p.cleanup);
  const page = await studio(t, p, 'tables');
  await page.getByText('customers', { exact: true }).first().click();
  await page.getByText('Customer c2').first().click();
  await page.getByRole('button', { name: 'Erase…' }).click();
  await page.getByLabel('Why it is erased').fill('Request ER-7');
  await page.getByRole('button', { name: 'Erase for good' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.startsWith('Erased'));
  await assert.rejects(p.api('GET', '/collections/customers/records/c2'), /404/);

  await page.evaluate(() => { location.hash = 'audit'; });
  await page.waitForLoadState('networkidle');
  await page.locator('.banner.ok').waitFor();
  assert.match(await page.locator('.banner.ok').innerText(), /had their data erased on request/);
  await page.locator('.proof-panel summary').click();
  await page.getByRole('button', { name: 'Anchor now' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('signed and published'));
  await page.getByRole('button', { name: 'Check anchors' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('match the log'));
  await page.getByLabel('Collector address').fill('https://collector.example/services/collector');
  await page.getByLabel('Its value').fill('Splunk test-token');
  await page.getByRole('button', { name: 'Start streaming' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Streaming from now on'));
  const sinks = await p.api('GET', '/audit/sinks');
  assert.equal(sinks[0].format, 'splunk');
  assert.equal(sinks[0].headerName, 'Authorization');
});

test('an MCP client is connected from the consent page', async (t) => {
  // A person with an account and a project, signed in by cookie.
  const email = `oauth-${Date.now()}@example.test`;
  const signup = await fetch(`${base}/auth/signup`, {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Anchorbase-Studio': '1' },
    body: JSON.stringify({ email, password: 'correct horse battery staple', name: 'Consenting Person', organization: 'Consent Ltd' }),
  });
  assert.equal(signup.status, 201);
  const cookie = signup.headers.get('set-cookie').split(';')[0];
  const orgId = (await signup.json()).organizations[0].id;
  const created = await fetch(`${base}/v1/orgs/${orgId}/projects`, {
    method: 'POST', headers: { 'Content-Type': 'application/json', 'X-Anchorbase-Studio': '1', Cookie: cookie }, body: JSON.stringify({ name: 'Consent project' }),
  }).then((r) => r.json());
  const client = await fetch(`${base}/oauth/register`, {
    method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ client_name: 'Browser test agent', redirect_uris: ['https://client.example/callback'] }),
  }).then((r) => r.json());

  const context = await browser.newContext();
  const [name, value] = cookie.split('=');
  await context.addCookies([{ name, value, url: base }]);
  const page = await context.newPage();
  t.after(() => context.close());
  let landed = null;
  await page.route('https://client.example/**', (route) => { landed = route.request().url(); return route.fulfill({ status: 200, body: 'ok' }); });
  const q = new URLSearchParams({ response_type: 'code', client_id: client.client_id, redirect_uri: 'https://client.example/callback', code_challenge: 'x'.repeat(43), code_challenge_method: 'S256', state: 's1' });
  await page.goto(`${base}/oauth/authorize?${q}`, { waitUntil: 'networkidle' });
  assert.match(await page.locator('h1').innerText(), /Connect Browser test agent\?/);
  assert.equal(await page.locator('#project').inputValue(), created.id);
  await page.getByRole('button', { name: 'Connect' }).click();
  await page.waitForURL('https://client.example/**');
  const back = new URL(landed);
  assert.equal(back.searchParams.get('state'), 's1');
  assert.match(back.searchParams.get('code'), /^ab_oac_/);
});

test('a field is made unique and given a default from the table editor', async (t) => {
  const p = await project('Studio rules');
  t.after(p.cleanup);
  const page = await studio(t, p, 'tables');
  await page.getByText('customers', { exact: true }).first().click();
  await page.getByRole('button', { name: 'Edit table' }).click();
  const row = page.locator('.drawer .column-row').filter({ has: page.locator('input[aria-label="Field name"][value="name"]') });
  await row.locator('.field-rules summary').click();
  await row.getByLabel('Unique').check();
  await row.getByRole('button', { name: 'Save' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Changed name'));
  if (!(await page.locator('.drawer').count())) await page.getByRole('button', { name: 'Edit table' }).click(); // Saving closes it.
  const status = page.locator('.drawer .column-row').filter({ has: page.locator('input[aria-label="Field name"][value="status"]') });
  await status.locator('.field-rules summary').click();
  await status.getByLabel('Default value').fill('active');
  await status.getByRole('button', { name: 'Save' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Changed status'));

  const tables = await p.api('GET', '/collections');
  const fields = tables.find((c) => c.name === 'customers').fields;
  assert.equal(fields.find((f) => f.name === 'name').unique, true);
  assert.equal(fields.find((f) => f.name === 'status').default, 'active');
  await assert.rejects(p.api('POST', '/collections/customers/records', { id: 'dup', data: { name: 'Customer c1' } }), /409/);
  const made = await p.api('POST', '/collections/customers/records', { id: 'new', data: { name: 'Fresh' } });
  assert.equal(made.data.status, 'active');
});

test('app-user policies, file rules and claims are set in Authentication', async (t) => {
  const p = await project('Studio app policies');
  t.after(p.cleanup);
  await p.api('POST', '/buckets', { name: 'avatars' });
  await p.api('PUT', '/auth-config', { enabled: true, confirmEmail: false });
  const user = await p.api('POST', '/app-users', { email: 'member@example.test', password: 'a long enough passphrase' });
  const page = await studio(t, p, 'auth');

  await page.getByRole('button', { name: 'Row rules' }).click();
  const rule = page.locator('.auth-rule', { hasText: 'customers' });
  await rule.getByRole('button', { name: 'All rows' }).first().click();
  await rule.locator('.auth-policies summary').click();
  await rule.getByLabel('Signed-in users see rows where for customers').fill('region=eq.{claims.region}');
  await page.getByRole('button', { name: 'Save rules' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Rules saved'));

  await page.getByRole('button', { name: 'File rules' }).click();
  const files = page.locator('.auth-rule', { hasText: 'avatars' });
  await files.getByRole('button', { name: 'Own folder' }).first().click();
  await files.getByRole('button', { name: 'Own folder' }).nth(1).click();
  assert.equal(await files.getByRole('button', { name: 'Own folder' }).first().getAttribute('aria-pressed'), 'true');
  await page.getByRole('button', { name: 'Save file rules' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('File rules saved'));

  await page.getByRole('button', { name: 'Users' }).click();
  await page.locator('.auth-user', { hasText: 'member@example.test' }).getByRole('button', { name: 'Claims' }).click();
  await page.getByLabel('Claims as JSON').fill('{"region": "nz"}');
  await page.locator('.drawer').getByRole('button', { name: 'Save' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Saved claims'));

  const { config } = await p.api('GET', '/auth-config');
  assert.equal(config.rules.find((r) => r.table === 'customers').readWhere, 'region=eq.{claims.region}');
  assert.deepEqual(config.storageRules[0], { bucket: 'avatars', read: 'own', write: 'own', anonRead: false });
  const users = await p.api('GET', '/app-users');
  assert.equal(users.find((u) => u.id === user.id).claims.region, 'nz');
});

test('a large file goes up in parts through a dropped connection, and images show thumbnails and resized links', async (t) => {
  const p = await project('Studio storage');
  t.after(p.cleanup);
  await p.api('POST', '/buckets', { name: 'products' });
  // A 2 by 2 PNG product photo.
  const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAEElEQVR4nGP4zwAE/xkgFAAb8gP91pbyKwAAAABJRU5ErkJggg==', 'base64');
  const put = await fetch(`${base}${p.P('/buckets/products/files/kettle.png')}`, { method: 'PUT', headers: { Authorization: `Bearer ${p.owner}`, 'Content-Type': 'image/png' }, body: png });
  assert.equal(put.status, 201);

  const page = await studio(t, p, 'home');
  await page.evaluate(() => { location.hash = 'storage'; });
  await page.waitForFunction(() => document.querySelector('img.file-thumb')?.src.startsWith('blob:'));

  // The first part is cut off on its way: the studio asks where the server got to and carries on.
  let dropped = 0;
  await page.route('**/storage/upload/resumable/*', (route) => {
    if (route.request().method() === 'PATCH' && dropped++ === 0) return route.abort('connectionreset');
    return route.continue();
  });
  const size = 7 * 1024 * 1024;
  await page.locator('input[type=file]').setInputFiles({ name: 'catalogue.bin', mimeType: 'application/octet-stream', buffer: Buffer.alloc(size, 7) });
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Uploaded 1 file'), null, { timeout: 30000 });
  assert.ok(dropped >= 3, 'one dropped part, then two parts');
  const files = await p.api('GET', '/buckets/products/files');
  assert.equal(files.find((f) => f.path === 'catalogue.bin').size, size);
  await page.getByText('catalogue.bin').waitFor();

  // A signed link to a smaller copy of the photo.
  await page.getByRole('button', { name: 'Copy a link to kettle.png' }).click();
  await page.locator('.drawer').getByText('Resize the image').click();
  await page.getByLabel('Width (px)').fill('32');
  await page.locator('.drawer').getByRole('button', { name: 'WebP' }).click();
  const signed = page.waitForResponse((r) => r.url().endsWith('/buckets/products/sign'));
  await page.locator('.drawer').getByRole('button', { name: 'Copy link' }).click();
  const link = (await (await signed).json()).url;
  assert.match(link, /\/storage\/v1\/render\/image\/signed\/.+width=32.*format=webp/);
  const image = await fetch(link);
  assert.equal(image.status, 200);
  assert.equal(image.headers.get('content-type'), 'image/webp');
});

test('a preview branch is made, compared and merged from Settings', async (t) => {
  const p = await project('Studio branches');
  t.after(p.cleanup);
  const page = await studio(t, p, 'settings');
  await page.getByPlaceholder('e.g. feature/credit-limits').fill('feature/email');
  await page.getByRole('button', { name: 'Make branch' }).click();
  await page.getByText('Branch feature/email is ready').waitFor();
  const branchKey = await page.locator('.secret code').innerText();
  const branches = await p.api('GET', '/branches');
  const branchId = branches[0].id;
  t.after(() => call(p.owner, 'DELETE', `/v1/projects/${p.id}/branches/${branchId}`).catch(() => {}));

  // A change in the branch, made with its own key.
  await call(branchKey, 'POST', `/v1/projects/${branchId}/collections/customers/fields`, { name: 'email', type: 'string', unique: true });

  await page.locator('.branch', { hasText: 'feature/email' }).getByRole('button', { name: 'Compare' }).click();
  await page.locator('.branch-changes', { hasText: 'customers.email' }).waitFor();
  await page.getByRole('button', { name: 'Merge into this project' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.startsWith('Merged'));
  const tables = await p.api('GET', '/collections');
  assert.ok(tables.find((c) => c.name === 'customers').fields.some((f) => f.name === 'email' && f.unique));
});

test('a backup is taken and checked from Settings', async (t) => {
  const p = await project('Studio backups');
  t.after(p.cleanup);
  const page = await studio(t, p, 'settings');
  await page.getByRole('button', { name: 'Back up now' }).click();
  await page.waitForFunction(() => document.querySelector('#toast')?.textContent.includes('Backed up, read back and checked'));
  await page.locator('.backup-table', { hasText: 'checks out' }).waitFor();
  const backups = await p.api('GET', '/backups');
  assert.equal(backups.length, 1);
  assert.equal(backups[0].valid, true);
});

test('the command palette goes to screens and finds rows by value', async (t) => {
  const p = await project('Studio palette');
  t.after(p.cleanup);
  const page = await studio(t, p, 'home');
  await page.keyboard.press('Control+k');
  const input = page.getByRole('combobox', { name: 'Search and commands' });
  await input.fill('rules');
  await page.keyboard.press('Enter');
  await page.waitForFunction(() => location.hash === '#governance');

  await page.keyboard.press('/');
  await input.fill('8000');
  const row = page.getByRole('option', { name: /customers · c2/ });
  await row.waitFor();
  assert.match(await row.innerText(), /credit_limit: 8000/);
  await page.keyboard.press('ArrowDown');
  await page.keyboard.press('Enter');
  await page.waitForFunction(() => location.hash === '#tables');
  await page.locator('.drawer').waitFor();
  assert.match(await page.locator('.drawer').innerText(), /c2/);
  await page.keyboard.press('Escape');

  // Escape closes it and gives focus back.
  await page.keyboard.press('Control+k');
  await input.waitFor();
  await page.keyboard.press('Escape');
  assert.equal(await page.locator('.palette').count(), 0);
});

test('approvals fit a phone: the diff stacks and the buttons are thumb-sized', async (t) => {
  const p = await project('Studio phone approvals');
  t.after(p.cleanup);
  await p.agent('PATCH', '/collections/customers/records/c1', { data: { credit_limit: 6000 }, reason: 'Paid early' });
  await p.agent('PATCH', '/collections/customers/records/c2', { data: { credit_limit: 9000 }, reason: 'Good history' });
  const page = await studio(t, p, 'approvals', { width: 390, height: 844 });
  const card = page.locator('article.proposal').first();
  await card.waitFor();
  const approve = card.getByRole('button', { name: 'Approve' });
  const box = await approve.boundingBox();
  assert.ok(box.height >= 44, `approve is ${box.height}px tall`);
  assert.ok(box.width >= 120, `approve is ${box.width}px wide`);
  assert.equal(await card.locator('.diff thead').evaluate((el) => getComputedStyle(el).display), 'none');
  // Nothing is wider than the screen.
  assert.ok(await page.evaluate(() => document.querySelector('.main').scrollWidth <= window.innerWidth + 1));

  // Ticking a change brings the bulk bar above the thumb.
  await page.locator('.approvals-list .pick').first().check();
  const bar = await page.locator('.bulk-bar').boundingBox();
  assert.ok(bar.y > 844 / 2, `the bar sits at ${bar.y}px`);
});

test('the admin dashboard finds a project and stops its agents, without showing its rows', async (t) => {
  const p = await project('Studio admin dashboard');
  t.after(p.cleanup);
  for (const viewport of [{ width: 1440, height: 900 }, { width: 390, height: 844 }]) {
    const page = await browser.newPage({ viewport });
    const errors = [];
    page.on('pageerror', (e) => errors.push(e.message));
    page.on('console', (m) => { if (m.type() === 'error' && !/status of 401/.test(m.text())) errors.push(m.text()); });
    t.after(async () => { await page.close(); assert.deepEqual(errors, [], 'script errors in the admin dashboard'); });

    await page.goto(`${base}/admin`, { waitUntil: 'networkidle' });
    await page.fill('#admin-key', admin);
    await page.getByRole('button', { name: 'Open the dashboard' }).click();
    await page.waitForSelector('.tiles');
    for (const view of ['projects', 'orgs', 'people', 'servers', 'log', 'overview']) {
      await page.evaluate((v) => { location.hash = v; }, view);
      await page.waitForLoadState('networkidle');
      await page.waitForTimeout(150);
      assert.ok(!(await page.locator('.main').innerText()).includes('Something went wrong'), `${view} at ${viewport.width}px`);
      assert.ok(await page.evaluate(() => document.querySelector('.main').scrollWidth <= window.innerWidth + 1), `${view} is wider than the screen`);
    }
    if (viewport.width < 600) continue;

    await page.evaluate(() => { location.hash = 'projects'; });
    await page.locator('.admin-search').fill('Studio admin dashboard');
    await page.locator('tr.clickable', { hasText: 'Studio admin dashboard' }).click();
    const drawerEl = page.locator('.drawer.open');
    await drawerEl.getByRole('button', { name: 'Pause agents' }).click();
    await drawerEl.getByRole('button', { name: 'Resume agents' }).waitFor();
    // The agent is refused while paused.
    await assert.rejects(p.agent('GET', '/collections/customers/records'), /423/);
    // Names and sizes only: no customer from the table.
    assert.ok(!(await drawerEl.innerText()).includes('Customer c1'));
    await drawerEl.getByRole('button', { name: 'Resume agents' }).click();
    await drawerEl.getByRole('button', { name: 'Pause agents' }).waitFor();
    await p.agent('GET', '/collections/customers/records');
  }
});

test('GraphQL shows totals, and live changes as they happen', async (t) => {
  const p = await project('Studio GraphQL live');
  t.after(p.cleanup);
  const page = await studio(t, p, 'graphql');
  const output = page.locator('.gql-output');

  await page.getByRole('button', { name: 'Totals', exact: true }).click();
  await page.getByRole('button', { name: 'Run', exact: true }).click();
  await page.waitForFunction(() => document.querySelector('.gql-output')?.textContent.includes('"aggregate"'));
  const totals = JSON.parse(await output.innerText());
  assert.equal(totals.data.customersCollection.aggregate.count, 3);
  assert.equal(totals.data.customersCollection.aggregate.sum.credit_limit, 22000);

  await page.getByRole('button', { name: 'Live changes', exact: true }).click();
  await page.getByRole('button', { name: 'Run', exact: true }).click();
  await page.waitForFunction(() => document.querySelector('.gql-output')?.textContent.includes('Listening'));
  // The subscription starts once the socket is acknowledged: give it a moment, then change a row.
  await page.waitForTimeout(500);
  await p.api('POST', '/collections/customers/records', { id: 'c4', data: { name: 'Customer c4', region: 'nz', credit_limit: 1200, status: 'active' } });
  await page.waitForFunction(() => document.querySelector('.gql-output')?.textContent.includes('"INSERT"'), null, { timeout: 10000 });
  assert.match(await output.innerText(), /"id": "c4"/);
  await page.getByRole('button', { name: 'Stop', exact: true }).click();
  await page.getByRole('button', { name: 'Run', exact: true }).waitFor();
});

test('a table change and a file upload an agent asked for are shown in words and approved', async (t) => {
  const p = await project('Studio held changes');
  t.after(p.cleanup);
  const key = await p.api('POST', '/keys', {
    name: 'records clerk', kind: 'agent',
    grants: [{ collection: 'customers', read: true, write: true, schema: true }, { collection: 'bucket:receipts', read: true, write: true, requireApproval: true }],
  });
  await p.api('POST', '/buckets', { name: 'receipts' });
  await call(key.secret, 'POST', p.P('/schema/proposals'), { operation: 'add_field', table: 'customers', field: { name: 'account_manager', type: 'string' }, reason: 'Reminders go to the account manager.' });
  const upload = await fetch(`${base}${p.P('/buckets/receipts/files/R-17.txt')}`, {
    method: 'PUT', headers: { Authorization: `Bearer ${key.secret}`, 'Content-Type': 'text/plain', 'x-reason': 'Receipt for c1.' }, body: 'Customer c1, $120.00',
  });
  assert.equal(upload.status, 202);

  const page = await studio(t, p, 'approvals');
  const schema = page.locator('article.proposal', { hasText: 'Add account_manager to customers' });
  await schema.waitFor();
  assert.ok((await schema.innerText()).includes('Reminders go to the account manager.'));
  const file = page.locator('article.proposal', { hasText: 'Upload to receipts: R-17.txt' });
  await file.waitFor();
  assert.ok((await file.innerText()).includes('text/plain'));

  await schema.getByRole('button', { name: 'Approve' }).click();
  await page.locator('article.proposal', { hasText: 'Add account_manager to customers' }).waitFor({ state: 'detached' });
  await page.locator('article.proposal', { hasText: 'Upload to receipts: R-17.txt' }).getByRole('button', { name: 'Approve' }).click();
  await page.locator('article.proposal', { hasText: 'Upload to receipts: R-17.txt' }).waitFor({ state: 'detached' });

  const tables = await p.api('GET', '/collections');
  assert.ok(tables.find((c) => c.name === 'customers').fields.some((f) => f.name === 'account_manager'));
  const files = await p.api('GET', '/buckets/receipts/files');
  assert.equal(files[0].path, 'R-17.txt');
});

test('approvals show what moved under a pending change, and a delete that grew is confirmed first', async (t) => {
  const p = await project('Studio moved parents');
  t.after(p.cleanup);
  await p.api('POST', '/collections', { name: 'invoices', fields: [{ name: 'customer', type: 'string', references: 'customers', onDelete: 'cascade' }, { name: 'total', type: 'number' }] });
  const key = await p.api('POST', '/keys', { name: 'invoice agent', kind: 'agent', grants: [
    { collection: 'invoices', read: true, write: true, requireApproval: true }, { collection: 'customers', read: true, write: true, delete: true, requireApproval: true }] });
  const agent = (method, path, body) => call(key.secret, method, p.P(path), body);

  // The policy is written in the studio.
  const page = await studio(t, p, 'governance');
  await page.getByRole('button', { name: 'Add policy' }).click();
  await page.getByLabel('Stop a waiting change if these fields change').fill('customer.status');
  await page.locator('.policy').getByRole('button', { name: 'Table' }).click();
  await page.getByRole('option', { name: 'invoices' }).click();
  await page.locator('.policy').getByRole('button', { name: 'Change', exact: true }).click();
  await page.getByRole('option', { name: 'Any change' }).click();
  await page.getByRole('button', { name: 'Save policies' }).click();
  await page.locator('#toast', { hasText: 'Policies saved.' }).waitFor();
  assert.deepEqual((await p.api('GET', '/governance')).policies[0].stopIfChanged, ['customer.status']);

  await agent('POST', '/collections/invoices/records', { id: 'i1', data: { customer: 'c1', total: 120 }, reason: 'June hours' });
  await agent('DELETE', '/collections/customers/records/c2');
  await p.api('PATCH', '/collections/customers/records/c1', { data: { status: 'on_hold' } });
  await p.api('POST', '/collections/invoices/records', { id: 'x1', data: { customer: 'c2', total: 5 } });

  await page.evaluate(() => { location.hash = 'approvals'; });
  const invoice = page.locator('article.proposal', { hasText: 'Insert into invoices' });
  await invoice.locator('.warning', { hasText: 'has changed since this was proposed' }).waitFor();
  const text = await invoice.innerText();
  assert.match(text, /status: active → on_hold/);
  assert.match(text, /does not let it apply/);

  const del = page.locator('article.proposal', { hasText: 'Delete from customers' });
  assert.match(await del.innerText(), /1 row \(1 in invoices\)\. When it was proposed it was 0/);
  assert.ok(await del.getByRole('button', { name: 'Approve' }).isDisabled());
  await del.getByLabel('I have seen this; include them all').check();
  await del.getByRole('button', { name: 'Approve' }).click();
  await del.waitFor({ state: 'detached' });
  assert.equal((await p.api('GET', '/collections/invoices/records')).length, 0);

  // Deleting a row by hand says what depends on it before asking.
  await page.evaluate(() => { location.hash = 'tables'; });
  await page.locator('.db-table', { hasText: 'customers' }).first().click();
  await page.locator('td', { hasText: 'Customer c1' }).first().click();
  await page.locator('.drawer').getByRole('button', { name: 'Delete row' }).click();
  await page.locator('.delete-impact', { hasText: '1 pending change depends on this row' }).waitFor();
  await page.locator('.drawer').getByRole('button', { name: 'Delete for good' }).waitFor();
});
