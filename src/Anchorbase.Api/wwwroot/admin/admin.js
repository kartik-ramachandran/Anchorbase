// The admin dashboard: the whole platform in this region, for whoever runs it. It shows projects, organisations,
// people and servers, and has the controls to run them. It never shows a project's rows, files or audit entries:
// the server does not send them to the admin, by design.

const app = document.getElementById('app');
const state = { key: null, me: null, view: 'overview', search: {} };

const VIEWS = [
  { id: 'overview', label: 'Overview', icon: 'house' },
  { id: 'projects', label: 'Projects', icon: 'database' },
  { id: 'orgs', label: 'Organisations', icon: 'users' },
  { id: 'people', label: 'People', icon: 'user-circle-gear' },
  { id: 'servers', label: 'Database servers', icon: 'stack' },
  { id: 'log', label: 'Admin log', icon: 'scroll' },
];

// ---------------------------------------------------------------- Small helpers (the same shapes as the studio's)

function h(tag, attrs, ...children) {
  const el = document.createElement(tag);
  for (const [k, v] of Object.entries(attrs || {})) {
    if (v == null || v === false) continue;
    if (k === 'class') el.className = v;
    else if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
    else if (v === true) el.setAttribute(k, '');
    else el.setAttribute(k, v);
  }
  for (const c of children.flat(Infinity)) {
    if (c == null || c === false) continue;
    el.append(c instanceof Node ? c : document.createTextNode(String(c)));
  }
  return el;
}

const icon = (name, size = 18) => (name === 'anchor'
  ? h('img', { src: '/anchor.svg', width: size, height: size, alt: '', 'aria-hidden': 'true' })
  : window.anchorbaseIcon(name, size));
const enc = encodeURIComponent;
const put = (el, ...nodes) => el.replaceChildren(...nodes.filter(Boolean));
const pill = (text, kind) => h('span', { class: `pill ${kind || ''}` }, text);
const toDate = (s) => (s ? new Date(/Z|[+-]\d\d:\d\d$/.test(s) ? s : `${s}Z`) : null);
const fmtTime = (s) => (s ? toDate(s).toLocaleString('en-NZ', { dateStyle: 'medium', timeStyle: 'short' }) : '—');
const num = (n) => (n ?? 0).toLocaleString('en-NZ');
const plural = (n, word) => `${num(n)} ${word}${n === 1 ? '' : 's'}`;

function ago(s) {
  if (!s) return 'never';
  const secs = (Date.now() - toDate(s).getTime()) / 1000;
  if (secs < 60) return 'just now';
  if (secs < 3600) return `${Math.floor(secs / 60)} min ago`;
  if (secs < 86400) return `${Math.floor(secs / 3600)} h ago`;
  return `${Math.floor(secs / 86400)} d ago`;
}

function bytes(n) {
  if (!n) return '0 B';
  const units = ['B', 'KB', 'MB', 'GB', 'TB'];
  const i = Math.min(units.length - 1, Math.floor(Math.log(n) / Math.log(1024)));
  return `${(n / 1024 ** i).toFixed(i ? 1 : 0)} ${units[i]}`;
}

function btn(label, opts = {}) {
  return h('button', {
    type: 'button', class: `btn ${opts.kind || ''} ${opts.small ? 'small' : ''}`.trim(),
    onclick: opts.onclick, disabled: opts.disabled, title: opts.title,
  }, opts.icon ? icon(opts.icon, 16) : null, label);
}

let toastTimer;
function toast(message) {
  const el = document.getElementById('toast');
  el.replaceChildren(h('span', null, message));
  el.classList.add('show');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => el.classList.remove('show'), 3600);
}

function pageHead(title, subtitle, ...right) {
  return h('div', { class: 'page-head' },
    h('div', null, h('h1', null, title), subtitle ? h('p', null, subtitle) : null),
    right.length ? h('div', { class: 'page-actions' }, right) : null);
}

const loading = () => h('div', { class: 'card empty' }, 'Loading…');
const emptyCard = (title, text) => h('div', { class: 'card empty' }, h('h3', null, title), h('div', null, text));

function table(head, rows, onOpen) {
  return h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', { class: 'admin-table' },
    h('thead', null, h('tr', null, head.map((c) => h('th', { class: c.num ? 'num' : null }, c.label)))),
    h('tbody', null, rows.length ? rows.map((r) => h('tr', {
      class: onOpen ? 'clickable' : null, tabindex: onOpen ? '0' : null,
      onclick: onOpen ? () => onOpen(r) : null,
      onkeydown: onOpen ? (e) => { if (e.key === 'Enter') onOpen(r); } : null,
    }, head.map((c) => h('td', { class: c.num ? 'num' : null }, c.cell(r)))))
      : h('tr', null, h('td', { colspan: String(head.length), class: 'empty-row' }, 'Nothing here.'))))));
}

