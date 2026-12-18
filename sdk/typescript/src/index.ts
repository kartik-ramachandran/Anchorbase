import { AuthClient, AuthOptions } from "./auth.js";
import { AnchorbaseError, Core, FetchLike, Proposal, RequestOptions, Result, Row } from "./core.js";
import { FunctionsClient, JobsClient } from "./functions.js";
import { AuditClient, BulkResult, ChangeSetsClient, Comment } from "./governance.js";
import { QueryBuilder } from "./query.js";
import { RealtimeClient } from "./realtime.js";
import { StorageClient } from "./storage.js";
import { StreamsClient } from "./streams.js";

export * from "./core.js";
export * from "./query.js";
export * from "./auth.js";
export * from "./storage.js";
export * from "./functions.js";
export * from "./streams.js";
export * from "./realtime.js";
export * from "./governance.js";

export interface ClientOptions {
  /** The project's id. Not needed when the URL ends in `/v1/projects/<id>`, or with a project key (it is looked up once). */
  projectId?: string;
  /** Your own fetch, for tests or older runtimes. */
  fetch?: FetchLike;
  /** Headers sent with every request. */
  headers?: Record<string, string>;
  auth?: AuthOptions;
}

export interface Field {
  name: string;
  type: string;
  required?: boolean;
  values?: string[];
  [key: string]: unknown;
}

export interface Collection {
  name: string;
  description?: string | null;
  fields: Field[];
  indexes?: unknown[];
  [key: string]: unknown;
}

export interface Grant {
  /** A table, `topic:<name>`, `function:<name>`, or `*`. */
  collection: string;
  read?: boolean;
  write?: boolean;
  delete?: boolean;
  /** The key's changes wait for a person. */
  requireApproval?: boolean;
}

export interface ApiKey {
  id: string;
  name: string;
  kind: string;
  prefix: string;
  grants: Grant[];
  createdAt: string;
  [key: string]: unknown;
}

export interface GraphQLResult<T> extends Result<T> {
  errors: { message: string; [key: string]: unknown }[] | null;
}

function strip<T>(r: { data: T | null; error: Result<T>["error"]; status: number }): Result<T> {
  return { data: r.data, error: r.error, status: r.status };
}

/** Changes held for approval. Approving and rejecting are for people and owner keys, not agents. */
export class ProposalsClient {
  constructor(private readonly core: Core) {}

  /** Proposals, newest first. `status`: pending, applied, rejected or conflict. Agents see only their own. */
  async list(options: { status?: string } = {}): Promise<Result<Proposal[]>> {
    return strip(await this.core.request<Proposal[]>("GET", await this.core.projectPath("/proposals"), { query: options }));
  }

  /** Applies the change. A 409 means the row changed since the proposal was made. */
  async approve(id: string, options: { note?: string } = {}): Promise<Result<{ proposal: Proposal; record?: Row }>> {
    return strip(await this.core.request("POST", await this.core.projectPath(`/proposals/${encodeURIComponent(id)}/approve`), { body: { note: options.note } }));
  }

  async reject(id: string, options: { note?: string } = {}): Promise<Result<Proposal>> {
    return strip(await this.core.request<Proposal>("POST", await this.core.projectPath(`/proposals/${encodeURIComponent(id)}/reject`), { body: { note: options.note } }));
  }

  /** Approves several proposals, each on its own. Each result says how it went. */
  async approveMany(ids: string[], options: { note?: string } = {}): Promise<Result<BulkResult>> {
    return strip(await this.core.request<BulkResult>("POST", await this.core.projectPath("/proposals/approve"), { body: { ids, note: options.note } }));
  }

  /** Rejects several proposals, each on its own. */
  async rejectMany(ids: string[], options: { note?: string } = {}): Promise<Result<BulkResult>> {
    return strip(await this.core.request<BulkResult>("POST", await this.core.projectPath("/proposals/reject"), { body: { ids, note: options.note } }));
  }

  /** Adds a comment to a proposal, for the people deciding it. */
  async comment(id: string, text: string): Promise<Result<Comment>> {
    return strip(await this.core.request<Comment>("POST", await this.core.projectPath(`/proposals/${encodeURIComponent(id)}/comments`), { body: { text } }));
  }
}

/** Tables (project admins create them). */
export class CollectionsClient {
  constructor(private readonly core: Core) {}

  /** The tables this key can read, with their fields. */
  async list(): Promise<Result<Collection[]>> {
    return strip(await this.core.request<Collection[]>("GET", await this.core.projectPath("/collections")));
  }

  async create(collection: { name: string; description?: string; fields: Field[] }): Promise<Result<Collection>> {
    return strip(await this.core.request<Collection>("POST", await this.core.projectPath("/collections"), { body: collection }));
  }
}

/** Project keys (owner keys only). */
export class KeysClient {
  constructor(private readonly core: Core) {}

  async list(): Promise<Result<ApiKey[]>> {
    return strip(await this.core.request<ApiKey[]>("GET", await this.core.projectPath("/keys")));
  }

  /** Makes a key. `secret` is shown only here: keep it. */
  async create(key: { name: string; kind: "agent" | "owner" | string; grants?: Grant[]; role?: string }): Promise<Result<{ key: ApiKey; secret: string }>> {
    return strip(await this.core.request("POST", await this.core.projectPath("/keys"), { body: key }));
  }

