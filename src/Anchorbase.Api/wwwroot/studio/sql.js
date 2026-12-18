import { P, ago, api, btn, empty, h, icon, state } from './core.js';
import { resultTable } from './layers.js';
import { go, refreshCount, split } from './projects.js';
import { access } from './shell.js';

// ---------------------------------------------------------------- SQL editor

export const SQL_WORDS = new Set(('select from where and or not in is null as on join left right inner outer full cross group by order having limit offset ' +
  'insert into values update set delete truncate create alter drop table column add rename to type comment if exists primary key references ' +
  'distinct union all except intersect case when then else end with returning using asc desc nulls first last between like ilike true false ' +
  'count sum avg min max coalesce now interval date timestamp text integer bigint numeric boolean jsonb varchar over partition filter lateral exists any').split(' '));

/** SQL as coloured spans, for the layer under the editor. Text nodes only: nothing typed is ever read as HTML. */
export function sqlSpans(text) {
  const out = [];
  const re = /(--[^\n]*|\/\*[\s\S]*?(?:\*\/|$))|('(?:[^']|'')*'?)|("(?:[^"]|"")*"?)|(\b\d+(?:\.\d+)?\b)|([A-Za-z_][A-Za-z0-9_$]*)|([\s\S])/g;
  let m;
  let plain = '';
  const flush = () => { if (plain) { out.push(document.createTextNode(plain)); plain = ''; } };
  while ((m = re.exec(text))) {
    const [all, comment, str, ident, num, word] = m;
    const cls = comment ? 'sq-c' : str ? 'sq-s' : ident ? 'sq-i' : num ? 'sq-n' : word && SQL_WORDS.has(word.toLowerCase()) ? 'sq-k' : null;
    if (!cls) { plain += all; continue; }
    flush();
    out.push(h('span', { class: cls }, all));
  }
  flush();
  out.push(document.createTextNode('\n'));
  return out;
}

