import { P, ago, api, btn, confirmInline, copyText, drawer, empty, enc, field, fmtTime, h, humanise, iconBtn, loading, pageHead, picker, pill, seg, state, toast, toggle } from './core.js';
import { page, show } from './projects.js';
import { mainEl } from './shell.js';

// ---------------------------------------------------------------- API keys

export async function viewKeys(main, current) {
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
export function grantTargets(collections, buckets, agents, topics) {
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
export function sqlFor(person) {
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
        const gated = ((g.write || g.delete) && g.requireApproval ? '  -- changes wait for approval' : '') + (g.schema ? '  -- may propose ALTER TABLE' : '');
        return `GRANT ${privs} ON ${target} TO ${who};${gated}`;
      });
      if (person.canApprove) lines.push('-- plus: approve changes');
      return lines.length ? lines : [`-- no grants: ${who} sees nothing`];
    }
  }
}

export const ROLE_TEXT = {
  admin: 'Everything, including keys and settings',
  editor: 'Read and change all data, approve changes',
  viewer: 'Read all data',
  custom: 'Exactly the grants you choose',
  none: 'No access; the project is hidden from them',
};

export async function viewPeople(el, current) {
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

export function personRow(p, targets) {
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
export function customAccessDrawer(person, targets, save) {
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
          schemaFlag(g, refresh),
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

/** "Ask for table changes": the grant lets an agent propose new tables, fields and indexes for a project admin to approve. */
function schemaFlag(g, onChange) {
  return h('label', { class: 'check', title: 'May propose new tables, fields and indexes. A project admin approves each one; dropping tables is never allowed.' },
    h('input', { type: 'checkbox', checked: !!g.schema, onchange: (e) => { g.schema = e.target.checked; onChange?.(); } }), 'ask for table changes');
}

export function grantSummary(key) {
  if (key.kind === 'owner') return ['Everything, can approve'];
  return key.grants.map((g) => {
    const can = [g.read && 'read', g.write && 'write', g.delete && 'delete'].filter(Boolean).join(', ') || 'nothing';
    const how = (g.write || g.delete ? (g.requireApproval ? ' (needs approval)' : ' (direct)') : '') + (g.schema ? ', may ask for table changes' : '');
    const limits = [g.fields?.length && `only ${g.fields.join(', ')}`, g.masked?.length && `masked ${g.masked.join(', ')}`, g.rows && `rows where ${g.rows}`].filter(Boolean);
    return `${g.collection === '*' ? 'Everything' : g.collection}: ${can}${how}${limits.length ? ` · ${limits.join(' · ')}` : ''}`;
  });
}

export function keyRow(key) {
  const isMe = key.id === state.me.keyId;
  const cell = h('td', { class: 'row-actions' });

  function idle() {
    if (key.revokedAt) { cell.replaceChildren(pill('revoked')); return; }
    if (isMe) { cell.replaceChildren(h('span', { class: 'hint' }, 'Your key')); return; }
    const revoke = btn('Revoke', {
      small: true, kind: 'danger',
      onclick: () => confirmInline(cell, 'Revoke now', async () => {
        const res = await api('DELETE', P(`/keys/${enc(key.id)}`));
        toast(res.ok ? `Revoked ${key.name}.` : res.data?.message || 'Could not revoke.');
        show();
      }),
    });
    cell.replaceChildren(h('div', { class: 'row-gap' },
      key.pausedAt
        ? btn('Resume', { small: true, icon: 'play', onclick: () => pauseKey(key, false) })
        : btn('Pause', { small: true, icon: 'pause', onclick: () => pauseKey(key, true) }),
      btn('Rotate', { small: true, icon: 'arrows-clockwise', onclick: () => rotateDrawer(key) }),
      btn('Limits', { small: true, icon: 'gear-six', onclick: () => keySettingsDrawer(key) }),
      revoke));
  }

  idle();
  return h('tr', { class: key.pausedAt ? 'paused-key' : '' },
    h('td', null, h('div', null, h('strong', null, key.name), ' ', pill(key.kind)), h('div', { class: 'mono hint' }, `${key.prefix}…`), keyStatus(key)),
    h('td', { class: 'hint' }, grantSummary(key).map((line) => h('div', null, line))),
    h('td', { class: 'hide-phone hint nowrap' }, fmtTime(key.createdAt), key.lastUsedAt ? h('div', null, `used ${ago(key.lastUsedAt)}`) : null),
    cell);
}

/** Paused, expiring, on a budget, or the new key that replaced another. */
function keyStatus(key) {
  const bits = [];
  if (key.pausedAt) bits.push(h('div', { class: 'key-flag bad' }, `Paused${key.pausedReason ? `: ${key.pausedReason}` : ''}`));
  if (key.expiresAt) {
    const at = new Date(key.expiresAt.endsWith('Z') ? key.expiresAt : `${key.expiresAt}Z`);
    bits.push(h('div', { class: `key-flag ${at < new Date() ? 'bad' : ''}` }, at < new Date() ? `Expired ${fmtTime(key.expiresAt)}` : `Expires ${fmtTime(key.expiresAt)}`));
  }
  if (key.writesPerDay) bits.push(h('div', { class: 'key-flag' }, `Up to ${key.writesPerDay.toLocaleString('en-NZ')} changes a day`));
  if (key.rotatedFrom) bits.push(h('div', { class: 'key-flag' }, 'Replaces an earlier key'));
  return bits.length ? h('div', { class: 'key-flags' }, bits) : null;
}

async function pauseKey(key, pause) {
  const r = await api('POST', P(`/keys/${enc(key.id)}/${pause ? 'pause' : 'resume'}`), pause ? { reason: `Paused by ${state.me?.name || 'an owner'}` } : {});
  toast(r.ok ? (pause ? `${key.name} is paused: it is refused until you resume it.` : `${key.name} can work again.`) : r.data?.message || 'Could not change the key.');
  show();
}

/** A new secret for the same access. The old one keeps working for a grace period, so agents can switch over. */
function rotateDrawer(key) {
  drawer(`Rotate ${key.name}`, 'Makes a new secret with the same access. Give the old one a little time if agents are using it now.', ({ body, foot, close }) => {
    let grace = 60;
    const pickWrap = h('div');
    const renderPick = () => pickWrap.replaceChildren(seg(
      [{ value: 0, label: 'Stop the old one now' }, { value: 60, label: 'Keep it for an hour' }, { value: 1440, label: 'Keep it for a day' }],
      grace, (v) => { grace = v; renderPick(); }, 'Grace period'));
    renderPick();
    const result = h('div');
    body.append(pickWrap, result);
    const run = btn('Rotate', { kind: 'primary', icon: 'arrows-clockwise', onclick: async () => {
      run.disabled = true;
      const r = await api('POST', P(`/keys/${enc(key.id)}/rotate`), { graceMinutes: grace });
      if (!r.ok) { run.disabled = false; toast(r.data?.message || 'Could not rotate.'); return; }
      showSecret(result, r.data);
      foot.replaceChildren(btn('Done', { kind: 'primary', onclick: () => { close(); show(); } }));
    } });
    foot.append(btn('Cancel', { onclick: close }), run);
  });
}

/** When a key stops working, and how many changes a day it may make. */
function keySettingsDrawer(key) {
  drawer(`Limits for ${key.name}`, 'An end date and a daily budget. A key over its budget is refused until the next day.', ({ body, foot, close }) => {
    const local = (s) => { if (!s) return ''; const d = new Date(s.endsWith('Z') ? s : `${s}Z`); return new Date(d.getTime() - d.getTimezoneOffset() * 60000).toISOString().slice(0, 16); };
    const expires = h('input', { type: 'datetime-local', id: 'key-expires', value: local(key.expiresAt) });
    const budget = h('input', { type: 'number', min: 1, id: 'key-budget', value: key.writesPerDay || '', placeholder: 'No limit' });
    body.append(
      field('Stops working at', expires, 'Leave empty for no end date.', 'key-expires'),
      field('Changes a day', budget, 'Leave empty for no limit. Proposals count too.', 'key-budget'));
    foot.append(btn('Cancel', { onclick: close }), btn('Save', { kind: 'primary', onclick: async () => {
      const patch = expires.value ? { expiresAt: new Date(expires.value).toISOString() } : { noExpiry: true };
      if (budget.value) patch.writesPerDay = Number(budget.value); else patch.noBudget = true;
      const r = await api('PATCH', P(`/keys/${enc(key.id)}`), patch);
      if (!r.ok) { toast(r.data?.message || 'Could not save.'); return; }
      toast(`Saved limits for ${key.name}.`);
      close();
      show();
    } }));
  });
}

/** Optional limits on a grant: only some fields, some masked, only rows that match a filter. */
function grantLimits(g) {
  const list = (text) => text.split(',').map((x) => x.trim()).filter(Boolean);
  const fields = h('input', { type: 'text', placeholder: 'e.g. name, region, status', 'aria-label': 'Only these fields' });
  const masked = h('input', { type: 'text', placeholder: 'e.g. email, phone', 'aria-label': 'Masked fields' });
  const rows = h('input', { type: 'text', placeholder: 'e.g. region=eq.nz', 'aria-label': 'Only rows where', class: 'mono' });
  fields.addEventListener('input', () => { const v = list(fields.value); g.fields = v.length ? v : undefined; });
  masked.addEventListener('input', () => { const v = list(masked.value); g.masked = v.length ? v : undefined; });
  rows.addEventListener('input', () => { g.rows = rows.value.trim() || undefined; });
  return h('details', { class: 'grant-limits' },
    h('summary', null, 'Limit to some fields or rows'),
    h('div', { class: 'grant-limit-grid' },
      h('label', null, h('span', { class: 'hint' }, 'Only these fields'), fields),
      h('label', null, h('span', { class: 'hint' }, 'Shown masked (•••)'), masked),
      h('label', null, h('span', { class: 'hint' }, 'Only rows where (REST filter)'), rows)),
    h('p', { class: 'hint' }, 'The key cannot see, filter on or change fields outside these, and never sees rows outside the filter.'));
}

export function createKeyForm(roles, targets) {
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
        schemaFlag(g),
        toggle('Needs approval', true, (v) => { g.requireApproval = v; })),
      grantLimits(g));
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

export async function refreshKeyTable() {
  const res = await api('GET', P('/keys'));
  const tbody = mainEl.querySelector('.keys-grid table tbody');
  if (res.ok && tbody) tbody.replaceChildren(...res.data.map(keyRow));
}

export function showSecret(target, created) {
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
