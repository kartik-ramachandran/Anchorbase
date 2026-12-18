import { signOut } from './shell.js';

export const KEY_STORE = 'anchorbase.key';

// The rail, in groups, like a database studio: the project, its building blocks, then governance and settings.
export const VIEWS = [
  { id: 'home', label: 'Project overview', icon: 'house', group: 0 },
  { id: 'tables', label: 'Database', icon: 'database', group: 1 },
  { id: 'sql', label: 'SQL editor', icon: 'terminal-window', group: 1, needs: 'audit' },
  { id: 'approvals', label: 'Approvals', icon: 'seal-check', group: 1, needs: 'approve' },
  { id: 'activity', label: 'Agent activity', icon: 'eye', group: 1, needs: 'manage' },
  { id: 'storage', label: 'Storage', icon: 'folder', group: 1 },
  { id: 'realtime', label: 'Realtime', icon: 'broadcast', group: 1 },
  { id: 'agents', label: 'Agents (A2A)', icon: 'robot', group: 1, needs: 'manage' },
  { id: 'webhooks', label: 'Webhooks', icon: 'webhooks-logo', group: 1, needs: 'manage' },
  { id: 'functions', label: 'Edge functions', icon: 'lightning', group: 1, needs: 'manage' },
  { id: 'streams', label: 'Streams', icon: 'waves', group: 1 },
  { id: 'auth', label: 'Authentication', icon: 'user-circle-gear', group: 1, needs: 'manage' },
  { id: 'import', label: 'Import data', icon: 'tray-arrow-down', group: 1, needs: 'manage' },
  { id: 'layers', label: 'Data layers', icon: 'stack', group: 2 },
  { id: 'audit', label: 'Audit log', icon: 'scroll', group: 2, needs: 'audit' },
  { id: 'graphql', label: 'GraphQL', icon: 'graph', group: 2 },
  { id: 'docs', label: 'API docs', icon: 'book-open', group: 2 },
  { id: 'keys', label: 'Access', icon: 'key', group: 2, needs: 'manage' },
  { id: 'governance', label: 'Rules & safety', icon: 'shield-check', group: 2, needs: 'manage' },
  { id: 'regions', label: 'Regions', icon: 'globe-hemisphere-west', group: 2, needs: 'manage' },
  { id: 'settings', label: 'Settings', icon: 'gear-six', group: 2, needs: 'manage' },
  { id: 'org', label: 'Organisation', icon: 'users', group: 2, session: true },
  // Pinned to the bottom of the rail.
  { id: 'start', label: 'Get started', icon: 'rocket-launch', group: 3, bottom: true },
];
export const PROJECTS_STORE = 'anchorbase.projects';
export const RAIL_STORE = 'anchorbase.railCollapsed';

export const app = document.getElementById('app');
export const state = {
  key: sessionStorage.getItem(KEY_STORE),
  me: null,
  view: 'home',
  pendingCount: 0,
  approvals: { status: 'pending' },
  tables: { collection: null, selected: null, search: '', schema: 'public' },
  importSchema: null,
  storage: { bucket: null },
  agents: { tab: 'card' },
  docs: { topic: 'intro' },
  audit: { oldest: null },
  countTimer: null,
  cleanups: [],
  // Set when signed in with an account (cookie session) rather than a project key.
  session: null,
  orgTab: 'members',
  accessTab: 'people',
  layers: { tab: 'gold', gold: null, sql: '', report: '' },
};

// ---------------------------------------------------------------- Helpers

