import { P, ago, api, btn, confirmInline, copyText, drawer, empty, enc, field, fmtTime, h, icon, iconBtn, pill, plural, seg, state, toDate, toast, toggle } from './core.js';
import { go, show, split } from './projects.js';

// ---------------------------------------------------------------- Edge functions and cron

export const JS_WORDS = new Set(('export default async await function return const let var if else for of in while do break continue new class extends ' +
  'try catch finally throw typeof instanceof null undefined true false this switch case import from yield delete void').split(' '));
export const JS_GLOBALS = new Set(['db', 'fetch', 'secrets', 'console', 'Response', 'req', 'ctx', 'JSON', 'Math', 'Date', 'Object', 'Array', 'Promise']);

/** JavaScript as coloured spans, like sqlSpans. */
export function jsSpans(text) {
  const out = [];
  const re = /(\/\/[^\n]*|\/\*[\s\S]*?(?:\*\/|$))|('(?:[^'\\\n]|\\.)*'?|"(?:[^"\\\n]|\\.)*"?|`(?:[^`\\]|\\.)*`?)|(\b\d+(?:\.\d+)?\b)|([A-Za-z_$][A-Za-z0-9_$]*)|([\s\S])/g;
  let m;
  let plain = '';
  const flush = () => { if (plain) { out.push(document.createTextNode(plain)); plain = ''; } };
  while ((m = re.exec(text))) {
    const [all, comment, str, num, word] = m;
    const cls = comment ? 'sq-c' : str ? 'sq-s' : num ? 'sq-n' : word && JS_WORDS.has(word) ? 'sq-k' : word && JS_GLOBALS.has(word) ? 'sq-i' : null;
    if (!cls) { plain += all; continue; }
    flush();
    out.push(h('span', { class: cls }, all));
  }
  flush();
  out.push(document.createTextNode('\n'));
  return out;
}

/** A code box with coloured text: a transparent textarea over a highlighted layer. */
export function codeEditor(value, spans, label, onChange) {
  const input = h('textarea', { class: 'sql-input', spellcheck: 'false', autocomplete: 'off', autocapitalize: 'off', 'aria-label': label });
  input.value = value;
  const layer = h('pre', { class: 'sql-layer', 'aria-hidden': 'true' });
  const paint = () => { layer.replaceChildren(...spans(input.value)); layer.scrollTop = input.scrollTop; layer.scrollLeft = input.scrollLeft; };
  input.addEventListener('input', () => { paint(); onChange?.(input.value); });
  input.addEventListener('scroll', () => { layer.scrollTop = input.scrollTop; layer.scrollLeft = input.scrollLeft; });
  input.addEventListener('keydown', (e) => {
    if (e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); input.setRangeText('  ', input.selectionStart, input.selectionEnd, 'end'); paint(); onChange?.(input.value); }
  });
  paint();
  const el = h('div', { class: 'sql-editor' }, layer, input);
  el.input = input;
  return el;
}

export const CRON_PRESETS = [
  ['Off', ''], ['Every 5 min', '*/5 * * * *'], ['Every hour', '0 * * * *'], ['Daily 9:00', '0 9 * * *'], ['Weekdays 9:00', '0 9 * * 1-5'], ['Midnight', '0 0 * * *'],
];

