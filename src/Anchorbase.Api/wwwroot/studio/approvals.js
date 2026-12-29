import { P, ago, api, authHeaders, btn, empty, enc, fmtBytes, fmtTime, fmtValue, h, icon, loading, pageHead, pill, plural, seg, shortId, state, toast } from './core.js';
import { page, refreshCount, show } from './projects.js';

// ---------------------------------------------------------------- Approvals

/**
 * Changes and handoffs waiting for a person. Changes an agent asked for together (a change set) are shown and decided
 * together. Pending cards can be ticked and decided in bulk; with the keyboard, j and k move between cards, a approves
 * and r rejects the one in focus, x ticks it.
 */
export async function viewApprovals(main, current) {
  const el = page(main);
  const status = state.approvals.status;
  el.append(pageHead('Approvals',
    'Changes and handoffs agents have asked for. Nothing here takes effect until you approve it.',
    seg(['pending', 'applied', 'rejected', 'conflicted', 'expired'], status, (s) => { state.approvals.status = s; show(); }, 'Status')));

  const list = h('div', { class: 'stack approvals-list' }, loading());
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

  // The rows as they are now, once each, so every card can show "now" against "proposed".
  const rows = new Map();
  await Promise.all([...new Set(proposals.filter((p) => p.status === 'pending' && !['create', 'publish', 'enqueue'].includes(p.operation) && !p.operation.startsWith('schema.') && !['upload', 'delete_file'].includes(p.operation))
    .map((p) => `${p.collection}\u0000${p.recordId}`))].map(async (k) => {
    const [collection, id] = k.split('\u0000');
    const r = await api('GET', P(`/collections/${enc(collection)}/records/${enc(id)}`));
    rows.set(k, r.ok ? r.data : null);
  }));
  if (!current()) return;
  const rowOf = (p) => rows.get(`${p.collection}\u0000${p.recordId}`) ?? null;

  // Change sets together, in the order their first change arrived.
  const groups = [];
  const sets = new Map();
  for (const p of proposals) {
    if (!p.changeSetId) { groups.push([p]); continue; }
    if (!sets.has(p.changeSetId)) { sets.set(p.changeSetId, []); groups.push(sets.get(p.changeSetId)); }
    sets.get(p.changeSetId).push(p);
  }

  const selection = new Map(); // card element -> the ids it stands for, and whether it is a set.
  const bar = status === 'pending' && proposals.length > 0 ? bulkBar(selection) : null;
  const cards = groups.map((g) => (g.length > 1 || g[0].changeSetId ? changeSetCard(g, rowOf, selection, bar) : proposalCard(g[0], rowOf(g[0]), selection, bar)));
  list.replaceChildren(...[bar?.el, ...handoffs.map(handoffCard), ...cards].filter(Boolean));
  keyboard(list, current);
}

