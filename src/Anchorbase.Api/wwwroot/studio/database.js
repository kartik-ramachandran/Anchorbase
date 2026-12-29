import { P, ago, api, btn, confirmInline, drawer, empty, enc, field, fmtTime, fmtValue, h, humanise, icon, iconBtn, picker, pill, plural, seg, shortId, state, toDate, toast } from './core.js';
import { go, show, split } from './projects.js';
import { describeAction, newTableDrawer } from './settings.js';
import { access, canDelete, canWrite, needsApproval } from './shell.js';

// ---------------------------------------------------------------- Database (schemas and their tables)

export const TYPES = ['string', 'number', 'integer', 'boolean', 'date', 'datetime', 'json', 'vector'];

export async function viewTables(main, current) {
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

export function openRow(collection, id) {
  state.tables.selected = id;
  document.querySelectorAll('.grid tbody tr').forEach((tr) => tr.setAttribute('aria-selected', 'false'));
  rowDrawer(collection, id);
}

/** An input for one field, by type. Returns { el, read() } where read() gives the value, undefined for "no value", or throws. */
export function fieldInput(f, value) {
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

export async function rowDrawer(collection, id) {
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

      const delImpact = h('div', { class: 'warning delete-impact', role: 'status', hidden: true });
      const delWrap = h('div', { class: 'foot-left' });
      if (canDelete(collection.name)) delWrap.append(btn(gated ? 'Propose delete' : 'Delete row', {
        kind: 'danger', icon: 'trash',
        onclick: async () => {
          // What else it would take, and which pending changes would be stranded, before anyone confirms.
          const look = await api('DELETE', `${base}/${enc(id)}?baseVersion=${record.version}&dryRun=true`);
          const tables = Object.entries(look.data?.cascade || {}).map(([t, n]) => `${plural(n, 'row')} in ${t}`);
          const waiting = look.data?.pendingProposals || 0;
          const notes = [
            tables.length ? `Also deletes or changes ${tables.join(', ')}.` : null,
            waiting ? `${plural(waiting, 'pending change')} depend${waiting === 1 ? 's' : ''} on this row and will no longer apply.` : null,
          ].filter(Boolean);
          delImpact.textContent = notes.join(' ');
          delImpact.hidden = !notes.length;
          confirmInline(delWrap, 'Delete for good', async () => {
          const res = await api('DELETE', `${base}/${enc(id)}?baseVersion=${record.version}`);
          toast(res.status === 202 ? 'Delete sent for approval.' : res.ok ? 'Row deleted. Its history stays in the audit log.' : res.data?.message || 'Could not delete.');
          if (res.ok) { state.tables.selected = null; close(); show(); }
          });
        },
      }));

      // Erasure on request: the row and the data in its history go for good; the chain still checks.
      if (access().manage) {
        delWrap.append(btn('Erase…', {
          kind: 'danger', title: 'Erase this record and the data in its history, for a person\'s request',
          onclick: () => {
            const original = [...delWrap.childNodes];
            const reason = h('input', { type: 'text', placeholder: 'Request reference (kept in the log)', 'aria-label': 'Why it is erased' });
            const yes = btn('Erase for good', { kind: 'danger', small: true, onclick: async () => {
              if (!reason.value.trim()) { reason.focus(); return; }
              yes.disabled = true;
              const res = await api('POST', P('/erase'), { collection: collection.name, ids: [id], reason: reason.value.trim() });
              const r = res.data?.erased?.[0];
              toast(res.ok ? `Erased: the row and the data in ${r?.entries ?? 0} log entries. Not reached: ${(r?.notReached || []).join('; ')}.` : res.data?.message || 'Could not erase.');
              if (res.ok) { state.tables.selected = null; close(); show(); }
            } });
            delWrap.replaceChildren(reason, yes, btn('Cancel', { small: true, onclick: () => delWrap.replaceChildren(...original) }));
            reason.focus();
          },
        }));
      }

      body.append(tabs, form, historyList);
      foot.append(delImpact, delWrap, btn('Close', { onclick: close }), saveBtn);
    });
}