  async revoke(id: string): Promise<Result<unknown>> {
    return strip(await this.core.request("DELETE", await this.core.projectPath(`/keys/${encodeURIComponent(id)}`)));
  }

  /** Changes a key: its name, grants, expiry (`expiresAt`, or `noExpiry`) or daily write budget (`writesPerDay`, or `noBudget`). */
  async update(id: string, changes: { name?: string; grants?: Grant[]; expiresAt?: string; noExpiry?: boolean; writesPerDay?: number; noBudget?: boolean }): Promise<Result<ApiKey>> {
    return strip(await this.core.request<ApiKey>("PATCH", await this.core.projectPath(`/keys/${encodeURIComponent(id)}`), { body: changes }));
  }

  /** A new secret for the key. The old one stops working after `graceMinutes` (default: at once). */
  async rotate(id: string, options: { graceMinutes?: number } = {}): Promise<Result<{ key: ApiKey; secret: string }>> {
    return strip(await this.core.request("POST", await this.core.projectPath(`/keys/${encodeURIComponent(id)}/rotate`), { body: options }));
  }

  /** Stops a key at once, until it is resumed. Its requests answer 403 `key_paused`. */
  async pause(id: string, options: { reason?: string } = {}): Promise<Result<ApiKey>> {
    return strip(await this.core.request<ApiKey>("POST", await this.core.projectPath(`/keys/${encodeURIComponent(id)}/pause`), { body: options }));
  }

  async resume(id: string): Promise<Result<ApiKey>> {
    return strip(await this.core.request<ApiKey>("POST", await this.core.projectPath(`/keys/${encodeURIComponent(id)}/resume`)));
  }
}

/** A client for one Anchorbase project. Make one with `createClient`. */
export class AnchorbaseClient {
  readonly core: Core;
  readonly auth: AuthClient;
  readonly storage: StorageClient;
  readonly functions: FunctionsClient;
  readonly jobs: JobsClient;
  readonly streams: StreamsClient;
  readonly realtime: RealtimeClient;
  readonly proposals: ProposalsClient;
  readonly collections: CollectionsClient;
  readonly keys: KeysClient;
  readonly changeSets: ChangeSetsClient;
  readonly audit: AuditClient;

  constructor(url: string, key: string, options: ClientOptions = {}) {
    this.core = new Core(url, key, options);
    this.auth = new AuthClient(this.core, options.auth);
    this.storage = new StorageClient(this.core);
    this.functions = new FunctionsClient(this.core);
    this.jobs = new JobsClient(this.core);
    this.streams = new StreamsClient(this.core);
    this.realtime = new RealtimeClient(this.core);
    this.proposals = new ProposalsClient(this.core);
    this.collections = new CollectionsClient(this.core);
    this.keys = new KeysClient(this.core);
    this.changeSets = new ChangeSetsClient(this.core);
    this.audit = new AuditClient(this.core);
  }

  /** Reads and writes one table. */
  from<T = Record<string, unknown>>(table: string): QueryBuilder<T> {
    return new QueryBuilder<T>(this.core, table);
  }

  /** Runs a GraphQL query or mutation. Mutations go through approvals like any other change. */
  async graphql<T = Record<string, unknown>>(query: string, variables?: Record<string, unknown>, options: { operationName?: string } = {}): Promise<GraphQLResult<T>> {
    const r = await this.core.request<{ data?: T; errors?: { message: string }[] }>("POST", await this.core.projectPath("/graphql"),
      { body: { query, variables, operationName: options.operationName } });
    const errors = r.data?.errors ?? null;
    let error = r.error;
    if (!error && errors?.length) {
      error = new AnchorbaseError("graphql", errors.map((e) => e.message).join(" "), r.status, { body: r.data });
    }
    return { data: r.data?.data ?? null, errors, error, status: r.status };
  }

  /** Any other call under `/v1/projects/{project}`: `client.request("GET", "/audit/verify")`. */
  async request<T = unknown>(method: string, path: string, options: RequestOptions = {}): Promise<Result<T>> {
    return strip(await this.core.request<T>(method, await this.core.projectPath(path), options));
  }

  /** The project id (looked up from the key the first time if it was not given). */
  projectId(): Promise<string> {
    return this.core.project();
  }
}

/**
 * A client for one project.
 *
 * ```ts
 * const client = createClient("http://localhost:5310", "ab_…");                       // a project key
 * const app = createClient("http://localhost:5310/v1/projects/prj_…", "pk_…");       // a publishable key, for an app
 * ```
 */
export function createClient(url: string, key: string, options: ClientOptions = {}): AnchorbaseClient {
  return new AnchorbaseClient(url, key, options);
}

/** Makes a project with the platform admin key. `ownerKey.secret` is shown only here. */
export async function createProject(url: string, adminKey: string, name: string, options: { fetch?: FetchLike } = {}): Promise<Result<{
  project: { id: string; name: string; region: string; createdAt: string };
  ownerKey: { key: ApiKey; secret: string };
}>> {
  const core = new Core(url, adminKey, { fetch: options.fetch, projectId: "-" });
  return strip(await core.request("POST", "/v1/projects", { body: { name } }));
}