/** "Approve selected" and "Reject selected", for the cards ticked below. */
function bulkBar(selection) {
  const count = h('span', { class: 'hint' }, 'Tick changes to decide several at once.');
  const note = h('input', { type: 'text', placeholder: 'Note for all (optional)', 'aria-label': 'Note for the selected changes' });
  const approve = btn('Approve selected', { kind: 'approve', small: true, disabled: true });
  const reject = btn('Reject selected', { kind: 'danger', small: true, disabled: true });
  const all = h('input', { type: 'checkbox', 'aria-label': 'Select every change' });
  const el = h('div', { class: 'card bulk-bar' }, h('label', { class: 'check' }, all, 'All'), count, note, approve, reject);

  function refresh() {
    const n = [...selection.values()].reduce((s, x) => s + x.ids.length, 0);
    count.textContent = n ? `${plural(n, 'change')} selected` : 'Tick changes to decide several at once.';
    approve.disabled = reject.disabled = n === 0;
    el.classList.toggle('has-picks', n > 0);
    all.checked = n > 0 && [...document.querySelectorAll('.approvals-list .pick')].every((c) => c.checked);
  }

  all.addEventListener('change', () => {
    for (const box of document.querySelectorAll('.approvals-list .pick')) {
      if (box.checked !== all.checked) { box.checked = all.checked; box.dispatchEvent(new Event('change')); }
    }
  });

  async function decide(action) {
    approve.disabled = reject.disabled = true;
    const body = note.value.trim() ? { note: note.value.trim() } : {};
    const singles = [...selection.values()].filter((x) => !x.set).flatMap((x) => x.ids);
    const setIds = [...selection.values()].filter((x) => x.set).map((x) => x.set);
    let done = 0;
    const problems = [];
    if (singles.length) {
      const r = await api('POST', P(`/proposals/${action}`), { ids: singles, ...body });
      for (const x of r.data?.results || []) {
        if (x.status === 'error') problems.push(x.message);
        else done += 1;
      }
    }
    for (const id of setIds) {
      const r = await api('POST', P(`/changesets/${enc(id)}/${action}`), body);
      if (r.ok) done += 1; else problems.push(r.data?.message || `Could not ${action} change set ${shortId(id)}.`);
    }
    toast(problems.length
      ? `${done} decided; ${problems.length} could not be: ${problems[0]}`
      : `${action === 'approve' ? 'Approved' : 'Rejected'} ${done} ${done === 1 ? 'item' : 'items'}.`);
    await refreshCount();
    show();
  }

  approve.addEventListener('click', () => decide('approve'));
  reject.addEventListener('click', () => decide('reject'));
  return { el, refresh };
}

/** A tick box that adds a card to the bulk selection. */
function pickBox(card, entry, selection, bar, label) {
  const box = h('input', { type: 'checkbox', class: 'pick', 'aria-label': label });
  box.addEventListener('change', () => {
    if (box.checked) selection.set(card, entry); else selection.delete(card);
    card.classList.toggle('picked', box.checked);
    bar?.refresh();
  });
  return box;
}

/** Who asked, when, under which policy, how many approvals it needs, and when it lapses. */
function metaLine(p) {
  const approvals = Array.isArray(p.approvals) ? p.approvals : [];
  const needs = p.requiredApprovals > 1;
  return h('div', { class: 'proposal-meta' },
    'Proposed by ', h('strong', null, p.proposedByName), ' · ', h('span', { title: fmtTime(p.createdAt) }, ago(p.createdAt)),
    p.policy ? [' · ', h('span', { class: 'policy-tag', title: 'The policy that decided this needs approval' }, icon('shield-check', 14), p.policy)] : null,
    needs ? [' · ', h('span', { class: 'approvals-count', title: approvals.map((a) => `${a.name}, ${fmtTime(a.at)}`).join('\n') },
      `${approvals.length} of ${p.requiredApprovals} approvals`, approvals.length ? ` (${approvals.map((a) => a.name).join(', ')})` : '')] : null,
    p.status === 'pending' && p.expiresAt ? [' · ', h('span', { title: fmtTime(p.expiresAt) }, `lapses ${until(p.expiresAt)}`)] : null);
}

/** "in 3 hours", for a time ahead. */
function until(s) {
  const ms = new Date(s.endsWith('Z') ? s : `${s}Z`).getTime() - Date.now();
  if (ms <= 0) return 'now';
  const m = Math.round(ms / 60000);
  if (m < 60) return `in ${plural(m, 'minute')}`;
  const hrs = Math.round(m / 60);
  return hrs < 48 ? `in ${plural(hrs, 'hour')}` : `in ${plural(Math.round(hrs / 24), 'day')}`;
}

/** A warning when the row changed under the proposal in a way that stops it applying. */
function staleWarning(p, currentRecord) {
  if (p.operation === 'create') return null;
  const gone = !currentRecord || currentRecord.deleted;
  const clashes = (p.changedSince || []).filter((f) => f !== '*');
  if (!gone && !(p.changedSince && p.changedSince.length > 0)) return null;
  return h('div', { class: 'warning' }, gone
    ? 'This row no longer exists. Approving will not apply anything.'
    : clashes.length
      ? `Someone changed ${clashes.join(', ')} since the agent proposed this (version ${p.baseVersion} → ${currentRecord.version}). Approving will not apply it; reject it and let the agent re-propose.`
      : `This row has changed since the agent proposed this (version ${p.baseVersion} → ${currentRecord.version}). Approving will not apply it; reject it and let the agent re-propose.`);
}

