import { P, api, btn, confirmInline, drawer, enc, field, fmtTime, h, iconBtn, pageHead, picker, pill, state, toast, toggle } from './core.js';
import { TYPES, fieldRules } from './database.js';
import { openProject, page, rememberProject, show } from './projects.js';

// ---------------------------------------------------------------- Project settings

export async function viewSettings(main) {
  const el = page(main);
  const project = state.me.project;
  el.append(pageHead('Settings', 'This project\u2019s name, its backups and preview branches, and deleting it.'));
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
    h('div', { class: 'section-title' }, 'Usage and limits'),
    usageCard(),
    h('div', { class: 'section-title' }, 'Backups'),
    backupsCard(),
    h('div', { class: 'section-title' }, 'Preview branches'),
    branchesCard(),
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

export function newTableDrawer(existing, schema = 'public') {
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
        onChange: (t) => { col.type = t; col.values.hidden = t !== 'string'; col.dims.hidden = col.embedFrom.hidden = t !== 'vector'; col.rules?.refresh(); },
      });
      const req = toggle('Required', false, (v) => { col.required = v; });
      const links = picker({
        options: [{ value: '', label: 'Links to: nothing' }, ...existing.map((c) => ({ value: c.name, label: `Links to ${c.name}`, hint: 'reference' }))],
        value: '', label: 'Links to another table',
        onChange: (v) => { col.references = v || null; col.rules?.refresh(); },
      });
      links.classList.add('links-picker');
      col.rules = fieldRules({}, () => col.type, () => !!col.references);
      const row = h('div', { class: 'column-row' },
        h('div', { class: 'column-main' }, col.name, typePicker, iconBtn('x', 'Remove column', () => { row.remove(); columns.splice(columns.indexOf(col), 1); })),
        h('div', { class: 'column-extra' }, req, existing.length ? links : null, col.values, col.dims, col.embedFrom),
        col.rules.el);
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
          ...c.rules.read(),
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

