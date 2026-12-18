import { ago, api, btn, confirmInline, copyField, drawer, empty, enc, field, fmtTime, h, loading, pageHead, picker, pill, seg, state, toast, toggle } from './core.js';
import { page, show } from './projects.js';
import { domainProof, signOut } from './shell.js';
import { sinkForm } from './audit.js';

// ---------------------------------------------------------------- Organisation page

export async function viewOrg(main, current) {
  const s = state.session;
  const org = s.org;
  const manage = ['owner', 'admin'].includes(org.role);
  const el = page(main);
  const tabs = [
    { value: 'members', label: 'Members' },
    ...(manage ? [{ value: 'invites', label: 'Invitations' }, { value: 'sso', label: 'Single sign-on' }, { value: 'log', label: 'Activity log' }] : []),
    { value: 'account', label: 'Your account' },
  ];
  if (!tabs.some((t) => t.value === state.orgTab)) state.orgTab = 'members';
  el.append(pageHead(org.name, `You are ${org.role === 'member' ? 'a' : 'an'} ${org.role} of this organisation.`,
    seg(tabs, state.orgTab, (t) => { state.orgTab = t; show(); }, 'Organisation section')));
  const body = h('div', null, loading());
  el.append(body);

  if (state.orgTab === 'members') {
    const res = await api('GET', `/v1/orgs/${enc(org.id)}/members`);
    if (!current()) return;
    const roleOptions = [
      { value: 'owner', label: 'owner', hint: 'everything' },
      { value: 'admin', label: 'admin', hint: 'people and projects' },
      { value: 'member', label: 'member', hint: 'edits data in projects' },
      { value: 'viewer', label: 'viewer', hint: 'reads data only' },
    ];
    body.replaceChildren(
      manage ? h('div', { class: 'toolbar-row' }, btn('Invite people', { kind: 'primary', icon: 'plus', onclick: inviteDrawer })) : null,
      h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'Person'), h('th', null, 'Role'), h('th', { class: 'hide-phone' }, 'Last signed in'), h('th', null, ''))),
        h('tbody', null, res.data.map((m) => {
          const me = m.userId === s.user.id;
          const actions = h('td', { class: 'row-actions' });
          // The only owner cannot leave or be removed; say so instead of offering a button that fails.
          const lastOwner = m.role === 'owner' && res.data.filter((x) => x.role === 'owner').length === 1;
          if (lastOwner) actions.append(h('span', { class: 'hint', title: 'Make someone else an owner first' }, 'Only owner'));
          else if (me || manage) {
            actions.append(btn(me ? 'Leave' : 'Remove', {
              small: true, kind: 'danger',
              onclick: () => confirmInline(actions, me ? 'Leave for good' : 'Remove', async () => {
                const r = await api('DELETE', `/v1/orgs/${enc(org.id)}/members/${enc(m.userId)}`);
                if (!r.ok) { toast(r.data?.message || 'Could not do that.'); show(); return; }
                if (me) { location.reload(); return; }
                toast(`Removed ${m.name}.`);
                show();
              }),
            }));
          }
          const role = manage && !me
            ? picker({
              options: roleOptions, value: m.role, label: `Role for ${m.name}`,
              onChange: async (v) => {
                const r = await api('PATCH', `/v1/orgs/${enc(org.id)}/members/${enc(m.userId)}`, { role: v });
                toast(r.ok ? `${m.name} is now ${v}.` : r.data?.message || 'Could not change the role.');
                if (!r.ok) show();
              },
            })
            : pill(m.role, m.role === 'owner' ? 'owner' : 'neutral');
          return h('tr', null,
            h('td', null, h('div', null, h('strong', null, m.name), me ? h('span', { class: 'hint' }, ' (you)') : null), h('div', { class: 'hint' }, m.email)),
            h('td', { class: 'role-cell' }, role),
            h('td', { class: 'hide-phone hint nowrap' }, m.lastLoginAt ? ago(m.lastLoginAt) : 'never'),
            actions);
        }))))));
    return;
  }

  if (state.orgTab === 'invites') {
    const res = await api('GET', `/v1/orgs/${enc(org.id)}/invites`);
    if (!current()) return;
    body.replaceChildren(
      h('div', { class: 'toolbar-row' }, btn('Invite people', { kind: 'primary', icon: 'plus', onclick: inviteDrawer })),
      res.data.length === 0
        ? empty('No open invitations', 'Invite colleagues by email. They join with the role you choose.')
        : h('div', { class: 'card' }, h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'Email'), h('th', null, 'Role'), h('th', { class: 'hide-phone' }, 'Invited by'), h('th', null, 'Expires'))),
          h('tbody', null, res.data.map((i) => h('tr', null, h('td', null, i.email), h('td', null, pill(i.role, 'neutral')),
            h('td', { class: 'hide-phone hint' }, i.invitedBy), h('td', { class: 'hint nowrap' }, fmtTime(i.expiresAt))))))));
    return;
  }

  if (state.orgTab === 'log') {
    await orgLog(body, org, current);
    return;
  }

  if (state.orgTab === 'sso') {
    const res = await api('GET', `/v1/orgs/${enc(org.id)}/sso`);
    if (!current()) return;
    const cfg = res.data;
    const owner = org.role === 'owner';
    const issuer = h('input', { id: 'sso-issuer', type: 'text', value: cfg.issuer || '', placeholder: 'https://login.microsoftonline.com/<tenant-id>/v2.0', disabled: !owner });
    const clientId = h('input', { id: 'sso-client', type: 'text', value: cfg.clientId || '', disabled: !owner });
    const secret = h('input', { id: 'sso-secret', type: 'password', autocomplete: 'off', placeholder: cfg.hasSecret ? 'Saved. Leave empty to keep it.' : 'Client secret', disabled: !owner });
    const domains = h('input', { id: 'sso-domains', type: 'text', value: cfg.domains.join(', '), placeholder: 'example.com, example.co.nz', disabled: !owner });
    let enforced = cfg.enforced;
    let defaultRole = cfg.defaultRole || 'member';
    const error = h('div', { class: 'error-text', role: 'alert' });
    const save = btn(cfg.enabled ? 'Save changes' : 'Turn on single sign-on', {
      kind: 'primary', disabled: !owner,
      onclick: async () => {
        error.textContent = '';
        save.disabled = true;
        const r = await api('PUT', `/v1/orgs/${enc(org.id)}/sso`, {
          issuer: issuer.value.trim(), clientId: clientId.value.trim(), clientSecret: secret.value.trim() || undefined,
          domains: domains.value.split(/[,\s]+/).filter(Boolean), enforced, defaultRole,
        });
        save.disabled = false;
        if (!r.ok) { error.textContent = r.data?.message || 'Could not save.'; return; }
        toast('Single sign-on saved.');
        Object.assign(org, { ssoEnabled: r.data.ssoEnabled, ssoEnforced: r.data.ssoEnforced });
        show();
      },
    });
    const remove = h('span');
    if (cfg.enabled && owner) {
      remove.append(btn('Turn off', {
        kind: 'danger',
        onclick: () => confirmInline(remove, 'Turn off SSO', async () => {
          const r = await api('DELETE', `/v1/orgs/${enc(org.id)}/sso`);
          toast(r.ok ? 'Single sign-on is off. People sign in with passwords.' : r.data?.message || 'Could not turn it off.');
          show();
        }),
      }));
    }

    body.replaceChildren(h('div', { class: 'two-col sso-grid' },
      h('div', { class: 'card pad' },
        h('h3', null, cfg.enabled ? 'Single sign-on is on' : 'Set up single sign-on'),
        h('p', { class: 'hint' }, 'People with an email on your domains sign in through your identity provider. Anyone new joins this organisation automatically.'),
        owner ? null : h('div', { class: 'warning' }, 'Only an owner can change these settings.'),
        field('Issuer URL', issuer, 'From your provider. It must serve /.well-known/openid-configuration.', 'sso-issuer'),
        field('Client ID', clientId, null, 'sso-client'),
        field('Client secret', secret, 'Stored encrypted.', 'sso-secret'),
        field('Email domains', domains, 'Comma separated. A domain can belong to one organisation only.', 'sso-domains'),
        h('div', { class: 'group' }, h('div', { class: 'field' }, 'People new to the organisation join as'),
          seg([{ value: 'member', label: 'member' }, { value: 'admin', label: 'admin' }], defaultRole, (v) => {
            defaultRole = v;
            const segEl = body.querySelector('.sso-role .seg');
            segEl?.querySelectorAll('button').forEach((b) => b.setAttribute('aria-pressed', String(b.textContent === v)));
          }, 'Default role')),
        h('div', { class: 'group' }, toggle('Require single sign-on', enforced, (v) => { enforced = v; },
          'People on these domains can no longer sign in with a password. You need an address on one of them yourself.')),
        error,
        h('div', { class: 'row-gap' }, save, remove)),
      h('div', { class: 'stack' },
        (cfg.verification || []).length ? domainProof(org, cfg, owner) : null,
        h('div', { class: 'card pad' },
          h('h3', null, 'In your identity provider'),
          h('p', { class: 'hint' }, 'Register a web application with this redirect URI, then copy its client ID and secret here.'),
          copyField('Redirect URI', cfg.redirectUri),
          cfg.enabled ? copyField('Sign-in link for your people', cfg.startUrl) : null,
          cfg.enabled ? h('div', { class: 'row-gap' }, h('a', { class: 'btn small', href: cfg.startUrl, target: '_blank', rel: 'noopener' }, 'Test sign-in in a new tab')) : null),
        h('div', { class: 'card pad' },
          h('h3', null, 'Issuer URLs'),
          h('dl', { class: 'kv issuers' },
            h('dt', null, 'Entra ID'), h('dd', { class: 'mono' }, 'https://login.microsoftonline.com/<tenant-id>/v2.0'),
            h('dt', null, 'Okta'), h('dd', { class: 'mono' }, 'https://<your-org>.okta.com'),
            h('dt', null, 'Google'), h('dd', { class: 'mono' }, 'https://accounts.google.com'),
            h('dt', null, 'Auth0'), h('dd', { class: 'mono' }, 'https://<tenant>.auth0.com'),
            h('dt', null, 'Keycloak'), h('dd', { class: 'mono' }, 'https://<host>/realms/<realm>'))))));
    body.querySelector('.group .seg')?.parentElement.classList.add('sso-role');
    return;
  }

  // Your account
  const u = s.user;
  const currentPw = h('input', { id: 'pw-current', type: 'password', autocomplete: 'current-password' });
  const nextPw = h('input', { id: 'pw-next', type: 'password', autocomplete: 'new-password' });
  const error = h('div', { class: 'error-text', role: 'alert' });
  const change = btn(u.hasPassword ? 'Change password' : 'Set a password', {
    kind: 'primary',
    onclick: async () => {
      error.textContent = '';
      const r = await api('POST', '/auth/password', { current: currentPw.value, next: nextPw.value });
      if (!r.ok) { error.textContent = r.data?.message || 'Could not change it.'; return; }
      currentPw.value = '';
      nextPw.value = '';
      toast('Password changed. Your other browsers have been signed out.');
    },
  });
  body.replaceChildren(h('div', { class: 'two-col' },
    h('div', { class: 'card pad' },
      h('h3', null, u.name),
      h('dl', { class: 'kv' },
        h('dt', null, 'Email'), h('dd', null, u.email, ' ', u.emailVerified ? pill('confirmed', 'applied') : pill('not confirmed', 'pending')),
        h('dt', null, 'Member since'), h('dd', null, fmtTime(u.createdAt)),
        h('dt', null, 'Organisations'), h('dd', null, s.orgs.map((o) => `${o.name} (${o.role})`).join(', '))),
      h('div', { class: 'row-gap' }, btn('Sign out', { icon: 'sign-out', onclick: () => signOut() }))),
    h('div', { class: 'card pad' },
      h('h3', null, u.hasPassword ? 'Change your password' : 'Set a password'),
      h('p', { class: 'hint' }, u.hasPassword ? 'Changing it signs out your other browsers.' : 'You sign in with SSO. A password lets you sign in without it, unless your organisation requires SSO.'),
      u.hasPassword ? field('Current password', currentPw, null, 'pw-current') : null,
      field('New password', nextPw, 'At least 10 characters.', 'pw-next'),
      error, change),
    twoFactorCard(u)));
}

