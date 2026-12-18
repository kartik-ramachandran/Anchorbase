import { Core, Proposal, Result, Row } from "./core.js";

/** What a dry run says would happen. Nothing is saved. */
export interface Preview {
  status: "dry_run";
  /** `applied`, `pending_approval`, or the error the write would meet. */
  wouldBe: string;
  /** The approval policy that would apply, if any. */
  policy?: unknown;
  /** How many approvals it would need. */
  requiredApprovals?: number;
  message?: string;
  /** The row as it is now. */
  current?: Row;
  /** The row's fields as they would be. */
  after?: Record<string, unknown>;
}

/** One change in a change set. */
export interface Change {
  collection: string;
  operation: "create" | "update" | "delete";
  id?: string;
  data?: Record<string, unknown>;
  baseVersion?: number;
  reason?: string;
}

export interface ChangeSetResult {
  /** The set's id, when its changes wait for approval. */
  changeSet: string | null;
  /** `applied`, `pending_approval` or `dry_run`. */
  status: string;
  /** One per change, in order: `{ status, record }`, `{ status, proposal }`, or a preview. */
  results: ({ status: string; record?: Row; proposal?: Proposal } & Partial<Preview>)[];
}

export interface Comment {
  id: string;
  byName: string;
  byKind: string;
  text: string;
  at: string;
}

export interface BulkResult {
  results: { id: string; status: string; proposal?: Proposal; error?: string; message?: string }[];
}

export interface UndoResult {
  seq: number;
  collection: string;
  recordId: string;
  /** `undone`, `pending_approval`, or why it could not be undone. */
  status: string;
  message?: string | null;
  proposal?: Proposal | null;
}

function strip<T>(r: { data: T | null; error: Result<T>["error"]; status: number }): Result<T> {
  return { data: r.data, error: r.error, status: r.status };
}

/**
 * Several changes that are approved, or rejected, together. A part of a set cannot be decided on its own: approving
 * one part answers 409 `part_of_change_set`.
 */
export class ChangeSetsClient {
  constructor(private readonly core: Core) {}

  /** Submits the changes as one set. With `dryRun` it says what each would do, and saves nothing. */
  async submit(options: { reason?: string; changes: Change[]; dryRun?: boolean }): Promise<Result<ChangeSetResult>> {
    return strip(await this.core.request<ChangeSetResult>("POST", await this.core.projectPath("/changesets"), { body: options }));
  }

  /** Applies every change in the set. Status 202 when it still needs more approvals. */
  async approve(id: string, options: { note?: string } = {}): Promise<Result<{ changeSet: string; status: string; proposals: Proposal[] }>> {
    return strip(await this.core.request("POST", await this.core.projectPath(`/changesets/${encodeURIComponent(id)}/approve`), { body: { note: options.note } }));
  }

  async reject(id: string, options: { note?: string } = {}): Promise<Result<{ changeSet: string; proposals: Proposal[] }>> {
    return strip(await this.core.request("POST", await this.core.projectPath(`/changesets/${encodeURIComponent(id)}/reject`), { body: { note: options.note } }));
  }
}

/** The audit log, undo, and what agents read. These need access to the audit log. */
export class AuditClient {
  constructor(private readonly core: Core) {}

  /** Audit entries after a position, oldest first. */
  async list(options: { after?: number; limit?: number } = {}): Promise<Result<Record<string, unknown>[]>> {
    return strip(await this.core.request("GET", await this.core.projectPath("/audit"), { query: options }));
  }

  /** Checks the log's hash chain, then every row against the log. */
  async verify(): Promise<Result<Record<string, unknown>>> {
    return strip(await this.core.request("GET", await this.core.projectPath("/audit/verify")));
  }

  /** Undoes one change, by its place in the audit log. Status 202 when the undo itself waits for approval; 409 when the row has changed since. */
  async undo(seq: number, options: { reason?: string } = {}): Promise<Result<UndoResult>> {
    return strip(await this.core.request<UndoResult>("POST", await this.core.projectPath(`/audit/${seq}/undo`), { body: { reason: options.reason } }));
  }

  /** Undoes every change one key or person made since a time. */
  async undoSince(options: { actor: string; since: Date | string; reason?: string }): Promise<Result<{ undone: number; held: number; results: UndoResult[] }>> {
    const since = options.since instanceof Date ? options.since.toISOString() : options.since;
    return strip(await this.core.request("POST", await this.core.projectPath("/undo"), { body: { ...options, since } }));
  }

  /** What was read, by whom: newest first. */
  async accessLog(options: { actor?: string; collection?: string; limit?: number } = {}): Promise<Result<Record<string, unknown>[]>> {
    return strip(await this.core.request("GET", await this.core.projectPath("/access-log"), { query: options }));
  }

  /** Each agent key's reads, changes and proposals over the last `days` (default 7). */
  async agentActivity(options: { days?: number } = {}): Promise<Result<{ key: Record<string, unknown>; reads: number; changes: number; proposals: Record<string, number> }[]>> {
    return strip(await this.core.request("GET", await this.core.projectPath("/agents/activity"), { query: options }));
  }
}
