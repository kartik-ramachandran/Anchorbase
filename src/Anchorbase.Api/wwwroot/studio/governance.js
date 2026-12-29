import { P, api, btn, empty, field, fmtTime, h, icon, loading, pageHead, picker, pill, plural, toast, toggle, iconBtn } from './core.js';
import { page, show } from './projects.js';

// ---------------------------------------------------------------- Rules and safety

const ACTIONS = [
  { value: 'auto', label: 'Apply at once', hint: 'no approval needed' },
  { value: 'require', label: 'Needs approval', hint: 'one person' },
  { value: 'two_people', label: 'Needs two people', hint: 'two different approvers' },
  { value: 'deny', label: 'Refuse', hint: 'never allowed' },
];
const OPS = [
  { value: 'eq', label: 'is' }, { value: 'neq', label: 'is not' }, { value: 'gt', label: '>' }, { value: 'gte', label: '≥' },
  { value: 'lt', label: '<' }, { value: 'lte', label: '≤' }, { value: 'in', label: 'is one of' }, { value: 'contains', label: 'contains' },
  { value: 'changed', label: 'is changed' }, { value: 'increases_by', label: 'rises by more than' }, { value: 'increases_by_pct', label: 'rises by more than %' },
];
const WHO = [
  { value: '', label: 'Anyone' }, { value: 'agents', label: 'Agents' }, { value: 'people', label: 'People' }, { value: 'app_users', label: 'App users' },
];
const OPERATIONS = [
  { value: '', label: 'Any change' }, { value: 'create', label: 'Insert' }, { value: 'update', label: 'Update' }, { value: 'delete', label: 'Delete' },
];

/**
 * The project's rules for changes: policies (first match wins), who may approve, reminders and expiry, where approvers
 * hear about changes, and the guards: an automatic pause on a burst of writes, the scheduled audit check and the switch
 * that stops every agent at once.
 */
export async function viewGovernance(main, current) {
  const el = page(main);
  el.append(pageHead('Rules & safety',
    'Decide what agents may change on their own, what needs one or two people, and what they may never do. Owners are never held by these rules.'));
  const body = h('div', { class: 'flow' }, loading());
  el.append(body);

  const [res, cols] = await Promise.all([api('GET', P('/governance')), api('GET', P('/collections'))]);
  if (!current()) return;
  if (!res.ok) { body.replaceChildren(empty('Not available', res.data?.message || '')); return; }
  const g = res.data;
  const tables = (cols.data || []).map((c) => ({ value: c.name, label: c.name, fields: c.fields || [] }));

  body.replaceChildren(
    killSwitch(g),
    policiesCard(g, tables),
    approversCard(g),
    notifyCard(g),
    guardsCard(g));
}

/** Stops every agent key in the project at once, and starts them again. */
function killSwitch(g) {
  const paused = !!g.agentsPausedAt;
  return h('section', { class: `card pad kill-switch ${paused ? 'on' : ''}` },
    h('div', { class: 'kill-head' },
      icon(paused ? 'stop' : 'robot', 22),
      h('div', null,
        h('h3', null, paused ? 'Every agent is stopped' : 'Agents are running'),
        h('p', { class: 'hint' }, paused
          ? `Stopped ${fmtTime(g.agentsPausedAt)} by ${g.agentsPausedBy || 'someone'}. Agent keys get "agents paused" (423) until you start them again. People and owner keys carry on.`
          : 'If an agent misbehaves, stop them all here in one click. Their keys are refused until you start them again; nothing is deleted.')),
      btn(paused ? 'Start agents again' : 'Stop all agents', {
        kind: paused ? 'primary' : 'danger', icon: paused ? 'play' : 'stop',
        onclick: async () => {
          const r = await api('POST', P(paused ? '/governance/resume-agents' : '/governance/pause-agents'), {});
          toast(r.ok ? (paused ? 'Agents can work again.' : 'Every agent is stopped.') : r.data?.message || 'Could not change it.');
          show();
        },
      })));
}

/** Saves part of the settings; the rest stay as they are. */
async function save(part, what) {
  const r = await api('PUT', P('/governance'), part);
  toast(r.ok ? `${what} saved.` : r.data?.message || `Could not save ${what.toLowerCase()}.`);
  return r.ok;
}

