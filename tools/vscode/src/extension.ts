import * as vscode from 'vscode';
import { AnchorbaseClient, ApiError, GoldView, Proposal, Table } from './client';
import { Node, ProjectTree } from './tree';

const KEY_SECRET = 'anchorbase.projectKey';
const PROJECT_STATE = 'anchorbase.projectId';

let client: AnchorbaseClient | undefined;
let projectId: string | undefined;

export async function activate(context: vscode.ExtensionContext) {
  const tree = new ProjectTree(() => (client && projectId ? { client, projectId } : undefined));
  context.subscriptions.push(vscode.window.registerTreeDataProvider('anchorbase.project', tree));

  const url = () => vscode.workspace.getConfiguration('anchorbase').get<string>('url', 'http://localhost:5310').replace(/\/+$/, '');

  async function setConnected(c: AnchorbaseClient | undefined, id: string | undefined) {
    client = c;
    projectId = id;
    await vscode.commands.executeCommand('setContext', 'anchorbase.connected', !!c);
    tree.refresh();
  }

  /** Runs an action, turning API errors into messages; a 421 offers to switch to the region that holds the project. */
  async function run(action: () => Promise<void>) {
    try {
      await action();
    } catch (e) {
      if (e instanceof ApiError && e.status === 421 && e.endpoint) {
        const pick = await vscode.window.showWarningMessage(`${e.message}`, `Use ${e.endpoint}`);
        if (pick) {
          await vscode.workspace.getConfiguration('anchorbase').update('url', e.endpoint, vscode.ConfigurationTarget.Global);
          await reconnect();
        }
        return;
      }
      vscode.window.showErrorMessage(`Anchorbase: ${(e as Error).message}`);
    }
  }

  async function reconnect() {
    const key = await context.secrets.get(KEY_SECRET);
    if (!key) { await setConnected(undefined, undefined); return; }
    const c = new AnchorbaseClient(url(), key);
    try {
      const me = await c.me();
      await context.globalState.update(PROJECT_STATE, me.project.id);
      await setConnected(c, me.project.id);
    } catch (e) {
      await setConnected(undefined, undefined);
      if (e instanceof ApiError && e.status === 421 && e.endpoint) {
        const pick = await vscode.window.showWarningMessage(`This key's project lives in another region.`, `Use ${e.endpoint}`);
        if (pick) {
          await vscode.workspace.getConfiguration('anchorbase').update('url', e.endpoint, vscode.ConfigurationTarget.Global);
          await reconnect();
        }
      } else {
        vscode.window.showWarningMessage(`Anchorbase: could not connect to ${url()}: ${(e as Error).message}`);
      }
    }
  }

  const need = () => {
    if (!client || !projectId) throw new Error('Connect to a project first (Anchorbase: Connect to a project).');
    return { c: client, id: projectId };
  };

  const register = (id: string, fn: (...args: any[]) => Promise<void>) =>
    context.subscriptions.push(vscode.commands.registerCommand(id, (...args) => run(() => fn(...args))));

  register('anchorbase.connect', async () => {
    const address = await vscode.window.showInputBox({ prompt: 'Address of the Anchorbase deployment', value: url(), ignoreFocusOut: true });
    if (!address) return;
    const key = await vscode.window.showInputBox({
      prompt: 'Project key (owner or agent key). Kept in VS Code’s secret storage, never in settings.',
      password: true, ignoreFocusOut: true, placeHolder: 'ab_…',
    });
    if (!key) return;
    await vscode.workspace.getConfiguration('anchorbase').update('url', address.replace(/\/+$/, ''), vscode.ConfigurationTarget.Global);
    const c = new AnchorbaseClient(address, key.trim());
    const me = await c.me();
    if (!me.project) throw new Error('That key does not belong to a project (the platform admin key cannot read project data).');
    await context.secrets.store(KEY_SECRET, key.trim());
    await context.globalState.update(PROJECT_STATE, me.project.id);
    await setConnected(c, me.project.id);
    vscode.window.showInformationMessage(`Connected to ${me.project.name} (${me.project.region}) as ${me.name}.`);
  });

  register('anchorbase.disconnect', async () => {
    await context.secrets.delete(KEY_SECRET);
    await setConnected(undefined, undefined);
  });

  register('anchorbase.refresh', async () => tree.refresh());

  register('anchorbase.openRows', async (node?: Node) => {
    const { c, id } = need();
    const table = (node?.payload as Table | undefined)?.name ?? await pickTable(c, id);
    if (!table) return;
    const limit = vscode.workspace.getConfiguration('anchorbase').get<number>('rows', 50);
    const rows = await c.rows(id, table, limit);
    await showJson(`${table} (newest ${rows.length})`, rows);
  });

  register('anchorbase.openGold', async (node?: Node) => {
    const { c, id } = need();
    const name = (node?.payload as GoldView | undefined)?.name ?? await pickGold(c, id);
    if (!name) return;
    await showJson(`gold ${name}`, await c.readGold(id, name));
  });

  register('anchorbase.verifyGold', async (node?: Node) => {
    const { c, id } = need();
    const name = (node?.payload as GoldView | undefined)?.name ?? await pickGold(c, id);
    if (!name) return;
    const r = await c.verifyGold(id, name);
    if (r.valid) vscode.window.showInformationMessage(`${name} matches the audit chain (built to #${r.builtToSeq}).`);
    else vscode.window.showWarningMessage(`${name} does not match the audit chain: ${r.problems.join(' ')}`);
  });

  register('anchorbase.runSql', async () => {
    const { c, id } = need();
    const editor = vscode.window.activeTextEditor;
    let query = editor ? (editor.selection.isEmpty ? editor.document.getText() : editor.document.getText(editor.selection)) : '';
    if (!query.trim()) query = await vscode.window.showInputBox({ prompt: 'Read-only SQL over this project’s silver tables', ignoreFocusOut: true }) ?? '';
    if (!query.trim()) return;
    const result = await c.sql(id, query);
    showResults(context, query, result);
  });

  register('anchorbase.search', async (node?: Node) => {
    const { c, id } = need();
    let table = (node?.payload as Table | undefined)?.name;
    if (!table) {
      const tables = (await c.tables(id)).filter((t) => t.fields.some((f) => f.type === 'vector'));
      if (tables.length === 0) { vscode.window.showInformationMessage('No table has a vector field yet. Add one with "embed from" to search by meaning.'); return; }
      table = tables.length === 1 ? tables[0].name : await vscode.window.showQuickPick(tables.map((t) => t.name), { placeHolder: 'Table to search' });
    }
    if (!table) return;
    const text = await vscode.window.showInputBox({ prompt: `Search ${table} by meaning`, ignoreFocusOut: true });
    if (!text) return;
    const r = await c.search(id, table, text, 20);
    const pick = await vscode.window.showQuickPick(r.hits.map((h) => ({
      label: h.record.id,
      description: `score ${h.score.toFixed(3)}`,
      detail: Object.entries(h.record.data).filter(([, v]) => typeof v === 'string').slice(0, 3).map(([k, v]) => `${k}: ${v}`).join(' · '),
      hit: h,
    })), { placeHolder: `${r.hits.length} results (${r.method}${r.embedder ? `, ${r.embedder}` : ''})`, matchOnDetail: true });
    if (pick) await showJson(`${table}/${pick.hit.record.id}`, pick.hit.record);
  });

  register('anchorbase.approve', async (node?: Node) => {
    const { c, id } = need();
    const p = node?.payload as Proposal;
    const note = await vscode.window.showInputBox({ prompt: `Approve ${p.operation} of ${p.collection}/${p.recordId}? Optional note.`, ignoreFocusOut: true });
    if (note === undefined) return;
    await c.decide(id, p.id, 'approve', note || undefined);
    vscode.window.showInformationMessage(`Approved ${p.collection}/${p.recordId}.`);
    tree.refresh();
  });

  register('anchorbase.reject', async (node?: Node) => {
    const { c, id } = need();
    const p = node?.payload as Proposal;
    const note = await vscode.window.showInputBox({ prompt: `Reject ${p.operation} of ${p.collection}/${p.recordId}? Say why (the agent sees it).`, ignoreFocusOut: true });
    if (note === undefined) return;
    await c.decide(id, p.id, 'reject', note || undefined);
    vscode.window.showInformationMessage(`Rejected ${p.collection}/${p.recordId}.`);
    tree.refresh();
  });

  register('anchorbase.verifyAudit', async () => {
    const { c, id } = need();
    const r = await c.verifyAudit(id);
    if (r.valid) vscode.window.showInformationMessage(`The audit chain holds (${r.entries} entries, head ${r.head.slice(0, 16)}…) and every row matches it.`);
    else if (r.rows) vscode.window.showErrorMessage(`${r.problem} ${r.rows.problems.slice(0, 3).map((p) => `${p.collection}/${p.id}: ${p.problem}`).join(' ')}`);
    else vscode.window.showErrorMessage(`The audit chain is broken at entry ${r.brokenAtSeq}: ${r.problem}`);
  });

  register('anchorbase.openStudio', async () => {
    await vscode.env.openExternal(vscode.Uri.parse(`${url()}/app`));
  });

  register('anchorbase.configureMcp', async () => {
    const folder = vscode.workspace.workspaceFolders?.[0];
    if (!folder) throw new Error('Open a folder first: the MCP settings go in its .vscode/mcp.json.');
    const file = vscode.Uri.joinPath(folder.uri, '.vscode', 'mcp.json');
    let config: any = {};
    try { config = JSON.parse(new TextDecoder().decode(await vscode.workspace.fs.readFile(file))); } catch { /* new file */ }
    config.inputs = (config.inputs ?? []).filter((i: any) => i.id !== 'anchorbase-key');
    // The key is asked for when an agent first connects, and kept by VS Code; it is never written to this file.
    config.inputs.push({ type: 'promptString', id: 'anchorbase-key', description: 'Anchorbase project key (an agent key is safest)', password: true });
    config.servers = { ...(config.servers ?? {}), anchorbase: { type: 'http', url: `${url()}/mcp`, headers: { Authorization: 'Bearer ${input:anchorbase-key}' } } };
    await vscode.workspace.fs.writeFile(file, new TextEncoder().encode(JSON.stringify(config, null, 2) + '\n'));
    const doc = await vscode.workspace.openTextDocument(file);
    await vscode.window.showTextDocument(doc);
    vscode.window.showInformationMessage('Added Anchorbase to .vscode/mcp.json. Agents in VS Code can now use its tools, under the key’s grants; changes that need approval wait for a person.');
  });

  await reconnect();
}

