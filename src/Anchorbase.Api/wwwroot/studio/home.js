import { P, VIEWS, api, btn, copyField, fmtBytes, h, icon, loading, plural, silk, state } from './core.js';
import { go, page } from './projects.js';

// ---------------------------------------------------------------- Home

export async function viewHome(main, current) {
  const el = page(main);
  const ask = h('div');
  const pal = h('div', { class: 'home-octa' });
  el.append(h('div', { class: 'home-hero' }, silk(),
    h('div', null, h('h1', null, state.me.project.name), h('p', null, 'Everything in this project at a glance.')),
    h('div', { class: 'home-side' }, pal, ask)));
  const octa = window.anchorbaseMascot ? window.anchorbaseMascot(pal, { size: window.innerWidth < 640 ? 84 : 116, sayAt: 'left' }) : null;
  const body = h('div', null, loading());
  el.append(body);

  const [ov, residency] = await Promise.all([api('GET', P('/overview')), api('GET', '/v1/residency')]);
  if (!current()) return;
  const o = ov.data;
  const waiting = o.pendingProposals + o.pendingHandoffs;

  if (waiting > 0) {
    ask.className = 'home-ask';
    ask.replaceChildren(h('span', { title: 'Agents have asked for changes or handoffs that take effect only when you approve them.' }, `${plural(waiting, 'item')} waiting for approval`),
      btn('Review', { kind: 'primary', onclick: () => go('approvals') }));
  }

  // Octa says hello once a visit, and points at anything waiting.
  if (octa) {
    const seenKey = `anchorbase.greeted.${state.me.project.id}`;
    const hour = new Date().getHours();
    const name = (state.session?.user?.name || state.me.name || '').trim().split(/\s+/)[0];
    const hello = `${hour < 12 ? 'Morning' : hour < 18 ? 'Afternoon' : 'Evening'}${name ? `, ${name}` : ''}.`;
    const review = ask.querySelector('.btn');
    if (!sessionStorage.getItem(seenKey)) {
      sessionStorage.setItem(seenKey, '1');
      setTimeout(() => {
        if (waiting > 0) octa.lookAt(review, 3800).say(`${hello} ${waiting === 1 ? 'One thing needs' : `${waiting} things need`} you.`, 4200);
        else octa.mood('happy', 2200).say(`${hello} All quiet here.`, 3200);
      }, 700);
    } else if (waiting > 0) setTimeout(() => octa.lookAt(review, 2600), 600);
  }

  const tile = (label, value, sub, view, kind = '') => h('button', { type: 'button', class: `tile lacquer ${kind}`.trim(), onclick: () => go(view) },
    h('div', { class: 'tile-top' }, h('div', { class: 'tile-label' }, label), icon(VIEWS.find((v) => v.id === view).icon, 20)),
    h('div', { class: 'tile-value' }, value),
    sub ? h('div', { class: 'tile-sub' }, sub) : null);

  body.replaceChildren(
    h('div', { class: 'tiles' },
      tile('Waiting for approval', waiting.toLocaleString('en-NZ'), `${plural(o.pendingProposals, 'change')} · ${plural(o.pendingHandoffs, 'handoff')}`, 'approvals', waiting > 0 ? 'hot' : ''),
      tile('Tables', o.collections.toLocaleString('en-NZ'), plural(o.records, 'row'), 'tables'),
      tile('Audit log', o.auditEntries.toLocaleString('en-NZ'), 'hash-chained entries', 'audit', 'span'),
      tile('Storage', fmtBytes(o.fileBytes), `${plural(o.files, 'file')} in ${plural(o.buckets, 'bucket')}`, 'storage'),
      tile('Agent keys', o.agentKeys.toLocaleString('en-NZ'), plural(o.agents, 'connected agent'), 'agents'),
      tile('A2A tasks received', o.a2aTasks.toLocaleString('en-NZ'), 'from other agents', 'agents'),
      tile('Webhooks', o.webhooks.toLocaleString('en-NZ'), 'sending changes out', 'webhooks')),
    h('div', { class: 'two-col' },
      h('div', { class: 'card pad' },
        h('h3', null, 'Connect'),
        h('p', { class: 'hint' }, 'Send a project key as "Authorization: Bearer <key>". Agents use MCP or A2A; apps use REST and realtime.'),
        copyField('REST API', o.endpoints.rest),
        copyField('MCP (for Claude and other MCP clients)', o.endpoints.mcp),
        copyField('A2A agent card', o.endpoints.agentCard),
        copyField('Realtime (server-sent events)', o.endpoints.realtime),
        h('div', { class: 'row-gap' }, btn('API docs', { small: true, icon: 'book-open', onclick: () => go('docs') }), btn('Create a key', { small: true, icon: 'key', onclick: () => go('keys') }))),
      h('div', { class: 'card pad' },
        h('h3', null, 'Where the data lives'),
        h('div', { class: 'residency' }, h('span', { class: 'pill region big' }, residency.data.region), h('span', { class: 'hint' }, `on ${residency.data.database}`)),
        h('p', null, residency.data.statement),
        h('p', { class: 'hint' }, 'Every change by a person or an agent is written to a hash-chained audit log. Agents can propose changes but never approve them.'))));
}
