using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Realtime;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Streams;

/// <summary>A message on its way into a partition.</summary>
public sealed record NewMessage(byte[]? Key, byte[]? Value, string? Headers);

/// <summary>Where a message landed.</summary>
public sealed record Appended(int Partition, long Offset, DateTime At);

/// <summary>
/// The log itself: locking a partition's head, handing out offsets, and chaining each message's hash to the one before.
/// </summary>
public static class StreamLog
{
    public static readonly string Genesis = AuditChain.Genesis;

    public const int MaxKeyBytes = 4096;

    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    /// <summary>
    /// A message's hash: the previous message's hash and every field of this one, length-prefixed so no value can pass
    /// for a field boundary. Who published it is included, so a message cannot be passed off as someone else's.
    /// </summary>
    public static string Hash(string prev, StreamMessage m)
    {
        var sb = new StringBuilder();
        foreach (var field in new[]
                 {
                     prev, m.ProjectId, m.Topic, m.Partition.ToString(CultureInfo.InvariantCulture), m.Offset.ToString(CultureInfo.InvariantCulture),
                     Clock.Format(m.At), m.Key is null ? "-" : Convert.ToBase64String(m.Key), m.Value is null ? "-" : Convert.ToBase64String(m.Value),
                     m.Headers ?? "", m.ProducerId, m.ProducerName,
                 })
        {
            sb.Append(field.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(field).Append('|');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    /// <summary>
    /// The partition for a key: murmur2 of its bytes, as Kafka's Java producer does, so a Kafka client and Anchorbase's own
    /// API put the same key in the same partition.
    /// </summary>
    public static int PartitionFor(byte[] key, int partitions) => (Murmur2(key) & 0x7fffffff) % partitions;

    public static int Murmur2(ReadOnlySpan<byte> data)
    {
        unchecked
        {
            const uint m = 0x5bd1e995;
            const int r = 24;
            var length = data.Length;
            var h = 0x9747b28cu ^ (uint)length;
            var length4 = length / 4;
            for (var i = 0; i < length4; i++)
            {
                var i4 = i * 4;
                var k = data[i4] | ((uint)data[i4 + 1] << 8) | ((uint)data[i4 + 2] << 16) | ((uint)data[i4 + 3] << 24);
                k *= m;
                k ^= k >> r;
                k *= m;
                h *= m;
                h ^= k;
            }

            var tail = length & ~3;
            switch (length % 4)
            {
                case 3:
                    h ^= (uint)data[tail + 2] << 16;
                    goto case 2;
                case 2:
                    h ^= (uint)data[tail + 1] << 8;
                    goto case 1;
                case 1:
                    h ^= data[tail];
                    h *= m;
                    break;
            }

            h ^= h >> 13;
            h *= m;
            h ^= h >> 15;
            return (int)h;
        }
    }

    private static readonly ConcurrentDictionary<string, int> RoundRobin = new();

    /// <summary>Messages with no key are spread over the partitions in turn.</summary>
    public static int NextPartition(string projectId, string topic, int partitions) =>
        (int)((uint)RoundRobin.AddOrUpdate($"{projectId}/{topic}", 0, (_, n) => unchecked(n + 1)) % (uint)partitions);

    /// <summary>
    /// Locks a partition's head for the rest of the current transaction (PostgreSQL: FOR UPDATE). On SQLite the
    /// transaction itself holds the database's write lock, and the head's offset is a concurrency token besides.
    /// </summary>
    public static async Task<StreamPartition?> LockAsync(AnchorDb db, string projectId, string topic, int partition, CancellationToken ct)
    {
        if (db.Database.IsNpgsql())
        {
            return await db.StreamPartitions.FromSqlInterpolated(
                    $"SELECT * FROM \"StreamPartitions\" WHERE \"ProjectId\" = {projectId} AND \"Topic\" = {topic} AND \"Partition\" = {partition} FOR UPDATE")
                .SingleOrDefaultAsync(ct);
        }

        return await db.StreamPartitions.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Topic == topic && x.Partition == partition, ct);
    }

    /// <summary>Gives messages their offsets, time and hashes after a locked head, and moves the head on.</summary>
    public static List<StreamMessage> Chain(StreamPartition head, IEnumerable<NewMessage> messages, Actor producer)
    {
        var at = Clock.Now();
        if (head.LastAt is { } last && last > at) at = last; // Never earlier than the message before.
        var prev = string.IsNullOrEmpty(head.LastHash) ? Genesis : head.LastHash;
        var chained = new List<StreamMessage>();
        foreach (var n in messages)
        {
            var m = new StreamMessage
            {
                ProjectId = head.ProjectId, Topic = head.Topic, Partition = head.Partition, Offset = head.NextOffset, At = at,
                Key = n.Key, Value = n.Value, Headers = n.Headers, ProducerId = producer.Id, ProducerName = producer.Name,
            };
            m.Hash = Hash(prev, m);
            prev = m.Hash;
            head.NextOffset++;
            chained.Add(m);
        }

        head.LastHash = prev;
        head.LastAt = at;
        return chained;
    }

    /// <summary>Writes chained messages in the current transaction: PostgreSQL's binary COPY for a batch, inserts otherwise.</summary>
    public static async Task InsertAsync(AnchorDb db, List<StreamMessage> messages, CancellationToken ct)
    {
        if (!db.Database.IsNpgsql() || messages.Count < 16)
        {
            db.StreamMessages.AddRange(messages);
            return;
        }

        var conn = (Npgsql.NpgsqlConnection)db.Database.GetDbConnection();
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
        await using var copy = await conn.BeginBinaryImportAsync(
            "COPY \"StreamMessages\" (\"ProjectId\", \"Topic\", \"Partition\", \"Offset\", \"At\", \"Key\", \"Value\", \"Headers\", \"ProducerId\", \"ProducerName\", \"Hash\") FROM STDIN (FORMAT BINARY)", ct);
        foreach (var m in messages)
        {
            await copy.StartRowAsync(ct);
            await copy.WriteAsync(m.ProjectId, NpgsqlTypes.NpgsqlDbType.Text, ct);
            await copy.WriteAsync(m.Topic, NpgsqlTypes.NpgsqlDbType.Text, ct);
            await copy.WriteAsync(m.Partition, NpgsqlTypes.NpgsqlDbType.Integer, ct);
            await copy.WriteAsync(m.Offset, NpgsqlTypes.NpgsqlDbType.Bigint, ct);
            await copy.WriteAsync(DateTime.SpecifyKind(m.At, DateTimeKind.Utc), NpgsqlTypes.NpgsqlDbType.TimestampTz, ct);
            if (m.Key is null) await copy.WriteNullAsync(ct);
            else await copy.WriteAsync(m.Key, NpgsqlTypes.NpgsqlDbType.Bytea, ct);
            if (m.Value is null) await copy.WriteNullAsync(ct);
            else await copy.WriteAsync(m.Value, NpgsqlTypes.NpgsqlDbType.Bytea, ct);
            if (m.Headers is null) await copy.WriteNullAsync(ct);
            else await copy.WriteAsync(m.Headers, NpgsqlTypes.NpgsqlDbType.Text, ct);
            await copy.WriteAsync(m.ProducerId, NpgsqlTypes.NpgsqlDbType.Text, ct);
            await copy.WriteAsync(m.ProducerName, NpgsqlTypes.NpgsqlDbType.Text, ct);
            await copy.WriteAsync(m.Hash, NpgsqlTypes.NpgsqlDbType.Text, ct);
        }

        await copy.CompleteAsync(ct);
    }

    // ---------------------------------------------------------------- Encoding

    public static string? HeadersJson(IReadOnlyCollection<KeyValuePair<string, byte[]>>? headers)
    {
        if (headers is null || headers.Count == 0) return null;
        var array = new JsonArray();
        foreach (var (k, v) in headers) array.Add(new JsonArray(k, Convert.ToBase64String(v)));
        return array.ToJsonString();
    }

    public static List<KeyValuePair<string, byte[]>> ReadHeaders(string? json)
    {
        var list = new List<KeyValuePair<string, byte[]>>();
        if (string.IsNullOrEmpty(json) || JsonNode.Parse(json) is not JsonArray array) return list;
        foreach (var pair in array)
        {
            if (pair is JsonArray { Count: 2 } p && p[0]?.GetValue<string>() is { } k && p[1]?.GetValue<string>() is { } v)
                list.Add(new(k, Convert.FromBase64String(v)));
        }

        return list;
    }

    /// <summary>Text, if the bytes are valid UTF-8; null otherwise.</summary>
    public static string? Utf8(byte[]? bytes)
    {
        if (bytes is null) return null;
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    /// <summary>
    /// How a value reads: JSON when it parses as JSON, text when it is UTF-8, otherwise base64. A value published
    /// through the API as JSON comes back as the same JSON.
    /// </summary>
    public static (JsonNode? Value, string? Base64, string Format) Describe(byte[]? value)
    {
        if (value is null) return (null, null, "null");
        if (Utf8(value) is { } text)
        {
            if (text.Length > 0 && LooksLikeJson(text))
            {
                try { return (JsonNode.Parse(text), null, "json"); }
                catch (System.Text.Json.JsonException) { }
            }

            return (JsonValue.Create(text), null, "text");
        }

        return (null, Convert.ToBase64String(value), "binary");
    }

    private static bool LooksLikeJson(string text)
    {
        var c = text.TrimStart() is { Length: > 0 } t ? t[0] : ' ';
        return c is '{' or '[' or '"' or '-' or (>= '0' and <= '9') || text is "true" or "false" or "null";
    }
}

/// <summary>
/// Wakes consumers waiting on a topic. On PostgreSQL other servers sharing the database hear of new messages through
/// the cluster bus, so a consumer is woken whichever server took the message.
/// </summary>
public sealed class StreamSignals(ChangeNotifier notifier, ClusterBus bus)
{
    public static string Key(string projectId, string topic) => $"stream:{projectId}:{topic}";

    /// <summary>Take before reading: it completes on the next message after this moment.</summary>
    public Task Signal(string projectId, string topic) =>
        topic == StreamService.AuditTopic || topic.StartsWith(StreamService.TablePrefix, StringComparison.Ordinal)
            ? notifier.Signal(projectId) // Table streams and the audit log move with the project's own writes.
            : notifier.Signal(Key(projectId, topic));

    public void Notify(string projectId, string topic)
    {
        notifier.Notify(Key(projectId, topic), wakeAny: false);
        if (bus.Enabled) _ = bus.PublishAsync(new ClusterBus.Message("s", projectId, bus.InstanceId, Channel: topic));
    }

    /// <summary>Waits for any of these signals, or the time to pass.</summary>
    public static async Task WaitAsync(IEnumerable<Task> signals, TimeSpan timeout, CancellationToken ct)
    {
        if (timeout <= TimeSpan.Zero) return;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var delay = Task.Delay(timeout, cts.Token);
        await Task.WhenAny(signals.Append(delay));
        await cts.CancelAsync();
    }
}

/// <summary>
/// Group commit for appends. Messages for one partition are queued and written by one worker, many requests to a
/// transaction: the partition's head is locked once, every message is chained onto it, and the whole group pays for a
/// single commit. Partitions are independent, so they append in parallel; on several servers they take turns on the lock.
/// </summary>
public sealed class StreamAppender(IServiceScopeFactory scopes, StreamSignals signals, ILogger<StreamAppender> log)
{
    private const int MaxBatchMessages = 5000;

    private sealed class Item(IReadOnlyList<NewMessage> messages, Actor producer)
    {
        public IReadOnlyList<NewMessage> Messages { get; } = messages;
        public Actor Producer { get; } = producer;
        public TaskCompletionSource<IReadOnlyList<Appended>> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class Queue
    {
        public readonly ConcurrentQueue<Item> Items = new();
        public int Running;
    }

    private readonly ConcurrentDictionary<(string Project, string Topic, int Partition), Queue> _queues = new();

    public Task<IReadOnlyList<Appended>> AppendAsync(string projectId, string topic, int partition, IReadOnlyList<NewMessage> messages, Actor producer)
    {
        var item = new Item(messages, producer);
        var key = (projectId, topic, partition);
        var queue = _queues.GetOrAdd(key, _ => new Queue());
        queue.Items.Enqueue(item);
        if (Interlocked.CompareExchange(ref queue.Running, 1, 0) == 0) _ = Task.Run(() => DrainAsync(key, queue));
        return item.Done.Task;
    }

    private async Task DrainAsync((string Project, string Topic, int Partition) key, Queue queue)
    {
        while (true)
        {
            var batch = new List<Item>();
            var count = 0;
            while (count < MaxBatchMessages && queue.Items.TryPeek(out var next) && (batch.Count == 0 || count + next.Messages.Count <= MaxBatchMessages)
                   && queue.Items.TryDequeue(out next))
            {
                batch.Add(next);
                count += next.Messages.Count;
            }

            if (batch.Count > 0)
            {
                try
                {
                    await RunBatchAsync(key, batch);
                }
                catch (Exception e)
                {
                    if (e is not ApiError) log.LogWarning(e, "Appending to {Topic}/{Partition} of {Project} failed", key.Topic, key.Partition, key.Project);
                    foreach (var item in batch) item.Done.TrySetException(e);
                }
            }

            Interlocked.Exchange(ref queue.Running, 0);
            if (queue.Items.IsEmpty || Interlocked.CompareExchange(ref queue.Running, 1, 0) != 0) return;
        }
    }

    private async Task RunBatchAsync((string Project, string Topic, int Partition) key, List<Item> batch)
    {
        using var services = scopes.CreateProjectScope(key.Project);
        var db = services.ServiceProvider.GetRequiredService<AnchorDb>();
        db.Database.AutoSavepointsEnabled = false;
        await using var tx = await db.Database.BeginTransactionAsync();
        var head = await StreamLog.LockAsync(db, key.Project, key.Topic, key.Partition, CancellationToken.None)
                   ?? throw new ApiError(404, "not_found", $"No topic '{key.Topic}' (or it has no partition {key.Partition}).");

        var results = new List<IReadOnlyList<Appended>>(batch.Count);
        var all = new List<StreamMessage>();
        foreach (var item in batch)
        {
            var chained = StreamLog.Chain(head, item.Messages, item.Producer);
            all.AddRange(chained);
            results.Add(chained.Select(m => new Appended(m.Partition, m.Offset, m.At)).ToList());
        }

        await StreamLog.InsertAsync(db, all, CancellationToken.None);
        await db.SaveChangesAsync();
        await tx.CommitAsync();

        for (var i = 0; i < batch.Count; i++) batch[i].Done.TrySetResult(results[i]);
        signals.Notify(key.Project, key.Topic);
    }
}
