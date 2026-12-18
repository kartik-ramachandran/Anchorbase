import { P, ago, api, btn, codeBlock, confirmInline, copyField, drawer, empty, enc, field, fmtTime, h, icon, loading, pageHead, pill, plural, seg, shortId, state, toast, toggle } from './core.js';
import { page, show } from './projects.js';

// ---------------------------------------------------------------- Agents (A2A)

export async function viewAgents(main, current) {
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

export async function handoffDrawer(id) {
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

export function connectAgentDrawer() {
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