export async function showSnapshot(target, url, seq) {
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
export async function schemaPage(content, current, schema, tables, collections, tableOf) {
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
export function dropTableDrawer(collection) {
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
export async function restoreDropped(t, name) {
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

export function restoreAsDrawer(t) {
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
export function droppedDrawer() {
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
export async function recoverDropped(t, name) {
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

export function recoverAsDrawer(t) {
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
export function indexesDrawer(collection) {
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
          h('div', null, h('div', { class: 'mono' }, ix.fields.join(', '), ix.unique ? [' ', pill('unique', 'neutral')] : null), h('div', { class: 'hint mono' }, `${ix.name} · ${fmtTime(ix.createdAt)}`)),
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

    const unique = h('input', { type: 'checkbox', 'aria-label': 'Unique index' });
    const create = btn('Create index', {
      kind: 'primary',
      onclick: async () => {
        error.textContent = '';
        create.disabled = true;
        create.replaceChildren('Building… (large tables take a while)');
        const r = await api('POST', P(`/collections/${enc(collection.name)}/indexes`), { fields: picked, unique: unique.checked || undefined });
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
    body.append(list, h('div', { class: 'section-title' }, 'New index'), order, chips,
      h('label', { class: 'check', style: 'margin-top:10px' }, unique, 'Unique: no two rows may share these values (checked on every write)'), error);
    foot.append(btn('Close', { onclick: () => { close(); show(); } }), create);
  });
}

export function newSchemaDrawer(schemas) {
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
export function editTableDrawer(collection) {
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
      const rules = fieldRules(f, () => t.value);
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
          const r0 = rules.read();
          if (!!r0.unique !== !!f.unique) change.unique = !!r0.unique;
          if (JSON.stringify(r0.default) !== JSON.stringify(f.default ?? undefined)) { if (r0.default === undefined) change.clearDefault = true; else change.default = r0.default; }
          const checks = ['min', 'max', 'minLength', 'maxLength', 'pattern'];
          if (checks.some((k) => (r0[k] ?? null) !== (f[k] ?? null))) {
            if (checks.every((k) => r0[k] === undefined)) change.clearChecks = true;
            else for (const k of checks) if (r0[k] !== undefined) change[k] = r0[k];
          }
          if ((r0.onDelete || '') !== (f.onDelete || '')) change.onDelete = r0.onDelete || '';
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
        rules.el,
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

/**
 * A field's rules, as a database has them: unique, a default, a range or length and pattern, and for a reference what
 * deleting the row it points at does. read() gives the properties as the API takes them, for the type chosen now.
 */
export function fieldRules(f = {}, typeOf = () => f.type, isReference = () => !!f.references) {
  const unique = h('input', { type: 'checkbox', checked: f.unique ? 'checked' : null, 'aria-label': 'Unique' });
  const def = h('input', { type: 'text', value: f.default == null ? '' : typeof f.default === 'string' ? f.default : JSON.stringify(f.default), placeholder: 'Default (now, uuid, or a value)', 'aria-label': 'Default value' });
  const min = h('input', { type: 'number', value: f.min ?? '', placeholder: 'Min', 'aria-label': 'Minimum' });
  const max = h('input', { type: 'number', value: f.max ?? '', placeholder: 'Max', 'aria-label': 'Maximum' });
  const minLen = h('input', { type: 'number', min: 0, value: f.minLength ?? '', placeholder: 'Min length', 'aria-label': 'Minimum length' });
  const maxLen = h('input', { type: 'number', min: 1, value: f.maxLength ?? '', placeholder: 'Max length', 'aria-label': 'Maximum length' });
  const pattern = h('input', { type: 'text', value: f.pattern ?? '', placeholder: 'Pattern, e.g. ^[A-Z]{3}$', 'aria-label': 'Pattern', class: 'mono' });
  const onDelete = h('select', { 'aria-label': 'When the linked row is deleted' },
    [['', 'Deleting the linked row: allowed (no rule)'], ['restrict', 'Deleting the linked row: refused while this points at it'],
      ['cascade', 'Deleting the linked row: deletes this row too'], ['set_null', 'Deleting the linked row: clears this field']]
      .map(([v, label]) => h('option', { value: v, selected: (f.onDelete || '') === v ? 'selected' : null }, label)));
  const numeric = h('div', { class: 'rule-pair' }, min, max);
  const text = h('div', { class: 'rule-pair' }, minLen, maxLen, pattern);
  const refresh = () => {
    const t = typeOf();
    numeric.hidden = !(t === 'number' || t === 'integer');
    text.hidden = t !== 'string';
    onDelete.hidden = !isReference();
  };
  refresh();
  const el = h('details', { class: 'field-rules', ontoggle: refresh },
    h('summary', null, 'Rules', [f.unique && 'unique', f.default != null && 'default', (f.min != null || f.max != null) && 'range', (f.minLength != null || f.maxLength != null || f.pattern) && 'format', f.onDelete && `on delete: ${f.onDelete.replace('_', ' ')}`].filter(Boolean).map((x) => h('span', { class: 'rule-tag' }, x))),
    h('label', { class: 'check' }, unique, 'Unique: no two rows share a value'), def, numeric, text, onDelete);
  const num = (input) => (input.value.trim() === '' ? undefined : Number(input.value));
  function read() {
    const t = typeOf();
    let d = def.value.trim();
    let dv;
    if (d === '') dv = undefined;
    else if (d === 'now' || d === 'uuid') dv = d;
    else if (t === 'number' || t === 'integer') dv = Number(d);
    else if (t === 'boolean') dv = d === 'true';
    else if (t === 'json') { try { dv = JSON.parse(d); } catch { dv = d; } }
    else dv = d;
    return {
      unique: unique.checked || undefined,
      default: dv,
      min: t === 'number' || t === 'integer' ? num(min) : undefined,
      max: t === 'number' || t === 'integer' ? num(max) : undefined,
      minLength: t === 'string' ? num(minLen) : undefined,
      maxLength: t === 'string' ? num(maxLen) : undefined,
      pattern: t === 'string' && pattern.value.trim() ? pattern.value.trim() : undefined,
      onDelete: isReference() && onDelete.value ? onDelete.value : undefined,
    };
  }
  return { el, read, refresh };
}
