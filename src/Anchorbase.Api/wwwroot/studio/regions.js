import { P, api, btn, confirmInline, enc, h, icon, loading, pageHead, pill, put, state, toast } from './core.js';
import { resultTable } from './layers.js';
import { page } from './projects.js';

// ---------------------------------------------------------------- Regions

export async function viewRegions(main, current) {
  const el = page(main);
  const project = state.me.project;
  el.append(pageHead('Regions', 'Where this project\u2019s data lives, and the other regions it could live in. Each region keeps its own data; people, organisations and the directory of projects are shared.'));
  const body = h('div', { class: 'flow' }, loading());
  el.append(body);
  const [regions, residency] = await Promise.all([api('GET', '/v1/regions'), api('GET', '/v1/residency')]);
  if (!current()) return;
  const r = regions.data || { regions: [] };
  const others = r.regions.filter((x) => x.name !== project.region);
  const target = h('select', { id: 'move-to' }, others.map((x) => h('option', { value: x.name }, `${x.name}${x.cloud && x.cloud !== 'unspecified' ? ` (${x.cloud})` : ''}`)));
  const moveBox = h('div', { class: 'row-gap' });
  const move = btn('Move project', { kind: 'danger', onclick: () => confirmInline(moveBox, `Move to ${target.value}`, async () => {
    const res = await api('POST', P('/move'), { region: target.value });
    if (!res.ok) { toast(res.data?.message || 'Could not move it.'); return; }
    toast(`Moved to ${res.data.to}. Opening it there\u2026`);
    if (res.data.endpoint) location.href = `${res.data.endpoint}/app?project=${enc(project.id)}`;
  }) });
  moveBox.append(target, move);

  const report = h('div');
  const viewName = h('input', { id: 'org-gold', type: 'text', placeholder: 'e.g. customers_by_segment', value: state.layers.report || '' });
  const runReport = btn('Report across regions', { onclick: async () => {
    state.layers.report = viewName.value.trim();
    const res = await api('GET', `/v1/orgs/${enc(state.session.org.id)}/gold/${enc(viewName.value.trim())}`);
    if (!res.ok) { report.replaceChildren(h('div', { class: 'error-text' }, res.data?.message || 'Could not run it.')); return; }
    const rows = res.data.rows || [];
    const cols = rows.length ? Object.keys(rows[0]) : [];
    report.replaceChildren(
      h('div', { class: 'hint' }, `${res.data.projects.length} projects answered`, res.data.unreachable.length ? `; not reached: ${res.data.unreachable.join('; ')}` : '', '.'),
      resultTable(cols, rows.map((x) => cols.map((c) => x[c]))));
  } });

  put(body,
    h('article', { class: 'card pad' },
      h('div', { class: 'proposal-head' }, icon('map-pin', 16), h('strong', null, `This project lives in ${project.region}`)),
      h('div', { class: 'hint' }, `Cloud: ${residency.data?.cloud ?? 'unspecified'} \u00b7 database: ${residency.data?.database ?? ''} \u00b7 files: ${residency.data?.files ?? ''}`),
      h('p', { class: 'hint' }, residency.data?.statement || '')),
    h('table', null,
      h('thead', null, h('tr', null, h('th', null, 'Region'), h('th', null, 'Cloud'), h('th', null, 'Address'))),
      h('tbody', null, r.regions.map((x) => h('tr', null, h('td', null, x.name, x.name === r.here ? ' ' : null, x.name === r.here ? pill('here', 'applied') : null),
        h('td', null, x.cloud || ''), h('td', { class: 'mono' }, x.endpoint || ''))))),
    h('div', { class: 'section-title' }, 'Move this project'),
    others.length && r.crossRegion
      ? h('div', null, h('p', { class: 'hint' }, 'Everything moves: rows, audit log, keys, files and webhooks. The other region checks the whole hash chain before taking it; then nothing is left here but a pointer. Writes wait while it moves.'), moveBox)
      : h('p', { class: 'hint' }, 'No other region is set up for this deployment (Anchorbase:Regions and Anchorbase:InterRegionKey).'),
    state.session ? h('div', null,
      h('div', { class: 'section-title' }, 'Report across regions'),
      h('p', { class: 'hint' }, 'One gold table across every project in your organisation, in every region. Only gold tables an admin has shared take part, and only their larger groups: no rows leave a region.'),
      h('div', { class: 'row-gap' }, viewName, runReport), report) : null);
}
