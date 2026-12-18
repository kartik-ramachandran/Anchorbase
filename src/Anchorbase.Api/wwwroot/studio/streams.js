import { P, ago, api, btn, codeBlock, confirmInline, drawer, empty, enc, field, fmtTime, h, icon, iconBtn, pill, plural, seg, shortId, state, toast } from './core.js';
import { codeEditor } from './functions.js';
import { go, show, split } from './projects.js';
import { access } from './shell.js';

// ---------------------------------------------------------------- Streams (Kafka-style topics)

export const RETENTION_CHOICES = [
  { value: '24', label: '1 day' }, { value: '168', label: '7 days' }, { value: '720', label: '30 days' }, { value: '0', label: 'Forever' },
];

export const count = (n) => (n == null ? '—' : n >= 1e6 ? `${(n / 1e6).toFixed(1)}M` : n >= 1e4 ? `${Math.round(n / 1e3)}k` : n.toLocaleString('en-NZ'));

export function retentionText(t) {
  if (t.kind !== 'topic') return 'With the audit log';
  if (!t.retentionHours) return 'Forever';
  return t.retentionHours % 24 === 0 ? plural(t.retentionHours / 24, 'day') : plural(t.retentionHours, 'hour');
}

export function stTile(label, value, sub) {
  return h('div', { class: 'st-tile lacquer' }, h('div', { class: 'tile-label' }, label), h('div', { class: 'tile-value' }, value), sub ? h('div', { class: 'tile-sub' }, sub) : null);
}