export async function viewFunctions(main, current) {
  const s = state.functions || (state.functions = { name: null });
  const [res, topicsRes, failedRes] = await Promise.all([api('GET', P('/functions')), api('GET', P('/streams/topics')), api('GET', P('/jobs?status=failed&limit=500'))]);
  if (!current()) return;
  const failedJobs = failedRes.ok ? failedRes.data.length : 0;
  const topicNames = topicsRes.ok ? topicsRes.data.filter((t) => t.kind !== 'audit').map((t) => t.name) : [];
  const fns = res.ok ? res.data : [];
  if (s.name && !fns.some((f) => f.name === s.name)) s.name = null;
  if (!s.name && fns.length) s.name = fns[0].name;

  const { list, content } = split(main, 'Edge functions', iconBtn('plus', 'New function', () => newFunctionDrawer()));
  for (const f of fns) {
    const dot = h('span', { class: `fn-dot ${!f.enabled ? 'off' : f.lastStatus || 'new'}`, title: !f.enabled ? 'Off' : f.lastStatus ? `Last run: ${f.lastStatus}` : 'Not run yet' });
    list.append(h('button', { type: 'button', class: 'sub-item fn-item', 'aria-current': f.name === s.name ? 'true' : null, onclick: () => { s.name = f.name; show(); } },
      dot, h('span', { class: 'sub-label mono' }, f.name),
      f.schedule && f.enabled ? h('span', { class: 'sub-meta', title: f.scheduleText }, icon('clock-countdown', 14)) : null,
      f.topic && f.enabled ? h('span', { class: 'sub-meta', title: `Runs on ${f.topic}` }, icon('waves', 14)) : null,
      f.public ? h('span', { class: 'sub-meta', title: 'Public: callable without a key' }, icon('globe-hemisphere-west', 14)) : null));
  }
  list.append(h('button', { type: 'button', class: 'sub-item db-new', onclick: () => newFunctionDrawer() }, icon('plus', 14), h('span', { class: 'sub-label' }, 'New function')),
    h('button', { type: 'button', class: 'sub-item db-new', onclick: () => secretsDrawer() }, icon('key', 14), h('span', { class: 'sub-label' }, 'Secrets')),
    h('button', { type: 'button', class: `sub-item db-new${failedJobs ? ' db-bin' : ''}`, onclick: () => jobsDrawer(failedJobs ? 'failed' : '') },
      icon('clock-counter-clockwise', 14), h('span', { class: 'sub-label' }, 'Jobs'),
      failedJobs ? h('span', { class: 'sub-meta', title: `${plural(failedJobs, 'job')} failed and waiting for you` }, String(failedJobs)) : null));

  const page = h('div', { class: 'page fn-page' });
  content.append(page);
  if (!fns.length) {
    page.append(h('header', { class: 'page-head' }, h('div', null, h('h1', null, 'Edge functions'))),
      empty('No functions yet', 'A function is JavaScript that runs on a request to its own address, on a schedule (cron), or from here. It reads and writes your tables through Anchorbase, so every change it makes is in the audit log.',
        btn('New function', { kind: 'primary', icon: 'plus', onclick: () => newFunctionDrawer() })));
    return;
  }

  const f = fns.find((x) => x.name === s.name);
  const draft = { ...f };
  let dirty = false;
  const save = btn('Save', { kind: 'primary', icon: 'check', disabled: true, onclick: async () => {
    save.disabled = true;
    const r = await api('PATCH', P(`/functions/${enc(f.name)}`), {
      code: draft.code, language: draft.language || 'javascript', description: draft.description ?? '', enabled: draft.enabled, public: draft.public, approval: draft.approval,
      timeoutSeconds: Number(draft.timeoutSeconds) || 10, schedule: draft.schedule ?? '', timeZone: draft.timeZone ?? '', topic: draft.topic ?? '',
      retries: Number(draft.retries) || 0, missedRuns: draft.missedRuns, jobTimeoutSeconds: Number(draft.jobTimeoutSeconds) || 300, concurrency: Number(draft.concurrency) || 1,
    });
    if (!r.ok) { toast(r.data?.message || 'Could not save it.'); save.disabled = false; return; }
    toast(r.data.nextRunAt ? `Saved. Next run ${fmtTime(r.data.nextRunAt)}.` : 'Saved.');
    dirty = false;
    show();
  } });
  const touch = () => { dirty = true; save.disabled = false; };
  state.cleanups.push(() => { if (dirty) toast('Changes to the function were not saved.'); });

  const url = `${location.origin}/v1/projects/${state.me.project.id}/functions/${f.name}/invoke`;
  page.append(h('header', { class: 'page-head fn-head' },
    h('div', null,
      h('div', { class: 'schema-eyebrow' }, icon('lightning', 14), h('span', null, 'Edge function')),
      h('h1', { class: 'mono' }, f.name),
      h('p', { class: 'hint' }, f.lastRunAt ? `Last run ${ago(f.lastRunAt)}: ${f.lastStatus}. ` : 'Not run yet. ', `Changed ${ago(f.updatedAt)} by ${f.updatedBy}.`)),
    h('div', { class: 'page-actions' },
      btn('Delete', { kind: 'danger', small: true, onclick: (e) => confirmInline(e.currentTarget.parentElement, `Delete ${f.name}`, async () => {
        const r = await api('DELETE', P(`/functions/${enc(f.name)}`));
        toast(r.ok ? `Deleted ${f.name}.` : r.data?.message || 'Could not delete it.');
        dirty = false; s.name = null; show();
      }) }),
      save)));

  // Where it lives, and whether it needs a key.
  page.append(h('section', { class: 'fn-url lacquer' },
    h('div', { class: 'fn-url-row' }, h('span', { class: 'pill neutral' }, 'POST'), h('code', { class: 'fn-url-text' }, url),
      iconBtn('copy', 'Copy the address', () => copyText(url, 'Address copied.'))),
    h('div', { class: 'fn-toggles' },
      toggle('On', draft.enabled, (v) => { draft.enabled = v; touch(); }, 'Off: requests get 409 and the schedule pauses.'),
      toggle('Public', draft.public, (v) => { draft.public = v; touch(); }, 'Callable without a key, for webhooks from other services.'),
      toggle('Changes need approval', draft.approval, (v) => { draft.approval = v; touch(); }, 'Its row changes wait in Approvals, like an agent’s.'))));

  // The code.
  const editor = codeEditor(draft.code, jsSpans, 'Function code', (v) => { draft.code = v; touch(); });
  editor.classList.add('fn-code');
  page.append(h('section', { class: 'sql-card lacquer' },
    h('div', { class: 'fn-lang' },
      seg([{ value: 'javascript', label: 'JavaScript' }, { value: 'typescript', label: 'TypeScript' }], draft.language || 'javascript',
        (v) => { draft.language = v; touch(); }, 'Language'),
      h('span', { class: 'hint' }, (draft.language || 'javascript') === 'typescript'
        ? 'Types are stripped when you save; type errors are for your editor or CI. For npm packages, deploy a folder with the CLI.'
        : 'For npm packages, deploy a folder with a package.json using the CLI: anchorbase functions deploy <dir>.')),
    editor,
    h('div', { class: 'sql-bar' }, h('span', { class: 'hint' },
      h('code', null, 'db.table(\'orders\').list({ filter })'), ' · ', h('code', null, '.get(id)'), ' · ', h('code', null, '.insert(data)'), ' · ',
      h('code', null, '.update(id, data)'), ' · ', h('code', null, 'db.sql(query)'), ' · ', h('code', null, 'fetch(url)'), ' · ', h('code', null, 'secrets.NAME')))));

  // Schedule (cron), time zone and time limit.
  const cron = h('input', { id: 'fn-cron', type: 'text', class: 'mono', value: draft.schedule || '', placeholder: 'minute hour day month weekday, e.g. */15 * * * *', spellcheck: 'false',
    oninput: () => { draft.schedule = cron.value.trim() || null; touch(); markPresets(); } });
  const presets = h('div', { class: 'chips' });
  const markPresets = () => presets.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String((b.dataset.cron || '') === (cron.value.trim()))));
  presets.append(...CRON_PRESETS.map(([label, value]) => h('button', { type: 'button', class: 'chip', 'data-cron': value, onclick: () => { cron.value = value; draft.schedule = value || null; touch(); markPresets(); } }, label)));
  markPresets();
  const mine = Intl.DateTimeFormat().resolvedOptions().timeZone;
  const zone = h('input', { id: 'fn-zone', type: 'text', value: draft.timeZone || '', placeholder: 'UTC', oninput: () => { draft.timeZone = zone.value.trim() || null; touch(); } });
  const limit = h('input', { id: 'fn-limit', type: 'number', min: '1', max: '60', value: String(draft.timeoutSeconds), oninput: () => { draft.timeoutSeconds = limit.value; touch(); } });
  const topicList = h('datalist', { id: 'fn-topics' }, topicNames.map((n) => h('option', { value: n })));
  const topic = h('input', { id: 'fn-topic', type: 'text', class: 'mono', list: 'fn-topics', value: draft.topic || '', placeholder: 'orders.events or table.orders', spellcheck: 'false',
    oninput: () => { draft.topic = topic.value.trim() || null; touch(); } });
  page.append(h('section', { class: 'fn-grid' },
    h('div', { class: 'fn-panel lacquer' },
      h('h3', null, icon('clock-countdown', 18), 'Schedule'),
      h('p', { class: 'hint' }, f.schedule && f.enabled ? `${f.scheduleText}. Next run ${f.nextRunAt ? fmtTime(f.nextRunAt) : 'not set'}.` : 'Runs only when called. Give it a schedule to run it like cron.'),
      presets, field('Cron', cron, null, 'fn-cron'),
      h('div', { class: 'fn-two' }, field('Time zone', zone, h('span', null, 'Blank is UTC. ', mine && mine !== 'UTC' ? h('button', { type: 'button', class: 'linkish', onclick: () => { zone.value = mine; draft.timeZone = mine; touch(); } }, `Use ${mine}`) : null), 'fn-zone'), field('Request time limit (s)', limit, 'Up to 60. Jobs have their own.', 'fn-limit')),
      field('Runs on topic', h('div', null, topic, topicList), 'Each batch of new messages runs it, with {topic, messages} as the request body. A table’s changes too: table.orders. Blank: not run by a topic.', 'fn-topic')),
    jobsPanel(f, draft, touch),
    testPanel(f, draft)));

  // Its jobs, then recent runs.
  const jobList = h('div', { class: 'fn-runs' }, h('div', { class: 'hint' }, 'Loading…'));
  const runs = h('div', { class: 'fn-runs' }, h('div', { class: 'hint' }, 'Loading…'));
  page.append(h('section', null, h('div', { class: 'section-title' }, 'Jobs',
    btn('Queue a job', { small: true, icon: 'plus', onclick: () => queueJobDrawer(f, () => show()) })), jobList),
  h('section', null, h('div', { class: 'section-title' }, 'Recent runs'), runs));
  const [j, r] = await Promise.all([api('GET', P(`/jobs?function=${enc(f.name)}&limit=30`)), api('GET', P(`/functions/${enc(f.name)}/runs`))]);
  if (!current()) return;
  jobList.replaceChildren(...(j.ok && j.data.length ? j.data.map((x) => jobRow(x, () => show())) : [h('div', { class: 'hint' }, 'No jobs. Queue one here, from code with jobs.enqueue(), or give the function a schedule.')]));
  runs.replaceChildren(...(r.ok && r.data.length ? r.data.map(runRow) : [h('div', { class: 'hint' }, 'No runs yet.')]));
}

