import { P, ago, api, btn, codeBlock, confirmInline, copyField, copyText, drawer, empty, enc, field, h, icon, iconBtn, pageHead, pill, seg, state, toast, toggle } from './core.js';
import { GRAPHQL_INTROSPECTION, graphqlExamples, isSubscription, runGraphQL, subscribeGraphQL, typeName } from './graphql.js';
import { page, show } from './projects.js';

// ---------------------------------------------------------------- Authentication (the project's own app users)

export async function viewAuth(main, current) {
  const s = state.auth || (state.auth = { tab: 'users', search: '' });
  const [cfgRes, tablesRes] = await Promise.all([api('GET', P('/auth-config')), api('GET', P('/collections'))]);
  if (!current()) return;
  if (!cfgRes.ok) { main.append(h('div', { class: 'page' }, empty('Authentication is not available', cfgRes.data?.message || ''))); return; }
  const { config, callbackUrl, endpoint } = cfgRes.data;
  const tables = tablesRes.ok ? tablesRes.data : [];
  const page = h('div', { class: 'page auth-page' });
  main.append(page);

  const save = async (patch, done) => {
    const r = await api('PUT', P('/auth-config'), patch);
    toast(r.ok ? (done || 'Saved.') : r.data?.message || 'Could not save it.');
    if (r.ok) show();
    return r.ok;
  };

  page.append(h('header', { class: 'page-head' },
    h('div', null,
      h('div', { class: 'schema-eyebrow' }, icon('user-circle-gear', 14), h('span', null, 'Your app’s users')),
      h('h1', null, 'Authentication'),
      h('p', { class: 'hint' }, 'Sign-in for the people who use your app: email and password, magic links, codes by text message, Google, GitHub, Microsoft or any OpenID Connect provider, and authenticator codes. Rules decide which rows each user reads and changes.')),
    h('div', { class: 'auth-switch lacquer' },
      toggle(config.enabled ? 'Sign-in is on' : 'Sign-in is off', config.enabled, (v) => save({ enabled: v }, v ? 'Sign-in for your app is on.' : 'Sign-in for your app is off.'),
        `${config.users.toLocaleString('en-NZ')} ${config.users === 1 ? 'user' : 'users'}`))));

  page.append(seg([
    { value: 'users', label: 'Users' }, { value: 'signin', label: 'Sign-in methods' }, { value: 'rules', label: 'Row rules' }, { value: 'files', label: 'File rules' }, { value: 'connect', label: 'Connect your app' },
  ], s.tab, (v) => { s.tab = v; show(); }, 'Authentication'));
  const body = h('div', { class: 'auth-body' });
  page.append(body);

  if (s.tab === 'users') await authUsers(body, current);
  else if (s.tab === 'signin') authMethods(body, config, callbackUrl, save);
  else if (s.tab === 'rules') authRules(body, config, tables, save);
  else if (s.tab === 'files') await authFiles(body, config, save, current);
  else authConnect(body, config, endpoint);
}