/** Two-step sign-in for this person: an authenticator app's six-digit code after the password. */
export function twoFactorCard(u) {
  const card = h('div', { class: 'card pad' });
  const error = h('div', { class: 'error-text', role: 'alert' });
  const code = h('input', { id: 'mfa-code', type: 'text', inputmode: 'numeric', autocomplete: 'one-time-code', maxlength: '6', placeholder: '123456' });
  const draw = (setup) => {
    error.textContent = '';
    code.value = '';
    if (u.mfaEnabled) {
      card.replaceChildren(
        h('h3', null, 'Two-step sign-in ', pill('on', 'applied')),
        h('p', { class: 'hint' }, 'Signing in with your password also needs a code from your authenticator app. To turn it off, enter a current code.'),
        field('Code', code, null, 'mfa-code'), error,
        btn('Turn off', { kind: 'danger', onclick: async () => {
          const r = await api('POST', '/auth/mfa/disable', { code: code.value.trim() });
          if (!r.ok) { error.textContent = r.data?.message || 'Could not turn it off.'; return; }
          u.mfaEnabled = false;
          toast('Two-step sign-in is off.');
          draw();
        } }));
      return;
    }

    if (!setup) {
      card.replaceChildren(
        h('h3', null, 'Two-step sign-in ', pill('off', 'pending')),
        h('p', { class: 'hint' }, 'You approve changes agents ask for. Ask for a code from an authenticator app (1Password, Google Authenticator, Microsoft Authenticator) as well as your password.'),
        btn('Set up an authenticator', { kind: 'primary', icon: 'shield-check', onclick: async () => {
          const r = await api('POST', '/auth/mfa/setup');
          if (!r.ok) { error.textContent = r.data?.message || 'Could not start.'; return; }
          draw(r.data);
        } }), error);
      return;
    }

    card.replaceChildren(
      h('h3', null, 'Add Anchorbase to your authenticator'),
      h('p', { class: 'hint' }, 'In your authenticator app, add an account with this setup key (or open the link on your phone), then enter the code it shows.'),
      copyField('Setup key', setup.secret),
      h('div', { class: 'row-gap' }, h('a', { class: 'btn small', href: setup.uri }, 'Open in authenticator app')),
      field('Code from the app', code, null, 'mfa-code'), error,
      h('div', { class: 'row-gap' },
        btn('Turn on', { kind: 'primary', onclick: async () => {
          const r = await api('POST', '/auth/mfa/enable', { code: code.value.trim() });
          if (!r.ok) { error.textContent = r.data?.message || 'That code did not work.'; return; }
          u.mfaEnabled = true;
          toast('Two-step sign-in is on. Your other browsers have been signed out.');
          draw();
        } }),
        btn('Cancel', { onclick: () => draw() })));
    code.focus();
  };
  draw();
  return card;
}