/** Rows this change points at that moved since it was proposed: what they said then, and now. */
function parentWarnings(p) {
  return (p.parentChanges || []).map((c) => {
    const row = `${c.field} (${c.table} ${shortId(c.id)})`;
    if (c.gone) return h('div', { class: 'warning' }, `The ${row} it points at has been deleted. Approving will not apply anything.`);
    const stops = c.stops || [];
    const what = (c.fields || []).map((f) => h('li', null, h('strong', null, f.name), ': ',
      h('span', { class: 'old' }, fmtValue(f.before ?? null)), ' → ', h('span', { class: 'new' }, fmtValue(f.now ?? null))));
    return h('div', { class: 'warning' },
      `The ${row} it points at has changed since this was proposed.`,
      what.length ? h('ul', { class: 'moved' }, what) : null,
      c.hidden ? h('div', null, 'Something you may not see changed too.') : null,
      stops.length ? h('div', null, `The policy “${c.policy}” does not let it apply after that (${stops.join(', ')}). Reject it and let the agent propose it again.`) : null);
  });
}

/**
 * What a delete takes with it. If that has grown since it was proposed, a box to tick first: `confirmed` then collects the
 * token that stands for exactly the rows shown here.
 */
function cascadeNotes(p, confirmed, onChange) {
  const out = [];
  const c = p.cascade;
  const tables = Object.entries(c?.tables || {}).map(([t, n]) => `${n.toLocaleString('en-NZ')} in ${t}`).join(', ');
  if (c?.grown) {
    out.push(h('div', { class: 'warning cascade-grown' },
      `This would now also delete or change ${plural(c.rows, 'row')}${tables ? ` (${tables})` : ''}. When it was proposed it was ${c.whenProposed.toLocaleString('en-NZ')}.`,
      h('label', { class: 'check' }, h('input', { type: 'checkbox', onchange: (e) => {
        if (e.target.checked) confirmed.add(c.token); else confirmed.delete(c.token);
        onChange();
      } }), 'I have seen this; include them all')));
  } else if (c?.rows > 0) {
    out.push(h('p', { class: 'hint' }, `Also deletes or changes ${plural(c.rows, 'row')}${tables ? `: ${tables}` : ''}.`));
  }
  if (p.pendingProposals > 0) out.push(h('div', { class: 'warning' }, `${plural(p.pendingProposals, 'other pending change')} depend${p.pendingProposals === 1 ? 's' : ''} on this row and will no longer apply once it is deleted.`));
  return out;
}

/** Keeps Approve off until every grown delete in the card has been confirmed. */
function holdUntilConfirmed(card, items, confirmed) {
  const needed = items.filter((p) => p.cascade?.grown).map((p) => p.cascade.token);
  const button = card.querySelector('.actions .approve');
  if (button) button.disabled = needed.some((t) => !confirmed.has(t));
}

const confirmBody = (confirmed) => (confirmed.size ? { confirmCascade: [...confirmed] } : {});