export async function authUsers(body, current) {
  const s = state.auth;
  const search = h('input', { type: 'text', placeholder: 'Search by email, phone or id', value: s.search, 'aria-label': 'Search users',
    onkeydown: (e) => { if (e.key === 'Enter') { s.search = search.value.trim(); show(); } } });
  body.append(h('div', { class: 'auth-tools' }, search, btn('Add user', { kind: 'primary', icon: 'plus', onclick: () => addUserDrawer() })));
  const r = await api('GET', P(`/app-users?limit=200${s.search ? `&search=${enc(s.search)}` : ''}`));
  if (!current()) return;
  const users = r.ok ? r.data : [];
  if (!users.length) {
    body.append(empty(s.search ? 'No one matches' : 'No users yet', s.search ? 'Try another email or number.' : 'People appear here when they sign up in your app, or when you add or invite them.'));
    return;
  }
  const act = (u, patch, done) => async () => {
    const x = await api('PATCH', P(`/app-users/${enc(u.id)}`), patch);
    toast(x.ok ? done : x.data?.message || 'Could not change it.');
    show();
  };
  body.append(h('div', { class: 'auth-users' }, users.map((u) => {
    // Someone who signed up by phone has a stand-in address that never receives mail: show the number instead.
    const name = u.phone && u.email.endsWith('@users.invalid') ? u.phone : u.email;
    const actions = h('div', { class: 'row-gap' },
      u.disabled ? btn('Turn on', { small: true, onclick: act(u, { disabled: false }, `${name} can sign in again.`) })
        : btn('Turn off', { small: true, onclick: act(u, { disabled: true }, `${name} is signed out and cannot sign in.`) }),
      !u.confirmed && name !== u.phone ? btn('Confirm email', { small: true, onclick: act(u, { confirm: true }, 'Confirmed.') }) : null,
      u.mfa ? btn('Remove authenticator', { small: true, onclick: act(u, { resetMfa: true }, 'Authenticator removed.') }) : null,
      btn('Claims', { small: true, onclick: () => claimsDrawer(u) }),
      h('span', { class: 'spacer' }),
      btn('Delete', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, `Delete ${name}`, async () => {
        const x = await api('DELETE', P(`/app-users/${enc(u.id)}`));
        toast(x.ok ? `Deleted ${name}. Rows they own stay.` : x.data?.message || 'Could not delete it.');
        show();
      }) }));
    return h('article', { class: `auth-user${u.disabled ? ' off' : ''}` },
      h('div', { class: 'auth-avatar', 'aria-hidden': 'true' }, name === u.phone ? '#' : u.email.slice(0, 1).toUpperCase()),
      h('div', { class: 'auth-who' },
        h('b', null, name),
        h('span', { class: 'hint mono' }, u.id),
        u.phone && name !== u.phone ? h('span', { class: 'hint mono' }, u.phone) : null,
        h('div', { class: 'auth-tags' },
          u.disabled ? pill('off', 'bad') : null,
          name === u.phone ? null : u.confirmed ? pill('confirmed', 'ok') : pill('not confirmed', 'warn'),
          u.phone ? pill('phone', 'neutral') : null,
          u.mfa ? pill('authenticator', 'neutral') : null,
          ...(u.providers || []).map((p) => pill(p, 'neutral')),
          ...Object.entries(u.claims || {}).slice(0, 4).map(([k, v]) => pill(`${k}: ${typeof v === 'string' ? v : JSON.stringify(v)}`, 'neutral')))),
      h('div', { class: 'auth-when hint' }, `Joined ${ago(u.createdAt)}`, h('br'), u.lastSignInAt ? `Signed in ${ago(u.lastSignInAt)}` : 'Not signed in yet'),
      actions);
  })));
}

