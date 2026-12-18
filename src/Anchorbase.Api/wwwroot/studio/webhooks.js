import { P, api, btn, codeBlock, confirmInline, copyText, drawer, empty, enc, field, fmtTime, h, icon, loading, pageHead, pill, toast } from './core.js';
import { page, show } from './projects.js';

// ---------------------------------------------------------------- Webhooks

export async function viewWebhooks(main, current) {
  const el = page(main);
  el.append(pageHead('Webhooks', 'Send every row change and file upload to a URL, signed, in order, retried until it lands.',
    btn('Add webhook', { kind: 'primary', icon: 'plus', onclick: () => webhookDrawer() })));
  const body = h('div', null, loading());
  el.append(body);

  const res = await api('GET', P('/webhooks'));
  if (!current()) return;
  const hooks = res.data || [];
  if (hooks.length === 0) {
    body.replaceChildren(empty('No webhooks yet', 'Add one to send changes to another system as they happen.'));
    return;
  }

  body.replaceChildren(h('div', { class: 'stack' }, hooks.map((w) => {
    const actions = h('div', { class: 'row-gap' });
    actions.append(
      btn(w.active ? 'Pause' : 'Resume', {
        small: true,
        onclick: async () => {
          const r = await api('POST', P(`/webhooks/${enc(w.id)}/${w.active ? 'pause' : 'resume'}`));
          toast(r.ok ? (w.active ? 'Paused.' : 'Resumed.') : r.data?.message || 'Could not change it.');
          show();
        },
      }),
      btn('Deliveries', { small: true, onclick: () => deliveriesDrawer(w) }),
      btn('Delete', {
        small: true, kind: 'danger',
        onclick: () => confirmInline(actions, 'Delete webhook', async () => {
          const r = await api('DELETE', P(`/webhooks/${enc(w.id)}`));
          toast(r.ok ? 'Deleted.' : r.data?.message || 'Could not delete.');
          show();
        }),
      }));
    return h('article', { class: 'card pad' },
      h('div', { class: 'proposal-head' }, icon('webhooks-logo', 16), h('span', { class: 'proposal-title mono cell', title: w.url }, w.url),
        pill(w.active ? 'active' : 'paused', w.active ? 'applied' : 'neutral'), h('div', { class: 'spacer' }), actions),
      h('div', { class: 'hint' }, w.collections.length ? `Sends: ${w.collections.join(', ')}` : 'Sends: every table and bucket',
        ` · delivered up to #${w.lastSeq}`),
      w.lastError ? h('div', { class: 'warning' }, `Last attempt failed: ${w.lastError}. ${w.failures} in a row`,
        w.nextAttemptAt ? `; next try ${fmtTime(w.nextAttemptAt)}.` : '.') : null);
  })));
}

export async function webhookDrawer() {
  const [cols, buckets] = await Promise.all([api('GET', P('/collections')), api('GET', P('/buckets'))]);
  const targets = [...(cols.data || []).map((c) => c.name), ...(buckets.data || []).map((b) => `bucket:${b.name}`)];
  drawer('Add webhook', 'We POST JSON to this URL with an X-Anchorbase-Signature header you can check with the secret.', ({ body, foot, close }) => {
    const url = h('input', { id: 'w-url', type: 'text', placeholder: 'https://example.com/hooks/anchorbase' });
    const picked = new Set();
    const chips = h('div', { class: 'chips', role: 'group', 'aria-label': 'What to send' },
      targets.length ? targets.map((t) => h('button', {
        type: 'button', class: 'chip', 'aria-pressed': 'false',
        onclick: (e) => {
          if (picked.has(t)) picked.delete(t); else picked.add(t);
          e.currentTarget.setAttribute('aria-pressed', String(picked.has(t)));
        },
      }, t)) : h('span', { class: 'hint' }, 'No tables or buckets yet.'));
    const error = h('div', { class: 'error-text', role: 'alert' });
    const result = h('div');
    const submit = btn('Add webhook', {
      kind: 'primary',
      onclick: async () => {
        if (!url.value.trim()) { error.textContent = 'Give it a URL.'; return; }
        submit.disabled = true;
        error.textContent = '';
        const r = await api('POST', P('/webhooks'), { url: url.value.trim(), collections: [...picked] });
        submit.disabled = false;
        if (!r.ok) { error.textContent = r.data?.message || 'Could not add it.'; return; }
        submit.hidden = true;
        result.replaceChildren(h('div', { class: 'secret', role: 'status' },
          h('strong', null, 'Signing secret'),
          h('div', { class: 'hint' }, 'Shown this once. Store it with the receiving system.'),
          h('code', null, r.data.secret),
          btn('Copy secret', { small: true, icon: 'copy', onclick: () => copyText(r.data.secret) })));
        show();
      },
    });
    body.append(
      field('URL', url, null, 'w-url'),
      h('div', { class: 'group' }, h('div', { class: 'field' }, 'What to send'), h('div', { class: 'hint field-hint' }, 'Pick none to send everything.'), chips),
      error, result,
      h('div', { class: 'section-title' }, 'Checking the signature'),
      codeBlock('signature = HMAC_SHA256(secret, timestamp + "." + body)\n# header: X-Anchorbase-Signature: t=<timestamp>,v1=<hex signature>'));
    foot.append(btn('Close', { onclick: close }), submit);
  });
}

export async function deliveriesDrawer(w) {
  const res = await api('GET', P(`/webhooks/${enc(w.id)}/deliveries`));
  const items = res.data || [];
  drawer('Deliveries', w.url, ({ body, foot, close }) => {
    body.append(items.length === 0
      ? h('div', { class: 'hint' }, 'Nothing sent yet. Change a row to trigger one.')
      : h('table', null,
        h('thead', null, h('tr', null, h('th', null, 'When'), h('th', null, 'Changes'), h('th', null, 'Result'))),
        h('tbody', null, items.map((d) => h('tr', null,
          h('td', { class: 'nowrap' }, fmtTime(d.at)),
          h('td', null, `#${d.fromSeq}–#${d.toSeq} (${d.count})`),
          h('td', null, pill(d.succeeded ? `${d.statusCode}` : 'failed', d.succeeded ? 'applied' : 'rejected'),
            d.error ? h('div', { class: 'hint' }, d.error) : null, h('div', { class: 'hint' }, `${d.durationMs} ms`)))))));
    foot.append(btn('Close', { onclick: close }));
  });
}