function drawer(title, subtitle, build) {
  const previous = document.activeElement;
  const body = h('div', { class: 'drawer-body' });
  const overlay = h('div', { class: 'overlay', onclick: () => close() });
  const panel = h('aside', { class: 'drawer wide', role: 'dialog', 'aria-modal': 'true', 'aria-label': title },
    h('header', { class: 'drawer-head' },
      h('div', null, h('h2', null, title), subtitle ? h('p', { class: 'hint' }, subtitle) : null),
      h('button', { type: 'button', class: 'icon-btn', 'aria-label': 'Close', title: 'Close', onclick: () => close() }, icon('x', 16))),
    body);
  function onKey(e) { if (e.key === 'Escape') close(); }
  function close() { overlay.remove(); panel.remove(); document.removeEventListener('keydown', onKey); previous?.focus?.(); }
  document.body.append(overlay, panel);
  document.addEventListener('keydown', onKey);
  requestAnimationFrame(() => panel.classList.add('open'));
  build(body, close);
  setTimeout(() => panel.querySelector('.icon-btn')?.focus(), 40);
  return { close };
}

/** A destructive action: the button becomes "Confirm / Cancel" in place. */
function confirmButton(label, confirmLabel, onConfirm, kind = 'danger') {
  const holder = h('span', { class: 'row-gap' });
  const start = btn(label, {
    kind, small: true,
    onclick: () => {
      const yes = btn(confirmLabel, { kind: 'danger', small: true, onclick: async () => { yes.disabled = true; await onConfirm(); } });
      put(holder, yes, btn('Cancel', { small: true, onclick: () => put(holder, start) }));
      yes.focus();
    },
  });
  holder.append(start);
  return holder;
}

const kv = (pairs) => h('dl', { class: 'kv' }, pairs.filter(Boolean).flatMap(([k, v]) => [h('dt', null, k), h('dd', null, v ?? '—')]));

// ---------------------------------------------------------------- Talking to the server

async function api(method, path, body) {
  const headers = state.key ? { Authorization: `Bearer ${state.key}` } : { 'X-Anchorbase-Studio': '1' };
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const res = await fetch(path, { method, headers, body: body === undefined ? undefined : JSON.stringify(body) });
  const text = await res.text();
  let data = null;
  if (text) { try { data = JSON.parse(text); } catch { data = { message: text }; } }
  if (res.status === 401 && state.me) { signIn('You were signed out. Sign in again.'); throw new Error('signed out'); }
  return { ok: res.ok, status: res.status, data };
}

async function must(method, path, body) {
  const r = await api(method, path, body);
  if (!r.ok) throw new Error(r.data?.message || `The server answered ${r.status}.`);
  return r.data;
}

/** Runs a change and says how it went: the message on success, the server's reason on failure. */
async function act(work, done) {
  try { const out = await work(); if (done) toast(done); return out; } catch (e) { toast(e.message); return null; }
}

// ---------------------------------------------------------------- Signing in

async function start() {
  const r = await api('GET', '/v1/admin/me').catch(() => null);
  if (r?.ok) { state.me = r.data; shell(); return; }
  signIn(r?.status === 403 ? r.data?.message : null);
}

function signIn(message) {
  state.me = null;
  document.title = 'Admin · Anchorbase';
  const key = h('input', { id: 'admin-key', type: 'password', autocomplete: 'off', placeholder: 'Platform admin key' });
  const error = h('div', { class: 'error-text', role: 'alert' }, message || '');
  const form = h('form', {
    class: 'form',
    onsubmit: async (e) => {
      e.preventDefault();
      state.key = key.value.trim();
      const r = await api('GET', '/v1/admin/me').catch(() => null);
      if (r?.ok) { state.me = r.data; key.value = ''; shell(); return; }
      state.key = null;
      error.textContent = r?.data?.message || 'That key was not accepted.';
      key.focus();
    },
  },
  h('div', { class: 'group' }, h('label', { class: 'field', for: 'admin-key' }, 'Admin key'), key,
    h('div', { class: 'hint field-hint' }, 'The deployment\u2019s platform admin key. Kept in this tab only, never saved.')),
  error,
  h('div', { class: 'row-gap' }, h('button', { type: 'submit', class: 'btn primary' }, 'Open the dashboard'),
    h('a', { class: 'btn', href: `/login?next=${enc('/admin')}` }, 'Sign in with your account')));
  put(app, h('main', { class: 'auth-page' }, h('div', { class: 'card pad admin-signin' },
    h('div', { class: 'row-gap' }, icon('anchor', 28), h('h1', null, 'Run this Anchorbase')),
    h('p', { class: 'hint' }, 'Projects, organisations, people and servers, with the controls to run them. Accounts listed in Anchorbase:PlatformAdmins can open it after signing in with two-step sign-in or SSO.'),
    form)));
  key.focus();
}

// ---------------------------------------------------------------- The shell

let mainEl;
let railEl;