export function inviteDrawer() {
  const org = state.session.org;
  drawer('Invite people', `They get an email with a link to join ${org.name}.`, ({ body, foot, close }) => {
    const email = h('input', { id: 'inv-email', type: 'text', placeholder: 'name@company.com' });
    let role = 'member';
    const error = h('div', { class: 'error-text', role: 'alert' });
    const submit = btn('Send invitation', {
      kind: 'primary',
      onclick: async () => {
        error.textContent = '';
        const r = await api('POST', `/v1/orgs/${enc(org.id)}/invites`, { email: email.value.trim(), role });
        if (!r.ok) { error.textContent = r.data?.message || 'Could not invite them.'; return; }
        toast(`Invitation sent to ${r.data.email}.`);
        email.value = '';
        email.focus();
        if (state.view === 'org') show();
      },
    });
    body.append(
      field('Email', email, null, 'inv-email'),
      h('div', { class: 'group' }, h('div', { class: 'field' }, 'Role'),
        h('div', { class: 'choices' }, [
          ['member', 'Member', 'Edits data and approves changes in every project, unless you limit them per project.'],
          ['viewer', 'Viewer', 'Reads data in every project and changes nothing.'],
          ['admin', 'Admin', 'Also invites people, creates projects and manages keys.'],
          ...(org.role === 'owner' ? [['owner', 'Owner', 'Everything, including single sign-on and other owners.']] : []),
        ].map(([value, title, text], i) => h('label', { class: 'choice' },
          h('input', { type: 'radio', name: 'inv-role', value, checked: i === 0, onchange: () => { role = value; } }),
          h('span', null, h('strong', null, title), h('span', { class: 'hint' }, text)))))),
      error);
    foot.append(btn('Close', { onclick: close }), submit);
  });
}

