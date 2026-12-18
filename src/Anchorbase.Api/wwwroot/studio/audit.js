import { P, api, authHeaders, btn, confirmInline, field, fmtTime, h, iconBtn, pageHead, pill, seg, shortId, state, toast, toggle } from './core.js';
import { page, show } from './projects.js';

// ---------------------------------------------------------------- Audit

export async function viewAudit(main, current) {
  const el = page(main);
  const banner = h('div', { class: 'banner neutral' }, 'Checking the audit chain…');
  const tbody = h('tbody');
  const more = h('div', { class: 'load-more' });

  const pal = h('div', { class: 'audit-octa' });
  const octa = window.anchorbaseMascot ? window.anchorbaseMascot(pal, { size: 70, sayAt: 'left', mood: 'thinking' }) : null;
  el.append(
    pageHead('Audit log', 'Every change to this project, by people and agents. The check below finds any change made around it.', pal),
    banner,
    proofPanel(current),
    h('div', { class: 'card' }, h('div', { class: 'table-wrap' }, h('table', { class: 'audit-table' },
      h('thead', null, h('tr', null,
        h('th', null, '#'), h('th', { class: 'hide-phone' }, 'When'), h('th', null, 'Who'), h('th', null, 'Action'),
        h('th', { class: 'hide-phone' }, 'Target'), h('th', { class: 'hide-narrow' }, 'Detail'), h('th', null, ''))),
      tbody)), more));

  async function verify() {
    banner.className = 'banner neutral';
    banner.replaceChildren('Checking the audit chain…');
    octa?.mood('thinking');
    const res = await api('GET', P('/audit/verify'));
    if (!current()) return;
    const v = res.data;
    if (octa && v.valid) octa.mood('idle').mood('happy', 2400).say('Every entry checks out.', 2800);
    else if (octa) octa.mood('alert').say(v.rows ? 'Someone changed rows outside Anchorbase.' : 'The chain is broken.', 4200);
    const again = btn('Verify again', { small: true, onclick: verify });
    if (v.valid) {
      banner.className = 'banner ok';
      banner.replaceChildren(h('span', null, h('strong', null, 'All accounted for. '),
        `${v.entries.toLocaleString()} entries in an unbroken chain, and all ${v.rows.checked.toLocaleString()} rows match it. Head `, h('code', null, `${v.head.slice(0, 16)}…`),
        v.erased ? `. ${v.erased.toLocaleString()} entries had their data erased on request${v.erasedUnchecked ? ` (${v.erasedUnchecked} from before erasure kept digests: their place in the chain is checked, their contents cannot be)` : ''}.` : ''), again);
    } else if (v.rows) {
      banner.className = 'banner bad';
      const list = v.rows.problems.slice(0, 10);
      banner.replaceChildren(h('div', null,
        h('strong', null, 'Changed outside Anchorbase. '), v.problem,
        h('ul', { class: 'row-problems' }, list.map((r) => h('li', null, h('code', null, `${r.collection}/${r.id}`), ': ', r.problem))),
        v.rows.problems.length > list.length || v.rows.more ? h('span', { class: 'hint' }, 'And more.') : null), again);
    } else {
      banner.className = 'banner bad';
      banner.replaceChildren(h('span', null, h('strong', null, 'Chain broken'),
        v.brokenAtSeq != null ? ` at #${v.brokenAtSeq}` : '', `: ${v.problem}`), again);
    }
  }

  async function loadBefore(beforeSeq) {
    const after = Math.max(0, beforeSeq - 101);
    const limit = beforeSeq - 1 - after;
    if (limit <= 0) { more.replaceChildren(h('span', { class: 'hint' }, 'The log is empty.')); return; }
    const res = await api('GET', P(`/audit?after=${after}&limit=${limit}`));
    if (!current()) return;
    const entries = (res.data || []).slice().reverse();
    tbody.append(...entries.map((e) => h('tr', null,
      h('td', { class: 'mono hint' }, e.seq),
      h('td', { class: 'hide-phone nowrap' }, fmtTime(e.at)),
      h('td', { class: 'who-cell' }, e.actorName, ' ', pill(e.actorKind)),
      h('td', null,
        h('div', { class: 'mono nowrap' }, e.action, e.erasedAt ? [' ', pill('erased', 'neutral')] : null),
        h('div', { class: 'show-phone hint' }, fmtTime(e.at))),
      h('td', { class: 'hide-phone cell', title: [e.collection, e.recordId].filter(Boolean).join('/') },
        e.collection ? `${e.collection}${e.recordId ? ` / ${shortId(e.recordId)}` : ''}` : '—'),
      h('td', { class: 'hide-narrow cell hint', title: e.detail || '' }, e.detail || ''),
      h('td', { class: 'row-actions' }, undoable(e) ? undoButton(e) : null))));
    state.audit.oldest = after + 1;
    more.replaceChildren(after > 0
      ? btn('Load older entries', { onclick: () => loadBefore(state.audit.oldest) })
      : h('span', { class: 'hint' }, 'Start of the log.'));
  }

  const fresh = await api('GET', P(''));
  if (!current()) return;
  state.me.project = fresh.data;
  await Promise.all([verify(), loadBefore(state.me.project.lastSeq + 1)]);
}

