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
