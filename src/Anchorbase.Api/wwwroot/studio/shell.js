import { KEY_STORE, RAIL_STORE, VIEWS, api, app, btn, copyField, enc, h, icon, pill, silk, state, toast } from './core.js';
import { octaDock, orgSwitcher, renderFirstProject, renderNoOrg, sessionProjectSwitcher, verifyBanner } from './octa.js';
import { forgetProject, go, newProjectDrawer, openProject, projectSwitcher, refreshCount, renderRail, runCleanups, show, stopCountTimer, storedProjects } from './projects.js';
import { paletteButton } from './palette.js';

// ---------------------------------------------------------------- Sign in

export function renderSignIn(message, adding) {
  stopCountTimer();
  if (!adding) runCleanups();
  document.title = 'Anchorbase';
  const input = h('input', { type: 'password', id: 'key', autocomplete: 'off', placeholder: 'ab_…', 'aria-describedby': 'key-hint' });
  const error = h('div', { class: 'error-text', role: 'alert' }, message || '');
  const submit = btn('Sign in', { kind: 'primary', submit: true });

  const form = h('form', {
    onsubmit: async (e) => {
      e.preventDefault();
      const key = input.value.trim();
      if (!key) { error.textContent = 'Paste a project owner key.'; return; }
      submit.disabled = true;
      error.textContent = '';
      try {
        const res = await fetch('/v1/me', { headers: { Authorization: `Bearer ${key}` } });
        const me = res.ok ? await res.json() : null;
        if (!me) error.textContent = res.status === 421 ? 'This project is pinned to another region.' : 'That key was not recognised.';
        else if (me.kind !== 'owner') error.textContent = 'The studio needs an owner key. Agent keys work through the API, MCP and A2A.';
        else {
          await openProject(key);
          return;
        }
      } catch {
        error.textContent = 'Could not reach the server.';
      }
      submit.disabled = false;
    },
  },
  h('label', { class: 'field', for: 'key' }, 'Owner key'),
  input,
  h('div', { class: 'hint', id: 'key-hint', style: 'margin-top:6px' }, 'Kept in this browser tab only, and cleared when you close it.'),
  error,
  submit);

  const others = storedProjects();
  app.replaceChildren(h('div', { class: 'signin' }, silk(),
    h('div', { class: 'signin-card' },
      h('div', { class: 'brand-mark' }, icon('anchor', 22), h('span', null, 'Anchorbase')),
      h('h1', null, adding ? 'Open another project' : 'Sign in to your project'),
      h('p', null, 'Each project is its own database: tables, storage, realtime, agents and approvals, kept apart from every other project.'),
      form,
      h('div', { class: 'signin-foot' },
        h('button', { type: 'button', class: 'link', onclick: () => newProjectDrawer() }, 'Create a new project'),
        adding && state.me
          ? h('button', { type: 'button', class: 'link', onclick: () => renderShell() }, `Back to ${state.me.project.name}`)
          : others.length ? h('span', { class: 'hint' }, `${others.length} project${others.length === 1 ? '' : 's'} open in this tab`) : null))));
  input.focus();
}

/** Signing out goes back to the landing page. A key that stopped working (a message) shows the key form instead. */
export async function signOut(message) {
  runCleanups();
  if (state.session) {
    await fetch('/auth/logout', { method: 'POST', headers: { 'X-Anchorbase-Studio': '1' } }).catch(() => null);
    location.href = '/';
    return;
  }
  if (state.me) forgetProject(state.me.project.id);
  sessionStorage.removeItem(KEY_STORE);
  state.key = null;
  state.me = null;
  if (!message) {
    location.href = '/';
    return;
  }
  renderSignIn(message);
}

// ---------------------------------------------------------------- Shell

export let mainEl;
export let railEl;

export function renderShell() {
  const project = state.me.project;
  document.title = `${project.name} · Anchorbase`;

  railEl = h('nav', { class: 'rail', 'aria-label': 'Studio' });
  document.body.classList.toggle('rail-collapsed', localStorage.getItem(RAIL_STORE) === '1');
  mainEl = h('main', { id: 'main', class: 'main', tabindex: '-1' });

  const themeBtn = h('button', { type: 'button', class: 'icon-btn', 'data-theme-toggle': true });

  app.replaceChildren(
    railEl,
    h('div', { class: 'frame' },
      h('header', { class: 'topbar' },
        h('div', { class: 'crumbs' },
          h('a', { class: 'crumb-brand show-phone', href: '/app', 'aria-label': 'Anchorbase: project overview', onclick: (e) => { e.preventDefault(); go('home'); } }, icon('anchor', 22)),
          state.session ? orgSwitcher() : null,
          state.session ? h('span', { class: 'crumb-sep', 'aria-hidden': 'true' }, '/') : null,
          state.session ? sessionProjectSwitcher(project) : projectSwitcher(project),
          h('span', { class: 'pill region', title: 'Data for this project is stored only in this region' }, project.region)),
        h('div', { class: 'spacer' }),
        paletteButton(),
        h('span', { class: 'who hide-phone', title: state.session ? state.session.user.email : null }, state.me.name,
          state.session ? h('span', { class: `pill role-pill ${access().role}` }, access().role) : null),
        themeBtn,
        h('button', { type: 'button', class: 'icon-btn', 'aria-label': 'Sign out', title: 'Sign out', onclick: () => signOut() }, icon('sign-out', 16))),
      verifyBanner(),
      mainEl),
    octaDock());
  window.anchorbaseTheme.draw();

  const fromHash = location.hash.slice(1);
  state.view = visibleViews().some((v) => v.id === fromHash) ? fromHash : 'home';
  renderRail();
  show();
  refreshCount();
  stopCountTimer();
  state.countTimer = setInterval(refreshCount, 15000);
}

