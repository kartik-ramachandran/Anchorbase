import { Core, Result } from "./core.js";

export interface Topic {
  name: string;
  kind: string;
  partitions: number;
  retentionHours?: number;
  retentionMessages?: number;
  description?: string | null;
  messages: number;
  canRead: boolean;
  canPublish: boolean;
  needsApproval: boolean;
  [key: string]: unknown;
}

export interface Message<V = unknown> {
  topic: string;
  partition: number;
  offset: number;
  at: string;
  key: string | null;
  /** JSON when it parses as JSON, text when it is text. */
  value?: V;
  /** Raw bytes, when the value is neither JSON nor text. */
  valueBase64?: string;
  format?: string;
  headers?: Record<string, string>;
  producer?: { id: string; name: string };
  hash: string;
}

export interface PublishItem {
  key?: string;
  value?: unknown;
  valueBase64?: string;
  headers?: Record<string, string>;
  partition?: number;
}

export interface PublishResult {
  /** `published`, or `pending_approval` when the key's messages wait for a person. */
  status: string;
  offsets: { partition: number; offset: number; at: string }[] | null;
  /** The proposal's id, when the messages wait for approval. */
  proposal: string | null;
}

export interface ReadResult<V = unknown> {
  messages: Message<V>[];
  /** Where to carry on in each partition: pass it back as `offsets`. */
  next: Record<string, number>;
  start: Record<string, number>;
  end: Record<string, number>;
}

export interface ReadOptions {
  /** `earliest` (default), `latest` (only what comes next) or `tail` (the last `limit`). */
  from?: "earliest" | "latest" | "tail";
  partition?: number;
  offset?: number;
  /** Each partition from its own offset, such as the `next` of the previous read. */
  offsets?: Record<string | number, number>;
  /** The first message at or after this time. */
  since?: Date | string;
  /** Up to 1,000. */
  limit?: number;
  /** Milliseconds to wait when there is nothing yet (up to 30,000). */
  wait?: number;
}

export interface PollOptions {
  topics: string[];
  /** The most messages to return. */
  max?: number;
  /** Milliseconds to wait when there is nothing new (up to 30,000). */
  waitMs?: number;
  /** `auto` (default) commits what the previous poll returned; `manual` leaves it to `commit`. */
  commit?: "auto" | "manual";
  /** Where a new group starts: `earliest` or `latest`. */
  from?: "earliest" | "latest";
  sessionSeconds?: number;
}

export interface PollResult<V = unknown> {
  member: string;
  assignment: { topic: string; partition: number; committed: number; position: number; end: number }[];
  messages: Message<V>[];
  lag: number;
}

function strip<T>(r: { data: T | null; error: Result<T>["error"]; status: number }): Result<T> {
  return { data: r.data, error: r.error, status: r.status };
}

/** One consumer in a consumer group. It keeps its member id between polls. */
export class ConsumerGroup {
  /** This consumer's id in the group. Made by the server on the first poll if not given. */
  member: string | undefined;

  constructor(private readonly core: Core, readonly name: string, member?: string) {
    this.member = member;
  }

  private path(rest = ""): Promise<string> {
    return this.core.projectPath(`/streams/groups/${encodeURIComponent(this.name)}${rest}`);
  }

  /** New messages from the partitions this member holds. */
  async poll<V = unknown>(options: PollOptions): Promise<Result<PollResult<V>>> {
    const r = await this.core.request<PollResult<V>>("POST", await this.path("/poll"), { body: { ...options, member: this.member } });
    if (r.data?.member) this.member = r.data.member;
    return strip(r);
  }

  /** Records where this member got to. `offset` is the next one to read. */
  async commit(offsets: { topic: string; partition: number; offset: number; metadata?: string }[]): Promise<Result<unknown>> {
    return strip(await this.core.request("POST", await this.path("/commit"), { body: { member: this.member, offsets } }));
  }

  /** Commits what the messages up to and including these have reached: the next offset after each. */
  async commitMessages(messages: Pick<Message, "topic" | "partition" | "offset">[]): Promise<Result<unknown>> {
    const last = new Map<string, { topic: string; partition: number; offset: number }>();
    for (const m of messages) {
      const k = `${m.topic}\u0000${m.partition}`;
      const next = m.offset + 1;
      if ((last.get(k)?.offset ?? -1) < next) last.set(k, { topic: m.topic, partition: m.partition, offset: next });
    }
    return this.commit([...last.values()]);
  }