export async function viewStreams(main, current) {
  const s = state.streams || (state.streams = { topic: null, partition: 'all', order: 'newest', live: false, showTables: false });
  const [topicsRes, groupsRes, infoRes] = await Promise.all([api('GET', P('/streams/topics')), api('GET', P('/streams/groups')), api('GET', P('/streams/info'))]);
  if (!current()) return;
  const topics = topicsRes.ok ? topicsRes.data : [];
  const groups = groupsRes.ok ? groupsRes.data : [];
  const info = infoRes.ok ? infoRes.data : null;
  const own = topics.filter((t) => t.kind === 'topic');
  const tables = topics.filter((t) => t.kind === 'table');
  const audit = topics.find((t) => t.kind === 'audit');
  if (s.topic && !topics.some((t) => t.name === s.topic)) s.topic = null;
  if (!s.topic) s.topic = own[0]?.name || null;
  const manage = access().manage;

  const { list, content } = split(main, 'Streams', manage ? iconBtn('plus', 'New topic', () => topicDrawer()) : null);
  const item = (t, label, meta) => h('button', {
    type: 'button', class: 'sub-item', 'aria-current': t.name === s.topic ? 'true' : null,
    onclick: () => { s.topic = t.name; s.live = false; s.partition = 'all'; show(); },
  }, h('span', { class: 'sub-label' }, label ?? t.name), meta != null ? h('span', { class: 'sub-meta' }, meta) : null);

  list.append(h('div', { class: 'sub-group' }, 'Topics'));
  if (!own.length) list.append(h('div', { class: 'sub-empty hint' }, 'None yet.'));
  own.forEach((t) => list.append(item(t, null, count(t.messages))));
  if (manage) list.append(h('button', { type: 'button', class: 'sub-item db-new', onclick: () => topicDrawer() }, icon('plus', 14), h('span', { class: 'sub-label' }, 'New topic')));
  if (tables.length) {
    list.append(h('div', { class: 'sub-group' }, 'Table changes'));
    const shown = s.showTables || tables.length <= 6 ? tables : tables.slice(0, 5);
    shown.forEach((t) => list.append(item(t, t.name.slice('table.'.length))));
    if (shown.length < tables.length) {
      list.append(h('button', { type: 'button', class: 'sub-item db-new', onclick: () => { s.showTables = true; show(); } }, h('span', { class: 'sub-label' }, `All ${tables.length} tables`)));
    }
  }
  if (audit) {
    list.append(h('div', { class: 'sub-group' }, 'Audit'));
    list.append(item(audit, 'audit log', count(audit.messages)));
  }
  if (groups.length) {
    list.append(h('div', { class: 'sub-group' }, 'Consumer groups'));
    groups.forEach((g) => list.append(h('button', { type: 'button', class: 'sub-item st-group-item', onclick: () => groupDrawer(g.name) },
      h('span', { class: `fn-dot ${g.members ? 'ok' : 'off'}`, title: g.members ? `${plural(g.members, 'member')} reading` : 'No one reading now' }),
      h('span', { class: 'sub-label' }, g.name),
      h('span', { class: `sub-meta${g.lag ? ' st-lag' : ''}`, title: g.lag ? `${g.lag.toLocaleString('en-NZ')} messages not read yet` : 'All caught up' }, g.lag ? count(g.lag) : 'caught up'))));
  }

  const page = h('div', { class: 'page fn-page st-page' });
  content.append(page);
  if (!s.topic) {
    page.append(h('header', { class: 'page-head' }, h('div', null, h('h1', null, 'Streams'))),
      empty('No topics yet', 'A topic is a log of messages kept in order, read by any number of consumers at their own pace, the way Kafka works. Agents publish with a grant on topic:<name>, and their messages can wait for your approval. Kafka clients connect too.',
        manage ? btn('New topic', { kind: 'primary', icon: 'plus', onclick: () => topicDrawer() }) : null),
      connectCard(null, info));
    return;
  }

  const tr = await api('GET', P(`/streams/topics/${enc(s.topic)}`));
  if (!current()) return;
  if (!tr.ok) { page.append(empty('Something went wrong', tr.data?.message || 'Could not load the topic.')); return; }
  const t = tr.data;
  const isTopic = t.kind === 'topic';

  const actions = h('div', { class: 'page-actions' });
  const chain = h('span');
  if (isTopic && t.canPublish) {
    actions.append(btn(t.needsApproval ? 'Propose a message' : 'Publish', { kind: 'primary', icon: 'paper-plane-tilt', small: true, onclick: () => publishDrawer(t, () => load()) }));
  }
  if (isTopic) {
    actions.append(btn('Check chain', { small: true, icon: 'shield-check', title: 'Re-hash every message and check each links to the one before', onclick: async (e) => {
      const b = e.currentTarget;
      b.disabled = true;
      const r = await api('GET', P(`/streams/topics/${enc(t.name)}/verify`));
      b.disabled = false;
      if (!r.ok) { toast(r.data?.message || 'Could not check it.'); return; }
      const bad = r.data.partitions.find((x) => !x.valid);
      chain.replaceChildren(bad
        ? pill(`broken in P${bad.partition} at ${bad.brokenAt ?? 'the end'}`, 'bad')
        : pill(`${count(r.data.messages)} messages intact`, 'ok'));
      if (bad) toast(`Partition ${bad.partition}: ${bad.problem}`);
    } }));
  }
  if (isTopic && manage) {
    actions.append(btn('Settings', { small: true, icon: 'gear-six', onclick: () => topicDrawer(t) }),
      btn('Delete', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, `Delete ${t.name} and its messages`, async () => {
        const r = await api('DELETE', P(`/streams/topics/${enc(t.name)}`));
        toast(r.ok ? `Deleted ${t.name}.` : r.data?.message || 'Could not delete it.');
        s.topic = null;
        show();
      }) }));
  }

  const what = isTopic ? 'Topic' : t.kind === 'table' ? 'Table changes' : 'Audit log';
  page.append(h('header', { class: 'page-head fn-head' },
    h('div', null,
      h('div', { class: 'schema-eyebrow' }, icon('waves', 14), h('span', null, what), chain),
      h('h1', { class: 'mono' }, t.name),
      h('p', { class: 'hint' }, t.description || (isTopic ? `Made ${ago(t.createdAt)} by ${t.createdBy}.` : ''),
        isTopic && t.needsApproval ? ' Your messages here wait for approval.' : '')),
    actions));

  page.append(h('div', { class: 'st-tiles' },
    stTile('Messages kept', count(t.messages), isTopic ? 'across every partition' : t.kind === 'table' ? 'one per row change' : 'one per change'),
    stTile('Partitions', String(t.partitions), isTopic ? 'a key always lands in the same one' : 'in commit order'),
    stTile('Kept for', retentionText(t), t.retentionMessages ? `at most ${count(t.retentionMessages)} a partition` : null),
    stTile('Last message', t.lastAt ? ago(t.lastAt) : isTopic ? 'none yet' : '—', null)));

  if (isTopic && t.partitionHeads?.length) {
    const most = Math.max(1, ...t.partitionHeads.map((x) => x.messages));
    page.append(h('section', { class: 'st-parts lacquer', 'aria-label': 'Partitions' }, t.partitionHeads.map((x) => {
      const fill = h('i');
      fill.style.width = `${Math.max(x.messages ? 2 : 0, (x.messages / most) * 100)}%`;
      return h('div', { class: 'st-part', title: x.end ? `Offsets ${x.start} to ${x.end - 1}. Head ${x.head?.slice(0, 16)}…` : 'Empty' },
        h('span', { class: 'st-part-n mono' }, `P${x.partition}`),
        h('span', { class: 'st-part-bar' }, fill),
        h('span', { class: 'st-part-num mono' }, count(x.messages)),
        h('span', { class: 'hint mono st-part-off' }, x.end > x.start ? `${x.start}–${x.end - 1}` : 'empty'));
    })));
  }

  // The messages: newest or oldest first, one partition or all, and live.
  const rows = h('div', { class: 'st-rows' }, h('div', { class: 'hint st-none' }, 'Loading…'));
  const bar = h('div', { class: 'st-bar' });
  let next = {};
  let liveRun = 0;
  function drawBar() {
    const parts = t.partitions > 1
      ? seg([{ value: 'all', label: 'All' }, ...Array.from({ length: Math.min(t.partitions, 16) }, (_, i) => ({ value: String(i), label: `P${i}` }))],
        s.partition, (v) => { s.partition = v; drawBar(); load(); }, 'Partition')
      : null;
    const order = seg([{ value: 'newest', label: 'Newest' }, { value: 'oldest', label: 'Oldest' }], s.order, (v) => { s.order = v; if (v === 'oldest') s.live = false; drawBar(); load(); }, 'Order');
    const live = btn(s.live ? 'Live' : 'Go live', {
      small: true, icon: s.live ? 'pause' : 'play', kind: s.live ? 'primary' : '',
      title: s.live ? 'New messages appear as they arrive. Click to pause.' : 'Show new messages as they arrive',
      onclick: () => { s.live = !s.live; drawBar(); if (s.live) startLive(); else liveRun++; },
    });
    if (s.live) live.classList.add('st-live');
    bar.replaceChildren(...[parts, order, h('span', { class: 'spacer' }), live].filter(Boolean));
  }

  async function load() {
    liveRun++;
    const q = new URLSearchParams({ limit: '50', from: s.order === 'newest' ? 'tail' : 'earliest' });
    if (s.partition !== 'all') q.set('partition', s.partition);
    const r = await api('GET', P(`/streams/topics/${enc(t.name)}/messages?${q}`));
    if (!current()) return;
    if (!r.ok) { rows.replaceChildren(h('div', { class: 'error-text' }, r.data?.message || 'Could not read the messages.')); return; }
    let msgs = r.data.messages;
    if (s.order === 'newest') msgs = [...msgs].reverse();
    rows.replaceChildren(...(msgs.length ? msgs.map((m) => messageRow(m)) : [h('div', { class: 'hint st-none' }, isTopic ? 'No messages yet.' : 'No changes yet.')]));
    next = r.data.end; // Live picks up from the end of each partition.
    if (s.live) startLive();
  }

  async function startLive() {
    const run = ++liveRun;
    if (s.order !== 'newest') { s.order = 'newest'; drawBar(); }
    while (s.live && run === liveRun && current()) {
      const q = new URLSearchParams({ limit: '100', wait: '15000', offsets: Object.entries(next).map(([p, o]) => `${p}:${o}`).join(',') });
      if (s.partition !== 'all') q.set('partition', s.partition);
      const r = await api('GET', P(`/streams/topics/${enc(t.name)}/messages?${q}`)).catch(() => null);
      if (run !== liveRun || !current()) return;
      if (!r?.ok) { await new Promise((res) => setTimeout(res, 2000)); continue; }
      next = { ...next, ...r.data.next };
      if (r.data.messages.length) {
        rows.querySelector('.st-none')?.remove();
        for (const m of r.data.messages) rows.prepend(messageRow(m, true));
        while (rows.children.length > 200) rows.lastElementChild.remove();
      }
    }
  }
  state.cleanups.push(() => { liveRun++; });

  page.append(h('section', { class: 'st-browser lacquer' }, bar, h('div', { class: 'st-cols hint' },
    h('span', { title: 'partition:offset' }, 'Offset'), h('span', null, 'Key'), h('span', null, t.kind === 'table' ? 'Change' : 'Value'), h('span', null, 'From'), h('span', null, 'When')), rows));
  drawBar();
  load();

  // Who reads it.
  const readers = groups.filter((g) => g.topics.includes(t.name));
  page.append(h('div', { class: 'section-title' }, 'Consumer groups'),
    readers.length
      ? h('div', { class: 'st-groups' }, readers.map((g) => h('button', { type: 'button', class: 'st-group lacquer', onclick: () => groupDrawer(g.name) },
        h('span', { class: `fn-dot ${g.members ? 'ok' : 'off'}` }),
        h('span', { class: 'mono st-group-name' }, g.name),
        pill(g.kind === 'kafka' ? 'Kafka' : g.kind === 'function' ? 'function' : 'HTTP / MCP', 'neutral'),
        h('span', { class: 'hint' }, g.members ? plural(g.members, 'member') : 'stopped'),
        h('span', { class: 'spacer' }),
        g.lag ? h('span', { class: 'st-lag-text' }, `${count(g.lag)} behind`) : h('span', { class: 'hint' }, 'caught up'))))
      : h('div', { class: 'hint' }, 'No group reads this yet. A group shares the partitions among its consumers and remembers where they got to.'),
    connectCard(t, info));
}

