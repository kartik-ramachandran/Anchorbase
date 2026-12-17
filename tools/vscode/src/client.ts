// A small client for the Anchorbase REST API, authenticated with a project key.

export class ApiError extends Error {
  constructor(public readonly status: number, public readonly code: string, message: string, public readonly endpoint?: string) {
    super(message);
  }
}

export interface Field { name: string; type: string; required?: boolean; values?: string[]; references?: string; dimensions?: number; embedFrom?: string[] }
export interface Table { name: string; description?: string; fields: Field[]; indexes: { name: string; fields: string[] }[] }
export interface Project { id: string; name: string; region: string; lastSeq: number; access?: { role: string; manage: boolean; approve: boolean; audit: boolean } }
export interface Proposal { id: string; collection: string; recordId: string; operation: string; data?: unknown; reason?: string; proposedByName: string; createdAt: string }
export interface AuditEntry { seq: number; at: string; actorName: string; actorKind: string; action: string; collection?: string; recordId?: string; detail?: string }
export interface GoldView { name: string; description?: string; builtToSeq: number; rows: number; stale: boolean; definition: { source: string } }

export class AnchorbaseClient {
  constructor(public readonly baseUrl: string, private readonly key: string) {}

  /** Calls the API. A 421 (the project lives in another region) comes back as an ApiError naming the right address. */
  async request<T>(method: string, path: string, body?: unknown): Promise<T> {
    const res = await fetch(this.baseUrl.replace(/\/+$/, '') + path, {
      method,
      headers: {
        Authorization: `Bearer ${this.key}`,
        ...(body === undefined ? {} : { 'Content-Type': 'application/json' }),
      },
      body: body === undefined ? undefined : JSON.stringify(body),
    });
    const text = await res.text();
    let data: any = null;
    if (text) {
      try { data = JSON.parse(text); } catch { data = { message: text }; }
    }
    if (!res.ok) {
      const message = data?.errors?.join(' ') || data?.message || `${res.status} ${res.statusText}`;
      throw new ApiError(res.status, data?.error ?? 'error', message, data?.endpoint);
    }
    return data as T;
  }

  me() { return this.request<{ name: string; kind: string; project: Project }>('GET', '/v1/me'); }

  project(id: string) { return this.request<Project>('GET', `/v1/projects/${id}`); }

  tables(id: string) { return this.request<Table[]>('GET', `/v1/projects/${id}/collections`); }

  rows(id: string, table: string, limit: number) {
    return this.request<unknown[]>('GET', `/v1/projects/${id}/collections/${encodeURIComponent(table)}/records?limit=${limit}&order=_seq.desc`);
  }

  gold(id: string) { return this.request<GoldView[]>('GET', `/v1/projects/${id}/gold`); }

  readGold(id: string, name: string) { return this.request<unknown>('GET', `/v1/projects/${id}/gold/${encodeURIComponent(name)}`); }

  verifyGold(id: string, name: string) {
    return this.request<{ valid: boolean; problems: string[]; builtToSeq: number }>('GET', `/v1/projects/${id}/gold/${encodeURIComponent(name)}/verify`);
  }

  proposals(id: string) { return this.request<Proposal[]>('GET', `/v1/projects/${id}/proposals?status=pending`); }

  decide(id: string, proposal: string, decision: 'approve' | 'reject', note?: string) {
    return this.request<unknown>('POST', `/v1/projects/${id}/proposals/${proposal}/${decision}`, { note });
  }

  audit(id: string, after: number, limit: number) {
    return this.request<AuditEntry[]>('GET', `/v1/projects/${id}/audit?after=${after}&limit=${limit}`);
  }

  verifyAudit(id: string) {
    return this.request<{ valid: boolean; entries: number; head: string; brokenAtSeq?: number; problem?: string; rows?: { checked: number; problems: { collection: string; id: string; problem: string }[] } }>('GET', `/v1/projects/${id}/audit/verify`);
  }

  sql(id: string, query: string) {
    return this.request<{ columns: { name: string; type: string }[]; rows: unknown[][]; truncated: boolean; ms: number }>(
      'POST', `/v1/projects/${id}/silver/sql`, { query, maxRows: 1000 });
  }

  search(id: string, table: string, text: string, limit = 10) {
    return this.request<{ method: string; embedder?: string; hits: { score: number; record: { id: string; data: Record<string, unknown> } }[] }>(
      'POST', `/v1/projects/${id}/collections/${encodeURIComponent(table)}/search`, { text, limit });
  }
}
