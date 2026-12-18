import { P, ago, api, btn, drawer, empty, field, fmtTime, h, loading, pageHead, pill, seg, state, toast } from './core.js';
import { go, page, show } from './projects.js';

// ---------------------------------------------------------------- Agent activity

/**
 * What each agent has been doing: changes it made, rows it read, what it asked for and what happened to it. From here
 * a person can pause an agent's key, or undo everything it changed since a given time.
 */
export async function viewActivity(main, current) {
  const el = page(main);
  const a = state.activity || (state.activity = { days: 7, actor: null });
  el.append(pageHead('Agent activity',
    'What every agent read and changed. Pause one that misbehaves, or undo what it did.',
    seg([{ value: 1, label: 'Day' }, { value: 7, label: 'Week' }, { value: 30, label: 'Month' }], a.days, (d) => { a.days = d; show(); }, 'Period')));
  const body = h('div', { class: 'flow' }, loading());
  el.append(body);

  const [res, log] = await Promise.all([
    api('GET', P(`/agents/activity?days=${a.days}`)),
    api('GET', P(`/access-log?limit=200${a.actor ? `&actor=${encodeURIComponent(a.actor)}` : ''}`)),
  ]);
  if (!current()) return;
  const agents = res.data || [];
  if (!agents.length) {
    body.replaceChildren(empty('No agents yet', 'Create an agent key under Access; what it does shows up here.',
      btn('Open Access', { onclick: () => go('keys') })));
    return;
  }

  body.replaceChildren(
    h('div', { class: 'activity-grid' }, agents.map(agentCard)),
    readsCard(log.data || [], agents, a));
}

function statusOf(k) {
  if (k.revokedAt) return ['revoked', 'neutral'];
  if (k.expiresAt && new Date(k.expiresAt.endsWith('Z') ? k.expiresAt : `${k.expiresAt}Z`) < new Date()) return ['expired', 'neutral'];
  if (k.pausedAt) return ['paused', 'rejected'];
  return ['active', 'applied'];
}

function agentCard(x) {
  const k = x.key;
  const [status, kind] = statusOf(k);
  const p = x.proposals || {};
  const stat = (n, label) => h('div', { class: 'stat' }, h('strong', null, (n || 0).toLocaleString('en-NZ')), h('span', { class: 'hint' }, label));
  const actions = h('div', { class: 'row-gap' });
  if (!k.revokedAt) {
    actions.append(k.pausedAt
      ? btn('Resume', { small: true, icon: 'play', onclick: () => keyAction(k, 'resume') })
      : btn('Pause', { small: true, icon: 'pause', onclick: () => keyAction(k, 'pause') }));
  }
  if (x.changes > 0) actions.append(btn('Undo its changes…', { small: true, icon: 'arrow-counter-clockwise', onclick: () => undoDrawer(k) }));
  return h('article', { class: 'card pad agent-card' },
    h('div', { class: 'agent-head' }, h('strong', null, k.name), pill(status, kind)),
    h('div', { class: 'hint' }, k.lastUsedAt ? `Last used ${ago(k.lastUsedAt)}` : 'Not used yet', k.pausedReason ? ` · ${k.pausedReason}` : ''),
    h('div', { class: 'stats' },
      stat(x.changes, 'changes'), stat(x.reads, 'rows read'),
      stat(p.pending, 'waiting'), stat(p.applied, 'approved'), stat(p.rejected, 'rejected')),
    k.writesPerDay ? h('div', { class: 'hint' }, `Budget: ${k.writesPerDay.toLocaleString('en-NZ')} changes a day`) : null,
    actions);
}

async function keyAction(k, action) {
  const body = action === 'pause' ? { reason: `Paused from Agent activity by ${state.me?.name || 'an owner'}` } : {};
  const r = await api('POST', P(`/keys/${encodeURIComponent(k.id)}/${action}`), body);
  toast(r.ok ? (action === 'pause' ? `${k.name} is paused.` : `${k.name} can work again.`) : r.data?.message || 'Could not change the key.');
  show();
}

/** Undo everything an agent changed since a time: newest first, leaving alone rows people have changed since. */
function undoDrawer(k) {
  drawer(`Undo ${k.name}'s changes`, 'Each change is reversed with its own audit entry, newest first. A row someone changed afterwards is left alone and listed.', ({ body, foot, close }) => {
    let hours = 1;
    let since = new Date(Date.now() - 3600_000);
    const custom = h('input', { type: 'datetime-local', id: 'undo-since', hidden: true });
    custom.addEventListener('change', () => { if (custom.value) since = new Date(custom.value); });
    const pickWrap = h('div');
    const renderPick = () => pickWrap.replaceChildren(seg(
      [{ value: 1, label: 'Last hour' }, { value: 24, label: 'Last day' }, { value: 168, label: 'Last week' }, { value: 0, label: 'Since…' }],
      hours, (v) => { hours = v; custom.hidden = v !== 0; if (v) since = new Date(Date.now() - v * 3600_000); renderPick(); }, 'Since'));
    renderPick();
    const reason = h('textarea', { rows: 2, id: 'undo-reason', placeholder: 'Why (kept in the audit log)' });
    const result = h('div');
    body.append(field('Undo changes made', h('div', { class: 'stack' }, pickWrap, custom), null), field('Reason', reason, null, 'undo-reason'), result);
    const run = btn('Undo changes', { kind: 'danger', onclick: async () => {
      run.disabled = true;
      const r = await api('POST', P('/undo'), { actor: k.id, since: since.toISOString(), reason: reason.value.trim() || null });
      run.disabled = false;
      if (!r.ok) { toast(r.data?.message || 'Could not undo.'); return; }
      const left = (r.data.results || []).filter((x) => x.status !== 'undone');
      result.replaceChildren(h('div', { class: `banner ${left.length ? 'neutral' : 'ok'}` },
        `Undid ${r.data.undone} change${r.data.undone === 1 ? '' : 's'}.`,
        left.length ? h('ul', null, left.slice(0, 20).map((x) => h('li', null, h('code', null, `${x.collection || ''}/${x.recordId || ''}`), `: ${x.message || x.status}`))) : null));
      foot.replaceChildren(btn('Done', { kind: 'primary', onclick: () => { close(); show(); } }));
    } });
    foot.append(btn('Cancel', { onclick: close }), run);
  });
}

/** The read log: which agent read what, grouped by minute. */
function readsCard(entries, agents, a) {
  const who = [{ value: '', label: 'Every agent' }, ...agents.map((x) => ({ value: x.key.id, label: x.key.name }))];
  return h('section', { class: 'card' },
    h('div', { class: 'card-head pad' },
      h('h3', null, 'What agents read'),
      seg(who, a.actor || '', (v) => { a.actor = v || null; show(); }, 'Agent')),
    entries.length
      ? h('div', { class: 'table-wrap' }, h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'When'), h('th', null, 'Agent'), h('th', null, 'Table'), h('th', null, 'How'), h('th', null, 'Rows'), h('th', { class: 'hide-narrow' }, 'Some of them'))),
        h('tbody', null, entries.map((e) => h('tr', null,
          h('td', { class: 'nowrap hint', title: fmtTime(e.at) }, ago(e.at)),
          h('td', null, e.actorName),
          h('td', { class: 'mono' }, e.collection),
          h('td', null, `${e.action}${e.via ? ` · ${e.via}` : ''}`),
          h('td', null, e.count.toLocaleString('en-NZ')),
          h('td', { class: 'hide-narrow mono hint cell', title: e.sampleIds || '' }, e.sampleIds || ''))))))
      : h('p', { class: 'hint pad' }, 'Nothing read in this period.'));
}