export const JOB_STATUS = { queued: 'pending', running: 'sent', succeeded: 'applied', failed: 'failed', cancelled: 'neutral' };

/** One job: when, which attempt, why it failed, and what can be done about it. */
export function jobRow(j, after, showFunction) {
  const when = j.status === 'queued'
    ? (j.attempts ? `try ${j.attempts + 1} of ${j.maxAttempts} ${fmtTime(j.runAt)}` : new Date(toDate(j.runAt)) > Date.now() ? `runs ${fmtTime(j.runAt)}` : 'due now')
    : j.status === 'running' ? `started ${ago(j.startedAt)}`
      : `${j.status} ${ago(j.finishedAt || j.startedAt || j.createdAt)}`;
  const actions = h('span', { class: 'row-gap' });
  const act = (label, path, kind) => btn(label, { small: true, kind, onclick: async (e) => {
    e.stopPropagation();
    const x = await api('POST', P(`/jobs/${enc(j.id)}/${path}`));
    toast(x.ok ? (path === 'retry' ? 'Queued again.' : 'Cancelled.') : x.data?.message || 'Could not do that.');
    after?.();
  } });
  if (j.status === 'failed' || j.status === 'cancelled') actions.append(act('Retry', 'retry', 'primary'));
  if (j.status === 'queued' || j.status === 'failed') actions.append(act('Cancel', 'cancel'));
  const detail = h('pre', { class: 'fn-logs mono', hidden: true },
    [j.lastError ? `Last error: ${j.lastError}` : null, j.payload != null ? `Payload: ${JSON.stringify(j.payload, null, 2)}` : 'No payload.',
      j.scheduledFor ? `For the run due ${fmtTime(j.scheduledFor)}` : null, j.key ? `Key: ${j.key}` : null, `Queued by ${j.createdBy}, ${fmtTime(j.createdAt)}`, j.id].filter(Boolean).join('\n'));
  return h('div', { class: 'fn-run' },
    h('div', { class: 'fn-run-head', role: 'button', tabindex: '0', 'aria-expanded': 'false',
      onclick: (e) => { detail.hidden = !detail.hidden; e.currentTarget.setAttribute('aria-expanded', String(!detail.hidden)); },
      onkeydown: (e) => { if (e.key === 'Enter' || e.key === ' ') { e.preventDefault(); e.currentTarget.click(); } } },
    pill(j.status, JOB_STATUS[j.status] || 'neutral'),
    icon(j.trigger === 'schedule' ? 'clock-countdown' : 'clock-counter-clockwise', 15),
    showFunction ? h('span', { class: 'mono' }, j.function) : h('span', null, j.trigger === 'schedule' ? 'schedule' : 'job'),
    h('span', { class: 'hint' }, `${j.attempts}/${j.maxAttempts}`),
    j.lastError && j.status !== 'succeeded' ? h('span', { class: 'hint fn-job-error', title: j.lastError }, j.lastError) : null,
    h('span', { class: 'spacer' }), h('span', { class: 'hint' }, when), actions),
    detail);
}