/** The organisation's own log (members, roles, sign-ins, SSO, projects), its download, and where it streams. */
async function orgLog(body, org, current) {
  const base = `/v1/orgs/${enc(org.id)}`;
  const [log, sinks] = await Promise.all([api('GET', `${base}/audit?limit=200`), api('GET', `${base}/audit/sinks`)]);
  if (!current()) return;
  const entries = log.data || [];
  const sinkList = h('div', { class: 'sink-list' });
  const drawSinks = (list) => sinkList.replaceChildren(
    ...list.map((x) => h('div', { class: 'sink' },
      h('div', null, h('strong', null, x.name), ' ', pill(x.format, 'neutral'), h('div', { class: 'hint mono cell' }, x.url),
        h('div', { class: `hint ${x.lastError ? 'error-text' : ''}` }, x.lastError || (x.lastSentAt ? `Sent ${fmtTime(x.lastSentAt)}` : 'Nothing sent yet.'))),
      btn('Remove', { small: true, onclick: async () => { await api('DELETE', `${base}/audit/sinks/${enc(x.id)}`); reload(); } }))),
    sinkForm(`${base}/audit/sinks`, reload));
  async function reload() { const r = await api('GET', `${base}/audit/sinks`); drawSinks(r.data || []); }
  drawSinks(sinks.data || []);

  const download = async (format) => {
    const res = await fetch(`${base}/audit/export${format === 'cef' ? '?format=cef' : ''}`, { headers: { 'X-Anchorbase-Studio': '1' } });
    if (!res.ok) { toast('Could not download it.'); return; }
    const url = URL.createObjectURL(await res.blob());
    const a = h('a', { href: url, download: `org-audit-${org.id}.${format}` });
    document.body.append(a); a.click(); a.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  };

  body.replaceChildren(
    h('div', { class: 'card' },
      h('div', { class: 'card-head pad' }, h('h3', null, 'Who did what'),
        h('div', { class: 'row-gap' }, btn('NDJSON', { small: true, icon: 'download-simple', onclick: () => download('ndjson') }),
          btn('CEF', { small: true, icon: 'download-simple', onclick: () => download('cef') }))),
      entries.length
        ? h('div', { class: 'table-wrap' }, h('table', null,
          h('thead', null, h('tr', null, h('th', null, 'When'), h('th', null, 'Who'), h('th', null, 'What'), h('th', null, 'To'), h('th', { class: 'hide-narrow' }, 'Detail'))),
          h('tbody', null, entries.map((e) => h('tr', null,
            h('td', { class: 'nowrap hint', title: fmtTime(e.at) }, ago(e.at)),
            h('td', null, e.actorName),
            h('td', { class: 'mono nowrap' }, e.action),
            h('td', { class: 'cell' }, e.target || '—'),
            h('td', { class: 'hide-narrow hint cell' }, e.detail || ''))))))
        : h('p', { class: 'hint pad' }, 'Nothing yet.')),
    h('section', { class: 'card pad', style: 'margin-top:16px' },
      h('h3', null, 'Streaming to a SIEM'),
      h('p', { class: 'hint' }, 'Sign-ins, failed sign-ins, role changes, invitations, single sign-on and projects, as they happen.'),
      sinkList));
}