/** Row changes can be undone; the undo is itself a change, with its own entry. */
const undoable = (e) => /^record\.(created|updated|deleted)$/.test(e.action) && e.collection && e.recordId && !e.erasedAt;

function undoButton(e) {
  const cell = h('span');
  cell.append(btn('Undo', {
    small: true, icon: 'arrow-counter-clockwise', title: `Reverse change #${e.seq}`,
    onclick: () => confirmInline(cell, 'Undo this change', async () => {
      const r = await api('POST', P(`/audit/${e.seq}/undo`), { reason: `Undo of #${e.seq} from the audit log` });
      const d = r.data || {};
      toast(d.status === 'undone' ? `Undone: ${e.collection}/${e.recordId} is back as it was.`
        : d.status === 'pending_approval' ? 'The undo waits for approval, like any other change.'
          : d.message || 'Could not undo it.');
      show();
    }),
  }));
  return cell;
}

/** Downloads an authenticated response as a file. */
async function download(path, filename) {
  const res = await fetch(path, { headers: authHeaders() });
  if (!res.ok) { toast('Could not download it.'); return; }
  const url = URL.createObjectURL(await res.blob());
  const a = h('a', { href: url, download: filename });
  document.body.append(a);
  a.click();
  a.remove();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

/**
 * Proof that stands outside the database (signed anchors of the chain's head), and the log on its way out: downloads
 * for a SIEM, and sinks that stream it there as it grows.
 */
function proofPanel(current) {
  const anchors = h('div', { class: 'proof-anchors' }, h('span', { class: 'hint' }, 'Loading anchors…'));
  const sinks = h('div', { class: 'sink-list' });
  const panel = h('details', { class: 'card pad proof-panel' },
    h('summary', null, h('strong', null, 'Proof and export'), h('span', { class: 'hint' }, ' · signed anchors, downloads, SIEM streaming')),
    h('div', { class: 'proof-grid' },
      h('section', null, h('h4', null, 'Signed anchors'),
        h('p', { class: 'hint' }, 'After each scheduled check the head of the chain is signed and published where the database cannot reach. Rewriting the log, even all of it, no longer matches them.'),
        anchors),
      h('section', null, h('h4', null, 'Download for a SIEM'),
        h('p', { class: 'hint' }, 'The whole log, one event per line. Row data is left out.'),
        h('div', { class: 'row-gap' },
          btn('NDJSON', { small: true, icon: 'download-simple', onclick: () => download(P('/audit/export'), `audit-${state.me.project.id}.ndjson`) }),
          btn('CEF', { small: true, icon: 'download-simple', onclick: () => download(P('/audit/export?format=cef'), `audit-${state.me.project.id}.cef`) }))),
      h('section', { class: 'wide' }, h('h4', null, 'Streaming to a SIEM'),
        h('p', { class: 'hint' }, 'New entries are sent every few seconds: Splunk (HTTP Event Collector), Datadog, any collector taking NDJSON, or CEF.'),
        sinks)));

  async function loadAnchors() {
    const r = await api('GET', P('/audit/anchors?limit=1'));
    if (!current()) return;
    const last = (r.data || [])[0];
    anchors.replaceChildren(
      last ? h('div', null, 'Last anchor: entry ', h('strong', null, `#${last.seq}`), `, ${fmtTime(last.at)}`, last.location ? h('div', { class: 'hint mono cell', title: last.location }, last.location) : h('div', { class: 'hint' }, 'Kept in this database only.'))
        : h('div', { class: 'hint' }, 'No anchors yet.'),
      h('div', { class: 'row-gap' },
        btn('Anchor now', { small: true, onclick: async () => { const x = await api('POST', P('/audit/anchors')); toast(x.ok ? 'The head is signed and published.' : x.data?.message || 'Could not anchor.'); loadAnchors(); } }),
        btn('Check anchors', { small: true, onclick: async () => {
          const x = await api('GET', P('/audit/anchors/verify'));
          const v = x.data || {};
          toast(v.valid ? `All ${v.anchors} anchors match the log (${v.published} published).` : `Anchors do not match: ${(v.problems || [])[0] || 'see the API'}`);
        } })));
  }

  async function loadSinks() {
    const r = await api('GET', P('/audit/sinks'));
    if (!current()) return;
    if (!r.ok) { sinks.replaceChildren(h('p', { class: 'hint' }, r.data?.message || 'Only owners set up streaming.')); return; }
    sinks.replaceChildren(
      ...(r.data || []).map((x) => h('div', { class: 'sink' },
        h('div', null, h('strong', null, x.name), ' ', pill(x.format, 'neutral'), x.includeData ? [' ', pill('with data', 'neutral')] : null,
          h('div', { class: 'hint mono cell' }, x.url),
          h('div', { class: `hint ${x.lastError ? 'error-text' : ''}` }, x.lastError || (x.lastSentAt ? `Up to entry #${x.cursor}, sent ${fmtTime(x.lastSentAt)}` : 'Nothing sent yet.'))),
        iconBtn('trash', `Stop streaming to ${x.name}`, async () => { await api('DELETE', P(`/audit/sinks/${encodeURIComponent(x.id)}`)); loadSinks(); }))),
      sinkForm(P('/audit/sinks'), loadSinks));
  }

  panel.addEventListener('toggle', () => { if (panel.open && !panel.dataset.loaded) { panel.dataset.loaded = '1'; loadAnchors(); loadSinks(); } }, { once: false });
  return panel;
}

/** Adds a sink: where, in which format, and the header that authorises it. Shared with the organisation's log. */
export function sinkForm(path, after) {
  let format = 'splunk';
  let includeData = false;
  const url = h('input', { type: 'url', id: 'sink-url', placeholder: 'https://…' });
  const header = h('input', { type: 'text', id: 'sink-header', value: 'Authorization' });
  const value = h('input', { type: 'password', id: 'sink-value', placeholder: 'Splunk <token>', autocomplete: 'off' });
  const formatWrap = h('div');
  const hints = { splunk: ['Authorization', 'Splunk <token>'], datadog: ['DD-API-KEY', 'your Datadog API key'], ndjson: ['Authorization', 'Bearer …'], cef: ['Authorization', 'Bearer …'] };
  const renderFormat = () => formatWrap.replaceChildren(seg(['splunk', 'datadog', 'ndjson', 'cef'], format, (f) => {
    format = f; [header.value, value.placeholder] = hints[f]; renderFormat();
  }, 'Format'));
  renderFormat();
  return h('div', { class: 'sink-form' },
    field('Collector address', url, null, 'sink-url'),
    formatWrap,
    h('div', { class: 'two-col' }, field('Header', header, null, 'sink-header'), field('Its value', value, 'Kept encrypted; never shown again.', 'sink-value')),
    toggle('Include each change\'s data', false, (v) => { includeData = v; }, 'Off by default: logs often travel further than the data should.'),
    btn('Start streaming', { kind: 'primary', small: true, onclick: async () => {
      const r = await api('POST', path, { url: url.value.trim(), format, headerName: header.value.trim() || null, headerValue: value.value || null, includeData });
      if (!r.ok) { toast(r.data?.message || 'Could not add it.'); return; }
      toast('Streaming from now on.');
      after();
    } }));
}