export function messageRow(m, fresh) {
  let preview;
  if (m.format === 'json' && m.value && typeof m.value === 'object' && m.value.op && m.value.table) {
    preview = `${m.value.op} · ${JSON.stringify(m.value.after ?? m.value.before ?? {})}`;
  } else {
    preview = m.format === 'json' ? JSON.stringify(m.value) : m.format === 'text' ? m.value : m.format === 'binary' ? `${Math.floor((m.valueBase64.length * 3) / 4)} bytes, binary` : 'null';
  }
  const body = m.format === 'json' ? JSON.stringify(m.value, null, 2) : m.format === 'binary' ? m.valueBase64 : String(m.value ?? 'null');
  const detail = h('div', { class: 'st-detail', hidden: true },
    h('pre', { class: 'fn-logs mono' }, body),
    m.headers ? h('div', { class: 'chips' }, Object.entries(m.headers).map(([k, v]) => h('span', { class: 'chip static mono' }, `${k}: ${v}`))) : null,
    h('div', { class: 'hint mono st-hash' }, `${fmtTime(m.at)} · ${m.producer?.name || ''} · hash ${m.hash || ''}`));
  return h('div', { class: `st-row${fresh ? ' fresh' : ''}` },
    h('button', {
      type: 'button', class: 'st-row-head', 'aria-expanded': 'false',
      onclick: (e) => { detail.hidden = !detail.hidden; e.currentTarget.setAttribute('aria-expanded', String(!detail.hidden)); },
    },
    h('span', { class: 'mono st-off' }, `${m.partition}:${m.offset}`),
    h('span', { class: 'mono st-key', title: m.key ?? '' }, m.key ?? '—'),
    h('span', { class: 'mono st-val', title: preview }, preview),
    h('span', { class: 'st-who', title: m.producer?.name || '' }, m.producer?.name || ''),
    h('span', { class: 'hint st-when' }, ago(m.at))),
    detail);
}