function shell() {
  railEl = h('nav', { class: 'rail', 'aria-label': 'Admin' });
  mainEl = h('main', { id: 'main', class: 'main', tabindex: '-1' });
  const themeBtn = h('button', { type: 'button', class: 'icon-btn', 'data-theme-toggle': true });
  put(app,
    railEl,
    h('div', { class: 'frame' },
      h('header', { class: 'topbar' },
        h('div', { class: 'crumbs' }, h('strong', null, 'Platform admin'), h('span', { class: 'pill region', id: 'region-pill' }, '')),
        h('div', { class: 'spacer' }),
        h('span', { class: 'who hide-phone' }, state.me.name, ' ', pill(state.me.via === 'key' ? 'admin key' : 'account', 'admin')),
        h('a', { class: 'icon-btn', href: '/app', 'aria-label': 'Open the studio', title: 'Open the studio' }, icon('table', 16)),
        themeBtn,
        h('button', { type: 'button', class: 'icon-btn', 'aria-label': 'Leave', title: 'Leave', onclick: leave }, icon('sign-out', 16))),
      mainEl));
  window.anchorbaseTheme?.draw?.();
  const fromHash = location.hash.slice(1);
  state.view = VIEWS.some((v) => v.id === fromHash) ? fromHash : 'overview';
  rail();
  show();
}

async function leave() {
  if (state.key) { state.key = null; signIn('Left the dashboard. The key was not kept.'); return; }
  await fetch('/auth/logout', { method: 'POST', headers: { 'X-Anchorbase-Studio': '1' } }).catch(() => null);
  location.href = '/';
}

function rail() {
  put(railEl,
    h('div', { class: 'rail-brand' }, h('a', { class: 'rail-logo', href: '/admin', 'aria-label': 'Admin overview' }, icon('anchor', 28),
      h('span', { class: 'rail-label', 'aria-hidden': 'true' }, 'Admin'))),
    ...VIEWS.map((v) => h('button', {
      type: 'button', class: 'rail-item', 'aria-current': v.id === state.view ? 'page' : null, 'aria-label': v.label, 'data-tip': v.label,
      onclick: () => go(v.id),
    }, icon(v.icon, 19), h('span', { class: 'rail-label' }, v.label))));
}

function go(view) {
  state.view = view;
  history.replaceState(null, '', `#${view}`);
  rail();
  show();
}

window.addEventListener('hashchange', () => {
  const id = location.hash.slice(1);
  if (state.me && VIEWS.some((v) => v.id === id) && id !== state.view) go(id);
});

async function show() {
  const view = state.view;
  const page = h('div', { class: 'page' }, loading());
  put(mainEl, page);
  try {
    const content = await ({ overview, projects, orgs, people, servers, log })[view]();
    if (state.view === view) put(page, ...content);
  } catch (e) {
    if (state.view === view) put(page, emptyCard('Something went wrong', e.message));
  }
}

// ---------------------------------------------------------------- Overview

async function overview() {
  const o = await must('GET', '/v1/admin/overview');
  document.getElementById('region-pill').textContent = o.region;
  document.title = `Admin · ${o.region} · Anchorbase`;
  const tile = (label, value, sub, view) => h('button', { type: 'button', class: 'tile', onclick: view ? () => go(view) : null },
    h('div', { class: 'tile-top' }, h('div', { class: 'tile-label' }, label)),
    h('div', { class: 'tile-value' }, value),
    sub ? h('div', { class: 'tile-sub' }, sub) : null);

  const anyPaused = o.projectsWithAgentsPaused > 0;
  const confirmBox = h('input', { type: 'text', placeholder: 'pause all agents', 'aria-label': 'Type pause all agents to confirm', autocomplete: 'off' });
  const killSwitch = h('div', { class: `card pad kill-switch${anyPaused ? ' on' : ''}` },
    h('h3', null, 'Stop every agent'),
    h('p', { class: 'hint' }, anyPaused
      ? `Agents are paused in ${o.projectsWithAgentsPaused} project${o.projectsWithAgentsPaused === 1 ? '' : 's'}. Their keys are refused until resumed.`
      : 'Refuses every agent key in every project in this region at once. People and owner keys keep working. Type \u201cpause all agents\u201d to confirm.'),
    h('div', { class: 'row-gap' },
      confirmBox,
      btn('Pause all agents', {
        kind: 'danger', icon: 'pause',
        onclick: async () => {
          const r = await act(() => must('POST', '/v1/admin/agents/pause-all', { pause: true, confirm: confirmBox.value }));
          if (r) { toast(`Agents paused in ${r.changed} project${r.changed === 1 ? '' : 's'}.`); show(); }
        },
      }),
      anyPaused ? btn('Resume all agents', {
        icon: 'play',
        onclick: async () => { const r = await act(() => must('POST', '/v1/admin/agents/pause-all', { pause: false })); if (r) { toast(`Agents resumed in ${r.changed} project${r.changed === 1 ? '' : 's'}.`); show(); } },
      }) : null));

  const notes = [
    !o.backups.on ? ['warn', 'Backups are off (Anchorbase:Backups:Store is none). A lost database cannot be restored from here.'] : null,
    o.platformAdmins === 0 ? ['neutral', 'Only the admin key opens this dashboard. List people in Anchorbase:PlatformAdmins to let them in with their own accounts.'] : null,
    !o.strongSignIn ? ['warn', 'Platform admins may open this with a password alone (Anchorbase:PlatformAdminsNeedStrongSignIn is off).'] : null,
    o.suspended ? ['neutral', `${o.suspended} account${o.suspended === 1 ? ' is' : 's are'} suspended.`] : null,
  ].filter(Boolean);

  return [
    pageHead('Platform overview', `Region ${o.region} · ${o.database === 'postgresql' ? 'PostgreSQL' : 'SQLite'} · version ${o.version} · running since ${fmtTime(o.startedAt)}`),
    ...notes.map(([kind, text]) => h('div', { class: `banner ${kind}` }, h('span', null, text))),
    h('div', { class: 'tiles' },
      tile('Projects', num(o.projects), `${plural(o.rows, 'row')} · ${bytes(o.storageBytes)} of files`, 'projects'),
      tile('Organisations', num(o.organizations), 'teams that own projects', 'orgs'),
      tile('People', num(o.people), `${num(o.signedIn)} signed in now`, 'people'),
      tile('Agent keys', num(o.agentKeys), o.pausedKeys ? `${num(o.pausedKeys)} paused` : 'none paused', 'projects'),
      tile('Waiting for approval', num(o.pendingProposals), 'changes agents proposed, across projects', 'projects'),
      tile('Database servers', num(o.servers), 'besides this region\u2019s own', 'servers'),
      tile('Backups', o.backups.on ? (o.backups.everyHours ? `${o.backups.everyHours} h` : 'on') : 'off', o.backups.on ? (o.backups.everyHours ? `apart, each kept ${o.backups.keepDays} days` : 'taken by hand') : 'nothing to restore from'),
      tile('Regions', String(o.regions.length), o.regions.join(', '))),
    killSwitch,
    h('p', { class: 'hint' }, 'The admin sees sizes, names and settings, never a project\u2019s rows, files or audit entries.'),
  ];
}

