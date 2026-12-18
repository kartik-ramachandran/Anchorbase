import { viewActivity } from './activity.js';
import { viewGovernance } from './governance.js';
import { viewAgents } from './agents.js';
import { viewAuth, viewGraphQL } from './app-users.js';
import { viewApprovals } from './approvals.js';
import { viewAudit } from './audit.js';
import { KEY_STORE, P, PROJECTS_STORE, RAIL_STORE, api, btn, copyText, drawer, empty, field, h, icon, picker, state, toast } from './core.js';
import { viewTables } from './database.js';
import { viewDocs } from './docs.js';
import { viewFunctions } from './functions.js';
import { viewHome } from './home.js';
import { viewImport } from './import.js';
import { viewKeys } from './keys.js';
import { viewLayers } from './layers.js';
import { viewOrg } from './org.js';
import { viewRealtime } from './realtime.js';
import { viewRegions } from './regions.js';
import { viewSettings } from './settings.js';
import { access, mainEl, railEl, renderShell, renderSignIn, visibleViews } from './shell.js';
import { viewSql } from './sql.js';
import { viewStart } from './start-guide.js';
import { viewStorage } from './storage.js';
import { viewStreams } from './streams.js';
import { viewWebhooks } from './webhooks.js';

// ---------------------------------------------------------------- Projects (each one is its own database)

/** Projects signed in to in this tab: [{ key, id, name, region }]. Kept for the tab only, like the key. */
export function storedProjects() {
  try { return JSON.parse(sessionStorage.getItem(PROJECTS_STORE) || '[]'); } catch { return []; }
}

export function rememberProject(key, me) {
  const list = storedProjects().filter((p) => p.id !== me.project.id);
  list.push({ key, id: me.project.id, name: me.project.name, region: me.project.region });
  sessionStorage.setItem(PROJECTS_STORE, JSON.stringify(list));
}

export function forgetProject(id) {
  sessionStorage.setItem(PROJECTS_STORE, JSON.stringify(storedProjects().filter((p) => p.id !== id)));
}

export async function openProject(key) {
  const res = await fetch('/v1/me', { headers: { Authorization: `Bearer ${key}` } });
  const me = res.ok ? await res.json() : null;
  if (!me || me.kind !== 'owner') return false;
  runCleanups();
  state.key = key;
  sessionStorage.setItem(KEY_STORE, key);
  state.me = me;
  rememberProject(key, me);
  state.tables = { collection: null, selected: null, search: '', schema: 'public' };
  state.storage = { bucket: null };
  renderShell();
  return true;
}

/** The project name in the top bar opens a list of projects, plus "New project". */
export function projectSwitcher(project) {
  const options = [
    ...storedProjects().map((p) => ({ value: p.id, label: p.name, hint: p.region })),
    { value: '__new', label: '+ New project', action: true },
    { value: '__add', label: 'Open another project with its key', action: true },
  ];
  const p = picker({
    options, value: project.id, label: 'Switch project',
    onChange: async (v) => {
      if (v === '__new') { newProjectDrawer(); return; }
      if (v === '__add') { renderSignIn(null, true); return; }
      if (v === project.id) return;
      const target = storedProjects().find((x) => x.id === v);
      if (target && !(await openProject(target.key))) {
        forgetProject(v);
        toast('That project\'s key is no longer accepted.');
        renderShell();
      }
    },
  });
  p.classList.add('project-picker');
  return p;
}