/** Proving the organisation controls its SSO domains: a TXT record per domain, then Verify. Unproved domains sign nobody in. */
export function domainProof(org, cfg, owner) {
  const verifiedAll = cfg.verification.every((v) => v.verified);
  const out = h('div', { class: 'error-text', role: 'status' });
  const check = btn('Verify domains', {
    kind: verifiedAll ? '' : 'primary', small: true, disabled: !owner,
    onclick: async () => {
      check.disabled = true;
      const r = await api('POST', `/v1/orgs/${enc(org.id)}/sso/verify`);
      check.disabled = false;
      if (!r.ok) { out.textContent = r.data?.message || 'Could not check.'; return; }
      const missing = r.data.domains.filter((d) => !d.verified);
      toast(missing.length ? `${missing.length} domain${missing.length === 1 ? '' : 's'} not verified yet.` : 'Every domain is verified.');
      show();
    },
  });
  return h('div', { class: 'card pad' },
    h('h3', null, verifiedAll ? 'Domains verified' : 'Prove you own these domains'),
    h('p', { class: 'hint' }, 'Single sign-on only works for domains your organisation has proved it controls. Add this TXT record to each domain’s DNS, then verify. Until then, nobody on that domain signs in through your provider.'),
    ...cfg.verification.map((v) => h('div', { class: 'domain-proof' },
      h('div', { class: 'row-gap' }, h('strong', null, v.domain), pill(v.verified ? 'verified' : 'not verified', v.verified ? 'ok' : 'warn')),
      v.verified ? null : copyField(`TXT record name`, v.name),
      v.verified || !v.value ? null : copyField('Value', v.value))),
    out,
    h('div', { class: 'row-gap' }, check));
}

// ---------------------------------------------------------------- Accounts: organisations and their projects

/** What the signed-in person may do in this project. Keys: an owner key can do everything. */
export function access() {
  return state.me?.project?.access || { role: 'admin', manage: true, approve: true, audit: true };
}

export function grantFor(name) {
  const a = access();
  if (a.manage) return { read: true, write: true, delete: true, requireApproval: false };
  const gs = a.grants || [];
  const dot = name.indexOf('.');
  return gs.find((g) => g.collection === name)
    || (dot > 0 ? gs.find((g) => g.collection === `${name.slice(0, dot)}.*`) : (!name.includes(':') && gs.find((g) => g.collection === 'public.*')))
    || gs.find((g) => g.collection === '*') || null;
}
export const canWrite = (name) => !!grantFor(name)?.write;
export const canDelete = (name) => !!grantFor(name)?.delete;
export const needsApproval = (name) => !access().manage && (grantFor(name)?.requireApproval ?? true);

export const visibleViews = () => VIEWS.filter((v) => (!v.session || state.session) && (!v.needs || access()[v.needs]));
export const ORG_STORE = 'anchorbase.org';
export const projectStore = (orgId) => `anchorbase.project.${orgId}`;

/** Signed in with an account: pick the organisation and project, then open the studio. */
export async function startSession(me) {
  state.key = null;
  state.session = { user: me.user, orgs: me.organizations, org: null, projects: [] };
  const query = new URLSearchParams(location.search);
  if (query.get('project')) localStorage.setItem('anchorbase.wantProject', query.get('project'));
  const wanted = localStorage.getItem(ORG_STORE);
  const org = me.organizations.find((o) => o.id === wanted) || me.organizations[0];
  if (!org) { renderNoOrg(); return; }
  await openOrg(org);
}

export async function openOrg(org, projectId) {
  const s = state.session;
  s.org = org;
  localStorage.setItem(ORG_STORE, org.id);
  const res = await fetch(`/v1/orgs/${enc(org.id)}/projects`).then((r) => r.json());
  s.projects = Array.isArray(res) ? res : [];
  const want = projectId || localStorage.getItem('anchorbase.wantProject') || localStorage.getItem(projectStore(org.id));
  localStorage.removeItem('anchorbase.wantProject');
  const project = s.projects.find((p) => p.id === want) || s.projects[0];
  if (!project) { renderFirstProject(); return; }
  await openSessionProject(project.id);
}

export async function openSessionProject(projectId) {
  const res = await fetch(`/v1/projects/${enc(projectId)}`, { headers: { 'X-Anchorbase-Studio': '1' } });
  if (res.status === 421) {
    // Another region holds it: open it there (the sign-in is shared across regions).
    const where = await res.json().catch(() => ({}));
    if (where.endpoint) { location.href = `${where.endpoint}/app?project=${enc(projectId)}`; return; }
    toast(`That project lives in ${where.region || 'another region'}.`);
    return;
  }
  if (!res.ok) { toast('Could not open that project.'); return; }
  runCleanups();
  const u = state.session.user;
  state.me = { keyId: u.id, name: u.name, kind: 'user', project: await res.json() };
  localStorage.setItem(projectStore(state.session.org.id), projectId);
  state.tables = { collection: null, selected: null, search: '', schema: 'public' };
  state.storage = { bucket: null };
  renderShell();
}