export function deactivate() {}

async function pickTable(c: AnchorbaseClient, id: string) {
  const tables = await c.tables(id);
  return vscode.window.showQuickPick(tables.map((t) => t.name), { placeHolder: 'Table' });
}

async function pickGold(c: AnchorbaseClient, id: string) {
  const views = await c.gold(id);
  return vscode.window.showQuickPick(views.map((v) => v.name), { placeHolder: 'Gold table' });
}

async function showJson(title: string, value: unknown) {
  const doc = await vscode.workspace.openTextDocument({ language: 'json', content: `// ${title}\n${JSON.stringify(value, null, 2)}\n` });
  await vscode.window.showTextDocument(doc, { preview: true });
}

let panel: vscode.WebviewPanel | undefined;

/** SQL results in a panel beside the editor: a table, escaped, with no scripts. */
function showResults(context: vscode.ExtensionContext, query: string,
  result: { columns: { name: string; type: string }[]; rows: unknown[][]; truncated: boolean; ms: number }) {
  if (!panel) {
    panel = vscode.window.createWebviewPanel('anchorbase.sql', 'Anchorbase SQL', vscode.ViewColumn.Beside, { enableScripts: false });
    panel.onDidDispose(() => { panel = undefined; }, null, context.subscriptions);
  }

  const esc = (v: unknown) => String(v ?? '').replace(/[&<>"]/g, (ch) => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;' }[ch]!));
  const cell = (v: unknown) => v === null || v === undefined ? '<span class="null">null</span>' : esc(typeof v === 'object' ? JSON.stringify(v) : v);
  panel.webview.html = `<!DOCTYPE html><html><head><meta charset="utf-8">
<meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline';">
<style>
  body { font-family: var(--vscode-font-family); color: var(--vscode-foreground); padding: 8px; }
  pre { color: var(--vscode-descriptionForeground); white-space: pre-wrap; }
  table { border-collapse: collapse; font-family: var(--vscode-editor-font-family); font-size: 12px; }
  th, td { border: 1px solid var(--vscode-panel-border); padding: 3px 8px; text-align: left; vertical-align: top; }
  th { position: sticky; top: 0; background: var(--vscode-editor-background); }
  th small { color: var(--vscode-descriptionForeground); font-weight: normal; }
  .null { color: var(--vscode-descriptionForeground); font-style: italic; }
</style></head><body>
<pre>${esc(query.trim())}</pre>
<p>${result.rows.length} rows in ${result.ms} ms${result.truncated ? ' (more not shown)' : ''}</p>
<table><thead><tr>${result.columns.map((c) => `<th>${esc(c.name)} <small>${esc(c.type)}</small></th>`).join('')}</tr></thead>
<tbody>${result.rows.map((r) => `<tr>${r.map((v) => `<td>${cell(v)}</td>`).join('')}</tr>`).join('')}</tbody></table>
</body></html>`;
  panel.reveal(vscode.ViewColumn.Beside, true);
}
