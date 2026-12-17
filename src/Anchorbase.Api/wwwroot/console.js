(() => {
  'use strict';

  const KEY_STORE = 'anchorbase.key';

  // The rail, in groups, like a database studio: the project, its building blocks, then governance and settings.
  const VIEWS = [
    { id: 'home', label: 'Project overview', icon: 'house', group: 0 },
    { id: 'tables', label: 'Database', icon: 'database', group: 1 },
    { id: 'sql', label: 'SQL editor', icon: 'terminal-window', group: 1, needs: 'audit' },
    { id: 'approvals', label: 'Approvals', icon: 'seal-check', group: 1, needs: 'approve' },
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
    { id: 'regions', label: 'Regions', icon: 'globe-hemisphere-west', group: 2, needs: 'manage' },
    { id: 'settings', label: 'Settings', icon: 'gear-six', group: 2, needs: 'manage' },
    { id: 'org', label: 'Organisation', icon: 'users', group: 2, session: true },
    // Pinned to the bottom of the rail.
    { id: 'start', label: 'Get started', icon: 'rocket-launch', group: 3, bottom: true },
  ];
  const PROJECTS_STORE = 'anchorbase.projects';
  const RAIL_STORE = 'anchorbase.railCollapsed';

  const app = document.getElementById('app');
  const state = {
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

  /** A Phosphor icon by name (icons.js), or the Anchorbase logo. */
  function icon(name, size = 18) {
    if (name === 'anchor') {
      return h('img', { src: '/anchor.svg', width: size, height: size, alt: '', 'aria-hidden': 'true' });
    }
    return window.anchorbaseIcon(name, size);
  }

  const P = (path) => `/v1/projects/${encodeURIComponent(state.me.project.id)}${path}`;
  const enc = encodeURIComponent;
  const encPath = (p) => p.split('/').map(enc).join('/');

  function authHeaders() {
    return state.session ? { 'X-Anchorbase-Studio': '1' } : { Authorization: `Bearer ${state.key}` };
  }

  async function api(method, path, body, raw) {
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
  function toDate(s) {
    if (!s) return null;
    return new Date(/[zZ]$|[+-]\d\d:\d\d$/.test(s) ? s : `${s}Z`);
  }

  function fmtTime(s) {
    const d = toDate(s);
    return d ? d.toLocaleString('en-NZ', { day: 'numeric', month: 'short', hour: 'numeric', minute: '2-digit' }) : '';
  }

  function ago(s) {
    const d = toDate(s);
    if (!d) return '';
    const mins = Math.round((Date.now() - d.getTime()) / 60000);
    if (mins < 1) return 'just now';
    if (mins < 60) return `${mins} min ago`;
    const hours = Math.round(mins / 60);
    if (hours < 24) return `${hours} h ago`;
    return fmtTime(s);
  }

  function fmtValue(v) {
    if (v === null || v === undefined || v === '') return '—';
    if (typeof v === 'object') return JSON.stringify(v);
    if (typeof v === 'number' && Math.abs(v) >= 10000) return v.toLocaleString('en-NZ');
    return String(v);
  }

  function fmtBytes(n) {
    if (n == null) return '—';
    if (n < 1024) return `${n} B`;
    if (n < 1024 * 1024) return `${(n / 1024).toFixed(1)} KB`;
    if (n < 1024 ** 3) return `${(n / 1024 / 1024).toFixed(1)} MB`;
    return `${(n / 1024 ** 3).toFixed(2)} GB`;
  }

  const shortId = (id) => (id && id.length > 14 ? `${id.slice(0, 8)}…` : id);
  const humanise = (s) => s.replace(/_/g, ' ');
  const plural = (n, word) => `${n.toLocaleString('en-NZ')} ${word}${n === 1 ? '' : 's'}`;

  let toastTimer;
  /** A short note at the bottom. With an action (such as Undo), it stays longer and the action is a button in it. */
  function toast(message, action) {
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

  function seg(options, current, onPick, label) {
    return h('div', { class: 'seg', role: 'group', 'aria-label': label },
      options.map((o) => {
        const value = typeof o === 'string' ? o : o.value;
        const text = typeof o === 'string' ? o[0].toUpperCase() + o.slice(1) : o.label;
        return h('button', { type: 'button', 'aria-pressed': String(value === current), onclick: () => onPick(value) }, text);
      }));
  }

  function pageHead(title, subtitle, ...right) {
    return h('div', { class: 'page-head' },
      h('div', null, h('h1', null, title), subtitle && h('p', null, subtitle)),
      right.length ? h('div', { class: 'page-actions' }, right) : null);
  }

  /** Replaces what is in an element, leaving out anything null (replaceChildren alone would print "null"). */
  const put = (el, ...nodes) => el.replaceChildren(...nodes.filter(Boolean));

  const loading = () => h('div', { class: 'card empty' }, 'Loading…');

  function empty(title, text, ...extra) {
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

  const pill = (text, kind) => h('span', { class: `pill ${kind || text}` }, text);

  function btn(label, opts = {}) {
    return h('button', {
      type: opts.submit ? 'submit' : 'button',
      class: `btn ${opts.kind || ''} ${opts.small ? 'small' : ''}`.trim(),
      onclick: opts.onclick, disabled: opts.disabled, 'aria-label': opts.aria, title: opts.title,
    }, opts.icon ? icon(opts.icon, 16) : null, label);
  }

  function iconBtn(name, label, onclick) {
    return h('button', { type: 'button', class: 'icon-btn', 'aria-label': label, title: label, onclick }, icon(name, 16));
  }

  async function copyText(text, what = 'Copied.') {
    try { await navigator.clipboard.writeText(text); toast(what); } catch { toast('Copy failed; select the text and copy it.'); }
  }

  function codeBlock(text, label) {
    return h('div', { class: 'code' },
      label ? h('div', { class: 'code-label' }, label) : null,
      h('pre', null, h('code', null, text)),
      h('button', { type: 'button', class: 'icon-btn code-copy', 'aria-label': `Copy ${label || 'code'}`, title: 'Copy', onclick: () => copyText(text) }, icon('copy', 15)));
  }

  function copyField(label, value) {
    return h('div', { class: 'copy-field' },
      h('div', { class: 'field-label' }, label),
      h('div', { class: 'copy-row' }, h('code', { title: value }, value), iconBtn('copy', `Copy ${label}`, () => copyText(value))));
  }

  /** An on/off switch built on a checkbox, so it keeps native keyboard and screen-reader behaviour. */
  function toggle(label, checked, onChange, hint) {
    const input = h('input', { type: 'checkbox', role: 'switch', checked, onchange: () => onChange?.(input.checked) });
    const el = h('label', { class: 'toggle' }, input, h('span', { class: 'track', 'aria-hidden': 'true' }),
      h('span', null, h('span', { class: 'toggle-label' }, label), hint ? h('span', { class: 'hint' }, hint) : null));
    el.input = input;
    return el;
  }

  let pickerSeq = 0;
  /** A dropdown built from a button and a listbox: no native select. Arrow keys, Enter and Escape work. */
  function picker({ options, value, onChange, label, id }) {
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
  function drawer(title, subtitle, build, wide) {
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

  function field(label, control, hint, forId) {
    return h('div', { class: 'group' },
      h('label', { class: 'field', for: forId }, label),
      control,
      hint ? h('div', { class: 'hint field-hint' }, hint) : null);
  }

  /** Replaces a button with "Confirm / Cancel" in place, so a destructive action takes two clicks. */
  function confirmInline(container, label, onConfirm) {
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
  function silk() {
    return h('div', { class: 'silk', 'aria-hidden': 'true' }, window.anchorbaseSilk(h('canvas')));
  }

  // ---------------------------------------------------------------- Sign in

  function renderSignIn(message, adding) {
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
  async function signOut(message) {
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

  let mainEl;
  let railEl;

  function renderShell() {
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

  // ---------------------------------------------------------------- Accounts: organisations and their projects

  /** What the signed-in person may do in this project. Keys: an owner key can do everything. */
  function access() {
    return state.me?.project?.access || { role: 'admin', manage: true, approve: true, audit: true };
  }

  function grantFor(name) {
    const a = access();
    if (a.manage) return { read: true, write: true, delete: true, requireApproval: false };
    const gs = a.grants || [];
    const dot = name.indexOf('.');
    return gs.find((g) => g.collection === name)
      || (dot > 0 ? gs.find((g) => g.collection === `${name.slice(0, dot)}.*`) : (!name.includes(':') && gs.find((g) => g.collection === 'public.*')))
      || gs.find((g) => g.collection === '*') || null;
  }
  const canWrite = (name) => !!grantFor(name)?.write;
  const canDelete = (name) => !!grantFor(name)?.delete;
  const needsApproval = (name) => !access().manage && (grantFor(name)?.requireApproval ?? true);

  const visibleViews = () => VIEWS.filter((v) => (!v.session || state.session) && (!v.needs || access()[v.needs]));
  const ORG_STORE = 'anchorbase.org';
  const projectStore = (orgId) => `anchorbase.project.${orgId}`;

  /** Signed in with an account: pick the organisation and project, then open the studio. */
  async function startSession(me) {
    state.key = null;
    state.session = { user: me.user, orgs: me.organizations, org: null, projects: [] };
    const query = new URLSearchParams(location.search);
    if (query.get('project')) localStorage.setItem('anchorbase.wantProject', query.get('project'));
    const wanted = localStorage.getItem(ORG_STORE);
    const org = me.organizations.find((o) => o.id === wanted) || me.organizations[0];
    if (!org) { renderNoOrg(); return; }
    await openOrg(org);
  }

  async function openOrg(org, projectId) {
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

  async function openSessionProject(projectId) {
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

  // ---------------------------------------------------------------- Octa, the chat (bottom right)

  /** Text from Octa, as paragraphs and lists with **bold** and `code`. Always text nodes, never HTML. */
  function octaText(text) {
    const inline = (s) => {
      const out = [];
      const re = /(`[^`\n]+`|\*\*[^*\n]+\*\*)/g;
      let at = 0;
      for (let m; (m = re.exec(s));) {
        if (m.index > at) out.push(s.slice(at, m.index));
        const t = m[0];
        out.push(t.startsWith('`') ? h('code', null, t.slice(1, -1)) : h('strong', null, t.slice(2, -2)));
        at = m.index + t.length;
      }
      if (at < s.length) out.push(s.slice(at));
      return out;
    };
    return String(text || '').split(/\n{2,}/).map((block) => {
      const lines = block.split('\n').filter((l) => l.trim());
      if (lines.length && lines.every((l) => /^\s*([-*•]|\d+[.)])\s+/.test(l))) {
        const ordered = /^\s*\d/.test(lines[0]);
        return h(ordered ? 'ol' : 'ul', null, lines.map((l) => h('li', null, inline(l.replace(/^\s*([-*•]|\d+[.)])\s+/, '')))));
      }
      return h('p', null, lines.map((l, i) => [i ? h('br') : null, inline(l.replace(/^#+\s+/, ''))]));
    });
  }

  function octaDock() {
    const store = `anchorbase.octa.${state.me.project.id}`;
    let log = [];
    try { log = JSON.parse(sessionStorage.getItem(store) || '[]'); } catch { log = []; }
    const save = () => sessionStorage.setItem(store, JSON.stringify(log.slice(-80)));
    let status = null;
    let busy = false;
    let shown = log.length; // Messages already on screen: only newer ones animate in.

    const pal = h('span', { class: 'kd-pal' });
    const fab = h('button', { type: 'button', class: 'kd-fab', 'aria-label': 'Chat with Octa', title: 'Chat with Octa', 'aria-expanded': 'false', onclick: () => toggle() }, pal);
    const octa = window.anchorbaseMascot ? window.anchorbaseMascot(pal, { size: 68, sayAt: 'left', interactive: false }) : null;

    const list = h('div', { class: 'kd-log', 'aria-live': 'polite' });
    const input = h('textarea', { class: 'kd-input', rows: '1', placeholder: 'Ask Octa, or tell it what to change…', 'aria-label': 'Message to Octa' });
    const send = h('button', { type: 'submit', class: 'kd-send', 'aria-label': 'Send', title: 'Send' }, icon('arrow-right', 18));
    const modelLine = h('span', { class: 'kd-model' }, ' ');
    const headPal = h('span', { class: 'kd-head-pal', 'aria-hidden': 'true' }, icon('anchor', 16));
    const panel = h('section', { class: 'kd-panel', 'aria-label': 'Octa, your assistant', hidden: true },
      h('header', { class: 'kd-head' },
        headPal,
        h('div', { class: 'kd-title' }, h('strong', null, 'Octa'), modelLine),
        iconBtn('trash', 'Start a new chat', () => { log = []; save(); draw(); input.focus(); }),
        iconBtn('x', 'Close', () => toggle(false))),
      list,
      h('form', { class: 'kd-compose', onsubmit: (e) => { e.preventDefault(); ask(input.value); } }, input, send));
    const dock = h('div', { class: 'octa-dock' }, panel, fab);

    const autosize = () => { input.style.height = 'auto'; input.style.height = `${Math.min(input.scrollHeight, 150)}px`; };
    input.addEventListener('input', autosize);
    input.addEventListener('keydown', (e) => { if (e.key === 'Enter' && !e.shiftKey && !e.isComposing) { e.preventDefault(); ask(input.value); } });
    panel.addEventListener('keydown', (e) => { if (e.key === 'Escape') { e.stopPropagation(); toggle(false); fab.focus(); } });

    async function loadStatus() {
      if (status) return;
      const r = await api('GET', P('/assistant')).catch(() => null);
      status = r?.ok ? r.data : { enabled: false };
      modelLine.textContent = status.enabled ? status.model : 'Needs a model';
      modelLine.title = status.enabled ? (status.local ? 'Runs on your own machine or network: nothing Octa reads leaves it.' : 'A hosted model: what Octa reads for you is sent to it.') : '';
      draw();
    }

    function toggle(open = panel.hidden) {
      panel.hidden = !open;
      dock.classList.toggle('open', open);
      fab.setAttribute('aria-expanded', String(open));
      if (open) {
        loadStatus();
        draw();
        setTimeout(() => input.focus(), 60);
        octa?.mood('happy', 1200);
      }
    }

    // Approving or rejecting what Octa put up, with the person's own rights.
    async function decide(a, approve) {
      let ok = true;
      let message = '';
      if (approve || a.kind === 'proposal') {
        const r = a.kind === 'proposal'
          ? await api('POST', P(`/proposals/${enc(a.proposalId)}/${approve ? 'approve' : 'reject'}`), {})
          : await api(a.method, P(a.path), a.body);
        ok = r.ok;
        message = r.ok ? '' : r.data?.errors?.join(' ') || r.data?.message || 'It did not go through.';
      }
      a.state = !ok ? 'failed' : approve ? 'approved' : 'rejected';
      a.error = message || undefined;
      log.push({ role: 'event', content: `${!ok ? 'Could not apply' : approve ? 'Approved' : 'Rejected'}: ${a.title}${message ? ` (${message})` : ''}` });
      save();
      draw();
      if (ok && approve) octa?.mood('happy', 1800);
      else if (!ok) octa?.mood('sad', 2000);
      refreshCount();
      if (ok && ['tables', 'approvals', 'home'].includes(state.view)) show();
    }

    function open(a) {
      if (a.screen === 'tables' && a.table) {
        state.tables.collection = a.table;
        state.tables.schema = a.table.includes('.') ? a.table.split('.')[0] : 'public';
        state.tables.selected = null;
      }
      go(a.screen);
      if (window.matchMedia('(max-width: 640px)').matches) toggle(false);
    }

    function card(a) {
      if (a.kind === 'open') return h('button', { type: 'button', class: 'kd-open', onclick: () => open(a) }, icon('arrow-right', 14), a.title);
      const canDecide = a.kind === 'proposal' ? access().approve : access().manage;
      const label = { approved: ['approved', 'applied'], rejected: ['rejected', 'rejected'], failed: ['failed', 'failed'] }[a.state] || ['waiting for you', 'pending'];
      return h('div', { class: `kd-card${a.state ? ` ${a.state}` : ''}` },
        h('div', { class: 'kd-card-head' },
          h('span', { class: 'kd-card-kind' }, icon(a.kind === 'proposal' ? 'seal-check' : 'database', 14), a.kind === 'proposal' ? 'Row change' : 'Schema change'),
          pill(label[0], label[1])),
        h('div', { class: 'kd-card-title' }, a.title),
        a.detail ? h('div', { class: 'kd-card-detail' }, a.detail) : null,
        a.body && Object.keys(a.body).length ? h('pre', { class: 'kd-body' }, JSON.stringify(a.body, null, 2)) : null,
        a.error ? h('div', { class: 'error-text' }, a.error) : null,
        a.state ? null : h('div', { class: 'kd-card-actions' },
          canDecide
            ? [btn('Approve', { kind: 'approve', small: true, onclick: (e) => { e.currentTarget.disabled = true; decide(a, true); } }),
              btn('Reject', { small: true, onclick: (e) => { e.currentTarget.disabled = true; decide(a, false); } })]
            : h('span', { class: 'hint' }, a.kind === 'proposal' ? 'Waiting in Approvals for someone who can approve.' : 'Only a project admin can approve schema changes.')));
    }

    const SUGGESTIONS = ['What tables do I have?', 'What is waiting for my approval?', 'Is the audit log intact?', 'Show me the newest rows in one of my tables', 'Create a table for support tickets'];

    function draw() {
      const items = [];
      if (status && !status.enabled) {
        items.push(h('div', { class: 'kd-hello' },
          h('p', null, h('strong', null, 'Octa needs a model to talk to.'), ' Set one in appsettings.json (or environment variables) and restart Anchorbase.'),
          codeBlock('"Assistant": {\n  "Provider": "openai",\n  "Endpoint": "http://localhost:11434/v1",\n  "Model": "llama3.2:3b"\n}', 'A local model (Ollama): nothing leaves your machine'),
          codeBlock('"Assistant": {\n  "Provider": "anthropic",\n  "Model": "claude-opus-5-5"\n}', 'Claude: key from ANTHROPIC_API_KEY or `ant auth login`'),
          h('p', { class: 'hint' }, 'Both go under "Anchorbase". OpenAI, LM Studio and Azure OpenAI work too.')));
      } else if (log.length === 0) {
        items.push(h('div', { class: 'kd-hello' },
          h('p', null, h('strong', null, `Hi${state.session?.user?.name ? `, ${state.session.user.name.split(/\s+/)[0]}` : ''}. I\u2019m Octa.`),
            ' Ask me about your data, or tell me what to change. I propose it; you approve it.'),
          h('div', { class: 'kd-suggest' }, SUGGESTIONS.map((s) => h('button', { type: 'button', class: 'chip', onclick: () => ask(s) }, s)))));
      }
      log.forEach((m, i) => {
        const fresh = i >= shown ? ' fresh' : '';
        if (m.role === 'user') items.push(h('div', { class: `kd-msg me${fresh}` }, m.content));
        else if (m.role === 'event') items.push(h('div', { class: `kd-event${fresh}` }, m.content));
        else if (m.role === 'error') items.push(h('div', { class: `kd-msg oops${fresh}`, role: 'alert' }, m.content));
        else {
          items.push(h('div', { class: `kd-msg octa${fresh}` }, octaText(m.content)));
          if (m.actions?.length) items.push(h('div', { class: `kd-actions${fresh}` }, m.actions.map(card)));
        }
      });
      shown = log.length;
      if (busy) items.push(h('div', { class: 'kd-typing', 'aria-label': 'Octa is thinking' }, h('i'), h('i'), h('i')));
      list.replaceChildren(...items);
      send.disabled = busy || (status && !status.enabled);
      input.disabled = !!(status && !status.enabled);
      list.scrollTop = list.scrollHeight;
    }

    async function ask(text) {
      text = (text || '').trim();
      if (!text || busy) return;
      if (status && !status.enabled) return;
      input.value = '';
      autosize();
      log.push({ role: 'user', content: text });
      save();
      busy = true;
      draw();
      octa?.mood('thinking', 240000);
      const turns = log
        .filter((m) => m.role === 'user' || m.role === 'assistant' || m.role === 'event')
        .map((m) => (m.role === 'event' ? { role: 'user', content: `[Studio] ${m.content}` } : { role: m.role, content: m.content }));
      let r;
      try { r = await api('POST', P('/assistant/chat'), { messages: turns.slice(-24) }); } catch { r = { ok: false, data: { message: 'Could not reach Anchorbase.' } }; }
      busy = false;
      if (r.ok) {
        log.push({ role: 'assistant', content: r.data.reply, actions: r.data.actions || [] });
        octa?.mood(r.data.actions?.some((a) => a.kind !== 'open') ? 'happy' : 'idle', 1600);
        if (panel.hidden) octa?.say('I have an answer for you.', 2600);
      } else {
        log.push({ role: 'error', content: r.status === 429 ? 'That is a lot of questions at once. Give me a minute.' : r.data?.message || 'Octa could not answer.' });
        octa?.mood('sad', 2400);
      }
      save();
      draw();
    }

    // Says hello once a visit, if nobody has opened it yet.
    if (!sessionStorage.getItem('anchorbase.octa.hello')) {
      sessionStorage.setItem('anchorbase.octa.hello', '1');
      setTimeout(() => { if (panel.hidden && dock.isConnected) octa?.say('Need a hand? Ask me.', 3400); }, 9000);
    }
    return dock;
  }

  function verifyBanner() {
    const u = state.session?.user;
    if (!u || u.emailVerified) return null;
    const banner = h('div', { class: 'verify-banner', role: 'status' },
      icon('envelope-simple', 16),
      h('span', null, `Confirm your email: we sent a link to ${u.email}.`),
      h('button', {
        type: 'button', class: 'link',
        onclick: async (e) => {
          e.currentTarget.disabled = true;
          const r = await api('POST', '/auth/resend');
          toast(r.ok ? 'Sent. Check your inbox.' : r.data?.message || 'Could not send it.');
        },
      }, 'Send it again'));
    return banner;
  }

  function orgSwitcher() {
    const s = state.session;
    const p = picker({
      options: [
        ...s.orgs.map((o) => ({ value: o.id, label: o.name, hint: o.role })),
        { value: '__new', label: '+ New organisation', action: true },
      ],
      value: s.org.id, label: 'Switch organisation',
      onChange: (v) => {
        if (v === '__new') { newOrgDrawer(); return; }
        if (v !== s.org.id) openOrg(s.orgs.find((o) => o.id === v));
      },
    });
    p.classList.add('project-picker', 'org-picker');
    return p;
  }

  function sessionProjectSwitcher(project) {
    const s = state.session;
    const p = picker({
      options: [
        ...s.projects.map((x) => ({ value: x.id, label: x.name, hint: x.region })),
        ...(['owner', 'admin'].includes(s.org.role) ? [{ value: '__new', label: '+ New project', action: true }] : []),
      ],
      value: project.id, label: 'Switch project',
      onChange: (v) => {
        if (v === '__new') { newOrgProjectDrawer(); return; }
        if (v !== project.id) openSessionProject(v);
      },
    });
    p.classList.add('project-picker');
    return p;
  }

  function newOrgProjectDrawer() {
    const s = state.session;
    drawer('New project', `In ${s.org.name}. A project is its own database: tables, files, keys and audit log, kept apart from every other project.`, ({ body, foot, close }) => {
      const name = h('input', { id: 'op-name', type: 'text', placeholder: 'e.g. Billing' });
      const region = h('select', { id: 'op-region' }, h('option', { value: '' }, 'This region'));
      api('GET', '/v1/regions').then((r) => {
        const list = r.data?.regions || [];
        if (!r.data?.crossRegion || list.length < 2) return;
        region.replaceChildren(...list.map((x) => h('option', { value: x.name, selected: x.name === r.data.here ? 'selected' : null },
          `${x.name}${x.cloud && x.cloud !== 'unspecified' ? ` (${x.cloud})` : ''}`)));
      });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const submit = btn('Create project', {
        kind: 'primary',
        onclick: async () => {
          if (!name.value.trim()) { error.textContent = 'Name the project.'; name.focus(); return; }
          submit.disabled = true;
          const r = await api('POST', `/v1/orgs/${enc(s.org.id)}/projects`, { name: name.value.trim(), region: region.value || null });
          submit.disabled = false;
          if (!r.ok) { error.textContent = r.data?.message || 'Could not create the project.'; return; }
          close();
          toast(`Created ${r.data.name}.`);
          s.projects.push({ id: r.data.id, name: r.data.name, region: r.data.region });
          state.view = 'start';
          history.replaceState(null, '', '#start');
          await openSessionProject(r.data.id);
        },
      });
      body.append(field('Project name', name, null, 'op-name'),
        field('Region', region, 'Its rows, files and audit log are stored only there. Everyone in the organisation can open it from any region.', 'op-region'),
        h('div', { class: 'hint' }, `Everyone in ${s.org.name} can open it.`), error);
      foot.append(btn('Cancel', { onclick: close }), submit);
    });
  }

  function newOrgDrawer() {
    drawer('New organisation', 'An organisation holds projects and the people who work on them.', ({ body, foot, close }) => {
      const name = h('input', { id: 'no-name', type: 'text', placeholder: 'e.g. Acme Ltd' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const submit = btn('Create organisation', {
        kind: 'primary',
        onclick: async () => {
          if (!name.value.trim()) { error.textContent = 'Name the organisation.'; return; }
          const r = await api('POST', '/v1/orgs', { name: name.value.trim() });
          if (!r.ok) { error.textContent = r.data?.message || 'Could not create it.'; return; }
          close();
          state.session.orgs.push(r.data);
          await openOrg(r.data);
        },
      });
      body.append(field('Name', name, null, 'no-name'), error);
      foot.append(btn('Cancel', { onclick: close }), submit);
    });
  }

  /** A signed-in person whose organisation has no projects yet. */
  function renderFirstProject() {
    const s = state.session;
    const canCreate = ['owner', 'admin'].includes(s.org.role);
    const name = h('input', { id: 'fp-name', type: 'text', placeholder: 'e.g. Billing' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const submit = btn('Create project', { kind: 'primary', submit: true });
    const form = h('form', {
      onsubmit: async (e) => {
        e.preventDefault();
        if (!name.value.trim()) { error.textContent = 'Name your project.'; name.focus(); return; }
        submit.disabled = true;
        const r = await api('POST', `/v1/orgs/${enc(s.org.id)}/projects`, { name: name.value.trim() });
        submit.disabled = false;
        if (!r.ok) { error.textContent = r.data?.message || 'Could not create the project.'; return; }
        history.replaceState(null, '', '/app#start');
        await openOrg(s.org, r.data.id);
      },
    }, h('label', { class: 'field', for: 'fp-name' }, 'Project name'), name, error, submit);

    app.replaceChildren(h('div', { class: 'signin' }, silk(),
      h('div', { class: 'signin-card wide-card' },
        h('div', { class: 'brand-mark' }, icon('anchor', 22), h('span', null, 'Anchorbase')),
        h('h1', null, `Welcome, ${s.user.name.split(' ')[0]}`),
        h('p', null, canCreate
          ? `Create the first project in ${s.org.name}. A project is its own database: tables, storage, realtime, agents and an audit log.`
          : `${s.org.name} has no projects yet. Ask an owner or admin to create one.`),
        canCreate ? form : null,
        h('div', { class: 'signin-foot' },
          s.orgs.length > 1
            ? h('span', { class: 'hint' }, 'Organisation: ', orgSwitcher())
            : h('span', { class: 'hint' }, s.org.name),
          h('button', { type: 'button', class: 'link', onclick: () => signOut() }, 'Sign out')))));
    if (canCreate) name.focus();
  }

  function renderNoOrg() {
    app.replaceChildren(h('div', { class: 'signin' }, silk(), h('div', { class: 'signin-card' },
      h('h1', null, 'You are not in an organisation'),
      h('p', null, 'Create one to start a project, or ask a colleague to invite you to theirs.'),
      btn('Create an organisation', { kind: 'primary', onclick: () => newOrgDrawer() }),
      h('div', { class: 'signin-foot' }, h('button', { type: 'button', class: 'link', onclick: () => signOut() }, 'Sign out')))));
  }

  // ---------------------------------------------------------------- Organisation page

  async function viewOrg(main, current) {
    const s = state.session;
    const org = s.org;
    const manage = ['owner', 'admin'].includes(org.role);
    const el = page(main);
    const tabs = [
      { value: 'members', label: 'Members' },
      ...(manage ? [{ value: 'invites', label: 'Invitations' }, { value: 'sso', label: 'Single sign-on' }] : []),
      { value: 'account', label: 'Your account' },
    ];
    if (!tabs.some((t) => t.value === state.orgTab)) state.orgTab = 'members';
    el.append(pageHead(org.name, `You are ${org.role === 'member' ? 'a' : 'an'} ${org.role} of this organisation.`,
      seg(tabs, state.orgTab, (t) => { state.orgTab = t; show(); }, 'Organisation section')));
    const body = h('div', null, loading());
    el.append(body);

    if (state.orgTab === 'members') {
      const res = await api('GET', `/v1/orgs/${enc(org.id)}/members`);
      if (!current()) return;
      const roleOptions = [
        { value: 'owner', label: 'owner', hint: 'everything' },
        { value: 'admin', label: 'admin', hint: 'people and projects' },
        { value: 'member', label: 'member', hint: 'edits data in projects' },
        { value: 'viewer', label: 'viewer', hint: 'reads data only' },
      ];
      body.replaceChildren(
        manage ? h('div', { class: 'toolbar-row' }, btn('Invite people', { kind: 'primary', icon: 'plus', onclick: inviteDrawer })) : null,
        h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'Person'), h('th', null, 'Role'), h('th', { class: 'hide-phone' }, 'Last signed in'), h('th', null, ''))),
          h('tbody', null, res.data.map((m) => {
            const me = m.userId === s.user.id;
            const actions = h('td', { class: 'row-actions' });
            // The only owner cannot leave or be removed; say so instead of offering a button that fails.
            const lastOwner = m.role === 'owner' && res.data.filter((x) => x.role === 'owner').length === 1;
            if (lastOwner) actions.append(h('span', { class: 'hint', title: 'Make someone else an owner first' }, 'Only owner'));
            else if (me || manage) {
              actions.append(btn(me ? 'Leave' : 'Remove', {
                small: true, kind: 'danger',
                onclick: () => confirmInline(actions, me ? 'Leave for good' : 'Remove', async () => {
                  const r = await api('DELETE', `/v1/orgs/${enc(org.id)}/members/${enc(m.userId)}`);
                  if (!r.ok) { toast(r.data?.message || 'Could not do that.'); show(); return; }
                  if (me) { location.reload(); return; }
                  toast(`Removed ${m.name}.`);
                  show();
                }),
              }));
            }
            const role = manage && !me
              ? picker({
                options: roleOptions, value: m.role, label: `Role for ${m.name}`,
                onChange: async (v) => {
                  const r = await api('PATCH', `/v1/orgs/${enc(org.id)}/members/${enc(m.userId)}`, { role: v });
                  toast(r.ok ? `${m.name} is now ${v}.` : r.data?.message || 'Could not change the role.');
                  if (!r.ok) show();
                },
              })
              : pill(m.role, m.role === 'owner' ? 'owner' : 'neutral');
            return h('tr', null,
              h('td', null, h('div', null, h('strong', null, m.name), me ? h('span', { class: 'hint' }, ' (you)') : null), h('div', { class: 'hint' }, m.email)),
              h('td', { class: 'role-cell' }, role),
              h('td', { class: 'hide-phone hint nowrap' }, m.lastLoginAt ? ago(m.lastLoginAt) : 'never'),
              actions);
          }))))));
      return;
    }

    if (state.orgTab === 'invites') {
      const res = await api('GET', `/v1/orgs/${enc(org.id)}/invites`);
      if (!current()) return;
      body.replaceChildren(
        h('div', { class: 'toolbar-row' }, btn('Invite people', { kind: 'primary', icon: 'plus', onclick: inviteDrawer })),
        res.data.length === 0
          ? empty('No open invitations', 'Invite colleagues by email. They join with the role you choose.')
          : h('div', { class: 'card' }, h('table', null,
            h('thead', null, h('tr', null, h('th', null, 'Email'), h('th', null, 'Role'), h('th', { class: 'hide-phone' }, 'Invited by'), h('th', null, 'Expires'))),
            h('tbody', null, res.data.map((i) => h('tr', null, h('td', null, i.email), h('td', null, pill(i.role, 'neutral')),
              h('td', { class: 'hide-phone hint' }, i.invitedBy), h('td', { class: 'hint nowrap' }, fmtTime(i.expiresAt))))))));
      return;
    }

    if (state.orgTab === 'sso') {
      const res = await api('GET', `/v1/orgs/${enc(org.id)}/sso`);
      if (!current()) return;
      const cfg = res.data;
      const owner = org.role === 'owner';
      const issuer = h('input', { id: 'sso-issuer', type: 'text', value: cfg.issuer || '', placeholder: 'https://login.microsoftonline.com/<tenant-id>/v2.0', disabled: !owner });
      const clientId = h('input', { id: 'sso-client', type: 'text', value: cfg.clientId || '', disabled: !owner });
      const secret = h('input', { id: 'sso-secret', type: 'password', autocomplete: 'off', placeholder: cfg.hasSecret ? 'Saved. Leave empty to keep it.' : 'Client secret', disabled: !owner });
      const domains = h('input', { id: 'sso-domains', type: 'text', value: cfg.domains.join(', '), placeholder: 'example.com, example.co.nz', disabled: !owner });
      let enforced = cfg.enforced;
      let defaultRole = cfg.defaultRole || 'member';
      const error = h('div', { class: 'error-text', role: 'alert' });
      const save = btn(cfg.enabled ? 'Save changes' : 'Turn on single sign-on', {
        kind: 'primary', disabled: !owner,
        onclick: async () => {
          error.textContent = '';
          save.disabled = true;
          const r = await api('PUT', `/v1/orgs/${enc(org.id)}/sso`, {
            issuer: issuer.value.trim(), clientId: clientId.value.trim(), clientSecret: secret.value.trim() || undefined,
            domains: domains.value.split(/[,\s]+/).filter(Boolean), enforced, defaultRole,
          });
          save.disabled = false;
          if (!r.ok) { error.textContent = r.data?.message || 'Could not save.'; return; }
          toast('Single sign-on saved.');
          Object.assign(org, { ssoEnabled: r.data.ssoEnabled, ssoEnforced: r.data.ssoEnforced });
          show();
        },
      });
      const remove = h('span');
      if (cfg.enabled && owner) {
        remove.append(btn('Turn off', {
          kind: 'danger',
          onclick: () => confirmInline(remove, 'Turn off SSO', async () => {
            const r = await api('DELETE', `/v1/orgs/${enc(org.id)}/sso`);
            toast(r.ok ? 'Single sign-on is off. People sign in with passwords.' : r.data?.message || 'Could not turn it off.');
            show();
          }),
        }));
      }

      body.replaceChildren(h('div', { class: 'two-col sso-grid' },
        h('div', { class: 'card pad' },
          h('h3', null, cfg.enabled ? 'Single sign-on is on' : 'Set up single sign-on'),
          h('p', { class: 'hint' }, 'People with an email on your domains sign in through your identity provider. Anyone new joins this organisation automatically.'),
          owner ? null : h('div', { class: 'warning' }, 'Only an owner can change these settings.'),
          field('Issuer URL', issuer, 'From your provider. It must serve /.well-known/openid-configuration.', 'sso-issuer'),
          field('Client ID', clientId, null, 'sso-client'),
          field('Client secret', secret, 'Stored encrypted.', 'sso-secret'),
          field('Email domains', domains, 'Comma separated. A domain can belong to one organisation only.', 'sso-domains'),
          h('div', { class: 'group' }, h('div', { class: 'field' }, 'People new to the organisation join as'),
            seg([{ value: 'member', label: 'member' }, { value: 'admin', label: 'admin' }], defaultRole, (v) => {
              defaultRole = v;
              const segEl = body.querySelector('.sso-role .seg');
              segEl?.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String(b.textContent === v)));
            }, 'Default role')),
          h('div', { class: 'group' }, toggle('Require single sign-on', enforced, (v) => { enforced = v; },
            'People on these domains can no longer sign in with a password. You need an address on one of them yourself.')),
          error,
          h('div', { class: 'row-gap' }, save, remove)),
        h('div', { class: 'stack' },
          h('div', { class: 'card pad' },
            h('h3', null, 'In your identity provider'),
            h('p', { class: 'hint' }, 'Register a web application with this redirect URI, then copy its client ID and secret here.'),
            copyField('Redirect URI', cfg.redirectUri),
            cfg.enabled ? copyField('Sign-in link for your people', cfg.startUrl) : null,
            cfg.enabled ? h('div', { class: 'row-gap' }, h('a', { class: 'btn small', href: cfg.startUrl, target: '_blank', rel: 'noopener' }, 'Test sign-in in a new tab')) : null),
          h('div', { class: 'card pad' },
            h('h3', null, 'Issuer URLs'),
            h('dl', { class: 'kv issuers' },
              h('dt', null, 'Entra ID'), h('dd', { class: 'mono' }, 'https://login.microsoftonline.com/<tenant-id>/v2.0'),
              h('dt', null, 'Okta'), h('dd', { class: 'mono' }, 'https://<your-org>.okta.com'),
              h('dt', null, 'Google'), h('dd', { class: 'mono' }, 'https://accounts.google.com'),
              h('dt', null, 'Auth0'), h('dd', { class: 'mono' }, 'https://<tenant>.auth0.com'),
              h('dt', null, 'Keycloak'), h('dd', { class: 'mono' }, 'https://<host>/realms/<realm>'))))));
      body.querySelector('.group .seg')?.parentElement.classList.add('sso-role');
      return;
    }

    // Your account
    const u = s.user;
    const currentPw = h('input', { id: 'pw-current', type: 'password', autocomplete: 'current-password' });
    const nextPw = h('input', { id: 'pw-next', type: 'password', autocomplete: 'new-password' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const change = btn(u.hasPassword ? 'Change password' : 'Set a password', {
      kind: 'primary',
      onclick: async () => {
        error.textContent = '';
        const r = await api('POST', '/auth/password', { current: currentPw.value, next: nextPw.value });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not change it.'; return; }
        currentPw.value = '';
        nextPw.value = '';
        toast('Password changed. Your other browsers have been signed out.');
      },
    });
    body.replaceChildren(h('div', { class: 'two-col' },
      h('div', { class: 'card pad' },
        h('h3', null, u.name),
        h('dl', { class: 'kv' },
          h('dt', null, 'Email'), h('dd', null, u.email, ' ', u.emailVerified ? pill('confirmed', 'applied') : pill('not confirmed', 'pending')),
          h('dt', null, 'Member since'), h('dd', null, fmtTime(u.createdAt)),
          h('dt', null, 'Organisations'), h('dd', null, s.orgs.map((o) => `${o.name} (${o.role})`).join(', '))),
        h('div', { class: 'row-gap' }, btn('Sign out', { icon: 'sign-out', onclick: () => signOut() }))),
      h('div', { class: 'card pad' },
        h('h3', null, u.hasPassword ? 'Change your password' : 'Set a password'),
        h('p', { class: 'hint' }, u.hasPassword ? 'Changing it signs out your other browsers.' : 'You sign in with SSO. A password lets you sign in without it, unless your organisation requires SSO.'),
        u.hasPassword ? field('Current password', currentPw, null, 'pw-current') : null,
        field('New password', nextPw, 'At least 10 characters.', 'pw-next'),
        error, change)));
  }

  function inviteDrawer() {
    const org = state.session.org;
    drawer('Invite people', `They get an email with a link to join ${org.name}.`, ({ body, foot, close }) => {
      const email = h('input', { id: 'inv-email', type: 'text', placeholder: 'name@company.com' });
      let role = 'member';
      const error = h('div', { class: 'error-text', role: 'alert' });
      const submit = btn('Send invitation', {
        kind: 'primary',
        onclick: async () => {
          error.textContent = '';
          const r = await api('POST', `/v1/orgs/${enc(org.id)}/invites`, { email: email.value.trim(), role });
          if (!r.ok) { error.textContent = r.data?.message || 'Could not invite them.'; return; }
          toast(`Invitation sent to ${r.data.email}.`);
          email.value = '';
          email.focus();
          if (state.view === 'org') show();
        },
      });
      body.append(
        field('Email', email, null, 'inv-email'),
        h('div', { class: 'group' }, h('div', { class: 'field' }, 'Role'),
          h('div', { class: 'choices' }, [
            ['member', 'Member', 'Edits data and approves changes in every project, unless you limit them per project.'],
            ['viewer', 'Viewer', 'Reads data in every project and changes nothing.'],
            ['admin', 'Admin', 'Also invites people, creates projects and manages keys.'],
            ...(org.role === 'owner' ? [['owner', 'Owner', 'Everything, including single sign-on and other owners.']] : []),
          ].map(([value, title, text], i) => h('label', { class: 'choice' },
            h('input', { type: 'radio', name: 'inv-role', value, checked: i === 0, onchange: () => { role = value; } }),
            h('span', null, h('strong', null, title), h('span', { class: 'hint' }, text)))))),
        error);
      foot.append(btn('Close', { onclick: close }), submit);
    });
  }

  // ---------------------------------------------------------------- Projects (each one is its own database)

  /** Projects signed in to in this tab: [{ key, id, name, region }]. Kept for the tab only, like the key. */
  function storedProjects() {
    try { return JSON.parse(sessionStorage.getItem(PROJECTS_STORE) || '[]'); } catch { return []; }
  }

  function rememberProject(key, me) {
    const list = storedProjects().filter((p) => p.id !== me.project.id);
    list.push({ key, id: me.project.id, name: me.project.name, region: me.project.region });
    sessionStorage.setItem(PROJECTS_STORE, JSON.stringify(list));
  }

  function forgetProject(id) {
    sessionStorage.setItem(PROJECTS_STORE, JSON.stringify(storedProjects().filter((p) => p.id !== id)));
  }

  async function openProject(key) {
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
  function projectSwitcher(project) {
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
  function newProjectDrawer(afterCreate) {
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

  function stopCountTimer() {
    if (state.countTimer) clearInterval(state.countTimer);
    state.countTimer = null;
  }

  function go(view) {
    state.view = view;
    history.pushState(null, '', `#${view}`);
    renderRail();
    show();
    // The sheet scrolls, not the page: start the new screen at its top, with the scrolling keys going to it.
    mainEl.parentElement.scrollTop = 0;
    mainEl.focus({ preventScroll: true });
  }

  function renderRail() {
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
  function railTips() {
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

  async function refreshCount() {
    if (!state.me || !access().approve) return;
    try {
      const [p, hnd] = await Promise.all([api('GET', P('/proposals?status=pending')), api('GET', P('/handoffs?status=pending'))]);
      const count = (p.ok ? p.data.length : 0) + (hnd.ok ? hnd.data.length : 0);
      if (count !== state.pendingCount) { state.pendingCount = count; renderRail(); }
    } catch { /* signed out */ }
  }

  function runCleanups() {
    for (const fn of state.cleanups.splice(0)) { try { fn(); } catch { /* ignore */ } }
  }

  let renderToken = 0;
  async function show() {
    runCleanups();
    if (state.me && !visibleViews().some((v) => v.id === state.view)) state.view = 'home';
    const token = ++renderToken;
    mainEl.replaceChildren();
    mainEl.className = 'main';
    const views = {
      home: viewHome, tables: viewTables, approvals: viewApprovals, storage: viewStorage, realtime: viewRealtime,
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

  const page = (main) => { const el = h('div', { class: 'page' }); main.append(el); return el; };

  /** A page with its own list on the left (tables, buckets, docs), like a studio's second sidebar. */
  function split(main, sideTitle, sideAction) {
    main.className = 'main split';
    const list = h('div', { class: 'sub-list' });
    const side = h('aside', { class: 'subnav' },
      h('div', { class: 'subnav-head' }, h('h2', null, sideTitle), sideAction || null),
      list);
    const content = h('section', { class: 'split-content' });
    main.append(side, content);
    return { side, list, content };
  }

  function subItem(label, selected, onclick, meta) {
    return h('button', { type: 'button', class: 'sub-item', 'aria-current': selected ? 'true' : null, onclick },
      h('span', { class: 'sub-label' }, label), meta != null ? h('span', { class: 'sub-meta' }, meta) : null);
  }

  // ---------------------------------------------------------------- Home

  async function viewHome(main, current) {
    const el = page(main);
    const ask = h('div');
    const pal = h('div', { class: 'home-octa' });
    el.append(h('div', { class: 'home-hero' }, silk(),
      h('div', null, h('h1', null, state.me.project.name), h('p', null, 'Everything in this project at a glance.')),
      h('div', { class: 'home-side' }, pal, ask)));
    const octa = window.anchorbaseMascot ? window.anchorbaseMascot(pal, { size: window.innerWidth < 640 ? 84 : 116, sayAt: 'left' }) : null;
    const body = h('div', null, loading());
    el.append(body);

    const [ov, residency] = await Promise.all([api('GET', P('/overview')), api('GET', '/v1/residency')]);
    if (!current()) return;
    const o = ov.data;
    const waiting = o.pendingProposals + o.pendingHandoffs;

    if (waiting > 0) {
      ask.className = 'home-ask';
      ask.replaceChildren(h('span', { title: 'Agents have asked for changes or handoffs that take effect only when you approve them.' }, `${plural(waiting, 'item')} waiting for approval`),
        btn('Review', { kind: 'primary', onclick: () => go('approvals') }));
    }

    // Octa says hello once a visit, and points at anything waiting.
    if (octa) {
      const seenKey = `anchorbase.greeted.${state.me.project.id}`;
      const hour = new Date().getHours();
      const name = (state.session?.user?.name || state.me.name || '').trim().split(/\s+/)[0];
      const hello = `${hour < 12 ? 'Morning' : hour < 18 ? 'Afternoon' : 'Evening'}${name ? `, ${name}` : ''}.`;
      const review = ask.querySelector('.btn');
      if (!sessionStorage.getItem(seenKey)) {
        sessionStorage.setItem(seenKey, '1');
        setTimeout(() => {
          if (waiting > 0) octa.lookAt(review, 3800).say(`${hello} ${waiting === 1 ? 'One thing needs' : `${waiting} things need`} you.`, 4200);
          else octa.mood('happy', 2200).say(`${hello} All quiet here.`, 3200);
        }, 700);
      } else if (waiting > 0) setTimeout(() => octa.lookAt(review, 2600), 600);
    }

    const tile = (label, value, sub, view, kind = '') => h('button', { type: 'button', class: `tile lacquer ${kind}`.trim(), onclick: () => go(view) },
      h('div', { class: 'tile-top' }, h('div', { class: 'tile-label' }, label), icon(VIEWS.find((v) => v.id === view).icon, 20)),
      h('div', { class: 'tile-value' }, value),
      sub ? h('div', { class: 'tile-sub' }, sub) : null);

    body.replaceChildren(
      h('div', { class: 'tiles' },
        tile('Waiting for approval', waiting.toLocaleString('en-NZ'), `${plural(o.pendingProposals, 'change')} · ${plural(o.pendingHandoffs, 'handoff')}`, 'approvals', waiting > 0 ? 'hot' : ''),
        tile('Tables', o.collections.toLocaleString('en-NZ'), plural(o.records, 'row'), 'tables'),
        tile('Audit log', o.auditEntries.toLocaleString('en-NZ'), 'hash-chained entries', 'audit', 'span'),
        tile('Storage', fmtBytes(o.fileBytes), `${plural(o.files, 'file')} in ${plural(o.buckets, 'bucket')}`, 'storage'),
        tile('Agent keys', o.agentKeys.toLocaleString('en-NZ'), plural(o.agents, 'connected agent'), 'agents'),
        tile('A2A tasks received', o.a2aTasks.toLocaleString('en-NZ'), 'from other agents', 'agents'),
        tile('Webhooks', o.webhooks.toLocaleString('en-NZ'), 'sending changes out', 'webhooks')),
      h('div', { class: 'two-col' },
        h('div', { class: 'card pad' },
          h('h3', null, 'Connect'),
          h('p', { class: 'hint' }, 'Send a project key as "Authorization: Bearer <key>". Agents use MCP or A2A; apps use REST and realtime.'),
          copyField('REST API', o.endpoints.rest),
          copyField('MCP (for Claude and other MCP clients)', o.endpoints.mcp),
          copyField('A2A agent card', o.endpoints.agentCard),
          copyField('Realtime (server-sent events)', o.endpoints.realtime),
          h('div', { class: 'row-gap' }, btn('API docs', { small: true, icon: 'book-open', onclick: () => go('docs') }), btn('Create a key', { small: true, icon: 'key', onclick: () => go('keys') }))),
        h('div', { class: 'card pad' },
          h('h3', null, 'Where the data lives'),
          h('div', { class: 'residency' }, h('span', { class: 'pill region big' }, residency.data.region), h('span', { class: 'hint' }, `on ${residency.data.database}`)),
          h('p', null, residency.data.statement),
          h('p', { class: 'hint' }, 'Every change by a person or an agent is written to a hash-chained audit log. Agents can propose changes but never approve them.'))));
  }

  // ---------------------------------------------------------------- Database (schemas and their tables)

  const TYPES = ['string', 'number', 'integer', 'boolean', 'date', 'datetime', 'json', 'vector'];

  async function viewTables(main, current) {
    const s = state.tables;
    const [res, binRes, lostRes] = await Promise.all([
      api('GET', P('/collections')),
      access().manage ? api('GET', P('/dropped-tables')) : Promise.resolve({ ok: false }),
      access().manage ? api('GET', P('/recoverable-tables')) : Promise.resolve({ ok: false }),
    ]);
    if (!current()) return;
    const collections = res.data || [];
    if (binRes.ok) state.dropped = binRes.data;

    // Schemas group tables inside the project: "sales.orders" lives in sales; plain names live in public.
    const schemaOf = (name) => (name.includes('.') ? name.split('.')[0] : 'public');
    const tableOf = (name) => (name.includes('.') ? name.slice(name.indexOf('.') + 1) : name);
    // No table chosen means the schema's own page; a table that has gone (dropped, renamed) falls back to it.
    if (s.collection && !collections.some((c) => c.name === s.collection)) { s.collection = null; s.selected = null; }
    if (s.collection) s.schema = schemaOf(s.collection);
    s.schema = s.schema || 'public';
    const schemas = [...new Set(['public', ...collections.map((c) => schemaOf(c.name)), s.schema])]
      .sort((a, b) => (a === 'public' ? -1 : b === 'public' ? 1 : a.localeCompare(b)));
    const inSchema = collections.filter((c) => schemaOf(c.name) === s.schema);

    const { list, content } = split(main, 'Database', access().manage ? iconBtn('plus', `New table in ${s.schema}`, () => newTableDrawer(collections, s.schema)) : null);

    // The project's database as a tree: each schema is a folder with its tables inside. The arrow opens or
    // closes a folder; the schema's name opens its page, which lists its tables.
    s.closed = s.closed || new Set();
    list.classList.add('db-tree');
    list.setAttribute('role', 'tree');
    list.setAttribute('aria-label', 'Schemas and tables');
    list.append(h('div', { class: 'db-root', title: `${state.me.project.name}: each project is its own database` }, icon('database', 16), h('span', null, state.me.project.name)));
    for (const x of schemas) {
      const tables = collections.filter((c) => schemaOf(c.name) === x);
      const open = !s.closed.has(x);
      const group = h('div', { role: 'group', hidden: !open });
      group.append(...(tables.length
        ? tables.map((c) => h('button', {
          type: 'button', class: 'sub-item db-table', role: 'treeitem', 'aria-current': c.name === s.collection ? 'true' : null,
          onclick: () => { s.schema = x; s.collection = c.name; s.selected = null; s.search = ''; show(); },
        }, icon('table', 15), h('span', { class: 'sub-label' }, tableOf(c.name))))
        : [h('div', { class: 'hint db-empty' }, 'No tables yet')]));
      list.append(h('div', { class: 'db-schema' },
        h('div', { class: 'db-folder-row' },
          h('button', {
            type: 'button', class: 'db-caret', 'aria-expanded': String(open), 'aria-label': `${open ? 'Close' : 'Open'} ${x}`, title: `${open ? 'Close' : 'Open'} ${x}`,
            onclick: () => { if (open) s.closed.add(x); else s.closed.delete(x); show(); },
          }, icon('caret-right', 13)),
          h('button', {
            type: 'button', class: 'sub-item db-folder', role: 'treeitem', 'aria-expanded': String(open),
            'aria-current': x === s.schema && !s.collection ? 'true' : null,
            onclick: () => { s.schema = x; s.collection = null; s.selected = null; s.closed.delete(x); show(); },
          }, icon('tree-structure', 15), h('span', { class: 'sub-label' }, x), h('span', { class: 'sub-meta' }, String(tables.length)))),
        group));
    }
    if (access().manage) {
      list.append(h('button', { type: 'button', class: 'sub-item db-new', onclick: () => newSchemaDrawer(schemas) }, icon('plus', 14), h('span', { class: 'sub-label' }, 'New schema')));
      const dropped = (binRes.ok ? binRes.data.tables.length : 0) + (lostRes.ok ? lostRes.data.length : 0);
      if (dropped) {
        list.append(h('button', { type: 'button', class: 'sub-item db-bin', onclick: () => droppedDrawer() },
          icon('clock-counter-clockwise', 15), h('span', { class: 'sub-label' }, 'Dropped tables'), h('span', { class: 'sub-meta' }, String(dropped))));
      }
    }

    const collection = s.collection ? inSchema.find((c) => c.name === s.collection) : null;
    if (!collection) { await schemaPage(content, current, s.schema, inSchema, collections, tableOf); return; }

    const recordsRes = await api('GET', P(`/collections/${enc(collection.name)}/records?limit=1000`));
    if (!current()) return;
    const records = (recordsRes.data || []).slice().reverse();

    const search = h('input', { type: 'text', class: 'search', placeholder: 'Search rows', 'aria-label': 'Search rows', value: s.search });
    const count = h('span', { class: 'hint nowrap' });
    const tbody = h('tbody');
    const fields = collection.fields;

    function drawRows() {
      const q = s.search.trim().toLowerCase();
      const shown = q ? records.filter((r) => JSON.stringify(r.data).toLowerCase().includes(q) || r.id.toLowerCase().includes(q)) : records;
      count.textContent = q ? `${shown.length} of ${plural(records.length, 'row')}` : plural(records.length, 'row');
      tbody.replaceChildren(...shown.map((r, i) => h('tr', {
        class: 'row-button', tabindex: '0', 'aria-selected': String(r.id === s.selected),
        onclick: () => openRow(collection, r.id),
        onkeydown: (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); openRow(collection, r.id); } },
      },
      h('td', { class: 'rownum' }, i + 1),
      h('td', { class: 'mono cell id-cell', title: r.id }, shortId(r.id)),
      fields.map((f) => h('td', { class: `cell ${f.type === 'number' || f.type === 'integer' ? 'num' : ''}`, title: fmtValue(r.data?.[f.name]) },
        f.type === 'boolean' && r.data?.[f.name] != null ? pill(String(r.data[f.name]), r.data[f.name] ? 'applied' : 'neutral')
          : f.values && r.data?.[f.name] != null ? pill(r.data[f.name], 'neutral')
          : fmtValue(r.data?.[f.name]))),
      h('td', { class: 'num hint' }, r.version),
      h('td', { class: 'hint nowrap' }, ago(r.updatedAt)))));
      if (shown.length === 0) {
        tbody.replaceChildren(h('tr', null, h('td', { colspan: String(fields.length + 4), class: 'hint empty-row' },
          records.length ? 'No rows match.' : 'No rows yet. Insert one to get started.')));
      }
    }

    search.addEventListener('input', () => { s.search = search.value; drawRows(); });
    drawRows();

    content.append(
      h('div', { class: 'grid-toolbar' },
        h('div', { class: 'grid-title' },
          h('button', { type: 'button', class: 'grid-schema', title: `All tables in ${s.schema}`, onclick: () => { s.collection = null; s.selected = null; show(); } }, icon('tree-structure', 14), s.schema),
          h('span', { class: 'grid-slash', 'aria-hidden': 'true' }, '/'),
          h('h1', null, tableOf(collection.name)), collection.pack ? pill(collection.pack, 'neutral') : null),
        search, count,
        h('div', { class: 'spacer' }),
        iconBtn('arrows-clockwise', 'Refresh', () => show()),
        access().manage ? btn(`Indexes${collection.indexes?.length ? ` (${collection.indexes.length})` : ''}`, { small: true, icon: 'list-magnifying-glass', onclick: () => indexesDrawer(collection) }) : null,
        access().manage ? btn('Edit table', { small: true, icon: 'pencil-simple', onclick: () => editTableDrawer(collection) }) : null,
        canWrite(collection.name)
          ? btn(needsApproval(collection.name) ? 'Propose row' : 'Insert row', { kind: 'primary', small: true, icon: 'plus', onclick: () => rowDrawer(collection, null) })
          : pill('read only', 'neutral')),
      collection.description ? h('div', { class: 'grid-desc hint' }, collection.description) : null,
      h('div', { class: 'grid-wrap' }, h('table', { class: 'grid' },
        h('thead', null, h('tr', null,
          h('th', { class: 'rownum' }, ''),
          h('th', null, h('div', { class: 'col-name' }, 'id'), h('div', { class: 'col-type' }, 'key')),
          fields.map((f) => h('th', { title: f.description || '' },
            h('div', { class: 'col-name' }, f.name, f.required ? h('span', { class: 'req', title: 'Required' }, '*') : null),
            h('div', { class: 'col-type' }, f.values ? 'enum' : f.type))),
          h('th', null, h('div', { class: 'col-name' }, 'version'), h('div', { class: 'col-type' }, 'auto')),
          h('th', null, h('div', { class: 'col-name' }, 'updated'), h('div', { class: 'col-type' }, 'auto')))),
        tbody)));

    if (s.selected && records.some((r) => r.id === s.selected)) openRow(collection, s.selected);
  }

  function openRow(collection, id) {
    state.tables.selected = id;
    document.querySelectorAll('.grid tbody tr').forEach((tr) => tr.setAttribute('aria-selected', 'false'));
    rowDrawer(collection, id);
  }

  /** An input for one field, by type. Returns { el, read() } where read() gives the value, undefined for "no value", or throws. */
  function fieldInput(f, value) {
    const id = `f-${f.name}`;
    if (f.values?.length || f.type === 'boolean') {
      const opts = f.type === 'boolean'
        ? [{ value: true, label: 'true' }, { value: false, label: 'false' }]
        : f.values.map((v) => ({ value: v, label: humanise(v) }));
      if (!f.required) opts.unshift({ value: undefined, label: '— none —' });
      const p = picker({ options: opts, value: value === null ? undefined : value, label: f.name, id });
      return { el: p, read: () => p.getValue() };
    }
    if (f.type === 'json') {
      const t = h('textarea', { id, rows: 4, class: 'mono' }, value === undefined ? '' : JSON.stringify(value, null, 2));
      return {
        el: t,
        read: () => {
          if (!t.value.trim()) return undefined;
          try { return JSON.parse(t.value); } catch { throw new Error(`${f.name} is not valid JSON.`); }
        },
      };
    }
    const type = f.type === 'date' ? 'date' : 'text';
    const placeholder = { datetime: '2026-12-09T10:00:00Z', number: '0.0', integer: '0' }[f.type] || '';
    const input = h('input', { id, type, placeholder, inputmode: f.type === 'number' || f.type === 'integer' ? 'decimal' : null, value: value ?? '' });
    return {
      el: input,
      read: () => {
        const v = input.value.trim();
        if (v === '') return undefined;
        if (f.type === 'number' || f.type === 'integer') {
          const n = Number(v.replace(/,/g, ''));
          if (Number.isNaN(n)) throw new Error(`${f.name} must be a number.`);
          return n;
        }
        return v;
      },
    };
  }

  async function rowDrawer(collection, id) {
    const base = P(`/collections/${enc(collection.name)}/records`);
    let record = null;
    let history = [];
    if (id) {
      const [r, hist] = await Promise.all([api('GET', `${base}/${enc(id)}`), api('GET', `${base}/${enc(id)}/history`)]);
      if (!r.ok) { toast('This row could not be loaded.'); return; }
      record = r.data;
      history = (hist.data || []).slice().reverse();
    }

    drawer(id ? `Row ${shortId(id)}` : `Insert into ${collection.name}`,
      id ? `Version ${record.version} · updated by ${record.updatedBy}, ${fmtTime(record.updatedAt)}` : 'Fields marked * are required.',
      ({ body, foot, close }) => {
        const inputs = collection.fields.map((f) => ({ f, ...fieldInput(f, record?.data?.[f.name]) }));
        const idInput = id ? null : h('input', { id: 'f-id', type: 'text', placeholder: 'Leave empty to generate one' });
        const error = h('div', { class: 'error-text', role: 'alert' });
        const tabs = h('div');
        const form = h('form', { id: 'row-form', class: 'form-grid' },
          idInput ? field('id', idInput, null, 'f-id') : null,
          inputs.map(({ f, el }) => field(h('span', null, f.name, f.required ? h('span', { class: 'req' }, ' *') : null,
            h('span', { class: 'type-tag' }, f.values ? 'enum' : f.type)), el, f.description, `f-${f.name}`)),
          error);

        async function save(e) {
          e?.preventDefault();
          error.textContent = '';
          const data = {};
          try {
            for (const { f, read } of inputs) {
              const v = read();
              if (id) {
                const before = record.data?.[f.name];
                if (v === undefined && before !== undefined) data[f.name] = null;
                else if (v !== undefined && JSON.stringify(v) !== JSON.stringify(before)) data[f.name] = v;
              } else if (v !== undefined) data[f.name] = v;
            }
          } catch (err) { error.textContent = err.message; return; }

          if (id && Object.keys(data).length === 0) { toast('Nothing changed.'); return; }
          saveBtn.disabled = true;
          const res = id
            ? await api('PATCH', `${base}/${enc(id)}`, { data, baseVersion: record.version, reason: 'Edited in the studio' })
            : await api('POST', base, { id: idInput.value.trim() || undefined, data, reason: 'Inserted in the studio' });
          saveBtn.disabled = false;
          if (res.status === 202) {
            toast('Sent for approval. It applies once someone approves it.');
            state.tables.selected = null; // The row has not changed yet; don't reopen it showing the old values.
            close();
            show();
          } else if (res.ok) {
            toast(id ? `Saved. Now at version ${res.data.version}.` : 'Row inserted.');
            state.tables.selected = res.data.id;
            close();
            show();
          } else if (res.status === 422) {
            error.textContent = (res.data.errors || []).join(' ') || 'Some values are not valid.';
          } else if (res.status === 409) {
            error.textContent = 'Someone changed this row while you were editing. Close and reopen it to see their change.';
          } else {
            error.textContent = res.data?.message || 'Could not save.';
          }
        }
        form.addEventListener('submit', save);

        const writable = canWrite(collection.name);
        const gated = needsApproval(collection.name);
        const saveBtn = btn(gated ? 'Propose change' : id ? 'Save changes' : 'Insert row', { kind: 'primary', onclick: save });
        if (!writable) {
          saveBtn.hidden = true;
          form.querySelectorAll('input, textarea, .picker-btn').forEach((x) => { x.disabled = true; });
        }

        if (!id) {
          body.append(form);
          foot.append(btn('Cancel', { onclick: close }), saveBtn);
          return;
        }

        const snapshot = h('div');
        const historyList = h('ul', { class: 'timeline' }, history.map((e, i) => {
          const li = h('li', { class: i === 0 ? 'current' : null },
            h('div', null, h('strong', null, describeAction(e.action)), ' by ', e.actorName, ' ', pill(e.actorKind)),
            h('div', { class: 'when' }, `#${e.seq} · ${fmtTime(e.at)}`),
            e.detail ? h('div', { class: 'hint' }, e.detail) : null);
          if (e.action.startsWith('record.') && i > 0) {
            li.append(h('button', {
              class: 'link', type: 'button',
              onclick: () => { li.append(snapshot); showSnapshot(snapshot, `${base}/${enc(id)}`, e.seq); },
            }, 'View as it was then'));
          }
          return li;
        }));

        let tab = 'edit';
        function drawTab() {
          tabs.replaceChildren(seg([{ value: 'edit', label: 'Fields' }, { value: 'history', label: `History (${history.length})` }],
            tab, (t) => { tab = t; drawTab(); }, 'Row view'));
          form.hidden = tab !== 'edit';
          historyList.hidden = tab !== 'history';
          saveBtn.hidden = tab !== 'edit' || !writable;
        }
        drawTab();

        const delWrap = h('div', { class: 'foot-left' });
        if (canDelete(collection.name)) delWrap.append(btn(gated ? 'Propose delete' : 'Delete row', {
          kind: 'danger', icon: 'trash',
          onclick: () => confirmInline(delWrap, 'Delete for good', async () => {
            const res = await api('DELETE', `${base}/${enc(id)}?baseVersion=${record.version}`);
            toast(res.status === 202 ? 'Delete sent for approval.' : res.ok ? 'Row deleted. Its history stays in the audit log.' : res.data?.message || 'Could not delete.');
            if (res.ok) { state.tables.selected = null; close(); show(); }
          }),
        }));

        body.append(tabs, form, historyList);
        foot.append(delWrap, btn('Close', { onclick: close }), saveBtn);
      });
  }

  async function showSnapshot(target, url, seq) {
    const res = await api('GET', `${url}?asOf=${seq}`);
    if (!res.ok) { target.replaceChildren(); return; }
    const r = res.data;
    target.replaceChildren(h('div', { class: 'snapshot' },
      h('div', { class: 'section-title', style: 'margin-top:0' },
        `As of #${seq} (version ${r.version})`,
        h('button', { class: 'link', type: 'button', onclick: () => target.replaceChildren() }, 'Close')),
      r.deleted
        ? h('div', { class: 'hint' }, 'Deleted at this point.')
        : h('dl', { class: 'kv' }, Object.entries(r.data || {}).map(([k, v]) => [h('dt', null, humanise(k)), h('dd', null, fmtValue(v))]))));
  }

  /** A schema's own page: its tables, with rows, fields and indexes, and the way to add, change or drop each. */
  async function schemaPage(content, current, schema, tables, collections, tableOf) {
    const s = state.tables;
    const manage = access().manage;
    const openTable = (c) => { s.collection = c.name; s.selected = null; s.search = ''; show(); };
    const el = h('div', { class: 'page schema-page' });
    content.append(el);

    const totalRows = h('b', { class: 'num-skeleton' }, '…');
    const indexCount = tables.reduce((n, c) => n + (c.indexes?.length || 0), 0);
    el.append(h('header', { class: 'schema-hero' },
      h('div', { class: 'schema-eyebrow' }, icon('database', 14), h('span', null, state.me.project.name), h('span', { 'aria-hidden': 'true' }, '/'), h('span', null, 'schema')),
      h('div', { class: 'schema-title' },
        h('h1', null, schema),
        h('div', { class: 'page-actions' },
          manage ? btn(`Import into ${schema}`, { icon: 'tray-arrow-down', onclick: () => { state.importSchema = schema; go('import'); } }) : null,
          manage ? btn('New table', { kind: 'primary', icon: 'plus', onclick: () => newTableDrawer(collections, schema) }) : null)),
      h('div', { class: 'schema-stats' },
        h('div', null, h('b', null, tables.length.toLocaleString('en-NZ')), h('span', null, tables.length === 1 ? 'table' : 'tables')),
        h('div', null, totalRows, h('span', null, 'rows')),
        h('div', null, h('b', null, indexCount.toLocaleString('en-NZ')), h('span', null, indexCount === 1 ? 'index' : 'indexes')),
        schema === 'public' ? h('p', { class: 'hint' }, 'Tables without a schema in their name live here.') : h('p', { class: 'hint' }, `Tables named ${schema}.<table>. A key can be granted all of them as ${schema}.*.`))));

    if (tables.length === 0) {
      const packs = schema === 'public' ? (await api('GET', '/v1/packs')).data || [] : [];
      if (!current()) return;
      totalRows.textContent = '0';
      el.append(empty(schema === 'public' ? 'No tables yet' : `${schema} is empty`,
        schema === 'public'
          ? 'Create a table, import from SQL, CSV or another database, or install a domain pack to get a ready-made data model with agent roles.'
          : `Create a table in ${schema}, or import into it. The schema exists once it holds a table.`,
        h('div', { class: 'row-gap center' },
          manage ? btn('New table', { kind: 'primary', icon: 'plus', onclick: () => newTableDrawer(collections, schema) }) : null,
          manage ? btn('Import data', { icon: 'tray-arrow-down', onclick: () => { state.importSchema = schema; go('import'); } }) : null,
          packs.map((pack) => btn(`Install ${pack.title}`, {
            onclick: async (e) => {
              e.currentTarget.disabled = true;
              const r = await api('POST', P(`/packs/${enc(pack.name)}/install`));
              toast(r.ok ? `Installed ${pack.title}.` : r.data?.message || 'Install failed.');
              show();
            },
          })))));
      return;
    }

    const rowCells = new Map();
    const cards = tables.map((c, i) => {
      const rows = h('b', { class: 'num-skeleton' }, '…');
      rowCells.set(c.name, rows);
      const shown = c.fields.slice(0, 6);
      const actions = h('div', { class: 'st-actions' },
        btn('Open', { small: true, icon: 'arrow-right', onclick: () => openTable(c) }),
        manage ? btn('Edit', { small: true, icon: 'pencil-simple', onclick: () => editTableDrawer(c) }) : null,
        manage ? btn('Indexes', { small: true, icon: 'list-magnifying-glass', onclick: () => indexesDrawer(c) }) : null,
        manage ? h('span', { class: 'spacer' }) : null,
        manage ? iconBtn('trash', `Drop ${c.name}`, () => dropTableDrawer(c)) : null);
      return h('article', { class: 'schema-table lacquer', style: `--i: ${i}` },
        h('button', { type: 'button', class: 'st-head', onclick: () => openTable(c), 'aria-label': `Open ${c.name}` },
          h('span', { class: 'st-icon' }, icon('table', 20)),
          h('span', { class: 'st-name' }, tableOf(c.name)),
          c.pack ? pill(c.pack, 'neutral') : null),
        h('p', { class: 'st-desc' }, c.description || h('span', { class: 'hint' }, 'No description')),
        h('div', { class: 'st-stats' },
          h('div', null, rows, h('span', null, 'rows')),
          h('div', null, h('b', null, String(c.fields.length)), h('span', null, c.fields.length === 1 ? 'field' : 'fields')),
          h('div', null, h('b', null, String(c.indexes?.length || 0)), h('span', null, (c.indexes?.length || 0) === 1 ? 'index' : 'indexes'))),
        h('div', { class: 'st-fields', 'aria-label': 'Fields' },
          shown.map((f) => h('span', { class: 'st-field', title: `${f.name}: ${f.values ? 'enum' : f.type}${f.required ? ', required' : ''}` },
            f.name, h('em', null, f.values ? 'enum' : f.type))),
          c.fields.length > shown.length ? h('span', { class: 'st-field more' }, `+${c.fields.length - shown.length}`) : null),
        actions);
    });
    el.append(h('div', { class: 'section-title' }, 'Tables'),
      h('div', { class: 'schema-grid' }, cards,
        manage ? h('button', { type: 'button', class: 'schema-table add', onclick: () => newTableDrawer(collections, schema) },
          h('span', { class: 'st-icon' }, icon('plus', 22)), h('span', null, `New table in ${schema}`)) : null));

    // Row counts come after the page is drawn: on a large project they take a moment.
    const counts = await api('GET', P(`/collection-counts?schema=${enc(schema)}`));
    if (!current()) return;
    let total = 0;
    for (const [name, cell] of rowCells) {
      const n = counts.ok ? counts.data[name] ?? 0 : null;
      total += n || 0;
      cell.textContent = n == null ? '–' : n.toLocaleString('en-NZ');
      cell.classList.remove('num-skeleton');
    }
    totalRows.textContent = counts.ok ? total.toLocaleString('en-NZ') : '–';
    totalRows.classList.remove('num-skeleton');
  }

  /** DROP TABLE, with the table's name typed to confirm. */
  function dropTableDrawer(collection) {
    const days = state.dropped?.days ?? 7;
    drawer(`Drop ${collection.name}`, 'Removes the table and its rows from the project. Their history stays in the audit log.', ({ body, foot, close }) => {
      const confirmName = h('input', { id: 'dt-name', type: 'text', placeholder: collection.name, autocomplete: 'off' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const drop = btn('Drop table', { kind: 'danger', disabled: true, onclick: async () => {
        drop.disabled = true;
        const r = await api('DELETE', P(`/collections/${enc(collection.name)}?confirm=${enc(confirmName.value.trim())}`));
        if (!r.ok) { error.textContent = r.data?.errors?.join(' ') || r.data?.message || 'Could not drop the table.'; drop.disabled = false; return; }
        if (state.tables.collection === collection.name) state.tables.collection = null;
        close();
        if (days > 0) {
          toast(`Dropped ${collection.name}. You can restore it for ${days === 1 ? '1 day' : `${days} days`}.`, {
            label: 'Undo', onclick: () => restoreDropped(r.data),
          });
        } else toast(`Dropped ${collection.name}.`);
        show();
      } });
      confirmName.addEventListener('input', () => { drop.disabled = confirmName.value.trim() !== collection.name; });
      const warning = days > 0
        ? h('div', { class: 'drop-warn', role: 'note' },
          icon('clock-counter-clockwise', 20),
          h('div', null,
            h('strong', null, `You can restore it for ${days === 1 ? '1 day' : `${days} days`}.`),
            h('p', null, 'Dropped by mistake? Find it under ', h('b', null, 'Dropped tables'), ' at the bottom of the Database list and restore it, rows, indexes and all.'),
            h('p', null, h('b', null, `After ${days === 1 ? '1 day' : `${days} days`} its rows are deleted.`), ' Even then, Recover can rebuild it from the audit log, which keeps every row\u2019s history.')))
        : h('div', { class: 'drop-warn bad', role: 'note' },
          icon('warning', 20),
          h('div', null, h('strong', null, 'Its rows are deleted at once.'), h('p', null, 'Under ', h('b', null, 'Dropped tables'), ', Recover can rebuild it from the audit log, which keeps every row\u2019s history.')));
      body.append(warning, field('Type the table’s name to confirm', confirmName, null, 'dt-name'), error);
      foot.append(btn('Cancel', { onclick: close }), drop);
    });
  }

  /** Brings a dropped table back. If its name has been taken since, asks for another. */
  async function restoreDropped(t, name) {
    const r = await api('POST', P(`/dropped-tables/${enc(t.id)}/restore`), name ? { name } : {});
    if (r.ok) {
      toast(`Restored ${r.data.name}.`);
      state.tables.schema = r.data.name.includes('.') ? r.data.name.split('.')[0] : 'public';
      state.tables.collection = r.data.name;
      if (state.view === 'tables') show(); else go('tables');
      return true;
    }
    if (r.status === 409 && r.data?.error === 'exists') { restoreAsDrawer(t); return false; }
    toast(r.data?.message || 'Could not restore it.');
    return false;
  }

  function restoreAsDrawer(t) {
    drawer(`Restore ${t.table}`, `A table named ${t.table} exists now. Restore this one under another name.`, ({ body, foot, close }) => {
      const input = h('input', { id: 'rs-name', type: 'text', value: `${t.table}_restored`, autocomplete: 'off', spellcheck: 'false' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const go_ = btn('Restore', { kind: 'primary', icon: 'clock-counter-clockwise', onclick: async () => {
        go_.disabled = true;
        const r = await api('POST', P(`/dropped-tables/${enc(t.id)}/restore`), { name: input.value.trim() });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not restore it.'; go_.disabled = false; return; }
        close();
        toast(`Restored as ${r.data.name}.`);
        state.tables.schema = r.data.name.includes('.') ? r.data.name.split('.')[0] : 'public';
        state.tables.collection = r.data.name;
        if (state.view === 'tables') show(); else go('tables');
      } });
      body.append(field('New name', input, 'Lower snake_case, optionally in a schema: orders_2024 or sales.orders.', 'rs-name'), error);
      foot.append(btn('Cancel', { onclick: close }), go_);
    });
  }

  /**
   * Dropped tables. Lately dropped ones wait, rows and all, and restore in a moment. Older ones, whose rows are gone,
   * are rebuilt from the audit log: every row's history is there.
   */
  function droppedDrawer() {
    drawer('Dropped tables', 'Restore one dropped lately, or rebuild an older one from the audit log.', ({ body, close }) => {
      const kept = h('div', { class: 'bin-list' });
      const lost = h('div', { class: 'bin-list' });
      const keptSection = h('section', { class: 'bin-section' },
        h('h3', null, 'Ready to restore'),
        h('p', { class: 'hint' }, 'Kept as they were, rows, indexes and all, until their time is up.'), kept);
      const lostSection = h('section', { class: 'bin-section' },
        h('h3', null, 'Recover from the audit log'),
        h('p', { class: 'hint' }, 'Their rows are gone from the database, but the audit log keeps every change to every row. Recover rebuilds the table as it was when it was dropped: fields, description, indexes and rows, each written back as a new, audited change.'), lost);
      body.append(keptSection, lostSection);

      const meta = (t) => [
        t.rows == null ? null : `${t.rows.toLocaleString('en-NZ')} ${t.rows === 1 ? 'row' : 'rows'}`,
        `${t.fields} ${t.fields === 1 ? 'field' : 'fields'}`,
        `dropped ${ago(t.droppedAt)} by ${t.droppedBy}`,
      ].filter(Boolean).join(' \u00b7 ');

      const item = (t, badge, actions) => h('article', { class: 'bin-item' },
        h('div', { class: 'bin-head' },
          h('span', { class: 'st-icon' }, icon('table', 18)),
          h('div', { class: 'bin-name' }, h('b', { class: 'mono' }, t.table), h('span', { class: 'hint' }, meta(t))),
          badge),
        actions);

      async function draw() {
        const [r, g] = await Promise.all([api('GET', P('/dropped-tables')), api('GET', P('/recoverable-tables'))]);
        if (!r.ok || !g.ok) { kept.replaceChildren(h('div', { class: 'error-text' }, (r.ok ? g : r).data?.message || 'Could not load them.')); return; }
        state.dropped = r.data;

        keptSection.hidden = !r.data.tables.length;
        kept.replaceChildren(...r.data.tables.map((t) => {
          const left = (toDate(t.restorableUntil)?.getTime() ?? 0) - Date.now();
          const hours = Math.max(0, Math.floor(left / 3600000));
          const days = Math.ceil(left / 86400000);
          const leftText = hours >= 48 ? `${days} days left` : hours >= 1 ? `${hours} h left` : 'Under an hour left';
          const actions = h('div', { class: 'bin-actions' });
          const purge = btn('Delete rows now', {
            small: true, kind: 'danger',
            onclick: () => {
              const typed = h('input', { type: 'text', placeholder: t.table, autocomplete: 'off', 'aria-label': `Type ${t.table} to delete its rows now` });
              const yes = btn('Delete rows now', { small: true, kind: 'danger', disabled: true, onclick: async () => {
                yes.disabled = true;
                const d = await api('DELETE', P(`/dropped-tables/${enc(t.id)}?confirm=${enc(typed.value.trim())}`));
                toast(d.ok ? `${t.table}\u2019s rows are deleted. It can still be recovered from the audit log.` : d.data?.message || 'Could not delete it.');
                draw();
                if (d.ok && state.view === 'tables') show();
              } });
              typed.addEventListener('input', () => { yes.disabled = typed.value.trim() !== t.table; });
              actions.replaceChildren(typed, yes, btn('Cancel', { small: true, onclick: () => draw() }));
              typed.focus();
            },
          });
          actions.append(
            btn('Restore', { small: true, kind: 'primary', icon: 'clock-counter-clockwise', onclick: async (e) => {
              e.currentTarget.disabled = true;
              close();
              await restoreDropped(t);
            } }),
            purge);
          return item(t, h('span', { class: `bin-left${hours < 24 ? ' soon' : ''}`, title: `Its rows are deleted on ${fmtTime(t.restorableUntil)}` }, leftText), actions);
        }));

        lostSection.hidden = !g.data.length;
        lost.replaceChildren(...g.data.map((t) => item(t,
          h('span', { class: 'bin-left', title: `Rows deleted ${fmtTime(t.deletedAt)}` }, 'In the audit log'),
          h('div', { class: 'bin-actions' },
            btn('Recover', { small: true, kind: 'primary', icon: 'clock-counter-clockwise', onclick: async (e) => {
              e.currentTarget.disabled = true;
              if (t.nameTaken) { close(); recoverAsDrawer(t); return; }
              const ok = await recoverDropped(t);
              if (ok) close(); else e.currentTarget.disabled = false;
            } }),
            t.nameTaken ? h('span', { class: 'hint' }, `A table named ${t.table} exists now: it comes back under another name.`) : null))));

        if (!r.data.tables.length && !g.data.length) {
          keptSection.hidden = false;
          kept.replaceChildren(h('div', { class: 'hint' }, 'No dropped tables.'));
        }
      }

      kept.append(h('div', { class: 'hint' }, 'Loading\u2026'));
      draw();
    }, true);
  }

  /** Rebuilds a table from the audit log, under its old name or the one given. */
  async function recoverDropped(t, name) {
    const r = await api('POST', P(`/recoverable-tables/${t.id}/recover`), name ? { name } : {});
    if (!r.ok) {
      if (r.status === 409 && r.data?.error === 'exists') { recoverAsDrawer(t); return true; }
      toast(r.data?.message || 'Could not recover it.');
      return false;
    }
    const n = r.data.rows;
    toast(`Recovered ${r.data.table.name}: ${n.toLocaleString('en-NZ')} ${n === 1 ? 'row' : 'rows'}.${r.data.notes?.length ? ` ${r.data.notes[0]}` : ''}`);
    state.tables.schema = r.data.table.name.includes('.') ? r.data.table.name.split('.')[0] : 'public';
    state.tables.collection = r.data.table.name;
    if (state.view === 'tables') show(); else go('tables');
    return true;
  }

  function recoverAsDrawer(t) {
    drawer(`Recover ${t.table}`, `A table named ${t.table} exists now. Recover this one under another name.`, ({ body, foot, close }) => {
      const input = h('input', { id: 'rc-name', type: 'text', value: `${t.table}_recovered`, autocomplete: 'off', spellcheck: 'false' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const go_ = btn('Recover', { kind: 'primary', icon: 'clock-counter-clockwise', onclick: async () => {
        go_.disabled = true;
        const r = await api('POST', P(`/recoverable-tables/${t.id}/recover`), { name: input.value.trim() });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not recover it.'; go_.disabled = false; return; }
        close();
        const n = r.data.rows;
        toast(`Recovered as ${r.data.table.name}: ${n.toLocaleString('en-NZ')} ${n === 1 ? 'row' : 'rows'}.`);
        state.tables.schema = r.data.table.name.includes('.') ? r.data.table.name.split('.')[0] : 'public';
        state.tables.collection = r.data.table.name;
        if (state.view === 'tables') show(); else go('tables');
      } });
      body.append(field('New name', input, 'Lower snake_case, optionally in a schema: orders_2024 or sales.orders.', 'rc-name'), error);
      foot.append(btn('Cancel', { onclick: close }), go_);
    });
  }

  /** Indexes on a table's fields, like CREATE INDEX: filters on those fields stay fast however many rows there are. */
  function indexesDrawer(collection) {
    drawer(`Indexes on ${collection.name}`, 'Index the fields you filter by. Each index makes those filters fast at any size, and costs a little on every write.', ({ body, foot, close }) => {
      const list = h('div', { class: 'stack' });
      const picked = [];
      const chips = h('div', { class: 'chips', role: 'group', 'aria-label': 'Fields to index, in order' });
      const order = h('div', { class: 'hint' }, 'Pick up to four fields. The first one matters most.');
      const error = h('div', { class: 'error-text', role: 'alert' });

      function drawList() {
        const indexes = collection.indexes || [];
        list.replaceChildren(...(indexes.length ? indexes.map((ix) => {
          const actions = h('span');
          actions.append(btn('Remove', {
            small: true, kind: 'danger',
            onclick: () => confirmInline(actions, 'Remove index', async () => {
              const r = await api('DELETE', P(`/collections/${enc(collection.name)}/indexes/${enc(ix.name)}`));
              if (!r.ok) { toast(r.data?.message || 'Could not remove it.'); drawList(); return; }
              collection.indexes = indexes.filter((x) => x.name !== ix.name);
              toast('Index removed.');
              drawList();
            }),
          }));
          return h('div', { class: 'index-row' },
            h('div', null, h('div', { class: 'mono' }, ix.fields.join(', ')), h('div', { class: 'hint mono' }, `${ix.name} · ${fmtTime(ix.createdAt)}`)),
            actions);
        }) : [h('div', { class: 'hint' }, 'No indexes yet. Lookups by id and the newest rows are always fast; filters on other fields scan the table.')]));
      }

      function drawChips() {
        chips.replaceChildren(...collection.fields.map((f) => h('button', {
          type: 'button', class: 'chip', 'aria-pressed': String(picked.includes(f.name)),
          onclick: () => {
            const i = picked.indexOf(f.name);
            if (i >= 0) picked.splice(i, 1);
            else if (picked.length < 4) picked.push(f.name);
            drawChips();
          },
        }, picked.includes(f.name) ? `${picked.indexOf(f.name) + 1}. ${f.name}` : f.name)));
        create.disabled = picked.length === 0;
      }

      const create = btn('Create index', {
        kind: 'primary',
        onclick: async () => {
          error.textContent = '';
          create.disabled = true;
          create.replaceChildren('Building… (large tables take a while)');
          const r = await api('POST', P(`/collections/${enc(collection.name)}/indexes`), { fields: picked });
          create.replaceChildren('Create index');
          if (!r.ok) { error.textContent = r.data?.message || 'Could not create it.'; create.disabled = false; return; }
          collection.indexes = [...(collection.indexes || []).filter((x) => x.name !== r.data.name), r.data];
          picked.length = 0;
          toast(`Indexed ${r.data.fields.join(', ')}.`);
          drawList();
          drawChips();
        },
      });

      drawList();
      drawChips();
      body.append(list, h('div', { class: 'section-title' }, 'New index'), order, chips, error);
      foot.append(btn('Close', { onclick: () => { close(); show(); } }), create);
    });
  }

  function newSchemaDrawer(schemas) {
    drawer('New schema', 'A schema groups related tables inside this project, like sales or hr. Keys can be granted a whole schema.', ({ body, foot, close }) => {
      const name = h('input', { id: 's-name', type: 'text', placeholder: 'e.g. sales' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const submit = btn('Create schema and its first table', {
        kind: 'primary',
        onclick: () => {
          const v = name.value.trim().toLowerCase();
          if (!/^[a-z][a-z0-9_]{0,62}$/.test(v)) { error.textContent = 'Use lowercase letters, digits and underscores, starting with a letter.'; return; }
          if (schemas.includes(v)) { error.textContent = 'That schema exists already.'; return; }
          close();
          state.tables.schema = v;
          state.tables.collection = null;
          show().then(() => newTableDrawer([], v));
        },
      });
      body.append(field('Name', name, 'A schema exists once it holds a table, so you will create its first table next.', 's-name'), error);
      foot.append(btn('Cancel', { onclick: close }), submit);
    });
  }

  /** Change a table after it is made: its name and description, its fields, or drop it. */
  function editTableDrawer(collection) {
    drawer(`Edit ${collection.name}`, 'Changes are checked against the rows first, recorded in the audit log, and carried into silver, indexes and gold tables.', ({ body, foot, close }) => {
      const done = () => { close(); show(); };
      const err = (box, r, fallback) => { box.textContent = r.data?.errors?.join(' ') || r.data?.message || fallback; };

      // Name and description.
      const name = h('input', { id: 'et-name', type: 'text', value: collection.name });
      const desc = h('input', { id: 'et-desc', type: 'text', value: collection.description || '' });
      const tableError = h('div', { class: 'error-text', role: 'alert' });
      const saveTable = btn('Save', { small: true, kind: 'primary', onclick: async () => {
        const change = {};
        if (name.value.trim() !== collection.name) change.name = name.value.trim();
        if (desc.value !== (collection.description || '')) change.description = desc.value;
        if (!Object.keys(change).length) return;
        const r = await api('PATCH', P(`/collections/${enc(collection.name)}`), change);
        if (!r.ok) { err(tableError, r, 'Could not change the table.'); return; }
        toast(change.name ? `Renamed to ${r.data.name}.` : 'Saved.');
        if (change.name && state.tables.collection === collection.name) state.tables.collection = r.data.name;
        done();
      } });

      // Fields: each can be renamed, retyped, made required or optional, given allowed values, or dropped.
      const fieldRows = collection.fields.map((f) => {
        const n = h('input', { type: 'text', value: f.name, 'aria-label': 'Field name' });
        const t = h('select', { 'aria-label': 'Type' }, TYPES.map((x) => h('option', { value: x, selected: x === f.type ? 'selected' : null }, x)));
        const req = h('input', { type: 'checkbox', checked: f.required ? 'checked' : null, 'aria-label': 'Required' });
        const vals = h('input', { type: 'text', value: (f.values || []).join(', '), placeholder: 'Allowed values (optional)', 'aria-label': 'Allowed values' });
        const rowError = h('div', { class: 'error-text', role: 'alert' });
        const actions = h('div', { class: 'row-gap' });
        actions.append(
          btn('Save', { small: true, onclick: async () => {
            const change = {};
            if (n.value.trim() !== f.name) change.name = n.value.trim();
            if (t.value !== f.type) change.type = t.value;
            if (req.checked !== !!f.required) change.required = req.checked;
            const v = vals.value.split(',').map((x) => x.trim()).filter(Boolean);
            if (v.join(',') !== (f.values || []).join(',')) { if (v.length) change.values = v; else change.clearValues = true; }
            if (!Object.keys(change).length) return;
            const r = await api('PATCH', P(`/collections/${enc(collection.name)}/fields/${enc(f.name)}`), change);
            if (!r.ok) { err(rowError, r, 'Could not change the field.'); return; }
            toast(`Changed ${f.name}.`);
            done();
          } }),
          btn('Drop', { small: true, kind: 'danger', onclick: () => confirmInline(actions, `Drop ${f.name}`, async () => {
            const r = await api('DELETE', P(`/collections/${enc(collection.name)}/fields/${enc(f.name)}`));
            if (!r.ok) { err(rowError, r, 'Could not drop the field.'); return; }
            toast(`Dropped ${f.name}; its old values stay in each row's history.`);
            done();
          }) }));
        return h('div', { class: 'column-row' },
          h('div', { class: 'column-main' }, n, t),
          h('div', { class: 'column-extra' }, h('label', { class: 'hint' }, req, ' required'), vals, actions),
          f.references ? h('div', { class: 'hint' }, `Links to ${f.references}`) : null, rowError);
      });

      // A new field.
      const nn = h('input', { type: 'text', placeholder: 'new_field', 'aria-label': 'New field name' });
      const nd = h('input', { type: 'number', min: 1, placeholder: 'Dimensions', 'aria-label': 'Dimensions', hidden: true });
      const ne = h('input', { type: 'text', placeholder: 'Embed from, e.g. title, body', 'aria-label': 'Embed from', hidden: true });
      const nt = h('select', { 'aria-label': 'New field type', onchange: () => { nd.hidden = ne.hidden = nt.value !== 'vector'; } }, TYPES.map((x) => h('option', { value: x }, x)));
      const addError = h('div', { class: 'error-text', role: 'alert' });
      const add = btn('Add field', { small: true, icon: 'plus', onclick: async () => {
        if (!nn.value.trim()) { addError.textContent = 'Name the field.'; return; }
        const r = await api('POST', P(`/collections/${enc(collection.name)}/fields`), {
          name: nn.value.trim(), type: nt.value,
          dimensions: nt.value === 'vector' ? Number(nd.value) || undefined : undefined,
          embedFrom: nt.value === 'vector' && ne.value.trim() ? ne.value.split(',').map((x) => x.trim()).filter(Boolean) : undefined,
        });
        if (!r.ok) { err(addError, r, 'Could not add the field.'); return; }
        toast(`Added ${nn.value.trim()}.`);
        done();
      } });

      // Dropping the table: type its name.
      const confirmName = h('input', { id: 'et-drop', type: 'text', placeholder: collection.name });
      const dropError = h('div', { class: 'error-text', role: 'alert' });
      const drop = btn('Drop table', { kind: 'danger', small: true, onclick: async () => {
        const r = await api('DELETE', P(`/collections/${enc(collection.name)}?confirm=${enc(confirmName.value.trim())}`));
        if (!r.ok) { err(dropError, r, 'Could not drop the table.'); return; }
        toast(`Dropped ${collection.name}.`);
        state.tables.collection = null;
        done();
      } });

      body.append(
        field('Table name', name, 'Renaming moves its rows, and its references, grants, webhooks and gold tables follow.', 'et-name'),
        field('Description', desc, null, 'et-desc'), h('div', { class: 'row-gap' }, saveTable), tableError,
        h('div', { class: 'section-title' }, 'Fields'),
        h('div', { class: 'columns' }, fieldRows),
        h('div', { class: 'column-row' }, h('div', { class: 'column-main' }, nn, nt), h('div', { class: 'column-extra' }, nd, ne, add)), addError,
        h('div', { class: 'section-title' }, 'Drop this table'),
        h('p', { class: 'hint' }, 'Deletes its rows (their history stays in the audit log). Type the table\u2019s name to confirm.'),
        h('div', { class: 'row-gap' }, confirmName, drop), dropError);
      foot.append(btn('Close', { onclick: close }));
    }, true);
  }

  // ---------------------------------------------------------------- Project settings

  async function viewSettings(main) {
    const el = page(main);
    const project = state.me.project;
    el.append(pageHead('Settings', 'This project\u2019s name, and deleting it.'));
    const name = h('input', { id: 'ps-name', type: 'text', value: project.name });
    const nameError = h('div', { class: 'error-text', role: 'alert' });
    const confirmName = h('input', { id: 'ps-confirm', type: 'text', placeholder: project.name });
    const deleteError = h('div', { class: 'error-text', role: 'alert' });
    el.append(
      h('article', { class: 'card pad' },
        field('Project name', name, null, 'ps-name'),
        h('div', { class: 'row-gap' }, btn('Rename', { kind: 'primary', small: true, onclick: async () => {
          const r = await api('PATCH', P(''), { name: name.value.trim() });
          if (!r.ok) { nameError.textContent = r.data?.message || 'Could not rename it.'; return; }
          toast('Renamed.');
          location.reload();
        } })), nameError),
      h('div', { class: 'section-title' }, 'Delete this project'),
      h('article', { class: 'card pad' },
        h('p', { class: 'hint' }, 'Deletes everything for good: tables, rows, the audit log, keys, files, silver, gold and the lake. It cannot be undone. Type the project\u2019s name to confirm.'),
        h('div', { class: 'row-gap' }, confirmName, btn('Delete project', { kind: 'danger', small: true, onclick: async () => {
          const r = await api('DELETE', `${P('')}?confirm=${enc(confirmName.value)}`);
          if (!r.ok) { deleteError.textContent = r.data?.message || 'Could not delete it.'; return; }
          toast('Deleted.');
          location.href = '/app';
        } })), deleteError));
  }

  function newTableDrawer(existing, schema = 'public') {
    const prefix = schema === 'public' ? '' : `${schema}.`;
    drawer('New table', `In schema ${schema}. Tables are typed: every row is checked against these columns.`, ({ body, foot, close }) => {
      const name = h('input', { id: 't-name', type: 'text', placeholder: 'e.g. inspections' });
      const desc = h('input', { id: 't-desc', type: 'text', placeholder: 'What this table holds (optional)' });
      const columns = [];
      const colList = h('div', { class: 'columns' });
      const error = h('div', { class: 'error-text', role: 'alert' });

      function addColumn(preset) {
        const col = { name: h('input', { type: 'text', placeholder: 'column_name', 'aria-label': 'Column name', value: preset?.name || '' }), type: preset?.type || 'string', required: false };
        col.values = h('input', { type: 'text', placeholder: 'Allowed values, comma separated (optional)', 'aria-label': 'Allowed values' });
        col.dims = h('input', { type: 'number', min: 1, placeholder: 'Dimensions, e.g. 1536', 'aria-label': 'Dimensions', hidden: true });
        col.embedFrom = h('input', { type: 'text', placeholder: 'Embed from fields, e.g. title, body (optional)', 'aria-label': 'Embed from', hidden: true });
        const typePicker = picker({
          options: TYPES.map((t) => ({ value: t, label: t })), value: col.type, label: 'Column type',
          onChange: (t) => { col.type = t; col.values.hidden = t !== 'string'; col.dims.hidden = col.embedFrom.hidden = t !== 'vector'; },
        });
        const req = toggle('Required', false, (v) => { col.required = v; });
        const links = picker({
          options: [{ value: '', label: 'Links to: nothing' }, ...existing.map((c) => ({ value: c.name, label: `Links to ${c.name}`, hint: 'reference' }))],
          value: '', label: 'Links to another table',
          onChange: (v) => { col.references = v || null; },
        });
        links.classList.add('links-picker');
        const row = h('div', { class: 'column-row' },
          h('div', { class: 'column-main' }, col.name, typePicker, iconBtn('x', 'Remove column', () => { row.remove(); columns.splice(columns.indexOf(col), 1); })),
          h('div', { class: 'column-extra' }, req, existing.length ? links : null, col.values, col.dims, col.embedFrom));
        columns.push(col);
        colList.append(row);
        return col;
      }
      addColumn();

      const submit = btn('Create table', {
        kind: 'primary',
        onclick: async () => {
          error.textContent = '';
          const fields = columns.filter((c) => c.name.value.trim()).map((c) => ({
            name: c.name.value.trim(),
            type: c.type,
            required: c.required || undefined,
            values: c.type === 'string' && c.values.value.trim() ? c.values.value.split(',').map((v) => v.trim()).filter(Boolean) : undefined,
            references: c.references || undefined,
            dimensions: c.type === 'vector' ? Number(c.dims.value) || undefined : undefined,
            embedFrom: c.type === 'vector' && c.embedFrom.value.trim() ? c.embedFrom.value.split(',').map((v) => v.trim()).filter(Boolean) : undefined,
          }));
          if (!name.value.trim()) { error.textContent = 'Name the table.'; name.focus(); return; }
          const fullName = prefix + name.value.trim();
          if (existing.some((c) => c.name === fullName)) { error.textContent = 'A table with that name exists.'; return; }
          if (fields.length === 0) { error.textContent = 'Add at least one column.'; return; }
          submit.disabled = true;
          const res = await api('POST', P('/collections'), { name: fullName, description: desc.value.trim() || undefined, fields });
          submit.disabled = false;
          if (!res.ok) { error.textContent = res.data?.errors?.join(' ') || res.data?.message || 'Could not create the table.'; return; }
          toast(`Created ${res.data.name}.`);
          state.tables.collection = res.data.name;
          state.tables.schema = schema;
          close();
          show();
        },
      });

      body.append(
        field('Name', prefix ? h('div', { class: 'prefixed' }, h('span', { class: 'prefix mono' }, prefix), name) : name,
          'Lowercase letters, digits and underscores.', 't-name'),
        field('Description', desc, null, 't-desc'),
        h('div', { class: 'section-title' }, 'Columns', btn('Add column', { small: true, icon: 'plus', onclick: () => addColumn().name.focus() })),
        h('div', { class: 'hint', style: 'margin-bottom:8px' }, 'Every row also gets an id, a version and an updated time.'),
        colList, error);
      foot.append(btn('Cancel', { onclick: close }), submit);
    }, true);
  }

  function describeAction(action) {
    return {
      'record.created': 'Created',
      'record.updated': 'Updated',
      'record.deleted': 'Deleted',
      'proposal.created': 'Proposed',
      'proposal.approved': 'Approved',
      'proposal.rejected': 'Rejected',
      'proposal.withdrawn': 'Withdrawn',
      'proposal.conflicted': 'Could not apply',
    }[action] || action;
  }

  // ---------------------------------------------------------------- Approvals

  async function viewApprovals(main, current) {
    const el = page(main);
    const status = state.approvals.status;
    el.append(pageHead('Approvals',
      'Changes and handoffs agents have asked for. Nothing here takes effect until you approve it.',
      seg(['pending', 'applied', 'rejected', 'conflicted'], status, (s) => { state.approvals.status = s; show(); }, 'Status')));

    const list = h('div', { class: 'stack' }, loading());
    el.append(list);

    const [res, hand] = await Promise.all([
      api('GET', P(`/proposals?status=${enc(status)}`)),
      status === 'pending' ? api('GET', P('/handoffs?status=pending')) : Promise.resolve({ data: [] }),
    ]);
    if (!current()) return;
    const proposals = (res.data || []).slice().reverse();
    const handoffs = hand.data || [];

    if (proposals.length === 0 && handoffs.length === 0) {
      list.replaceChildren(status === 'pending'
        ? empty('Nothing waiting for you', 'When an agent proposes a change or asks to hand work to another agent, it appears here.')
        : empty(`No ${status} changes`, 'Changes move here once they are decided.'));
      return;
    }

    const cards = await Promise.all(proposals.map(proposalCard));
    if (!current()) return;
    list.replaceChildren(...handoffs.map(handoffCard), ...cards);
  }

  /** Messages an agent asked to publish to a topic: what they are, and who asked. */
  function publishCard(p) {
    const topic = p.data?.topic || p.collection.replace(/^topic:/, '');
    const messages = p.data?.messages || [];
    const card = h('article', { class: 'card proposal' },
      h('div', { class: 'proposal-head' },
        icon('waves', 16),
        h('span', { class: 'proposal-title' }, `Publish to ${topic}`),
        pill(plural(messages.length, 'message'), 'neutral'), pill(p.status)),
      h('div', { class: 'proposal-meta' },
        'Proposed by ', h('strong', null, p.proposedByName), ' · ', h('span', { title: fmtTime(p.createdAt) }, ago(p.createdAt))),
      p.reason ? h('p', { class: 'reason' }, p.reason) : null,
      h('div', { class: 'stack' }, messages.slice(0, 20).map((m) => h('div', { class: 'handoff-msg' },
        h('div', { class: 'hint mono' }, `partition ${m.partition}${m.key != null ? ` · key ${m.key}` : ''}`),
        h('pre', { class: 'json' }, m.value === undefined || m.value === null ? (m.valueBase64 ? `${m.valueBase64.length} base64 characters` : 'null') : JSON.stringify(m.value, null, 2))))),
      messages.length > 20 ? h('div', { class: 'hint' }, `and ${messages.length - 20} more`) : null);
    if (p.status === 'pending') {
      card.append(decisionActions(`/proposals/${enc(p.id)}`, (action, res) => {
        if (action === 'approve' && res.ok) return `Published ${plural(messages.length, 'message')} to ${topic}.`;
        if (action === 'approve' && res.status === 409) return `Not published: ${topic} no longer exists.`;
        return null;
      }));
    } else {
      card.append(h('div', { class: 'decided' },
        `${p.status === 'rejected' ? 'Rejected' : p.status === 'applied' ? 'Published' : 'Could not publish'} by ${p.decidedBy || '—'}, ${fmtTime(p.decidedAt)}`,
        p.decisionNote ? h('div', null, `\u201c${p.decisionNote}\u201d`) : null));
    }

    return card;
  }

  async function proposalCard(p) {
    if (p.operation === 'publish') return publishCard(p);
    let currentRecord = null;
    if (p.status === 'pending' && p.operation !== 'create') {
      const res = await api('GET', P(`/collections/${enc(p.collection)}/records/${enc(p.recordId)}`));
      currentRecord = res.ok ? res.data : null;
    }

    const verb = { create: 'Insert into', update: 'Update', delete: 'Delete from' }[p.operation] || p.operation;
    const card = h('article', { class: 'card proposal' },
      h('div', { class: 'proposal-head' },
        h('span', { class: 'proposal-title' }, `${verb} ${p.collection}`),
        h('span', { class: 'mono hint', title: p.recordId }, shortId(p.recordId)),
        pill(p.status)),
      h('div', { class: 'proposal-meta' },
        'Proposed by ', h('strong', null, p.proposedByName), ' · ', h('span', { title: fmtTime(p.createdAt) }, ago(p.createdAt))),
      p.reason ? h('p', { class: 'reason' }, p.reason) : null,
      diffTable(p, currentRecord));

    if (p.status === 'pending') {
      const stale = p.operation !== 'create' && (!currentRecord || currentRecord.deleted
        || (p.baseVersion != null && currentRecord.version !== p.baseVersion));
      if (stale) {
        card.append(h('div', { class: 'warning' }, !currentRecord || currentRecord.deleted
          ? 'This row no longer exists. Approving will not apply anything.'
          : `This row has changed since the agent proposed this (version ${p.baseVersion} → ${currentRecord.version}). Approving will not apply it; reject it and let the agent re-propose.`));
      }
      card.append(decisionActions(`/proposals/${enc(p.id)}`, (action, res) => {
        if (action === 'approve' && res.ok) return `Approved. The row is now at version ${res.data.record.version}.`;
        if (action === 'approve' && res.status === 409 && res.data?.proposal) return 'Not applied: the row changed after the agent proposed this. It is under Conflicted.';
        return null;
      }));
    } else {
      card.append(h('div', { class: 'decided' },
        `${p.status === 'rejected' ? 'Rejected' : p.status === 'applied' ? 'Approved' : 'Could not apply'} by ${p.decidedBy || '—'}, ${fmtTime(p.decidedAt)}`,
        p.decisionNote ? h('div', null, `“${p.decisionNote}”`) : null));
    }

    return card;
  }

  function handoffCard(hf) {
    const parts = hf.message?.parts || [];
    return h('article', { class: 'card proposal' },
      h('div', { class: 'proposal-head' },
        icon('robot', 16),
        h('span', { class: 'proposal-title' }, `Hand off to ${hf.agent}`),
        pill('handoff', 'neutral'), pill(hf.status)),
      h('div', { class: 'proposal-meta' },
        'Asked by ', h('strong', null, hf.requestedByName), ' · ', h('span', { title: fmtTime(hf.createdAt) }, ago(hf.createdAt))),
      hf.reason ? h('p', { class: 'reason' }, hf.reason) : null,
      h('div', { class: 'handoff-msg' },
        h('div', { class: 'hint' }, `What ${hf.agent} will receive:`),
        parts.map((part) => part.kind === 'text'
          ? h('p', null, part.text)
          : h('pre', { class: 'json' }, JSON.stringify(part.data, null, 2)))),
      decisionActions(`/handoffs/${enc(hf.id)}`, (action, res) => {
        if (action === 'approve' && res.ok) return res.data.status === 'sent' ? `Sent to ${hf.agent}.` : `Approved, but sending failed: ${res.data.error}`;
        return null;
      }));
  }

  function decisionActions(path, describe) {
    const note = h('textarea', { rows: 1, placeholder: 'Note (optional)', 'aria-label': 'Decision note' });
    const approve = btn('Approve', { kind: 'approve' });
    const reject = btn('Reject', { kind: 'danger' });

    async function decide(action) {
      approve.disabled = true;
      reject.disabled = true;
      const body = note.value.trim() ? { note: note.value.trim() } : {};
      const res = await api('POST', P(`${path}/${action}`), body);
      toast(describe(action, res) || (res.ok ? (action === 'approve' ? 'Approved.' : 'Rejected.') : res.data?.message || `Could not ${action}.`));
      await refreshCount();
      show();
    }

    approve.addEventListener('click', () => decide('approve'));
    reject.addEventListener('click', () => decide('reject'));
    return h('div', { class: 'actions' }, note, approve, reject);
  }

  function diffTable(p, currentRecord) {
    const now = (currentRecord && !currentRecord.deleted && currentRecord.data) || {};
    let rows;
    if (p.operation === 'delete') {
      rows = Object.entries(now).map(([k, v]) => [k, h('span', { class: 'old' }, fmtValue(v)), h('span', { class: 'same' }, '—')]);
    } else {
      rows = Object.entries(p.data || {}).map(([k, v]) => {
        const before = p.operation === 'create' ? undefined : now[k];
        const changed = JSON.stringify(before) !== JSON.stringify(v);
        return [k,
          before === undefined ? h('span', { class: 'same' }, '—') : h('span', { class: changed ? 'old' : 'same' }, fmtValue(before)),
          v === null ? h('span', { class: 'old' }, 'removed') : h('span', { class: changed ? 'new' : 'same' }, fmtValue(v))];
      });
    }

    if (rows.length === 0) return null;

    if (p.status !== 'pending') {
      return h('div', { class: 'diff table-wrap' },
        h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'Column'), h('th', null, p.operation === 'delete' ? 'Value' : 'Proposed'))),
          h('tbody', null, rows.map(([k, a, b]) => h('tr', null, h('td', null, k), h('td', null, p.operation === 'delete' ? a : b))))));
    }

    return h('div', { class: 'diff table-wrap' },
      h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'Column'), h('th', null, 'Now'), h('th', null, 'Proposed'))),
        h('tbody', null, rows.map(([k, a, b]) => h('tr', null, h('td', null, k), h('td', null, a), h('td', null, b))))));
  }

  // ---------------------------------------------------------------- Storage

  async function viewStorage(main, current) {
    const s = state.storage;
    const res = await api('GET', P('/buckets'));
    if (!current()) return;
    const buckets = res.data || [];
    const { list, content } = split(main, 'Storage', access().manage ? iconBtn('plus', 'New bucket', () => newBucketDrawer()) : null);

    if (buckets.length === 0) {
      list.append(h('div', { class: 'hint sub-empty' }, 'No buckets yet.'));
      content.append(h('div', { class: 'page' }, empty('No buckets yet',
        'Buckets hold files: photos, reports, documents. Files stay in this project\'s region and every upload is audited.',
        access().manage ? btn('New bucket', { kind: 'primary', icon: 'plus', onclick: () => newBucketDrawer() }) : null)));
      return;
    }

    if (!buckets.some((b) => b.name === s.bucket)) s.bucket = buckets[0].name;
    const bucket = buckets.find((b) => b.name === s.bucket);
    list.append(...buckets.map((b) => subItem(b.name, b.name === bucket.name, () => { s.bucket = b.name; show(); }, b.public ? 'public' : null)));

    const filesRes = await api('GET', P(`/buckets/${enc(bucket.name)}/files`));
    if (!current()) return;
    const files = filesRes.data || [];

    const fileInput = h('input', { type: 'file', multiple: true, hidden: true, 'aria-label': 'Choose files to upload' });
    fileInput.addEventListener('change', async () => {
      const chosen = [...fileInput.files];
      if (!chosen.length) return;
      let ok = 0;
      for (const f of chosen) {
        toast(`Uploading ${f.name}…`);
        const r = await api('PUT', P(`/buckets/${enc(bucket.name)}/files/${encPath(f.name)}`), undefined,
          { body: f, type: f.type || 'application/octet-stream' });
        if (r.ok) ok++;
        else toast(`${f.name}: ${r.data?.message || 'upload failed'}`);
      }
      if (ok) toast(`Uploaded ${plural(ok, 'file')}.`);
      show();
    });

    const tbody = h('tbody', null, files.map((f) => fileRow(bucket, f)));
    if (files.length === 0) tbody.append(h('tr', null, h('td', { colspan: '5', class: 'hint empty-row' }, 'This bucket is empty. Upload a file to get started.')));

    const delBucket = h('span');
    if (access().manage) delBucket.append(btn('Delete bucket', {
      small: true, kind: 'danger', icon: 'trash', disabled: files.length > 0, title: files.length ? 'Delete its files first' : null,
      onclick: () => confirmInline(delBucket, 'Delete bucket', async () => {
        const r = await api('DELETE', P(`/buckets/${enc(bucket.name)}`));
        toast(r.ok ? `Deleted ${bucket.name}.` : r.data?.message || 'Could not delete.');
        show();
      }),
    }));

    content.append(
      h('div', { class: 'grid-toolbar' },
        h('div', { class: 'grid-title' }, h('h1', null, bucket.name), pill(bucket.public ? 'public' : 'private', bucket.public ? 'pending' : 'neutral')),
        h('span', { class: 'hint nowrap' }, `${plural(files.length, 'file')} · ${fmtBytes(bucket.bytes)} · up to ${fmtBytes(bucket.maxBytes)} each`
          + (bucket.allowedTypes.length ? ` · ${bucket.allowedTypes.join(', ')}` : '')),
        h('div', { class: 'spacer' }),
        delBucket,
        fileInput,
        canWrite(`bucket:${bucket.name}`) && !needsApproval(`bucket:${bucket.name}`)
          ? btn('Upload files', { kind: 'primary', small: true, icon: 'upload-simple', onclick: () => fileInput.click() })
          : pill('read only', 'neutral')),
      h('div', { class: 'grid-wrap' }, h('table', { class: 'grid files' },
        h('thead', null, h('tr', null, h('th', null, 'Name'), h('th', null, 'Size'), h('th', { class: 'hide-phone' }, 'Type'),
          h('th', { class: 'hide-phone' }, 'Updated'), h('th', null, ''))),
        tbody)));
  }

  function fileRow(bucket, f) {
    const actions = h('td', { class: 'row-actions' });
    function idle() {
      const mayDelete = canDelete(`bucket:${bucket.name}`) && !needsApproval(`bucket:${bucket.name}`);
      actions.replaceChildren(...[
        iconBtn('download-simple', `Download ${f.path}`, () => download(bucket, f)),
        iconBtn('link', `Copy a link to ${f.path}`, () => shareLink(bucket, f)),
        mayDelete ? iconBtn('trash', `Delete ${f.path}`, () => confirmInline(actions, 'Delete', async () => {
          const r = await api('DELETE', P(`/buckets/${enc(bucket.name)}/files/${encPath(f.path)}`));
          toast(r.ok ? `Deleted ${f.path}.` : r.data?.message || 'Could not delete.');
          show();
        })) : null,
      ].filter(Boolean));
    }
    idle();
    return h('tr', null,
      h('td', { class: 'cell' }, h('span', { class: 'file-name', title: f.path }, f.path), f.version > 1 ? h('span', { class: 'hint' }, ` v${f.version}`) : null),
      h('td', { class: 'num nowrap' }, fmtBytes(f.size)),
      h('td', { class: 'hide-phone hint cell' }, f.contentType),
      h('td', { class: 'hide-phone hint nowrap', title: `by ${f.updatedBy}` }, ago(f.updatedAt)),
      actions);
  }

  async function download(bucket, f) {
    const res = await fetch(P(`/buckets/${enc(bucket.name)}/files/${encPath(f.path)}`), { headers: authHeaders() });
    if (!res.ok) { toast('Could not download.'); return; }
    const url = URL.createObjectURL(await res.blob());
    const a = h('a', { href: url, download: f.path.split('/').pop() });
    document.body.append(a);
    a.click();
    a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 10000);
  }

  async function shareLink(bucket, f) {
    if (bucket.public) {
      await copyText(`${location.origin}/storage/v1/public/${enc(state.me.project.id)}/${enc(bucket.name)}/${encPath(f.path)}`, 'Public link copied.');
      return;
    }
    const r = await api('POST', P(`/buckets/${enc(bucket.name)}/sign`), { path: f.path, expiresIn: 3600 });
    if (!r.ok) { toast(r.data?.message || 'Could not make a link.'); return; }
    await copyText(r.data.url, 'Link copied. It works for one hour.');
  }

  function newBucketDrawer() {
    drawer('New bucket', 'A bucket is a folder of files with its own access rules.', ({ body, foot, close }) => {
      const name = h('input', { id: 'b-name', type: 'text', placeholder: 'e.g. site-photos' });
      let isPublic = false;
      const max = h('input', { id: 'b-max', type: 'text', inputmode: 'numeric', value: '50' });
      const types = h('input', { id: 'b-types', type: 'text', placeholder: 'e.g. image/*, application/pdf (optional)' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const submit = btn('Create bucket', {
        kind: 'primary',
        onclick: async () => {
          const mb = Number(max.value);
          if (!name.value.trim()) { error.textContent = 'Name the bucket.'; name.focus(); return; }
          if (!(mb > 0)) { error.textContent = 'Set a size limit in MB.'; return; }
          submit.disabled = true;
          const r = await api('POST', P('/buckets'), {
            name: name.value.trim(), public: isPublic, maxBytes: Math.round(mb * 1024 * 1024),
            allowedTypes: types.value.split(',').map((t) => t.trim()).filter(Boolean),
          });
          submit.disabled = false;
          if (!r.ok) { error.textContent = r.data?.message || 'Could not create the bucket.'; return; }
          toast(`Created ${r.data.name}.`);
          state.storage.bucket = r.data.name;
          close();
          show();
        },
      });
      body.append(
        field('Name', name, 'Lowercase letters, digits and dashes.', 'b-name'),
        h('div', { class: 'group' }, toggle('Public bucket', false, (v) => { isPublic = v; },
          'Anyone with a file\'s link can download it. Leave off for anything private; you can still share signed links that expire.')),
        field('Largest file (MB)', max, null, 'b-max'),
        field('Allowed file types', types, 'Leave empty to allow any type.', 'b-types'),
        error);
      foot.append(btn('Cancel', { onclick: close }), submit);
    });
  }

  // ---------------------------------------------------------------- Realtime

  async function viewRealtime(main, current) {
    const el = page(main);
    el.append(pageHead('Realtime', 'Live row changes, broadcast messages and presence over one stream. Use this inspector to watch them.'));

    const channel = h('input', { id: 'rt-channel', type: 'text', value: 'room-1' });
    const log = h('ol', { class: 'event-log', 'aria-live': 'polite' });
    const members = h('ul', { class: 'members' }, h('li', { class: 'hint' }, 'Not listening.'));
    const status = h('span', { class: 'status-dot off' }, 'Stopped');
    let controller = null;
    let count = 0;

    function addEvent(type, data) {
      count++;
      const when = new Date().toLocaleTimeString('en-NZ');
      let summary = '';
      if (type === 'change') summary = `${data.collection} / ${shortId(data.id)} → ${data.deleted ? 'deleted' : `v${data.version}`} by ${data.updatedBy}`;
      else if (type === 'broadcast') summary = `${data.channel} · ${data.event} from ${data.from}`;
      else if (type === 'presence') summary = `${data.member?.name} ${data.event === 'join' ? 'joined' : 'left'} ${data.channel}`;
      else if (type === 'ready') summary = `Connected at #${data.cursor}`;
      else summary = JSON.stringify(data);
      const details = h('details', null, h('summary', null, pill(type, type === 'change' ? 'applied' : type === 'broadcast' ? 'agent' : 'neutral'), h('span', { class: 'ev-sum' }, summary), h('span', { class: 'hint ev-time' }, when)),
        h('pre', { class: 'json' }, JSON.stringify(data, null, 2)));
      log.prepend(h('li', null, details));
      while (log.children.length > 200) log.lastChild.remove();
    }

    function setMembers(list) {
      members.replaceChildren(...(list.length ? list.map((m) => h('li', null, h('span', { class: 'presence-dot' }), m.name, h('span', { class: 'hint mono' }, ` ${shortId(m.connectionId)}`)))
        : [h('li', { class: 'hint' }, 'Nobody else here.')]));
    }

    async function start() {
      stop();
      controller = new AbortController();
      const ch = channel.value.trim() || 'room-1';
      status.className = 'status-dot on';
      status.textContent = `Listening on ${ch}`;
      toggleBtn.replaceChildren(icon('stop', 16), 'Stop');
      try {
        const res = await fetch(P(`/realtime?channels=${enc(ch)}&presence=${enc(JSON.stringify({ via: 'studio' }))}`), {
          headers: authHeaders(), signal: controller.signal,
        });
        if (!res.ok) throw new Error(`HTTP ${res.status}`);
        const reader = res.body.pipeThrough(new TextDecoderStream()).getReader();
        let buffer = '';
        for (;;) {
          const { value, done } = await reader.read();
          if (done) break;
          buffer += value;
          let cut;
          while ((cut = buffer.indexOf('\n\n')) >= 0) {
            const chunk = buffer.slice(0, cut);
            buffer = buffer.slice(cut + 2);
            let event = 'message';
            const data = [];
            for (const line of chunk.split('\n')) {
              if (line.startsWith('event: ')) event = line.slice(7);
              else if (line.startsWith('data: ')) data.push(line.slice(6));
            }
            if (!data.length) continue;
            const parsed = JSON.parse(data.join('\n'));
            if (event === 'presence') setMembers(parsed.members || []);
            if (event !== 'cursor') addEvent(event, parsed);
          }
        }
      } catch (e) {
        if (e.name !== 'AbortError') toast(`Realtime stopped: ${e.message}`);
      }
      if (controller && !controller.signal.aborted) stop();
    }

    function stop() {
      if (controller) controller.abort();
      controller = null;
      status.className = 'status-dot off';
      status.textContent = 'Stopped';
      toggleBtn.replaceChildren(icon('broadcast', 16), 'Start listening');
      members.replaceChildren(h('li', { class: 'hint' }, 'Not listening.'));
    }

    const toggleBtn = btn('Start listening', { kind: 'primary', icon: 'broadcast', onclick: () => (controller ? stop() : start()) });
    state.cleanups.push(stop);

    const evName = h('input', { id: 'bc-event', type: 'text', value: 'hello' });
    const payload = h('textarea', { id: 'bc-payload', rows: 3, class: 'mono' }, '{ "message": "Hi from the studio" }');
    const sendBtn = btn('Send broadcast', {
      onclick: async () => {
        let body;
        try { body = payload.value.trim() ? JSON.parse(payload.value) : null; } catch { toast('The payload is not valid JSON.'); return; }
        const r = await api('POST', P('/realtime/broadcast'), { channel: channel.value.trim() || 'room-1', event: evName.value.trim() || 'message', payload: body });
        toast(r.ok ? `Delivered to ${plural(r.data.delivered, 'listener')}.` : r.data?.message || 'Could not send.');
      },
    });

    el.append(h('div', { class: 'realtime-grid' },
      h('div', { class: 'card' },
        h('div', { class: 'grid-toolbar' },
          h('label', { class: 'inline-label', for: 'rt-channel' }, 'Channel'), channel, toggleBtn, status,
          h('div', { class: 'spacer' }),
          btn('Clear', { small: true, onclick: () => { log.replaceChildren(); count = 0; } })),
        h('div', { class: 'log-wrap' }, log,
          h('div', { class: 'hint log-empty' }, 'Start listening, then change a row in the table editor, or send a broadcast. Events show up here.'))),
      h('div', { class: 'stack' },
        h('div', { class: 'card pad' }, h('h3', null, 'Who is here'), h('p', { class: 'hint' }, 'Presence on this channel.'), members),
        h('div', { class: 'card pad' }, h('h3', null, 'Broadcast'),
          h('p', { class: 'hint' }, 'Send a message to everyone listening on the channel. Not stored.'),
          field('Event', evName, null, 'bc-event'),
          field('Payload (JSON)', payload, null, 'bc-payload'),
          sendBtn),
        h('div', { class: 'card pad' }, h('h3', null, 'From code'),
          codeBlock(`curl -N "${location.origin}${P('/realtime?channels=room-1')}" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`, 'Subscribe')))));
    void current;
  }

  // ---------------------------------------------------------------- Agents (A2A)

  async function viewAgents(main, current) {
    const el = page(main);
    const tab = state.agents.tab;
    el.append(pageHead('Agents', 'Agent2Agent: other agents call this project, and agents here hand work to other agents, with approval.',
      seg([
        { value: 'card', label: 'This project' },
        { value: 'connected', label: 'Connected agents' },
        { value: 'handoffs', label: 'Handoffs' },
        { value: 'tasks', label: 'Incoming tasks' },
      ], tab, (t) => { state.agents.tab = t; show(); }, 'Agents section')));
    const body = h('div', null, loading());
    el.append(body);

    if (tab === 'card') {
      const ov = await api('GET', P('/overview'));
      const card = await fetch(ov.data.endpoints.agentCard.replace(location.origin, '')).then((r) => r.json());
      if (!current()) return;
      body.replaceChildren(h('div', { class: 'two-col' },
        h('div', { class: 'card pad' },
          h('h3', null, 'This project as an A2A agent'),
          h('p', { class: 'hint' }, 'Other agents find this project from its agent card and send it tasks over JSON-RPC with an agent key. Each task runs one skill with that key\'s grants; writes that need approval wait here for you.'),
          copyField('Agent card', ov.data.endpoints.agentCard),
          copyField('JSON-RPC endpoint', ov.data.endpoints.a2a),
          codeBlock(JSON.stringify({
            jsonrpc: '2.0', id: 1, method: 'message/send',
            params: { message: { kind: 'message', role: 'user', messageId: 'm1', parts: [{ kind: 'data', data: { skill: 'list_collections', input: {} } }] } },
          }, null, 2), 'Example request')),
        h('div', { class: 'card pad' },
          h('h3', null, `Skills (${card.skills.length})`),
          h('ul', { class: 'skills' }, card.skills.map((sk) => h('li', null,
            h('div', null, h('code', null, sk.id), ' ', pill(sk.tags.includes('write') ? 'write' : 'read', sk.tags.includes('write') ? 'pending' : 'neutral')),
            h('div', { class: 'hint' }, sk.description)))))));
      return;
    }

    if (tab === 'connected') {
      const res = await api('GET', P('/agents'));
      if (!current()) return;
      const agents = res.data || [];
      body.replaceChildren(
        h('div', { class: 'toolbar-row' }, btn('Connect an agent', { kind: 'primary', icon: 'plus', onclick: connectAgentDrawer })),
        agents.length === 0
          ? empty('No agents connected', 'Connect another A2A agent so agents here can hand it work. Each handoff is audited, and waits for your approval unless you turn that off.')
          : h('div', { class: 'stack' }, agents.map((a) => {
            const actions = h('div', { class: 'row-gap' });
            actions.append(btn('Remove', {
              small: true, kind: 'danger',
              onclick: () => confirmInline(actions, 'Remove agent', async () => {
                const r = await api('DELETE', P(`/agents/${enc(a.id)}`));
                toast(r.ok ? `Removed ${a.name}.` : r.data?.message || 'Could not remove.');
                show();
              }),
            }));
            return h('article', { class: 'card pad' },
              h('div', { class: 'proposal-head' }, icon('robot', 16), h('span', { class: 'proposal-title' }, a.name),
                pill(a.requireApproval ? 'needs approval' : 'sends directly', a.requireApproval ? 'pending' : 'neutral'),
                h('div', { class: 'spacer' }), actions),
              h('div', { class: 'mono hint' }, a.url),
              a.description ? h('p', null, a.description) : null,
              a.skills.length ? h('div', { class: 'chips' }, a.skills.map((sk) => h('span', { class: 'chip static', title: sk.description || '' }, sk.name || sk.id))) : h('div', { class: 'hint' }, 'No agent card found; skills unknown.'),
              h('div', { class: 'hint', style: 'margin-top:8px' }, `Agents here need a write grant on "agent:${a.name}" to hand it work.`));
          })));
      return;
    }

    if (tab === 'handoffs') {
      const res = await api('GET', P('/handoffs'));
      if (!current()) return;
      const items = res.data || [];
      body.replaceChildren(items.length === 0
        ? empty('No handoffs yet', 'When an agent here hands work to a connected agent, it shows up here with the other agent\'s answer.')
        : h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'To'), h('th', null, 'Asked by'), h('th', null, 'Status'), h('th', { class: 'hide-phone' }, 'Remote task'), h('th', { class: 'hide-phone' }, 'When'), h('th', null, ''))),
          h('tbody', null, items.map((hf) => h('tr', null,
            h('td', null, h('strong', null, hf.agent)),
            h('td', null, hf.requestedByName),
            h('td', null, pill(hf.status), hf.remoteState ? h('span', { class: 'hint' }, ` ${hf.remoteState}`) : null),
            h('td', { class: 'hide-phone mono hint cell' }, hf.remoteTaskId ? shortId(hf.remoteTaskId) : '—'),
            h('td', { class: 'hide-phone hint nowrap' }, ago(hf.createdAt)),
            h('td', { class: 'row-actions' }, btn('Details', { small: true, onclick: () => handoffDrawer(hf.id) })))))))));
      return;
    }

    const res = await api('GET', P('/a2a/tasks'));
    if (!current()) return;
    const tasks = res.data || [];
    body.replaceChildren(tasks.length === 0
      ? empty('No tasks received yet', 'Tasks other agents send to this project over A2A appear here.')
      : h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'Skill'), h('th', null, 'From'), h('th', null, 'State'), h('th', { class: 'hide-narrow' }, 'Note'), h('th', { class: 'hide-phone' }, 'When'))),
        h('tbody', null, tasks.map((t) => h('tr', null,
          h('td', null, h('code', null, t.skill || '—')),
          h('td', null, t.from),
          h('td', null, pill(t.state, { completed: 'applied', 'auth-required': 'pending', failed: 'rejected', rejected: 'rejected', canceled: 'neutral' }[t.state] || 'neutral')),
          h('td', { class: 'hide-narrow hint cell', title: t.statusText || '' }, t.statusText || ''),
          h('td', { class: 'hide-phone hint nowrap' }, ago(t.createdAt)))))))));
  }

  async function handoffDrawer(id) {
    const res = await api('GET', P(`/handoffs/${enc(id)}`));
    if (!res.ok) { toast(res.data?.message || 'Could not load the handoff.'); return; }
    const hf = res.data;
    drawer(`Handoff to ${hf.agent}`, `Asked by ${hf.requestedByName}, ${fmtTime(hf.createdAt)}`, ({ body, foot, close }) => {
      body.append(
        h('div', { class: 'row-gap' }, pill(hf.status), hf.remoteState ? pill(`remote: ${hf.remoteState}`, 'neutral') : null),
        hf.reason ? h('p', { class: 'reason' }, hf.reason) : null,
        hf.error ? h('div', { class: 'warning' }, hf.error) : null,
        h('div', { class: 'section-title' }, 'Sent'),
        h('pre', { class: 'json' }, JSON.stringify(hf.message, null, 2)),
        h('div', { class: 'section-title' }, 'Their answer'),
        hf.response ? h('pre', { class: 'json' }, JSON.stringify(hf.response, null, 2)) : h('div', { class: 'hint' }, 'Nothing yet.'));
      foot.append(btn('Check for news', { icon: 'arrows-clockwise', onclick: () => { close(); handoffDrawer(id); } }), btn('Close', { onclick: close }));
    }, true);
  }

  function connectAgentDrawer() {
    drawer('Connect an agent', 'Agents here can then hand it work. Every handoff is written to the audit log.', ({ body, foot, close }) => {
      const name = h('input', { id: 'a-name', type: 'text', placeholder: 'e.g. comparables-finder' });
      const url = h('input', { id: 'a-url', type: 'text', placeholder: 'https://agent.example.com/.well-known/agent-card.json' });
      const auth = h('input', { id: 'a-auth', type: 'password', autocomplete: 'off', placeholder: 'Bearer … (optional)' });
      let requireApproval = true;
      const error = h('div', { class: 'error-text', role: 'alert' });
      const submit = btn('Connect', {
        kind: 'primary',
        onclick: async () => {
          if (!name.value.trim() || !url.value.trim()) { error.textContent = 'Give it a name and an address.'; return; }
          submit.disabled = true;
          error.textContent = '';
          const r = await api('POST', P('/agents'), { name: name.value.trim(), url: url.value.trim(), authHeader: auth.value.trim() || undefined, requireApproval });
          submit.disabled = false;
          if (!r.ok) { error.textContent = r.data?.message || 'Could not connect.'; return; }
          toast(`Connected ${r.data.name}${r.data.skills.length ? ` with ${plural(r.data.skills.length, 'skill')}` : ''}.`);
          close();
          show();
        },
      });
      body.append(
        field('Name', name, 'How agents here refer to it. Lowercase letters, digits and dashes.', 'a-name'),
        field('Agent card or endpoint', url, 'Its agent card address, or its JSON-RPC endpoint.', 'a-url'),
        field('Authorization header', auth, 'Sent on every call to this agent, if it needs one. Stored on the server; never shown again.', 'a-auth'),
        h('div', { class: 'group' }, toggle('Every handoff needs my approval', true, (v) => { requireApproval = v; },
          'Recommended. Turn off only for agents you trust to receive anything your agents send.')),
        error);
      foot.append(btn('Cancel', { onclick: close }), submit);
    });
  }

  // ---------------------------------------------------------------- Webhooks

  async function viewWebhooks(main, current) {
    const el = page(main);
    el.append(pageHead('Webhooks', 'Send every row change and file upload to a URL, signed, in order, retried until it lands.',
      btn('Add webhook', { kind: 'primary', icon: 'plus', onclick: () => webhookDrawer() })));
    const body = h('div', null, loading());
    el.append(body);

    const res = await api('GET', P('/webhooks'));
    if (!current()) return;
    const hooks = res.data || [];
    if (hooks.length === 0) {
      body.replaceChildren(empty('No webhooks yet', 'Add one to send changes to another system as they happen.'));
      return;
    }

    body.replaceChildren(h('div', { class: 'stack' }, hooks.map((w) => {
      const actions = h('div', { class: 'row-gap' });
      actions.append(
        btn(w.active ? 'Pause' : 'Resume', {
          small: true,
          onclick: async () => {
            const r = await api('POST', P(`/webhooks/${enc(w.id)}/${w.active ? 'pause' : 'resume'}`));
            toast(r.ok ? (w.active ? 'Paused.' : 'Resumed.') : r.data?.message || 'Could not change it.');
            show();
          },
        }),
        btn('Deliveries', { small: true, onclick: () => deliveriesDrawer(w) }),
        btn('Delete', {
          small: true, kind: 'danger',
          onclick: () => confirmInline(actions, 'Delete webhook', async () => {
            const r = await api('DELETE', P(`/webhooks/${enc(w.id)}`));
            toast(r.ok ? 'Deleted.' : r.data?.message || 'Could not delete.');
            show();
          }),
        }));
      return h('article', { class: 'card pad' },
        h('div', { class: 'proposal-head' }, icon('webhooks-logo', 16), h('span', { class: 'proposal-title mono cell', title: w.url }, w.url),
          pill(w.active ? 'active' : 'paused', w.active ? 'applied' : 'neutral'), h('div', { class: 'spacer' }), actions),
        h('div', { class: 'hint' }, w.collections.length ? `Sends: ${w.collections.join(', ')}` : 'Sends: every table and bucket',
          ` · delivered up to #${w.lastSeq}`),
        w.lastError ? h('div', { class: 'warning' }, `Last attempt failed: ${w.lastError}. ${w.failures} in a row`,
          w.nextAttemptAt ? `; next try ${fmtTime(w.nextAttemptAt)}.` : '.') : null);
    })));
  }

  async function webhookDrawer() {
    const [cols, buckets] = await Promise.all([api('GET', P('/collections')), api('GET', P('/buckets'))]);
    const targets = [...(cols.data || []).map((c) => c.name), ...(buckets.data || []).map((b) => `bucket:${b.name}`)];
    drawer('Add webhook', 'We POST JSON to this URL with an X-Anchorbase-Signature header you can check with the secret.', ({ body, foot, close }) => {
      const url = h('input', { id: 'w-url', type: 'text', placeholder: 'https://example.com/hooks/anchorbase' });
      const picked = new Set();
      const chips = h('div', { class: 'chips', role: 'group', 'aria-label': 'What to send' },
        targets.length ? targets.map((t) => h('button', {
          type: 'button', class: 'chip', 'aria-pressed': 'false',
          onclick: (e) => {
            if (picked.has(t)) picked.delete(t); else picked.add(t);
            e.currentTarget.setAttribute('aria-pressed', String(picked.has(t)));
          },
        }, t)) : h('span', { class: 'hint' }, 'No tables or buckets yet.'));
      const error = h('div', { class: 'error-text', role: 'alert' });
      const result = h('div');
      const submit = btn('Add webhook', {
        kind: 'primary',
        onclick: async () => {
          if (!url.value.trim()) { error.textContent = 'Give it a URL.'; return; }
          submit.disabled = true;
          error.textContent = '';
          const r = await api('POST', P('/webhooks'), { url: url.value.trim(), collections: [...picked] });
          submit.disabled = false;
          if (!r.ok) { error.textContent = r.data?.message || 'Could not add it.'; return; }
          submit.hidden = true;
          result.replaceChildren(h('div', { class: 'secret', role: 'status' },
            h('strong', null, 'Signing secret'),
            h('div', { class: 'hint' }, 'Shown this once. Store it with the receiving system.'),
            h('code', null, r.data.secret),
            btn('Copy secret', { small: true, icon: 'copy', onclick: () => copyText(r.data.secret) })));
          show();
        },
      });
      body.append(
        field('URL', url, null, 'w-url'),
        h('div', { class: 'group' }, h('div', { class: 'field' }, 'What to send'), h('div', { class: 'hint field-hint' }, 'Pick none to send everything.'), chips),
        error, result,
        h('div', { class: 'section-title' }, 'Checking the signature'),
        codeBlock('signature = HMAC_SHA256(secret, timestamp + "." + body)\n# header: X-Anchorbase-Signature: t=<timestamp>,v1=<hex signature>'));
      foot.append(btn('Close', { onclick: close }), submit);
    });
  }

  async function deliveriesDrawer(w) {
    const res = await api('GET', P(`/webhooks/${enc(w.id)}/deliveries`));
    const items = res.data || [];
    drawer('Deliveries', w.url, ({ body, foot, close }) => {
      body.append(items.length === 0
        ? h('div', { class: 'hint' }, 'Nothing sent yet. Change a row to trigger one.')
        : h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'When'), h('th', null, 'Changes'), h('th', null, 'Result'))),
          h('tbody', null, items.map((d) => h('tr', null,
            h('td', { class: 'nowrap' }, fmtTime(d.at)),
            h('td', null, `#${d.fromSeq}–#${d.toSeq} (${d.count})`),
            h('td', null, pill(d.succeeded ? `${d.statusCode}` : 'failed', d.succeeded ? 'applied' : 'rejected'),
              d.error ? h('div', { class: 'hint' }, d.error) : null, h('div', { class: 'hint' }, `${d.durationMs} ms`)))))));
      foot.append(btn('Close', { onclick: close }));
    });
  }

  // ---------------------------------------------------------------- Data layers: bronze, silver, gold, the lake

  async function viewLayers(main, current) {
    const el = page(main);
    const a = access();
    const tabs = [{ value: 'gold', label: 'Gold' }, { value: 'search', label: 'Search (vectors)' }];
    if (a.audit) tabs.push({ value: 'silver', label: 'Silver (SQL)' }, { value: 'lake', label: 'Lake' });
    if (a.manage) tabs.push({ value: 'bronze', label: 'Bronze (sources)' });
    if (!tabs.some((t) => t.value === state.layers.tab)) state.layers.tab = 'gold';
    el.append(pageHead('Data layers',
      'Bronze is the audit log and the raw files imports came from. Silver is every table as a typed PostgreSQL table. Gold is ready-made aggregates kept up to date from the audit log. The lake holds Parquet copies in this region.',
      seg(tabs, state.layers.tab, (t) => { state.layers.tab = t; show(); }, 'Layer')));
    const body = h('div', { class: 'flow' }, loading());
    el.append(body);
    const tab = state.layers.tab;
    if (tab === 'gold') await layerGold(body, current);
    else if (tab === 'search') await layerSearch(body, current);
    else if (tab === 'silver') await layerSilver(body, current);
    else if (tab === 'lake') await layerLake(body, current);
    else await layerBronze(body, current);
  }

  async function layerSearch(body, current) {
    const [cols, emb] = await Promise.all([api('GET', P('/collections')), api('GET', P('/embeddings'))]);
    if (!current()) return;
    const tables = (cols.data || []).filter((c) => c.fields.some((f) => f.type === 'vector'));
    if (tables.length === 0) {
      body.replaceChildren(empty('No vector fields yet', 'Add a vector field to a table (Edit table), with "embed from" naming the text fields to embed. Anchorbase fills it in and keeps it up to date.'));
      return;
    }
    const table = h('select', { id: 'vs-table' }, tables.map((t) => h('option', { value: t.name }, t.name)));
    const text = h('input', { id: 'vs-text', type: 'text', placeholder: 'Describe what you are looking for' });
    const out = h('div');
    const run = btn('Search', { kind: 'primary', icon: 'magnifying-glass', onclick: async () => {
      const r = await api('POST', P(`/collections/${enc(table.value)}/search`), { text: text.value, limit: 10 });
      if (!r.ok) { out.replaceChildren(h('div', { class: 'error-text' }, r.data?.message || 'The search failed.')); return; }
      const t = tables.find((x) => x.name === table.value);
      const shown = t.fields.filter((f) => f.type !== 'vector').slice(0, 4).map((f) => f.name);
      out.replaceChildren(h('div', { class: 'hint' }, `Ran ${r.data.method}${r.data.embedder ? ` with ${r.data.embedder}` : ''}, ${r.data.metric} distance.`),
        resultTable(['score', 'id', ...shown], r.data.hits.map((x) => [x.score.toFixed(3), x.record.id, ...shown.map((f) => x.record.data[f])])));
    } });
    const status = emb.data?.fields || [];
    put(body,
      h('div', { class: 'hint' }, `Embeddings: ${emb.data?.provider || 'none'}`, emb.data?.sendsTextTo ? ` · text goes to ${emb.data.sendsTextTo}` : ''),
      status.length ? h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'Field'), h('th', null, 'From'), h('th', null, 'Embedded'), h('th', null, 'State'))),
        h('tbody', null, status.map((s) => h('tr', null, h('td', { class: 'mono' }, `${s.collection}.${s.field}`), h('td', null, s.from.join(', ')),
          h('td', null, String(s.embedded)), h('td', null, s.lastError ? pill('error', 'rejected') : s.backfilling ? pill('filling in', 'pending') : pill('up to date', 'applied'),
            s.lastError ? h('div', { class: 'hint' }, s.lastError) : null))))) : null,
      h('div', { class: 'row-gap' }, table, text, run), out);
  }

  function resultTable(columns, rows) {
    if (!rows.length) return h('div', { class: 'hint' }, 'No rows.');
    return h('div', { class: 'table-scroll' }, h('table', null,
      h('thead', null, h('tr', null, columns.map((c) => h('th', null, c)))),
      h('tbody', null, rows.map((r) => h('tr', null, r.map((v) => h('td', { class: 'mono cell' }, v == null ? '' : typeof v === 'object' ? JSON.stringify(v) : String(v))))))));
  }

  async function layerGold(body, current) {
    const res = await api('GET', P('/gold'));
    if (!current()) return;
    const views = res.data || [];
    const actions = access().manage ? btn('New gold table', { kind: 'primary', icon: 'plus', small: true, onclick: () => goldDrawer() }) : null;
    if (views.length === 0) {
      body.replaceChildren(empty('No gold tables yet', 'Install a domain pack, or define one: group a table by some fields and count, sum or average others.', actions));
      return;
    }
    const pick = views.some((v) => v.name === state.layers.gold) ? state.layers.gold : views[0].name;
    state.layers.gold = pick;
    const list = h('div', { class: 'chips', role: 'group', 'aria-label': 'Gold tables' }, views.map((v) => h('button', {
      type: 'button', class: 'chip', 'aria-pressed': String(v.name === pick), onclick: () => { state.layers.gold = v.name; show(); },
    }, v.name, v.shared ? ' · shared' : '')));
    const view = views.find((v) => v.name === pick);
    const detail = h('div', null, loading());
    body.replaceChildren(h('div', { class: 'row-gap' }, list, h('div', { class: 'spacer' }), actions), detail);

    const read = await api('GET', P(`/gold/${enc(pick)}`));
    if (!current()) return;
    const rows = read.data?.rows || [];
    const cols = rows.length ? Object.keys(rows[0]) : [];
    const status = h('div', { class: 'hint' });
    const tools = h('div', { class: 'row-gap' },
      btn('Check against the chain', {
        small: true, icon: 'check', onclick: async () => {
          const v = await api('GET', P(`/gold/${enc(pick)}/verify`));
          status.replaceChildren(v.data?.valid
            ? pill('matches the audit log', 'applied')
            : h('span', null, pill('does not match', 'rejected'), ' ', (v.data?.problems || [v.data?.message]).join(' ')));
        },
      }),
      access().manage ? btn('Rebuild', { small: true, icon: 'arrows-clockwise', onclick: async () => {
        const r = await api('POST', P(`/gold/${enc(pick)}/rebuild`));
        toast(r.ok ? 'Rebuilt from the audit log.' : r.data?.message || 'Could not rebuild.');
        show();
      } }) : null,
      access().manage ? btn(view.shared ? 'Stop sharing' : 'Share across regions', { small: true, onclick: async () => {
        const r = await api('PUT', P(`/gold/${enc(pick)}/sharing`), { shared: !view.shared, minGroupSize: view.minGroupSize > 1 ? view.minGroupSize : 5 });
        toast(r.ok ? (view.shared ? 'No longer shared.' : 'Shared with your organisation\u2019s cross-region reports (groups of 5 or more).') : r.data?.message || 'Could not change sharing.');
        show();
      } }) : null,
      access().manage ? btn('Drop', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, `Drop ${pick}`, async () => {
        const r = await api('DELETE', P(`/gold/${enc(pick)}`));
        toast(r.ok ? 'Dropped.' : r.data?.message || 'Could not drop it.');
        show();
      }) }) : null);
    detail.replaceChildren(
      h('article', { class: 'card pad' },
        h('div', { class: 'proposal-head' }, icon('stack', 16), h('strong', null, pick), h('span', { class: 'hint' }, ` from ${view.definition.source}`),
          h('div', { class: 'spacer' }), tools),
        view.description ? h('p', { class: 'hint' }, view.description) : null,
        h('div', { class: 'hint' }, `Built to audit entry #${read.data?.builtToSeq} · hash `, h('code', null, (read.data?.builtToHash || '').slice(0, 16) + '\u2026'),
          ` · ${read.data?.total ?? rows.length} groups`),
        status),
      // Averages come back with every digit; two decimals read better (the API keeps them all).
      resultTable(cols, rows.map((r) => cols.map((c) => (typeof r[c] === 'number' && !Number.isInteger(r[c]) ? Math.round(r[c] * 100) / 100 : r[c])))));
  }

  function goldDrawer() {
    drawer('New gold table', 'An aggregate over one table, kept up to date from the audit log as rows change.', async ({ body, foot, close }) => {
      const cols = (await api('GET', P('/collections'))).data || [];
      const name = h('input', { id: 'g-name', type: 'text', placeholder: 'e.g. revenue_by_country' });
      const source = h('select', { id: 'g-source' }, cols.map((c) => h('option', { value: c.name }, c.name)));
      const groupBy = h('input', { id: 'g-group', type: 'text', placeholder: 'country, segment' });
      const measures = h('textarea', { id: 'g-measures', rows: 4 }, 'rows: count\naverage_amount: avg amount');
      const error = h('div', { class: 'error-text', role: 'alert' });
      const submit = btn('Create', {
        kind: 'primary', onclick: async () => {
          const parsed = measures.value.split('\n').map((l) => l.trim()).filter(Boolean).map((l) => {
            const [n, rest] = l.split(':').map((x) => x.trim());
            const [op, field] = (rest || '').split(/\s+/);
            return { name: n, op, field };
          });
          const r = await api('POST', P('/gold'), {
            name: name.value.trim(),
            definition: { source: source.value, groupBy: groupBy.value.split(',').map((x) => x.trim()).filter(Boolean), measures: parsed },
          });
          if (!r.ok) { error.textContent = r.data?.message || 'Could not create it.'; return; }
          close();
          state.layers.gold = r.data.name;
          show();
        },
      });
      body.append(field('Name', name, null, 'g-name'), field('From table', source, null, 'g-source'),
        field('Group by', groupBy, 'Fields, separated by commas. Leave empty for one total.', 'g-group'),
        field('Measures', measures, 'One per line: name: op field. Ops: count, sum, avg, min, max.', 'g-measures'), error);
      foot.append(btn('Cancel', { onclick: close }), submit);
    });
  }

  async function layerSilver(body, current) {
    const res = await api('GET', P('/silver'));
    if (!current()) return;
    const s = res.data;
    if (!res.ok) { body.replaceChildren(empty('Silver is not available', res.data?.message || '')); return; }
    if (!s.enabled) {
      body.replaceChildren(empty('Silver is off for this project',
        'Silver keeps every table as a typed PostgreSQL table, updated in the same transaction as each write, so you can query it with SQL or a BI tool.',
        access().manage ? btn('Turn silver on', { kind: 'primary', onclick: async () => {
          const r = await api('POST', P('/silver/enable'));
          toast(r.ok ? 'Silver is on.' : r.data?.message || 'Could not turn it on.');
          show();
        } }) : null));
      return;
    }
    const query = h('textarea', { id: 'sql', rows: 5, class: 'mono', spellcheck: 'false' },
      state.layers.sql || (s.tables[0] ? `select * from ${s.tables[0].sqlName} order by _seq desc limit 50` : 'select 1'));
    const out = h('div');
    const run = btn('Run', {
      kind: 'primary', icon: 'play', onclick: async () => {
        state.layers.sql = query.value;
        run.disabled = true;
        const r = await api('POST', P('/silver/sql'), { query: query.value });
        run.disabled = false;
        if (!r.ok) { out.replaceChildren(h('div', { class: 'error-text', role: 'alert' }, r.data?.message || 'The query failed.')); return; }
        out.replaceChildren(h('div', { class: 'hint' }, `${r.data.rows.length} rows in ${r.data.ms} ms${r.data.truncated ? ' (more not shown)' : ''}`),
          resultTable(r.data.columns.map((c) => c.name), r.data.rows));
      },
    });
    const creds = access().manage && s.sqlAccess ? btn('Connection for BI tools', { small: true, icon: 'plugs', onclick: async () => {
      const r = await api('GET', P('/silver/credentials'));
      if (!r.ok) { toast(r.data?.message || 'Could not get credentials.'); return; }
      drawer('Read-only connection', 'A PostgreSQL login that can read this project\u2019s silver tables and nothing else. Handing it out is recorded in the audit log.', ({ body: b, foot, close }) => {
        b.append(codeBlock(r.data.connectionString, 'Connection string'),
          codeBlock(`host=${r.data.host} port=${r.data.port} dbname=${r.data.database}\nuser=${r.data.username}\nschema=${r.data.schema}`, 'Details'));
        foot.append(btn('Close', { onclick: close }));
      });
    } }) : null;
    body.replaceChildren(
      h('div', { class: 'hint' }, 'Read-only SQL over schema ', h('code', null, s.schema), '. Tables: ',
        ...s.tables.flatMap((t, i) => [i ? ', ' : '', h('code', null, t.sqlName)]), '.', s.sqlAccess ? '' : ' SQL access is off: the database user may not create roles.'),
      field('Query', query, 'Joins, aggregates, window functions: anything PostgreSQL reads. Writes are refused.', 'sql'),
      h('div', { class: 'row-gap' }, run, creds, access().manage ? btn('Turn silver off', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, 'Turn silver off', async () => {
        const r = await api('POST', P('/silver/disable'));
        toast(r.ok ? 'Silver is off: writes no longer keep a typed copy. Turn it on again any time.' : r.data?.message || 'Could not turn it off.');
        show();
      }) }) : null), out);
  }

  async function layerLake(body, current) {
    const res = await api('GET', P('/lake'));
    if (!current()) return;
    const status = h('div', { class: 'hint' });
    const exportBtn = access().manage ? btn('Export now', { kind: 'primary', icon: 'upload-simple', onclick: async () => {
      exportBtn.disabled = true;
      const r = await api('POST', P('/lake/export'), {});
      exportBtn.disabled = false;
      toast(r.ok ? 'Exported to the lake.' : r.data?.message || 'Could not export.');
      show();
    } }) : null;
    const verify = btn('Check the copy', { icon: 'check', onclick: async () => {
      const v = await api('GET', P('/lake/verify'));
      status.replaceChildren(v.data?.valid
        ? pill(`matches the chain up to #${v.data.toSeq}`, 'applied')
        : h('span', null, pill('does not match', 'rejected'), ' ', (v.data?.problems || []).join(' ')));
    } });
    const datasets = res.data?.status?.datasets || [];
    const files = res.data?.files || [];
    put(body,
      h('div', { class: 'row-gap' }, exportBtn, verify, status),
      h('div', { class: 'hint' }, 'Stored at ', h('code', null, res.data?.status?.root || ''), ` in ${res.data?.status?.region || ''}. DuckDB, Spark and Fabric read these Parquet files as they are.`),
      datasets.length === 0 ? empty('Nothing exported yet', 'Export to write the audit log, every table and every gold table as Parquet.')
        : h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'Dataset'), h('th', null, 'Up to'), h('th', null, 'Files'), h('th', null, 'Rows'), h('th', null, 'When'))),
          h('tbody', null, datasets.map((d) => h('tr', null, h('td', { class: 'mono' }, d.dataset), h('td', null, `#${d.lastSeq}`),
            h('td', null, String(d.parts)), h('td', null, String(d.rows)), h('td', { class: 'nowrap' }, fmtTime(d.updatedAt)))))),
      files.length ? h('details', null, h('summary', null, `${files.length} files`),
        h('ul', { class: 'plain' }, files.map((f) => h('li', null, h('a', { href: '#', onclick: async (e) => {
          e.preventDefault();
          const r = await fetch(P(`/lake/files/${f.split('/').map(enc).join('/')}`), { headers: authHeaders() });
          const url = URL.createObjectURL(await r.blob());
          const link = h('a', { href: url, download: f.split('/').pop() });
          link.click();
          URL.revokeObjectURL(url);
        } }, f))))) : null);
  }

  async function layerBronze(body, current) {
    const res = await api('GET', P('/imports'));
    if (!current()) return;
    const items = res.data || [];
    body.replaceChildren(
      h('div', { class: 'hint' }, 'The audit log is the bronze layer: every change, hash-chained (see Audit log). Alongside it, every import keeps its raw source byte for byte, with its SHA-256 in the audit log.'),
      items.length === 0 ? empty('No imports yet', 'Import a SQL script, a CSV file or a live database, and its source is kept here.')
        : h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'Import'), h('th', null, 'From'), h('th', null, 'Size'), h('th', null, 'SHA-256'), h('th', null, ''))),
          h('tbody', null, items.map((k) => h('tr', null,
            h('td', { class: 'mono' }, k.id), h('td', null, k.label, h('div', { class: 'hint' }, fmtTime(k.at))), h('td', null, `${k.bytes.toLocaleString()} bytes`),
            h('td', { class: 'mono cell', title: k.sha256 }, k.sha256.slice(0, 16) + '\u2026'),
            h('td', null, btn('Download', { small: true, icon: 'download-simple', onclick: async () => {
              const r = await fetch(P(`/imports/${enc(k.id)}/source`), { headers: authHeaders() });
              if (!r.ok) { toast(r.status === 409 ? 'The kept file no longer matches its hash.' : 'Could not download it.'); return; }
              const url = URL.createObjectURL(await r.blob());
              h('a', { href: url, download: k.key.split('/').pop() }).click();
              URL.revokeObjectURL(url);
            } })))))));
  }

  // ---------------------------------------------------------------- Regions

  async function viewRegions(main, current) {
    const el = page(main);
    const project = state.me.project;
    el.append(pageHead('Regions', 'Where this project\u2019s data lives, and the other regions it could live in. Each region keeps its own data; people, organisations and the directory of projects are shared.'));
    const body = h('div', { class: 'flow' }, loading());
    el.append(body);
    const [regions, residency] = await Promise.all([api('GET', '/v1/regions'), api('GET', '/v1/residency')]);
    if (!current()) return;
    const r = regions.data || { regions: [] };
    const others = r.regions.filter((x) => x.name !== project.region);
    const target = h('select', { id: 'move-to' }, others.map((x) => h('option', { value: x.name }, `${x.name}${x.cloud && x.cloud !== 'unspecified' ? ` (${x.cloud})` : ''}`)));
    const moveBox = h('div', { class: 'row-gap' });
    const move = btn('Move project', { kind: 'danger', onclick: () => confirmInline(moveBox, `Move to ${target.value}`, async () => {
      const res = await api('POST', P('/move'), { region: target.value });
      if (!res.ok) { toast(res.data?.message || 'Could not move it.'); return; }
      toast(`Moved to ${res.data.to}. Opening it there\u2026`);
      if (res.data.endpoint) location.href = `${res.data.endpoint}/app?project=${enc(project.id)}`;
    }) });
    moveBox.append(target, move);

    const report = h('div');
    const viewName = h('input', { id: 'org-gold', type: 'text', placeholder: 'e.g. customers_by_segment', value: state.layers.report || '' });
    const runReport = btn('Report across regions', { onclick: async () => {
      state.layers.report = viewName.value.trim();
      const res = await api('GET', `/v1/orgs/${enc(state.session.org.id)}/gold/${enc(viewName.value.trim())}`);
      if (!res.ok) { report.replaceChildren(h('div', { class: 'error-text' }, res.data?.message || 'Could not run it.')); return; }
      const rows = res.data.rows || [];
      const cols = rows.length ? Object.keys(rows[0]) : [];
      report.replaceChildren(
        h('div', { class: 'hint' }, `${res.data.projects.length} projects answered`, res.data.unreachable.length ? `; not reached: ${res.data.unreachable.join('; ')}` : '', '.'),
        resultTable(cols, rows.map((x) => cols.map((c) => x[c]))));
    } });

    put(body,
      h('article', { class: 'card pad' },
        h('div', { class: 'proposal-head' }, icon('map-pin', 16), h('strong', null, `This project lives in ${project.region}`)),
        h('div', { class: 'hint' }, `Cloud: ${residency.data?.cloud ?? 'unspecified'} \u00b7 database: ${residency.data?.database ?? ''} \u00b7 files: ${residency.data?.files ?? ''}`),
        h('p', { class: 'hint' }, residency.data?.statement || '')),
      h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'Region'), h('th', null, 'Cloud'), h('th', null, 'Address'))),
        h('tbody', null, r.regions.map((x) => h('tr', null, h('td', null, x.name, x.name === r.here ? ' ' : null, x.name === r.here ? pill('here', 'applied') : null),
          h('td', null, x.cloud || ''), h('td', { class: 'mono' }, x.endpoint || ''))))),
      h('div', { class: 'section-title' }, 'Move this project'),
      others.length && r.crossRegion
        ? h('div', null, h('p', { class: 'hint' }, 'Everything moves: rows, audit log, keys, files and webhooks. The other region checks the whole hash chain before taking it; then nothing is left here but a pointer. Writes wait while it moves.'), moveBox)
        : h('p', { class: 'hint' }, 'No other region is set up for this deployment (Anchorbase:Regions and Anchorbase:InterRegionKey).'),
      state.session ? h('div', null,
        h('div', { class: 'section-title' }, 'Report across regions'),
        h('p', { class: 'hint' }, 'One gold table across every project in your organisation, in every region. Only gold tables an admin has shared take part, and only their larger groups: no rows leave a region.'),
        h('div', { class: 'row-gap' }, viewName, runReport), report) : null);
  }

  // ---------------------------------------------------------------- Import

  async function viewImport(main, current) {
    const el = page(main);
    const s = state.import || (state.import = { kind: 'sql', engine: 'postgresql' });
    el.append(pageHead('Import data',
      'Bring tables and rows in from a SQL script, a CSV file or a running database. You see exactly what will be created before anything is written, and every row lands in the audit log.',
      seg([{ value: 'sql', label: 'SQL script' }, { value: 'csv', label: 'CSV file' }, { value: 'database', label: 'Connect to a database' }],
        s.kind, (k) => { s.kind = k; show(); }, 'Import from')));

    const source = h('div', { class: 'card pad import-source' });
    const previewArea = h('div');
    const error = h('div', { class: 'error-text', role: 'alert' });
    const schema = h('input', { id: 'imp-schema', type: 'text', value: state.importSchema || s.schema || 'public', placeholder: 'public' });
    state.importSchema = null;
    let read;

    if (s.kind === 'sql') {
      const text = h('textarea', { id: 'imp-sql', rows: 12, class: 'mono', placeholder: 'CREATE TABLE customers (\n  id serial PRIMARY KEY,\n  name text NOT NULL,\n  tier text CHECK (tier IN (\'gold\', \'silver\'))\n);\nINSERT INTO customers (id, name, tier) VALUES (1, \'Aroha\', \'gold\');' }, s.text || '');
      const file = h('input', { type: 'file', accept: '.sql,.txt', hidden: true, 'aria-label': 'Open a .sql file' });
      file.addEventListener('change', async () => {
        if (!file.files[0]) return;
        text.value = await file.files[0].text();
        toast(`Loaded ${file.files[0].name} (${fmtBytes(file.files[0].size)}).`);
      });
      source.append(
        h('div', { class: 'section-title', style: 'margin-top:0' }, 'SQL script', btn('Open .sql file', { small: true, icon: 'upload-simple', onclick: () => file.click() })),
        h('p', { class: 'hint' }, 'Dumps from PostgreSQL (pg_dump, including COPY), MySQL/MariaDB (mysqldump), SQL Server and SQLite work. Only CREATE TABLE, enums, primary keys and data are read; nothing in the script is run.'),
        file, text);
      read = () => { s.text = text.value; return { kind: 'sql', text: text.value }; };
    } else if (s.kind === 'csv') {
      const tableName = h('input', { id: 'imp-table', type: 'text', value: s.tableName || '', placeholder: 'Table name (defaults to the file name)' });
      const status = h('div', { class: 'hint' }, s.csvName ? `Loaded ${s.csvName}.` : 'No file chosen.');
      const file = h('input', { type: 'file', accept: '.csv,.tsv,.txt', hidden: true, 'aria-label': 'Open a CSV file' });
      file.addEventListener('change', async () => {
        const f = file.files[0];
        if (!f) return;
        s.csv = await f.text();
        s.csvName = f.name;
        if (!tableName.value) tableName.value = f.name.replace(/\.[^.]+$/, '');
        status.textContent = `Loaded ${f.name} (${fmtBytes(f.size)}).`;
      });
      source.append(
        h('div', { class: 'section-title', style: 'margin-top:0' }, 'CSV file'),
        h('p', { class: 'hint' }, 'The first line names the columns. Commas, semicolons and tabs all work; column types are worked out from the values.'),
        h('div', { class: 'row-gap', style: 'margin:0 0 12px' }, btn('Choose file', { icon: 'upload-simple', onclick: () => file.click() }), status),
        file,
        field('Table name', tableName, null, 'imp-table'));
      read = () => { s.tableName = tableName.value; return { kind: 'csv', text: s.csv || '', tableName: tableName.value.trim() || undefined }; };
    } else {
      const engines = [
        { value: 'postgresql', label: 'PostgreSQL', hint: 'Host=db.example.com;Database=app;Username=reader;Password=…' },
        { value: 'sqlserver', label: 'SQL Server', hint: 'Server=tcp:db.example.com,1433;Database=app;User Id=reader;Password=…;Encrypt=true' },
        { value: 'mysql', label: 'MySQL / MariaDB', hint: 'Server=db.example.com;Database=app;User=reader;Password=…' },
        { value: 'sqlite', label: 'SQLite file', hint: 'Data Source=C:\\data\\app.db' },
      ];
      const conn = h('input', { id: 'imp-conn', type: 'password', autocomplete: 'off', placeholder: engines.find((e) => e.value === s.engine).hint });
      const srcSchema = h('input', { id: 'imp-src-schema', type: 'text', value: s.srcSchema || '', placeholder: s.engine === 'sqlserver' ? 'dbo' : s.engine === 'postgresql' ? 'public' : 'the database itself' });
      const limit = h('input', { id: 'imp-limit', type: 'text', inputmode: 'numeric', value: String(s.limit || 10000) });
      source.append(
        h('div', { class: 'section-title', style: 'margin-top:0' }, 'Connect to a database'),
        h('p', { class: 'hint' }, 'Anchorbase connects once, reads the tables of one schema with SELECT only, and forgets the connection string. Use a read-only login.'),
        h('div', { class: 'group' }, h('div', { class: 'field' }, 'Database'),
          seg(engines.map((e) => ({ value: e.value, label: e.label })), s.engine, (v) => { s.engine = v; show(); }, 'Database engine')),
        field('Connection string', conn, 'Shown as dots; sent for this preview and import only, never stored.', 'imp-conn'),
        h('div', { class: 'form-row' },
          field('Schema to read', srcSchema, null, 'imp-src-schema'),
          field('Rows per table, at most', limit, 'Up to 100,000.', 'imp-limit')));
      read = () => {
        s.srcSchema = srcSchema.value;
        s.limit = Number(limit.value) || 10000;
        return { kind: 'database', engine: s.engine, connectionString: conn.value, schema: srcSchema.value.trim() || undefined, rowLimit: s.limit };
      };
    }

    const previewBtn = btn('Preview', { kind: 'primary', icon: 'eye' });
    source.append(
      h('div', { class: 'form-row', style: 'margin-top:14px' },
        field('Into schema', schema, 'Tables are created in this schema of the project. Use one per source to keep things apart.', 'imp-schema')),
      error,
      h('div', { class: 'row-gap' }, previewBtn));

    previewBtn.addEventListener('click', async () => {
      error.textContent = '';
      const src = { ...read(), targetSchema: schema.value.trim() || 'public' };
      if (!src.text && src.kind !== 'database') { error.textContent = s.kind === 'csv' ? 'Choose a CSV file first.' : 'Paste or open a SQL script first.'; return; }
      if (src.kind === 'database' && !src.connectionString) { error.textContent = 'Enter a connection string.'; return; }
      previewBtn.disabled = true;
      previewArea.replaceChildren(loading());
      const res = await api('POST', P('/import/preview'), { source: src });
      previewBtn.disabled = false;
      if (!current()) return;
      if (!res.ok) { previewArea.replaceChildren(); error.textContent = res.data?.message || 'Could not read that source.'; return; }
      drawPreview(previewArea, src, res.data);
    });

    el.append(source, previewArea);
  }

  function drawPreview(area, src, preview) {
    const chosen = new Map(preview.tables.filter((t) => !t.problem).map((t) => [t.source, t.name]));
    const importBtn = btn('', { kind: 'primary', icon: 'tray-arrow-down' });
    const summary = h('span', { class: 'hint' });

    function refresh() {
      const tables = preview.tables.filter((t) => chosen.has(t.source));
      const rows = tables.reduce((n, t) => n + t.readyRows, 0);
      importBtn.replaceChildren(icon('tray-arrow-down', 16), `Import ${plural(tables.length, 'table')}`);
      importBtn.disabled = tables.length === 0;
      summary.textContent = `${rows.toLocaleString('en-NZ')} rows ready`;
    }

    const cards = preview.tables.map((t) => {
      const include = h('input', {
        type: 'checkbox', checked: !t.problem, 'aria-label': `Import ${t.source}`,
        onchange: (e) => { if (e.target.checked) chosen.set(t.source, target.value.trim() || t.name); else chosen.delete(t.source); refresh(); },
      });
      const target = h('input', { type: 'text', class: 'mono target-name', value: t.name, 'aria-label': `Table name for ${t.source}` });
      target.addEventListener('input', () => { if (chosen.has(t.source)) chosen.set(t.source, target.value.trim()); });
      if (t.problem) include.checked = false;

      return h('article', { class: 'card import-table' },
        h('div', { class: 'import-head' },
          h('label', { class: 'check' }, include),
          h('span', { class: 'mono hint' }, t.source), h('span', { class: 'hint' }, '→'), target,
          t.exists && !t.problem ? pill('adds to existing', 'pending') : t.exists ? null : pill('new table', 'applied'),
          h('div', { class: 'spacer' }),
          h('span', { class: 'hint nowrap' }, `${t.readyRows.toLocaleString('en-NZ')} of ${plural(t.rows, 'row')}`, t.badRows ? ` · ${t.badRows} with problems` : '')),
        t.problem ? h('div', { class: 'warning' }, t.problem) : null,
        h('div', { class: 'import-fields' }, t.fields.map((f) => h('span', { class: 'field-chip', title: f.description || '' },
          h('span', { class: 'mono' }, f.name), h('span', { class: 'type-tag' }, f.values ? `enum(${f.values.length})` : f.type),
          f.required ? h('span', { class: 'req' }, '*') : null, t.idColumn && f.name === t.idColumn ? h('span', { class: 'pill neutral' }, 'id') : null))),
        t.idColumn ? null : h('div', { class: 'hint' }, 'No primary key: each row gets a new id.'),
        t.notes.length ? h('ul', { class: 'notes' }, t.notes.map((n) => h('li', { class: 'hint' }, n))) : null,
        t.rowErrors.length ? h('details', null, h('summary', { class: 'hint' }, `Rows that will be skipped (${t.badRows})`),
          h('ul', { class: 'notes' }, t.rowErrors.map((e) => h('li', { class: 'hint' }, e)))) : null,
        t.sample.length ? h('details', null, h('summary', { class: 'hint' }, 'Sample rows'),
          h('pre', { class: 'json' }, JSON.stringify(t.sample, null, 2))) : null);
    });

    importBtn.addEventListener('click', async () => {
      importBtn.disabled = true;
      importBtn.replaceChildren('Importing…');
      const tables = [...chosen.keys()];
      const rename = Object.fromEntries([...chosen.entries()]);
      const res = await api('POST', P('/import/apply'), { source: src, tables, rename });
      if (!res.ok) { toast(res.data?.message || 'The import failed.'); refresh(); return; }
      area.replaceChildren(h('div', { class: 'card pad' },
        h('h3', null, `Imported ${plural(res.data.inserted, 'row')}`),
        h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'Table'), h('th', { class: 'num' }, 'Added'), h('th', { class: 'num' }, 'Already there'), h('th', { class: 'num' }, 'Skipped'))),
          h('tbody', null, res.data.tables.map((t) => h('tr', null,
            h('td', null, h('span', { class: 'mono' }, t.name), t.created ? h('span', { class: 'hint' }, ' (new)') : null,
              t.errors.length ? h('div', { class: 'hint' }, t.errors.slice(0, 3).join(' · ')) : null),
            h('td', { class: 'num' }, t.inserted.toLocaleString('en-NZ')),
            h('td', { class: 'num' }, t.alreadyThere.toLocaleString('en-NZ')),
            h('td', { class: 'num' }, t.failed.toLocaleString('en-NZ')))))),
        h('div', { class: 'row-gap' },
          btn('Open in Database', {
            kind: 'primary', icon: 'table',
            onclick: () => {
              const first = res.data.tables.find((t) => t.created || t.inserted)?.name;
              if (first) { state.tables.collection = first; state.tables.schema = first.includes('.') ? first.split('.')[0] : 'public'; }
              go('tables');
            },
          }),
          btn('Import more', { onclick: () => show() }))));
    });

    refresh();
    area.replaceChildren(
      h('div', { class: 'section-title' }, `What will be created (${plural(preview.tables.length, 'table')} found)`),
      preview.warnings.length ? h('div', { class: 'banner warn' }, h('ul', { class: 'notes' }, preview.warnings.map((w) => h('li', null, w)))) : null,
      preview.skipped.length ? h('div', { class: 'hint', style: 'margin-bottom:10px' }, `Not imported (not data): ${preview.skipped.join(', ')}`) : null,
      h('div', { class: 'stack' }, cards),
      h('div', { class: 'import-bar' }, summary, importBtn));
  }

  // ---------------------------------------------------------------- Get started

  async function viewStart(main, current) {
    const el = page(main);
    el.append(pageHead('Get started', 'Set up this project in a few steps. Each one ticks itself off once it is done.'));
    const body = h('div', null, loading());
    el.append(body);

    const res = await api('GET', P('/overview'));
    if (!current()) return;
    const o = res.data;

    const steps = [
      {
        done: o.collections > 0, title: 'Create your data model',
        text: 'Make a table, import one from SQL, CSV or another database, or install a ready-made domain pack.',
        actions: [['New table', () => go('tables')], ['Import data', () => go('import')]],
      },
      {
        done: o.records > 0, title: 'Add some rows',
        text: 'Insert rows in Database, or send them to the REST API.',
        actions: [['Open Database', () => go('tables')], ['API docs', () => go('docs')]],
      },
      {
        done: o.agentKeys > 0, title: 'Give an agent a key',
        text: 'Agent keys only do what their grants allow, and their changes can wait for your approval.',
        actions: [['Create a key', () => go('keys')]],
      },
      {
        done: o.agentActions > 0, title: 'Connect the agent',
        text: 'Point Claude (MCP) or any A2A agent at this project with that key. This ticks once the agent does something.',
        actions: [['Show connection details', () => go('agents')]],
      },
      {
        done: o.decidedProposals > 0, title: 'Approve or reject an agent\'s change',
        text: 'When the agent proposes a change, decide it under Approvals. Nothing it proposes applies until you do.',
        actions: [['Open Approvals', () => go('approvals')]],
      },
      {
        done: o.files > 0, title: 'Store a file',
        text: 'Create a bucket and upload a photo or document. It stays in this region.',
        actions: [['Open Storage', () => go('storage')]],
      },
      {
        done: o.webhooks > 0, title: 'Send changes to another system',
        text: 'Add a webhook, or watch changes live in the Realtime inspector.',
        actions: [['Add a webhook', () => go('webhooks')], ['Try Realtime', () => go('realtime')]],
      },
    ];
    const doneCount = steps.filter((x) => x.done).length;

    body.replaceChildren(
      h('div', { class: 'progress-row' },
        h('div', { class: 'progress', role: 'progressbar', 'aria-valuemin': '0', 'aria-valuemax': String(steps.length), 'aria-valuenow': String(doneCount), 'aria-label': 'Setup progress' },
          h('div', { class: 'progress-fill', style: `width:${Math.round((doneCount / steps.length) * 100)}%` })),
        h('span', { class: 'hint nowrap' }, `${doneCount} of ${steps.length} done`)),
      h('ol', { class: 'steps' }, steps.map((x, i) => h('li', { class: `step card${x.done ? ' done' : ''}` },
        h('div', { class: 'step-mark', 'aria-hidden': 'true' }, x.done ? icon('check', 16) : String(i + 1)),
        h('div', { class: 'step-body' },
          h('h3', null, x.title, x.done ? h('span', { class: 'visually-hidden' }, ' (done)') : null),
          h('p', { class: 'hint' }, x.text),
          h('div', { class: 'row-gap' }, x.actions.map(([label, fn], j) => btn(label, { small: true, kind: j === 0 && !x.done ? 'primary' : '', onclick: fn }))))))),
      h('div', { class: 'card pad', style: 'margin-top:16px' },
        h('h3', null, 'More than one database?'),
        h('p', { class: 'hint' }, 'Each project is its own database with its own keys and audit log. Inside a project, schemas group related tables (sales.orders, hr.staff).'),
        h('div', { class: 'row-gap' },
          btn('New project', { icon: 'plus', onclick: () => (state.session ? newOrgProjectDrawer() : newProjectDrawer()) }),
          btn('New schema', { icon: 'tree-structure', onclick: () => go('tables') }))));
  }

  // ---------------------------------------------------------------- GraphQL

  const GRAPHQL_INTROSPECTION = `query { __schema { queryType { fields { name description args { name type { kind name ofType { kind name ofType { kind name ofType { kind name } } } } } type { kind name ofType { kind name } } } }
    mutationType { fields { name description args { name type { kind name ofType { kind name ofType { kind name ofType { kind name } } } } } } } } }`;

  function typeName(t) {
    if (!t) return '';
    if (t.kind === 'NON_NULL') return `${typeName(t.ofType)}!`;
    if (t.kind === 'LIST') return `[${typeName(t.ofType)}]`;
    return t.name;
  }

  async function runGraphQL(query, variables) {
    const res = await fetch(P('/graphql'), {
      method: 'POST',
      headers: { ...authHeaders(), 'Content-Type': 'application/json' },
      body: JSON.stringify({ query, variables }),
    });
    if (res.status === 401 && state.session) { location.href = `/login?next=${enc('/app#graphql')}`; throw new Error('unauthorized'); }
    return res.json();
  }

  /** Example queries from the project's own tables, so the first click shows something real. */
  function graphqlExamples(collections) {
    const t = collections[0];
    if (!t) return [{ label: 'Schema', query: '{ __schema { queryType { name } } }' }];
    const g = t.name.replace('.', '_');
    const type = g.split('_').map((p) => p[0].toUpperCase() + p.slice(1)).join('');
    const fields = t.fields.filter((f) => f.type !== 'json' && f.name !== 'id').slice(0, 4).map((f) => f.name);
    const text = t.fields.find((f) => f.type === 'string' && !f.values && f.name !== 'id');
    const num = t.fields.find((f) => f.type === 'integer' || f.type === 'number');
    const ref = collections.flatMap((c) => c.fields.filter((f) => f.references).map((f) => ({ c, f })))[0];
    const examples = [
      { label: 'First rows', query: `{\n  ${g}Collection(first: 10) {\n    totalCount\n    edges {\n      node {\n        id\n        ${fields.join('\n        ')}\n      }\n    }\n    pageInfo { hasNextPage endCursor }\n  }\n}` },
      {
        label: 'Filter and sort',
        query: `{\n  ${g}Collection(\n    first: 20\n    filter: { ${[text && `${text.name}: { ilike: "%a%" }`, num && `${num.name}: { gt: 0 }`].filter(Boolean).join(', ') || 'id: { startsWith: "" }'} }\n    orderBy: [{ ${num ? num.name : '_updated_at'}: DescNullsLast }]\n  ) {\n    edges { node { id ${fields.slice(0, 3).join(' ')} } }\n  }\n}`,
      },
    ];
    if (ref) {
      const src = ref.c.name.replace('.', '_');
      const link = ref.f.name.endsWith('_id') ? ref.f.name.slice(0, -3) : `${ref.f.name}_ref`;
      examples.push({ label: 'Follow a reference', query: `{\n  ${src}Collection(first: 5) {\n    edges {\n      node {\n        id\n        ${ref.f.name}\n        ${link} { id }\n      }\n    }\n  }\n}` });
    }
    if (canWrite(t.name)) {
      const sample = t.fields.filter((f) => f.required && f.name !== 'id').map((f) => `${f.name}: ${f.type === 'integer' || f.type === 'number' ? '1' : f.type === 'boolean' ? 'true' : `"${f.values?.[0] || (f.type === 'date' ? '2026-12-10' : 'text')}"`}`).join(', ');
      examples.push({ label: 'Insert', query: `mutation {\n  insertInto${type}Collection(objects: [{ ${sample} }]) {\n    affectedCount\n    records { id }\n    proposals { id status }\n  }\n}` });
    }
    return examples;
  }

  // ---------------------------------------------------------------- SQL editor

  const SQL_WORDS = new Set(('select from where and or not in is null as on join left right inner outer full cross group by order having limit offset ' +
    'insert into values update set delete truncate create alter drop table column add rename to type comment if exists primary key references ' +
    'distinct union all except intersect case when then else end with returning using asc desc nulls first last between like ilike true false ' +
    'count sum avg min max coalesce now interval date timestamp text integer bigint numeric boolean jsonb varchar over partition filter lateral exists any').split(' '));

  /** SQL as coloured spans, for the layer under the editor. Text nodes only: nothing typed is ever read as HTML. */
  function sqlSpans(text) {
    const out = [];
    const re = /(--[^\n]*|\/\*[\s\S]*?(?:\*\/|$))|('(?:[^']|'')*'?)|("(?:[^"]|"")*"?)|(\b\d+(?:\.\d+)?\b)|([A-Za-z_][A-Za-z0-9_$]*)|([\s\S])/g;
    let m;
    let plain = '';
    const flush = () => { if (plain) { out.push(document.createTextNode(plain)); plain = ''; } };
    while ((m = re.exec(text))) {
      const [all, comment, str, ident, num, word] = m;
      const cls = comment ? 'sq-c' : str ? 'sq-s' : ident ? 'sq-i' : num ? 'sq-n' : word && SQL_WORDS.has(word.toLowerCase()) ? 'sq-k' : null;
      if (!cls) { plain += all; continue; }
      flush();
      out.push(h('span', { class: cls }, all));
    }
    flush();
    out.push(document.createTextNode('\n'));
    return out;
  }

  /** Statements that change something: these get a review before they run. */
  function sqlWrites(text) {
    const stripped = text.replace(/--[^\n]*/g, '').replace(/\/\*[\s\S]*?\*\//g, '').replace(/'(?:[^']|'')*'/g, "''");
    return stripped.split(';').some((part) => /^\s*(insert|update|delete|truncate|create|alter|drop|comment)\b/i.test(part));
  }

  async function viewSql(main, current) {
    const store = `anchorbase.sql.${state.me.project.id}`;
    const saved = (() => { try { return JSON.parse(localStorage.getItem(store)) || {}; } catch { return {}; } })();
    const history = saved.history || [];
    const silverRes = await api('GET', P('/silver'));
    if (!current()) return;
    const silver = silverRes.ok ? silverRes.data : null;

    const { list, content } = split(main, 'SQL editor');
    list.classList.add('sql-side');

    // The tables, with their columns: click a name to put it in the editor.
    const tables = silver?.tables || [];
    list.append(h('div', { class: 'sql-side-title' }, 'Tables'));
    for (const t of tables) {
      const cols = h('div', { class: 'sql-cols', hidden: true },
        t.columns.map((c) => h('button', { type: 'button', class: 'sql-col', onclick: () => insert(c.name) },
          h('span', { class: 'mono' }, c.name), h('em', null, c.type))));
      const caret = h('button', { type: 'button', class: 'db-caret', 'aria-expanded': 'false', 'aria-label': `Columns of ${t.table}`,
        onclick: () => { cols.hidden = !cols.hidden; caret.setAttribute('aria-expanded', String(!cols.hidden)); } }, icon('caret-right', 13));
      list.append(h('div', { class: 'sql-table' },
        h('div', { class: 'db-folder-row' }, caret,
          h('button', { type: 'button', class: 'sub-item', title: `Insert ${t.sqlName}`, onclick: () => insert(t.sqlName) },
            icon('table', 15), h('span', { class: 'sub-label mono' }, t.sqlName))),
        cols));
    }
    if (!tables.length) list.append(h('div', { class: 'hint db-empty' }, 'No tables yet.'));
    if (history.length) {
      list.append(h('div', { class: 'sql-side-title' }, 'History'));
      for (const item of history.slice(0, 12)) {
        list.append(h('button', { type: 'button', class: 'sub-item sql-hist', title: item.sql, onclick: () => { setText(item.sql); input.focus(); } },
          h('span', { class: 'sub-label mono' }, item.sql.replace(/\s+/g, ' ').slice(0, 60)), h('span', { class: 'sub-meta' }, ago(item.at))));
      }
    }

    const page = h('div', { class: 'page sql-page' });
    content.append(page);
    page.append(h('header', { class: 'page-head' },
      h('div', null, h('h1', null, 'SQL editor'),
        h('p', { class: 'hint' }, 'Query with all of PostgreSQL. Changes go through Anchorbase: each row is checked and audited, agents’ changes wait for approval, and you review what will change before it runs.'))));

    if (!silver?.enabled) {
      page.append(empty('SQL needs silver', silverRes.ok
        ? 'Silver keeps a typed PostgreSQL copy of every table. Turn it on under Data layers, then come back.'
        : silverRes.data?.message || 'This server cannot run SQL.',
        access().manage && silverRes.ok ? btn('Open Data layers', { kind: 'primary', onclick: () => go('layers') }) : null));
      return;
    }

    const first = tables[0]?.sqlName;
    const input = h('textarea', { class: 'sql-input', spellcheck: 'false', autocomplete: 'off', 'aria-label': 'SQL',
      autocapitalize: 'off' });
    input.value = saved.current ?? (first ? `select *\nfrom ${first}\norder by _updated_at desc\nlimit 50;` : 'select now();');
    const layer = h('pre', { class: 'sql-layer', 'aria-hidden': 'true' });
    const paint = () => { layer.replaceChildren(...sqlSpans(input.value)); layer.scrollTop = input.scrollTop; layer.scrollLeft = input.scrollLeft; };
    const remember = () => localStorage.setItem(store, JSON.stringify({ current: input.value, history }));
    function setText(text) { input.value = text; paint(); remember(); }
    function insert(text) {
      const [a, b] = [input.selectionStart, input.selectionEnd];
      input.setRangeText(text, a, b, 'end');
      paint(); remember(); input.focus();
    }
    input.addEventListener('input', () => { paint(); remember(); });
    input.addEventListener('scroll', () => { layer.scrollTop = input.scrollTop; layer.scrollLeft = input.scrollLeft; });
    input.addEventListener('keydown', (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); run(); }
      else if (e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); insert('  '); }
    });
    paint();

    const runBtn = btn('Run', { kind: 'primary', icon: 'play', onclick: () => run() });
    const out = h('div', { class: 'sql-out' });
    page.append(h('div', { class: 'sql-card lacquer' },
      h('div', { class: 'sql-editor' }, layer, input),
      h('div', { class: 'sql-bar' },
        h('span', { class: 'hint' }, h('kbd', null, 'Ctrl'), ' + ', h('kbd', null, 'Enter'), ' to run. Tables are named as in silver: ', h('code', null, 'sales__orders'), ' for sales.orders.'),
        h('span', { class: 'spacer' }),
        btn('Clear', { small: true, onclick: () => { setText(''); input.focus(); } }),
        runBtn)),
      out);

    async function call(preview) {
      runBtn.disabled = true;
      out.replaceChildren(h('div', { class: 'sql-running' }, h('i'), h('i'), h('i'), preview ? ' Working out what would change…' : ' Running…'));
      const r = await api('POST', P('/sql'), { query: input.value, preview });
      runBtn.disabled = false;
      if (!r.ok) { out.replaceChildren(h('div', { class: 'sql-result error' }, h('div', { class: 'sql-msg' }, icon('warning', 18), r.data?.message || 'It did not run.'))); return null; }
      return r.data.results;
    }

    async function run() {
      const sql = input.value.trim();
      if (!sql) return;
      history.splice(0, history.length, { sql, at: new Date().toISOString() }, ...history.filter((x) => x.sql !== sql).slice(0, 19));
      remember();
      if (!sqlWrites(sql)) { const results = await call(false); if (results) draw(results); return; }

      // Changes: show what would happen first.
      const plan = await call(true);
      if (!plan) return;
      const failed = plan.some((x) => x.kind === 'error');
      const apply = btn('Apply changes', { kind: 'primary', icon: 'check', disabled: failed, onclick: async () => {
        const results = await call(false);
        if (results) { draw(results); if (results.some((x) => x.kind === 'schema')) state.tables.collection = null; refreshCount(); }
      } });
      out.replaceChildren(
        h('div', { class: 'sql-review' },
          h('div', { class: 'sql-review-head' }, icon('seal-check', 20),
            h('div', null, h('strong', null, failed ? 'This would not run' : 'Review before it runs'),
              h('p', null, failed ? 'Fix the statement marked below, then run again.' : 'Nothing has changed yet. Each change is written through Anchorbase and recorded in the audit log; a dropped table can be restored.')),
            h('span', { class: 'spacer' }), btn('Cancel', { small: true, onclick: () => out.replaceChildren() }), apply)),
        ...plan.map(result));
      if (!failed) apply.focus();
    }

    function draw(results) { out.replaceChildren(...results.map(result)); }

    function result(x) {
      const headText = x.kind === 'read' ? `${x.count.toLocaleString('en-NZ')} ${x.count === 1 ? 'row' : 'rows'}${x.truncated ? ' (more not shown)' : ''}`
        : x.kind === 'error' ? 'Did not run' : x.message || '';
      const ico = x.kind === 'error' ? 'warning' : x.kind === 'read' ? 'table' : x.kind === 'schema' ? 'tree-structure' : x.kind === 'skip' ? 'arrow-right' : 'pencil-simple';
      const box = h('article', { class: `sql-result ${x.kind}` },
        h('div', { class: 'sql-msg' }, icon(ico, 17), h('span', null, headText), h('span', { class: 'spacer' }), x.ms != null ? h('span', { class: 'hint' }, `${x.ms} ms`) : null),
        h('pre', { class: 'sql-stmt mono' }, x.sql));
      if (x.error) box.append(h('div', { class: 'error-text' }, x.error));
      if (x.kind === 'read' && x.columns?.length) box.append(resultTable(x.columns.map((c) => c.name), x.rows));
      if (x.kind === 'write' && x.sample?.length) {
        const keys = [...new Set(x.sample.flatMap((o) => Object.keys(o)))];
        box.append(resultTable(keys, x.sample.map((o) => keys.map((k) => o[k] ?? null))),
          x.count > x.sample.length ? h('div', { class: 'hint' }, `and ${(x.count - x.sample.length).toLocaleString('en-NZ')} more`) : null);
      }
      if (x.pending > 0) box.append(btn('Open Approvals', { small: true, icon: 'seal-check', onclick: () => go('approvals') }));
      return box;
    }

    requestAnimationFrame(() => { input.focus(); input.setSelectionRange(input.value.length, input.value.length); });
  }

  // ---------------------------------------------------------------- Edge functions and cron

  const JS_WORDS = new Set(('export default async await function return const let var if else for of in while do break continue new class extends ' +
    'try catch finally throw typeof instanceof null undefined true false this switch case import from yield delete void').split(' '));
  const JS_GLOBALS = new Set(['db', 'fetch', 'secrets', 'console', 'Response', 'req', 'ctx', 'JSON', 'Math', 'Date', 'Object', 'Array', 'Promise']);

  /** JavaScript as coloured spans, like sqlSpans. */
  function jsSpans(text) {
    const out = [];
    const re = /(\/\/[^\n]*|\/\*[\s\S]*?(?:\*\/|$))|('(?:[^'\\\n]|\\.)*'?|"(?:[^"\\\n]|\\.)*"?|`(?:[^`\\]|\\.)*`?)|(\b\d+(?:\.\d+)?\b)|([A-Za-z_$][A-Za-z0-9_$]*)|([\s\S])/g;
    let m;
    let plain = '';
    const flush = () => { if (plain) { out.push(document.createTextNode(plain)); plain = ''; } };
    while ((m = re.exec(text))) {
      const [all, comment, str, num, word] = m;
      const cls = comment ? 'sq-c' : str ? 'sq-s' : num ? 'sq-n' : word && JS_WORDS.has(word) ? 'sq-k' : word && JS_GLOBALS.has(word) ? 'sq-i' : null;
      if (!cls) { plain += all; continue; }
      flush();
      out.push(h('span', { class: cls }, all));
    }
    flush();
    out.push(document.createTextNode('\n'));
    return out;
  }

  /** A code box with coloured text: a transparent textarea over a highlighted layer. */
  function codeEditor(value, spans, label, onChange) {
    const input = h('textarea', { class: 'sql-input', spellcheck: 'false', autocomplete: 'off', autocapitalize: 'off', 'aria-label': label });
    input.value = value;
    const layer = h('pre', { class: 'sql-layer', 'aria-hidden': 'true' });
    const paint = () => { layer.replaceChildren(...spans(input.value)); layer.scrollTop = input.scrollTop; layer.scrollLeft = input.scrollLeft; };
    input.addEventListener('input', () => { paint(); onChange?.(input.value); });
    input.addEventListener('scroll', () => { layer.scrollTop = input.scrollTop; layer.scrollLeft = input.scrollLeft; });
    input.addEventListener('keydown', (e) => {
      if (e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); input.setRangeText('  ', input.selectionStart, input.selectionEnd, 'end'); paint(); onChange?.(input.value); }
    });
    paint();
    const el = h('div', { class: 'sql-editor' }, layer, input);
    el.input = input;
    return el;
  }

  const CRON_PRESETS = [
    ['Off', ''], ['Every 5 min', '*/5 * * * *'], ['Every hour', '0 * * * *'], ['Daily 9:00', '0 9 * * *'], ['Weekdays 9:00', '0 9 * * 1-5'], ['Midnight', '0 0 * * *'],
  ];

  async function viewFunctions(main, current) {
    const s = state.functions || (state.functions = { name: null });
    const [res, topicsRes, failedRes] = await Promise.all([api('GET', P('/functions')), api('GET', P('/streams/topics')), api('GET', P('/jobs?status=failed&limit=500'))]);
    if (!current()) return;
    const failedJobs = failedRes.ok ? failedRes.data.length : 0;
    const topicNames = topicsRes.ok ? topicsRes.data.filter((t) => t.kind !== 'audit').map((t) => t.name) : [];
    const fns = res.ok ? res.data : [];
    if (s.name && !fns.some((f) => f.name === s.name)) s.name = null;
    if (!s.name && fns.length) s.name = fns[0].name;

    const { list, content } = split(main, 'Edge functions', iconBtn('plus', 'New function', () => newFunctionDrawer()));
    for (const f of fns) {
      const dot = h('span', { class: `fn-dot ${!f.enabled ? 'off' : f.lastStatus || 'new'}`, title: !f.enabled ? 'Off' : f.lastStatus ? `Last run: ${f.lastStatus}` : 'Not run yet' });
      list.append(h('button', { type: 'button', class: 'sub-item fn-item', 'aria-current': f.name === s.name ? 'true' : null, onclick: () => { s.name = f.name; show(); } },
        dot, h('span', { class: 'sub-label mono' }, f.name),
        f.schedule && f.enabled ? h('span', { class: 'sub-meta', title: f.scheduleText }, icon('clock-countdown', 14)) : null,
        f.topic && f.enabled ? h('span', { class: 'sub-meta', title: `Runs on ${f.topic}` }, icon('waves', 14)) : null,
        f.public ? h('span', { class: 'sub-meta', title: 'Public: callable without a key' }, icon('globe-hemisphere-west', 14)) : null));
    }
    list.append(h('button', { type: 'button', class: 'sub-item db-new', onclick: () => newFunctionDrawer() }, icon('plus', 14), h('span', { class: 'sub-label' }, 'New function')),
      h('button', { type: 'button', class: 'sub-item db-new', onclick: () => secretsDrawer() }, icon('key', 14), h('span', { class: 'sub-label' }, 'Secrets')),
      h('button', { type: 'button', class: `sub-item db-new${failedJobs ? ' db-bin' : ''}`, onclick: () => jobsDrawer(failedJobs ? 'failed' : '') },
        icon('clock-counter-clockwise', 14), h('span', { class: 'sub-label' }, 'Jobs'),
        failedJobs ? h('span', { class: 'sub-meta', title: `${plural(failedJobs, 'job')} failed and waiting for you` }, String(failedJobs)) : null));

    const page = h('div', { class: 'page fn-page' });
    content.append(page);
    if (!fns.length) {
      page.append(h('header', { class: 'page-head' }, h('div', null, h('h1', null, 'Edge functions'))),
        empty('No functions yet', 'A function is JavaScript that runs on a request to its own address, on a schedule (cron), or from here. It reads and writes your tables through Anchorbase, so every change it makes is in the audit log.',
          btn('New function', { kind: 'primary', icon: 'plus', onclick: () => newFunctionDrawer() })));
      return;
    }

    const f = fns.find((x) => x.name === s.name);
    const draft = { ...f };
    let dirty = false;
    const save = btn('Save', { kind: 'primary', icon: 'check', disabled: true, onclick: async () => {
      save.disabled = true;
      const r = await api('PATCH', P(`/functions/${enc(f.name)}`), {
        code: draft.code, description: draft.description ?? '', enabled: draft.enabled, public: draft.public, approval: draft.approval,
        timeoutSeconds: Number(draft.timeoutSeconds) || 10, schedule: draft.schedule ?? '', timeZone: draft.timeZone ?? '', topic: draft.topic ?? '',
        retries: Number(draft.retries) || 0, missedRuns: draft.missedRuns, jobTimeoutSeconds: Number(draft.jobTimeoutSeconds) || 300, concurrency: Number(draft.concurrency) || 1,
      });
      if (!r.ok) { toast(r.data?.message || 'Could not save it.'); save.disabled = false; return; }
      toast(r.data.nextRunAt ? `Saved. Next run ${fmtTime(r.data.nextRunAt)}.` : 'Saved.');
      dirty = false;
      show();
    } });
    const touch = () => { dirty = true; save.disabled = false; };
    state.cleanups.push(() => { if (dirty) toast('Changes to the function were not saved.'); });

    const url = `${location.origin}/v1/projects/${state.me.project.id}/functions/${f.name}/invoke`;
    page.append(h('header', { class: 'page-head fn-head' },
      h('div', null,
        h('div', { class: 'schema-eyebrow' }, icon('lightning', 14), h('span', null, 'Edge function')),
        h('h1', { class: 'mono' }, f.name),
        h('p', { class: 'hint' }, f.lastRunAt ? `Last run ${ago(f.lastRunAt)}: ${f.lastStatus}. ` : 'Not run yet. ', `Changed ${ago(f.updatedAt)} by ${f.updatedBy}.`)),
      h('div', { class: 'page-actions' },
        btn('Delete', { kind: 'danger', small: true, onclick: (e) => confirmInline(e.currentTarget.parentElement, `Delete ${f.name}`, async () => {
          const r = await api('DELETE', P(`/functions/${enc(f.name)}`));
          toast(r.ok ? `Deleted ${f.name}.` : r.data?.message || 'Could not delete it.');
          dirty = false; s.name = null; show();
        }) }),
        save)));

    // Where it lives, and whether it needs a key.
    page.append(h('section', { class: 'fn-url lacquer' },
      h('div', { class: 'fn-url-row' }, h('span', { class: 'pill neutral' }, 'POST'), h('code', { class: 'fn-url-text' }, url),
        iconBtn('copy', 'Copy the address', () => copyText(url, 'Address copied.'))),
      h('div', { class: 'fn-toggles' },
        toggle('On', draft.enabled, (v) => { draft.enabled = v; touch(); }, 'Off: requests get 409 and the schedule pauses.'),
        toggle('Public', draft.public, (v) => { draft.public = v; touch(); }, 'Callable without a key, for webhooks from other services.'),
        toggle('Changes need approval', draft.approval, (v) => { draft.approval = v; touch(); }, 'Its row changes wait in Approvals, like an agent’s.'))));

    // The code.
    const editor = codeEditor(draft.code, jsSpans, 'Function code', (v) => { draft.code = v; touch(); });
    editor.classList.add('fn-code');
    page.append(h('section', { class: 'sql-card lacquer' }, editor,
      h('div', { class: 'sql-bar' }, h('span', { class: 'hint' },
        h('code', null, 'db.table(\'orders\').list({ filter })'), ' · ', h('code', null, '.get(id)'), ' · ', h('code', null, '.insert(data)'), ' · ',
        h('code', null, '.update(id, data)'), ' · ', h('code', null, 'db.sql(query)'), ' · ', h('code', null, 'fetch(url)'), ' · ', h('code', null, 'secrets.NAME')))));

    // Schedule (cron), time zone and time limit.
    const cron = h('input', { id: 'fn-cron', type: 'text', class: 'mono', value: draft.schedule || '', placeholder: 'minute hour day month weekday, e.g. */15 * * * *', spellcheck: 'false',
      oninput: () => { draft.schedule = cron.value.trim() || null; touch(); markPresets(); } });
    const presets = h('div', { class: 'chips' });
    const markPresets = () => presets.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String((b.dataset.cron || '') === (cron.value.trim()))));
    presets.append(...CRON_PRESETS.map(([label, value]) => h('button', { type: 'button', class: 'chip', 'data-cron': value, onclick: () => { cron.value = value; draft.schedule = value || null; touch(); markPresets(); } }, label)));
    markPresets();
    const mine = Intl.DateTimeFormat().resolvedOptions().timeZone;
    const zone = h('input', { id: 'fn-zone', type: 'text', value: draft.timeZone || '', placeholder: 'UTC', oninput: () => { draft.timeZone = zone.value.trim() || null; touch(); } });
    const limit = h('input', { id: 'fn-limit', type: 'number', min: '1', max: '60', value: String(draft.timeoutSeconds), oninput: () => { draft.timeoutSeconds = limit.value; touch(); } });
    const topicList = h('datalist', { id: 'fn-topics' }, topicNames.map((n) => h('option', { value: n })));
    const topic = h('input', { id: 'fn-topic', type: 'text', class: 'mono', list: 'fn-topics', value: draft.topic || '', placeholder: 'orders.events or table.orders', spellcheck: 'false',
      oninput: () => { draft.topic = topic.value.trim() || null; touch(); } });
    page.append(h('section', { class: 'fn-grid' },
      h('div', { class: 'fn-panel lacquer' },
        h('h3', null, icon('clock-countdown', 18), 'Schedule'),
        h('p', { class: 'hint' }, f.schedule && f.enabled ? `${f.scheduleText}. Next run ${f.nextRunAt ? fmtTime(f.nextRunAt) : 'not set'}.` : 'Runs only when called. Give it a schedule to run it like cron.'),
        presets, field('Cron', cron, null, 'fn-cron'),
        h('div', { class: 'fn-two' }, field('Time zone', zone, h('span', null, 'Blank is UTC. ', mine && mine !== 'UTC' ? h('button', { type: 'button', class: 'linkish', onclick: () => { zone.value = mine; draft.timeZone = mine; touch(); } }, `Use ${mine}`) : null), 'fn-zone'), field('Request time limit (s)', limit, 'Up to 60. Jobs have their own.', 'fn-limit')),
        field('Runs on topic', h('div', null, topic, topicList), 'Each batch of new messages runs it, with {topic, messages} as the request body. A table’s changes too: table.orders. Blank: not run by a topic.', 'fn-topic')),
      jobsPanel(f, draft, touch),
      testPanel(f, draft)));

    // Its jobs, then recent runs.
    const jobList = h('div', { class: 'fn-runs' }, h('div', { class: 'hint' }, 'Loading…'));
    const runs = h('div', { class: 'fn-runs' }, h('div', { class: 'hint' }, 'Loading…'));
    page.append(h('section', null, h('div', { class: 'section-title' }, 'Jobs',
      btn('Queue a job', { small: true, icon: 'plus', onclick: () => queueJobDrawer(f, () => show()) })), jobList),
    h('section', null, h('div', { class: 'section-title' }, 'Recent runs'), runs));
    const [j, r] = await Promise.all([api('GET', P(`/jobs?function=${enc(f.name)}&limit=30`)), api('GET', P(`/functions/${enc(f.name)}/runs`))]);
    if (!current()) return;
    jobList.replaceChildren(...(j.ok && j.data.length ? j.data.map((x) => jobRow(x, () => show())) : [h('div', { class: 'hint' }, 'No jobs. Queue one here, from code with jobs.enqueue(), or give the function a schedule.')]));
    runs.replaceChildren(...(r.ok && r.data.length ? r.data.map(runRow) : [h('div', { class: 'hint' }, 'No runs yet.')]));
  }

  const JOB_STATUS = { queued: 'pending', running: 'sent', succeeded: 'applied', failed: 'failed', cancelled: 'neutral' };

  /** One job: when, which attempt, why it failed, and what can be done about it. */
  function jobRow(j, after, showFunction) {
    const when = j.status === 'queued'
      ? (j.attempts ? `try ${j.attempts + 1} of ${j.maxAttempts} ${fmtTime(j.runAt)}` : new Date(toDate(j.runAt)) > Date.now() ? `runs ${fmtTime(j.runAt)}` : 'due now')
      : j.status === 'running' ? `started ${ago(j.startedAt)}`
        : `${j.status} ${ago(j.finishedAt || j.startedAt || j.createdAt)}`;
    const actions = h('span', { class: 'row-gap' });
    const act = (label, path, kind) => btn(label, { small: true, kind, onclick: async (e) => {
      e.stopPropagation();
      const x = await api('POST', P(`/jobs/${enc(j.id)}/${path}`));
      toast(x.ok ? (path === 'retry' ? 'Queued again.' : 'Cancelled.') : x.data?.message || 'Could not do that.');
      after?.();
    } });
    if (j.status === 'failed' || j.status === 'cancelled') actions.append(act('Retry', 'retry', 'primary'));
    if (j.status === 'queued' || j.status === 'failed') actions.append(act('Cancel', 'cancel'));
    const detail = h('pre', { class: 'fn-logs mono', hidden: true },
      [j.lastError ? `Last error: ${j.lastError}` : null, j.payload != null ? `Payload: ${JSON.stringify(j.payload, null, 2)}` : 'No payload.',
        j.scheduledFor ? `For the run due ${fmtTime(j.scheduledFor)}` : null, j.key ? `Key: ${j.key}` : null, `Queued by ${j.createdBy}, ${fmtTime(j.createdAt)}`, j.id].filter(Boolean).join('\n'));
    return h('div', { class: 'fn-run' },
      h('div', { class: 'fn-run-head', role: 'button', tabindex: '0', 'aria-expanded': 'false',
        onclick: (e) => { detail.hidden = !detail.hidden; e.currentTarget.setAttribute('aria-expanded', String(!detail.hidden)); },
        onkeydown: (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); e.currentTarget.click(); } } },
      pill(j.status, JOB_STATUS[j.status] || 'neutral'),
      icon(j.trigger === 'schedule' ? 'clock-countdown' : 'clock-counter-clockwise', 15),
      showFunction ? h('span', { class: 'mono' }, j.function) : h('span', null, j.trigger === 'schedule' ? 'schedule' : 'job'),
      h('span', { class: 'hint' }, `${j.attempts}/${j.maxAttempts}`),
      j.lastError && j.status !== 'succeeded' ? h('span', { class: 'hint fn-job-error', title: j.lastError }, j.lastError) : null,
      h('span', { class: 'spacer' }), h('span', { class: 'hint' }, when), actions),
      detail);
  }

  /** Retries, missed runs, how long a job may take and how many run at once. */
  function jobsPanel(f, draft, touch) {
    const retries = h('input', { id: 'fn-retries', type: 'number', min: '0', max: '24', value: String(draft.retries ?? 0), oninput: () => { draft.retries = retries.value; touch(); } });
    const jobLimit = h('input', { id: 'fn-joblimit', type: 'number', min: '1', value: String(draft.jobTimeoutSeconds ?? 300), oninput: () => { draft.jobTimeoutSeconds = jobLimit.value; touch(); } });
    const atOnce = h('input', { id: 'fn-atonce', type: 'number', min: '1', max: '1000', value: String(draft.concurrency ?? 5), oninput: () => { draft.concurrency = atOnce.value; touch(); } });
    const missed = h('div');
    const drawMissed = () => missed.replaceChildren(seg([{ value: 'once', label: 'Run once' }, { value: 'each', label: 'Run each' }, { value: 'skip', label: 'Skip' }],
      draft.missedRuns || 'once', (v) => { draft.missedRuns = v; touch(); drawMissed(); }, 'Missed scheduled runs'));
    drawMissed();
    const explain = { once: 'One run makes up for any missed while every server was down.', each: 'Every missed run is made up, oldest first.', skip: 'A run more than 5 minutes late is dropped.' };
    return h('div', { class: 'fn-panel lacquer' },
      h('h3', null, icon('clock-counter-clockwise', 18), 'Jobs and retries'),
      h('p', { class: 'hint' }, 'Scheduled runs are jobs, and so is anything queued to run later. A job that fails waits and is tried again; out of tries, it waits for you under Jobs.'),
      h('div', { class: 'fn-two' }, field('Retries', retries, 'Tries after the first, if it fails.', 'fn-retries'), field('At once', atOnce, 'Its jobs running together, on every server.', 'fn-atonce')),
      field('Job time limit (s)', jobLimit, 'Longer than a request may take.', 'fn-joblimit'),
      h('div', { class: 'group' }, h('div', { class: 'field' }, 'Missed scheduled runs'), missed, h('div', { class: 'hint field-hint' }, explain[draft.missedRuns || 'once'])),
      h('div', { class: 'row-gap' }, btn('Queue a job', { small: true, icon: 'plus', onclick: () => queueJobDrawer(f, () => show()) })));
  }

  function queueJobDrawer(f, after) {
    drawer(`Queue a job: ${f.name}`, 'It runs in the background with this payload as its request body, now or later, and is tried again if it fails.', ({ body, foot, close }) => {
      let payload = '{\n  "hello": "world"\n}';
      const editor = codeEditor(payload, (x) => [document.createTextNode(x + '\n')], 'Job payload', (v) => { payload = v; });
      editor.classList.add('fn-body');
      let when = 'now';
      const amount = h('input', { id: 'qj-amount', type: 'number', min: '1', value: '15', 'aria-label': 'How long from now' });
      let unit = '60';
      const at = h('input', { id: 'qj-at', type: 'datetime-local', 'aria-label': 'When to run it' });
      const whenBox = h('div');
      const drawWhen = () => whenBox.replaceChildren(
        seg([{ value: 'now', label: 'Now' }, { value: 'in', label: 'In…' }, { value: 'at', label: 'At…' }], when, (v) => { when = v; drawWhen(); }, 'When'),
        when === 'in' ? h('div', { class: 'fn-two qj-when' }, amount, seg([{ value: '60', label: 'minutes' }, { value: '3600', label: 'hours' }, { value: '86400', label: 'days' }], unit, (v) => { unit = v; drawWhen(); }, 'Unit')) : null,
        when === 'at' ? h('div', { class: 'qj-when' }, at) : null);
      drawWhen();
      const attempts = h('input', { id: 'qj-attempts', type: 'number', min: '1', max: '25', value: String(1 + (f.retries || 0)) });
      const key = h('input', { id: 'qj-key', type: 'text', placeholder: 'invoice-7 (optional)', spellcheck: 'false' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const go_ = btn('Queue it', { kind: 'primary', icon: 'plus', onclick: async () => {
        go_.disabled = true;
        error.textContent = '';
        let value = null;
        if (payload.trim()) { try { value = JSON.parse(payload); } catch { value = payload; } }
        const req = { function: f.name, payload: value, maxAttempts: Number(attempts.value) || 1, key: key.value.trim() || undefined };
        if (when === 'in') req.delaySeconds = Math.round((Number(amount.value) || 0) * Number(unit));
        if (when === 'at') {
          if (!at.value) { error.textContent = 'Pick when to run it.'; go_.disabled = false; return; }
          req.runAt = new Date(at.value).toISOString();
        }
        const r = await api('POST', P('/jobs'), req);
        if (!r.ok) { error.textContent = r.data?.message || 'It was not queued.'; go_.disabled = false; return; }
        close();
        toast(r.data.status === 'pending_approval' ? 'Waiting for approval.' : r.data.job && new Date(toDate(r.data.job.runAt)) > Date.now() + 5000 ? `Queued for ${fmtTime(r.data.job.runAt)}.` : 'Queued.');
        after?.();
      } });
      body.append(h('div', { class: 'group' }, h('div', { class: 'field' }, 'Payload'), editor, h('div', { class: 'hint field-hint' }, 'JSON, or any text. The function reads it with await req.json().')),
        h('div', { class: 'group' }, h('div', { class: 'field' }, 'When'), whenBox),
        h('div', { class: 'fn-two' }, field('Tries', attempts, 'In all, if it keeps failing.', 'qj-attempts'), field('Key', key, 'The same key is never queued twice.', 'qj-key')), error);
      foot.append(btn('Cancel', { onclick: close }), go_);
    });
  }

  /** Every function's jobs, newest first: what is waiting, running, done or failed. */
  function jobsDrawer(status) {
    drawer('Jobs', 'Every function’s jobs. A failed job has used all its tries: fix what it needs, then retry it, or cancel it.', ({ body }) => {
      let current = status || '';
      const filter = h('div');
      const rows = h('div', { class: 'fn-runs' });
      async function draw() {
        filter.replaceChildren(seg([{ value: '', label: 'All' }, { value: 'queued', label: 'Waiting' }, { value: 'running', label: 'Running' }, { value: 'failed', label: 'Failed' }, { value: 'succeeded', label: 'Done' }],
          current, (v) => { current = v; draw(); }, 'Status'));
        const r = await api('GET', P(`/jobs?limit=200${current ? `&status=${current}` : ''}`));
        rows.replaceChildren(...(r.ok && r.data.length ? r.data.map((j) => jobRow(j, draw, true)) : [h('div', { class: 'hint' }, current === 'failed' ? 'No failed jobs.' : 'No jobs.')]));
      }
      body.append(filter, rows);
      draw();
    }, true);
  }

  function runRow(run) {
    const detail = h('pre', { class: 'fn-logs mono', hidden: true }, [run.error, run.logs].filter(Boolean).join('\n') || 'Nothing logged.');
    const trig = run.trigger === 'schedule' ? 'clock-countdown' : run.trigger === 'studio' ? 'play' : run.trigger === 'job' ? 'clock-counter-clockwise' : run.trigger === 'topic' ? 'waves' : 'arrow-right';
    return h('div', { class: 'fn-run' },
      h('button', { type: 'button', class: 'fn-run-head', 'aria-expanded': 'false', onclick: (e) => { detail.hidden = !detail.hidden; e.currentTarget.setAttribute('aria-expanded', String(!detail.hidden)); } },
        h('span', { class: `fn-dot ${run.status}` }), icon(trig, 15), h('span', null, run.trigger),
        run.statusCode ? h('span', { class: 'mono hint' }, String(run.statusCode)) : null,
        h('span', { class: 'spacer' }), h('span', { class: 'hint' }, `${run.ms} ms · ${ago(run.startedAt)}`), icon('caret-down', 14)),
      detail);
  }

  function testPanel(f, draft) {
    const s = state.functions;
    s.test = s.test || { method: 'POST', body: '{\n  "hello": "world"\n}' };
    const body = codeEditor(s.test.body, (t) => [document.createTextNode(t + '\n')], 'Test request body', (v) => { s.test.body = v; });
    body.classList.add('fn-body');
    const out = h('div', { class: 'fn-out' });
    const run = btn('Run', { kind: 'primary', icon: 'play', small: true, onclick: async () => {
      run.disabled = true;
      out.replaceChildren(h('div', { class: 'sql-running' }, h('i'), h('i'), h('i'), ' Running…'));
      let payload = s.test.body;
      try { payload = s.test.body.trim() ? JSON.parse(s.test.body) : null; } catch { /* sent as text */ }
      const r = await api('POST', P(`/functions/${enc(f.name)}/test`), { method: s.test.method, body: payload, code: draft.code });
      run.disabled = false;
      if (!r.ok) { out.replaceChildren(h('div', { class: 'error-text' }, r.data?.message || 'It did not run.')); return; }
      const x = r.data;
      let shown = x.body;
      try { shown = JSON.stringify(JSON.parse(x.body), null, 2); } catch { /* not JSON */ }
      out.replaceChildren(
        h('div', { class: 'sql-msg' }, h('span', { class: `fn-dot ${x.status}` }), h('span', null, x.status === 'ok' ? `${x.statusCode}` : x.status), h('span', { class: 'spacer' }), h('span', { class: 'hint' }, `${x.ms} ms`)),
        x.error ? h('pre', { class: 'fn-logs mono bad' }, x.error) : h('pre', { class: 'fn-logs mono' }, shown || '(empty)'),
        x.logs ? h('pre', { class: 'fn-logs mono' }, x.logs) : null);
    } });
    return h('div', { class: 'fn-panel lacquer' },
      h('h3', null, icon('play', 18), 'Try it'),
      h('p', { class: 'hint' }, 'Runs the code in the editor, saved or not, as a request. Its changes are real and audited.'),
      seg(['GET', 'POST', 'PUT', 'PATCH', 'DELETE'].map((m) => ({ value: m, label: m })), s.test.method, (v) => { s.test.method = v; }, 'Method'),
      body, h('div', { class: 'row-gap' }, run), out);
  }

  function newFunctionDrawer() {
    drawer('New function', 'JavaScript that runs on a request, on a schedule, or from here. Name it as you would call it.', ({ body, foot, close }) => {
      const name = h('input', { id: 'nf-name', type: 'text', placeholder: 'send-digest', autocomplete: 'off', spellcheck: 'false' });
      const desc = h('input', { id: 'nf-desc', type: 'text', placeholder: 'What it does' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const create = btn('Create', { kind: 'primary', icon: 'plus', onclick: async () => {
        create.disabled = true;
        const r = await api('POST', P('/functions'), { name: name.value.trim(), description: desc.value.trim() });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not create it.'; create.disabled = false; return; }
        close();
        state.functions = { ...(state.functions || {}), name: r.data.name };
        go('functions');
      } });
      body.append(field('Name', name, 'Lower case, digits, - and _. It becomes part of its address.', 'nf-name'), field('Description', desc, null, 'nf-desc'), error);
      foot.append(btn('Cancel', { onclick: close }), create);
    });
  }

  function secretsDrawer() {
    drawer('Secrets', 'Values your functions read as secrets.NAME, such as API keys. They are stored encrypted and never shown again; the audit log records only that one changed.', ({ body }) => {
      const list = h('div', { class: 'stack' });
      const name = h('input', { type: 'text', placeholder: 'STRIPE_KEY', 'aria-label': 'Secret name', autocomplete: 'off', spellcheck: 'false' });
      const value = h('input', { type: 'password', placeholder: 'Value', 'aria-label': 'Secret value', autocomplete: 'new-password' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      async function draw() {
        const r = await api('GET', P('/function-secrets'));
        list.replaceChildren(...(r.ok && r.data.length ? r.data.map((x) => {
          const actions = h('span');
          actions.append(btn('Remove', { small: true, kind: 'danger', onclick: () => confirmInline(actions, 'Remove', async () => {
            const d = await api('DELETE', P(`/function-secrets/${enc(x.name)}`));
            toast(d.ok ? `Removed ${x.name}.` : d.data?.message || 'Could not remove it.');
            draw();
          }) }));
          return h('div', { class: 'index-row' }, h('div', null, h('div', { class: 'mono' }, x.name), h('div', { class: 'hint' }, `Set ${ago(x.updatedAt)} by ${x.updatedBy}`)), actions);
        }) : [h('div', { class: 'hint' }, 'No secrets yet.')]));
      }
      const add = btn('Save secret', { kind: 'primary', small: true, onclick: async () => {
        error.textContent = '';
        const r = await api('PUT', P(`/function-secrets/${enc(name.value.trim())}`), { value: value.value });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not save it.'; return; }
        toast(`Saved ${name.value.trim()}.`);
        name.value = ''; value.value = '';
        draw();
      } });
      body.append(list, h('div', { class: 'section-title' }, 'Add or replace'), h('div', { class: 'fn-two' }, name, value), h('div', { class: 'row-gap' }, add), error);
      draw();
    });
  }

  // ---------------------------------------------------------------- Streams (Kafka-style topics)

  const RETENTION_CHOICES = [
    { value: '24', label: '1 day' }, { value: '168', label: '7 days' }, { value: '720', label: '30 days' }, { value: '0', label: 'Forever' },
  ];

  const count = (n) => (n == null ? '—' : n >= 1e6 ? `${(n / 1e6).toFixed(1)}M` : n >= 1e4 ? `${Math.round(n / 1e3)}k` : n.toLocaleString('en-NZ'));

  function retentionText(t) {
    if (t.kind !== 'topic') return 'With the audit log';
    if (!t.retentionHours) return 'Forever';
    return t.retentionHours % 24 === 0 ? plural(t.retentionHours / 24, 'day') : plural(t.retentionHours, 'hour');
  }

  function stTile(label, value, sub) {
    return h('div', { class: 'st-tile lacquer' }, h('div', { class: 'tile-label' }, label), h('div', { class: 'tile-value' }, value), sub ? h('div', { class: 'tile-sub' }, sub) : null);
  }

  async function viewStreams(main, current) {
    const s = state.streams || (state.streams = { topic: null, partition: 'all', order: 'newest', live: false, showTables: false });
    const [topicsRes, groupsRes, infoRes] = await Promise.all([api('GET', P('/streams/topics')), api('GET', P('/streams/groups')), api('GET', P('/streams/info'))]);
    if (!current()) return;
    const topics = topicsRes.ok ? topicsRes.data : [];
    const groups = groupsRes.ok ? groupsRes.data : [];
    const info = infoRes.ok ? infoRes.data : null;
    const own = topics.filter((t) => t.kind === 'topic');
    const tables = topics.filter((t) => t.kind === 'table');
    const audit = topics.find((t) => t.kind === 'audit');
    if (s.topic && !topics.some((t) => t.name === s.topic)) s.topic = null;
    if (!s.topic) s.topic = own[0]?.name || null;
    const manage = access().manage;

    const { list, content } = split(main, 'Streams', manage ? iconBtn('plus', 'New topic', () => topicDrawer()) : null);
    const item = (t, label, meta) => h('button', {
      type: 'button', class: 'sub-item', 'aria-current': t.name === s.topic ? 'true' : null,
      onclick: () => { s.topic = t.name; s.live = false; s.partition = 'all'; show(); },
    }, h('span', { class: 'sub-label' }, label ?? t.name), meta != null ? h('span', { class: 'sub-meta' }, meta) : null);

    list.append(h('div', { class: 'sub-group' }, 'Topics'));
    if (!own.length) list.append(h('div', { class: 'sub-empty hint' }, 'None yet.'));
    own.forEach((t) => list.append(item(t, null, count(t.messages))));
    if (manage) list.append(h('button', { type: 'button', class: 'sub-item db-new', onclick: () => topicDrawer() }, icon('plus', 14), h('span', { class: 'sub-label' }, 'New topic')));
    if (tables.length) {
      list.append(h('div', { class: 'sub-group' }, 'Table changes'));
      const shown = s.showTables || tables.length <= 6 ? tables : tables.slice(0, 5);
      shown.forEach((t) => list.append(item(t, t.name.slice('table.'.length))));
      if (shown.length < tables.length) {
        list.append(h('button', { type: 'button', class: 'sub-item db-new', onclick: () => { s.showTables = true; show(); } }, h('span', { class: 'sub-label' }, `All ${tables.length} tables`)));
      }
    }
    if (audit) {
      list.append(h('div', { class: 'sub-group' }, 'Audit'));
      list.append(item(audit, 'audit log', count(audit.messages)));
    }
    if (groups.length) {
      list.append(h('div', { class: 'sub-group' }, 'Consumer groups'));
      groups.forEach((g) => list.append(h('button', { type: 'button', class: 'sub-item st-group-item', onclick: () => groupDrawer(g.name) },
        h('span', { class: `fn-dot ${g.members ? 'ok' : 'off'}`, title: g.members ? `${plural(g.members, 'member')} reading` : 'No one reading now' }),
        h('span', { class: 'sub-label' }, g.name),
        h('span', { class: `sub-meta${g.lag ? ' st-lag' : ''}`, title: g.lag ? `${g.lag.toLocaleString('en-NZ')} messages not read yet` : 'All caught up' }, g.lag ? count(g.lag) : 'caught up'))));
    }

    const page = h('div', { class: 'page fn-page st-page' });
    content.append(page);
    if (!s.topic) {
      page.append(h('header', { class: 'page-head' }, h('div', null, h('h1', null, 'Streams'))),
        empty('No topics yet', 'A topic is a log of messages kept in order, read by any number of consumers at their own pace, the way Kafka works. Agents publish with a grant on topic:<name>, and their messages can wait for your approval. Kafka clients connect too.',
          manage ? btn('New topic', { kind: 'primary', icon: 'plus', onclick: () => topicDrawer() }) : null),
        connectCard(null, info));
      return;
    }

    const tr = await api('GET', P(`/streams/topics/${enc(s.topic)}`));
    if (!current()) return;
    if (!tr.ok) { page.append(empty('Something went wrong', tr.data?.message || 'Could not load the topic.')); return; }
    const t = tr.data;
    const isTopic = t.kind === 'topic';

    const actions = h('div', { class: 'page-actions' });
    const chain = h('span');
    if (isTopic && t.canPublish) {
      actions.append(btn(t.needsApproval ? 'Propose a message' : 'Publish', { kind: 'primary', icon: 'paper-plane-tilt', small: true, onclick: () => publishDrawer(t, () => load()) }));
    }
    if (isTopic) {
      actions.append(btn('Check chain', { small: true, icon: 'shield-check', title: 'Re-hash every message and check each links to the one before', onclick: async (e) => {
        const b = e.currentTarget;
        b.disabled = true;
        const r = await api('GET', P(`/streams/topics/${enc(t.name)}/verify`));
        b.disabled = false;
        if (!r.ok) { toast(r.data?.message || 'Could not check it.'); return; }
        const bad = r.data.partitions.find((x) => !x.valid);
        chain.replaceChildren(bad
          ? pill(`broken in P${bad.partition} at ${bad.brokenAt ?? 'the end'}`, 'bad')
          : pill(`${count(r.data.messages)} messages intact`, 'ok'));
        if (bad) toast(`Partition ${bad.partition}: ${bad.problem}`);
      } }));
    }
    if (isTopic && manage) {
      actions.append(btn('Settings', { small: true, icon: 'gear-six', onclick: () => topicDrawer(t) }),
        btn('Delete', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, `Delete ${t.name} and its messages`, async () => {
          const r = await api('DELETE', P(`/streams/topics/${enc(t.name)}`));
          toast(r.ok ? `Deleted ${t.name}.` : r.data?.message || 'Could not delete it.');
          s.topic = null;
          show();
        }) }));
    }

    const what = isTopic ? 'Topic' : t.kind === 'table' ? 'Table changes' : 'Audit log';
    page.append(h('header', { class: 'page-head fn-head' },
      h('div', null,
        h('div', { class: 'schema-eyebrow' }, icon('waves', 14), h('span', null, what), chain),
        h('h1', { class: 'mono' }, t.name),
        h('p', { class: 'hint' }, t.description || (isTopic ? `Made ${ago(t.createdAt)} by ${t.createdBy}.` : ''),
          isTopic && t.needsApproval ? ' Your messages here wait for approval.' : '')),
      actions));

    page.append(h('div', { class: 'st-tiles' },
      stTile('Messages kept', count(t.messages), isTopic ? 'across every partition' : t.kind === 'table' ? 'one per row change' : 'one per change'),
      stTile('Partitions', String(t.partitions), isTopic ? 'a key always lands in the same one' : 'in commit order'),
      stTile('Kept for', retentionText(t), t.retentionMessages ? `at most ${count(t.retentionMessages)} a partition` : null),
      stTile('Last message', t.lastAt ? ago(t.lastAt) : isTopic ? 'none yet' : '—', null)));

    if (isTopic && t.partitionHeads?.length) {
      const most = Math.max(1, ...t.partitionHeads.map((x) => x.messages));
      page.append(h('section', { class: 'st-parts lacquer', 'aria-label': 'Partitions' }, t.partitionHeads.map((x) => {
        const fill = h('i');
        fill.style.width = `${Math.max(x.messages ? 2 : 0, (x.messages / most) * 100)}%`;
        return h('div', { class: 'st-part', title: x.end ? `Offsets ${x.start} to ${x.end - 1}. Head ${x.head?.slice(0, 16)}…` : 'Empty' },
          h('span', { class: 'st-part-n mono' }, `P${x.partition}`),
          h('span', { class: 'st-part-bar' }, fill),
          h('span', { class: 'st-part-num mono' }, count(x.messages)),
          h('span', { class: 'hint mono st-part-off' }, x.end > x.start ? `${x.start}–${x.end - 1}` : 'empty'));
      })));
    }

    // The messages: newest or oldest first, one partition or all, and live.
    const rows = h('div', { class: 'st-rows' }, h('div', { class: 'hint st-none' }, 'Loading…'));
    const bar = h('div', { class: 'st-bar' });
    let next = {};
    let liveRun = 0;
    function drawBar() {
      const parts = t.partitions > 1
        ? seg([{ value: 'all', label: 'All' }, ...Array.from({ length: Math.min(t.partitions, 16) }, (_, i) => ({ value: String(i), label: `P${i}` }))],
          s.partition, (v) => { s.partition = v; drawBar(); load(); }, 'Partition')
        : null;
      const order = seg([{ value: 'newest', label: 'Newest' }, { value: 'oldest', label: 'Oldest' }], s.order, (v) => { s.order = v; if (v === 'oldest') s.live = false; drawBar(); load(); }, 'Order');
      const live = btn(s.live ? 'Live' : 'Go live', {
        small: true, icon: s.live ? 'pause' : 'play', kind: s.live ? 'primary' : '',
        title: s.live ? 'New messages appear as they arrive. Click to pause.' : 'Show new messages as they arrive',
        onclick: () => { s.live = !s.live; drawBar(); if (s.live) startLive(); else liveRun++; },
      });
      if (s.live) live.classList.add('st-live');
      bar.replaceChildren(...[parts, order, h('span', { class: 'spacer' }), live].filter(Boolean));
    }

    async function load() {
      liveRun++;
      const q = new URLSearchParams({ limit: '50', from: s.order === 'newest' ? 'tail' : 'earliest' });
      if (s.partition !== 'all') q.set('partition', s.partition);
      const r = await api('GET', P(`/streams/topics/${enc(t.name)}/messages?${q}`));
      if (!current()) return;
      if (!r.ok) { rows.replaceChildren(h('div', { class: 'error-text' }, r.data?.message || 'Could not read the messages.')); return; }
      let msgs = r.data.messages;
      if (s.order === 'newest') msgs = [...msgs].reverse();
      rows.replaceChildren(...(msgs.length ? msgs.map((m) => messageRow(m)) : [h('div', { class: 'hint st-none' }, isTopic ? 'No messages yet.' : 'No changes yet.')]));
      next = r.data.end; // Live picks up from the end of each partition.
      if (s.live) startLive();
    }

    async function startLive() {
      const run = ++liveRun;
      if (s.order !== 'newest') { s.order = 'newest'; drawBar(); }
      while (s.live && run === liveRun && current()) {
        const q = new URLSearchParams({ limit: '100', wait: '15000', offsets: Object.entries(next).map(([p, o]) => `${p}:${o}`).join(',') });
        if (s.partition !== 'all') q.set('partition', s.partition);
        const r = await api('GET', P(`/streams/topics/${enc(t.name)}/messages?${q}`)).catch(() => null);
        if (run !== liveRun || !current()) return;
        if (!r?.ok) { await new Promise((res) => setTimeout(res, 2000)); continue; }
        next = { ...next, ...r.data.next };
        if (r.data.messages.length) {
          rows.querySelector('.st-none')?.remove();
          for (const m of r.data.messages) rows.prepend(messageRow(m, true));
          while (rows.children.length > 200) rows.lastElementChild.remove();
        }
      }
    }
    state.cleanups.push(() => { liveRun++; });

    page.append(h('section', { class: 'st-browser lacquer' }, bar, h('div', { class: 'st-cols hint' },
      h('span', { title: 'partition:offset' }, 'Offset'), h('span', null, 'Key'), h('span', null, t.kind === 'table' ? 'Change' : 'Value'), h('span', null, 'From'), h('span', null, 'When')), rows));
    drawBar();
    load();

    // Who reads it.
    const readers = groups.filter((g) => g.topics.includes(t.name));
    page.append(h('div', { class: 'section-title' }, 'Consumer groups'),
      readers.length
        ? h('div', { class: 'st-groups' }, readers.map((g) => h('button', { type: 'button', class: 'st-group lacquer', onclick: () => groupDrawer(g.name) },
          h('span', { class: `fn-dot ${g.members ? 'ok' : 'off'}` }),
          h('span', { class: 'mono st-group-name' }, g.name),
          pill(g.kind === 'kafka' ? 'Kafka' : g.kind === 'function' ? 'function' : 'HTTP / MCP', 'neutral'),
          h('span', { class: 'hint' }, g.members ? plural(g.members, 'member') : 'stopped'),
          h('span', { class: 'spacer' }),
          g.lag ? h('span', { class: 'st-lag-text' }, `${count(g.lag)} behind`) : h('span', { class: 'hint' }, 'caught up'))))
        : h('div', { class: 'hint' }, 'No group reads this yet. A group shares the partitions among its consumers and remembers where they got to.'),
      connectCard(t, info));
  }

  function messageRow(m, fresh) {
    let preview;
    if (m.format === 'json' && m.value && typeof m.value === 'object' && m.value.op && m.value.table) {
      preview = `${m.value.op} · ${JSON.stringify(m.value.after ?? m.value.before ?? {})}`;
    } else {
      preview = m.format === 'json' ? JSON.stringify(m.value) : m.format === 'text' ? m.value : m.format === 'binary' ? `${Math.floor((m.valueBase64.length * 3) / 4)} bytes, binary` : 'null';
    }
    const body = m.format === 'json' ? JSON.stringify(m.value, null, 2) : m.format === 'binary' ? m.valueBase64 : String(m.value ?? 'null');
    const detail = h('div', { class: 'st-detail', hidden: true },
      h('pre', { class: 'fn-logs mono' }, body),
      m.headers ? h('div', { class: 'chips' }, Object.entries(m.headers).map(([k, v]) => h('span', { class: 'chip static mono' }, `${k}: ${v}`))) : null,
      h('div', { class: 'hint mono st-hash' }, `${fmtTime(m.at)} · ${m.producer?.name || ''} · hash ${m.hash || ''}`));
    return h('div', { class: `st-row${fresh ? ' fresh' : ''}` },
      h('button', {
        type: 'button', class: 'st-row-head', 'aria-expanded': 'false',
        onclick: (e) => { detail.hidden = !detail.hidden; e.currentTarget.setAttribute('aria-expanded', String(!detail.hidden)); },
      },
      h('span', { class: 'mono st-off' }, `${m.partition}:${m.offset}`),
      h('span', { class: 'mono st-key', title: m.key ?? '' }, m.key ?? '—'),
      h('span', { class: 'mono st-val', title: preview }, preview),
      h('span', { class: 'st-who', title: m.producer?.name || '' }, m.producer?.name || ''),
      h('span', { class: 'hint st-when' }, ago(m.at))),
      detail);
  }

  /** How to publish and read: over HTTP, as a Kafka client, from a function, or as an agent. */
  function connectCard(t, info) {
    const s = state.streams;
    s.connect = s.connect || 'http';
    const name = t ? t.name : 'orders.events';
    const base = `${location.origin}/v1/projects/${state.me.project.id}/streams`;
    const k = info?.kafka;
    const body = h('div', { class: 'st-connect-body' });
    const tabs = h('div');
    const draw = () => {
      tabs.replaceChildren(seg([{ value: 'http', label: 'HTTP' }, { value: 'kafka', label: 'Kafka clients' }, { value: 'function', label: 'Functions' }, { value: 'agent', label: 'Agents (MCP)' }],
        s.connect, (v) => { s.connect = v; draw(); }, 'How to connect'));
      if (s.connect === 'http') {
        body.replaceChildren(...[
          !t || t.kind === 'topic' ? codeBlock(`curl -X POST ${base}/topics/${name}/messages \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" -H "Content-Type: application/json" \\\n  -d '{"key": "order-42", "value": {"status": "paid"}}'`, 'Publish') : null,
          codeBlock(`curl -X POST ${base}/groups/my-workers/poll \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" -H "Content-Type: application/json" \\\n  -d '{"topics": ["${name}"], "member": "worker-1", "waitMs": 20000}'`, 'Read as a group (each poll commits the one before)'),
          h('p', { class: 'hint' }, 'Workers polling with the same group share the partitions. One that stops polling loses its partitions to the others when its session ends (30 s), and they carry on from its last commit.'),
        ].filter(Boolean));
      } else if (s.connect === 'kafka') {
        body.replaceChildren(...(k?.enabled
          ? [codeBlock(`bootstrap.servers=${k.bootstrap}\nsecurity.protocol=${k.security}\nsasl.mechanism=PLAIN\nsasl.username=${k.username}\nsasl.password=<a project key>`, 'Client settings'),
            codeBlock(`kcat -b ${k.bootstrap} -X security.protocol=${k.security} -X sasl.mechanisms=PLAIN \\\n  -X sasl.username=${k.username} -X sasl.password=$ANCHORBASE_KEY -C -t ${name} -o beginning`, 'Try it with kcat'),
            h('p', { class: 'hint' }, `Any Kafka client works: Java, Go, Python, .NET, Kafka Connect. The key decides what it may read and publish, as everywhere else.${k.security === 'SASL_PLAINTEXT' ? ' This listener has no TLS: keep it on a private network, or give it a certificate.' : ''}`)]
          : [h('p', { class: 'hint' }, 'The Kafka listener is off on this server. Turn it on with Anchorbase:Streams:Kafka:Enabled (as an environment variable: Anchorbase__Streams__Kafka__Enabled=true) and set AdvertisedHost to the name clients reach it by. Any Kafka client then connects with a project key as its password.')]));
      } else if (s.connect === 'function') {
        body.replaceChildren(codeBlock(`// In Edge functions, set "Runs on topic" to ${name}. Each batch of new messages runs it once;\n// if it throws, the same messages come again.\nexport default async (req) => {\n  const { messages } = await req.json();\n  for (const m of messages) {\n    await streams.publish('orders.audited', { seen: m.value }, { key: m.key });\n  }\n};`, 'A function that runs on new messages'));
      } else {
        body.replaceChildren(h('p', { class: 'hint' }, 'Agents connected over MCP have list_topics, publish_message, read_topic and consume. consume remembers where the agent got to, so each call returns only what is new. Give the agent a grant on topic:<name>; with approval on, what it publishes waits in Approvals.'));
      }
    };
    draw();
    return h('section', { class: 'st-connect lacquer' }, h('h3', null, icon('plugs', 18), 'Connect'), tabs, body);
  }

  function topicDrawer(t) {
    const editing = !!t;
    drawer(editing ? `Settings: ${t.name}` : 'New topic', editing ? 'Partitions can be added, never removed.' : 'A log of messages, kept in order per key. Agents need a grant on topic:<name> to use it.', ({ body, foot, close }) => {
      const name = h('input', { id: 'tp-name', type: 'text', placeholder: 'orders.events', autocomplete: 'off', spellcheck: 'false', value: t?.name || '', disabled: editing });
      const parts = h('input', { id: 'tp-parts', type: 'number', min: String(t?.partitions || 1), max: '256', value: String(t?.partitions || 3) });
      let keep = String(t ? (t.retentionHours ?? 0) : 168);
      const custom = h('input', { id: 'tp-hours', type: 'number', min: '0', value: keep, oninput: () => { keep = custom.value; drawKeep(); } });
      const keepSeg = h('div');
      function drawKeep() { keepSeg.replaceChildren(seg(RETENTION_CHOICES, keep, (v) => { keep = v; custom.value = v; drawKeep(); }, 'Keep messages for')); }
      drawKeep();
      const most = h('input', { id: 'tp-most', type: 'number', min: '0', placeholder: 'No limit', value: t?.retentionMessages ? String(t.retentionMessages) : '' });
      const desc = h('input', { id: 'tp-desc', type: 'text', placeholder: 'What goes on it', value: t?.description || '' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const save = btn(editing ? 'Save' : 'Create topic', { kind: 'primary', icon: editing ? 'check' : 'plus', onclick: async () => {
        save.disabled = true;
        error.textContent = '';
        const payload = { partitions: Number(parts.value) || 1, retentionHours: Number(keep) || 0, retentionMessages: Number(most.value) || 0, description: desc.value.trim() };
        const r = editing ? await api('PATCH', P(`/streams/topics/${enc(t.name)}`), payload) : await api('POST', P('/streams/topics'), { name: name.value.trim(), ...payload });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not save it.'; save.disabled = false; return; }
        close();
        toast(editing ? 'Saved.' : `Created ${r.data.name}.`);
        state.streams = { ...(state.streams || {}), topic: r.data.name };
        go('streams');
      } });
      body.append(
        field('Name', name, 'Letters, digits, ".", "_" and "-". Kafka clients use the same name.', 'tp-name'),
        field('Partitions', parts, 'More partitions let more consumers share the work. Messages with the same key stay in one partition, in order.', 'tp-parts'),
        h('div', { class: 'group' }, h('div', { class: 'field' }, 'Keep messages for'), keepSeg,
          h('div', { class: 'fn-two st-keep' }, field('Hours (0 = for ever)', custom, null, 'tp-hours'), field('At most, per partition', most, 'The oldest go first.', 'tp-most'))),
        field('Description', desc, null, 'tp-desc'), error);
      foot.append(btn('Cancel', { onclick: close }), save);
    });
  }

  function publishDrawer(t, after) {
    drawer(t.needsApproval ? `Propose a message to ${t.name}` : `Publish to ${t.name}`,
      t.needsApproval ? 'It waits in Approvals until someone approves it.' : 'Appended now, after the messages already there.', ({ body, foot, close }) => {
        const key = h('input', { id: 'pm-key', type: 'text', placeholder: 'order-42 (optional: picks the partition)', autocomplete: 'off', spellcheck: 'false' });
        let value = '{\n  "status": "paid"\n}';
        const editor = codeEditor(value, (x) => [document.createTextNode(x + '\n')], 'Message value', (v) => { value = v; });
        editor.classList.add('fn-body');
        const headers = h('input', { id: 'pm-headers', type: 'text', placeholder: 'source=studio, trace=abc', spellcheck: 'false' });
        const reason = h('input', { id: 'pm-reason', type: 'text', placeholder: 'Why (shown to whoever approves it)' });
        const error = h('div', { class: 'error-text', role: 'alert' });
        const send = btn(t.needsApproval ? 'Propose' : 'Publish', { kind: 'primary', icon: 'paper-plane-tilt', onclick: async () => {
          send.disabled = true;
          error.textContent = '';
          let v;
          try { v = JSON.parse(value); } catch { v = value; } // Not JSON: sent as text.
          const pairs = Object.fromEntries(headers.value.split(',').map((x) => x.split('=').map((y) => y.trim())).filter(([a, b]) => a && b !== undefined));
          const r = await api('POST', P(`/streams/topics/${enc(t.name)}/messages`), {
            key: key.value.trim() || undefined, value: v, headers: Object.keys(pairs).length ? pairs : undefined, reason: reason.value.trim() || undefined,
          });
          if (!r.ok) { error.textContent = r.data?.message || 'It was not published.'; send.disabled = false; return; }
          close();
          if (r.data.status === 'published') toast(`Published to partition ${r.data.offsets[0].partition}, offset ${r.data.offsets[0].offset}.`);
          else toast('Waiting for approval.', { label: 'Open Approvals', onclick: () => go('approvals') });
          after?.();
        } });
        body.append(field('Key', key, 'Messages with the same key stay in order, in one partition.', 'pm-key'),
          h('div', { class: 'group' }, h('div', { class: 'field' }, 'Value'), editor, h('div', { class: 'hint field-hint' }, 'JSON, or any text.')),
          field('Headers', headers, 'name=value pairs, separated by commas.', 'pm-headers'),
          t.needsApproval ? field('Reason', reason, null, 'pm-reason') : null, error);
        foot.append(btn('Cancel', { onclick: close }), send);
      });
  }

  async function groupDrawer(name) {
    const r = await api('GET', P(`/streams/groups/${enc(name)}`));
    if (!r.ok) { toast(r.data?.message || 'Could not load the group.'); return; }
    const g = r.data;
    const kind = g.kind === 'kafka' ? 'Kafka clients' : g.kind === 'function' ? 'A function' : 'Read over HTTP or MCP';
    drawer(name, `${kind} · started by ${g.owner} · ${g.lag ? `${count(g.lag)} messages behind` : 'caught up'}`, ({ body, foot, close }) => {
      body.append(h('div', { class: 'section-title' }, 'Members'),
        g.memberList?.length
          ? h('div', { class: 'stack' }, g.memberList.map((m) => h('div', { class: 'index-row' },
            h('div', null, h('div', { class: 'mono' }, m.name || m.id), h('div', { class: 'hint' }, `${m.topics.join(', ') || 'no topics'} · seen ${ago(m.lastSeen)}`)),
            pill(m.alive ? 'reading' : 'gone', m.alive ? 'ok' : 'neutral'))))
          : h('div', { class: 'hint' }, 'No members.'),
        h('div', { class: 'section-title' }, 'Where it got to'),
        h('div', { class: 'table-wrap' }, h('table', { class: 'st-cursors' },
          h('thead', null, h('tr', null, h('th', null, 'Topic'), h('th', null, 'Partition'), h('th', null, 'Committed'), h('th', null, 'End'), h('th', null, 'Behind'), h('th', null, 'Read by'))),
          h('tbody', null, (g.cursors || []).map((c) => h('tr', null,
            h('td', { class: 'mono' }, c.topic), h('td', { class: 'mono' }, String(c.partition)), h('td', { class: 'mono' }, String(c.committed)),
            h('td', { class: 'mono' }, String(c.end)), h('td', { class: c.lag ? 'st-lag-text' : 'hint' }, c.lag ? count(c.lag) : '0'),
            h('td', { class: 'mono hint' }, c.owner ? shortId(c.owner) : '—')))))));

      const topics = [...new Set((g.cursors || []).map((c) => c.topic))];
      if (topics.length && g.kind !== 'kafka') {
        const error = h('div', { class: 'error-text', role: 'alert' });
        const reset = (to) => async () => {
          error.textContent = '';
          for (const topic of topics) {
            const x = await api('POST', P(`/streams/groups/${enc(name)}/reset`), { topic, to, force: true });
            if (!x.ok) { error.textContent = x.data?.message || 'Could not move it.'; return; }
          }
          close();
          toast(to === 'earliest' ? `${name} will read everything again.` : `${name} skips to the end.`);
          show();
        };
        body.append(h('div', { class: 'section-title' }, 'Replay or skip'),
          h('p', { class: 'hint' }, 'Moves the group back to the oldest message kept, or on to the end. Members running now start again from there.'),
          h('div', { class: 'row-gap' }, btn('Replay from the start', { small: true, icon: 'arrow-counter-clockwise', onclick: reset('earliest') }), btn('Skip to the end', { small: true, onclick: reset('latest') })), error);
      } else if (g.kind === 'kafka') {
        body.append(h('p', { class: 'hint' }, 'Kafka clients move their own group: stop them, then use kafka-consumer-groups --reset-offsets, or seek in the client.'));
      }
      if (access().manage) {
        const holder = h('span');
        holder.append(btn('Delete group', { kind: 'danger', small: true, onclick: () => confirmInline(holder, `Delete ${name}`, async () => {
          const x = await api('DELETE', P(`/streams/groups/${enc(name)}`));
          toast(x.ok ? `Deleted ${name}.` : x.data?.message || 'Could not delete it.');
          close();
          show();
        }) }));
        foot.append(holder);
      }
    }, true);
  }

  // ---------------------------------------------------------------- Authentication (the project's own app users)

  async function viewAuth(main, current) {
    const s = state.auth || (state.auth = { tab: 'users', search: '' });
    const [cfgRes, tablesRes] = await Promise.all([api('GET', P('/auth-config')), api('GET', P('/collections'))]);
    if (!current()) return;
    if (!cfgRes.ok) { main.append(h('div', { class: 'page' }, empty('Authentication is not available', cfgRes.data?.message || ''))); return; }
    const { config, callbackUrl, endpoint } = cfgRes.data;
    const tables = tablesRes.ok ? tablesRes.data : [];
    const page = h('div', { class: 'page auth-page' });
    main.append(page);

    const save = async (patch, done) => {
      const r = await api('PUT', P('/auth-config'), patch);
      toast(r.ok ? (done || 'Saved.') : r.data?.message || 'Could not save it.');
      if (r.ok) show();
      return r.ok;
    };

    page.append(h('header', { class: 'page-head' },
      h('div', null,
        h('div', { class: 'schema-eyebrow' }, icon('user-circle-gear', 14), h('span', null, 'Your app’s users')),
        h('h1', null, 'Authentication'),
        h('p', { class: 'hint' }, 'Sign-in for the people who use your app: email and password, magic links, Google, GitHub, Microsoft or any OpenID Connect provider, and authenticator codes. Rules decide which rows each user reads and changes.')),
      h('div', { class: 'auth-switch lacquer' },
        toggle(config.enabled ? 'Sign-in is on' : 'Sign-in is off', config.enabled, (v) => save({ enabled: v }, v ? 'Sign-in for your app is on.' : 'Sign-in for your app is off.'),
          `${config.users.toLocaleString('en-NZ')} ${config.users === 1 ? 'user' : 'users'}`))));

    page.append(seg([
      { value: 'users', label: 'Users' }, { value: 'signin', label: 'Sign-in methods' }, { value: 'rules', label: 'Row rules' }, { value: 'connect', label: 'Connect your app' },
    ], s.tab, (v) => { s.tab = v; show(); }, 'Authentication'));
    const body = h('div', { class: 'auth-body' });
    page.append(body);

    if (s.tab === 'users') await authUsers(body, current);
    else if (s.tab === 'signin') authMethods(body, config, callbackUrl, save);
    else if (s.tab === 'rules') authRules(body, config, tables, save);
    else authConnect(body, config, endpoint);
  }

  async function authUsers(body, current) {
    const s = state.auth;
    const search = h('input', { type: 'text', placeholder: 'Search by email or id', value: s.search, 'aria-label': 'Search users',
      onkeydown: (e) => { if (e.key === 'Enter') { s.search = search.value.trim(); show(); } } });
    body.append(h('div', { class: 'auth-tools' }, search, btn('Add user', { kind: 'primary', icon: 'plus', onclick: () => addUserDrawer() })));
    const r = await api('GET', P(`/app-users?limit=200${s.search ? `&search=${enc(s.search)}` : ''}`));
    if (!current()) return;
    const users = r.ok ? r.data : [];
    if (!users.length) {
      body.append(empty(s.search ? 'No one matches' : 'No users yet', s.search ? 'Try another email.' : 'People appear here when they sign up in your app, or when you add or invite them.'));
      return;
    }
    const act = (u, patch, done) => async () => {
      const x = await api('PATCH', P(`/app-users/${enc(u.id)}`), patch);
      toast(x.ok ? done : x.data?.message || 'Could not change it.');
      show();
    };
    body.append(h('div', { class: 'auth-users' }, users.map((u) => {
      const actions = h('div', { class: 'row-gap' },
        u.disabled ? btn('Turn on', { small: true, onclick: act(u, { disabled: false }, `${u.email} can sign in again.`) })
          : btn('Turn off', { small: true, onclick: act(u, { disabled: true }, `${u.email} is signed out and cannot sign in.`) }),
        !u.confirmed ? btn('Confirm email', { small: true, onclick: act(u, { confirm: true }, 'Confirmed.') }) : null,
        u.mfa ? btn('Remove authenticator', { small: true, onclick: act(u, { resetMfa: true }, 'Authenticator removed.') }) : null,
        h('span', { class: 'spacer' }),
        btn('Delete', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, `Delete ${u.email}`, async () => {
          const x = await api('DELETE', P(`/app-users/${enc(u.id)}`));
          toast(x.ok ? `Deleted ${u.email}. Rows they own stay.` : x.data?.message || 'Could not delete it.');
          show();
        }) }));
      return h('article', { class: `auth-user${u.disabled ? ' off' : ''}` },
        h('div', { class: 'auth-avatar', 'aria-hidden': 'true' }, u.email.slice(0, 1).toUpperCase()),
        h('div', { class: 'auth-who' },
          h('b', null, u.email),
          h('span', { class: 'hint mono' }, u.id),
          h('div', { class: 'auth-tags' },
            u.disabled ? pill('off', 'bad') : null,
            u.confirmed ? pill('confirmed', 'ok') : pill('not confirmed', 'warn'),
            u.mfa ? pill('authenticator', 'neutral') : null,
            ...(u.providers || []).map((p) => pill(p, 'neutral')))),
        h('div', { class: 'auth-when hint' }, `Joined ${ago(u.createdAt)}`, h('br'), u.lastSignInAt ? `Signed in ${ago(u.lastSignInAt)}` : 'Not signed in yet'),
        actions);
    })));
  }

  function addUserDrawer() {
    drawer('Add a user', 'Give someone an account in your app: set a password, or send an invitation by email.', ({ body, foot, close }) => {
      const email = h('input', { id: 'au-email', type: 'text', placeholder: 'person@example.com', autocomplete: 'off' });
      const password = h('input', { id: 'au-pass', type: 'password', placeholder: 'Leave empty to send an invitation', autocomplete: 'new-password' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const add = btn('Add', { kind: 'primary', icon: 'plus', onclick: async () => {
        add.disabled = true;
        const invite = !password.value;
        const r = await api('POST', P('/app-users'), { email: email.value.trim(), password: password.value || null, invite });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not add them.'; add.disabled = false; return; }
        close();
        toast(invite ? `Invitation sent to ${r.data.email}.` : `Added ${r.data.email}.`);
        show();
      } });
      body.append(field('Email', email, null, 'au-email'), field('Password', password, 'At least 12 characters. Empty: they get an emailed link to sign in.', 'au-pass'), error);
      foot.append(btn('Cancel', { onclick: close }), add);
    });
  }

  function authMethods(body, config, callbackUrl, save) {
    const d = {
      allowSignUp: config.allowSignUp, passwordSignIn: config.passwordSignIn, confirmEmail: config.confirmEmail, magicLinks: config.magicLinks, requireMfa: config.requireMfa,
    };
    const site = h('input', { id: 'am-site', type: 'text', value: config.siteUrl || '', placeholder: 'https://your-app.example' });
    const redirects = h('textarea', { id: 'am-redirects', rows: '3', class: 'mono', placeholder: 'https://staging.your-app.example\nhttp://localhost:5173' }, (config.redirectUrls || []).join('\n'));
    const minutes = h('input', { id: 'am-min', type: 'number', min: '5', max: '1440', value: String(config.accessTokenMinutes) });
    body.append(
      h('section', { class: 'fn-grid' },
        h('div', { class: 'fn-panel lacquer' },
          h('h3', null, icon('envelope-simple', 18), 'Email'),
          toggle('New people can sign up', d.allowSignUp, (v) => { d.allowSignUp = v; }),
          toggle('Email and password', d.passwordSignIn, (v) => { d.passwordSignIn = v; }),
          toggle('Confirm email before first sign-in', d.confirmEmail, (v) => { d.confirmEmail = v; }, 'A link goes to the address; until it is followed, the password does not work.'),
          toggle('Magic links', d.magicLinks, (v) => { d.magicLinks = v; }, 'Sign in by a link sent by email, no password.'),
          toggle('Require an authenticator for data', d.requireMfa, (v) => { d.requireMfa = v; }, 'Users without one, or who skipped it, cannot read or change rows.')),
        h('div', { class: 'fn-panel lacquer' },
          h('h3', null, icon('arrow-right', 18), 'Where people come back to'),
          field('Site address', site, 'Emailed links and provider sign-ins return here.', 'am-site'),
          field('Other allowed addresses', redirects, 'One per line. A redirectTo must start with one of these.', 'am-redirects'),
          field('Access token lifetime (minutes)', minutes, 'Refresh tokens last 30 days and change on each use.', 'am-min'))),
      h('div', { class: 'row-gap' }, btn('Save sign-in settings', { kind: 'primary', icon: 'check', onclick: () => save({
        ...d, siteUrl: site.value.trim(), redirectUrls: redirects.value.split('\n').map((x) => x.trim()).filter(Boolean), accessTokenMinutes: Number(minutes.value) || 60,
      }) })));

    // Providers.
    const providers = config.providers || [];
    body.append(h('div', { class: 'section-title' }, 'Providers'),
      h('p', { class: 'hint' }, 'Register this callback address with the provider: ', h('code', null, callbackUrl), ' ', iconBtn('copy', 'Copy the callback address', () => copyText(callbackUrl, 'Callback address copied.'))),
      h('div', { class: 'auth-providers' },
        providers.map((p) => h('article', { class: 'auth-provider lacquer' },
          h('div', { class: 'st-icon' }, icon(p.kind === 'github' ? 'graph' : 'globe-hemisphere-west', 18)),
          h('div', { class: 'auth-who' }, h('b', null, p.name), h('span', { class: 'hint mono' }, `${p.kind} · ${p.clientId}`), !p.hasSecret ? pill('no secret', 'warn') : null),
          h('div', { class: 'row-gap' },
            btn('Edit', { small: true, onclick: () => providerDrawer(p, providers, save) }),
            btn('Remove', { small: true, kind: 'danger', onclick: () => save({ providers: providers.filter((x) => x.id !== p.id).map((x) => ({ ...x, clientSecret: null })) }, `${p.name} removed.`) })))),
        h('button', { type: 'button', class: 'schema-table add auth-add', onclick: () => providerDrawer(null, providers, save) },
          h('span', { class: 'st-icon' }, icon('plus', 20)), h('span', null, 'Add a provider'))));
  }

  function providerDrawer(p, all, save) {
    drawer(p ? `Edit ${p.name}` : 'Add a provider', 'Create an OAuth app with the provider, give it the callback address shown, and paste its client id and secret here. The secret is stored encrypted.', ({ body, foot, close }) => {
      let kind = p?.kind || 'google';
      const kinds = seg(['google', 'github', 'microsoft', 'oidc'].map((k) => ({ value: k, label: k === 'oidc' ? 'OpenID Connect' : k[0].toUpperCase() + k.slice(1) })), kind,
        (v) => { kind = v; authority.parentElement.hidden = v !== 'oidc'; if (!name.value || ['Google', 'Github', 'Microsoft', 'Oidc'].includes(name.value)) name.value = v[0].toUpperCase() + v.slice(1); }, 'Provider');
      const name = h('input', { id: 'pv-name', type: 'text', value: p?.name || 'Google' });
      const id = h('input', { id: 'pv-id', type: 'text', value: p?.id || '', placeholder: 'Leave empty to use the kind', disabled: p ? true : null });
      const clientId = h('input', { id: 'pv-client', type: 'text', value: p?.clientId || '' });
      const secret = h('input', { id: 'pv-secret', type: 'password', placeholder: p?.hasSecret ? 'Unchanged' : 'Client secret', autocomplete: 'new-password' });
      const authority = h('input', { id: 'pv-auth', type: 'text', value: p?.authority || '', placeholder: 'https://login.your-idp.example' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const ok = btn(p ? 'Save' : 'Add', { kind: 'primary', onclick: async () => {
        ok.disabled = true;
        const mine = { id: p?.id || id.value.trim() || kind, kind, name: name.value.trim(), clientId: clientId.value.trim(), clientSecret: secret.value || null, authority: kind === 'oidc' ? authority.value.trim() : null, enabled: true };
        const list = [...all.filter((x) => x.id !== mine.id).map((x) => ({ ...x, clientSecret: null })), mine];
        if (await save({ providers: list }, `${mine.name} saved.`)) close(); else ok.disabled = false;
      } });
      body.append(field('Kind', kinds), field('Name on the button', name, null, 'pv-name'), field('Id', id, 'Used in the sign-in address: /auth/authorize?provider=id', 'pv-id'),
        field('Client id', clientId, null, 'pv-client'), field('Client secret', secret, null, 'pv-secret'), field('Issuer (authority)', authority, 'The address its OpenID configuration is under.', 'pv-auth'), error);
      authority.parentElement.hidden = kind !== 'oidc';
      foot.append(btn('Cancel', { onclick: close }), ok);
    });
  }

  function authRules(body, config, tables, save) {
    const rules = new Map((config.rules || []).map((r) => [r.table, { ...r }]));
    body.append(h('p', { class: 'hint auth-rules-intro' }, 'Like row-level security. A table without a rule is closed to app users. "Own rows" are those whose owner field holds the user’s id: new rows get it set automatically, and nobody can give a row to someone else.'));
    if (!tables.length) { body.append(empty('No tables yet', 'Create a table first, then decide who may use it.')); return; }
    const grid = h('div', { class: 'auth-rules' });
    for (const t of tables) {
      const r = rules.get(t.name) || { table: t.name, read: 'none', insert: false, update: false, delete: false, ownerField: null, anonRead: 'none' };
      rules.set(t.name, r);
      const owners = t.fields.filter((f) => f.type === 'string');
      const owner = h('select', { 'aria-label': `Owner field of ${t.name}`, onchange: () => { r.ownerField = owner.value || null; } },
        h('option', { value: '' }, owners.length ? 'No owner field' : 'No text fields'), owners.map((f) => h('option', { value: f.name, selected: f.name === r.ownerField ? 'selected' : null }, f.name)));
      grid.append(h('article', { class: 'auth-rule lacquer' },
        h('div', { class: 'auth-rule-head' }, h('span', { class: 'st-icon' }, icon('table', 16)), h('b', { class: 'mono' }, t.name)),
        h('div', { class: 'auth-rule-row' }, h('span', null, 'Signed-in users read'),
          seg([{ value: 'none', label: 'Nothing' }, { value: 'own', label: 'Own rows' }, { value: 'all', label: 'All rows' }], r.read, (v) => { r.read = v; }, `Read ${t.name}`)),
        h('div', { class: 'auth-rule-row' }, h('span', null, 'Anyone, signed in or not, reads'),
          seg([{ value: 'none', label: 'Nothing' }, { value: 'all', label: 'All rows' }], r.anonRead, (v) => { r.anonRead = v; }, `Public read of ${t.name}`)),
        h('div', { class: 'auth-rule-flags' },
          toggle('Add rows', r.insert, (v) => { r.insert = v; }), toggle('Change own rows', r.update, (v) => { r.update = v; }), toggle('Delete own rows', r.delete, (v) => { r.delete = v; })),
        h('div', { class: 'auth-rule-row' }, h('span', null, 'Owner field'), owner)));
    }
    body.append(grid, h('div', { class: 'row-gap' }, btn('Save rules', { kind: 'primary', icon: 'check', onclick: () => save({
      rules: [...rules.values()].filter((r) => r.read !== 'none' || r.anonRead !== 'none' || r.insert || r.update || r.delete),
    }, 'Rules saved. They apply within ten seconds.') })));
  }

  function authConnect(body, config, endpoint) {
    const snippet = `const base = '${endpoint}';
const key = '${config.publicKey}'; // publishable: fine in a browser

// Sign in
const session = await fetch(\`\${base}/auth/token\`, {
  method: 'POST', headers: { 'content-type': 'application/json' },
  body: JSON.stringify({ grantType: 'password', email, password }),
}).then((r) => r.json());

// Read rows as that user: the row rules apply
const notes = await fetch(\`\${base}/collections/notes/records\`, {
  headers: { authorization: \`Bearer \${session.accessToken}\` },
}).then((r) => r.json());

// Before anyone signs in, send the publishable key instead
const news = await fetch(\`\${base}/collections/news/records\`, { headers: { authorization: \`Bearer \${key}\` } });`;
    body.append(
      h('section', { class: 'fn-grid' },
        h('div', { class: 'fn-panel lacquer' },
          h('h3', null, icon('plugs', 18), 'Endpoint and keys'),
          copyField('API address', endpoint),
          copyField('Publishable key (safe in a browser)', config.publicKey),
          h('div', { class: 'row-gap' },
            btn('Show signing secret', { small: true, icon: 'eye', onclick: async () => {
              const r = await api('GET', P('/auth-config/secret'));
              if (!r.ok) { toast(r.data?.message || 'Could not get it.'); return; }
              drawer('Signing secret', 'Your own server can check user tokens with this (HS256). Keep it secret. Showing it is recorded in the audit log.', ({ body: b, foot, close }) => {
                b.append(codeBlock(r.data.secret, 'Secret'));
                foot.append(btn('Close', { onclick: close }));
              });
            } }),
            btn('New publishable key', { small: true, onclick: (e) => confirmInline(e.currentTarget.parentElement, 'Replace the key', async () => {
              const r = await api('POST', P('/auth-config/rotate'), { what: 'public-key' });
              toast(r.ok ? 'New publishable key. Update your app.' : r.data?.message || 'Could not do it.'); show();
            }) }),
            btn('New signing secret', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, 'Sign everyone out', async () => {
              const r = await api('POST', P('/auth-config/rotate'), { what: 'secret' });
              toast(r.ok ? 'New secret: every user signs in again.' : r.data?.message || 'Could not do it.'); show();
            }) }))),
        h('div', { class: 'fn-panel lacquer' },
          h('h3', null, icon('book-open', 18), 'Sign-in endpoints'),
          h('div', { class: 'auth-endpoints mono' },
            ['POST /auth/signup', 'POST /auth/token', 'POST /auth/otp', 'POST /auth/recover', 'POST /auth/verify', 'GET /auth/authorize?provider=…', 'GET /auth/user', 'PUT /auth/user', 'POST /auth/logout', 'POST /auth/factors', 'POST /auth/factors/verify', 'POST /auth/mfa/verify']
              .map((x) => h('div', null, x))))),
      codeBlock(snippet, 'From your app'));
  }

  async function viewGraphQL(main, current) {
    const el = page(main);
    el.append(pageHead('GraphQL', 'Query and change this project\'s tables with GraphQL: filters, sorting, paging, nested references and mutations. Same permissions and approvals as everywhere else.'));
    const cols = await api('GET', P('/collections'));
    if (!current()) return;
    const collections = cols.data || [];

    const query = h('textarea', { id: 'gql-query', class: 'mono gql-editor', spellcheck: 'false', 'aria-label': 'GraphQL query' });
    const variables = h('textarea', { id: 'gql-vars', class: 'mono gql-vars', spellcheck: 'false', 'aria-label': 'Variables (JSON)', placeholder: '{ }' });
    const output = h('pre', { class: 'json gql-output', 'aria-live': 'polite' }, 'Run a query to see the result.');
    const timing = h('span', { class: 'hint' });
    const examples = graphqlExamples(collections);
    query.value = state.graphqlQuery || examples[0].query;
    query.addEventListener('input', () => { state.graphqlQuery = query.value; });

    async function run() {
      let vars;
      try { vars = variables.value.trim() ? JSON.parse(variables.value) : undefined; } catch { output.textContent = 'The variables are not valid JSON.'; return; }
      runBtn.disabled = true;
      output.textContent = 'Running…';
      const started = performance.now();
      try {
        const result = await runGraphQL(query.value, vars);
        output.textContent = JSON.stringify(result, null, 2);
        output.classList.toggle('has-errors', !!result.errors);
        timing.textContent = `${Math.round(performance.now() - started)} ms${result.errors ? ` · ${result.errors.length} error${result.errors.length === 1 ? '' : 's'}` : ''}`;
      } catch (e) {
        if (e.message !== 'unauthorized') output.textContent = `Could not run the query: ${e.message}`;
      }
      runBtn.disabled = false;
    }

    query.addEventListener('keydown', (e) => {
      if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); run(); }
      if (e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); query.setRangeText('  ', query.selectionStart, query.selectionEnd, 'end'); }
    });
    const runBtn = btn('Run', { kind: 'primary', icon: 'play', onclick: run });

    el.append(
      h('div', { class: 'chips gql-examples', role: 'group', 'aria-label': 'Example queries' },
        examples.map((x) => h('button', { type: 'button', class: 'chip', onclick: () => { query.value = x.query; state.graphqlQuery = x.query; query.focus(); } }, x.label)),
        h('button', { type: 'button', class: 'chip', onclick: () => schemaDrawer() }, 'Browse the schema')),
      h('div', { class: 'gql-grid' },
        h('div', { class: 'card gql-pane' },
          h('div', { class: 'grid-toolbar static' }, h('strong', null, 'Query'), h('span', { class: 'hint' }, 'Ctrl+Enter to run'), h('div', { class: 'spacer' }), runBtn),
          query,
          h('details', { class: 'gql-vars-wrap' }, h('summary', { class: 'hint' }, 'Variables'), variables)),
        h('div', { class: 'card gql-pane' },
          h('div', { class: 'grid-toolbar static' }, h('strong', null, 'Result'), timing, h('div', { class: 'spacer' }),
            iconBtn('copy', 'Copy the result', () => copyText(output.textContent))),
          output)),
      h('div', { class: 'card pad', style: 'margin-top:16px' },
        h('h3', null, 'From code'),
        codeBlock(`curl -X POST "${location.origin}/graphql/v1" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"query": "{ ${collections[0] ? collections[0].name.replace('.', '_') : 'table'}Collection(first: 5) { edges { node { id } } } }"}'`, 'Any project key')));
  }

  async function schemaDrawer() {
    const result = await runGraphQL(GRAPHQL_INTROSPECTION);
    const schema = result.data?.__schema;
    drawer('Schema', 'Every query and mutation you can run in this project, with its arguments.', ({ body, foot, close }) => {
      if (!schema) { body.append(h('div', { class: 'error-text' }, 'Could not load the schema.')); return; }
      const section = (title, fields) => [
        h('div', { class: 'section-title' }, title),
        h('div', { class: 'stack' }, (fields || []).map((f) => h('div', { class: 'schema-field' },
          h('div', { class: 'mono' }, h('strong', null, f.name),
            f.args?.length ? `(${f.args.map((a) => `${a.name}: ${typeName(a.type)}`).join(', ')})` : '',
            f.type ? `: ${typeName(f.type)}` : ''),
          f.description ? h('div', { class: 'hint' }, f.description) : null))),
      ];
      body.append(...section('Queries', schema.queryType?.fields), ...(schema.mutationType ? section('Mutations', schema.mutationType.fields) : []));
      foot.append(btn('Close', { onclick: close }));
    }, true);
  }

  // ---------------------------------------------------------------- Audit

  async function viewAudit(main, current) {
    const el = page(main);
    const banner = h('div', { class: 'banner neutral' }, 'Checking the audit chain…');
    const tbody = h('tbody');
    const more = h('div', { class: 'load-more' });

    const pal = h('div', { class: 'audit-octa' });
    const octa = window.anchorbaseMascot ? window.anchorbaseMascot(pal, { size: 70, sayAt: 'left', mood: 'thinking' }) : null;
    el.append(
      pageHead('Audit log', 'Every change to this project, by people and agents. The check below finds any change made around it.', pal),
      banner,
      h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', { class: 'audit-table' },
        h('thead', null, h('tr', null,
          h('th', null, '#'), h('th', { class: 'hide-phone' }, 'When'), h('th', null, 'Who'), h('th', null, 'Action'),
          h('th', { class: 'hide-phone' }, 'Target'), h('th', { class: 'hide-narrow' }, 'Detail'))),
        tbody)), more));

    async function verify() {
      banner.className = 'banner neutral';
      banner.replaceChildren('Checking the audit chain…');
      octa?.mood('thinking');
      const res = await api('GET', P('/audit/verify'));
      if (!current()) return;
      const v = res.data;
      if (octa && v.valid) octa.mood('idle').mood('happy', 2400).say('Every entry checks out.', 2800);
      else if (octa) octa.mood('alert').say(v.rows ? 'Someone changed rows outside Anchorbase.' : 'The chain is broken.', 4200);
      const again = btn('Verify again', { small: true, onclick: verify });
      if (v.valid) {
        banner.className = 'banner ok';
        banner.replaceChildren(h('span', null, h('strong', null, 'All accounted for. '),
          `${v.entries.toLocaleString()} entries in an unbroken chain, and all ${v.rows.checked.toLocaleString()} rows match it. Head `, h('code', null, `${v.head.slice(0, 16)}…`)), again);
      } else if (v.rows) {
        banner.className = 'banner bad';
        const list = v.rows.problems.slice(0, 10);
        banner.replaceChildren(h('div', null,
          h('strong', null, 'Changed outside Anchorbase. '), v.problem,
          h('ul', { class: 'row-problems' }, list.map((r) => h('li', null, h('code', null, `${r.collection}/${r.id}`), ': ', r.problem))),
          v.rows.problems.length > list.length || v.rows.more ? h('span', { class: 'hint' }, 'And more.') : null), again);
      } else {
        banner.className = 'banner bad';
        banner.replaceChildren(h('span', null, h('strong', null, 'Chain broken'),
          v.brokenAtSeq != null ? ` at #${v.brokenAtSeq}` : '', `: ${v.problem}`), again);
      }
    }

    async function loadBefore(beforeSeq) {
      const after = Math.max(0, beforeSeq - 101);
      const limit = beforeSeq - 1 - after;
      if (limit <= 0) { more.replaceChildren(h('span', { class: 'hint' }, 'The log is empty.')); return; }
      const res = await api('GET', P(`/audit?after=${after}&limit=${limit}`));
      if (!current()) return;
      const entries = (res.data || []).slice().reverse();
      tbody.append(...entries.map((e) => h('tr', null,
        h('td', { class: 'mono hint' }, e.seq),
        h('td', { class: 'hide-phone nowrap' }, fmtTime(e.at)),
        h('td', { class: 'who-cell' }, e.actorName, ' ', pill(e.actorKind)),
        h('td', null,
          h('div', { class: 'mono nowrap' }, e.action),
          h('div', { class: 'show-phone hint' }, fmtTime(e.at))),
        h('td', { class: 'hide-phone cell', title: [e.collection, e.recordId].filter(Boolean).join('/') },
          e.collection ? `${e.collection}${e.recordId ? ` / ${shortId(e.recordId)}` : ''}` : '—'),
        h('td', { class: 'hide-narrow cell hint', title: e.detail || '' }, e.detail || ''))));
      state.audit.oldest = after + 1;
      more.replaceChildren(after > 0
        ? btn('Load older entries', { onclick: () => loadBefore(state.audit.oldest) })
        : h('span', { class: 'hint' }, 'Start of the log.'));
    }

    const fresh = await api('GET', P(''));
    if (!current()) return;
    state.me.project = fresh.data;
    await Promise.all([verify(), loadBefore(state.me.project.lastSeq + 1)]);
  }

  // ---------------------------------------------------------------- API docs

  async function viewDocs(main, current) {
    const res = await api('GET', P('/collections'));
    if (!current()) return;
    const collections = res.data || [];
    const topic = state.docs.topic;
    const { list, content } = split(main, 'API docs');

    const topics = [
      { id: 'intro', label: 'Introduction' },
      { id: 'auth', label: 'Keys and access' },
      ...collections.map((c) => ({ id: `t:${c.name}`, label: c.name, group: 'Tables' })),
      { id: 'storage', label: 'Storage', group: 'Platform' },
      { id: 'realtime', label: 'Realtime', group: 'Platform' },
      { id: 'sync', label: 'Offline sync', group: 'Platform' },
      { id: 'graphql', label: 'GraphQL', group: 'Platform' },
      { id: 'mcp', label: 'MCP', group: 'Agents' },
      { id: 'a2a', label: 'Agent2Agent', group: 'Agents' },
    ];
    let group = null;
    for (const t of topics) {
      if (t.group && t.group !== group) { list.append(h('div', { class: 'sub-group' }, t.group)); group = t.group; }
      list.append(subItem(t.label, t.id === topic, () => { state.docs.topic = t.id; show(); }));
    }

    const base = `${location.origin}${P('')}`;
    const doc = h('div', { class: 'page docs' });
    content.append(doc);
    const H = (title, text) => [h('h1', null, title), text ? h('p', { class: 'lead' }, text) : null];
    const sec = (title, text, ...code) => h('section', null, h('h2', null, title), text ? h('p', null, text) : null, code);

    if (topic === 'intro') {
      doc.append(...H('Introduction', 'Every project gets a REST API, a realtime stream, file storage and two agent front doors (MCP and A2A), all behind the same keys, grants and approval gate.'),
        sec('Base URL', null, codeBlock(base)),
        sec('Your first request', 'Send a key in the Authorization header.', codeBlock(`curl "${base}/collections" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
        sec('How writes work', 'Owner keys write directly. Agent keys write directly only where their grant allows it; otherwise the write becomes a proposal that waits for an owner to approve it, and the API answers 202 with the proposal. Every write lands in the hash-chained audit log.'));
    } else if (topic === 'auth') {
      doc.append(...H('Keys and access', 'Owner keys can do everything. Agent keys carry grants per table, bucket or connected agent.'),
        sec('Grants', 'A grant names a target and what the key may do there. Targets: a table name, "bucket:<name>", "topic:<name>" (stream topics; read consumes, write publishes), "agent:<name>", or "*" for everything.',
          codeBlock(JSON.stringify({ name: 'intake agent', kind: 'agent', grants: [
            { collection: 'invoices', read: true, write: true, requireApproval: true },
            { collection: 'bucket:site-photos', read: true, write: true, requireApproval: false },
            { collection: 'agent:comparables-finder', write: true, requireApproval: true },
          ] }, null, 2), 'POST /keys')),
        sec('Errors', null, codeBlock('401 no key or unknown key\n403 the key may not do this\n404 not found (or not this key\'s project)\n409 version conflict: you changed an old version\n421 the project lives in another region\n422 the data does not match the table')));
    } else if (topic.startsWith('t:')) {
      const c = collections.find((x) => x.name === topic.slice(2));
      if (!c) { state.docs.topic = 'intro'; show(); return; }
      const sample = Object.fromEntries(c.fields.filter((f) => f.required).map((f) => [f.name,
        f.values?.[0] ?? { string: 'text', number: 1.5, integer: 1, boolean: true, date: '2026-12-09', datetime: '2026-12-09T10:00:00Z', json: {} }[f.type]]));
      const url = `${base}/collections/${c.name}/records`;
      doc.append(...H(c.name, c.description || 'A table in this project.'),
        h('div', { class: 'card' }, h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'Column'), h('th', null, 'Type'), h('th', null, 'Required'), h('th', null, 'Notes'))),
          h('tbody', null, c.fields.map((f) => h('tr', null, h('td', { class: 'mono' }, f.name), h('td', null, f.type),
            h('td', null, f.required ? 'yes' : ''), h('td', { class: 'hint' }, [f.values ? `One of: ${f.values.join(', ')}` : null, f.description].filter(Boolean).join('. '))))))),
        sec('Read rows', 'Filters, sorting and paging use the same syntax as Supabase (PostgREST): eq, neq, gt, gte, lt, lte, in, is, like, ilike, not. and or=(…). Send "Prefer: count=exact" for the total in Content-Range.',
          codeBlock(`curl "${url}?limit=50" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`, 'Newest 50'),
          codeBlock(`curl "${url}?${c.fields[0]?.name || 'field'}=eq.value&order=_updated_at.desc&limit=20&offset=40&select=${c.fields.slice(0, 3).map((f) => f.name).join(',')}" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" -H "Prefer: count=exact"`, 'Filter, sort, page, select')),
        sec('Read one row', 'Add ?asOf=<seq> to see it as it was at an earlier point in the audit log.', codeBlock(`curl "${url}/<id>" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
        sec('Insert a row', null, codeBlock(`curl -X POST "${url}" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '${JSON.stringify({ data: sample, reason: 'Why this change' })}'`)),
        sec('Update a row', 'Send only the columns that change, with the version you read. A stale version gets 409 and the current row.',
          codeBlock(`curl -X PATCH "${url}/<id>" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"data": {...}, "baseVersion": 3, "reason": "Why"}'`)),
        sec('Delete a row', null, codeBlock(`curl -X DELETE "${url}/<id>?baseVersion=3" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
        sec('From JavaScript', null, codeBlock(`const res = await fetch("${url}", {\n  headers: { Authorization: \`Bearer \${key}\` },\n});\nconst rows = await res.json();`)));
    } else if (topic === 'storage') {
      doc.append(...H('Storage', 'Buckets of files, kept in this project\'s region. Uploads and deletes are audited with each file\'s SHA-256.'),
        sec('Upload', 'PUT the raw bytes. The path can include folders.', codeBlock(`curl -X PUT "${base}/buckets/<bucket>/files/reports/site.pdf" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/pdf" \\\n  --data-binary @site.pdf`)),
        sec('Download', null, codeBlock(`curl "${base}/buckets/<bucket>/files/reports/site.pdf" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" -o site.pdf`)),
        sec('Signed link', 'A link anyone can open until it expires (up to 7 days).', codeBlock(`curl -X POST "${base}/buckets/<bucket>/sign" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"path": "reports/site.pdf", "expiresIn": 3600}'`)),
        sec('Public buckets', 'Files in a public bucket are served without a key.', codeBlock(`${location.origin}/storage/v1/public/${state.me.project.id}/<bucket>/<path>`)));
    } else if (topic === 'realtime') {
      doc.append(...H('Realtime', 'One server-sent-events stream per client: row changes the key may read, broadcast messages and presence.'),
        sec('Subscribe', 'Pass since=<seq> to replay from a point; otherwise you get changes from now on.', codeBlock(`curl -N "${base}/realtime?channels=room-1&collections=<table>" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
        sec('Events', null, codeBlock('event: change     a row was created, updated or deleted (the row, with its version and seq)\nevent: broadcast  a message sent to a channel you joined\nevent: presence   someone joined or left a channel you joined, with the member list\nevent: ready      connected; carries your cursor')),
        sec('Broadcast', null, codeBlock(`curl -X POST "${base}/realtime/broadcast" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"channel": "room-1", "event": "cursor-moved", "payload": {"x": 10}}'`)));
    } else if (topic === 'sync') {
      doc.append(...H('Offline sync', 'Clients keep a cursor, pull every change after it (deletes included), and push their own changes with the version each was based on.'),
        sec('Pull', null, codeBlock(`curl "${base}/sync/pull?since=0" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
        sec('Push', 'Each change comes back applied, pending approval, or a conflict with the server\'s copy.', codeBlock(`curl -X POST "${base}/sync/push" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"changes": [{"collection": "<table>", "operation": "update", "id": "<id>", "baseVersion": 2, "data": {...}}]}'`)));
    } else if (topic === 'graphql') {
      doc.append(...H('GraphQL', 'Every project has a GraphQL API built from its tables, in the same shape as Supabase\'s pg_graphql. It honours each key\'s grants, and writes that need approval come back as proposals.'),
        sec('Endpoint', 'POST a query with a project key. Signed-in people can use the project path.', codeBlock(`${location.origin}/graphql/v1\n${location.origin}${P('/graphql')}`)),
        sec('Queries', 'Each table has <table>Collection with first, after, offset, filter and orderBy, returning edges, pageInfo and totalCount; and a lookup by id.',
          codeBlock('{\n  invoicesCollection(\n    first: 20\n    filter: { currency: { eq: "NZD" }, amount: { gte: 5000 }, or: [{ status: { eq: "sent" } }, { status: { eq: "overdue" } }] }\n    orderBy: [{ amount: DescNullsLast }]\n  ) {\n    totalCount\n    edges { cursor node { id number amount } }\n    pageInfo { hasNextPage endCursor }\n  }\n}')),
        sec('References', 'A field that links to another table gets the row it points at (customer_id → customer), and that table gets a collection back (ordersCollection).',
          codeBlock('{\n  ordersCollection(first: 5) {\n    edges { node { id total customer { id full_name } } }\n  }\n}')),
        sec('Mutations', 'insertInto<Table>Collection, update<Table>Collection and deleteFrom<Table>Collection. Each is all or nothing; update and delete change at most atMost rows (default 1).',
          codeBlock('mutation {\n  updateInvoicesCollection(set: { status: "paid" }, filter: { id: { eq: "INV-1042" } }) {\n    affectedCount\n    records { id status _version }\n    proposals { id status }\n  }\n}')),
        sec('Every row also has', null, codeBlock('id, _version, _seq, _updated_at, _updated_by')));
    } else if (topic === 'mcp') {
      doc.append(...H('MCP', 'Connect Claude or any MCP client as an agent. The key decides what the agent may do.'),
        sec('Claude Code', null, codeBlock(`claude mcp add --transport http anchorbase ${location.origin}/mcp \\\n  --header "Authorization: Bearer $AGENT_KEY"`)),
        sec('Tools', 'list_collections, query_records, get_record, get_record_history, submit_change, list_my_proposals, list_agents, hand_off, get_handoff. There is no approve tool: approving needs a person.'));
    } else if (topic === 'a2a') {
      doc.append(...H('Agent2Agent', 'This project is an A2A agent. Other agents discover it from its card and send tasks over JSON-RPC.'),
        sec('Agent card', null, codeBlock(`${location.origin}/a2a/${state.me.project.id}/.well-known/agent-card.json`)),
        sec('Send a task', 'One skill per task, as a data part. Writes that need approval come back in state auth-required; poll tasks/get for the decision.',
          codeBlock(`curl -X POST "${location.origin}/a2a/${state.me.project.id}" \\\n  -H "Authorization: Bearer $AGENT_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '${JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'message/send', params: { message: { kind: 'message', role: 'user', messageId: 'm1', parts: [{ kind: 'data', data: { skill: 'query_records', input: { collection: '<table>' } } }] } } })}'`)),
        sec('Methods', null, codeBlock('message/send   run a skill; returns a task\ntasks/get      the task now (and the decision, once a person has made it)\ntasks/cancel   withdraw a task that is waiting for approval')),
        sec('Handing work to other agents', 'Connect agents on the Agents page. An agent here calls the hand_off tool (MCP) or POST /handoffs; it waits for your approval unless you turned that off.'));
    }
  }

  // ---------------------------------------------------------------- API keys

  async function viewKeys(main, current) {
    const el = page(main);
    const tabs = state.session ? [{ value: 'people', label: 'People' }, { value: 'keys', label: 'API keys' }] : [{ value: 'keys', label: 'API keys' }];
    if (!tabs.some((t) => t.value === state.accessTab)) state.accessTab = tabs[0].value;
    el.append(pageHead('Access', state.accessTab === 'people'
      ? 'Who can do what in this project. Like SQL GRANT: a role, or exact rights per table, schema or bucket.'
      : 'Owner keys can do everything, including approving. Agent keys can only do what their grants allow.',
    tabs.length > 1 ? seg(tabs, state.accessTab, (t) => { state.accessTab = t; show(); }, 'Access section') : null));
    if (state.accessTab === 'people') { await viewPeople(el, current); return; }
    const body = h('div', null, loading());
    el.append(body);

    const [keysRes, packsRes, collectionsRes, bucketsRes, agentsRes, topicsRes] = await Promise.all([
      api('GET', P('/keys')), api('GET', '/v1/packs'), api('GET', P('/collections')), api('GET', P('/buckets')), api('GET', P('/agents')),
      api('GET', P('/streams/topics')),
    ]);
    if (!current()) return;

    const keys = keysRes.data || [];
    const installed = new Set((collectionsRes.data || []).map((c) => c.pack).filter(Boolean));
    const roles = (packsRes.data || []).filter((p) => installed.has(p.name))
      .flatMap((p) => p.roles.map((r) => ({ value: `${p.name}/${r.name}`, title: humanise(r.name.replace(/-/g, ' ')), description: r.description, pack: p.title })));
    const targets = grantTargets(collectionsRes.data, bucketsRes.data, agentsRes.data, topicsRes.data);

    body.replaceChildren(h('div', { class: 'keys-grid' },
      h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'Name'), h('th', null, 'Access'), h('th', { class: 'hide-phone' }, 'Created'), h('th', null, ''))),
        h('tbody', null, keys.map(keyRow))))),
      createKeyForm(roles, targets)));
  }

  /** Everything a grant can name: all, a schema, a table, a bucket, a stream topic or a connected agent. */
  function grantTargets(collections, buckets, agents, topics) {
    const own = (Array.isArray(topics) ? topics : []).filter((t) => t.kind === 'topic');
    const schemaNames = [...new Set((collections || []).map((c) => (c.name.includes('.') ? c.name.split('.')[0] : 'public')))];
    return [
      { value: '*', label: 'Everything' },
      ...schemaNames.map((x) => ({ value: `${x}.*`, label: `${x}.*`, hint: 'whole schema' })),
      ...(collections || []).map((c) => ({ value: c.name, label: c.name, hint: 'table' })),
      ...(buckets || []).map((b) => ({ value: `bucket:${b.name}`, label: `bucket:${b.name}`, hint: 'files' })),
      { value: 'topic:*', label: 'topic:*', hint: 'every stream topic' },
      ...own.map((t) => ({ value: `topic:${t.name}`, label: `topic:${t.name}`, hint: 'stream: read consumes, write publishes' })),
      ...(agents || []).map((a) => ({ value: `agent:${a.name}`, label: `agent:${a.name}`, hint: 'handoffs' })),
    ];
  }

  /** A person's access written as the SQL it corresponds to, for people who think in GRANT. */
  function sqlFor(person) {
    const who = `"${person.email}"`;
    switch (person.role) {
      case 'admin': return [`GRANT ALL PRIVILEGES ON ALL TABLES TO ${who};`, '-- plus: approve changes, manage keys, schema, storage and settings'];
      case 'editor': return [`GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES TO ${who};`, '-- plus: approve changes'];
      case 'viewer': return [`GRANT SELECT ON ALL TABLES TO ${who};`];
      case 'none': return [`REVOKE ALL PRIVILEGES ON ALL TABLES FROM ${who};`];
      default: {
        const lines = person.grants.map((g) => {
          const privs = [g.read && 'SELECT', g.write && 'INSERT, UPDATE', g.delete && 'DELETE'].filter(Boolean).join(', ') || 'NOTHING';
          const target = g.collection === '*' ? 'ALL TABLES'
            : g.collection.endsWith('.*') ? `ALL TABLES IN SCHEMA ${g.collection.slice(0, -2)}`
              : g.collection.startsWith('bucket:') ? `BUCKET ${g.collection.slice(7)}`
                : g.collection.startsWith('topic:') ? `TOPIC ${g.collection.slice(6)}`
                : g.collection.startsWith('agent:') ? `AGENT ${g.collection.slice(6)}`
                  : `TABLE ${g.collection}`;
          const gated = (g.write || g.delete) && g.requireApproval ? '  -- changes wait for approval' : '';
          return `GRANT ${privs} ON ${target} TO ${who};${gated}`;
        });
        if (person.canApprove) lines.push('-- plus: approve changes');
        return lines.length ? lines : [`-- no grants: ${who} sees nothing`];
      }
    }
  }

  const ROLE_TEXT = {
    admin: 'Everything, including keys and settings',
    editor: 'Read and change all data, approve changes',
    viewer: 'Read all data',
    custom: 'Exactly the grants you choose',
    none: 'No access; the project is hidden from them',
  };

  async function viewPeople(el, current) {
    const body = h('div', null, loading());
    el.append(body);
    const [peopleRes, cols, buckets, agents, topics] = await Promise.all([
      api('GET', P('/people')), api('GET', P('/collections')), api('GET', P('/buckets')), api('GET', P('/agents')), api('GET', P('/streams/topics')),
    ]);
    if (!current()) return;
    if (!peopleRes.ok) { body.replaceChildren(empty('People are not available here', peopleRes.data?.message || '')); return; }
    const targets = grantTargets(cols.data, buckets.data, agents.data, topics.data);

    body.replaceChildren(
      h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', { class: 'people-table' },
        h('thead', null, h('tr', null, h('th', null, 'Person'), h('th', null, 'Access in this project'), h('th', { class: 'hide-narrow' }, 'As SQL'))),
        h('tbody', null, peopleRes.data.map((p) => personRow(p, targets)))))),
      h('p', { class: 'hint', style: 'margin-top:12px' },
        'Organisation owners and admins always have full control. Everyone else gets their organisation role\'s default (member: editor, viewer: viewer) unless you set something here. Every change is written to the audit log.'));
  }

  function personRow(p, targets) {
    const roleCell = h('td', { class: 'role-cell wide' });
    const sql = h('td', { class: 'hide-narrow' }, h('pre', { class: 'sql' }, sqlFor(p).join('\n')));
    const me = p.userId === state.session?.user.id;

    async function save(body) {
      const r = await api('PUT', P(`/people/${enc(p.userId)}`), body);
      if (!r.ok) { toast(r.data?.message || 'Could not change access.'); show(); return; }
      toast(`${p.name} is now ${r.data.role}${r.data.overridden ? '' : ' (organisation default)'} here.`);
      show();
    }

    if (p.fixed) {
      roleCell.append(pill('admin', 'owner'), h('div', { class: 'hint' }, `Organisation ${p.orgRole}: always full control`));
    } else {
      const defaultRole = p.orgRole === 'viewer' ? 'viewer' : 'editor';
      roleCell.append(picker({
        label: `Access for ${p.name}`,
        value: p.overridden ? p.role : 'default',
        options: [
          { value: 'default', label: `Default (${defaultRole})`, hint: `from organisation ${p.orgRole}` },
          ...['admin', 'editor', 'viewer', 'custom', 'none'].map((r) => ({ value: r, label: r === 'none' ? 'No access' : r, hint: ROLE_TEXT[r] })),
        ],
        onChange: (v) => {
          if (v === 'custom') { customAccessDrawer(p, targets, save); return; }
          if (me && v === 'none') { toast('You cannot take your own access away.'); show(); return; }
          save({ role: v });
        },
      }));
      if (p.role === 'custom') {
        roleCell.append(h('button', { type: 'button', class: 'link', onclick: () => customAccessDrawer(p, targets, save) }, 'Edit grants'));
      }
    }

    return h('tr', null,
      h('td', null, h('div', null, h('strong', null, p.name), me ? h('span', { class: 'hint' }, ' (you)') : null),
        h('div', { class: 'hint' }, p.email), h('div', null, pill(`org ${p.orgRole}`, 'neutral'))),
      roleCell, sql);
  }

  /** Exact rights per table, schema, bucket or agent, with "needs approval" per grant: SQL GRANT plus a review step. */
  function customAccessDrawer(person, targets, save) {
    drawer(`Custom access for ${person.name}`, 'Pick what they can read, change and delete. Changes marked "needs approval" become proposals, like an agent\'s.', ({ body, foot, close }) => {
      const grants = (person.role === 'custom' && person.grants.length ? person.grants : [{ collection: targets[1]?.value || '*', read: true, write: false, delete: false, requireApproval: true }])
        .map((g) => ({ ...g }));
      let canApprove = person.role === 'custom' ? person.canApprove : false;
      const list = h('div', { class: 'grant-list' });
      const preview = h('pre', { class: 'sql' });
      const refresh = () => { preview.textContent = sqlFor({ ...person, role: 'custom', grants, canApprove }).join('\n'); };

      function addRow(g) {
        const row = h('div', { class: 'grant-row' },
          h('div', { class: 'grant-top' },
            picker({ options: targets, value: g.collection, label: 'Grant target', onChange: (v) => { g.collection = v; refresh(); } }),
            iconBtn('x', 'Remove grant', () => { row.remove(); grants.splice(grants.indexOf(g), 1); refresh(); })),
          h('div', { class: 'grant-flags' },
            ['read', 'write', 'delete'].map((flag) => h('label', { class: 'check' },
              h('input', { type: 'checkbox', checked: g[flag], onchange: (e) => { g[flag] = e.target.checked; refresh(); } }), flag)),
            toggle('Changes need approval', g.requireApproval, (v) => { g.requireApproval = v; refresh(); })));
        list.append(row);
      }

      grants.forEach(addRow);
      refresh();
      const error = h('div', { class: 'error-text', role: 'alert' });
      body.append(
        list,
        btn('Add grant', { small: true, icon: 'plus', onclick: () => { const g = { collection: '*', read: true, write: false, delete: false, requireApproval: true }; grants.push(g); addRow(g); refresh(); } }),
        h('div', { class: 'group', style: 'margin-top:16px' }, toggle('Can approve other people\'s and agents\' changes', canApprove, (v) => { canApprove = v; refresh(); })),
        h('div', { class: 'section-title' }, 'As SQL'),
        preview,
        error);
      foot.append(btn('Cancel', { onclick: () => { close(); show(); } }), btn('Save access', {
        kind: 'primary',
        onclick: async () => {
          if (!grants.length) { error.textContent = 'Add at least one grant, or choose No access.'; return; }
          close();
          await save({ role: 'custom', grants, canApprove });
        },
      }));
    }, true);
  }

  function grantSummary(key) {
    if (key.kind === 'owner') return ['Everything, can approve'];
    return key.grants.map((g) => {
      const can = [g.read && 'read', g.write && 'write', g.delete && 'delete'].filter(Boolean).join(', ') || 'nothing';
      const how = g.write || g.delete ? (g.requireApproval ? ' (needs approval)' : ' (direct)') : '';
      return `${g.collection === '*' ? 'Everything' : g.collection}: ${can}${how}`;
    });
  }

  function keyRow(key) {
    const isMe = key.id === state.me.keyId;
    const cell = h('td', { class: 'row-actions' });

    function idle() {
      if (key.revokedAt) cell.replaceChildren(pill('revoked'));
      else if (isMe) cell.replaceChildren(h('span', { class: 'hint' }, 'Your key'));
      else {
        cell.replaceChildren(btn('Revoke', {
          small: true, kind: 'danger',
          onclick: () => confirmInline(cell, 'Revoke now', async () => {
            const res = await api('DELETE', P(`/keys/${enc(key.id)}`));
            toast(res.ok ? `Revoked ${key.name}.` : res.data?.message || 'Could not revoke.');
            show();
          }),
        }));
      }
    }

    idle();
    return h('tr', null,
      h('td', null, h('div', null, h('strong', null, key.name), ' ', pill(key.kind)), h('div', { class: 'mono hint' }, `${key.prefix}…`)),
      h('td', { class: 'hint' }, grantSummary(key).map((line) => h('div', null, line))),
      h('td', { class: 'hide-phone hint nowrap' }, fmtTime(key.createdAt)),
      cell);
  }

  function createKeyForm(roles, targets) {
    const choices = [
      ...roles.map((r) => ({ value: r.value, title: r.title, description: r.description, hint: r.pack })),
      { value: 'custom', title: 'Custom agent', description: 'Pick exactly which tables, buckets and connected agents it may use, and what needs your approval.' },
      { value: 'owner', title: 'Owner', description: 'Full access to this project, including approving agent changes. Give this only to people.' },
    ];
    let picked = choices[0].value;

    const name = h('input', { type: 'text', id: 'key-name', placeholder: 'e.g. intake agent' });
    const result = h('div');
    const submit = btn('Create key', { kind: 'primary', submit: true });

    // Custom grants: one row per target.
    const grants = [];
    const grantList = h('div', { class: 'grant-list' });
    function addGrant() {
      const g = { collection: targets[0]?.value || '*', read: true, write: false, delete: false, requireApproval: true };
      const row = h('div', { class: 'grant-row' },
        h('div', { class: 'grant-top' },
          picker({ options: targets, value: g.collection, label: 'Grant target', onChange: (v) => { g.collection = v; } }),
          iconBtn('x', 'Remove grant', () => { row.remove(); grants.splice(grants.indexOf(g), 1); })),
        h('div', { class: 'grant-flags' },
          ['read', 'write', 'delete'].map((flag) => h('label', { class: 'check' },
            h('input', { type: 'checkbox', checked: g[flag], onchange: (e) => { g[flag] = e.target.checked; } }), flag)),
          toggle('Needs approval', true, (v) => { g.requireApproval = v; })));
      grants.push(g);
      grantList.append(row);
    }
    addGrant();
    const custom = h('div', { class: 'custom-grants', hidden: true },
      grantList, btn('Add grant', { small: true, icon: 'plus', onclick: addGrant }));

    const form = h('form', {
      class: 'card form',
      onsubmit: async (e) => {
        e.preventDefault();
        if (!name.value.trim()) { name.focus(); toast('Give the key a name.'); return; }
        let body;
        if (picked === 'owner') body = { name: name.value.trim(), kind: 'owner' };
        else if (picked === 'custom') {
          if (!grants.length) { toast('Add at least one grant.'); return; }
          body = { name: name.value.trim(), kind: 'agent', grants };
        } else body = { name: name.value.trim(), kind: 'agent', role: picked };
        submit.disabled = true;
        const res = await api('POST', P('/keys'), body);
        submit.disabled = false;
        if (!res.ok) { toast(res.data?.message || 'Could not create the key.'); return; }
        name.value = '';
        showSecret(result, res.data);
        refreshKeyTable();
      },
    },
    h('h3', null, 'New key'),
    h('div', { class: 'group' }, h('label', { class: 'field', for: 'key-name' }, 'Name'), name),
    h('fieldset', { class: 'group', style: 'border:none; padding:0; margin:0 0 14px' },
      h('legend', { class: 'field' }, 'Access'),
      h('div', { class: 'choices' }, choices.map((c, i) => h('label', { class: 'choice' },
        h('input', { type: 'radio', name: 'access', value: c.value, checked: i === 0, onchange: () => { picked = c.value; custom.hidden = picked !== 'custom'; } }),
        h('span', null, h('strong', null, c.title, c.hint ? h('span', { class: 'hint', style: 'font-weight:400' }, ` · ${c.hint}`) : null),
          h('span', { class: 'hint' }, c.description)))))),
    custom,
    submit,
    result);
    custom.hidden = picked !== 'custom';
    return form;
  }

  async function refreshKeyTable() {
    const res = await api('GET', P('/keys'));
    const tbody = mainEl.querySelector('.keys-grid table tbody');
    if (res.ok && tbody) tbody.replaceChildren(...res.data.map(keyRow));
  }

  function showSecret(target, created) {
    const secret = created.secret;
    const pid = state.me.project.id;
    const agent = created.key.kind === 'agent';
    target.replaceChildren(h('div', { class: 'secret', role: 'status' },
      h('strong', null, `Key for ${created.key.name}`),
      h('div', { class: 'hint' }, 'Shown this once. Store it somewhere safe now.'),
      h('code', null, secret),
      btn('Copy key', { small: true, icon: 'copy', onclick: () => copyText(secret) }),
      agent ? h('div', { style: 'margin-top:10px' },
        h('div', { class: 'hint' }, 'Connect Claude Code to this project as this agent:'),
        h('code', null, `claude mcp add --transport http anchorbase ${location.origin}/mcp --header "Authorization: Bearer ${secret}"`),
        h('div', { class: 'hint' }, 'Or point an A2A agent at:'),
        h('code', null, `${location.origin}/a2a/${pid}/.well-known/agent-card.json`)) : null));
  }

  // ---------------------------------------------------------------- Start

  async function start() {
    const query = new URLSearchParams(location.search);
    if (!state.key) {
      if (query.has('key')) { renderSignIn(); return; }
      const me = await fetch('/auth/me').then((r) => (r.ok ? r.json() : null)).catch(() => null);
      if (me) { await startSession(me); return; }
      location.href = `/login?next=${enc('/app' + location.hash)}`;
      return;
    }
    try {
      const res = await fetch('/v1/me', { headers: { Authorization: `Bearer ${state.key}` } });
      const me = res.ok ? await res.json() : null;
      if (me && me.kind === 'owner') { state.me = me; rememberProject(state.key, me); renderShell(); return; }
    } catch { /* fall through */ }
    signOut('That key is not accepted any more. Sign in again.');
  }

  window.addEventListener('hashchange', () => {
    const id = location.hash.slice(1);
    if (!state.me || !visibleViews().some((v) => v.id === id) || id === state.view) return;
    state.view = id;
    renderRail();
    show();
  });

  start();
})();