/** Retries, missed runs, how long a job may take and how many run at once. */
export function jobsPanel(f, draft, touch) {
  const retries = h('input', { id: 'fn-retries', type: 'number', min: '0', max: '24', value: String(draft.retries ?? 0), oninput: () => { draft.retries = retries.value; touch(); } });
  const jobLimit = h('input', { id: 'fn-joblimit', type: 'number', min: '1', value: String(draft.jobTimeoutSeconds ?? 300), oninput: () => { draft.jobTimeoutSeconds = jobLimit.value; touch(); } });
  const atOnce = h('input', { id: 'fn-atonce', type: 'number', min: '1', max: '1000', value: String(draft.concurrency ?? 5), oninput: () => { draft.concurrency = atOnce.value; touch(); } });
  const missed = h('div');
  const drawMissed = () => missed.replaceChildren(seg([{ value: 'once', label: 'Run once' }, { value: 'each', label: 'Run each' }, { value: 'skip', label: 'Skip' }],
    draft.missedRuns || 'once', (v) => { draft.missedRuns = v; touch(); drawMissed(); }, 'Missed scheduled runs'));
  drawMissed();
  const explain = { once: 'One run makes up for any missed while every server was down.', each: 'Every missed run is made up, oldest first.', skip: 'A run more than 5 minutes late is dropped.' };
  return h('div', { class: 'fn-panel lacquer' },
    h('h3', null, icon('clock-counter-clockwise', 18), 'Jobs and retries'),
    h('p', { class: 'hint' }, 'Scheduled runs are jobs, and so is anything queued to run later. A job that fails waits and is tried again; out of tries, it waits for you under Jobs.'),
    h('div', { class: 'fn-two' }, field('Retries', retries, 'Tries after the first, if it fails.', 'fn-retries'), field('At once', atOnce, 'Its jobs running together, on every server.', 'fn-atonce')),
    field('Job time limit (s)', jobLimit, 'Longer than a request may take.', 'fn-joblimit'),
    h('div', { class: 'group' }, h('div', { class: 'field' }, 'Missed scheduled runs'), missed, h('div', { class: 'hint field-hint' }, explain[draft.missedRuns || 'once'])),
    h('div', { class: 'row-gap' }, btn('Queue a job', { small: true, icon: 'plus', onclick: () => queueJobDrawer(f, () => show()) })));
}

