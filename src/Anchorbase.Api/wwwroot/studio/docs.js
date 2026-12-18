import { P, api, codeBlock, h, state } from './core.js';
import { show, split, subItem } from './projects.js';

// ---------------------------------------------------------------- API docs

export async function viewDocs(main, current) {
  const res = await api('GET', P('/collections'));
  if (!current()) return;
  const collections = res.data || [];
  const topic = state.docs.topic;
  const { list, content } = split(main, 'API docs');

  const topics = [
    { id: 'intro', label: 'Introduction' },
    { id: 'auth', label: 'Keys and access' },
    ...collections.map((c) => ({ id: `t:${c.name}`, label: c.name, group: 'Tables' })),
    { id: 'storage', label: 'Storage', group: 'Platform' },
    { id: 'realtime', label: 'Realtime', group: 'Platform' },
    { id: 'sync', label: 'Offline sync', group: 'Platform' },
    { id: 'graphql', label: 'GraphQL', group: 'Platform' },
    { id: 'mcp', label: 'MCP', group: 'Agents' },
    { id: 'a2a', label: 'Agent2Agent', group: 'Agents' },
  ];
  let group = null;
  for (const t of topics) {
    if (t.group && t.group !== group) { list.append(h('div', { class: 'sub-group' }, t.group)); group = t.group; }
    list.append(subItem(t.label, t.id === topic, () => { state.docs.topic = t.id; show(); }));
  }

  const base = `${location.origin}${P('')}`;
  const doc = h('div', { class: 'page docs' });
  content.append(doc);
  const H = (title, text) => [h('h1', null, title), text ? h('p', { class: 'lead' }, text) : null];
  const sec = (title, text, ...code) => h('section', null, h('h2', null, title), text ? h('p', null, text) : null, code);

  if (topic === 'intro') {
    doc.append(...H('Introduction', 'Every project gets a REST API, a realtime stream, file storage and two agent front doors (MCP and A2A), all behind the same keys, grants and approval gate.'),
      sec('Base URL', null, codeBlock(base)),
      sec('Your first request', 'Send a key in the Authorization header.', codeBlock(`curl "${base}/collections" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
      sec('How writes work', 'Owner keys write directly. Agent keys write directly only where their grant allows it; otherwise the write becomes a proposal that waits for an owner to approve it, and the API answers 202 with the proposal. Every write lands in the hash-chained audit log.'));
  } else if (topic === 'auth') {
    doc.append(...H('Keys and access', 'Owner keys can do everything. Agent keys carry grants per table, bucket or connected agent.'),
      sec('Grants', 'A grant names a target and what the key may do there. Targets: a table name, "bucket:<name>", "topic:<name>" (stream topics; read consumes, write publishes), "agent:<name>", or "*" for everything.',
        codeBlock(JSON.stringify({ name: 'intake agent', kind: 'agent', grants: [
          { collection: 'invoices', read: true, write: true, requireApproval: true },
          { collection: 'bucket:site-photos', read: true, write: true, requireApproval: false },
          { collection: 'agent:comparables-finder', write: true, requireApproval: true },
        ] }, null, 2), 'POST /keys')),
      sec('Errors', null, codeBlock('401 no key or unknown key\n403 the key may not do this\n404 not found (or not this key\'s project)\n409 version conflict: you changed an old version\n421 the project lives in another region\n422 the data does not match the table')));
  } else if (topic.startsWith('t:')) {
    const c = collections.find((x) => x.name === topic.slice(2));
    if (!c) { state.docs.topic = 'intro'; show(); return; }
    const sample = Object.fromEntries(c.fields.filter((f) => f.required).map((f) => [f.name,
      f.values?.[0] ?? { string: 'text', number: 1.5, integer: 1, boolean: true, date: '2026-12-09', datetime: '2026-12-09T10:00:00Z', json: {} }[f.type]]));
    const url = `${base}/collections/${c.name}/records`;
    doc.append(...H(c.name, c.description || 'A table in this project.'),
      h('div', { class: 'card' }, h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'Column'), h('th', null, 'Type'), h('th', null, 'Required'), h('th', null, 'Notes'))),
        h('tbody', null, c.fields.map((f) => h('tr', null, h('td', { class: 'mono' }, f.name), h('td', null, f.type),
          h('td', null, f.required ? 'yes' : ''), h('td', { class: 'hint' }, [f.values ? `One of: ${f.values.join(', ')}` : null, f.description].filter(Boolean).join('. '))))))),
      sec('Read rows', 'Filters, sorting and paging use the same syntax as Supabase (PostgREST): eq, neq, gt, gte, lt, lte, in, is, like, ilike, not. and or=(…). Send "Prefer: count=exact" for the total in Content-Range.',
        codeBlock(`curl "${url}?limit=50" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`, 'Newest 50'),
        codeBlock(`curl "${url}?${c.fields[0]?.name || 'field'}=eq.value&order=_updated_at.desc&limit=20&offset=40&select=${c.fields.slice(0, 3).map((f) => f.name).join(',')}" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" -H "Prefer: count=exact"`, 'Filter, sort, page, select')),
      sec('Read one row', 'Add ?asOf=<seq> to see it as it was at an earlier point in the audit log.', codeBlock(`curl "${url}/<id>" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
      sec('Insert a row', null, codeBlock(`curl -X POST "${url}" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '${JSON.stringify({ data: sample, reason: 'Why this change' })}'`)),
      sec('Update a row', 'Send only the columns that change, with the version you read. A stale version gets 409 and the current row.',
        codeBlock(`curl -X PATCH "${url}/<id>" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"data": {...}, "baseVersion": 3, "reason": "Why"}'`)),
      sec('Delete a row', null, codeBlock(`curl -X DELETE "${url}/<id>?baseVersion=3" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
      sec('From JavaScript', null, codeBlock(`const res = await fetch("${url}", {\n  headers: { Authorization: \`Bearer \${key}\` },\n});\nconst rows = await res.json();`)));
  } else if (topic === 'storage') {
    doc.append(...H('Storage', 'Buckets of files, kept in this project\'s region. Uploads and deletes are audited with each file\'s SHA-256.'),
      sec('Upload', 'PUT the raw bytes. The path can include folders.', codeBlock(`curl -X PUT "${base}/buckets/<bucket>/files/reports/site.pdf" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/pdf" \\\n  --data-binary @site.pdf`)),
      sec('Download', null, codeBlock(`curl "${base}/buckets/<bucket>/files/reports/site.pdf" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" -o site.pdf`)),
      sec('Signed link', 'A link anyone can open until it expires (up to 7 days).', codeBlock(`curl -X POST "${base}/buckets/<bucket>/sign" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"path": "reports/site.pdf", "expiresIn": 3600}'`)),
      sec('Public buckets', 'Files in a public bucket are served without a key.', codeBlock(`${location.origin}/storage/v1/public/${state.me.project.id}/<bucket>/<path>`)));
  } else if (topic === 'realtime') {
    doc.append(...H('Realtime', 'One server-sent-events stream per client: row changes the key may read, broadcast messages and presence.'),
      sec('Subscribe', 'Pass since=<seq> to replay from a point; otherwise you get changes from now on.', codeBlock(`curl -N "${base}/realtime?channels=room-1&collections=<table>" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
      sec('Events', null, codeBlock('event: change     a row was created, updated or deleted (the row, with its version and seq)\nevent: broadcast  a message sent to a channel you joined\nevent: presence   someone joined or left a channel you joined, with the member list\nevent: ready      connected; carries your cursor')),
      sec('Broadcast', null, codeBlock(`curl -X POST "${base}/realtime/broadcast" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"channel": "room-1", "event": "cursor-moved", "payload": {"x": 10}}'`)));
  } else if (topic === 'sync') {
    doc.append(...H('Offline sync', 'Clients keep a cursor, pull every change after it (deletes included), and push their own changes with the version each was based on.'),
      sec('Pull', null, codeBlock(`curl "${base}/sync/pull?since=0" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`)),
      sec('Push', 'Each change comes back applied, pending approval, or a conflict with the server\'s copy.', codeBlock(`curl -X POST "${base}/sync/push" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"changes": [{"collection": "<table>", "operation": "update", "id": "<id>", "baseVersion": 2, "data": {...}}]}'`)));
  } else if (topic === 'graphql') {
    doc.append(...H('GraphQL', 'Every project has a GraphQL API built from its tables, in the same shape as Supabase\'s pg_graphql. It honours each key\'s grants, and writes that need approval come back as proposals.'),
      sec('Endpoint', 'POST a query with a project key. Signed-in people can use the project path.', codeBlock(`${location.origin}/graphql/v1\n${location.origin}${P('/graphql')}`)),
      sec('Queries', 'Each table has <table>Collection with first, after, offset, filter and orderBy, returning edges, pageInfo and totalCount; and a lookup by id.',
        codeBlock('{\n  invoicesCollection(\n    first: 20\n    filter: { currency: { eq: "NZD" }, amount: { gte: 5000 }, or: [{ status: { eq: "sent" } }, { status: { eq: "overdue" } }] }\n    orderBy: [{ amount: DescNullsLast }]\n  ) {\n    totalCount\n    edges { cursor node { id number amount } }\n    pageInfo { hasNextPage endCursor }\n  }\n}')),
      sec('References', 'A field that links to another table gets the row it points at (customer_id → customer), and that table gets a collection back (ordersCollection).',
        codeBlock('{\n  ordersCollection(first: 5) {\n    edges { node { id total customer { id full_name } } }\n  }\n}')),
      sec('Mutations', 'insertInto<Table>Collection, update<Table>Collection and deleteFrom<Table>Collection. Each is all or nothing; update and delete change at most atMost rows (default 1).',
        codeBlock('mutation {\n  updateInvoicesCollection(set: { status: "paid" }, filter: { id: { eq: "INV-1042" } }) {\n    affectedCount\n    records { id status _version }\n    proposals { id status }\n  }\n}')),
      sec('Every row also has', null, codeBlock('id, _version, _seq, _updated_at, _updated_by')));
  } else if (topic === 'mcp') {
    doc.append(...H('MCP', 'Connect Claude or any MCP client as an agent. The key decides what the agent may do.'),
      sec('Claude Code', null, codeBlock(`claude mcp add --transport http anchorbase ${location.origin}/mcp \\\n  --header "Authorization: Bearer $AGENT_KEY"`)),
      sec('Tools', 'list_collections, query_records, get_record, get_record_history, submit_change, list_my_proposals, list_agents, hand_off, get_handoff. There is no approve tool: approving needs a person.'));
  } else if (topic === 'a2a') {
    doc.append(...H('Agent2Agent', 'This project is an A2A agent. Other agents discover it from its card and send tasks over JSON-RPC.'),
      sec('Agent card', null, codeBlock(`${location.origin}/a2a/${state.me.project.id}/.well-known/agent-card.json`)),
      sec('Send a task', 'One skill per task, as a data part. Writes that need approval come back in state auth-required; poll tasks/get for the decision.',
        codeBlock(`curl -X POST "${location.origin}/a2a/${state.me.project.id}" \\\n  -H "Authorization: Bearer $AGENT_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '${JSON.stringify({ jsonrpc: '2.0', id: 1, method: 'message/send', params: { message: { kind: 'message', role: 'user', messageId: 'm1', parts: [{ kind: 'data', data: { skill: 'query_records', input: { collection: '<table>' } } }] } } })}'`)),
      sec('Methods', null, codeBlock('message/send   run a skill; returns a task\ntasks/get      the task now (and the decision, once a person has made it)\ntasks/cancel   withdraw a task that is waiting for approval')),
      sec('Handing work to other agents', 'Connect agents on the Agents page. An agent here calls the hand_off tool (MCP) or POST /handoffs; it waits for your approval unless you turned that off.'));
  }
}
