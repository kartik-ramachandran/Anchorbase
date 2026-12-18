import { enc, state } from './core.js';
import { rememberProject, renderRail, show } from './projects.js';
import { renderShell, renderSignIn, signOut, startSession, visibleViews } from './shell.js';
import './octa.js';
import './org.js';
import './home.js';
import './database.js';
import './settings.js';
import './approvals.js';
import './storage.js';
import './realtime.js';
import './agents.js';
import './webhooks.js';
import './layers.js';
import './regions.js';
import './import.js';
import './start-guide.js';
import './graphql.js';
import './sql.js';
import './functions.js';
import './streams.js';
import './app-users.js';
import './audit.js';
import './docs.js';
import './keys.js';
import './palette.js';

// ---------------------------------------------------------------- Start

async function start() {
  const query = new URLSearchParams(location.search);
  if (!state.key) {
    if (query.has('key')) { renderSignIn(); return; }
    const me = await fetch('/auth/me').then((r) => (r.ok ? r.json() : null)).catch(() => null);
    if (me) { await startSession(me); return; }
    location.href = `/login?next=${enc('/app' + location.hash)}`;
    return;
  }
  try {
    const res = await fetch('/v1/me', { headers: { Authorization: `Bearer ${state.key}` } });
    const me = res.ok ? await res.json() : null;
    if (me && me.kind === 'owner') { state.me = me; rememberProject(state.key, me); renderShell(); return; }
  } catch { /* fall through */ }
  signOut('That key is not accepted any more. Sign in again.');
}

window.addEventListener('hashchange', () => {
  const id = location.hash.slice(1);
  if (!state.me || !visibleViews().some((v) => v.id === id) || id === state.view) return;
  state.view = id;
  renderRail();
  show();
});

start();