export function addUserDrawer() {
  drawer('Add a user', 'Give someone an account in your app: set a password, or send an invitation by email.', ({ body, foot, close }) => {
    const email = h('input', { id: 'au-email', type: 'text', placeholder: 'person@example.com', autocomplete: 'off' });
    const password = h('input', { id: 'au-pass', type: 'password', placeholder: 'Leave empty to send an invitation', autocomplete: 'new-password' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const add = btn('Add', { kind: 'primary', icon: 'plus', onclick: async () => {
      add.disabled = true;
      const invite = !password.value;
      const r = await api('POST', P('/app-users'), { email: email.value.trim(), password: password.value || null, invite });
      if (!r.ok) { error.textContent = r.data?.message || 'Could not add them.'; add.disabled = false; return; }
      close();
      toast(invite ? `Invitation sent to ${r.data.email}.` : `Added ${r.data.email}.`);
      show();
    } });
    body.append(field('Email', email, null, 'au-email'), field('Password', password, 'At least 12 characters. Empty: they get an emailed link to sign in.', 'au-pass'), error);
    foot.append(btn('Cancel', { onclick: close }), add);
  });
}

export function authMethods(body, config, callbackUrl, save) {
  const d = {
    allowSignUp: config.allowSignUp, passwordSignIn: config.passwordSignIn, confirmEmail: config.confirmEmail, magicLinks: config.magicLinks, requireMfa: config.requireMfa,
    phoneSignIn: config.phoneSignIn,
  };
  const smsNote = config.smsProvider === 'outbox'
    ? 'This server keeps text messages in its outbox folder and does not send them. Set Anchorbase:Sms:Provider to twilio to send them.'
    : `Codes are sent with ${config.smsProvider}.`;
  const site = h('input', { id: 'am-site', type: 'text', value: config.siteUrl || '', placeholder: 'https://your-app.example' });
  const redirects = h('textarea', { id: 'am-redirects', rows: '3', class: 'mono', placeholder: 'https://staging.your-app.example\nhttp://localhost:5173' }, (config.redirectUrls || []).join('\n'));
  const minutes = h('input', { id: 'am-min', type: 'number', min: '5', max: '1440', value: String(config.accessTokenMinutes) });
  const origins = h('textarea', { id: 'am-origins', rows: '3', class: 'mono', placeholder: 'https://your-app.example\nhttp://localhost:5173' }, (config.allowedOrigins || []).join('\n'));
  body.append(
    h('section', { class: 'fn-grid' },
      h('div', { class: 'fn-panel lacquer' },
        h('h3', null, icon('envelope-simple', 18), 'Email'),
        toggle('New people can sign up', d.allowSignUp, (v) => { d.allowSignUp = v; }),
        toggle('Email and password', d.passwordSignIn, (v) => { d.passwordSignIn = v; }),
        toggle('Confirm email before first sign-in', d.confirmEmail, (v) => { d.confirmEmail = v; }, 'A link goes to the address; until it is followed, the password does not work.'),
        toggle('Magic links', d.magicLinks, (v) => { d.magicLinks = v; }, 'Sign in by a link sent by email, no password.'),
        toggle('Require an authenticator for data', d.requireMfa, (v) => { d.requireMfa = v; }, 'Users without one, or who skipped it, cannot read or change rows.')),
      h('div', { class: 'fn-panel lacquer' },
        h('h3', null, icon('paper-plane-tilt', 18), 'Phone'),
        toggle('Sign in by phone', d.phoneSignIn, (v) => { d.phoneSignIn = v; }, 'A six-digit code goes to the number by text message. It works once, for a few minutes.'),
        h('p', { class: 'hint' }, smsNote)),
      h('div', { class: 'fn-panel lacquer' },
        h('h3', null, icon('arrow-right', 18), 'Where people come back to'),
        field('Site address', site, 'Emailed links and provider sign-ins return here.', 'am-site'),
        field('Other allowed addresses', redirects, 'One per line. A redirectTo must start with one of these.', 'am-redirects'),
        field('Access token lifetime (minutes)', minutes, 'Refresh tokens last 30 days and change on each use.', 'am-min'),
        field('Websites that may call this project', origins, 'One origin per line (https://app.example.com, no path), or * for any. Their browser code reaches the API with a key or a user\u2019s token, never with your studio sign-in.', 'am-origins'))),
    h('div', { class: 'row-gap' }, btn('Save sign-in settings', { kind: 'primary', icon: 'check', onclick: () => save({
      ...d, siteUrl: site.value.trim(), redirectUrls: redirects.value.split('\n').map((x) => x.trim()).filter(Boolean), accessTokenMinutes: Number(minutes.value) || 60,
      allowedOrigins: origins.value.split('\n').map((x) => x.trim()).filter(Boolean),
    }) })));

  // Providers.
  const providers = config.providers || [];
  body.append(h('div', { class: 'section-title' }, 'Providers'),
    h('p', { class: 'hint' }, 'Register this callback address with the provider: ', h('code', null, callbackUrl), ' ', iconBtn('copy', 'Copy the callback address', () => copyText(callbackUrl, 'Callback address copied.'))),
    h('div', { class: 'auth-providers' },
      providers.map((p) => h('article', { class: 'auth-provider lacquer' },
        h('div', { class: 'st-icon' }, icon(p.kind === 'github' ? 'graph' : 'globe-hemisphere-west', 18)),
        h('div', { class: 'auth-who' }, h('b', null, p.name), h('span', { class: 'hint mono' }, `${p.kind} · ${p.clientId}`), !p.hasSecret ? pill('no secret', 'warn') : null),
        h('div', { class: 'row-gap' },
          btn('Edit', { small: true, onclick: () => providerDrawer(p, providers, save) }),
          btn('Remove', { small: true, kind: 'danger', onclick: () => save({ providers: providers.filter((x) => x.id !== p.id).map((x) => ({ ...x, clientSecret: null })) }, `${p.name} removed.`) })))),
      h('button', { type: 'button', class: 'schema-table add auth-add', onclick: () => providerDrawer(null, providers, save) },
        h('span', { class: 'st-icon' }, icon('plus', 20)), h('span', null, 'Add a provider'))));
}

export function providerDrawer(p, all, save) {
  drawer(p ? `Edit ${p.name}` : 'Add a provider', 'Create an OAuth app with the provider, give it the callback address shown, and paste its client id and secret here. The secret is stored encrypted.', ({ body, foot, close }) => {
    let kind = p?.kind || 'google';
    const kinds = seg(['google', 'github', 'microsoft', 'oidc'].map((k) => ({ value: k, label: k === 'oidc' ? 'OpenID Connect' : k[0].toUpperCase() + k.slice(1) })), kind,
      (v) => { kind = v; authority.parentElement.hidden = v !== 'oidc'; if (!name.value || ['Google', 'Github', 'Microsoft', 'Oidc'].includes(name.value)) name.value = v[0].toUpperCase() + v.slice(1); }, 'Provider');
    const name = h('input', { id: 'pv-name', type: 'text', value: p?.name || 'Google' });
    const id = h('input', { id: 'pv-id', type: 'text', value: p?.id || '', placeholder: 'Leave empty to use the kind', disabled: p ? true : null });
    const clientId = h('input', { id: 'pv-client', type: 'text', value: p?.clientId || '' });
    const secret = h('input', { id: 'pv-secret', type: 'password', placeholder: p?.hasSecret ? 'Unchanged' : 'Client secret', autocomplete: 'new-password' });
    const authority = h('input', { id: 'pv-auth', type: 'text', value: p?.authority || '', placeholder: 'https://login.your-idp.example' });
    const error = h('div', { class: 'error-text', role: 'alert' });
    const ok = btn(p ? 'Save' : 'Add', { kind: 'primary', onclick: async () => {
      ok.disabled = true;
      const mine = { id: p?.id || id.value.trim() || kind, kind, name: name.value.trim(), clientId: clientId.value.trim(), clientSecret: secret.value || null, authority: kind === 'oidc' ? authority.value.trim() : null, enabled: true };
      const list = [...all.filter((x) => x.id !== mine.id).map((x) => ({ ...x, clientSecret: null })), mine];
      if (await save({ providers: list }, `${mine.name} saved.`)) close(); else ok.disabled = false;
    } });
    body.append(field('Kind', kinds), field('Name on the button', name, null, 'pv-name'), field('Id', id, 'Used in the sign-in address: /auth/authorize?provider=id', 'pv-id'),
      field('Client id', clientId, null, 'pv-client'), field('Client secret', secret, null, 'pv-secret'), field('Issuer (authority)', authority, 'The address its OpenID configuration is under.', 'pv-auth'), error);
    authority.parentElement.hidden = kind !== 'oidc';
    foot.append(btn('Cancel', { onclick: close }), ok);
  });
}

/** Policies beyond own/all, in the REST filter syntax with the user's values filled in. */
function policyBox(table, r) {
  const input = (key, label, placeholder) => {
    const el = h('input', { type: 'text', class: 'mono', value: r[key] || '', placeholder, 'aria-label': `${label} for ${table}` });
    el.addEventListener('input', () => { r[key] = el.value.trim() || null; });
    return h('label', { class: 'policy-field' }, h('span', { class: 'hint' }, label), el);
  };
  const set = [r.readWhere, r.anonWhere, r.checkWhere].filter(Boolean).length;
  return h('details', { class: 'auth-policies', open: set ? true : null },
    h('summary', null, 'Policies', set ? h('span', { class: 'rule-tag' }, `${set} set`) : null),
    h('p', { class: 'hint' }, 'Conditions like a REST filter, with {user.id}, {user.email}, {user.phone} and {claims.name} filled in for each user. Claims are set by you under Users; users cannot change them.'),
    input('readWhere', 'Signed-in users see rows where', 'team=eq.{claims.team}'),
    input('anonWhere', 'People not signed in see rows where', 'published=eq.true'),
    input('checkWhere', 'Rows they add or change must have', 'status=in.(draft,submitted)'));
}

export function authRules(body, config, tables, save) {
  const rules = new Map((config.rules || []).map((r) => [r.table, { ...r }]));
  body.append(h('p', { class: 'hint auth-rules-intro' }, 'Like row-level security. A table without a rule is closed to app users. "Own rows" are those whose owner field holds the user’s id: new rows get it set automatically, and nobody can give a row to someone else.'));
  if (!tables.length) { body.append(empty('No tables yet', 'Create a table first, then decide who may use it.')); return; }
  const grid = h('div', { class: 'auth-rules' });
  for (const t of tables) {
    const r = rules.get(t.name) || { table: t.name, read: 'none', insert: false, update: false, delete: false, ownerField: null, anonRead: 'none' };
    rules.set(t.name, r);
    const owners = t.fields.filter((f) => f.type === 'string');
    const owner = h('select', { 'aria-label': `Owner field of ${t.name}`, onchange: () => { r.ownerField = owner.value || null; } },
      h('option', { value: '' }, owners.length ? 'No owner field' : 'No text fields'), owners.map((f) => h('option', { value: f.name, selected: f.name === r.ownerField ? 'selected' : null }, f.name)));
    grid.append(h('article', { class: 'auth-rule lacquer' },
      h('div', { class: 'auth-rule-head' }, h('span', { class: 'st-icon' }, icon('table', 16)), h('b', { class: 'mono' }, t.name)),
      h('div', { class: 'auth-rule-row' }, h('span', null, 'Signed-in users read'),
        seg([{ value: 'none', label: 'Nothing' }, { value: 'own', label: 'Own rows' }, { value: 'all', label: 'All rows' }], r.read, (v) => { r.read = v; }, `Read ${t.name}`)),
      h('div', { class: 'auth-rule-row' }, h('span', null, 'Anyone, signed in or not, reads'),
        seg([{ value: 'none', label: 'Nothing' }, { value: 'all', label: 'All rows' }], r.anonRead, (v) => { r.anonRead = v; }, `Public read of ${t.name}`)),
      h('div', { class: 'auth-rule-flags' },
        toggle('Add rows', r.insert, (v) => { r.insert = v; }), toggle('Change own rows', r.update, (v) => { r.update = v; }), toggle('Delete own rows', r.delete, (v) => { r.delete = v; })),
      h('div', { class: 'auth-rule-row' }, h('span', null, 'Owner field'), owner),
      policyBox(t.name, r)));
  }
  body.append(grid, h('div', { class: 'row-gap' }, btn('Save rules', { kind: 'primary', icon: 'check', onclick: () => save({
    rules: [...rules.values()].filter((r) => r.read !== 'none' || r.anonRead !== 'none' || r.insert || r.update || r.delete || r.readWhere || r.anonWhere || r.checkWhere),
  }, 'Rules saved. They apply within ten seconds.') })));
}

export function authConnect(body, config, endpoint) {
  const snippet = `const base = '${endpoint}';
const key = '${config.publicKey}'; // publishable: fine in a browser

// Sign in
const session = await fetch(\`\${base}/auth/token\`, {
  method: 'POST', headers: { 'content-type': 'application/json' },
  body: JSON.stringify({ grantType: 'password', email, password }),
}).then((r) => r.json());

// Read rows as that user: the row rules apply
const notes = await fetch(\`\${base}/collections/notes/records\`, {
  headers: { authorization: \`Bearer \${session.accessToken}\` },
}).then((r) => r.json());

// Before anyone signs in, send the publishable key instead
const news = await fetch(\`\${base}/collections/news/records\`, { headers: { authorization: \`Bearer \${key}\` } });`;
  body.append(
    h('section', { class: 'fn-grid' },
      h('div', { class: 'fn-panel lacquer' },
        h('h3', null, icon('plugs', 18), 'Endpoint and keys'),
        copyField('API address', endpoint),
        copyField('Publishable key (safe in a browser)', config.publicKey),
        h('div', { class: 'row-gap' },
          btn('Show signing secret', { small: true, icon: 'eye', onclick: async () => {
            const r = await api('GET', P('/auth-config/secret'));
            if (!r.ok) { toast(r.data?.message || 'Could not get it.'); return; }
            drawer('Signing secret', 'Your own server can check user tokens with this (HS256). Keep it secret. Showing it is recorded in the audit log.', ({ body: b, foot, close }) => {
              b.append(codeBlock(r.data.secret, 'Secret'));
              foot.append(btn('Close', { onclick: close }));
            });
          } }),
          btn('New publishable key', { small: true, onclick: (e) => confirmInline(e.currentTarget.parentElement, 'Replace the key', async () => {
            const r = await api('POST', P('/auth-config/rotate'), { what: 'public-key' });
            toast(r.ok ? 'New publishable key. Update your app.' : r.data?.message || 'Could not do it.'); show();
          }) }),
          btn('New signing secret', { small: true, kind: 'danger', onclick: (e) => confirmInline(e.currentTarget.parentElement, 'Sign everyone out', async () => {
            const r = await api('POST', P('/auth-config/rotate'), { what: 'secret' });
            toast(r.ok ? 'New secret: every user signs in again.' : r.data?.message || 'Could not do it.'); show();
          }) }))),
      h('div', { class: 'fn-panel lacquer' },
        h('h3', null, icon('book-open', 18), 'Sign-in endpoints'),
        h('div', { class: 'auth-endpoints mono' },
          ['POST /auth/signup', 'POST /auth/token', 'POST /auth/otp', 'POST /auth/recover', 'POST /auth/verify', 'POST /auth/verify (type sms)', 'GET /auth/authorize?provider=…', 'GET /auth/user', 'PUT /auth/user', 'POST /auth/logout', 'POST /auth/factors', 'POST /auth/factors/verify', 'POST /auth/mfa/verify']
            .map((x) => h('div', null, x))))),
    codeBlock(snippet, 'From your app'));
}

export async function viewGraphQL(main, current) {
  const el = page(main);
  el.append(pageHead('GraphQL', 'Query and change this project\'s tables with GraphQL: filters, sorting, paging, totals, nested references, mutations and live changes. Same permissions and approvals as everywhere else.'));
  const cols = await api('GET', P('/collections'));
  if (!current()) return;
  const collections = cols.data || [];

  const query = h('textarea', { id: 'gql-query', class: 'mono gql-editor', spellcheck: 'false', 'aria-label': 'GraphQL query' });
  const variables = h('textarea', { id: 'gql-vars', class: 'mono gql-vars', spellcheck: 'false', 'aria-label': 'Variables (JSON)', placeholder: '{ }' });
  const output = h('pre', { class: 'json gql-output', 'aria-live': 'polite' }, 'Run a query to see the result.');
  const timing = h('span', { class: 'hint' });
  const examples = graphqlExamples(collections);
  query.value = state.graphqlQuery || examples[0].query;
  query.addEventListener('input', () => { state.graphqlQuery = query.value; });

  let stopLive = null;
  function endLive(text) {
    if (stopLive) stopLive();
    stopLive = null;
    runBtn.replaceChildren(icon('play', 16), 'Run');
    if (text) timing.textContent = text;
  }

  /** A subscription: changes are listed as they arrive, newest first, until stopped. */
  function listen(vars) {
    const events = [];
    output.textContent = 'Listening. Change a row to see it here.';
    output.classList.remove('has-errors');
    timing.textContent = 'Live';
    runBtn.replaceChildren(icon('stop', 16), 'Stop');
    stopLive = subscribeGraphQL(query.value, vars, (m) => {
      if (!current()) { endLive(); return; }
      if (m.type === 'closed' || m.type === 'complete') {
        if (stopLive) endLive(m.code && m.code !== 1000 ? `Stopped: ${m.reason || `code ${m.code}`}` : 'Stopped');
        return;
      }
      events.unshift(m.type === 'next' ? m.payload : { errors: m.payload });
      events.length = Math.min(events.length, 50);
      output.textContent = JSON.stringify(events, null, 2);
      output.classList.toggle('has-errors', events.some((x) => x.errors));
      timing.textContent = `Live · ${events.length === 50 ? 'last 50' : events.length} change${events.length === 1 ? '' : 's'}`;
    });
  }

  async function run() {
    if (stopLive) { endLive('Stopped'); return; }
    let vars;
    try { vars = variables.value.trim() ? JSON.parse(variables.value) : undefined; } catch { output.textContent = 'The variables are not valid JSON.'; return; }
    if (isSubscription(query.value)) { listen(vars); return; }
    runBtn.disabled = true;
    output.textContent = 'Running…';
    const started = performance.now();
    try {
      const result = await runGraphQL(query.value, vars);
      output.textContent = JSON.stringify(result, null, 2);
      output.classList.toggle('has-errors', !!result.errors);
      timing.textContent = `${Math.round(performance.now() - started)} ms${result.errors ? ` · ${result.errors.length} error${result.errors.length === 1 ? '' : 's'}` : ''}`;
    } catch (e) {
      if (e.message !== 'unauthorized') output.textContent = `Could not run the query: ${e.message}`;
    }
    runBtn.disabled = false;
  }

  query.addEventListener('keydown', (e) => {
    if ((e.ctrlKey || e.metaKey) && e.key === 'Enter') { e.preventDefault(); run(); }
    if (e.key === 'Tab' && !e.shiftKey) { e.preventDefault(); query.setRangeText('  ', query.selectionStart, query.selectionEnd, 'end'); }
  });
  const runBtn = btn('Run', { kind: 'primary', icon: 'play', onclick: run });

  el.append(
    h('div', { class: 'chips gql-examples', role: 'group', 'aria-label': 'Example queries' },
      examples.map((x) => h('button', { type: 'button', class: 'chip', onclick: () => { query.value = x.query; state.graphqlQuery = x.query; query.focus(); } }, x.label)),
      h('button', { type: 'button', class: 'chip', onclick: () => schemaDrawer() }, 'Browse the schema')),
    h('div', { class: 'gql-grid' },
      h('div', { class: 'card gql-pane' },
        h('div', { class: 'grid-toolbar static' }, h('strong', null, 'Query'), h('span', { class: 'hint' }, 'Ctrl+Enter to run'), h('div', { class: 'spacer' }), runBtn),
        query,
        h('details', { class: 'gql-vars-wrap' }, h('summary', { class: 'hint' }, 'Variables'), variables)),
      h('div', { class: 'card gql-pane' },
        h('div', { class: 'grid-toolbar static' }, h('strong', null, 'Result'), timing, h('div', { class: 'spacer' }),
          iconBtn('copy', 'Copy the result', () => copyText(output.textContent))),
        output)),
    h('div', { class: 'card pad', style: 'margin-top:16px' },
      h('h3', null, 'From code'),
      codeBlock(`curl -X POST "${location.origin}/graphql/v1" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY" \\\n  -H "Content-Type: application/json" \\\n  -d '{"query": "{ ${collections[0] ? collections[0].name.replace('.', '_') : 'table'}Collection(first: 5) { edges { node { id } } } }"}'`, 'Any project key')));
}

export async function schemaDrawer() {
  const result = await runGraphQL(GRAPHQL_INTROSPECTION);
  const schema = result.data?.__schema;
  drawer('Schema', 'Every query and mutation you can run in this project, with its arguments.', ({ body, foot, close }) => {
    if (!schema) { body.append(h('div', { class: 'error-text' }, 'Could not load the schema.')); return; }
    const section = (title, fields) => [
      h('div', { class: 'section-title' }, title),
      h('div', { class: 'stack' }, (fields || []).map((f) => h('div', { class: 'schema-field' },
        h('div', { class: 'mono' }, h('strong', null, f.name),
          f.args?.length ? `(${f.args.map((a) => `${a.name}: ${typeName(a.type)}`).join(', ')})` : '',
          f.type ? `: ${typeName(f.type)}` : ''),
        f.description ? h('div', { class: 'hint' }, f.description) : null))),
    ];
    body.append(...section('Queries', schema.queryType?.fields), ...(schema.mutationType ? section('Mutations', schema.mutationType.fields) : []));
    foot.append(btn('Close', { onclick: close }));
  }, true);
}

/** What the project says about a user (team, plan, role…): {claims.name} in policies. The user cannot change these. */
function claimsDrawer(u) {
  drawer(`Claims for ${u.email}`, 'Set by you, read by policies as {claims.name}. The user sees them but cannot change them.', ({ body, foot, close }) => {
    const text = h('textarea', { rows: 8, class: 'mono', id: 'claims-json', 'aria-label': 'Claims as JSON' });
    text.value = JSON.stringify(u.claims || {}, null, 2);
    const error = h('div', { class: 'error-text', role: 'alert' });
    body.append(h('p', { class: 'hint' }, 'A JSON object, for example {"team": "red", "plan": "pro"}. A list works with in.(…): {"teams": ["red", "blue"]}.'), text, error);
    foot.append(btn('Cancel', { onclick: close }), btn('Save', { kind: 'primary', onclick: async () => {
      let claims;
      try { claims = JSON.parse(text.value || '{}'); } catch { error.textContent = 'That is not valid JSON.'; return; }
      if (!claims || typeof claims !== 'object' || Array.isArray(claims)) { error.textContent = 'Claims are a JSON object.'; return; }
      const r = await api('PUT', P(`/app-users/${enc(u.id)}/claims`), claims);
      if (!r.ok) { error.textContent = r.data?.message || 'Could not save.'; return; }
      toast(`Saved claims for ${u.email}.`);
      close();
      show();
    } }));
  });
}

/** What app users may do with each bucket's files: nothing, their own folder ({user id}/…), or everything. */
async function authFiles(body, config, save, current) {
  const r = await api('GET', P('/buckets'));
  if (!current()) return;
  const buckets = r.ok ? r.data : [];
  body.append(h('p', { class: 'hint auth-rules-intro' }, 'A bucket without a rule is closed to app users. "Own folder" is the folder named with the user\'s id: an app uploads to {user id}/photo.png, and only that user reads, replaces or deletes it.'));
  if (!buckets.length) { body.append(empty('No buckets yet', 'Create a bucket under Storage first.')); return; }
  const rules = new Map((config.storageRules || []).map((x) => [x.bucket, { ...x }]));
  const grid = h('div', { class: 'auth-rules' });
  for (const b of buckets) {
    const x = rules.get(b.name) || { bucket: b.name, read: 'none', write: 'none', anonRead: false };
    rules.set(b.name, x);
    grid.append(h('article', { class: 'auth-rule lacquer' },
      h('div', { class: 'auth-rule-head' }, h('span', { class: 'st-icon' }, icon('folder', 16)), h('b', { class: 'mono' }, b.name), b.public ? pill('public', 'neutral') : null),
      h('div', { class: 'auth-rule-row' }, h('span', null, 'Signed-in users read'),
        seg([{ value: 'none', label: 'Nothing' }, { value: 'own', label: 'Own folder' }, { value: 'all', label: 'Everything' }], x.read, (v) => { x.read = v; }, `Read ${b.name}`)),
      h('div', { class: 'auth-rule-row' }, h('span', null, 'Signed-in users write'),
        seg([{ value: 'none', label: 'Nothing' }, { value: 'own', label: 'Own folder' }], x.write, (v) => { x.write = v; }, `Write ${b.name}`)),
      h('div', { class: 'auth-rule-flags' }, toggle('People not signed in read it', x.anonRead, (v) => { x.anonRead = v; }))));
  }
  body.append(grid, h('div', { class: 'row-gap' }, btn('Save file rules', { kind: 'primary', icon: 'check', onclick: () => save({
    storageRules: [...rules.values()].filter((x) => x.read !== 'none' || x.write !== 'none' || x.anonRead),
  }, 'File rules saved. They apply within ten seconds.') })));
}