export function queueJobDrawer(f, after) {
  drawer(`Queue a job: ${f.name}`, 'It runs in the background with this payload as its request body, now or later, and is tried again if it fails.', ({ body, foot, close }) => {
    let payload = '{\n  "hello": "world"\n}';
    const editor = codeEditor(payload, (x) => [document.createTextNode(x + '\n')], 'Job payload', (v) => { payload = v; });
    editor.classList.add('fn-body');
    let when = 'now';
    const amount = h('input', { id: 'qj-amount', type: 'number', min: '1', value: '15', 'aria-label': 'How long from now' });
    let unit = '60';
    const at = h('input', { id: 'qj-at', type: 'datetime-local', 'aria-label': 'When to run it' });
    const whenBox = h('div');
    const drawWhen = () => whenBox.replaceChildren(
      seg([{ value: 'now', label: 'Now' }, { value: 'in', label: 'In…' }, { value: 'at', label: 'At…' }], when, (v) => { when = v; drawWhen(); }, 'When'),
      when === 'in' ? h('div', { class: 'fn-two qj-when' }, amount, seg([{ value: '60', label: 'minutes' }, { value: '3600', label: 'hours' }, { value: '86400', label: 'days' }], unit, (v) => { unit = v; drawWhen(); }, 'Unit')) : null,
      when === 'at' ? h('div', { class: 'qj-when' }, at) : null);
    drawWhen();
    const attempts = h('input', { id: 'qj-attempts', type: 'number', min: '1', max: '25', value: String(1 + (f.retries || 0)) });
    const key = h('input', { id: 'qj-key', type: 'text', placeholder: 'invoice-7 (optional)', spellcheck: 'false' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const go_ = btn('Queue it', { kind: 'primary', icon: 'plus', onclick: async () => {
      go_.disabled = true;
      error.textContent = '';
      let value = null;
      if (payload.trim()) { try { value = JSON.parse(payload); } catch { value = payload; } }
      const req = { function: f.name, payload: value, maxAttempts: Number(attempts.value) || 1, key: key.value.trim() || undefined };
      if (when === 'in') req.delaySeconds = Math.round((Number(amount.value) || 0) * Number(unit));
      if (when === 'at') {
        if (!at.value) { error.textContent = 'Pick when to run it.'; go_.disabled = false; return; }
        req.runAt = new Date(at.value).toISOString();
      }
      const r = await api('POST', P('/jobs'), req);
      if (!r.ok) { error.textContent = r.data?.message || 'It was not queued.'; go_.disabled = false; return; }
      close();
      toast(r.data.status === 'pending_approval' ? 'Waiting for approval.' : r.data.job && new Date(toDate(r.data.job.runAt)) > Date.now() + 5000 ? `Queued for ${fmtTime(r.data.job.runAt)}.` : 'Queued.');
      after?.();
    } });
    body.append(h('div', { class: 'group' }, h('div', { class: 'field' }, 'Payload'), editor, h('div', { class: 'hint field-hint' }, 'JSON, or any text. The function reads it with await req.json().')),
      h('div', { class: 'group' }, h('div', { class: 'field' }, 'When'), whenBox),
      h('div', { class: 'fn-two' }, field('Tries', attempts, 'In all, if it keeps failing.', 'qj-attempts'), field('Key', key, 'The same key is never queued twice.', 'qj-key')), error);
    foot.append(btn('Cancel', { onclick: close }), go_);
  });
}

/** Every function's jobs, newest first: what is waiting, running, done or failed. */
export function jobsDrawer(status) {
  drawer('Jobs', 'Every function’s jobs. A failed job has used all its tries: fix what it needs, then retry it, or cancel it.', ({ body }) => {
    let current = status || '';
    const filter = h('div');
    const rows = h('div', { class: 'fn-runs' });
    async function draw() {
      filter.replaceChildren(seg([{ value: '', label: 'All' }, { value: 'queued', label: 'Waiting' }, { value: 'running', label: 'Running' }, { value: 'failed', label: 'Failed' }, { value: 'succeeded', label: 'Done' }],
        current, (v) => { current = v; draw(); }, 'Status'));
      const r = await api('GET', P(`/jobs?limit=200${current ? `&status=${current}` : ''}`));
      rows.replaceChildren(...(r.ok && r.data.length ? r.data.map((j) => jobRow(j, draw, true)) : [h('div', { class: 'hint' }, current === 'failed' ? 'No failed jobs.' : 'No jobs.')]));
    }
    body.append(filter, rows);
    draw();
  }, true);
}

export function runRow(run) {
  const detail = h('pre', { class: 'fn-logs mono', hidden: true }, [run.error, run.logs].filter(Boolean).join('\n') || 'Nothing logged.');
  const trig = run.trigger === 'schedule' ? 'clock-countdown' : run.trigger === 'studio' ? 'play' : run.trigger === 'job' ? 'clock-counter-clockwise' : run.trigger === 'topic' ? 'waves' : 'arrow-right';
  return h('div', { class: 'fn-run' },
    h('button', { type: 'button', class: 'fn-run-head', 'aria-expanded': 'false', onclick: (e) => { detail.hidden = !detail.hidden; e.currentTarget.setAttribute('aria-expanded', String(!detail.hidden)); } },
      h('span', { class: `fn-dot ${run.status}` }), icon(trig, 15), h('span', null, run.trigger),
      run.statusCode ? h('span', { class: 'mono hint' }, String(run.statusCode)) : null,
      h('span', { class: 'spacer' }), h('span', { class: 'hint' }, `${run.ms} ms · ${ago(run.startedAt)}`), icon('caret-down', 14)),
    detail);
}

export function testPanel(f, draft) {
  const s = state.functions;
  s.test = s.test || { method: 'POST', body: '{\n  "hello": "world"\n}' };
  const body = codeEditor(s.test.body, (t) => [document.createTextNode(t + '\n')], 'Test request body', (v) => { s.test.body = v; });
  body.classList.add('fn-body');
  const out = h('div', { class: 'fn-out' });
  const run = btn('Run', { kind: 'primary', icon: 'play', small: true, onclick: async () => {
    run.disabled = true;
    out.replaceChildren(h('div', { class: 'sql-running' }, h('i'), h('i'), h('i'), ' Running…'));
    let payload = s.test.body;
    try { payload = s.test.body.trim() ? JSON.parse(s.test.body) : null; } catch { /* sent as text */ }
    const r = await api('POST', P(`/functions/${enc(f.name)}/test`), { method: s.test.method, body: payload, code: draft.code, language: draft.language });
    run.disabled = false;
    if (!r.ok) { out.replaceChildren(h('div', { class: 'error-text' }, r.data?.message || 'It did not run.')); return; }
    const x = r.data;
    let shown = x.body;
    try { shown = JSON.stringify(JSON.parse(x.body), null, 2); } catch { /* not JSON */ }
    out.replaceChildren(
      h('div', { class: 'sql-msg' }, h('span', { class: `fn-dot ${x.status}` }), h('span', null, x.status === 'ok' ? `${x.statusCode}` : x.status), h('span', { class: 'spacer' }), h('span', { class: 'hint' }, `${x.ms} ms`)),
      x.error ? h('pre', { class: 'fn-logs mono bad' }, x.error) : h('pre', { class: 'fn-logs mono' }, shown || '(empty)'),
      x.logs ? h('pre', { class: 'fn-logs mono' }, x.logs) : null);
  } });
  return h('div', { class: 'fn-panel lacquer' },
    h('h3', null, icon('play', 18), 'Try it'),
    h('p', { class: 'hint' }, 'Runs the code in the editor, saved or not, as a request. Its changes are real and audited.'),
    seg(['GET', 'POST', 'PUT', 'PATCH', 'DELETE'].map((m) => ({ value: m, label: m })), s.test.method, (v) => { s.test.method = v; }, 'Method'),
    body, h('div', { class: 'row-gap' }, run), out);
}

export function newFunctionDrawer() {
  drawer('New function', 'JavaScript that runs on a request, on a schedule, or from here. Name it as you would call it.', ({ body, foot, close }) => {
    const name = h('input', { id: 'nf-name', type: 'text', placeholder: 'send-digest', autocomplete: 'off', spellcheck: 'false' });
    const desc = h('input', { id: 'nf-desc', type: 'text', placeholder: 'What it does' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const create = btn('Create', { kind: 'primary', icon: 'plus', onclick: async () => {
      create.disabled = true;
      const r = await api('POST', P('/functions'), { name: name.value.trim(), description: desc.value.trim() });
      if (!r.ok) { error.textContent = r.data?.message || 'Could not create it.'; create.disabled = false; return; }
      close();
      state.functions = { ...(state.functions || {}), name: r.data.name };
      go('functions');
    } });
    body.append(field('Name', name, 'Lower case, digits, - and _. It becomes part of its address.', 'nf-name'), field('Description', desc, null, 'nf-desc'), error);
    foot.append(btn('Cancel', { onclick: close }), create);
  });
}

export function secretsDrawer() {
  drawer('Secrets', 'Values your functions read as secrets.NAME, such as API keys. They are stored encrypted and never shown again; the audit log records only that one changed.', ({ body }) => {
    const list = h('div', { class: 'stack' });
    const name = h('input', { type: 'text', placeholder: 'STRIPE_KEY', 'aria-label': 'Secret name', autocomplete: 'off', spellcheck: 'false' });
    const value = h('input', { type: 'password', placeholder: 'Value', 'aria-label': 'Secret value', autocomplete: 'new-password' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    async function draw() {
      const r = await api('GET', P('/function-secrets'));
      list.replaceChildren(...(r.ok && r.data.length ? r.data.map((x) => {
        const actions = h('span');
        actions.append(btn('Remove', { small: true, kind: 'danger', onclick: () => confirmInline(actions, 'Remove', async () => {
          const d = await api('DELETE', P(`/function-secrets/${enc(x.name)}`));
          toast(d.ok ? `Removed ${x.name}.` : d.data?.message || 'Could not remove it.');
          draw();
        }) }));
        return h('div', { class: 'index-row' }, h('div', null, h('div', { class: 'mono' }, x.name), h('div', { class: 'hint' }, `Set ${ago(x.updatedAt)} by ${x.updatedBy}`)), actions);
      }) : [h('div', { class: 'hint' }, 'No secrets yet.')]));
    }
    const add = btn('Save secret', { kind: 'primary', small: true, onclick: async () => {
      error.textContent = '';
      const r = await api('PUT', P(`/function-secrets/${enc(name.value.trim())}`), { value: value.value });
      if (!r.ok) { error.textContent = r.data?.message || 'Could not save it.'; return; }
      toast(`Saved ${name.value.trim()}.`);
      name.value = ''; value.value = '';
      draw();
    } });
    body.append(list, h('div', { class: 'section-title' }, 'Add or replace'), h('div', { class: 'fn-two' }, name, value), h('div', { class: 'row-gap' }, add), error);
    draw();
  });
}
