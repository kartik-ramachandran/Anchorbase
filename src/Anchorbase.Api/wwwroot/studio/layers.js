import { P, api, authHeaders, btn, codeBlock, confirmInline, drawer, empty, enc, field, fmtTime, h, icon, loading, pageHead, pill, put, seg, state, toast } from './core.js';
import { page, show } from './projects.js';
import { access } from './shell.js';

// ---------------------------------------------------------------- Data layers: bronze, silver, gold, the lake

export async function viewLayers(main, current) {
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

export async function layerSearch(body, current) {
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

export function resultTable(columns, rows) {
  if (!rows.length) return h('div', { class: 'hint' }, 'No rows.');
  return h('div', { class: 'table-scroll' }, h('table', null,
    h('thead', null, h('tr', null, columns.map((c) => h('th', null, c)))),
    h('tbody', null, rows.map((r) => h('tr', null, r.map((v) => h('td', { class: 'mono cell' }, v == null ? '' : typeof v === 'object' ? JSON.stringify(v) : String(v))))))));
}

export async function layerGold(body, current) {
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
      h('div', { class: 'proposal-head' }, icon('stack', 16), h('strong', null, pick), h('span', { class: 'hint' }, ` from ${view.definition.source}${(view.definition.joins || []).map((j) => ` joined to ${j.table} by ${j.field}`).join('')}`),
        h('div', { class: 'spacer' }), tools),
      view.description ? h('p', { class: 'hint' }, view.description) : null,
      h('div', { class: 'hint' }, `Built to audit entry #${read.data?.builtToSeq} · hash `, h('code', null, (read.data?.builtToHash || '').slice(0, 16) + '\u2026'),
        ` · ${read.data?.total ?? rows.length} groups`),
      status),
    // Averages come back with every digit; two decimals read better (the API keeps them all).
    resultTable(cols, rows.map((r) => cols.map((c) => (typeof r[c] === 'number' && !Number.isInteger(r[c]) ? Math.round(r[c] * 100) / 100 : r[c])))));
}

export function goldDrawer() {
  drawer('New gold table', 'An aggregate over a table (and the tables it refers to), kept up to date from the audit log as rows change.', async ({ body, foot, close }) => {
    const cols = (await api('GET', P('/collections'))).data || [];
    const name = h('input', { id: 'g-name', type: 'text', placeholder: 'e.g. revenue_by_country' });
    const source = h('select', { id: 'g-source' }, cols.map((c) => h('option', { value: c.name }, c.name)));
    const groupBy = h('input', { id: 'g-group', type: 'text', placeholder: 'country, segment' });
    const joins = h('input', { id: 'g-joins', type: 'text', placeholder: 'customer: customers' });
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
          definition: {
            source: source.value, groupBy: groupBy.value.split(',').map((x) => x.trim()).filter(Boolean), measures: parsed,
            // "customer: customers" joins each row's customer to the customers table: then group by customer.region.
            joins: joins.value.split(',').map((x) => x.split(':').map((y) => y.trim())).filter(([f, t]) => f && t).map(([f, t]) => ({ field: f, table: t })),
          },
        });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not create it.'; return; }
        close();
        state.layers.gold = r.data.name;
        show();
      },
    });
    body.append(field('Name', name, null, 'g-name'), field('From table', source, null, 'g-source'),
      field('Join', joins, 'Optional. A reference field and the table it points to, such as customer: customers. Then use customer.region below. Joined tables are worked out again when either table changes.', 'g-joins'),
      field('Group by', groupBy, 'Fields, separated by commas. Leave empty for one total.', 'g-group'),
      field('Measures', measures, 'One per line: name: op field. Ops: count, sum, avg, min, max.', 'g-measures'), error);
    foot.append(btn('Cancel', { onclick: close }), submit);
  });
}

export async function layerSilver(body, current) {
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

export async function layerLake(body, current) {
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

export async function layerBronze(body, current) {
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
