import { AnchorbaseError, Core, Result, Row, readBody, toError } from "./core.js";

export interface ReadyEvent {
  connectionId: string;
  /** The audit-log position changes are sent from. */
  cursor: number;
  channels: string[];
}

export interface BroadcastEvent<P = unknown> {
  channel: string;
  event: string;
  payload: P;
  from: string;
  at: string;
}

export interface PresenceMember<S = unknown> {
  connectionId: string;
  name: string;
  state: S;
}

export interface PresenceEvent<S = unknown> {
  channel: string;
  /** `join` or `leave`. */
  event: string;
  member: PresenceMember<S>;
  /** Everyone in the channel now. */
  members: PresenceMember<S>[];
}

interface EventMap {
  ready: ReadyEvent;
  /** A row was added, changed or deleted (`deleted: true`). `version` 1 means it is new. */
  change: Row;
  broadcast: BroadcastEvent;
  presence: PresenceEvent;
  /** The connection failed. With `reconnect` on, it tries again unless the server refused the key. */
  error: AnchorbaseError;
  /** The subscription has stopped for good. */
  close: void;
}

export type RealtimeEventName = keyof EventMap;

export interface SubscribeOptions {
  /** Tables whose row changes to receive. Leave out for every table the key may read. */
  collections?: string[];
  /** Channels to join, for broadcast messages and presence. */
  channels?: string[];
  /** This connection's presence state in its channels: anything JSON. */
  presence?: unknown;
  /** Send changes after this audit-log position. Default: only changes from now on. */
  since?: number;
  /** Connect again after a dropped connection, carrying on from the last change seen (default: true). */
  reconnect?: boolean;
}

type Handler<K extends RealtimeEventName> = (event: EventMap[K]) => void;

/** One realtime connection: row changes, broadcast messages and presence, over server-sent events. */
export class RealtimeSubscription {
  /** The last audit-log position received. A new subscription can carry on from it with `since`. */
  cursor: number | undefined;
  /** Resolves when the server has accepted the connection; rejects if it never does. */
  readonly ready: Promise<ReadyEvent>;
  private readonly handlers = new Map<RealtimeEventName, Set<(e: unknown) => void>>();
  private readonly controller = new AbortController();
  private closed = false;
  private resolveReady!: (e: ReadyEvent) => void;
  private rejectReady!: (e: unknown) => void;

  constructor(private readonly core: Core, private readonly options: SubscribeOptions) {
    this.cursor = options.since;
    this.ready = new Promise((resolve, reject) => { this.resolveReady = resolve; this.rejectReady = reject; });
    this.ready.catch(() => undefined);
    void this.run();
  }

  /** Listens for one kind of event. */
  on<K extends RealtimeEventName>(event: K, handler: Handler<K>): this {
    let set = this.handlers.get(event);
    if (!set) this.handlers.set(event, (set = new Set()));
    set.add(handler as (e: unknown) => void);
    return this;
  }

  off<K extends RealtimeEventName>(event: K, handler: Handler<K>): this {
    this.handlers.get(event)?.delete(handler as (e: unknown) => void);
    return this;
  }

  /** Disconnects. Presence in the channels ends. */
  close(): void {
    if (this.closed) return;
    this.closed = true;
    this.controller.abort();
    this.emit("close", undefined);
  }

  private emit(event: RealtimeEventName, value: unknown): void {
    for (const h of this.handlers.get(event) ?? []) {
      try { h(value); } catch { /* A handler's mistake is its own. */ }
    }
  }

