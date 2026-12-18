// The consent page an MCP client sends a person to: pick the project and what the client may do, then approve or deny.
(() => {
  'use strict';

  const root = document.getElementById('auth');
  const query = location.search.slice(1);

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

  async function call(method, path, body) {
    const res = await fetch(path, {
      method, headers: { 'Content-Type': 'application/json', 'X-Anchorbase-Studio': '1' }, body: body ? JSON.stringify(body) : undefined,
    });
    return { ok: res.ok, data: await res.json().catch(() => ({})) };
  }

  function fail(message) {
    root.replaceChildren(h('h1', null, 'Cannot connect'), h('p', { class: 'sub' }, message));
  }

  async function start() {
    const r = await call('GET', `/oauth/request?${query}`);
    if (!r.ok) { fail(r.data.error_description || r.data.message || 'This request is not valid.'); return; }
    const { client, user, projects, access } = r.data;
    if (!projects.length) {
      fail(`${client.name} needs a project to work in, and you do not administer any here. Ask a project admin, or create a project first.`);
      return;
    }

    const project = h('select', { id: 'project', class: 'select' }, projects.map((p) => h('option', { value: p.id }, `${p.name}${p.organization ? ` · ${p.organization}` : ''}`)));
    const name = h('input', { id: 'name', type: 'text', value: `${client.name} (MCP)` });
    const choices = h('div', { class: 'oauth-choices' }, access.map((a, i) => h('label', { class: 'oauth-choice' },
      h('input', { type: 'radio', name: 'access', value: a.value, checked: i === access.length - 1 }), h('span', null, a.label))));
    const error = h('p', { class: 'error', role: 'alert' });

    async function decide(deny) {
      for (const b of root.querySelectorAll('button')) b.disabled = true;
      const picked = root.querySelector('input[name="access"]:checked')?.value;
      const res = await call('POST', '/oauth/approve', { query, projectId: project.value, access: picked, name: name.value, deny });
      if (!res.ok) {
        error.textContent = res.data.message || 'Could not finish. Try again.';
        for (const b of root.querySelectorAll('button')) b.disabled = false;
        return;
      }
      location.href = res.data.redirect;
    }

    root.replaceChildren(
      h('h1', null, `Connect ${client.name}?`),
      h('p', { class: 'sub' }, `${client.name} wants to work in one of your projects through MCP, as an agent. `,
        'It gets a key of its own, listed under Access, which you can pause or revoke at any time. Its changes follow the project\'s rules and approvals, and every one is in the audit log.'),
      h('form', { onsubmit: (e) => { e.preventDefault(); decide(false); } },
        h('div', { class: 'field' }, h('label', { for: 'project' }, 'Project'), project),
        h('div', { class: 'field' }, h('label', null, 'It may'), choices),
        h('div', { class: 'field' }, h('label', { for: 'name' }, 'Name it'), name),
        error,
        h('button', { class: 'button primary wide', type: 'submit' }, 'Connect'),
        h('button', { class: 'button wide', type: 'button', onclick: () => decide(true) }, 'Cancel')),
      h('p', { class: 'hint oauth-who' }, `Signed in as ${user.email}. After you connect, you go back to ${client.redirectHost}.`));
  }

  start().catch(() => fail('Could not reach the server.'));
})();
