(() => {
  'use strict';

  const root = document.getElementById('auth');
  const params = new URLSearchParams(location.search);
  const view = location.pathname.replace(/\/+$/, '') || '/login';

  /** Builds an element. Text always goes in as text nodes, never as HTML. */
  function h(tag, attrs, ...children) {
    const el = document.createElement(tag);
    for (const [k, v] of Object.entries(attrs || {})) {
      if (v == null || v === false) continue;
      if (k === 'class') el.className = v;
      else if (k.startsWith('on')) el.addEventListener(k.slice(2), v);
      else if (v === true) el.setAttribute(k, '');
      else el.setAttribute(k, v);
    }
    for (const c of children.flat(Infinity)) {
      if (c == null || c === false) continue;
      el.append(c instanceof Node ? c : document.createTextNode(String(c)));
    }
    return el;
  }

  async function post(path, body) {
    let res;
    try {
      res = await fetch(path, {
        method: 'POST',
        headers: { 'Content-Type': 'application/json', 'X-Anchorbase-Studio': '1' },
        body: JSON.stringify(body || {}),
      });
    } catch {
      return { ok: false, status: 0, data: { message: 'Could not reach the server. Check your connection and try again.' } };
    }
    const data = await res.json().catch(() => ({}));
    if (res.status === 429 && !data.message) data.message = 'Too many attempts. Wait a minute and try again.';
    return { ok: res.ok, status: res.status, data };
  }

  /** Only paths on this site. */
  function next() {
    const n = params.get('next');
    return n && n.startsWith('/') && !n.startsWith('//') && !n.includes('\\') ? n : '/app';
  }

  function field(label, input, hint) {
    return h('div', { class: 'field' }, h('label', { for: input.id }, label), input, hint ? h('div', { class: 'hint' }, hint) : null);
  }

  function input(id, type, attrs = {}) {
    return h('input', { id, name: id, type, ...attrs });
  }

  const errorBox = () => h('div', { class: 'error', role: 'alert', 'aria-live': 'assertive' });

  /** The second step of signing in, for accounts with an authenticator: six digits, then the session. */
  function codeStep(ticket, to, intro) {
    const code = input('code', 'text', { inputmode: 'numeric', autocomplete: 'one-time-code', pattern: '[0-9]{6}', maxlength: '6', required: true, autofocus: true });
    const error = errorBox();
    const submit = button('Verify');
    const form = h('form', {
      novalidate: true,
      onsubmit: async (e) => {
        e.preventDefault();
        error.textContent = '';
        if (!/^\d{6}$/.test(code.value.trim())) { error.textContent = 'Enter the 6-digit code from your authenticator app.'; return; }
        busy(submit, true, 'Checking…');
        const res = await post('/auth/mfa/login', { ticket, code: code.value.trim(), invite: params.get('invite') || undefined });
        if (res.ok) { location.href = to; return; }
        busy(submit, false, true);
        error.textContent = res.data.message || 'Could not sign you in.';
        if (res.data.error === 'mfa_expired') { setTimeout(() => location.reload(), 1500); return; }
        code.select();
      },
    }, field('Code', code, 'From the authenticator app you set up for Anchorbase.'), error, submit);
    show(h('h1', null, 'Two-step sign-in'), h('p', { class: 'sub' }, intro || 'Enter the code from your authenticator app.'), form);
    code.focus();
  }
  const notice = (text, kind = 'ok') => h('div', { class: `notice ${kind}`, role: 'status' }, text);

  function busy(button, on, label) {
    button.disabled = on;
    if (label) button.textContent = on ? label : button.dataset.label;
  }

  function button(label, kind = 'primary', type = 'submit') {
    const b = h('button', { class: `button ${kind} wide`, type }, label);
    b.dataset.label = label;
    return b;
  }

  function show(...nodes) {
    root.replaceChildren(...nodes);
    const first = root.querySelector('input:not([type=hidden]), button');
    if (first && first.tagName === 'INPUT') first.focus();
  }

  // ---------------------------------------------------------------- Log in

  function login() {
    document.title = 'Sign in · Anchorbase';
    const email = input('email', 'email', { autocomplete: 'username', required: true, placeholder: 'you@company.com', value: params.get('email') || '' });
    const password = input('password', 'password', { autocomplete: 'current-password', required: true });
    const error = errorBox();
    const submit = button('Sign in');
    const ssoButton = button('Continue with SSO', 'ghost', 'button');
    const passwordField = field('Password', password);
    const forgot = h('a', { href: '/forgot', class: 'small-link' }, 'Forgot password?');
    const ssoNote = h('div', { class: 'notice info', hidden: true });
    let ssoInfo = null;

    if (params.get('error')) error.textContent = params.get('error');

    // When the address belongs to an organisation that enforces SSO, there is no password to type.
    async function checkSso() {
      const v = email.value.trim();
      if (!v.includes('@')) return;
      const res = await fetch(`/auth/sso/check?email=${encodeURIComponent(v)}`).then((r) => r.json()).catch(() => null);
      ssoInfo = res && res.sso ? res : null;
      const enforced = !!(ssoInfo && ssoInfo.enforced);
      passwordField.hidden = enforced;
      forgot.hidden = enforced;
      submit.hidden = enforced;
      password.required = !enforced;
      ssoNote.hidden = !ssoInfo;
      ssoNote.textContent = ssoInfo
        ? (enforced ? `${ssoInfo.organization} signs you in with single sign-on.` : `${ssoInfo.organization} also lets you sign in with single sign-on.`)
        : '';
      ssoButton.classList.toggle('primary', enforced);
      ssoButton.classList.toggle('ghost', !enforced);
    }
    email.addEventListener('blur', checkSso);
    email.addEventListener('change', checkSso);

    ssoButton.addEventListener('click', () => {
      const v = email.value.trim();
      if (!v.includes('@')) { error.textContent = 'Enter your work email first, so we can find your organisation.'; email.focus(); return; }
      location.href = `/auth/sso/start?email=${encodeURIComponent(v)}&next=${encodeURIComponent(next())}`;
    });

    const form = h('form', {
      novalidate: true,
      onsubmit: async (e) => {
        e.preventDefault();
        error.textContent = '';
        if (!email.value.trim() || !password.value) { error.textContent = 'Enter your email and password.'; return; }
        busy(submit, true, 'Signing in…');
        const res = await post('/auth/login', { email: email.value, password: password.value, invite: params.get('invite') || undefined });
        if (res.ok && res.data.mfaRequired) { codeStep(res.data.ticket, next()); return; }
        if (res.ok) { location.href = next(); return; }
        busy(submit, false, true);
        error.textContent = res.data.message || 'Could not sign you in.';
        if (res.data.error === 'use_sso') checkSso();
        password.select();
      },
    },
    field('Email', email),
    passwordField,
    h('div', { class: 'row-end' }, forgot),
    error,
    submit,
    h('div', { class: 'or' }, h('span', null, 'or')),
    ssoNote,
    ssoButton);

    show(
      h('h1', null, 'Welcome back'),
      h('p', { class: 'sub' }, params.get('invite') ? 'Sign in to accept your invitation.' : 'Sign in to your Anchorbase account.'),
      form,
      h('p', { class: 'switch' }, 'New to Anchorbase? ', h('a', { href: `/signup${location.search}` }, 'Create an account')),
      h('p', { class: 'switch small' }, h('a', { href: '/app?key' }, 'Open a project with an owner key instead')));
    if (email.value) checkSso();
  }

  // ---------------------------------------------------------------- Sign up

  function signup() {
    document.title = 'Create your account · Anchorbase';
    const invite = params.get('invite');
    const name = input('name', 'text', { autocomplete: 'name', required: true });
    const email = input('email', 'email', { autocomplete: 'email', required: true, placeholder: 'you@company.com', value: params.get('email') || '', readonly: invite ? true : null });
    const password = input('password', 'password', { autocomplete: 'new-password', required: true, minlength: '10', 'aria-describedby': 'pw-hint' });
    const org = input('organization', 'text', { autocomplete: 'organization', placeholder: 'Optional' });
    const error = errorBox();
    const submit = button(invite ? 'Join and sign in' : 'Create account');
    const hint = h('div', { class: 'hint', id: 'pw-hint' }, 'At least 10 characters. A short sentence is easy to remember and hard to guess.');

    password.addEventListener('input', () => {
      const n = password.value.length;
      hint.classList.toggle('good', n >= 10);
      hint.textContent = n === 0 ? 'At least 10 characters. A short sentence is easy to remember and hard to guess.'
        : n < 10 ? `${10 - n} more character${10 - n === 1 ? '' : 's'}.` : 'Long enough.';
    });

    const form = h('form', {
      novalidate: true,
      onsubmit: async (e) => {
        e.preventDefault();
        error.textContent = '';
        if (!name.value.trim()) { error.textContent = 'Enter your name.'; name.focus(); return; }
        if (!email.value.includes('@')) { error.textContent = 'Enter a valid email address.'; email.focus(); return; }
        if (password.value.length < 10) { error.textContent = 'Use at least 10 characters for your password.'; password.focus(); return; }
        busy(submit, true, 'Creating your account…');
        const res = await post('/auth/signup', {
          name: name.value, email: email.value, password: password.value,
          organization: org.value || undefined, invite: invite || undefined,
        });
        if (res.ok) { location.href = next(); return; }
        busy(submit, false, true);
        error.textContent = res.data.message || 'Could not create your account.';
      },
    },
    field('Your name', name),
    field('Work email', email, invite ? 'The address your invitation was sent to.' : null),
    h('div', { class: 'field' }, h('label', { for: 'password' }, 'Password'), password, hint),
    invite ? null : field('Organisation', org, 'Your team. You can invite people and add more later.'),
    error,
    submit);

    show(
      h('h1', null, invite ? 'Join your team' : 'Create your account'),
      h('p', { class: 'sub' }, invite ? 'You have been invited to an organisation on Anchorbase.' : 'Start with a free project. No card needed.'),
      form,
      h('p', { class: 'switch' }, 'Already have an account? ', h('a', { href: `/login${location.search}` }, 'Sign in')));
  }

  // ---------------------------------------------------------------- Forgot and reset

  function forgot() {
    document.title = 'Reset your password · Anchorbase';
    const email = input('email', 'email', { autocomplete: 'email', required: true, placeholder: 'you@company.com' });
    const error = errorBox();
    const submit = button('Email me a link');
    const form = h('form', {
      novalidate: true,
      onsubmit: async (e) => {
        e.preventDefault();
        error.textContent = '';
        if (!email.value.includes('@')) { error.textContent = 'Enter the email address you signed up with.'; return; }
        busy(submit, true, 'Sending…');
        const res = await post('/auth/forgot', { email: email.value });
        busy(submit, false, true);
        if (!res.ok) { error.textContent = res.data.message || 'Could not send the link.'; return; }
        show(h('h1', null, 'Check your email'),
          notice(`If there is an account for ${email.value.trim()}, we have sent it a link to choose a new password. The link works for one hour.`),
          h('p', { class: 'switch' }, h('a', { href: '/login' }, 'Back to sign in')));
      },
    }, field('Email', email), error, submit);

    show(h('h1', null, 'Forgot your password?'),
      h('p', { class: 'sub' }, 'Enter your email and we will send you a link to choose a new one.'),
      form,
      h('p', { class: 'switch' }, h('a', { href: '/login' }, 'Back to sign in')));
  }

  function reset() {
    document.title = 'Choose a new password · Anchorbase';
    const token = params.get('token');
    if (!token) {
      show(h('h1', null, 'That link is incomplete'), h('p', { class: 'sub' }, 'Open the link from the email again, or ask for a new one.'),
        h('a', { class: 'button primary wide', href: '/forgot' }, 'Ask for a new link'));
      return;
    }
    const password = input('password', 'password', { autocomplete: 'new-password', required: true, minlength: '10' });
    const confirm = input('confirm', 'password', { autocomplete: 'new-password', required: true });
    const error = errorBox();
    const submit = button('Save new password');
    const form = h('form', {
      novalidate: true,
      onsubmit: async (e) => {
        e.preventDefault();
        error.textContent = '';
        if (password.value.length < 10) { error.textContent = 'Use at least 10 characters.'; return; }
        if (password.value !== confirm.value) { error.textContent = 'The two passwords are different.'; confirm.focus(); return; }
        busy(submit, true, 'Saving…');
        const res = await post('/auth/reset', { token, password: password.value });
        if (res.ok && res.data.mfaRequired) { codeStep(res.data.ticket, '/app', 'Password changed. Now the code from your authenticator app.'); return; }
        if (res.ok) {
          show(h('h1', null, 'Password changed'), notice('You are signed in. Other browsers signed in to your account have been signed out.'),
            h('a', { class: 'button primary wide', href: '/app' }, 'Open the studio'));
          return;
        }
        busy(submit, false, true);
        error.textContent = res.data.message || 'Could not change your password.';
      },
    },
    field('New password', password, 'At least 10 characters.'),
    field('Type it again', confirm),
    error, submit);
    show(h('h1', null, 'Choose a new password'), form);
  }

  async function verify() {
    document.title = 'Confirm your email · Anchorbase';
    show(h('h1', null, 'Confirming your email…'));
    const res = await post('/auth/verify', { token: params.get('token') || '' });
    if (res.ok) {
      show(h('h1', null, 'Email confirmed'), notice(`Thanks. ${res.data.email} is confirmed.`),
        h('a', { class: 'button primary wide', href: '/app' }, 'Open the studio'));
    } else {
      show(h('h1', null, 'That link did not work'),
        h('p', { class: 'sub' }, res.data.message || 'It may have expired or been used already.'),
        h('a', { class: 'button primary wide', href: '/app' }, 'Sign in to send a new one'));
    }
  }

  ({ '/login': login, '/signup': signup, '/forgot': forgot, '/reset': reset, '/verify': verify }[view] || login)();

  // Signed in already: the logo goes to the studio rather than the landing page.
  fetch('/auth/me', { credentials: 'same-origin' }).then((r) => (r.ok ? r.json() : null)).then((me) => {
    if (me) document.querySelectorAll('a.logo').forEach((a) => { a.href = '/app'; a.setAttribute('aria-label', 'Anchorbase: open the studio'); });
  }).catch(() => {});

  // Octa, on the silk: looks away while a password is typed, and is sorry when something goes wrong.
  const host = document.querySelector('.auth-octa');
  if (host && window.anchorbaseMascot) {
    const octa = window.anchorbaseMascot(host, { sayAt: 'left', size: window.matchMedia('(max-width: 820px)').matches ? 100 : 230 });
    setTimeout(() => octa.say(view === '/signup' ? 'New here? I’ll keep your agents in line.' : 'Welcome back.', 2800), 900);
    document.addEventListener('focusin', (e) => {
      if (e.target.matches?.('input[type=password]')) { octa.mood('shy'); octa.say('I’m not looking.', 1800); }
    });
    document.addEventListener('focusout', (e) => { if (e.target.matches?.('input[type=password]')) octa.mood('idle'); });
    let lastError = '';
    new MutationObserver(() => {
      const text = [...root.querySelectorAll('[role=alert]')].map((x) => x.textContent.trim()).join(' ');
      if (text && text !== lastError) { octa.mood('sad', 2600); octa.say('Hmm. That didn’t work.', 2400); }
      lastError = text;
    }).observe(root, { subtree: true, childList: true, characterData: true });
  }
})();
