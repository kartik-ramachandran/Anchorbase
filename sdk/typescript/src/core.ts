/** Shapes the server sends, and the plumbing every part of the client shares. */

export type Json = string | number | boolean | null | Json[] | { [key: string]: Json };

/** A row as the server returns it. Your fields are in `data`. */
export interface Row<T = Record<string, unknown>> {
  id: string;
  collection: string;
  /** Goes up by one on every change. Send it back as `baseVersion` so you never overwrite a newer change. */
  version: number;
  /** The change's place in the project's audit log. */
  seq: number;
  deleted: boolean;
  /** Missing on a deleted row. */
  data?: T;
  updatedAt: string;
  updatedBy: string;
}

/** A change held for a person to approve. */
export interface Proposal {
  id: string;
  collection?: string;
  recordId?: string;
  operation?: string;
  data?: Record<string, unknown> | null;
  reason?: string | null;
  proposedBy?: string;
  proposedByName?: string;
  status: string;
  createdAt?: string;
  decidedAt?: string | null;
  decidedBy?: string | null;
  note?: string | null;
  [key: string]: unknown;
}

/** What went wrong. `code` is the server's error code, such as `conflict`, `invalid`, `forbidden` or `not_found`. */
export class AnchorbaseError extends Error {
  readonly code: string;
  readonly status: number;
  /** For a 422: each problem with the values sent. */
  readonly errors?: string[];
  /** For a 409: the row as it is now. */
  readonly current?: Row;
  /** The whole error body, as sent. */
  readonly body?: unknown;

  constructor(code: string, message: string, status: number, extra: { errors?: string[]; current?: Row; body?: unknown } = {}) {
    super(message);
    this.name = "AnchorbaseError";
    this.code = code;
    this.status = status;
    this.errors = extra.errors;
    this.current = extra.current;
    this.body = extra.body;
  }
}

/** Every call answers with this shape. It never throws for an HTTP error: check `error`. */
export interface Result<T> {
  data: T | null;
  error: AnchorbaseError | null;
  /** The HTTP status. 202 means the change waits for approval; 0 means the request did not reach the server. */
  status: number;
}

export interface FetchLike {
  (input: string, init?: RequestInit): Promise<Response>;
}

export interface RequestOptions {
  body?: unknown;
  /** Raw body (a string, Blob, ArrayBuffer, Uint8Array or stream). Sent as is. */
  rawBody?: BodyInit;
  query?: Record<string, string | number | boolean | undefined | null> | [string, string][];
  headers?: Record<string, string>;
  /** `user` (default): the signed-in user's token if there is one, else the key. `key`: always the key. `none`: no Authorization header. */
  auth?: "user" | "key" | "none";
  /** Return the body as a Blob instead of parsing it. */
  binary?: boolean;
  signal?: AbortSignal;
}

export interface RawResult<T = unknown> extends Result<T> {
  headers: Headers | null;
}

/** Turns an error body into an AnchorbaseError. */
export function toError(status: number, body: unknown, fallback?: string): AnchorbaseError {
  const b = (body && typeof body === "object" ? body : {}) as Record<string, unknown>;
  const code = typeof b.error === "string" ? b.error : status === 0 ? "network_error" : `http_${status}`;
  const errors = Array.isArray(b.errors) ? (b.errors as unknown[]).map(String) : undefined;
  const message =
    typeof b.message === "string" ? b.message
      : errors?.length ? errors.join(" ")
        : typeof body === "string" && body ? body
          : fallback ?? `The server answered ${status}.`;
  return new AnchorbaseError(code, message, status, { errors, current: b.current as Row | undefined, body });
}

/** Sends requests to one Anchorbase server for one project, with the right key or user token. */
export class Core {
  readonly url: string;
  readonly key: string;
  private projectIdValue: string | undefined;
  private projectLookup: Promise<string> | undefined;
  private readonly fetchImpl: FetchLike;
  private readonly extraHeaders: Record<string, string>;
  /** Set by the auth client: gives the signed-in user's access token, refreshing it first if needed. */
  userToken: (() => Promise<string | undefined>) | undefined;

  constructor(url: string, key: string, options: { projectId?: string; fetch?: FetchLike; headers?: Record<string, string> } = {}) {
    const trimmed = url.replace(/\/+$/, "");
    const m = /^(.*?)\/v1\/projects\/([^/]+)$/.exec(trimmed);
    this.url = m ? m[1] : trimmed;
    this.key = key;
    this.projectIdValue = options.projectId ?? (m ? decodeURIComponent(m[2]) : undefined);
    const f = options.fetch ?? (globalThis.fetch as FetchLike | undefined);
    if (!f) throw new Error("No fetch here. Pass options.fetch.");
    this.fetchImpl = (input, init) => f(input, init);
    this.extraHeaders = options.headers ?? {};
  }