/** How to publish and read: over HTTP, as a Kafka client, from a function, or as an agent. */
export function connectCard(t, info) {
  const s = state.streams;
  s.connect = s.connect || 'http';
  const name = t ? t.name : 'orders.events';
  const base = `${location.origin}/v1/projects/${state.me.project.id}/streams`;
  const k = info?.kafka;
  const body = h('div', { class: 'st-connect-body' });
  const tabs = h('div');
  const draw = () => {
    tabs.replaceChildren(seg([{ value: 'http', label: 'HTTP' }, { value: 'kafka', label: 'Kafka clients' }, { value: 'function', label: 'Functions' }, { value: 'agent', label: 'Agents (MCP)' }],
      s.connect, (v) => { s.connect = v; draw(); }, 'How to connect'));
    if (s.connect === 'http') {
      body.replaceChildren(...[
        !t || t.kind === 'topic' ? codeBlock(`curl -X POST ${base}/topics/${name}/messages \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" -H "Content-Type: application/json" \\\n  -d '{"key": "order-42", "value": {"status": "paid"}}'`, 'Publish') : null,
        codeBlock(`curl -X POST ${base}/groups/my-workers/poll \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" -H "Content-Type: application/json" \\\n  -d '{"topics": ["${name}"], "member": "worker-1", "waitMs": 20000}'`, 'Read as a group (each poll commits the one before)'),
        h('p', { class: 'hint' }, 'Workers polling with the same group share the partitions. One that stops polling loses its partitions to the others when its session ends (30 s), and they carry on from its last commit.'),
      ].filter(Boolean));
    } else if (s.connect === 'kafka') {
      body.replaceChildren(...(k?.enabled
        ? [codeBlock(`bootstrap.servers=${k.bootstrap}\nsecurity.protocol=${k.security}\nsasl.mechanism=PLAIN\nsasl.username=${k.username}\nsasl.password=<a project key>`, 'Client settings'),
          codeBlock(`kcat -b ${k.bootstrap} -X security.protocol=${k.security} -X sasl.mechanisms=PLAIN \\\n  -X sasl.username=${k.username} -X sasl.password=$ANCHORBASE_KEY -C -t ${name} -o beginning`, 'Try it with kcat'),
          h('p', { class: 'hint' }, `Any Kafka client works: Java, Go, Python, .NET, Kafka Connect. The key decides what it may read and publish, as everywhere else.${k.security === 'SASL_PLAINTEXT' ? ' This listener has no TLS: keep it on a private network, or give it a certificate.' : ''}`)]
        : [h('p', { class: 'hint' }, 'The Kafka listener is off on this server. Turn it on with Anchorbase:Streams:Kafka:Enabled (as an environment variable: Anchorbase__Streams__Kafka__Enabled=true) and set AdvertisedHost to the name clients reach it by. Any Kafka client then connects with a project key as its password.')]));
    } else if (s.connect === 'function') {
      body.replaceChildren(codeBlock(`// In Edge functions, set "Runs on topic" to ${name}. Each batch of new messages runs it once;\n// if it throws, the same messages come again.\nexport default async (req) => {\n  const { messages } = await req.json();\n  for (const m of messages) {\n    await streams.publish('orders.audited', { seen: m.value }, { key: m.key });\n  }\n};`, 'A function that runs on new messages'));
    } else {
      body.replaceChildren(h('p', { class: 'hint' }, 'Agents connected over MCP have list_topics, publish_message, read_topic and consume. consume remembers where the agent got to, so each call returns only what is new. Give the agent a grant on topic:<name>; with approval on, what it publishes waits in Approvals.'));
    }
  };
  draw();
  return h('section', { class: 'st-connect lacquer' }, h('h3', null, icon('plugs', 18), 'Connect'), tabs, body);
}