// ---------------------------------------------------------------- Projects

function searchBox(view, placeholder) {
  const input = h('input', { type: 'text', role: 'searchbox', class: 'admin-search', placeholder, value: state.search[view] || '', 'aria-label': placeholder });
  let timer;
  input.addEventListener('input', () => { clearTimeout(timer); timer = setTimeout(() => { state.search[view] = input.value; show(); }, 300); });
  setTimeout(() => { if (state.search[view]) { input.focus(); input.setSelectionRange(input.value.length, input.value.length); } }, 0);
  return input;
}

async function projects() {
  const q = state.search.projects || '';
  const list = await must('GET', `/v1/admin/projects${q ? `?q=${enc(q)}` : ''}`);
  const state_ = (p) => [
    p.movedAt ? pill('moved', 'neutral') : null,
    p.agentsPausedAt ? pill('agents paused', 'rejected') : null,
    p.pausedKeys ? pill(`${p.pausedKeys} key${p.pausedKeys === 1 ? '' : 's'} paused`, 'pending') : null,
    p.pendingProposals ? pill(`${p.pendingProposals} waiting`, 'pending') : null,
    p.branchOf ? pill(`branch ${p.branchName || ''}`.trim(), 'custom') : null,
  ];
  return [
    pageHead('Projects', `${list.length} project${list.length === 1 ? '' : 's'} with data in this region.`, searchBox('projects', 'Search by name, id or organisation'), btn('Restore a deleted project', { icon: 'clock-counter-clockwise', onclick: restoreDialog })),
    table([
      { label: 'Project', cell: (p) => h('div', null, h('strong', null, p.name), h('div', { class: 'hint mono' }, p.id)) },
      { label: 'Organisation', cell: (p) => p.organizationName || h('span', { class: 'hint' }, 'admin key') },
      { label: 'Placement', cell: (p) => `${p.placement}${p.server ? ` · ${p.server}` : ''}${p.placementStatus !== 'ready' ? ` (${p.placementStatus})` : ''}` },
      { label: 'Rows', num: true, cell: (p) => num(p.rows) },
      { label: 'Files', num: true, cell: (p) => bytes(p.storageBytes) },
      { label: 'Agents', num: true, cell: (p) => num(p.agentKeys) },
      { label: 'Last change', cell: (p) => ago(p.lastActivityAt) },
      { label: 'State', cell: (p) => h('div', { class: 'row-gap' }, state_(p)) },
    ], list, (p) => projectDrawer(p.id)),
  ];
}