/** Statements that change something: these get a review before they run. */
export function sqlWrites(text) {
  const stripped = text.replace(/--[^\n]*/g, '').replace(/\/\*[\s\S]*?\*\//g, '').replace(/'(?:[^']|'')*'/g, "''");
  return stripped.split(';').some((part) => /^\s*(insert|update|delete|truncate|create|alter|drop|comment)\b/i.test(part));
}

export async function viewSql(main, current) {
  const store = `anchorbase.sql.${state.me.project.id}`;
  const saved = (() => { try { return JSON.parse(localStorage.getItem(store)) || {}; } catch { return {}; } })();
  const history = saved.history || [];
  const silverRes = await api('GET', P('/silver'));
  if (!current()) return;
  const silver = silverRes.ok ? silverRes.data : null;

  const { list, content } = split(main, 'SQL editor');
  list.classList.add('sql-side');

  // The tables, with their columns: click a name to put it in the editor.
  const tables = silver?.tables || [];
  list.append(h('div', { class: 'sql-side-title' }, 'Tables'));
  for (const t of tables) {
    const cols = h('div', { class: 'sql-cols', hidden: true },
      t.columns.map((c) => h('button', { type: 'button', class: 'sql-col', onclick: () => insert(c.name) },
        h('span', { class: 'mono' }, c.name), h('em', null, c.type))));
    const caret = h('button', { type: 'button', class: 'db-caret', 'aria-expanded': 'false', 'aria-label': `Columns of ${t.table}`,
      onclick: () => { cols.hidden = !cols.hidden; caret.setAttribute('aria-expanded', String(!cols.hidden)); } }, icon('caret-right', 13));
    list.append(h('div', { class: 'sql-table' },
      h('div', { class: 'db-folder-row' }, caret,
        h('button', { type: 'button', class: 'sub-item', title: `Insert ${t.sqlName}`, onclick: () => insert(t.sqlName) },
          icon('table', 15), h('span', { class: 'sub-label mono' }, t.sqlName))),
      cols));
  }
  if (!tables.length) list.append(h('div', { class: 'hint db-empty' }, 'No tables yet.'));
  if (history.length) {
    list.append(h('div', { class: 'sql-side-title' }, 'History'));
    for (const item of history.slice(0, 12)) {
      list.append(h('button', { type: 'button', class: 'sub-item sql-hist', title: item.sql, onclick: () => { setText(item.sql); input.focus(); } },
        h('span', { class: 'sub-label mono' }, item.sql.replace(/\s+/g, ' ').slice(0, 60)), h('span', { class: 'sub-meta' }, ago(item.at))));
    }
  }

  const page = h('div', { class: 'page sql-page' });
  content.append(page);
  page.append(h('header', { class: 'page-head' },
    h('div', null, h('h1', null, 'SQL editor'),
      h('p', { class: 'hint' }, 'Query with all of PostgreSQL. Changes go through Anchorbase: each row is checked and audited, agents’ changes wait for approval, and you review what will change before it runs.'))));

  if (!silver?.enabled) {
    page.append(empty('SQL needs silver', silverRes.ok
      ? 'Silver keeps a typed PostgreSQL copy of every table. Turn it on under Data layers, then come back.'
      : silverRes.data?.message || 'This server cannot run SQL.',
      access().manage && silverRes.ok ? btn('Open Data layers', { kind: 'primary', onclick: () => go('layers') }) : null));
    return;
  }

  const first = tables[0]?.sqlName;
  const input = h('textarea', { class: 'sql-input', spellcheck: 'false', autocomplete: 'off', 'aria-label': 'SQL',
    autocapitalize: 'off' });
  input.value = saved.current ?? (first ? `select *\nfrom ${first}\norder by _updated_at desc\nlimit 50;` : 'select now();');
  const layer = h('pre', { class: 'sql-layer', 'aria-hidden': 'true' });
  const paint = () => { layer.replaceChildren(...sqlSpans(input.value)); layer.scrollTop = input.scrollTop; layer.scrollLeft = input.scrollLeft; };
  const remember = () => localStorage.setItem(store, JSON.stringify({ current: input.value, history }));
  function setText(text) { input.value = text; paint(); remember(); }
  function insert(text) {
    const [a, b] = [input.selectionStart, input.selectionEnd];
    input.setRangeText(text, a, b, 'end');
    paint(); remember(); input.focus();
  }
  input.addEventListener('input', () => { paint(); remember(); });
  input.addEventListener('scroll', () => { layer.scrollTop = input.scrollTop; layer.scrollLeft = input.scrollLeft; });
  input.addEventListener('keydown', (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); run(); }
    else if (e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); insert('  '); }
  });
  paint();

  const runBtn = btn('Run', { kind: 'primary', icon: 'play', onclick: () => run() });
  const out = h('div', { class: 'sql-out' });
  page.append(h('div', { class: 'sql-card lacquer' },
    h('div', { class: 'sql-editor' }, layer, input),
    h('div', { class: 'sql-bar' },
      h('span', { class: 'hint' }, h('kbd', null, 'Ctrl'), ' + ', h('kbd', null, 'Enter'), ' to run. Tables are named as in silver: ', h('code', null, 'sales__orders'), ' for sales.orders.'),
      h('span', { class: 'spacer' }),
      btn('Clear', { small: true, onclick: () => { setText(''); input.focus(); } }),
      runBtn)),
    out);

  async function call(preview) {
    runBtn.disabled = true;
    out.replaceChildren(h('div', { class: 'sql-running' }, h('i'), h('i'), h('i'), preview ? ' Working out what would change…' : ' Running…'));
    const r = await api('POST', P('/sql'), { query: input.value, preview });
    runBtn.disabled = false;
    if (!r.ok) { out.replaceChildren(h('div', { class: 'sql-result error' }, h('div', { class: 'sql-msg' }, icon('warning', 18), r.data?.message || 'It did not run.'))); return null; }
    return r.data.results;
  }

  async function run() {
    const sql = input.value.trim();
    if (!sql) return;
    history.splice(0, history.length, { sql, at: new Date().toISOString() }, ...history.filter((x) => x.sql !== sql).slice(0, 19));
    remember();
    if (!sqlWrites(sql)) { const results = await call(false); if (results) draw(results); return; }

    // Changes: show what would happen first.
    const plan = await call(true);
    if (!plan) return;
    const failed = plan.some((x) => x.kind === 'error');
    const apply = btn('Apply changes', { kind: 'primary', icon: 'check', disabled: failed, onclick: async () => {
      const results = await call(false);
      if (results) { draw(results); if (results.some((x) => x.kind === 'schema')) state.tables.collection = null; refreshCount(); }
    } });
    out.replaceChildren(
      h('div', { class: 'sql-review' },
        h('div', { class: 'sql-review-head' }, icon('seal-check', 20),
          h('div', null, h('strong', null, failed ? 'This would not run' : 'Review before it runs'),
            h('p', null, failed ? 'Fix the statement marked below, then run again.' : 'Nothing has changed yet. Each change is written through Anchorbase and recorded in the audit log; a dropped table can be restored.')),
          h('span', { class: 'spacer' }), btn('Cancel', { small: true, onclick: () => out.replaceChildren() }), apply)),
      ...plan.map(result));
    if (!failed) apply.focus();
  }

  function draw(results) { out.replaceChildren(...results.map(result)); }

  function result(x) {
    const headText = x.kind === 'read' ? `${x.count.toLocaleString('en-NZ')} ${x.count === 1 ? 'row' : 'rows'}${x.truncated ? ' (more not shown)' : ''}`
      : x.kind === 'error' ? 'Did not run' : x.message || '';
    const ico = x.kind === 'error' ? 'warning' : x.kind === 'read' ? 'table' : x.kind === 'schema' ? 'tree-structure' : x.kind === 'skip' ? 'arrow-right' : 'pencil-simple';
    const box = h('article', { class: `sql-result ${x.kind}` },
      h('div', { class: 'sql-msg' }, icon(ico, 17), h('span', null, headText), h('span', { class: 'spacer' }), x.ms != null ? h('span', { class: 'hint' }, `${x.ms} ms`) : null),
      h('pre', { class: 'sql-stmt mono' }, x.sql));
    if (x.error) box.append(h('div', { class: 'error-text' }, x.error));
    if (x.kind === 'read' && x.columns?.length) box.append(resultTable(x.columns.map((c) => c.name), x.rows));
    if (x.kind === 'write' && x.sample?.length) {
      const keys = [...new Set(x.sample.flatMap((o) => Object.keys(o)))];
      box.append(resultTable(keys, x.sample.map((o) => keys.map((k) => o[k] ?? null))),
        x.count > x.sample.length ? h('div', { class: 'hint' }, `and ${(x.count - x.sample.length).toLocaleString('en-NZ')} more`) : null);
    }
    if (x.pending > 0) box.append(btn('Open Approvals', { small: true, icon: 'seal-check', onclick: () => go('approvals') }));
    return box;
  }

  requestAnimationFrame(() => { input.focus(); input.setSelectionRange(input.value.length, input.value.length); });
}