  private async run(): Promise<void> {
    let delay = 500;
    while (!this.closed) {
      let fatal = false;
      try {
        const query: Record<string, string | number | undefined> = {
          since: this.cursor,
          collections: this.options.collections?.join(","),
          channels: this.options.channels?.join(","),
          presence: this.options.presence === undefined ? undefined : JSON.stringify(this.options.presence),
        };
        const res = await this.core.fetch(await this.core.projectPath("/realtime"),
          { method: "GET", query, headers: { accept: "text/event-stream" }, signal: this.controller.signal });
        if (!res.ok || !res.body) {
          const err = toError(res.status, await readBody(res), res.statusText);
          fatal = res.status >= 400 && res.status < 500 && res.status !== 408 && res.status !== 429;
          throw err;
        }
        delay = 500;
        await this.readEvents(res.body);
      } catch (e) {
        if (this.closed) break;
        const err = e instanceof AnchorbaseError ? e : new AnchorbaseError("network_error", e instanceof Error ? e.message : String(e), 0);
        this.emit("error", err);
        if (fatal || this.options.reconnect === false) {
          this.rejectReady(err);
          this.close();
          break;
        }
      }
      if (this.closed) break;
      if (this.options.reconnect === false) { this.close(); break; }
      await new Promise((r) => setTimeout(r, delay));
      delay = Math.min(delay * 2, 30_000);
    }
  }

  private async readEvents(body: ReadableStream<Uint8Array>): Promise<void> {
    const reader = body.getReader();
    const decoder = new TextDecoder();
    let buffer = "";
    let name = "message";
    let data: string[] = [];
    let id: string | undefined;
    for (;;) {
      const { done, value } = await reader.read();
      if (done) return;
      buffer += decoder.decode(value, { stream: true });
      let nl: number;
      while ((nl = buffer.search(/\r?\n/)) >= 0) {
        const line = buffer.slice(0, nl);
        buffer = buffer.slice(nl + (buffer[nl] === "\r" ? 2 : 1));
        if (line === "") {
          if (data.length) this.dispatch(name, data.join("\n"), id);
          name = "message"; data = []; id = undefined;
          continue;
        }
        if (line.startsWith(":")) continue;
        const colon = line.indexOf(":");
        const field = colon < 0 ? line : line.slice(0, colon);
        const val = colon < 0 ? "" : line.slice(colon + 1).replace(/^ /, "");
        if (field === "event") name = val;
        else if (field === "data") data.push(val);
        else if (field === "id") id = val;
      }
    }
  }

  private dispatch(name: string, raw: string, id: string | undefined): void {
    let value: unknown;
    try { value = JSON.parse(raw); } catch { value = raw; }
    switch (name) {
      case "ready": {
        const ready = value as ReadyEvent;
        if (this.cursor === undefined) this.cursor = ready.cursor;
        this.resolveReady(ready);
        this.emit("ready", ready);
        break;
      }
      case "change":
        if (id) this.cursor = Number(id);
        this.emit("change", value);
        break;
      case "cursor":
        this.cursor = (value as { cursor: number }).cursor;
        break;
      case "broadcast":
      case "presence":
        this.emit(name, value);
        break;
    }
  }
}

/** Live row changes, broadcast messages and presence. */
export class RealtimeClient {
  constructor(private readonly core: Core) {}

  /** Opens a connection. Add handlers with `.on(...)`, and `await sub.ready` to know it is live. */
  subscribe(options: SubscribeOptions = {}): RealtimeSubscription {
    return new RealtimeSubscription(this.core, options);
  }

  /** Sends a message to everyone in a channel. `delivered` is how many connections on this server got it. */
  async broadcast(channel: string, event: string, payload?: unknown): Promise<Result<{ delivered: number }>> {
    const r = await this.core.request<{ delivered: number }>("POST", await this.core.projectPath("/realtime/broadcast"), { body: { channel, event, payload } });
    return { data: r.data, error: r.error, status: r.status };
  }

  /** Who is in a channel now. */
  async presence(channel: string): Promise<Result<PresenceMember[]>> {
    const r = await this.core.request<PresenceMember[]>("GET", await this.core.projectPath("/realtime/presence"), { query: { channel } });
    return { data: r.data, error: r.error, status: r.status };
  }
}
