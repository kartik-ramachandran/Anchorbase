import { Core, Result, encodePath } from "./core.js";

export interface InvokeOptions {
  /** An object or array is sent as JSON; a string, Blob or bytes as they are. */
  body?: unknown;
  /** Default: POST. */
  method?: "GET" | "POST" | "PUT" | "PATCH" | "DELETE";
  headers?: Record<string, string>;
  /** A path after the function's address, which the function sees in `req.path`. */
  path?: string;
  query?: Record<string, string>;
}

/** Edge functions: call one at its address. */
export class FunctionsClient {
  constructor(private readonly core: Core) {}

  /** Calls a function. `data` is its answer: parsed when it is JSON, text otherwise. */
  async invoke<T = unknown>(name: string, options: InvokeOptions = {}): Promise<Result<T>> {
    let rest = `/functions/${encodeURIComponent(name)}/invoke`;
    if (options.path) rest += `/${encodePath(options.path)}`;
    const headers = { ...(options.headers ?? {}) };
    const b = options.body;
    const isRaw = typeof b === "string" || (typeof Blob !== "undefined" && b instanceof Blob) || b instanceof ArrayBuffer || ArrayBuffer.isView(b);
    const r = await this.core.request<T>(options.method ?? "POST", await this.core.projectPath(rest), {
      query: options.query, headers,
      ...(b === undefined ? {} : isRaw ? { rawBody: b as BodyInit } : { body: b }),
    });
    return { data: r.data, error: r.error, status: r.status };
  }
}

export interface Job {
  id: string;
  function: string;
  status: string;
  trigger: string;
  runAt: string;
  attempts: number;
  maxAttempts: number;
  payload?: unknown;
  key?: string | null;
  lastRunId?: string | null;
  lastError?: string | null;
  createdAt: string;
  createdBy: string;
  startedAt?: string | null;
  finishedAt?: string | null;
  [key: string]: unknown;
}

export interface EnqueueOptions {
  /** Run after this many seconds. */
  delaySeconds?: number;
  /** Run at this time. */
  runAt?: Date | string;
  /** Tries before the job is held as failed (retries wait 10 s, 20 s, 40 s… up to an hour). */
  maxAttempts?: number;
  /** A job with the same key is queued only once. */
  key?: string;
  /** Why, for the approver when the key's jobs need approval. */
  reason?: string;
}

export interface EnqueueResult {
  /** `queued`, or `pending_approval` when a person must approve the job first. */
  status: string;
  job: Job | null;
  /** The proposal's id, when the job waits for approval. */
  proposal: string | null;
}

/** Background jobs: run a function later, at a time, or now, with retries. */
export class JobsClient {
  constructor(private readonly core: Core) {}

  async enqueue(fn: string, payload?: unknown, options: EnqueueOptions = {}): Promise<Result<EnqueueResult>> {
    const runAt = options.runAt instanceof Date ? options.runAt.toISOString() : options.runAt;
    const r = await this.core.request<EnqueueResult>("POST", await this.core.projectPath("/jobs"),
      { body: { function: fn, payload, ...options, runAt } });
    return { data: r.data, error: r.error, status: r.status };
  }

  async get(id: string): Promise<Result<Job>> {
    const r = await this.core.request<Job>("GET", await this.core.projectPath(`/jobs/${encodeURIComponent(id)}`));
    return { data: r.data, error: r.error, status: r.status };
  }

  async list(options: { function?: string; status?: string; limit?: number } = {}): Promise<Result<Job[]>> {
    const r = await this.core.request<Job[]>("GET", await this.core.projectPath("/jobs"), { query: options });
    return { data: r.data, error: r.error, status: r.status };
  }

  /** Tries a failed job again. */
  async retry(id: string): Promise<Result<Job>> {
    const r = await this.core.request<Job>("POST", await this.core.projectPath(`/jobs/${encodeURIComponent(id)}/retry`));
    return { data: r.data, error: r.error, status: r.status };
  }

  /** Cancels a job that has not run yet. */
  async cancel(id: string): Promise<Result<Job>> {
    const r = await this.core.request<Job>("POST", await this.core.projectPath(`/jobs/${encodeURIComponent(id)}/cancel`));
    return { data: r.data, error: r.error, status: r.status };
  }

  /** Waits until the job has succeeded, failed or been cancelled, checking every `intervalMs`. */
  async wait(id: string, options: { timeoutMs?: number; intervalMs?: number } = {}): Promise<Result<Job>> {
    const deadline = Date.now() + (options.timeoutMs ?? 30_000);
    for (;;) {
      const r = await this.get(id);
      if (r.error || !r.data || !["queued", "running"].includes(r.data.status) || Date.now() > deadline) return r;
      await new Promise((resolve) => setTimeout(resolve, options.intervalMs ?? 250));
    }
  }
}