function projectDrawer(id) {
  drawer('Project', id, async (body, close) => {
    put(body, loading());
    const refresh = async () => {
      const d = await must('GET', `/v1/admin/projects/${enc(id)}`);
      const p = d.project;
      const agentsBtn = p.agentsPausedAt
        ? btn('Resume agents', { icon: 'play', onclick: async () => { if (await act(() => must('POST', `/v1/admin/projects/${enc(id)}/agents/resume`), 'Agents resumed.')) refresh(); } })
        : btn('Pause agents', { kind: 'danger', icon: 'pause', onclick: async () => { if (await act(() => must('POST', `/v1/admin/projects/${enc(id)}/agents/pause`), 'Every agent in this project is paused.')) refresh(); } });
      const verifyOut = h('div', { class: 'hint admin-status', role: 'status' });
      const verify = btn('Check the audit chain', {
        icon: 'shield-check',
        onclick: async () => {
          verify.disabled = true;
          const r = await act(() => must('POST', `/v1/admin/projects/${enc(id)}/verify`));
          verify.disabled = false;
          if (r) verifyOut.textContent = r.valid ? `Intact: ${num(r.entries)} entries check out.` : `Broken${r.brokenAtSeq ? ` at entry ${r.brokenAtSeq}` : ''}: ${r.problem}`;
        },
      });
      const confirmName = h('input', { type: 'text', placeholder: p.name, 'aria-label': `Type ${p.name} to delete`, autocomplete: 'off' });
      put(body,
        h('h3', null, p.name),
        h('div', { class: 'row-gap' }, agentsBtn, verify, d.backupsOn ? btn('Back up now', { icon: 'download-simple', onclick: async () => { if (await act(() => must('POST', `/v1/admin/projects/${enc(id)}/backups`), 'Backed up and checked.')) refresh(); } }) : null),
        verifyOut,
        kv([
          ['Organisation', p.organizationName || 'none (made with the admin key)'],
          ['Region', p.region],
          ['Placement', `${p.placement}${p.server ? ` on ${p.server}` : ''} · ${p.placementStatus}`],
          ['Created', fmtTime(p.createdAt)],
          ['Last change', `${fmtTime(p.lastActivityAt)} (${ago(p.lastActivityAt)})`],
          ['Tables', num(p.tables)],
          ['Rows', num(p.rows)],
          ['Files', bytes(p.storageBytes)],
          ['Audit entries', num(p.auditEntries)],
          ['Audit chain last checked', p.lastVerifiedAt ? fmtTime(p.lastVerifiedAt) : 'not yet'],
          ['People with access', num(d.people)],
          p.agentsPausedAt ? ['Agents paused', `${fmtTime(p.agentsPausedAt)} by ${p.agentsPausedBy}`] : null,
          p.branchOf ? ['Branch of', `${p.branchOf} (${p.branchName})`] : null,
        ]),
        h('h3', null, 'Keys'),
        table([
          { label: 'Name', cell: (k) => h('div', null, h('strong', null, k.name), h('div', { class: 'hint mono' }, `${k.prefix}…`)) },
          { label: 'Kind', cell: (k) => pill(k.kind, k.kind === 'owner' ? 'owner' : 'agent') },
          { label: 'Last used', cell: (k) => ago(k.lastUsedAt) },
          { label: 'Expires', cell: (k) => (k.expiresAt ? fmtTime(k.expiresAt) : 'never') },
          {
            label: '', cell: (k) => (k.pausedAt
              ? h('div', null, pill('paused', 'pending'), ' ', btn('Resume', { small: true, onclick: async (e) => { e.stopPropagation(); if (await act(() => must('POST', `/v1/admin/projects/${enc(id)}/keys/${enc(k.id)}/resume`), 'Key resumed.')) refresh(); } }), k.pausedReason ? h('div', { class: 'hint' }, k.pausedReason) : null)
              : btn('Pause', { small: true, onclick: async (e) => { e.stopPropagation(); if (await act(() => must('POST', `/v1/admin/projects/${enc(id)}/keys/${enc(k.id)}/pause`, { reason: 'Paused by the platform admin.' }), 'Key paused.')) refresh(); } })),
          },
        ], d.keys),
        h('h3', null, 'Backups'),
        d.backupsOn ? table([
          { label: 'Taken', cell: (b) => fmtTime(b.createdAt) },
          { label: 'By', cell: (b) => b.createdBy },
          { label: 'Entries', num: true, cell: (b) => num(b.seq) },
          { label: 'Size', num: true, cell: (b) => bytes(b.bytes) },
          { label: 'Checked', cell: (b) => (b.valid == null ? 'not yet' : b.valid ? pill('valid', 'ok') : pill(b.problem || 'broken', 'rejected')) },
        ], d.backups) : h('p', { class: 'hint' }, 'Backups are off on this server.'),
        h('h3', null, 'Delete this project'),
        h('p', { class: 'hint' }, `Removes its rows, files, keys and audit log in this region. It can only come back from a backup. Type ${p.name} to confirm.`),
        h('div', { class: 'row-gap' }, confirmName, confirmButton('Delete project', 'Delete for good', async () => {
          if (await act(() => must('DELETE', `/v1/admin/projects/${enc(id)}?confirm=${enc(confirmName.value)}`), `${p.name} deleted.`)) { close(); show(); }
        })));
    };
    try { await refresh(); } catch (e) { put(body, emptyCard('Could not load the project', e.message)); }
  });
}