export function describeAction(action) {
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

/**
 * Preview branches: a copy of this project's tables, functions, rules and policies (and, if asked, its rows) to try
 * changes in. Compare shows what a branch changed; merge applies it here, each change checked and in the audit log.
 */
function branchesCard() {
  const list = h('div', { class: 'branch-list' }, h('p', { class: 'hint' }, 'Loading…'));
  const result = h('div');
  const name = h('input', { type: 'text', id: 'br-name', placeholder: 'e.g. feature/credit-limits' });
  let withData = false;

  async function load() {
    const r = await api('GET', P('/branches'));
    if (!r.ok) { list.replaceChildren(h('p', { class: 'hint' }, r.data?.message || 'Branches are not available here.')); return; }
    list.replaceChildren(...(r.data.length ? r.data.map(row) : [h('p', { class: 'hint' }, 'No branches yet.')]));
  }

  function row(b) {
    const out = h('div', { class: 'branch-detail' });
    const actions = h('div', { class: 'row-gap' },
      btn('Compare', { small: true, onclick: () => compare(b, out) }),
      btn('Delete', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, `Delete ${b.name}`, async () => {
        const r = await api('DELETE', P(`/branches/${enc(b.id)}`));
        toast(r.ok ? `Deleted branch ${b.name}.` : r.data?.message || 'Could not delete it.');
        load();
      }) }));
    return h('article', { class: 'branch' },
      h('div', { class: 'branch-head' }, h('strong', { class: 'mono' }, b.name), b.mergedAt ? pill(`merged ${fmtTime(b.mergedAt)}`, 'applied') : pill('open', 'neutral'),
        h('span', { class: 'hint' }, `by ${b.createdBy}, ${fmtTime(b.createdAt)}`)),
      actions, out);
  }

  async function compare(b, out) {
    out.replaceChildren(h('p', { class: 'hint' }, 'Comparing…'));
    const r = await api('GET', P(`/branches/${enc(b.id)}/diff`));
    if (!r.ok) { out.replaceChildren(h('p', { class: 'error-text' }, r.data?.message || 'Could not compare.')); return; }
    if (!r.data.length) { out.replaceChildren(h('p', { class: 'hint' }, 'Nothing to merge: the branch matches this project.')); return; }
    let allowDrop = false;
    out.replaceChildren(
      h('ul', { class: 'branch-changes' }, r.data.map((c) => h('li', { class: c.destructive ? 'destructive' : '' },
        h('code', null, c.kind), ' ', h('strong', { class: 'mono' }, c.target), ' · ', h('span', { class: 'hint' }, c.summary)))),
      r.data.some((c) => c.destructive) ? toggle('Also drop what the branch removed', false, (v) => { allowDrop = v; }, 'Off by default: drops lose data here.') : null,
      btn('Merge into this project', { kind: 'primary', small: true, onclick: async () => {
        const m = await api('POST', P(`/branches/${enc(b.id)}/merge`), { allowDrop });
        if (!m.ok) { toast(m.data?.message || 'Could not merge.'); return; }
        const failed = m.data.steps.find((s) => !s.ok);
        toast(m.data.merged ? `Merged ${m.data.steps.length} changes.` : `Stopped at ${failed.kind} ${failed.target}: ${failed.error}`);
        load();
      } }));
  }

  const create = btn('Make branch', { kind: 'primary', small: true, onclick: async () => {
    if (!name.value.trim()) { name.focus(); return; }
    create.disabled = true;
    const r = await api('POST', P('/branches'), { name: name.value.trim(), withData });
    create.disabled = false;
    if (!r.ok) { toast(r.data?.message || 'Could not make the branch.'); return; }
    name.value = '';
    // The branch is a project of its own: keep its key for this session, and offer to open it.
    if (!state.session) rememberProject(r.data.ownerKey.secret, { project: r.data.project });
    result.replaceChildren(h('div', { class: 'secret' },
      h('strong', null, `Branch ${r.data.branch.name} is ready`),
      h('div', { class: 'hint' }, `Copied ${r.data.copied.tables} tables, ${r.data.copied.functions} functions, ${r.data.copied.buckets} buckets${r.data.copied.rows != null ? ` and ${r.data.copied.rows} rows` : ''}. Its owner key, shown once:`),
      h('code', null, r.data.ownerKey.secret),
      btn('Open the branch', { small: true, onclick: () => openProject(r.data.ownerKey.secret) })));
    load();
  } });

  load();
  return h('article', { class: 'card pad' },
    h('p', { class: 'hint' }, 'A branch is a project of its own, made from this one, to try changes in: tables, functions, rules and policies. Compare it, then merge it back; rows stay where they are.'),
    h('div', { class: 'row-gap' }, name, h('label', { class: 'check' }, h('input', { type: 'checkbox', onchange: (e) => { withData = e.target.checked; } }), 'Copy the rows (up to 10,000)'), create),
    result, list);
}

/** Rows and file bytes held, against the limits the organisation's plan sets (none for a project made with the admin key). */
function usageCard() {
  const el = h('article', { class: 'card pad usage-card' }, h('p', { class: 'hint' }, 'Loading…'));
  api('GET', P('/usage')).then((r) => {
    if (!r.ok) { el.replaceChildren(h('p', { class: 'hint' }, r.data?.message || 'Usage is not available.')); return; }
    const u = r.data;
    const meter = (label, used, most, fmt) => {
      const share = most ? Math.min(1, used / most) : 0;
      return h('div', { class: 'usage-row' },
        h('div', { class: 'usage-label' }, h('span', null, label), h('span', { class: 'hint' }, most ? `${fmt(used)} of ${fmt(most)}` : `${fmt(used)} · no limit`)),
        most ? h('div', { class: `progress${share >= 0.9 ? ' near' : ''}`, role: 'meter', 'aria-label': label, 'aria-valuemin': '0', 'aria-valuemax': String(most), 'aria-valuenow': String(used) },
          h('div', { class: 'progress-fill', style: `width: ${(share * 100).toFixed(1)}%` })) : null);
    };
    const count = (n) => n.toLocaleString('en-NZ');
    el.replaceChildren(
      meter('Rows', u.rows, u.maxRows, count),
      meter('Files', u.storageBytes, u.maxStorageBytes, (n) => (n >= 1048576 ? `${(n / 1048576).toFixed(1)} MB` : n >= 1024 ? `${Math.round(n / 1024)} KB` : `${n} B`)),
      h('p', { class: 'hint' }, u.allowedRegions ? `Your organisation keeps its data in ${u.allowedRegions.join(', ')}.` : 'Your organisation may keep projects in any region.',
        u.maxProjects ? ` It may have up to ${u.maxProjects} projects.` : ''));
  });
  return el;
}

