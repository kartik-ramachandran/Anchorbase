import { P, api, app, btn, codeBlock, drawer, enc, field, h, icon, iconBtn, picker, pill, silk, state, toast } from './core.js';
import { go, refreshCount, show } from './projects.js';
import { access, openOrg, openSessionProject, signOut } from './shell.js';

// ---------------------------------------------------------------- Octa, the chat (bottom right)

/** Text from Octa, as paragraphs and lists with **bold** and `code`. Always text nodes, never HTML. */
export function octaText(text) {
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

export function octaDock() {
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

export function verifyBanner() {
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

export function orgSwitcher() {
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

export function sessionProjectSwitcher(project) {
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

export function newOrgProjectDrawer() {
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

export function newOrgDrawer() {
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
export function renderFirstProject() {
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

export function renderNoOrg() {
  app.replaceChildren(h('div', { class: 'signin' }, silk(), h('div', { class: 'signin-card' },
    h('h1', null, 'You are not in an organisation'),
    h('p', null, 'Create one to start a project, or ask a colleague to invite you to theirs.'),
    btn('Create an organisation', { kind: 'primary', onclick: () => newOrgDrawer() }),
    h('div', { class: 'signin-foot' }, h('button', { type: 'button', class: 'link', onclick: () => signOut() }, 'Sign out')))));
}
