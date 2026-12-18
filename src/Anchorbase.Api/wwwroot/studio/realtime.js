import { P, api, authHeaders, btn, codeBlock, enc, field, h, icon, pageHead, pill, plural, shortId, state, toast } from './core.js';
import { page } from './projects.js';

// ---------------------------------------------------------------- Realtime

export async function viewRealtime(main, current) {
  const el = page(main);
  el.append(pageHead('Realtime', 'Live row changes, broadcast messages and presence over one stream. Use this inspector to watch them.'));

  const channel = h('input', { id: 'rt-channel', type: 'text', value: 'room-1' });
  const log = h('ol', { class: 'event-log', 'aria-live': 'polite' });
  const members = h('ul', { class: 'members' }, h('li', { class: 'hint' }, 'Not listening.'));
  const status = h('span', { class: 'status-dot off' }, 'Stopped');
  let controller = null;

  function addEvent(type, data) {
    const when = new Date().toLocaleTimeString('en-NZ');
    let summary = '';
    if (type === 'change') summary = `${data.collection} / ${shortId(data.id)} → ${data.deleted ? 'deleted' : `v${data.version}`} by ${data.updatedBy}`;
    else if (type === 'broadcast') summary = `${data.channel} · ${data.event} from ${data.from}`;
    else if (type === 'presence') summary = `${data.member?.name} ${data.event === 'join' ? 'joined' : 'left'} ${data.channel}`;
    else if (type === 'ready') summary = `Connected at #${data.cursor}`;
    else summary = JSON.stringify(data);
    const details = h('details', null, h('summary', null, pill(type, type === 'change' ? 'applied' : type === 'broadcast' ? 'agent' : 'neutral'), h('span', { class: 'ev-sum' }, summary), h('span', { class: 'hint ev-time' }, when)),
      h('pre', { class: 'json' }, JSON.stringify(data, null, 2)));
    log.prepend(h('li', null, details));
    while (log.children.length > 200) log.lastChild.remove();
  }

  function setMembers(list) {
    members.replaceChildren(...(list.length ? list.map((m) => h('li', null, h('span', { class: 'presence-dot' }), m.name, h('span', { class: 'hint mono' }, ` ${shortId(m.connectionId)}`)))
      : [h('li', { class: 'hint' }, 'Nobody else here.')]));
  }

  async function start() {
    stop();
    controller = new AbortController();
    const ch = channel.value.trim() || 'room-1';
    status.className = 'status-dot on';
    status.textContent = `Listening on ${ch}`;
    toggleBtn.replaceChildren(icon('stop', 16), 'Stop');
    try {
      const res = await fetch(P(`/realtime?channels=${enc(ch)}&presence=${enc(JSON.stringify({ via: 'studio' }))}`), {
        headers: authHeaders(), signal: controller.signal,
      });
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      const reader = res.body.pipeThrough(new TextDecoderStream()).getReader();
      let buffer = '';
      for (;;) {
        const { value, done } = await reader.read();
        if (done) break;
        buffer += value;
        let cut;
        while ((cut = buffer.indexOf('\n\n')) >= 0) {
          const chunk = buffer.slice(0, cut);
          buffer = buffer.slice(cut + 2);
          let event = 'message';
          const data = [];
          for (const line of chunk.split('\n')) {
            if (line.startsWith('event: ')) event = line.slice(7);
            else if (line.startsWith('data: ')) data.push(line.slice(6));
          }
          if (!data.length) continue;
          const parsed = JSON.parse(data.join('\n'));
          if (event === 'presence') setMembers(parsed.members || []);
          if (event !== 'cursor') addEvent(event, parsed);
        }
      }
    } catch (e) {
      if (e.name !== 'AbortError') toast(`Realtime stopped: ${e.message}`);
    }
    if (controller && !controller.signal.aborted) stop();
  }

  function stop() {
    if (controller) controller.abort();
    controller = null;
    status.className = 'status-dot off';
    status.textContent = 'Stopped';
    toggleBtn.replaceChildren(icon('broadcast', 16), 'Start listening');
    members.replaceChildren(h('li', { class: 'hint' }, 'Not listening.'));
  }

  const toggleBtn = btn('Start listening', { kind: 'primary', icon: 'broadcast', onclick: () => (controller ? stop() : start()) });
  state.cleanups.push(stop);

  const evName = h('input', { id: 'bc-event', type: 'text', value: 'hello' });
  const payload = h('textarea', { id: 'bc-payload', rows: 3, class: 'mono' }, '{ "message": "Hi from the studio" }');
  const sendBtn = btn('Send broadcast', {
    onclick: async () => {
      let body;
      try { body = payload.value.trim() ? JSON.parse(payload.value) : null; } catch { toast('The payload is not valid JSON.'); return; }
      const r = await api('POST', P('/realtime/broadcast'), { channel: channel.value.trim() || 'room-1', event: evName.value.trim() || 'message', payload: body });
      toast(r.ok ? `Delivered to ${plural(r.data.delivered, 'listener')}.` : r.data?.message || 'Could not send.');
    },
  });

  el.append(h('div', { class: 'realtime-grid' },
    h('div', { class: 'card' },
      h('div', { class: 'grid-toolbar' },
        h('label', { class: 'inline-label', for: 'rt-channel' }, 'Channel'), channel, toggleBtn, status,
        h('div', { class: 'spacer' }),
        btn('Clear', { small: true, onclick: () => { log.replaceChildren(); } })),
      h('div', { class: 'log-wrap' }, log,
        h('div', { class: 'hint log-empty' }, 'Start listening, then change a row in the table editor, or send a broadcast. Events show up here.'))),
    h('div', { class: 'stack' },
      h('div', { class: 'card pad' }, h('h3', null, 'Who is here'), h('p', { class: 'hint' }, 'Presence on this channel.'), members),
      h('div', { class: 'card pad' }, h('h3', null, 'Broadcast'),
        h('p', { class: 'hint' }, 'Send a message to everyone listening on the channel. Not stored.'),
        field('Event', evName, null, 'bc-event'),
        field('Payload (JSON)', payload, null, 'bc-payload'),
        sendBtn),
      h('div', { class: 'card pad' }, h('h3', null, 'From code'),
        codeBlock(`curl -N "${location.origin}${P('/realtime?channels=room-1')}" \\\n  -H "Authorization: Bearer $ANCHORBASE_KEY"`, 'Subscribe')))));
  void current;
}