/** Several changes an agent asked for together: shown as one, approved or rejected as one. */
function changeSetCard(items, rowOf, selection, bar) {
  const first = items[0];
  const pending = items.every((p) => p.status === 'pending');
  const confirmed = new Set();
  const card = h('article', { class: 'card proposal change-set', tabindex: '0' });
  const head = h('div', { class: 'proposal-head' },
    icon('stack', 16),
    h('span', { class: 'proposal-title' }, `Change set · ${plural(items.length, 'change')}`),
    h('span', { class: 'mono hint', title: first.changeSetId }, shortId(first.changeSetId)),
    pill(first.status));
  if (pending && !items.some((p) => p.cascade?.grown)) head.prepend(pickBox(card, { ids: items.map((p) => p.id), set: first.changeSetId }, selection, bar, 'Select this change set'));
  card.append(head, metaLine(first),
    first.reason ? h('p', { class: 'reason' }, first.reason) : null,
    h('div', { class: 'set-items' }, items.map((p) => h('div', { class: 'set-item' },
      h('div', { class: 'set-item-head' }, h('strong', null, `${verbOf(p)} ${p.collection}`), ' ', h('span', { class: 'mono hint' }, shortId(p.recordId))),
      p.status === 'pending' ? [staleWarning(p, rowOf(p)), parentWarnings(p), cascadeNotes(p, confirmed, () => holdUntilConfirmed(card, items, confirmed))] : null,
      diffTable(p, rowOf(p))))),
    h('p', { class: 'hint' }, 'The agent asked for these together: they apply all at once, or not at all.'));

  if (pending) {
    card.append(decisionActions(`/changesets/${enc(first.changeSetId)}`, (action, res) => {
      if (action === 'approve' && res.ok) return `Applied all ${items.length} changes.`;
      if (action === 'approve' && res.status === 409) return res.data?.message || 'Nothing in the set was applied: part of it can no longer apply.';
      if (action === 'reject' && res.ok) return `Rejected all ${items.length} changes.`;
      return null;
    }, 'Approve all', 'Reject all', () => confirmBody(confirmed)));
    holdUntilConfirmed(card, items, confirmed);
  } else {
    card.append(decidedLine(first));
  }

  return card;
}

const verbOf = (p) => ({ create: 'Insert into', update: 'Update', delete: 'Delete from' }[p.operation] || p.operation);

export function proposalCard(p, currentRecord = null, selection = new Map(), bar = null) {
  if (p.operation === 'publish') return publishCard(p);
  if (p.operation.startsWith('schema.')) return schemaCard(p);
  if (p.operation === 'upload' || p.operation === 'delete_file') return fileCard(p);

  const editable = p.status === 'pending' && p.operation !== 'delete' && p.data && Object.keys(p.data).length > 0;
  const edits = {};
  const confirmed = new Set();
  const card = h('article', { class: 'card proposal', tabindex: '0' });
  const head = h('div', { class: 'proposal-head' },
    h('span', { class: 'proposal-title' }, `${verbOf(p)} ${p.collection}`),
    h('span', { class: 'mono hint', title: p.recordId }, shortId(p.recordId)),
    pill(p.status));
  if (p.status === 'pending' && !p.cascade?.grown) head.prepend(pickBox(card, { ids: [p.id] }, selection, bar, `Select the change to ${p.collection} ${p.recordId}`));
  const diff = h('div', null, diffTable(p, currentRecord));
  card.append(head, metaLine(p), p.reason ? h('p', { class: 'reason' }, p.reason) : null, diff);

  if (p.status === 'pending') {
    const warning = staleWarning(p, currentRecord);
    if (warning) card.append(warning);
    card.append(...parentWarnings(p), ...cascadeNotes(p, confirmed, () => holdUntilConfirmed(card, [p], confirmed)));
    if (editable) {
      // Edit before approving: the approver's figures are applied, and the log keeps what the agent asked for too.
      const editBtn = btn('Edit before approving', { small: true, icon: 'pencil-simple', onclick: () => {
        diff.replaceChildren(editTable(p, currentRecord, edits));
        editBtn.remove();
      } });
      card.append(h('div', { class: 'edit-row' }, editBtn));
    }
    card.append(commentsBlock(p));
    card.append(decisionActions(`/proposals/${enc(p.id)}`, (action, res) => {
      if (action === 'approve' && res.status === 202) return `Approved: ${res.data.proposal.approvals?.length ?? 1} of ${res.data.proposal.requiredApprovals}. It needs someone else's approval too.`;
      if (action === 'approve' && res.ok && res.data.record) return `Approved. The row is now at version ${res.data.record.version}.`;
      if (action === 'approve' && res.status === 409 && res.data?.proposal) return `Not applied. ${res.data.proposal.decisionNote || 'The row changed after the agent proposed this.'} It is under Conflicted.`;
      return null;
    }, 'Approve', 'Reject', () => ({ ...(Object.keys(edits).length ? { data: edits } : {}), ...confirmBody(confirmed) })));
    holdUntilConfirmed(card, [p], confirmed);
  } else {
    if (p.comments?.length) card.append(commentsBlock(p, true));
    card.append(decidedLine(p));
  }

  return card;
}

