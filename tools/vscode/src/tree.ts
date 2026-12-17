import * as vscode from 'vscode';
import { AnchorbaseClient, AuditEntry, GoldView, Proposal, Table } from './client';

type Kind = 'group' | 'table' | 'vectorTable' | 'field' | 'gold' | 'proposal' | 'audit' | 'info';

export class Node extends vscode.TreeItem {
  constructor(
    label: string,
    public readonly kind: Kind,
    collapsible = vscode.TreeItemCollapsibleState.None,
    public readonly payload?: unknown,
    public readonly children?: () => Promise<Node[]>,
  ) {
    super(label, collapsible);
    this.contextValue = kind;
  }
}

/** The sidebar: tables (and their fields), gold tables, changes waiting for approval, and the newest audit entries. */
export class ProjectTree implements vscode.TreeDataProvider<Node> {
  private readonly changed = new vscode.EventEmitter<Node | undefined>();
  readonly onDidChangeTreeData = this.changed.event;

  constructor(private readonly connection: () => { client: AnchorbaseClient; projectId: string } | undefined) {}

  refresh() { this.changed.fire(undefined); }

  getTreeItem(node: Node) { return node; }

  async getChildren(node?: Node): Promise<Node[]> {
    const c = this.connection();
    if (!c) return [];
    if (node?.children) return node.children();
    if (node) return [];

    try {
      const project = await c.client.project(c.projectId);
      const head = new Node(`${project.name}`, 'info');
      head.description = `${project.region} · #${project.lastSeq}`;
      head.iconPath = new vscode.ThemeIcon('anchorbase-database');
      head.tooltip = `Project ${project.id}, stored in ${project.region}. ${project.lastSeq} audit entries.`;

      const groups = [
        group('Tables', 'anchorbase-table', () => this.tables(c.client, c.projectId)),
        group('Gold tables', 'anchorbase-chart-bar', () => this.gold(c.client, c.projectId)),
      ];
      if (project.access?.approve !== false) groups.push(group('Waiting for approval', 'anchorbase-seal-check', () => this.proposals(c.client, c.projectId)));
      if (project.access?.audit !== false) groups.push(group('Audit log (newest)', 'anchorbase-scroll', () => this.audit(c.client, c.projectId, project.lastSeq)));
      return [head, ...groups];
    } catch (e) {
      const n = new Node(`Could not load: ${(e as Error).message}`, 'info');
      n.iconPath = new vscode.ThemeIcon('anchorbase-warning');
      return [n];
    }
  }

  private async tables(client: AnchorbaseClient, projectId: string): Promise<Node[]> {
    const tables = await client.tables(projectId);
    return tables.map((t: Table) => {
      const hasVector = t.fields.some((f) => f.type === 'vector');
      const n = new Node(t.name, hasVector ? 'vectorTable' : 'table', vscode.TreeItemCollapsibleState.Collapsed, t, async () => t.fields.map((f) => {
        const fn = new Node(f.name, 'field');
        fn.description = f.type + (f.dimensions ? `(${f.dimensions})` : '') + (f.required ? ' · required' : '') + (f.references ? ` → ${f.references}` : '')
          + (f.embedFrom?.length ? ` · from ${f.embedFrom.join(', ')}` : '');
        fn.iconPath = new vscode.ThemeIcon(f.type === 'vector' ? 'anchorbase-sparkle' : 'anchorbase-textbox');
        return fn;
      }));
      n.iconPath = new vscode.ThemeIcon('anchorbase-table');
      n.description = t.description;
      n.tooltip = `${t.fields.length} fields${t.indexes.length ? `, ${t.indexes.length} indexes` : ''}. Click to show rows.`;
      n.command = { command: 'anchorbase.openRows', title: 'Show rows', arguments: [n] };
      return n;
    });
  }

  private async gold(client: AnchorbaseClient, projectId: string): Promise<Node[]> {
    const views = await client.gold(projectId);
    if (views.length === 0) return [info('No gold tables')];
    return views.map((v: GoldView) => {
      const n = new Node(v.name, 'gold', vscode.TreeItemCollapsibleState.None, v);
      n.description = `${v.rows} groups · from ${v.definition.source}${v.stale ? ' · catching up' : ''}`;
      n.tooltip = v.description ?? undefined;
      n.iconPath = new vscode.ThemeIcon('anchorbase-chart-bar');
      n.command = { command: 'anchorbase.openGold', title: 'Show gold table', arguments: [n] };
      return n;
    });
  }

  private async proposals(client: AnchorbaseClient, projectId: string): Promise<Node[]> {
    const items = await client.proposals(projectId);
    if (items.length === 0) return [info('Nothing waiting')];
    return items.map((p: Proposal) => {
      const n = new Node(`${p.operation} ${p.collection}/${p.recordId}`, 'proposal', vscode.TreeItemCollapsibleState.None, p);
      n.description = `by ${p.proposedByName}`;
      n.tooltip = new vscode.MarkdownString(`**${p.operation}** \`${p.collection}/${p.recordId}\` by ${p.proposedByName}\n\n${p.reason ?? ''}\n\n\`\`\`json\n${JSON.stringify(p.data ?? {}, null, 2)}\n\`\`\``);
      n.iconPath = new vscode.ThemeIcon('anchorbase-git-pull-request');
      return n;
    });
  }

  private async audit(client: AnchorbaseClient, projectId: string, head: number): Promise<Node[]> {
    const entries = await client.audit(projectId, Math.max(0, head - 25), 25);
    return entries.reverse().map((e: AuditEntry) => {
      const n = new Node(`#${e.seq} ${e.action}`, 'audit');
      n.description = `${e.collection ? `${e.collection}${e.recordId ? `/${e.recordId}` : ''} · ` : ''}${e.actorName}`;
      n.tooltip = `${e.at} · ${e.actorName} (${e.actorKind})${e.detail ? `\n${e.detail}` : ''}`;
      n.iconPath = new vscode.ThemeIcon(e.actorKind === 'agent' ? 'anchorbase-robot' : 'anchorbase-user');
      return n;
    });
  }
}

function group(label: string, icon: string, children: () => Promise<Node[]>) {
  const n = new Node(label, 'group', vscode.TreeItemCollapsibleState.Collapsed, undefined, children);
  n.iconPath = new vscode.ThemeIcon(icon);
  return n;
}

function info(label: string) {
  const n = new Node(label, 'info');
  n.iconPath = new vscode.ThemeIcon('anchorbase-info');
  return n;
}