function restoreDialog() {
  drawer('Restore a deleted project', 'From its backups, under its own id.', (body, close) => {
    const id = h('input', { type: 'text', placeholder: 'prj_…', 'aria-label': 'Project id', autocomplete: 'off' });
    const list = h('div');
    put(body,
      h('p', { class: 'hint' }, 'Backups outlive the project they came from until they age out. Give the deleted project\u2019s id to see them.'),
      h('div', { class: 'row-gap' }, id, btn('Find backups', {
        onclick: async () => {
          const backups = await act(() => must('GET', `/v1/admin/backups/${enc(id.value.trim())}`));
          if (!backups) return;
          put(list, table([
            { label: 'Taken', cell: (b) => fmtTime(b.createdAt) },
            { label: 'Entries', num: true, cell: (b) => num(b.seq) },
            { label: 'Size', num: true, cell: (b) => bytes(b.bytes) },
            {
              label: '', cell: (b) => confirmButton('Restore', 'Restore this backup', async () => {
                const r = await act(() => must('POST', '/v1/admin/restore', { projectId: id.value.trim(), key: b.key }));
                if (r) { toast(`Restored with ${num(r.entries)} audit entries.`); close(); show(); }
              }, ''),
            },
          ], backups));
        },
      })),
      list);
  });
}

// ---------------------------------------------------------------- Organisations

async function orgs() {
  const q = state.search.orgs || '';
  const list = await must('GET', `/v1/admin/orgs${q ? `?q=${enc(q)}` : ''}`);
  return [
    pageHead('Organisations', `${list.length} organisation${list.length === 1 ? '' : 's'}.`, searchBox('orgs', 'Search by name')),
    table([
      { label: 'Organisation', cell: (o) => h('div', null, h('strong', null, o.name), h('div', { class: 'hint' }, o.slug)) },
      { label: 'People', num: true, cell: (o) => num(o.members) },
      { label: 'Projects', num: true, cell: (o) => `${num(o.projects)}${o.maxProjects != null ? ` of ${num(o.maxProjects)}` : ''}` },
      { label: 'Sign-in', cell: (o) => (o.ssoEnabled ? pill(o.ssoEnforced ? 'SSO only' : 'SSO', 'ok') : 'password') },
      { label: 'Regions', cell: (o) => (o.allowedRegions ? o.allowedRegions.join(', ') : 'any') },
      { label: 'Created', cell: (o) => fmtTime(o.createdAt) },
    ], list, (o) => orgDrawer(o.id)),
  ];
}

function orgDrawer(id) {
  drawer('Organisation', id, async (body) => {
    put(body, loading());
    const d = await act(() => must('GET', `/v1/admin/orgs/${enc(id)}`));
    if (!d) { put(body, emptyCard('Could not load it', '')); return; }
    const o = d.organization;
    const numberInput = (value, label) => h('input', { type: 'number', min: '0', value: value ?? '', placeholder: 'no limit', 'aria-label': label });
    const regions = h('input', { type: 'text', value: (o.allowedRegions || []).join(', '), placeholder: 'any region', 'aria-label': 'Allowed regions' });
    const maxProjects = numberInput(o.maxProjects, 'Most projects');
    const maxRows = numberInput(o.maxRowsPerProject, 'Most rows per project');
    const maxGb = numberInput(o.maxStorageBytesPerProject == null ? null : +(o.maxStorageBytesPerProject / 1024 ** 3).toFixed(3), 'Most file gigabytes per project');
    const val = (el) => (el.value === '' ? null : Number(el.value));
    put(body,
      h('h3', null, o.name),
      kv([
        ['Slug', o.slug],
        ['Created', fmtTime(o.createdAt)],
        ['Single sign-on', o.ssoEnabled ? `on${o.ssoEnforced ? ', required' : ''} for ${o.verifiedDomains.join(', ') || 'no proved domain yet'}` : 'off'],
      ]),
      h('h3', null, 'Limits'),
      h('div', { class: 'form admin-limits' },
        h('div', { class: 'group' }, h('label', { class: 'field' }, 'Regions its projects may live in'), regions, h('div', { class: 'hint field-hint' }, 'Comma separated. Empty: any region.')),
        h('div', { class: 'group' }, h('label', { class: 'field' }, 'Most projects'), maxProjects),
        h('div', { class: 'group' }, h('label', { class: 'field' }, 'Most rows in each project'), maxRows),
        h('div', { class: 'group' }, h('label', { class: 'field' }, 'Most file storage in each project (GB)'), maxGb),
        h('div', { class: 'row-gap' }, btn('Save limits', {
          kind: 'primary',
          onclick: async () => {
            await act(() => must('PUT', `/v1/admin/orgs/${enc(id)}/limits`, {
              allowedRegions: regions.value.split(',').map((s) => s.trim()).filter(Boolean),
              maxProjects: val(maxProjects), maxRowsPerProject: val(maxRows),
              maxStorageBytesPerProject: val(maxGb) == null ? null : Math.round(val(maxGb) * 1024 ** 3),
            }), 'Limits saved.');
          },
        }))),
      h('h3', null, `People (${d.people.length})`),
      table([
        { label: 'Person', cell: (u) => h('div', null, h('strong', null, u.name || u.email), h('div', { class: 'hint' }, u.email)) },
        { label: 'Role', cell: (u) => pill(u.role, u.role === 'owner' ? 'owner' : u.role === 'admin' ? 'admin' : 'viewer') },
        { label: 'Last sign-in', cell: (u) => ago(u.lastLoginAt) },
        { label: '', cell: (u) => (u.suspendedAt ? pill('suspended', 'rejected') : null) },
      ], d.people, (u) => personDrawer(u.id)),
      h('h3', null, `Projects (${d.projects.length})`),
      table([
        { label: 'Project', cell: (p) => h('div', null, h('strong', null, p.name), h('div', { class: 'hint mono' }, p.id)) },
        { label: 'Region', cell: (p) => p.region },
        { label: 'Created', cell: (p) => fmtTime(p.createdAt) },
      ], d.projects, (p) => projectDrawer(p.id)),
      h('h3', null, 'Recent activity'),
      table([
        { label: 'When', cell: (e) => fmtTime(e.at) },
        { label: 'Who', cell: (e) => e.actorName },
        { label: 'What', cell: (e) => e.action.replace(/[._]/g, ' ') },
        { label: 'On', cell: (e) => e.target || '' },
      ], d.log));
  });
}

