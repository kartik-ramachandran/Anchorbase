import { P, api, btn, field, fmtBytes, h, icon, loading, pageHead, pill, plural, seg, state, toast } from './core.js';
import { go, page, show } from './projects.js';

// ---------------------------------------------------------------- Import

export async function viewImport(main, current) {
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

export function drawPreview(area, src, preview) {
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