function policiesCard(g, tables) {
  const policies = (g.policies || []).map((p) => ({ ...p, when: (p.when || []).map((c) => ({ ...c })) }));
  const list = h('div', { class: 'policy-list' });
  const tableOptions = [{ value: '*', label: 'Every table' }, ...tables];

  function render() {
    list.replaceChildren(...(policies.length
      ? policies.map((p, i) => policyRow(p, i))
      : [h('p', { class: 'hint' }, 'No policies yet: each key\'s own grants decide (changes that need approval wait for one person).')]));
  }

  function policyRow(p, i) {
    const fieldsOf = () => (tables.find((t) => t.value === p.table)?.fields || []).map((f) => ({ value: f.name, label: f.name, hint: f.type }));
    const conds = h('div', { class: 'conditions' });
    function renderConds() {
      conds.replaceChildren(...p.when.map((c, ci) => {
        const value = h('input', { type: 'text', value: c.value == null ? '' : Array.isArray(c.value) ? c.value.join(', ') : String(c.value), placeholder: 'value', 'aria-label': 'Value', hidden: c.op === 'changed' });
        value.addEventListener('input', () => { c.value = parseValue(value.value, c.op); });
        const fieldOptions = fieldsOf();
        return h('div', { class: 'condition' },
          h('span', { class: 'hint' }, ci === 0 ? 'when' : 'and'),
          fieldOptions.length
            ? picker({ options: fieldOptions, value: c.field, label: 'Field', onChange: (v) => { c.field = v; } })
            : h('input', { type: 'text', value: c.field || '', placeholder: 'field', 'aria-label': 'Field', oninput: (e) => { c.field = e.target.value.trim(); } }),
          picker({ options: OPS, value: c.op, label: 'Test', onChange: (v) => { c.op = v; value.hidden = v === 'changed'; c.value = v === 'changed' ? null : parseValue(value.value, v); } }),
          value,
          iconBtn('x', 'Remove condition', () => { p.when.splice(ci, 1); renderConds(); }));
      }));
    }
    renderConds();

    const message = h('input', { type: 'text', value: p.message || '', placeholder: 'Message for the agent when refused (optional)', 'aria-label': 'Message' });
    message.addEventListener('input', () => { p.message = message.value.trim() || null; });
    const stops = h('input', { type: 'text', value: (p.stopIfChanged || []).join(', '), placeholder: 'customer.status, customer.credit_limit', 'aria-label': 'Stop a waiting change if these fields change' });
    stops.addEventListener('input', () => { p.stopIfChanged = stops.value.split(',').map((x) => x.trim()).filter(Boolean); });
    const name = h('input', { type: 'text', value: p.name, 'aria-label': 'Policy name', class: 'policy-name' });
    name.addEventListener('input', () => { p.name = name.value; });

    return h('div', { class: 'policy' },
      h('div', { class: 'policy-top' },
        h('span', { class: 'policy-num mono' }, String(i + 1)),
        name,
        iconBtn('caret-down', 'Check later', () => { if (i < policies.length - 1) { [policies[i], policies[i + 1]] = [policies[i + 1], policies[i]]; render(); } }),
        iconBtn('trash', 'Remove policy', () => { policies.splice(i, 1); render(); })),
      h('div', { class: 'policy-scope' },
        picker({ options: WHO, value: p.who || '', label: 'Who', onChange: (v) => { p.who = v || null; } }),
        picker({ options: OPERATIONS, value: p.operation || '', label: 'Change', onChange: (v) => { p.operation = v || null; } }),
        h('span', { class: 'hint' }, 'in'),
        picker({ options: tableOptions, value: p.table || '*', label: 'Table', onChange: (v) => { p.table = v; renderConds(); } })),
      conds,
      btn('Add condition', { small: true, icon: 'plus', onclick: () => { p.when.push({ field: fieldsOf()[0]?.value || '', op: 'gt', value: null }); renderConds(); } }),
      h('div', { class: 'policy-then' },
        h('span', { class: 'hint' }, 'then'),
        picker({ options: ACTIONS, value: p.action, label: 'Then', onChange: (v) => { p.action = v; } }),
        message),
      h('label', { class: 'policy-stops' },
        h('span', { class: 'hint' }, 'While it waits, stop it if any of these change on the rows it points at (optional; applies even when an earlier policy decides)'),
        stops));
  }

  render();
  const saveBtn = btn('Save policies', { kind: 'primary', onclick: async () => {
    saveBtn.disabled = true;
    const ok = await save({ policies: policies.map((p) => ({ ...p, when: p.when.filter((c) => c.field) })) }, 'Policies');
    saveBtn.disabled = false;
    if (ok) show();
  } });

  return h('section', { class: 'card pad' },
    h('h3', null, 'Policies'),
    h('p', { class: 'hint' }, 'Checked in order for every change by a non-owner: the first that matches decides. For example: credit limit rises of more than 50% need two people; agents may never close an account.'),
    list,
    h('div', { class: 'row-gap', style: 'margin-top:14px' },
      btn('Add policy', { small: true, icon: 'plus', onclick: () => {
        policies.push({ name: `Policy ${policies.length + 1}`, table: tables[0]?.value || '*', operation: 'update', who: 'agents', when: [], action: 'require', message: null });
        render();
      } }),
      saveBtn));
}

/** Text from the box to the value a condition compares with: numbers stay numbers, "in" takes a list. */
function parseValue(text, op) {
  const t = text.trim();
  if (op === 'changed' || t === '') return null;
  if (op === 'in') return t.split(',').map((x) => x.trim()).filter(Boolean).map((x) => (Number.isNaN(Number(x)) ? x : Number(x)));
  if (t === 'true' || t === 'false') return t === 'true';
  return Number.isNaN(Number(t)) ? t : Number(t);
}