/** Builds an element. Text always goes in as text nodes, never as HTML. */
export function h(tag, attrs, ...children) {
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

/** A Phosphor icon by name (icons.js), or the Anchorbase logo. */
export function icon(name, size = 18) {
  if (name === 'anchor') {
    return h('img', { src: '/anchor.svg', width: size, height: size, alt: '', 'aria-hidden': 'true' });
  }
  return window.anchorbaseIcon(name, size);
}

export const P = (path) => `/v1/projects/${encodeURIComponent(state.me.project.id)}${path}`;
export const enc = encodeURIComponent;
export const encPath = (p) => p.split('/').map(enc).join('/');

export function authHeaders() {
  return state.session ? { 'X-Anchorbase-Studio': '1' } : { Authorization: `Bearer ${state.key}` };
}

export async function api(method, path, body, raw) {
  const headers = authHeaders();
  let payload;
  if (raw) { payload = raw.body; if (raw.type) headers['Content-Type'] = raw.type; }
  else if (body !== undefined) { headers['Content-Type'] = 'application/json'; payload = JSON.stringify(body); }
  const res = await fetch(path, { method, headers, body: payload });
  const text = await res.text();
  let data = null;
  if (text) { try { data = JSON.parse(text); } catch { data = { message: text }; } }
  if (res.status === 401) {
    if (state.session) location.href = `/login?next=${enc('/app' + location.hash)}`;
    else signOut('Your key is no longer accepted. Sign in again.');
    throw new Error('unauthorized');
  }
  return { status: res.status, ok: res.ok, data };
}

/** The server sends UTC without a zone marker; read it as UTC. */
export function toDate(s) {
  if (!s) return null;
  return new Date(/[zZ]$|[+-]\d\d:\d\d$/.test(s) ? s : `${s}Z`);
}

export function fmtTime(s) {
  const d = toDate(s);
  return d ? d.toLocaleString('en-NZ', { day: 'numeric', month: 'short', hour: 'numeric', minute: '2-digit' }) : '';
}

export function ago(s) {
  const d = toDate(s);
  if (!d) return '';
  const mins = Math.round((Date.now() - d.getTime()) / 60000);
  if (mins < 1) return 'just now';
  if (mins < 60) return `${mins} min ago`;
  const hours = Math.round(mins / 60);
  if (hours < 24) return `${hours} h ago`;
  return fmtTime(s);
}

export function fmtValue(v) {
  if (v === null || v === undefined || v === '') return '—';
  if (typeof v === 'object') return JSON.stringify(v);
  if (typeof v === 'number' && Math.abs(v) >= 10000) return v.toLocaleString('en-NZ');
  return String(v);
}

export function fmtBytes(n) {
  if (n == null) return '—';
  if (n < 1024) return `${n} B`;
  if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
  if (n < 1024 ** 3) return `${(n / 1024 / 1024).toFixed(1)} MB`;
  return `${(n / 1024 ** 3).toFixed(2)} GB`;
}

export const shortId = (id) => (id && id.length > 14 ? `${id.slice(0, 8)}…` : id);
export const humanise = (s) => s.replace(/_/g, ' ');
export const plural = (n, word) => `${n.toLocaleString('en-NZ')} ${word}${n === 1 ? '' : 's'}`;

export let toastTimer;
/** A short note at the bottom. With an action (such as Undo), it stays longer and the action is a button in it. */
export function toast(message, action) {
  const el = document.getElementById('toast');
  el.replaceChildren(h('span', null, message));
  el.classList.toggle('act', !!action);
  if (action) {
    el.append(h('button', {
      type: 'button', class: 'toast-act',
      onclick: async (e) => { e.currentTarget.disabled = true; el.classList.remove('show'); await action.onclick(); },
    }, action.label));
  }
  el.classList.add('show');
  clearTimeout(toastTimer);
  toastTimer = setTimeout(() => el.classList.remove('show'), action ? 9000 : 3200);
}

export function seg(options, current, onPick, label) {
  return h('div', { class: 'seg', role: 'group', 'aria-label': label },
    options.map((o) => {
      const value = typeof o === 'string' ? o : o.value;
      const text = typeof o === 'string' ? o[0].toUpperCase() + o.slice(1) : o.label;
      return h('button', {
        type: 'button', 'aria-pressed': String(value === current),
        onclick: (e) => {
          // Show the choice at once, for forms that do not redraw on every pick.
          for (const b of e.currentTarget.parentElement.children) b.setAttribute('aria-pressed', String(b === e.currentTarget));
          onPick(value);
        },
      }, text);
    }));
}

export function pageHead(title, subtitle, ...right) {
  return h('div', { class: 'page-head' },
    h('div', null, h('h1', null, title), subtitle && h('p', null, subtitle)),
    right.length ? h('div', { class: 'page-actions' }, right) : null);
}

/** Replaces what is in an element, leaving out anything null (replaceChildren alone would print "null"). */
export const put = (el, ...nodes) => el.replaceChildren(...nodes.filter(Boolean));

export const loading = () => h('div', { class: 'card empty' }, 'Loading…');

export function empty(title, text, ...extra) {
  // Octa keeps empty pages company: asleep when nothing is waiting, sorry when something broke.
  const pal = window.anchorbaseMascot ? h('div', { class: 'empty-octa' }) : null;
  if (pal) {
    window.anchorbaseMascot(pal, {
      size: 86, mood: /^Nothing waiting/.test(title) ? 'sleep' : /wrong/i.test(title) ? 'sad' : 'idle',
      wake: 'Nothing to approve. I\u2019ll keep watch.',
    });
  }
  return h('div', { class: 'card empty' }, pal, h('h3', null, title), h('div', null, text), extra);
}

export const pill = (text, kind) => h('span', { class: `pill ${kind || text}` }, text);

export function btn(label, opts = {}) {
  return h('button', {
    type: opts.submit ? 'submit' : 'button',
    class: `btn ${opts.kind || ''} ${opts.small ? 'small' : ''}`.trim(),
    onclick: opts.onclick, disabled: opts.disabled, 'aria-label': opts.aria, title: opts.title,
  }, opts.icon ? icon(opts.icon, 16) : null, label);
}

export function iconBtn(name, label, onclick) {
  return h('button', { type: 'button', class: 'icon-btn', 'aria-label': label, title: label, onclick }, icon(name, 16));
}

export async function copyText(text, what = 'Copied.') {
  try { await navigator.clipboard.writeText(text); toast(what); } catch { toast('Copy failed; select the text and copy it.'); }
}

export function codeBlock(text, label) {
  return h('div', { class: 'code' },
    label ? h('div', { class: 'code-label' }, label) : null,
    h('pre', null, h('code', null, text)),
    h('button', { type: 'button', class: 'icon-btn code-copy', 'aria-label': `Copy ${label || 'code'}`, title: 'Copy', onclick: () => copyText(text) }, icon('copy', 15)));
}

export function copyField(label, value) {
  return h('div', { class: 'copy-field' },
    h('div', { class: 'field-label' }, label),
    h('div', { class: 'copy-row' }, h('code', { title: value }, value), iconBtn('copy', `Copy ${label}`, () => copyText(value))));
}

/** An on/off switch built on a checkbox, so it keeps native keyboard and screen-reader behaviour. */
export function toggle(label, checked, onChange, hint) {
  const input = h('input', { type: 'checkbox', role: 'switch', checked, onchange: () => onChange?.(input.checked) });
  const el = h('label', { class: 'toggle' }, input, h('span', { class: 'track', 'aria-hidden': 'true' }),
    h('span', null, h('span', { class: 'toggle-label' }, label), hint ? h('span', { class: 'hint' }, hint) : null));
  el.input = input;
  return el;
}

export let pickerSeq = 0;
/** A dropdown built from a button and a listbox: no native select. Arrow keys, Enter and Escape work. */
export function picker({ options, value, onChange, label, id }) {
  let current = value;
  let active = 0;
  const seq = ++pickerSeq;
  const btnEl = h('button', { type: 'button', class: 'picker-btn', 'aria-haspopup': 'listbox', 'aria-expanded': 'false', 'aria-label': label, id });
  const list = h('ul', { class: 'picker-list', role: 'listbox', tabindex: '-1', hidden: true, 'aria-label': label });
  const wrap = h('div', { class: 'picker' }, btnEl, list);

  const labelFor = (v) => options.find((o) => o.value === v)?.label ?? 'Choose…';

  function draw() {
    btnEl.replaceChildren(h('span', { class: 'picker-value' }, labelFor(current)), icon('caret-down', 16));
    list.replaceChildren(...options.map((o, i) => h('li', {
      role: 'option', id: `pk${seq}-${i}`, 'aria-selected': String(o.value === current),
      onmousedown: (e) => e.preventDefault(),
      onclick: () => choose(o.value),
    }, h('span', null, o.label), o.hint ? h('span', { class: 'hint' }, o.hint) : null)));
  }

  function mark() {
    [...list.children].forEach((li, i) => li.classList.toggle('active', i === active));
    list.setAttribute('aria-activedescendant', `pk${seq}-${active}`);
    list.children[active]?.scrollIntoView({ block: 'nearest' });
  }

  function outside(e) { if (!wrap.contains(e.target)) close(false); }

  function open() {
    list.hidden = false;
    btnEl.setAttribute('aria-expanded', 'true');
    active = Math.max(0, options.findIndex((o) => o.value === current));
    mark();
    list.focus();
    document.addEventListener('mousedown', outside, true);
  }

  function close(focus) {
    list.hidden = true;
    btnEl.setAttribute('aria-expanded', 'false');
    document.removeEventListener('mousedown', outside, true);
    if (focus) btnEl.focus();
  }

  function choose(v) {
    // An action option (like "New project…") runs without becoming the shown value.
    if (!options.find((o) => o.value === v)?.action) {
      current = v;
      draw();
    }
    close(true);
    onChange?.(v);
  }

  btnEl.addEventListener('click', () => (list.hidden ? open() : close(true)));
  btnEl.addEventListener('keydown', (e) => {
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') { e.preventDefault(); open(); }
  });
  list.addEventListener('keydown', (e) => {
    if (e.key === 'ArrowDown') { e.preventDefault(); active = Math.min(options.length - 1, active + 1); mark(); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); active = Math.max(0, active - 1); mark(); }
    else if (e.key === 'Home') { e.preventDefault(); active = 0; mark(); }
    else if (e.key === 'End') { e.preventDefault(); active = options.length - 1; mark(); }
    else if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); choose(options[active].value); }
    else if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(true); }
    else if (e.key === 'Tab') close(false);
  });

  draw();
  wrap.getValue = () => current;
  return wrap;
}