  /** The project id, if known yet. */
  get projectId(): string | undefined {
    return this.projectIdValue;
  }

  /** The project id: given, read from the URL, or looked up once from a project key with GET /v1/me. */
  async project(): Promise<string> {
    if (this.projectIdValue) return this.projectIdValue;
    if (!this.key.startsWith("ab_")) {
      throw new AnchorbaseError("project_unknown", "Give the project id: createClient(url, key, { projectId }) or a URL ending in /v1/projects/<id>.", 0);
    }
    this.projectLookup ??= (async () => {
      const r = await this.request<{ project?: { id: string } }>("GET", "/v1/me", { auth: "key" });
      const id = r.data?.project?.id;
      if (!id) {
        this.projectLookup = undefined;
        throw r.error ?? new AnchorbaseError("project_unknown", "This key does not belong to a project. Pass options.projectId.", r.status);
      }
      this.projectIdValue = id;
      return id;
    })();
    return this.projectLookup;
  }

  /** `/v1/projects/{id}` plus the rest of the path. */
  async projectPath(rest = ""): Promise<string> {
    return `/v1/projects/${encodeURIComponent(await this.project())}${rest}`;
  }

  async bearer(auth: RequestOptions["auth"]): Promise<string | undefined> {
    if (auth === "none") return undefined;
    if (auth !== "key" && this.userToken) {
      const token = await this.userToken();
      if (token) return token;
    }
    return this.key || undefined;
  }

  buildUrl(path: string, query?: RequestOptions["query"]): string {
    let u = path.startsWith("http://") || path.startsWith("https://") ? path : this.url + path;
    const pairs: [string, string][] = [];
    if (Array.isArray(query)) pairs.push(...query);
    else if (query) for (const [k, v] of Object.entries(query)) if (v !== undefined && v !== null) pairs.push([k, String(v)]);
    if (pairs.length) u += (u.includes("?") ? "&" : "?") + pairs.map(([k, v]) => `${encodeURIComponent(k)}=${encodeURIComponent(v)}`).join("&");
    return u;
  }

  async fetch(path: string, init: RequestInit & { query?: RequestOptions["query"]; auth?: RequestOptions["auth"] } = {}): Promise<Response> {
    const headers = new Headers({ ...this.extraHeaders });
    new Headers(init.headers).forEach((v, k) => headers.set(k, v));
    const token = await this.bearer(init.auth);
    if (token && !headers.has("authorization")) headers.set("authorization", `Bearer ${token}`);
    return this.fetchImpl(this.buildUrl(path, init.query), { ...init, headers });
  }

  /** One request. Never throws for HTTP or network errors: they come back in `error`. */
  async request<T = unknown>(method: string, path: string, options: RequestOptions = {}): Promise<RawResult<T>> {
    const headers: Record<string, string> = { accept: "application/json", ...(options.headers ?? {}) };
    let body: BodyInit | undefined;
    if (options.rawBody !== undefined) body = options.rawBody;
    else if (options.body !== undefined) {
      body = JSON.stringify(options.body);
      headers["content-type"] ??= "application/json";
    }
    let res: Response;
    try {
      res = await this.fetch(path, { method, headers, body, query: options.query, auth: options.auth, signal: options.signal });
    } catch (e) {
      if (e instanceof AnchorbaseError) return { data: null, error: e, status: e.status, headers: null };
      return { data: null, error: new AnchorbaseError("network_error", e instanceof Error ? e.message : String(e), 0), status: 0, headers: null };
    }
    if (options.binary && res.ok) return { data: (await res.blob()) as T, error: null, status: res.status, headers: res.headers };
    const parsed = await readBody(res);
    if (!res.ok) return { data: null, error: toError(res.status, parsed, res.statusText), status: res.status, headers: res.headers };
    return { data: parsed as T, error: null, status: res.status, headers: res.headers };
  }
}

/** JSON when the server says JSON (or it parses), text otherwise, null when empty. */
export async function readBody(res: Response): Promise<unknown> {
  const text = await res.text();
  if (!text) return null;
  const type = res.headers.get("content-type") ?? "";
  if (type.includes("json")) {
    try { return JSON.parse(text); } catch { return text; }
  }
  return text;
}

/** Encodes each part of a file path, keeping the slashes. */
export function encodePath(path: string): string {
  return path.replace(/^\/+/, "").split("/").map(encodeURIComponent).join("/");
}

export function ok<T>(data: T, status = 200): Result<T> {
  return { data, error: null, status };
}

export function fail<T>(error: AnchorbaseError | null, status: number): Result<T> {
  return { data: null, error, status };
}