  /**
   * Leaves the group at once, handing this member's partitions to the others. It first commits what the last poll
   * returned, unless `commit` is `manual`.
   */
  async leave(options: { commit?: "auto" | "manual" } = {}): Promise<Result<null>> {
    const r = await this.core.request("POST", await this.path("/leave"), { body: { member: this.member, commit: options.commit } });
    return { data: null, error: r.error, status: r.status };
  }

  /** Moves the group in a topic: to `earliest`, `latest`, an `offset` or a time (`at`). `force` while members are running. */
  async reset(options: { topic: string; to: "earliest" | "latest" | "offset" | "time"; partition?: number; offset?: number; at?: Date | string; force?: boolean }): Promise<Result<unknown>> {
    const at = options.at instanceof Date ? options.at.toISOString() : options.at;
    return strip(await this.core.request("POST", await this.path("/reset"), { body: { ...options, at } }));
  }

  /** The group's members, and each partition's committed offset and lag. */
  async describe(): Promise<Result<Record<string, unknown>>> {
    return strip(await this.core.request<Record<string, unknown>>("GET", await this.path()));
  }
}

/** Kafka-style topics in the project's database. */
export class StreamsClient {
  constructor(private readonly core: Core) {}

  private path(rest: string): Promise<string> {
    return this.core.projectPath(`/streams${rest}`);
  }

  async listTopics(): Promise<Result<Topic[]>> {
    return strip(await this.core.request<Topic[]>("GET", await this.path("/topics")));
  }

  /** Makes a topic (project admins). `retentionHours` 0 keeps messages forever. */
  async createTopic(options: { name: string; partitions?: number; retentionHours?: number; retentionMessages?: number; description?: string }): Promise<Result<Topic>> {
    return strip(await this.core.request<Topic>("POST", await this.path("/topics"), { body: options }));
  }

  async getTopic(name: string): Promise<Result<Topic>> {
    return strip(await this.core.request<Topic>("GET", await this.path(`/topics/${encodeURIComponent(name)}`)));
  }

  async deleteTopic(name: string): Promise<Result<null>> {
    const r = await this.core.request("DELETE", await this.path(`/topics/${encodeURIComponent(name)}`));
    return { data: null, error: r.error, status: r.status };
  }

  /** Publishes one message. Messages with the same key stay in order. */
  async publish(topic: string, value: unknown, options: { key?: string; headers?: Record<string, string>; partition?: number; reason?: string } = {}): Promise<Result<PublishResult>> {
    return strip(await this.core.request<PublishResult>("POST", await this.path(`/topics/${encodeURIComponent(topic)}/messages`),
      { body: { ...options, value } }));
  }

  /** Publishes several messages in one request. */
  async publishBatch(topic: string, messages: PublishItem[], options: { reason?: string } = {}): Promise<Result<PublishResult>> {
    return strip(await this.core.request<PublishResult>("POST", await this.path(`/topics/${encodeURIComponent(topic)}/messages`),
      { body: { messages, reason: options.reason } }));
  }

  /** Reads messages without joining a group. Carry on from where you got to with `offsets: result.next`. */
  async read<V = unknown>(topic: string, options: ReadOptions = {}): Promise<Result<ReadResult<V>>> {
    const { offsets, since, ...rest } = options;
    const query: Record<string, string | number | undefined> = { ...rest };
    if (offsets) query.offsets = Object.entries(offsets).map(([p, o]) => `${p}:${o}`).join(",");
    if (since) query.since = since instanceof Date ? since.toISOString() : since;
    return strip(await this.core.request<ReadResult<V>>("GET", await this.path(`/topics/${encodeURIComponent(topic)}/messages`), { query }));
  }

  /** Checks a topic's hash chain: `valid` is false if a message was changed, removed or reordered. */
  async verify(topic: string): Promise<Result<{ valid: boolean; messages: number; partitions: unknown[] }>> {
    return strip(await this.core.request("GET", await this.path(`/topics/${encodeURIComponent(topic)}/verify`)));
  }

  /** A consumer in a group. Several consumers with different `member` ids share the partitions. */
  group(name: string, member?: string): ConsumerGroup {
    return new ConsumerGroup(this.core, name, member);
  }

  async listGroups(): Promise<Result<unknown[]>> {
    return strip(await this.core.request<unknown[]>("GET", await this.path("/groups")));
  }
}