function decidedLine(p) {
  const word = { rejected: 'Rejected', applied: 'Approved', expired: 'Lapsed' }[p.status] || 'Could not apply';
  return h('div', { class: 'decided' },
    `${word}${p.status === 'expired' ? '' : ` by ${p.decidedBy || '—'}`}, ${fmtTime(p.decidedAt)}`,
    p.decisionNote ? h('div', null, `“${p.decisionNote}”`) : null);
}

/** The proposed values as inputs: what the approver types here is what gets applied. */
function editTable(p, currentRecord, edits) {
  const now = (currentRecord && !currentRecord.deleted && currentRecord.data) || {};
  const rows = Object.entries(p.data || {}).map(([k, v]) => {
    const input = h('input', { type: 'text', value: v === null ? '' : typeof v === 'object' ? JSON.stringify(v) : String(v), 'aria-label': `New value for ${k}` });
    input.addEventListener('input', () => {
      const text = input.value;
      let value = text;
      if (typeof v === 'number' && text.trim() !== '' && !Number.isNaN(Number(text))) value = Number(text);
      else if (typeof v === 'boolean') value = text === 'true';
      else if (v !== null && typeof v === 'object') { try { value = JSON.parse(text); } catch { value = text; } }
      if (JSON.stringify(value) === JSON.stringify(v)) delete edits[k]; else edits[k] = value;
      input.classList.toggle('edited', k in edits);
    });
    return h('tr', null, h('td', null, k),
      h('td', null, p.operation === 'create' ? h('span', { class: 'same' }, '—') : h('span', { class: 'old' }, fmtValue(now[k]))),
      h('td', null, input));
  });
  return h('div', { class: 'diff table-wrap' }, h('table', null,
    h('thead', null, h('tr', null, h('th', null, 'Column'), h('th', null, 'Now'), h('th', null, 'Apply'))),
    h('tbody', null, rows)));
}

/** The conversation about a proposal: people ask, the agent answers (over MCP or the API). */
function commentsBlock(p, readOnly = false) {
  const list = h('div', { class: 'comments' }, (p.comments || []).map(commentEl));
  if (readOnly) return list;
  const text = h('textarea', { rows: 1, placeholder: 'Ask the agent, or leave a note for the next approver', 'aria-label': 'Comment' });
  const send = btn('Comment', { small: true, onclick: async () => {
    const t = text.value.trim();
    if (!t) { text.focus(); return; }
    send.disabled = true;
    const r = await api('POST', P(`/proposals/${enc(p.id)}/comments`), { text: t });
    send.disabled = false;
    if (!r.ok) { toast(r.data?.message || 'Could not add the comment.'); return; }
    list.append(commentEl(r.data));
    text.value = '';
  } });
  return h('div', { class: 'comments-block' }, list, h('div', { class: 'comment-form' }, text, send));
}

const commentEl = (c) => h('div', { class: `comment ${c.byKind === 'agent' ? 'from-agent' : ''}` },
  h('div', { class: 'comment-head' }, h('strong', null, c.byName), ' ', pill(c.byKind, 'neutral'), ' ', h('span', { class: 'hint', title: fmtTime(c.at) }, ago(c.at))),
  h('div', null, c.text));

/** j and k move between cards, a approves the one in focus, r rejects it, x ticks it. Not while typing. */
function keyboard(list, current) {
  function onKey(e) {
    if (!current() || e.ctrlKey || e.metaKey || e.altKey) return;
    if (e.target.closest('input, textarea, select, [contenteditable]')) return;
    const cards = [...list.querySelectorAll('article.proposal')];
    if (!cards.length) return;
    const at = cards.indexOf(document.activeElement?.closest('article.proposal'));
    const focus = (i) => { const c = cards[Math.max(0, Math.min(cards.length - 1, i))]; c.focus(); c.scrollIntoView({ block: 'nearest', behavior: 'smooth' }); };
    const card = cards[at];
    if (e.key === 'j') { e.preventDefault(); focus(at + 1); }
    else if (e.key === 'k') { e.preventDefault(); focus(at < 0 ? 0 : at - 1); }
    else if (card && (e.key === 'a' || e.key === 'r')) { e.preventDefault(); card.querySelector(e.key === 'a' ? '.actions .approve' : '.actions .danger')?.click(); }
    else if (card && e.key === 'x') { e.preventDefault(); card.querySelector('.pick')?.click(); }
  }
  document.addEventListener('keydown', onKey);
  state.cleanups.push(() => document.removeEventListener('keydown', onKey));
}