/** Creating a project takes the platform admin key, which is used once and never kept. */
export function newProjectDrawer(afterCreate) {
  drawer('New project', 'A project is its own database: tables, files, keys and audit log, kept apart from every other project.', ({ body, foot, close }) => {
    const name = h('input', { id: 'np-name', type: 'text', placeholder: 'e.g. Billing' });
    const adminKey = h('input', { id: 'np-admin', type: 'password', autocomplete: 'off', placeholder: 'Platform admin key' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const result = h('div');
    const submit = btn('Create project', {
      kind: 'primary',
      onclick: async () => {
        error.textContent = '';
        if (!name.value.trim()) { error.textContent = 'Name the project.'; name.focus(); return; }
        if (!adminKey.value.trim()) { error.textContent = 'Creating a project needs the platform admin key.'; adminKey.focus(); return; }
        submit.disabled = true;
        let res;
        try {
          res = await fetch('/v1/projects', {
            method: 'POST',
            headers: { Authorization: `Bearer ${adminKey.value.trim()}`, 'Content-Type': 'application/json' },
            body: JSON.stringify({ name: name.value.trim() }),
          });
        } catch { error.textContent = 'Could not reach the server.'; submit.disabled = false; return; }
        const data = await res.json().catch(() => ({}));
        submit.disabled = false;
        if (!res.ok) {
          error.textContent = res.status === 401 || res.status === 403 ? 'That admin key was not accepted.' : data.message || 'Could not create the project.';
          return;
        }
        adminKey.value = '';
        const secret = data.ownerKey.secret;
        submit.hidden = true;
        result.replaceChildren(h('div', { class: 'secret', role: 'status' },
          h('strong', null, `Owner key for ${data.project.name}`),
          h('div', { class: 'hint' }, 'Shown this once. Store it somewhere safe; it is the only way back into this project.'),
          h('code', null, secret),
          h('div', { class: 'row-gap' },
            btn('Copy key', { small: true, icon: 'copy', onclick: () => copyText(secret) }),
            btn('Open project', {
              small: true, kind: 'primary',
              onclick: async () => { close(); await openProject(secret); afterCreate?.(); },
            }))));
      },
    });
    body.append(
      field('Project name', name, null, 'np-name'),
      field('Admin key', adminKey, 'The deployment\'s platform admin key. Used for this request only.', 'np-admin'),
      h('div', { class: 'hint' }, `It will live in this deployment's region${state.me ? ` (${state.me.project.region})` : ''}.`),
      error, result);
    foot.append(btn('Close', { onclick: close }), submit);
  });
}

export function stopCountTimer() {
  if (state.countTimer) clearInterval(state.countTimer);
  state.countTimer = null;
}

export function go(view) {
  state.view = view;
  history.pushState(null, '', `#${view}`);
  renderRail();
  show();
  // The sheet scrolls, not the page: start the new screen at its top, with the scrolling keys going to it.
  mainEl.parentElement.scrollTop = 0;
  mainEl.focus({ preventScroll: true });
}

export function renderRail() {
  const items = [];
  let group = 0;
  // On wide screens the rail shows its labels; the button beside the logo folds it to icons (remembered).
  const collapsed = document.body.classList.contains('rail-collapsed');
  railTips();
  items.push(h('div', { class: 'rail-brand' },
    h('a', { class: 'rail-logo', href: '/app', 'data-tip': 'Project overview', 'aria-label': 'Anchorbase: project overview', onclick: (e) => { e.preventDefault(); go('home'); } },
      icon('anchor', 28), h('span', { class: 'rail-label', 'aria-hidden': 'true' }, 'Anchorbase')),
    h('button', {
      type: 'button', class: 'rail-toggle', 'aria-expanded': String(!collapsed),
      'aria-label': collapsed ? 'Expand sidebar' : 'Collapse sidebar', 'data-tip': collapsed ? 'Expand sidebar' : 'Collapse sidebar',
      onclick: (e) => {
        const keyboard = e.currentTarget.matches(':focus-visible');
        const now = document.body.classList.toggle('rail-collapsed');
        localStorage.setItem(RAIL_STORE, now ? '1' : '0');
        renderRail();
        const toggle = railEl.querySelector('.rail-toggle');
        if (keyboard) toggle.focus();
        if (toggle.matches(':hover')) railTips.show(toggle);
      },
    }, icon('sidebar-simple', 18))));
  for (const v of visibleViews()) {
    if (v.bottom && group !== v.group) items.push(h('div', { class: 'rail-spacer', 'aria-hidden': 'true' }));
    else if (v.group !== group) items.push(h('div', { class: 'rail-sep', 'aria-hidden': 'true' }));
    group = v.group;
    const badge = v.id === 'approvals' && state.pendingCount > 0 ? state.pendingCount : null;
    items.push(h('button', {
      type: 'button', class: 'rail-item',
      'aria-current': v.id === state.view ? 'page' : null,
      'aria-label': badge ? `${v.label}, ${badge} waiting` : v.label,
      'data-tip': badge ? `${v.label} · ${badge} waiting` : v.label,
      onclick: () => go(v.id),
    }, icon(v.icon, 19), h('span', { class: 'rail-label' }, v.label), badge ? h('span', { class: 'badge' }, badge) : null));
  }
  railEl.replaceChildren(...items);
}

// Name tags beside the rail's icons while it is folded to icons (and on the fold button itself).
export function railTips() {
  if (railTips.el) return;
  const tip = railTips.el = h('div', { class: 'rail-tip', 'aria-hidden': 'true' });
  document.body.append(tip);
  const wide = window.matchMedia('(min-width: 1180px)');
  let current = null;
  railTips.show = (el) => {
    const folded = wide.matches && document.body.classList.contains('rail-collapsed');
    if (!el || !el.isConnected || !(folded || el.classList.contains('rail-toggle'))) return railTips.hide();
    current = el;
    const r = el.getBoundingClientRect();
    tip.textContent = el.dataset.tip;
    tip.style.left = `${Math.round(r.right + 12)}px`;
    tip.style.top = `${Math.round(r.top + r.height / 2)}px`;
    tip.classList.add('on');
  };
  railTips.hide = () => { current = null; tip.classList.remove('on'); };
  const target = (e) => e.target.closest?.('[data-tip]');
  railEl.addEventListener('mouseover', (e) => { const el = target(e); if (el !== current) railTips.show(el); });
  railEl.addEventListener('mouseleave', railTips.hide);
  railEl.addEventListener('focusin', (e) => { if (e.target.matches(':focus-visible')) railTips.show(target(e)); });
  railEl.addEventListener('focusout', railTips.hide);
  railEl.addEventListener('click', railTips.hide, true);
  railEl.addEventListener('scroll', railTips.hide, { passive: true });
}

export async function refreshCount() {
  if (!state.me || !access().approve) return;
  try {
    const [p, hnd] = await Promise.all([api('GET', P('/proposals?status=pending')), api('GET', P('/handoffs?status=pending'))]);
    const count = (p.ok ? p.data.length : 0) + (hnd.ok ? hnd.data.length : 0);
    if (count !== state.pendingCount) { state.pendingCount = count; renderRail(); }
  } catch { /* signed out */ }
}

export function runCleanups() {
  for (const fn of state.cleanups.splice(0)) { try { fn(); } catch { /* ignore */ } }
}

export let renderToken = 0;
export async function show() {
  runCleanups();
  if (state.me && !visibleViews().some((v) => v.id === state.view)) state.view = 'home';
  const token = ++renderToken;
  mainEl.replaceChildren();
  mainEl.className = 'main';
  const views = {
    home: viewHome, tables: viewTables, approvals: viewApprovals, activity: viewActivity, governance: viewGovernance, storage: viewStorage, realtime: viewRealtime,
    agents: viewAgents, webhooks: viewWebhooks, audit: viewAudit, docs: viewDocs, keys: viewKeys,
    import: viewImport, sql: viewSql, functions: viewFunctions, streams: viewStreams, auth: viewAuth, start: viewStart, org: viewOrg, graphql: viewGraphQL, layers: viewLayers, regions: viewRegions, settings: viewSettings,
  };
  try {
    await views[state.view](mainEl, () => token === renderToken);
  } catch (e) {
    if (e.message !== 'unauthorized' && token === renderToken) {
      mainEl.replaceChildren(h('div', { class: 'page' }, empty('Something went wrong', e.message || String(e))));
    }
  }
}

export const page = (main) => { const el = h('div', { class: 'page' }); main.append(el); return el; };

/** A page with its own list on the left (tables, buckets, docs), like a studio's second sidebar. */
export function split(main, sideTitle, sideAction) {
  main.className = 'main split';
  const list = h('div', { class: 'sub-list' });
  const side = h('aside', { class: 'subnav' },
    h('div', { class: 'subnav-head' }, h('h2', null, sideTitle), sideAction || null),
    list);
  const content = h('section', { class: 'split-content' });
  main.append(side, content);
  return { side, list, content };
}

export function subItem(label, selected, onclick, meta) {
  return h('button', { type: 'button', class: 'sub-item', 'aria-current': selected ? 'true' : null, onclick },
    h('span', { class: 'sub-label' }, label), meta != null ? h('span', { class: 'sub-meta' }, meta) : null);
}