// ---------------------------------------------------------------- People

async function people() {
  const q = state.search.people || '';
  const list = await must('GET', `/v1/admin/users${q ? `?q=${enc(q)}` : ''}`);
  return [
    pageHead('People', `${list.length}${list.length === 500 ? '+' : ''} account${list.length === 1 ? '' : 's'}, most recently active first.`, searchBox('people', 'Search by email or name')),
    table([
      { label: 'Person', cell: (u) => h('div', null, h('strong', null, u.name || u.email), h('div', { class: 'hint' }, u.email)) },
      { label: 'Organisations', cell: (u) => u.organizations.map((m) => `${m.name} (${m.role})`).join(', ') || h('span', { class: 'hint' }, 'none') },
      { label: 'Sign-in', cell: (u) => [u.mfaEnabled ? pill('two-step', 'ok') : null, u.hasPassword ? null : pill('SSO only', 'neutral')] },
      { label: 'Last sign-in', cell: (u) => ago(u.lastLoginAt) },
      { label: 'Sessions', num: true, cell: (u) => num(u.sessions) },
      { label: 'State', cell: (u) => [u.suspendedAt ? pill('suspended', 'rejected') : null, u.lockedUntil ? pill('locked', 'pending') : null, u.platformAdmin ? pill('platform admin', 'admin') : null] },
    ], list, (u) => personDrawer(u.id)),
  ];
}

function personDrawer(id) {
  drawer('Person', null, async (body) => {
    put(body, loading());
    const refresh = async () => {
      const d = await must('GET', `/v1/admin/users/${enc(id)}`);
      const u = d.user;
      const reason = h('input', { type: 'text', placeholder: 'Why (shown in the admin log)', 'aria-label': 'Reason', autocomplete: 'off' });
      put(body,
        h('h3', null, u.name || u.email),
        u.suspendedAt ? h('div', { class: 'banner bad' }, h('span', null, `Suspended ${fmtTime(u.suspendedAt)}${u.suspendedReason ? `: ${u.suspendedReason}` : ''}. They cannot sign in.`)) : null,
        kv([
          ['Email', `${u.email}${u.emailVerified ? '' : ' (not verified)'}`],
          ['Joined', fmtTime(u.createdAt)],
          ['Last sign-in', `${fmtTime(u.lastLoginAt)} (${ago(u.lastLoginAt)})`],
          ['Two-step sign-in', u.mfaEnabled ? 'on' : 'off'],
          ['Password', u.hasPassword ? 'set' : 'none (SSO only)'],
          ['Organisations', u.organizations.map((m) => `${m.name} (${m.role})`).join(', ') || 'none'],
          u.lockedUntil ? ['Locked until', fmtTime(u.lockedUntil)] : null,
          u.platformAdmin ? ['Platform admin', 'yes (Anchorbase:PlatformAdmins)'] : null,
        ]),
        h('div', { class: 'row-gap' },
          u.suspendedAt
            ? btn('Lift the suspension', { icon: 'play', onclick: async () => { if (await act(() => must('POST', `/v1/admin/users/${enc(id)}/unsuspend`), 'They can sign in again.')) refresh(); } })
            : [reason, confirmButton('Suspend', 'Suspend and sign out', async () => { if (await act(() => must('POST', `/v1/admin/users/${enc(id)}/suspend`, { reason: reason.value }), 'Suspended and signed out everywhere.')) refresh(); })],
          btn('Sign out everywhere', { icon: 'sign-out', disabled: !d.sessions.length, onclick: async () => { const r = await act(() => must('POST', `/v1/admin/users/${enc(id)}/sign-out`)); if (r) { toast(`${r.ended} session${r.ended === 1 ? '' : 's'} ended.`); refresh(); } } }),
          u.lockedUntil ? btn('Unlock', { onclick: async () => { if (await act(() => must('POST', `/v1/admin/users/${enc(id)}/unlock`), 'Unlocked.')) refresh(); } }) : null),
        h('h3', null, `Signed in (${d.sessions.length})`),
        table([
          { label: 'Since', cell: (s) => fmtTime(s.createdAt) },
          { label: 'How', cell: (s) => ({ password: 'password', 'password+totp': 'password and code', sso: 'SSO' })[s.method] || s.method },
          { label: 'Browser', cell: (s) => h('span', { class: 'hint' }, (s.userAgent || '').slice(0, 80)) },
        ], d.sessions),
        h('h3', null, 'What they did lately'),
        table([
          { label: 'When', cell: (e) => fmtTime(e.at) },
          { label: 'What', cell: (e) => e.action.replace(/[._]/g, ' ') },
          { label: 'On', cell: (e) => e.target || '' },
          { label: 'From', cell: (e) => h('span', { class: 'hint mono' }, e.ip || '') },
        ], d.log));
    };
    try { await refresh(); } catch (e) { put(body, emptyCard('Could not load them', e.message)); }
  });
}