/** Messages an agent asked to publish to a topic: what they are, and who asked. */
export function publishCard(p) {
  const topic = p.data?.topic || p.collection.replace(/^topic:/, '');
  const messages = p.data?.messages || [];
  const card = h('article', { class: 'card proposal', tabindex: '0' },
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
      p.decisionNote ? h('div', null, `“${p.decisionNote}”`) : null));
  }

  return card;
}

/** A change to the tables an agent asked for: what it would do, in words and as the definition. Only project admins approve. */
export function schemaCard(p) {
  const op = p.operation.slice('schema.'.length);
  const d = p.data || {};
  const title = {
    create_table: `New table ${p.collection}`,
    add_field: `Add ${p.recordId} to ${p.collection}`,
    change_field: `Change ${p.collection}.${p.recordId}`,
    drop_field: `Drop ${p.collection}.${p.recordId}`,
    create_index: `Index ${p.collection} on ${p.recordId.split(',').join(', ')}`,
  }[op] || p.operation;
  const fieldLine = (f) => `${f.name}: ${f.type}${f.required ? ', required' : ''}${f.references ? `, refers to ${f.references}` : ''}${f.values ? ` (${f.values.join(' | ')})` : ''}`;
  const detail = op === 'create_table'
    ? h('div', { class: 'stack' }, d.description ? h('p', { class: 'hint' }, d.description) : null, h('ul', { class: 'schema-fields' }, (d.fields || []).map((f) => h('li', { class: 'mono' }, fieldLine(f)))))
    : op === 'add_field' ? h('p', { class: 'mono' }, fieldLine(d.field || {}))
      : op === 'change_field' ? h('pre', { class: 'json' }, JSON.stringify(d.change || {}, null, 2))
        : op === 'drop_field' ? h('p', { class: 'warn-text' }, `Every row loses its ${p.recordId} value. Undo puts the field back, not the values.`)
          : h('p', { class: 'hint' }, d.unique ? 'Unique: no two rows may share these values.' : 'Makes filters on these fields fast.');
  const card = h('article', { class: 'card proposal', tabindex: '0' },
    h('div', { class: 'proposal-head' },
      icon('table', 16),
      h('span', { class: 'proposal-title' }, title),
      pill('table change', 'neutral'), pill(p.status)),
    h('div', { class: 'proposal-meta' },
      'Proposed by ', h('strong', null, p.proposedByName), ' · ', h('span', { title: fmtTime(p.createdAt) }, ago(p.createdAt))),
    p.reason ? h('p', { class: 'reason' }, p.reason) : null,
    detail);
  if (p.status === 'pending') {
    card.append(decisionActions(`/proposals/${enc(p.id)}`, (action, res) => {
      if (action === 'approve' && res.ok) return `${title}: done.`;
      if (action === 'approve' && res.status === 409) return `Not applied: ${res.data?.proposal?.decisionNote || res.data?.message || 'it no longer fits the table.'}`;
      if (action === 'approve' && res.status === 403) return res.data?.message || 'Only a project admin can approve a change to the tables.';
      return null;
    }));
  } else {
    card.append(h('div', { class: 'decided' },
      `${p.status === 'rejected' ? 'Rejected' : p.status === 'applied' ? 'Applied' : 'Could not apply'} by ${p.decidedBy || '—'}, ${fmtTime(p.decidedAt)}`,
      p.decisionNote ? h('div', null, `“${p.decisionNote}”`) : null));
  }

  return card;
}