function approversCard(g) {
  const s = {
    approvalsByPeopleOnly: g.approvalsByPeopleOnly, requireStrongAuthToApprove: g.requireStrongAuthToApprove,
    proposalLifetimeHours: g.proposalLifetimeHours, remindAfterHours: g.remindAfterHours,
  };
  const life = h('input', { type: 'number', min: 0, value: s.proposalLifetimeHours, id: 'gov-life', oninput: (e) => { s.proposalLifetimeHours = Number(e.target.value) || 0; } });
  const remind = h('input', { type: 'number', min: 0, value: s.remindAfterHours, id: 'gov-remind', oninput: (e) => { s.remindAfterHours = Number(e.target.value) || 0; } });
  return h('section', { class: 'card pad' },
    h('h3', null, 'Who approves'),
    h('div', { class: 'stack' },
      toggle('Only people approve', s.approvalsByPeopleOnly, (v) => { s.approvalsByPeopleOnly = v; },
        'Signed in to the studio, never an API key, so an agent holding an owner key still cannot approve.'),
      toggle('Approvers must use two-factor sign-in or SSO', s.requireStrongAuthToApprove, (v) => { s.requireStrongAuthToApprove = v; },
        'A stolen password alone is not enough to let a change through.')),
    h('div', { class: 'two-col' },
      field('Changes lapse after (hours)', life, '0 keeps them until someone decides.', 'gov-life'),
      field('Remind approvers after (hours)', remind, '0 sends no reminders.', 'gov-remind')),
    btn('Save', { kind: 'primary', onclick: () => save(s, 'Approval settings') }));
}

function notifyCard(g) {
  const emails = h('textarea', { rows: 2, id: 'gov-emails', placeholder: 'approver@example.com, finance@example.com' });
  emails.value = (g.notifyEmails || []).join(', ');
  const slack = h('input', { type: 'url', id: 'gov-slack', placeholder: g.slack ? 'Set. Paste a new address to replace it.' : 'https://hooks.slack.com/services/…' });
  const teams = h('input', { type: 'url', id: 'gov-teams', placeholder: g.teams ? 'Set. Paste a new address to replace it.' : 'https://…webhook.office.com/…' });
  const clear = (what) => btn(`Stop ${what}`, { small: true, onclick: async () => { if (await save({ [`${what.toLowerCase()}Webhook`]: '' }, `${what} off:`)) show(); } });
  return h('section', { class: 'card pad' },
    h('h3', null, 'Telling approvers'),
    h('p', { class: 'hint' }, 'When a change waits, approvers hear about it with a link to it. Without addresses here, the organisation\'s owners and admins get the email.'),
    field('Email', emails, 'Separate addresses with commas.', 'gov-emails'),
    field('Slack incoming webhook', h('div', { class: 'row-gap' }, slack, g.slack ? pill('on', 'ok') : null, g.slack ? clear('Slack') : null), null, 'gov-slack'),
    field('Microsoft Teams incoming webhook', h('div', { class: 'row-gap' }, teams, g.teams ? pill('on', 'ok') : null, g.teams ? clear('Teams') : null), null, 'gov-teams'),
    btn('Save', { kind: 'primary', onclick: async () => {
      const part = { notifyEmails: emails.value.split(/[,\s]+/).map((x) => x.trim()).filter(Boolean) };
      if (slack.value.trim()) part.slackWebhook = slack.value.trim();
      if (teams.value.trim()) part.teamsWebhook = teams.value.trim();
      if (await save(part, 'Notifications')) show();
    } }));
}

function guardsCard(g) {
  const s = { pauseAgentAbovePerMinute: g.pauseAgentAbovePerMinute, verifyEveryHours: g.verifyEveryHours };
  const burst = h('input', { type: 'number', min: 0, value: s.pauseAgentAbovePerMinute, id: 'gov-burst', oninput: (e) => { s.pauseAgentAbovePerMinute = Number(e.target.value) || 0; } });
  const verify = h('input', { type: 'number', min: 0, value: s.verifyEveryHours, id: 'gov-verify', oninput: (e) => { s.verifyEveryHours = Number(e.target.value) || 0; } });
  const last = g.lastVerifiedAt
    ? h('div', { class: `banner ${g.lastVerifyValid === false ? 'bad' : g.lastVerifyValid ? 'ok' : 'neutral'}` },
      g.lastVerifyValid === false ? 'The last scheduled check found a problem. Open the audit log for details.'
        : g.lastVerifyValid ? `Last checked ${fmtTime(g.lastVerifiedAt)}: ${plural(g.lastVerifiedSeq, 'entry')}, all accounted for.`
          : `A check started ${fmtTime(g.lastVerifiedAt)}.`)
    : h('p', { class: 'hint' }, 'Not checked on a schedule yet.');
  return h('section', { class: 'card pad' },
    h('h3', null, 'Guards'),
    h('div', { class: 'two-col' },
      field('Pause an agent that makes more than this many changes a minute', burst, 'Its key is paused and approvers are told. 0 turns this off.', 'gov-burst'),
      field('Check the audit log every (hours)', verify, 'Approvers are told if a change was made around Anchorbase. 0 turns this off.', 'gov-verify')),
    last,
    btn('Save', { kind: 'primary', onclick: () => save(s, 'Guards') }));
}
