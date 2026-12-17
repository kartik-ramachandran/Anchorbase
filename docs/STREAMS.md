# Streams

Streams are Kafka-style topics: logs of messages that any number of consumers read in order, each at its own pace. They live in the project's own database, next to its tables, and they follow the same rules as everything else in Anchorbase:
- keys and grants decide who reads and publishes;
- an agent's messages can wait for a person's approval;
- every message is hash-chained, so tampering shows.

You can use them in four ways: over HTTP, from Kafka clients over the Kafka protocol, from edge functions, and from agents over MCP.

- [What there is](#what-there-is)
- [Topics](#topics)
- [Publishing](#publishing)
- [Reading](#reading)
- [Consumer groups](#consumer-groups)
- [Tables and the audit log as streams](#tables-and-the-audit-log-as-streams)
- [Access and approval](#access-and-approval)
- [Kafka clients](#kafka-clients)
- [Functions on a topic](#functions-on-a-topic)
- [Agents (MCP)](#agents-mcp)
- [Several servers](#several-servers)
- [Settings](#settings)
- [Speed](#speed)
- [What it is not](#what-it-is-not)

## What there is

| | |
|---|---|
| **Topics and partitions** | A topic has 1 to 256 partitions. A message's key picks its partition (murmur2, the way Kafka's Java producer does), so messages with the same key stay in order. |
| **Retention and replay** | Topics keep messages for a time (7 days unless you say otherwise), a count per partition, or forever. Read from any offset, from the start, from the end, or from a time. |
| **Consumer groups** | Consumers in a group share the partitions. Each partition is read by one member at a time. If a member stops, the others take over its partitions after its session ends and carry on from its last commit. Delivery is at least once: nothing is skipped. |
| **Long polling** | A read that finds nothing can wait up to 30 seconds for the next message. Consumers on any server are woken when a message lands on any other. |
| **A hash chain per partition** | Each message's hash covers its contents, who published it, and the previous message's hash. **Check chain** in the studio (or `/verify`) shows the first message that was changed, removed or reordered. Retention removes messages from the front and records where the chain now starts, so it can still be checked. |
| **Tables as streams** | Every table is a read-only topic of its changes (`table.orders`), and the audit log is one too (`audit`). Each event is the audit entry itself, so a change and its event cannot disagree. |
| **The Kafka protocol** | Kafka clients and tools connect with a project key as their password and get that key's grants. |
| **Functions and agents** | Edge functions can run on each batch of new messages, and publish onward. Agents have MCP tools to list, publish, read and consume. |

## Topics

Create topics in the studio under **Streams**, with the API, or with Kafka's admin tools. Only a project admin can create, change or delete one; agents cannot.

```http
POST /v1/projects/{project}/streams/topics
{ "name": "orders.events", "partitions": 6, "retentionHours": 168, "retentionMessages": 0, "description": "Every step of every order" }
```

- **Names** are letters, digits, `.`, `_` and `-`. `table.*`, `audit` and names starting with `__` are reserved.
- **Retention:** `retentionHours` of 0 keeps messages forever. `retentionMessages` of 0 means no count limit. When both are set, whichever removes more applies.
- **Partitions** can be added later (`PATCH /topics/{name}`) but never removed. As in Kafka, adding partitions changes which partition a key maps to from then on.
- **Deleting a topic** removes its messages and every group's place in it. The audit log records who did it and how many messages there were.

`GET /topics` lists the topics the caller can see, with their message counts, plus the tables' streams and the audit stream. `GET /topics/{name}` adds each partition's start, end and head hash.

## Publishing

```http
POST /v1/projects/{project}/streams/topics/orders.events/messages
{ "key": "order-42", "value": { "status": "paid" }, "headers": { "source": "checkout" } }
```

To publish several at once, send them in `messages`: `{ "messages": [ { "key": …, "value": … }, … ], "reason": "…" }`. That is up to 1,000 messages a request, each up to 1 MiB; both limits are settings.

- **Value:** any JSON. For raw bytes, use `valueBase64`.
- **Partition:** with no `partition` given, the key picks it. Messages with no key go to each partition in turn.
- **Response:** `201` with where each message landed (`partition`, `offset`, `at`), or `202` with a proposal when the caller's grant needs approval.

Appends to one partition are grouped: requests arriving together share one transaction and one commit. Each message gets the next offset in its partition, and the time it was appended, never earlier than the message before it.

## Reading

```http
GET /v1/projects/{project}/streams/topics/orders.events/messages?from=earliest&limit=100&wait=20000
```

| Parameter | |
|---|---|
| `from` | `earliest` (the default), `latest` (only what comes next), or `tail` (the last `limit` messages) |
| `partition`, `offset` | One partition, from an offset |
| `offsets` | Each partition from its own offset: `0:120,1:98` (what the previous read returned as `next`) |
| `since` | The first message at or after a time |
| `limit` | Up to 1,000 |
| `wait` | Milliseconds to wait when there is nothing yet (up to 30,000) |

The answer lists the messages in time order, plus `next`, `start` and `end` for each partition. Each message has its `partition`, `offset`, `at`, `key`, `value` (JSON when it parses as JSON, text when it is text, otherwise `valueBase64`), `headers`, `producer` (the key that published it) and `hash`.

Reading this way doesn't remember where you got to. For that, use a group.

## Consumer groups

```http
POST /v1/projects/{project}/streams/groups/billing/poll
{ "topics": ["orders.events"], "member": "worker-1", "max": 100, "waitMs": 20000 }
```

Each worker polls with its own `member` id; with none, one is made and returned for the next poll.

**Sharing the partitions.** Members that have polled within their session (30 seconds by default, `sessionSeconds` to change it) split the partitions between them. Every member works out the same split, so they agree without talking to each other. A partition changes hands only once its old holder lets it go: the holder sees it is no longer theirs at its next poll, or its lease runs out. Two members are never given the same partition at once.

**Committing.** `commit: "auto"` (the default) commits what the previous poll returned when you poll again: you are back for more, so you have finished those. With `commit: "manual"`, commit yourself with `POST /groups/{group}/commit { member, offsets: [{ topic, partition, offset }] }`, where `offset` is the next one to read. A commit for a partition that has moved to another member is refused, so a slow worker cannot undo the new owner's progress.

**Leaving.** `POST /groups/{group}/leave { member }` hands its partitions over at once, instead of waiting for its session to end.

**Replay or skip.** `POST /groups/{group}/reset { topic, to: "earliest" | "latest" | "offset" | "time", offset?, at? }`. While members are running this needs `force: true`, which makes them start again from the new place. The studio's group panel has **Replay from the start** and **Skip to the end**.

**Lag.** `GET /groups` and `GET /groups/{group}` show the members and each partition's committed offset, end and lag.

**Who can use a group.** A group belongs to the key that first used it. Other keys (except project admins) cannot join it or move it, so one agent can't take another's messages by joining its group. Groups used by Kafka clients and groups used over HTTP are kept apart: each name is one or the other.

## Tables and the audit log as streams

Every table can be read as `table.<name>`, with one event per change to a row:

```json
{ "op": "update", "table": "orders", "id": "o1", "before": { "status": "open" }, "after": { "status": "paid" },
  "actor": { "id": "key_…", "name": "billing bot", "kind": "agent" }, "via": "Approved prop_… ", "seq": 1042, "hash": "…" }
```

The key is the row's id. The offset is the change's place in the project's audit log. Offsets go up in commit order but skip the entries for other tables, the way a compacted Kafka topic skips. Events are read from the audit log itself, so a row change and its event are one write: you never see an event for a change that rolled back, and you never miss one. They cost nothing extra to write. A key reads a table's stream if it may read the table.

`audit` is the whole audit log as a stream: every change by everyone, with the chain hashes. Only people and keys that may read the audit log can read it. It's a simple way to send the log to a SIEM, a data lake or another region.

Both are read-only, and are kept as long as the audit log keeps them. A table renamed later is streamed under its new name from then on.

## Access and approval

Grants name topics as `topic:<name>`:

| Grant | Means |
|---|---|
| `topic:orders.events` with `read` | May read it and consume it as a group |
| … with `write` | May publish to it |
| … with `requireApproval` (the default for agents) | What it publishes waits as one proposal per request, until a person approves it |
| `topic:orders.*`, `topic:*`, `*` | Every topic whose name starts with `orders.`, every topic, everything |

A topic a key has no grant on doesn't exist for that key: it is not listed, and reading it or publishing to it answers 404 (`UNKNOWN_TOPIC_OR_PARTITION` for Kafka clients).

**Held messages.** These appear in **Approvals** with the agent's reason. Approving appends them in the same transaction that marks the proposal approved, so neither can happen without the other. They are published as the agent's messages, with headers `anchorbase-approved-by` and `anchorbase-proposal`, so consumers can tell. A Kafka producer whose messages are held is told they were accepted, at offset -1. They appear on the topic once someone approves them.

Creating, changing and deleting topics are audited, like every other change to a project.

## Kafka clients

Turn on the listener and tell clients where to find it:

```bash
Anchorbase__Streams__Kafka__Enabled=true
Anchorbase__Streams__Kafka__AdvertisedHost=kafka.example.com   # the name clients reach this server by
Anchorbase__Streams__Kafka__CertificatePath=/certs/kafka.pfx   # TLS; without it the listener is SASL_PLAINTEXT
```

Clients sign in with SASL/PLAIN: by convention the user name is the project id, and the password is a project key. The **Streams** page shows the exact settings under **Connect → Kafka clients**.

```properties
bootstrap.servers=kafka.example.com:9092
security.protocol=SASL_SSL
sasl.mechanism=PLAIN
sasl.username=prj_…
sasl.password=<a project key>
```

**Works:**
- producing, including idempotent producers' retries;
- consuming;
- consumer groups with Kafka's own assignors and rebalancing;
- committing and fetching offsets;
- listing offsets by time;
- metadata;
- creating and deleting topics with admin tools (owner keys only; `retention.ms` is kept);
- gzip compression.

It is tested with Confluent's .NET client (librdkafka), which the Python, Go and many other clients are built on. It speaks the protocol versions those clients and Kafka's Java client use.

**Not supported:**
- transactions (exactly-once across topics);
- snappy, lz4 and zstd compression (use none or gzip);
- the newer consumer group protocol (KIP-848; clients use the classic one by default);
- Kafka's ACL, config and quota APIs. Access is managed with grants instead.

Timestamps are the time Anchorbase appended each message, not the producer's.

A Kafka key and an HTTP key that are the same bytes land in the same partition, so producers on either side keep one key's messages in order. That holds when the Kafka client uses murmur2: the Java client's default, and `partitioner=murmur2_random` in librdkafka-based clients.

## Functions on a topic

Set a function's **Runs on topic** (a topic, or a table's stream such as `table.orders`) and it runs on each batch of new messages:

```js
export default async (req, ctx) => {
  const { topic, messages } = await req.json();   // ctx.trigger is "topic"
  for (const m of messages) {
    await streams.publish('orders.audited', { checked: m.value }, { key: m.key });
  }
};
```

- **Where it starts.** It begins at the end of the topic, from the moment it is set: no backlog, and not a table's whole history. Replay from the studio's group panel (the group is `function.<name>`).
- **Several servers.** Each server is a member of that group, so they split the partitions between them.
- **Failures.** A batch is committed only when the run succeeds. A run that throws, or answers 500 or above, gets the same messages again, waiting longer each time up to a minute. Nothing is skipped.
- **Publishing.** `streams.publish` is available to every function. A function with **Changes need approval** has its messages held too.

## Agents (MCP)

| Tool | |
|---|---|
| `list_topics` | Topics the agent can read or publish to, with the tables' streams |
| `publish_message` | `{ topic, key?, value, headers?, reason }`, which answers published or pending_approval |
| `read_topic` | From the start, an offset, or the last few, without remembering where it got to |
| `consume` | As a group, committing what the previous call returned: each call gives what is new |

## Several servers

Servers sharing one database already share every topic, because the log is in the database. Consumers polling over HTTP on different servers form one group, and long polls are woken across servers.

For Kafka clients, give each server its own `NodeId` and `AdvertisedHost`. Each server records itself in the database and checks in every few seconds; servers that stop checking in drop out within about 20 seconds. Clients then see every live server as a broker:
- **Partitions** are shared out among them as leaders. Any server can serve any partition, so a client with out-of-date metadata still works.
- **Consumer groups** are each coordinated by one server, picked the same way by every server. If that server dies, clients find the next one and rejoin, carrying on from their committed offsets.

Durability and replication come from PostgreSQL: a message is safe once its transaction commits, and as safe as the database is. Anchorbase doesn't replicate logs between servers itself.

## Settings

Under `Anchorbase:Streams` (environment: `Anchorbase__Streams__…`):

| Setting | Default | |
|---|---|---|
| `Enabled` | `true` | Off: no streams API, workers or listener |
| `DefaultRetentionHours` | `168` | For new topics that don't say. 0 keeps messages forever |
| `MaxPartitions` | `256` | The most partitions a topic may have |
| `MaxMessageBytes` | `1048576` | The largest message value |
| `MaxMessagesPerRequest` | `1000` | Over HTTP |
| `RetentionCheckSeconds` | `60` | How often expired messages are removed |
| `TriggerPollMilliseconds` | `1000` | How often functions on topics look for new messages |
| `TriggerBatch` | `100` | The most messages one function run is given |
| `SessionSeconds` | `30` | How long an HTTP group member may go without polling |
| `Kafka:Enabled` | `false` | The Kafka listener |
| `Kafka:ListenAddress`, `Kafka:Port` | `0.0.0.0`, `9092` | Where it listens |
| `Kafka:AdvertisedHost`, `Kafka:AdvertisedPort` | `localhost`, the port | What clients are told to connect to |
| `Kafka:NodeId` | `0` | This server's broker id: one per server |
| `Kafka:CertificatePath`, `Kafka:CertificatePassword` | | A .pfx for TLS (SASL_SSL) |
| `Kafka:MaxRequestBytes` | `104857600` | The largest request a client may send |
| `Kafka:InitialRebalanceDelayMs` | `3000` | How long a new group waits for more members (Kafka's `group.initial.rebalance.delay.ms`) |
| `Kafka:MaxConnections` | `1000` | Connections at once |

## Speed

Measured with `tools/bench/StreamBench`, against one Anchorbase server and PostgreSQL 17 in Docker on the same laptop (32 logical cores, Windows 11), in December 2026. Results go to `data/bench/streams-<label>.json`.

| | |
|---|---|
| Publishing over HTTP: 16 clients, 100 messages of 200 bytes a request, 12 partitions | about 28,700 messages a second |
| Producing with a Kafka client: one producer (librdkafka), `acks=all`, 12 partitions | about 36,500 messages a second |
| Consuming with a Kafka client: one consumer in a group | about 72,000 messages a second |
| From produce (`acks=all`) to a waiting consumer having it | 12 ms median, 37 ms at the 99th percentile |

This is far below a Kafka cluster, which moves millions of messages a second across many machines. It's plenty for agents, apps and services. Each topic's messages are written to PostgreSQL in batches, so throughput grows with the batch: many small requests cost more than a few large ones.

```bash
cd tools/bench/StreamBench
dotnet run -c Release -- --admin-key <platform admin key> --kafka localhost:9092 --seconds 15
```

## What it is not

- **Not a Kafka replacement at Kafka's scale.** The log is stored in PostgreSQL rows: about 100 bytes of overhead a message, plus an index entry. Use Kafka for millions of messages a second or petabytes of retention. Use Anchorbase streams when you want the log beside your data, with the same keys, approvals and audit trail.
- **No exactly-once across topics.** Delivery to groups is at least once: write consumers so that handling a message twice does no harm, for example by keying writes on the message's offset or id.
- **No log compaction.** Retention removes from the front, by time or count. Keeping only the newest message per key is not supported.
- **One database per project.** A topic is as available as its project's database, and moves with the project between regions.