// ---------------------------------------------------------------- Database servers

async function servers() {
  const list = await must('GET', '/v1/admin/servers');
  const name = h('input', { type: 'text', placeholder: 'billing-pg-1', 'aria-label': 'Name' });
  const host = h('input', { type: 'text', placeholder: 'db.internal', 'aria-label': 'Host' });
  const port = h('input', { type: 'number', value: '5432', 'aria-label': 'Port' });
  const user = h('input', { type: 'text', placeholder: 'postgres', 'aria-label': 'Admin login', autocomplete: 'off' });
  const pass = h('input', { type: 'password', 'aria-label': 'Admin password', autocomplete: 'new-password' });
  const ssl = h('select', { 'aria-label': 'TLS' }, ['require', 'verify-full', 'verify-ca', 'prefer', 'disable'].map((v) => h('option', { value: v }, v)));
  const error = h('div', { class: 'error-text', role: 'alert' });
  const g = (label, el) => h('div', { class: 'group' }, h('label', { class: 'field' }, label), el);
  return [
    pageHead('Database servers', 'PostgreSQL servers that projects can be given a database on, besides this region\u2019s own. Passwords are kept encrypted and never shown.'),
    table([
      { label: 'Name', cell: (s) => h('strong', null, s.name) },
      { label: 'Host', cell: (s) => h('span', { class: 'mono' }, `${s.host}:${s.port}`) },
      { label: 'Login', cell: (s) => s.adminUsername },
      { label: 'TLS', cell: (s) => s.sslMode },
      { label: 'Only for', cell: (s) => s.organizationId || 'anyone' },
      { label: 'Projects', num: true, cell: (s) => num(s.projects) },
      { label: '', cell: (s) => (s.projects ? null : confirmButton('Remove', 'Remove server', async () => { if (await act(() => must('DELETE', `/v1/admin/servers/${enc(s.name)}`), 'Server removed.')) show(); })) },
    ], list),
    h('div', { class: 'card pad' },
      h('h3', null, 'Add a server'),
      h('p', { class: 'hint' }, 'The login must be allowed to create databases. It is tried before the server is kept.'),
      h('div', { class: 'form admin-server-form' }, g('Name', name), g('Host', host), g('Port', port), g('Admin login', user), g('Password', pass), g('TLS', ssl)),
      error,
      btn('Test and add', {
        kind: 'primary', icon: 'plus',
        onclick: async (e) => {
          e.currentTarget.disabled = true;
          const r = await api('POST', '/v1/admin/servers', { name: name.value.trim(), host: host.value.trim(), port: Number(port.value), adminUsername: user.value.trim(), adminPassword: pass.value, sslMode: ssl.value });
          e.currentTarget.disabled = false;
          if (!r.ok) { error.textContent = r.data?.message || 'Could not add it.'; return; }
          pass.value = '';
          toast(`Added ${r.data.name} (PostgreSQL ${r.data.version}).`);
          show();
        },
      })),
  ];
}

// ---------------------------------------------------------------- The admin's own log

async function log() {
  const entries = await must('GET', '/v1/admin/log?limit=200');
  return [
    pageHead('Admin log', 'Everything done from this dashboard or with the admin key: who, what, to what, and from where.'),
    table([
      { label: 'When', cell: (e) => fmtTime(e.at) },
      { label: 'Who', cell: (e) => e.actorName },
      { label: 'What', cell: (e) => e.action.replace(/[._]/g, ' ') },
      { label: 'On', cell: (e) => h('span', { class: 'mono' }, e.target || '') },
      { label: 'Detail', cell: (e) => h('span', { class: 'hint' }, e.detail || '') },
      { label: 'From', cell: (e) => h('span', { class: 'hint mono' }, e.ip || '') },
    ], entries),
  ];
}

start();