/** A file an agent asked to upload or delete: what it is, a look at it first, then the decision. */
export function fileCard(p) {
  const bucket = p.collection.replace(/^bucket:/, '');
  const upload = p.operation === 'upload';
  const d = p.data || {};
  const look = h('div', { class: 'row-gap' });
  if (upload && p.status === 'pending') {
    look.append(btn('Look at it first', {
      small: true, icon: 'eye',
      onclick: async (e) => {
        e.currentTarget.disabled = true;
        const r = await fetch(P(`/proposals/${enc(p.id)}/file`), { headers: authHeaders() });
        if (!r.ok) { toast('Could not open it.'); return; }
        const blob = await r.blob();
        const url = URL.createObjectURL(blob);
        // Images are shown here; anything else is saved, never opened as a page.
        if ((d.contentType || '').startsWith('image/') && d.contentType !== 'image/svg+xml') look.append(h('img', { class: 'held-preview', src: url, alt: `The image ${p.recordId}` }));
        else { const a = h('a', { href: url, download: p.recordId.split('/').pop() }); document.body.append(a); a.click(); a.remove(); }
      },
    }));
  }
  const card = h('article', { class: 'card proposal', tabindex: '0' },
    h('div', { class: 'proposal-head' },
      icon(upload ? 'upload-simple' : 'trash', 16),
      h('span', { class: 'proposal-title' }, `${upload ? 'Upload to' : 'Delete from'} ${bucket}: ${p.recordId}`),
      pill('file', 'neutral'), pill(p.status)),
    h('div', { class: 'proposal-meta' },
      'Proposed by ', h('strong', null, p.proposedByName), ' · ', h('span', { title: fmtTime(p.createdAt) }, ago(p.createdAt))),
    p.reason ? h('p', { class: 'reason' }, p.reason) : null,
    upload ? h('p', { class: 'hint mono' }, `${d.contentType || 'file'} · ${fmtBytes(d.size || 0)} · SHA-256 ${(d.sha256 || '').slice(0, 16)}…`) : null,
    look);
  if (p.status === 'pending') {
    card.append(decisionActions(`/proposals/${enc(p.id)}`, (action, res) => {
      if (action === 'approve' && res.ok) return upload ? `${p.recordId} is in ${bucket} now.` : `${p.recordId} deleted.`;
      if (action === 'approve' && res.status === 409) return `Not applied: ${res.data?.proposal?.decisionNote || res.data?.message || 'it no longer fits.'}`;
      return null;
    }));
  } else {
    card.append(h('div', { class: 'decided' },
      `${p.status === 'rejected' ? 'Rejected' : p.status === 'applied' ? 'Applied' : 'Could not apply'} by ${p.decidedBy || '—'}, ${fmtTime(p.decidedAt)}`,
      p.decisionNote ? h('div', null, `“${p.decisionNote}”`) : null));
  }

  return card;
}

export function handoffCard(hf) {
  const parts = hf.message?.parts || [];
  return h('article', { class: 'card proposal', tabindex: '0' },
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

/** A note and Approve / Reject. extra() adds to the approve body (an approver's edits). */
export function decisionActions(path, describe, approveLabel = 'Approve', rejectLabel = 'Reject', extra = () => ({})) {
  const note = h('textarea', { rows: 1, placeholder: 'Note (optional)', 'aria-label': 'Decision note' });
  const approve = btn(approveLabel, { kind: 'approve' });
  const reject = btn(rejectLabel, { kind: 'danger' });

  async function decide(action) {
    approve.disabled = true;
    reject.disabled = true;
    const body = { ...(note.value.trim() ? { note: note.value.trim() } : {}), ...(action === 'approve' ? extra() : {}) };
    const res = await api('POST', P(`${path}/${action}`), body);
    toast(describe(action, res) || (res.ok ? (action === 'approve' ? 'Approved.' : 'Rejected.') : res.data?.message || `Could not ${action}.`));
    await refreshCount();
    show();
  }

  approve.addEventListener('click', () => decide('approve'));
  reject.addEventListener('click', () => decide('reject'));
  return h('div', { class: 'actions' }, note, approve, reject);
}

export function diffTable(p, currentRecord) {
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
