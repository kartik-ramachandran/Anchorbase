namespace Anchorbase.Api.Domain;

/// <summary>
/// A stream: an append-only log of messages, split into partitions. A message's key picks its partition, so every
/// message with one key stays in order. Messages are kept for <see cref="RetentionHours"/> (and at most
/// <see cref="RetentionMessages"/> per partition), then removed from the front.
/// </summary>
public sealed class StreamTopic
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public int Partitions { get; set; } = 1;

    /// <summary>Null: kept for ever.</summary>
    public int? RetentionHours { get; set; }

    /// <summary>The most messages kept in each partition. Null: no limit.</summary>
    public long? RetentionMessages { get; set; }

    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// The head of one partition. Appending locks this row, so offsets in a partition are handed out one at a time and the
/// hash chain stays linear. Messages before <see cref="LogStartOffset"/> have been removed by retention;
/// <see cref="StartPrevHash"/> is the hash of the last one removed, so the chain can still be checked from there.
/// </summary>
public sealed class StreamPartition
{
    public string ProjectId { get; set; } = "";
    public string Topic { get; set; } = "";
    public int Partition { get; set; }

    /// <summary>The offset the next message gets (Kafka's high watermark).</summary>
    public long NextOffset { get; set; }

    public long LogStartOffset { get; set; }
    public string LastHash { get; set; } = "";
    public string StartPrevHash { get; set; } = "";
    public DateTime? LastAt { get; set; }
}

/// <summary>
/// One message. Key and value are bytes (JSON, text, or anything else). Who published it is part of the message and of
/// its hash, which also covers the previous message's hash: changing or removing a message breaks the chain after it.
/// </summary>
public sealed class StreamMessage
{
    public string ProjectId { get; set; } = "";
    public string Topic { get; set; } = "";
    public int Partition { get; set; }
    public long Offset { get; set; }

    /// <summary>When it was appended (the log's own time, never earlier than the message before it).</summary>
    public DateTime At { get; set; }

    public byte[]? Key { get; set; }
    public byte[]? Value { get; set; }

    /// <summary>Headers as a JSON array of [name, base64 value] pairs (names may repeat, as in Kafka). Null: none.</summary>
    public string? Headers { get; set; }

    public string ProducerId { get; set; } = "";
    public string ProducerName { get; set; } = "";
    public string Hash { get; set; } = "";
}

/// <summary>
/// A consumer group: consumers that share a topic's partitions between them and remember where they got to. A group
/// belongs to the key that first used it; other keys (other than project admins) cannot join it and take its messages.
/// </summary>
public sealed class StreamGroup
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string OwnerKeyId { get; set; } = "";
    public string OwnerName { get; set; } = "";

    /// <summary>http (Anchorbase's own API), kafka (Kafka clients) or function (a function triggered by a topic).</summary>
    public string Kind { get; set; } = "http";

    /// <summary>Kafka clients only: the generation, protocol and members' assignments, as the group coordinator keeps them.</summary>
    public int Generation { get; set; }

    public string? StateJson { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A consumer in a group, alive while it keeps polling.</summary>
public sealed class StreamMember
{
    public string ProjectId { get; set; } = "";
    public string Group { get; set; } = "";
    public string MemberId { get; set; } = "";
    public string? ClientName { get; set; }

    /// <summary>The topics it reads, as a JSON array.</summary>
    public string TopicsJson { get; set; } = "[]";

    public int SessionSeconds { get; set; } = 30;
    public DateTime JoinedAt { get; set; }
    public DateTime LastSeen { get; set; }
}

/// <summary>
/// A group's place in one partition. <see cref="Committed"/> is the next offset to read once everything before it is
/// done (Kafka's committed offset). <see cref="Owner"/> is the member reading the partition now, for as long as its
/// lease lasts; <see cref="Position"/> is how far it has been given messages. If the owner stops, the lease runs out and
/// another member carries on from <see cref="Committed"/>: messages it had not finished are delivered again, never lost.
/// </summary>
public sealed class StreamCursor
{
    public string ProjectId { get; set; } = "";
    public string Group { get; set; } = "";
    public string Topic { get; set; } = "";
    public int Partition { get; set; }
    public long Committed { get; set; }
    public DateTime? CommittedAt { get; set; }
    public string? Metadata { get; set; }
    public string? Owner { get; set; }
    public DateTime? LeaseUntil { get; set; }
    public long Position { get; set; }
}

/// <summary>
/// A server speaking the Kafka protocol, in the region's home database: servers find each other here, and share out the
/// partitions they lead and the consumer groups they coordinate. A server that stops checking in drops out.
/// </summary>
public sealed class KafkaNode
{
    public int NodeId { get; set; }
    public string InstanceId { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; }
    public DateTime LastSeen { get; set; }
}