export function topicDrawer(t) {
  const editing = !!t;
  drawer(editing ? `Settings: ${t.name}` : 'New topic', editing ? 'Partitions can be added, never removed.' : 'A log of messages, kept in order per key. Agents need a grant on topic:<name> to use it.', ({ body, foot, close }) => {
    const name = h('input', { id: 'tp-name', type: 'text', placeholder: 'orders.events', autocomplete: 'off', spellcheck: 'false', value: t?.name || '', disabled: editing });
    const parts = h('input', { id: 'tp-parts', type: 'number', min: String(t?.partitions || 1), max: '256', value: String(t?.partitions || 3) });
    let keep = String(t ? (t.retentionHours ?? 0) : 168);
    const custom = h('input', { id: 'tp-hours', type: 'number', min: '0', value: keep, oninput: () => { keep = custom.value; drawKeep(); } });
    const keepSeg = h('div');
    function drawKeep() { keepSeg.replaceChildren(seg(RETENTION_CHOICES, keep, (v) => { keep = v; custom.value = v; drawKeep(); }, 'Keep messages for')); }
    drawKeep();
    const most = h('input', { id: 'tp-most', type: 'number', min: '0', placeholder: 'No limit', value: t?.retentionMessages ? String(t.retentionMessages) : '' });
    const desc = h('input', { id: 'tp-desc', type: 'text', placeholder: 'What goes on it', value: t?.description || '' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const save = btn(editing ? 'Save' : 'Create topic', { kind: 'primary', icon: editing ? 'check' : 'plus', onclick: async () => {
      save.disabled = true;
      error.textContent = '';
      const payload = { partitions: Number(parts.value) || 1, retentionHours: Number(keep) || 0, retentionMessages: Number(most.value) || 0, description: desc.value.trim() };
      const r = editing ? await api('PATCH', P(`/streams/topics/${enc(t.name)}`), payload) : await api('POST', P('/streams/topics'), { name: name.value.trim(), ...payload });
      if (!r.ok) { error.textContent = r.data?.message || 'Could not save it.'; save.disabled = false; return; }
      close();
      toast(editing ? 'Saved.' : `Created ${r.data.name}.`);
      state.streams = { ...(state.streams || {}), topic: r.data.name };
      go('streams');
    } });
    body.append(
      field('Name', name, 'Letters, digits, ".", "_" and "-". Kafka clients use the same name.', 'tp-name'),
      field('Partitions', parts, 'More partitions let more consumers share the work. Messages with the same key stay in one partition, in order.', 'tp-parts'),
      h('div', { class: 'group' }, h('div', { class: 'field' }, 'Keep messages for'), keepSeg,
        h('div', { class: 'fn-two st-keep' }, field('Hours (0 = for ever)', custom, null, 'tp-hours'), field('At most, per partition', most, 'The oldest go first.', 'tp-most'))),
      field('Description', desc, null, 'tp-desc'), error);
    foot.append(btn('Cancel', { onclick: close }), save);
  });
}

export function publishDrawer(t, after) {
  drawer(t.needsApproval ? `Propose a message to ${t.name}` : `Publish to ${t.name}`,
    t.needsApproval ? 'It waits in Approvals until someone approves it.' : 'Appended now, after the messages already there.', ({ body, foot, close }) => {
      const key = h('input', { id: 'pm-key', type: 'text', placeholder: 'order-42 (optional: picks the partition)', autocomplete: 'off', spellcheck: 'false' });
      let value = '{\n  "status": "paid"\n}';
      const editor = codeEditor(value, (x) => [document.createTextNode(x + '\n')], 'Message value', (v) => { value = v; });
      editor.classList.add('fn-body');
      const headers = h('input', { id: 'pm-headers', type: 'text', placeholder: 'source=studio, trace=abc', spellcheck: 'false' });
      const reason = h('input', { id: 'pm-reason', type: 'text', placeholder: 'Why (shown to whoever approves it)' });
      const error = h('div', { class: 'error-text', role: 'alert' });
      const send = btn(t.needsApproval ? 'Propose' : 'Publish', { kind: 'primary', icon: 'paper-plane-tilt', onclick: async () => {
        send.disabled = true;
        error.textContent = '';
        let v;
        try { v = JSON.parse(value); } catch { v = value; } // Not JSON: sent as text.
        const pairs = Object.fromEntries(headers.value.split(',').map((x) => x.split('=').map((y) => y.trim())).filter(([a, b]) => a && b !== undefined));
        const r = await api('POST', P(`/streams/topics/${enc(t.name)}/messages`), {
          key: key.value.trim() || undefined, value: v, headers: Object.keys(pairs).length ? pairs : undefined, reason: reason.value.trim() || undefined,
        });
        if (!r.ok) { error.textContent = r.data?.message || 'It was not published.'; send.disabled = false; return; }
        close();
        if (r.data.status === 'published') toast(`Published to partition ${r.data.offsets[0].partition}, offset ${r.data.offsets[0].offset}.`);
        else toast('Waiting for approval.', { label: 'Open Approvals', onclick: () => go('approvals') });
        after?.();
      } });
      body.append(field('Key', key, 'Messages with the same key stay in order, in one partition.', 'pm-key'),
        h('div', { class: 'group' }, h('div', { class: 'field' }, 'Value'), editor, h('div', { class: 'hint field-hint' }, 'JSON, or any text.')),
        field('Headers', headers, 'name=value pairs, separated by commas.', 'pm-headers'),
        t.needsApproval ? field('Reason', reason, null, 'pm-reason') : null, error);
      foot.append(btn('Cancel', { onclick: close }), send);
    });
}

export async function groupDrawer(name) {
  const r = await api('GET', P(`/streams/groups/${enc(name)}`));
  if (!r.ok) { toast(r.data?.message || 'Could not load the group.'); return; }
  const g = r.data;
  const kind = g.kind === 'kafka' ? 'Kafka clients' : g.kind === 'function' ? 'A function' : 'Read over HTTP or MCP';
  drawer(name, `${kind} · started by ${g.owner} · ${g.lag ? `${count(g.lag)} messages behind` : 'caught up'}`, ({ body, foot, close }) => {
    body.append(h('div', { class: 'section-title' }, 'Members'),
      g.memberList?.length
        ? h('div', { class: 'stack' }, g.memberList.map((m) => h('div', { class: 'index-row' },
          h('div', null, h('div', { class: 'mono' }, m.name || m.id), h('div', { class: 'hint' }, `${m.topics.join(', ') || 'no topics'} · seen ${ago(m.lastSeen)}`)),
          pill(m.alive ? 'reading' : 'gone', m.alive ? 'ok' : 'neutral'))))
        : h('div', { class: 'hint' }, 'No members.'),
      h('div', { class: 'section-title' }, 'Where it got to'),
      h('div', { class: 'table-wrap' }, h('table', { class: 'st-cursors' },
        h('thead', null, h('tr', null, h('th', null, 'Topic'), h('th', null, 'Partition'), h('th', null, 'Committed'), h('th', null, 'End'), h('th', null, 'Behind'), h('th', null, 'Read by'))),
        h('tbody', null, (g.cursors || []).map((c) => h('tr', null,
          h('td', { class: 'mono' }, c.topic), h('td', { class: 'mono' }, String(c.partition)), h('td', { class: 'mono' }, String(c.committed)),
          h('td', { class: 'mono' }, String(c.end)), h('td', { class: c.lag ? 'st-lag-text' : 'hint' }, c.lag ? count(c.lag) : '0'),
          h('td', { class: 'mono hint' }, c.owner ? shortId(c.owner) : '—')))))));

    const topics = [...new Set((g.cursors || []).map((c) => c.topic))];
    if (topics.length && g.kind !== 'kafka') {
      const error = h('div', { class: 'error-text', role: 'alert' });
      const reset = (to) => async () => {
        error.textContent = '';
        for (const topic of topics) {
          const x = await api('POST', P(`/streams/groups/${enc(name)}/reset`), { topic, to, force: true });
          if (!x.ok) { error.textContent = x.data?.message || 'Could not move it.'; return; }
        }
        close();
        toast(to === 'earliest' ? `${name} will read everything again.` : `${name} skips to the end.`);
        show();
      };
      body.append(h('div', { class: 'section-title' }, 'Replay or skip'),
        h('p', { class: 'hint' }, 'Moves the group back to the oldest message kept, or on to the end. Members running now start again from there.'),
        h('div', { class: 'row-gap' }, btn('Replay from the start', { small: true, icon: 'arrow-counter-clockwise', onclick: reset('earliest') }), btn('Skip to the end', { small: true, onclick: reset('latest') })), error);
    } else if (g.kind === 'kafka') {
      body.append(h('p', { class: 'hint' }, 'Kafka clients move their own group: stop them, then use kafka-consumer-groups --reset-offsets, or seek in the client.'));
    }
    if (access().manage) {
      const holder = h('span');
      holder.append(btn('Delete group', { kind: 'danger', small: true, onclick: () => confirmInline(holder, `Delete ${name}`, async () => {
        const x = await api('DELETE', P(`/streams/groups/${enc(name)}`));
        toast(x.ok ? `Deleted ${name}.` : x.data?.message || 'Could not delete it.');
        close();
        show();
      }) }));
      foot.append(holder);
    }
  }, true);
}
