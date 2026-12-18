// The command palette: Ctrl+K (or ⌘K, or /) anywhere in the studio. Go to any screen, run a common action, or
// search the project: its tables by name and its rows by any value. Rows come from the server's search, which shows
// only what this person may see.
import { api, enc, h, icon, P, state } from './core.js';
import { go, show, storedProjects, openProject } from './projects.js';
import { signOut, visibleViews } from './shell.js';

let open = null; // { close } while the palette is showing.

/** The topbar button that opens it, with its shortcut. */
export function paletteButton() {
  const mac = /Mac|iPhone|iPad/.test(navigator.platform);
  return h('button', { type: 'button', class: 'palette-btn', 'aria-label': 'Search and commands', title: `Search and commands (${mac ? '⌘K' : 'Ctrl+K'})`, onclick: openPalette },
    icon('magnifying-glass', 15), h('span', { class: 'hide-phone' }, 'Search'), h('kbd', { class: 'hide-phone' }, mac ? '⌘K' : 'Ctrl K'));
}

const typing = (el) => el && (el.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(el.tagName));

document.addEventListener('keydown', (e) => {
  if (!state.me) return;
  if ((e.key === 'k' || e.key === 'K') && (e.ctrlKey || e.metaKey) && !e.altKey) {
    e.preventDefault();
    if (open) open.close(); else openPalette();
  } else if (e.key === '/' && !open && !typing(document.activeElement) && !document.querySelector('.drawer')) {
    e.preventDefault();
    openPalette();
  }
});

function commands() {
  const list = visibleViews().map((v) => ({ kind: 'Go to', label: v.label, icon: v.icon, run: () => go(v.id), words: v.id }));
  list.push(
    { kind: 'Action', label: 'Switch light or dark theme', icon: 'moon', run: () => document.querySelector('[data-theme-toggle]')?.click(), words: 'theme dark light mode' },
    { kind: 'Action', label: 'Sign out', icon: 'sign-out', run: () => signOut(), words: 'log out leave' });
  if (!state.session) {
    for (const p of storedProjects().filter((x) => x.id !== state.me.project.id)) {
      list.push({ kind: 'Project', label: `Open ${p.name}`, icon: 'folder', run: () => openProject(p.key), words: `${p.id} switch project` });
    }
  }
  return list;
}

/** Every word typed appears somewhere in the label or its extra words, in any order and case. */
const matches = (c, q) => {
  const hay = `${c.label} ${c.words || ''}`.toLowerCase();
  return q.toLowerCase().split(/\s+/).filter(Boolean).every((w) => hay.includes(w));
};

function openTable(name, id) {
  const t = state.tables;
  t.schema = name.includes('.') ? name.split('.')[0] : 'public';
  t.collection = name;
  t.selected = id || null;
  t.search = '';
  if (state.view === 'tables') show(); else go('tables');
}

export function openPalette() {
  if (open || !state.me) return;
  const back = document.activeElement;
  const input = h('input', {
    type: 'text', class: 'palette-input', placeholder: 'Search tables and rows, or type a command', 'aria-label': 'Search and commands',
    role: 'combobox', 'aria-expanded': 'true', 'aria-controls': 'palette-list', 'aria-autocomplete': 'list', autocomplete: 'off', spellcheck: 'false',
  });
  const listEl = h('div', { id: 'palette-list', class: 'palette-list', role: 'listbox', 'aria-label': 'Results' });
  const status = h('div', { class: 'palette-status hint', 'aria-live': 'polite' });
  const box = h('div', { class: 'palette', role: 'dialog', 'aria-modal': 'true', 'aria-label': 'Search and commands' },
    h('div', { class: 'palette-field' }, icon('magnifying-glass', 17), input, h('kbd', null, 'Esc')),
    listEl, status);
  const scrim = h('div', { class: 'palette-scrim', onclick: (e) => { if (e.target === scrim) close(); } }, box);

  let items = [];
  let active = 0;
  let found = { tables: [], rows: [] };
  let searched = '';
  let timer = null;
  let ticket = 0;

  function close() {
    clearTimeout(timer);
    scrim.remove();
    document.removeEventListener('keydown', onKey, true);
    open = null;
    if (back && document.contains(back)) back.focus({ preventScroll: true });
  }

  function pick(i) {
    const item = items[i];
    if (!item) return;
    close();
    item.run();
  }

  function draw() {
    const q = input.value.trim();
    const cmds = q ? commands().filter((c) => matches(c, q)) : commands().filter((c) => c.kind !== 'Action').slice(0, 8);
    const fromServer = q === searched ? [
      ...found.tables.map((t) => ({ kind: 'Table', label: t.name, detail: t.description, icon: 'table', run: () => openTable(t.name) })),
      ...found.rows.map((r) => ({ kind: 'Row', label: `${r.collection} · ${r.id}`, detail: r.snippet, icon: 'list-magnifying-glass', run: () => openTable(r.collection, r.id) })),
    ] : [];
    items = [...cmds.slice(0, 10), ...fromServer];
    if (active >= items.length) active = Math.max(0, items.length - 1);

    let lastKind = null;
    listEl.replaceChildren(...items.flatMap((item, i) => {
      const out = [];
      if (item.kind !== lastKind) { out.push(h('div', { class: 'palette-group', role: 'presentation' }, item.kind === 'Go to' ? 'Go to' : `${item.kind}s`)); lastKind = item.kind; }
      out.push(h('div', {
        id: `palette-${i}`, class: 'palette-item', role: 'option', 'aria-selected': String(i === active),
        onclick: () => pick(i), onmousemove: () => { if (active !== i) { active = i; mark(); } },
      }, icon(item.icon, 16), h('span', { class: 'palette-label' }, item.label), item.detail ? h('span', { class: 'palette-detail hint' }, item.detail) : null));
      return out;
    }));
    mark();
    status.textContent = q.length >= 2 && q !== searched ? 'Searching…'
      : q && !items.length ? `Nothing matches “${q}”.` : '';
  }

  function mark() {
    listEl.querySelectorAll('.palette-item').forEach((el) => el.setAttribute('aria-selected', String(el.id === `palette-${active}`)));
    const el = document.getElementById(`palette-${active}`);
    input.setAttribute('aria-activedescendant', el ? el.id : '');
    el?.scrollIntoView({ block: 'nearest' });
  }

  async function search(q) {
    const mine = ++ticket;
    const res = await api('GET', P(`/search?q=${enc(q)}&limit=12`)).catch(() => null);
    if (mine !== ticket || !open) return;
    found = res?.ok ? res.data : { tables: [], rows: [] };
    searched = q;
    draw();
  }

  function onKey(e) {
    if (e.key === 'Escape') { e.preventDefault(); e.stopPropagation(); close(); return; }
    if (e.key === 'ArrowDown' || e.key === 'ArrowUp') {
      e.preventDefault();
      if (items.length) { active = (active + (e.key === 'ArrowDown' ? 1 : -1) + items.length) % items.length; mark(); }
      return;
    }
    if (e.key === 'Enter') { e.preventDefault(); pick(active); return; }
    if (e.key === 'Tab') { e.preventDefault(); input.focus(); } // Focus stays in the palette.
  }

  input.addEventListener('input', () => {
    active = 0;
    const q = input.value.trim();
    clearTimeout(timer);
    if (q.length >= 2) timer = setTimeout(() => search(q), 180);
    else { ticket++; searched = ''; found = { tables: [], rows: [] }; }
    draw();
  });

  document.addEventListener('keydown', onKey, true);
  document.body.append(scrim);
  open = { close };
  draw();
  input.focus();
}
