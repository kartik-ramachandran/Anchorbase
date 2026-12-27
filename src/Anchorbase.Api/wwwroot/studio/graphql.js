import { P, authHeaders, enc, state } from './core.js';
import { canWrite } from './shell.js';

// ---------------------------------------------------------------- GraphQL

export const GRAPHQL_INTROSPECTION = `query { __schema { queryType { fields { name description args { name type { kind name ofType { kind name ofType { kind name ofType { kind name } } } } } type { kind name ofType { kind name } } } }
    mutationType { fields { name description args { name type { kind name ofType { kind name ofType { kind name ofType { kind name } } } } } } } } }`;

export function typeName(t) {
  if (!t) return '';
  if (t.kind === 'NON_NULL') return `${typeName(t.ofType)}!`;
  if (t.kind === 'LIST') return `[${typeName(t.ofType)}]`;
  return t.name;
}

export async function runGraphQL(query, variables) {
  const res = await fetch(P('/graphql'), {
    method: 'POST',
    headers: { ...authHeaders(), 'Content-Type': 'application/json' },
    body: JSON.stringify({ query, variables }),
  });
  if (res.status === 401 && state.session) { location.href = `/login?next=${enc('/app#graphql')}`; throw new Error('unauthorized'); }
  return res.json();
}

/** Whether a query is a subscription (it then runs over a WebSocket, not a POST). */
export const isSubscription = (query) => /^\s*(#[^\n]*\n\s*)*subscription\b/.test(query);

/**
 * Runs a subscription over a WebSocket (the graphql-transport-ws protocol). onMessage gets each next, error and
 * complete message, then { type: 'closed', code, reason } when the socket closes. Returns a function that stops it.
 */
export function subscribeGraphQL(query, variables, onMessage) {
  const url = `${location.protocol === 'https:' ? 'wss' : 'ws'}://${location.host}${P('/graphql')}`;
  const ws = new WebSocket(url, 'graphql-transport-ws');
  const send = (m) => { if (ws.readyState === WebSocket.OPEN) ws.send(JSON.stringify(m)); };
  // A browser cannot set headers on a WebSocket: a key goes in connection_init; a signed-in session rides on its cookie.
  ws.onopen = () => send({ type: 'connection_init', payload: state.session ? {} : { Authorization: `Bearer ${state.key}` } });
  ws.onmessage = (e) => {
    const m = JSON.parse(e.data);
    if (m.type === 'connection_ack') send({ id: 'studio', type: 'subscribe', payload: { query, variables } });
    else if (m.type === 'ping') send({ type: 'pong' });
    else if (m.type === 'next' || m.type === 'error' || m.type === 'complete') onMessage(m);
  };
  ws.onclose = (e) => onMessage({ type: 'closed', code: e.code, reason: e.reason });
  return () => {
    send({ id: 'studio', type: 'complete' });
    ws.close(1000);
  };
}

/** Example queries from the project's own tables, so the first click shows something real. */
export function graphqlExamples(collections) {
  const t = collections[0];
  if (!t) return [{ label: 'Schema', query: '{ __schema { queryType { name } } }' }];
  const g = t.name.replace('.', '_');
  const type = g.split('_').map((p) => p[0].toUpperCase() + p.slice(1)).join('');
  const fields = t.fields.filter((f) => f.type !== 'json' && f.name !== 'id').slice(0, 4).map((f) => f.name);
  const text = t.fields.find((f) => f.type === 'string' && !f.values && f.name !== 'id');
  const num = t.fields.find((f) => f.type === 'integer' || f.type === 'number');
  const ref = collections.flatMap((c) => c.fields.filter((f) => f.references).map((f) => ({ c, f })))[0];
  const examples = [
    { label: 'First rows', query: `{\n  ${g}Collection(first: 10) {\n    totalCount\n    edges {\n      node {\n        id\n        ${fields.join('\n        ')}\n      }\n    }\n    pageInfo { hasNextPage endCursor }\n  }\n}` },
    {
      label: 'Totals',
      query: `{\n  ${g}Collection {\n    aggregate {\n      count${num ? `\n      sum { ${num.name} }\n      avg { ${num.name} }\n      min { ${num.name} }\n      max { ${num.name} }` : ''}\n    }\n  }\n}`,
    },
    { label: 'Live changes', query: `subscription {\n  ${g}Changes {\n    operation\n    id\n    record {\n      id\n      ${fields.slice(0, 3).join('\n      ')}\n    }\n  }\n}` },
    {
      label: 'Filter and sort',
      query: `{\n  ${g}Collection(\n    first: 20\n    filter: { ${[text && `${text.name}: { ilike: "%a%" }`, num && `${num.name}: { gt: 0 }`].filter(Boolean).join(', ') || 'id: { startsWith: "" }'} }\n    orderBy: [{ ${num ? num.name : '_updated_at'}: DescNullsLast }]\n  ) {\n    edges { node { id ${fields.slice(0, 3).join(' ')} } }\n  }\n}`,
    },
  ];
  if (ref) {
    const src = ref.c.name.replace('.', '_');
    const link = ref.f.name.endsWith('_id') ? ref.f.name.slice(0, -3) : `${ref.f.name}_ref`;
    examples.push({ label: 'Follow a reference', query: `{\n  ${src}Collection(first: 5) {\n    edges {\n      node {\n        id\n        ${ref.f.name}\n        ${link} { id }\n      }\n    }\n  }\n}` });
  }
  if (canWrite(t.name)) {
    const sample = t.fields.filter((f) => f.required && f.name !== 'id').map((f) => `${f.name}: ${f.type === 'integer' || f.type === 'number' ? '1' : f.type === 'boolean' ? 'true' : `"${f.values?.[0] || (f.type === 'date' ? '2026-12-10' : 'text')}"`}`).join(', ');
    examples.push({ label: 'Insert', query: `mutation {\n  insertInto${type}Collection(objects: [{ ${sample} }]) {\n    affectedCount\n    records { id }\n    proposals { id status }\n  }\n}` });
  }
  return examples;
}
