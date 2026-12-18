import { P, api, btn, h, icon, loading, pageHead, state } from './core.js';
import { newOrgProjectDrawer } from './octa.js';
import { go, newProjectDrawer, page } from './projects.js';

// ---------------------------------------------------------------- Get started

export async function viewStart(main, current) {
  const el = page(main);
  el.append(pageHead('Get started', 'Set up this project in a few steps. Each one ticks itself off once it is done.'));
  const body = h('div', null, loading());
  el.append(body);

  const res = await api('GET', P('/overview'));
  if (!current()) return;
  const o = res.data;

  const steps = [
    {
      done: o.collections > 0, title: 'Create your data model',
      text: 'Make a table, import one from SQL, CSV or another database, or install a ready-made domain pack.',
      actions: [['New table', () => go('tables')], ['Import data', () => go('import')]],
    },
    {
      done: o.records > 0, title: 'Add some rows',
      text: 'Insert rows in Database, or send them to the REST API.',
      actions: [['Open Database', () => go('tables')], ['API docs', () => go('docs')]],
    },
    {
      done: o.agentKeys > 0, title: 'Give an agent a key',
      text: 'Agent keys only do what their grants allow, and their changes can wait for your approval.',
      actions: [['Create a key', () => go('keys')]],
    },
    {
      done: o.agentActions > 0, title: 'Connect the agent',
      text: 'Point Claude (MCP) or any A2A agent at this project with that key. This ticks once the agent does something.',
      actions: [['Show connection details', () => go('agents')]],
    },
    {
      done: o.decidedProposals > 0, title: 'Approve or reject an agent\'s change',
      text: 'When the agent proposes a change, decide it under Approvals. Nothing it proposes applies until you do.',
      actions: [['Open Approvals', () => go('approvals')]],
    },
    {
      done: o.files > 0, title: 'Store a file',
      text: 'Create a bucket and upload a photo or document. It stays in this region.',
      actions: [['Open Storage', () => go('storage')]],
    },
    {
      done: o.webhooks > 0, title: 'Send changes to another system',
      text: 'Add a webhook, or watch changes live in the Realtime inspector.',
      actions: [['Add a webhook', () => go('webhooks')], ['Try Realtime', () => go('realtime')]],
    },
  ];
  const doneCount = steps.filter((x) => x.done).length;

  body.replaceChildren(
    h('div', { class: 'progress-row' },
      h('div', { class: 'progress', role: 'progressbar', 'aria-valuemin': '0', 'aria-valuemax': String(steps.length), 'aria-valuenow': String(doneCount), 'aria-label': 'Setup progress' },
        h('div', { class: 'progress-fill', style: `width:${Math.round((doneCount / steps.length) * 100)}%` })),
      h('span', { class: 'hint nowrap' }, `${doneCount} of ${steps.length} done`)),
    h('ol', { class: 'steps' }, steps.map((x, i) => h('li', { class: `step card${x.done ? ' done' : ''}` },
      h('div', { class: 'step-mark', 'aria-hidden': 'true' }, x.done ? icon('check', 16) : String(i + 1)),
      h('div', { class: 'step-body' },
        h('h3', null, x.title, x.done ? h('span', { class: 'visually-hidden' }, ' (done)') : null),
        h('p', { class: 'hint' }, x.text),
        h('div', { class: 'row-gap' }, x.actions.map(([label, fn], j) => btn(label, { small: true, kind: j === 0 && !x.done ? 'primary' : '', onclick: fn }))))))),
    h('div', { class: 'card pad', style: 'margin-top:16px' },
      h('h3', null, 'More than one database?'),
      h('p', { class: 'hint' }, 'Each project is its own database with its own keys and audit log. Inside a project, schemas group related tables (sales.orders, hr.staff).'),
      h('div', { class: 'row-gap' },
        btn('New project', { icon: 'plus', onclick: () => (state.session ? newOrgProjectDrawer() : newProjectDrawer()) }),
        btn('New schema', { icon: 'tree-structure', onclick: () => go('tables') }))));
}