/** A panel that slides in from the right for forms and details. Escape or the overlay closes it. */
export function drawer(title, subtitle, build, wide) {
  const previous = document.activeElement;
  const body = h('div', { class: 'drawer-body' });
  const foot = h('footer', { class: 'drawer-foot' });
  const overlay = h('div', { class: 'overlay', onclick: () => close() });
  const panel = h('aside', { class: `drawer${wide ? ' wide' : ''}`, role: 'dialog', 'aria-modal': 'true', 'aria-label': title },
    h('header', { class: 'drawer-head' },
      h('div', null, h('h2', null, title), subtitle ? h('p', { class: 'hint' }, subtitle) : null),
      iconBtn('x', 'Close', () => close())),
    body, foot);

  function onKey(e) { if (e.key === 'Escape') close(); }
  function close() {
    overlay.remove();
    panel.remove();
    document.removeEventListener('keydown', onKey);
    previous?.focus?.();
  }

  build({ body, foot, close });
  if (!foot.childNodes.length) foot.remove();
  document.body.append(overlay, panel);
  document.addEventListener('keydown', onKey);
  requestAnimationFrame(() => panel.classList.add('open'));
  setTimeout(() => (panel.querySelector('.drawer-body input, .drawer-body textarea, .drawer-body .picker-btn') || panel.querySelector('.icon-btn'))?.focus(), 40);
  return { close };
}

export function field(label, control, hint, forId) {
  return h('div', { class: 'group' },
    h('label', { class: 'field', for: forId }, label),
    control,
    hint ? h('div', { class: 'hint field-hint' }, hint) : null);
}

/** Replaces a button with "Confirm / Cancel" in place, so a destructive action takes two clicks. */
export function confirmInline(container, label, onConfirm) {
  const original = [...container.childNodes];
  const yes = btn(label, {
    kind: 'danger', small: true,
    onclick: async () => { yes.disabled = true; await onConfirm(); },
  });
  const no = btn('Cancel', { small: true, onclick: () => container.replaceChildren(...original) });
  container.replaceChildren(yes, no);
  yes.focus();
}

// ---------------------------------------------------------------- Theme

// theme.js (loaded in <head>) has already applied the saved or system theme.
/** The moving silk from silk.js, behind whatever it is put in. */
export function silk() {
  return h('div', { class: 'silk', 'aria-hidden': 'true' }, window.anchorbaseSilk(h('canvas')));
}