/** Backups, each checked by reading it back; and a copy of the project as it was at a moment. */
function backupsCard() {
  const list = h('div', { class: 'backup-list' }, h('p', { class: 'hint' }, 'Loading…'));
  const result = h('div');
  const fmtSize = (n) => (n > 1048576 ? `${(n / 1048576).toFixed(1)} MB` : `${Math.max(1, Math.round(n / 1024))} KB`);

  async function load() {
    const r = await api('GET', P('/backups'));
    if (!r.ok) { list.replaceChildren(h('p', { class: 'hint' }, r.data?.message || 'Backups are not available here.')); return; }
    list.replaceChildren(...(r.data.length ? [h('table', { class: 'backup-table' },
      h('thead', null, h('tr', null, h('th', null, 'Taken'), h('th', null, 'Up to entry'), h('th', null, 'Size'), h('th', null, 'Checked'), h('th', null, ''))),
      h('tbody', null, r.data.map((b) => {
        const cell = h('td', { class: 'row-actions' }, btn('Check again', { small: true, onclick: async () => {
          const x = await api('POST', P('/backups/verify'), { key: b.key });
          toast(x.ok && x.data.valid ? 'It reads back whole: the chain and every row check out.' : x.data?.problem || x.data?.message || 'It did not check out.');
          load();
        } }));
        return h('tr', null,
          h('td', { class: 'nowrap', title: b.key }, fmtTime(b.createdAt), h('div', { class: 'hint' }, b.createdBy)),
          h('td', { class: 'mono' }, `#${b.seq}`),
          h('td', null, fmtSize(b.bytes)),
          h('td', null, b.valid === true ? pill('checks out', 'applied') : b.valid === false ? pill('problem', 'rejected') : pill('not yet', 'neutral'),
            b.problem ? h('div', { class: 'hint error-text' }, b.problem) : null),
          cell);
      })))] : [h('p', { class: 'hint' }, 'No backups yet. They are taken every day on their own, or now.')]));
  }

  const backupNow = btn('Back up now', { kind: 'primary', small: true, onclick: async () => {
    backupNow.disabled = true;
    const r = await api('POST', P('/backups'));
    backupNow.disabled = false;
    toast(r.ok ? (r.data.valid ? 'Backed up, read back and checked.' : `Backed up, but the check found: ${r.data.problem}`) : r.data?.message || 'Could not back up.');
    load();
  } });

  const at = h('input', { type: 'datetime-local', id: 'pitr-at', 'aria-label': 'Restore as of' });
  const restore = btn('Restore a copy as of then', { small: true, onclick: async () => {
    if (!at.value) { at.focus(); return; }
    restore.disabled = true;
    const r = await api('POST', P('/restore-copy'), { at: new Date(at.value).toISOString(), name: `as of ${at.value.replace('T', ' ')}` });
    restore.disabled = false;
    if (!r.ok) { toast(r.data?.message || 'Could not restore a copy.'); return; }
    if (!state.session) rememberProject(r.data.ownerKey.secret, { project: r.data.project });
    result.replaceChildren(h('div', { class: 'secret' },
      h('strong', null, `A copy as of entry #${r.data.copied.asOfSeq} is ready`),
      h('div', { class: 'hint' }, `${r.data.copied.rows} rows${r.data.copied.rowsSkipped ? ` (${r.data.copied.rowsSkipped} left out: tables or fields gone since, or data erased)` : ''}. It is a branch of this project. Its owner key, shown once:`),
      h('code', null, r.data.ownerKey.secret),
      btn('Open the copy', { small: true, onclick: () => openProject(r.data.ownerKey.secret) })));
  } });

  load();
  return h('article', { class: 'card pad' },
    h('p', { class: 'hint' }, 'Each backup holds the whole project (rows, audit log, settings, files) and is read back and checked when it is taken. To undo a mistake, restore a copy as it was at a moment, then take what you need from it. A deleted project is brought back by the platform admin.'),
    h('div', { class: 'row-gap' }, backupNow), list,
    h('div', { class: 'row-gap', style: 'margin-top:14px' }, at, restore), result);
}
