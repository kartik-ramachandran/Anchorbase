using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Text;

namespace Anchorbase.Api.Kafka;

/// <summary>The Kafka API keys Anchorbase answers.</summary>
public static class ApiKey
{
    public const short Produce = 0, Fetch = 1, ListOffsets = 2, Metadata = 3, OffsetCommit = 8, OffsetFetch = 9, FindCoordinator = 10,
        JoinGroup = 11, Heartbeat = 12, LeaveGroup = 13, SyncGroup = 14, SaslHandshake = 17, ApiVersions = 18, CreateTopics = 19,
        DeleteTopics = 20, InitProducerId = 22, SaslAuthenticate = 36;

    /// <summary>
    /// The versions spoken, for each API: those before Kafka's "flexible" encodings (except ApiVersions, which clients
    /// open with). Every current client negotiates down to these.
    /// </summary>
    public static readonly IReadOnlyDictionary<short, (short Min, short Max)> Supported = new Dictionary<short, (short, short)>
    {
        [Produce] = (3, 8), [Fetch] = (4, 11), [ListOffsets] = (1, 5), [Metadata] = (1, 8), [OffsetCommit] = (2, 7), [OffsetFetch] = (1, 5),
        [FindCoordinator] = (0, 2), [JoinGroup] = (2, 5), [Heartbeat] = (0, 3), [LeaveGroup] = (0, 3), [SyncGroup] = (0, 3),
        [SaslHandshake] = (0, 1), [ApiVersions] = (0, 3), [CreateTopics] = (2, 4), [DeleteTopics] = (1, 3), [InitProducerId] = (0, 1),
        [SaslAuthenticate] = (0, 1),
    };
}

/// <summary>Kafka error codes Anchorbase returns.</summary>
public static class KafkaError
{
    public const short None = 0, OffsetOutOfRange = 1, CorruptMessage = 2, UnknownTopicOrPartition = 3, MessageTooLarge = 10,
        CoordinatorNotAvailable = 15, NotCoordinator = 16, InvalidTopic = 17, IllegalGeneration = 22, InconsistentGroupProtocol = 23,
        InvalidGroupId = 24, UnknownMemberId = 25, RebalanceInProgress = 27, TopicAuthorizationFailed = 29, GroupAuthorizationFailed = 30,
        UnsupportedSaslMechanism = 33, IllegalSaslState = 34, UnsupportedVersion = 35, TopicAlreadyExists = 36, InvalidPartitions = 37,
        InvalidRequest = 42, PolicyViolation = 44, SaslAuthenticationFailed = 58, UnsupportedCompressionType = 76, UnknownServerError = -1;
}

/// <summary>A request that cannot be answered: the error code to send back.</summary>
public sealed class KafkaException(short code, string message) : Exception(message)
{
    public short Code { get; } = code;
}

/// <summary>Reads Kafka's big-endian encoding.</summary>
public sealed class KafkaReader(ReadOnlyMemory<byte> data)
{
    private readonly ReadOnlyMemory<byte> _data = data;
    public int Position { get; set; }
    public int Remaining => _data.Length - Position;
    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || Position + n > _data.Length) throw new KafkaException(KafkaError.InvalidRequest, "The request ended early.");
        var span = _data.Span.Slice(Position, n);
        Position += n;
        return span;
    }

    public sbyte Int8() => (sbyte)Take(1)[0];
    public bool Bool() => Take(1)[0] != 0;
    public short Int16() => BinaryPrimitives.ReadInt16BigEndian(Take(2));
    public int Int32() => BinaryPrimitives.ReadInt32BigEndian(Take(4));
    public uint UInt32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));
    public long Int64() => BinaryPrimitives.ReadInt64BigEndian(Take(8));

    public string? NullableString()
    {
        var n = Int16();
        return n < 0 ? null : Encoding.UTF8.GetString(Take(n));
    }

    public string String() => NullableString() ?? "";

    public byte[]? NullableBytes()
    {
        var n = Int32();
        return n < 0 ? null : Take(n).ToArray();
    }

    public byte[] Bytes() => NullableBytes() ?? [];

    public List<T>? NullableArray<T>(Func<KafkaReader, T> item)
    {
        var n = Int32();
        if (n < 0) return null;
        if (n > Remaining) throw new KafkaException(KafkaError.InvalidRequest, "An array is longer than the request.");
        var list = new List<T>(n);
        for (var i = 0; i < n; i++) list.Add(item(this));
        return list;
    }

    public List<T> Array<T>(Func<KafkaReader, T> item) => NullableArray(item) ?? [];

    public uint UnsignedVarInt()
    {
        uint value = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            var b = Take(1)[0];
            value |= (uint)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return value;
        }

        throw new KafkaException(KafkaError.CorruptMessage, "A varint is too long.");
    }

    public int VarInt()
    {
        var raw = UnsignedVarInt();
        return (int)(raw >> 1) ^ -(int)(raw & 1);
    }

    public long VarLong()
    {
        ulong value = 0;
        for (var shift = 0; shift < 70; shift += 7)
        {
            var b = Take(1)[0];
            value |= (ulong)(b & 0x7f) << shift;
            if ((b & 0x80) == 0) return (long)(value >> 1) ^ -(long)(value & 1);
        }

        throw new KafkaException(KafkaError.CorruptMessage, "A varlong is too long.");
    }

    public byte[]? VarBytes()
    {
        var n = VarInt();
        return n < 0 ? null : Take(n).ToArray();
    }

    public string? CompactString()
    {
        var n = (int)UnsignedVarInt() - 1;
        return n < 0 ? null : Encoding.UTF8.GetString(Take(n));
    }

    /// <summary>Skips a flexible version's tagged fields.</summary>
    public void TaggedFields()
    {
        var count = UnsignedVarInt();
        for (var i = 0; i < count; i++)
        {
            UnsignedVarInt();
            Take((int)UnsignedVarInt());
        }
    }

    public ReadOnlyMemory<byte> Rest() => _data[Position..];
}

/// <summary>Writes Kafka's big-endian encoding into a growing buffer.</summary>
public sealed class KafkaWriter
{
    private readonly ArrayBufferWriter<byte> _buffer = new(256);
    public int Length => _buffer.WrittenCount;
    public ReadOnlySpan<byte> Written => _buffer.WrittenSpan;
    public byte[] ToArray() => _buffer.WrittenSpan.ToArray();

    public KafkaWriter Int8(sbyte v) { _buffer.GetSpan(1)[0] = (byte)v; _buffer.Advance(1); return this; }
    public KafkaWriter Bool(bool v) => Int8(v ? (sbyte)1 : (sbyte)0);
    public KafkaWriter Int16(short v) { BinaryPrimitives.WriteInt16BigEndian(_buffer.GetSpan(2), v); _buffer.Advance(2); return this; }
    public KafkaWriter Int32(int v) { BinaryPrimitives.WriteInt32BigEndian(_buffer.GetSpan(4), v); _buffer.Advance(4); return this; }
    public KafkaWriter UInt32(uint v) { BinaryPrimitives.WriteUInt32BigEndian(_buffer.GetSpan(4), v); _buffer.Advance(4); return this; }
    public KafkaWriter Int64(long v) { BinaryPrimitives.WriteInt64BigEndian(_buffer.GetSpan(8), v); _buffer.Advance(8); return this; }

    public KafkaWriter Raw(ReadOnlySpan<byte> bytes) { _buffer.Write(bytes); return this; }

    public KafkaWriter String(string? v)
    {
        if (v is null) return Int16(-1);
        var bytes = Encoding.UTF8.GetBytes(v);
        return Int16((short)bytes.Length).Raw(bytes);
    }

    public KafkaWriter Bytes(ReadOnlySpan<byte> v) => Int32(v.Length).Raw(v);

    public KafkaWriter NullableBytes(byte[]? v) => v is null ? Int32(-1) : Bytes(v);

    public KafkaWriter Array<T>(IReadOnlyCollection<T>? items, Action<KafkaWriter, T> write)
    {
        if (items is null) return Int32(-1);
        Int32(items.Count);
        foreach (var item in items) write(this, item);
        return this;
    }

    public KafkaWriter UnsignedVarInt(uint v)
    {
        while (v >= 0x80)
        {
            Int8((sbyte)(byte)(v | 0x80));
            v >>= 7;
        }

        return Int8((sbyte)(byte)v);
    }

    public KafkaWriter VarInt(int v) => UnsignedVarInt((uint)((v << 1) ^ (v >> 31)));

    public KafkaWriter VarLong(long v)
    {
        var z = (ulong)((v << 1) ^ (v >> 63));
        while (z >= 0x80)
        {
            Int8((sbyte)(byte)(z | 0x80));
            z >>= 7;
        }

        return Int8((sbyte)(byte)z);
    }

    public KafkaWriter VarBytes(byte[]? v) => v is null ? VarInt(-1) : VarInt(v.Length).Raw(v);

    public KafkaWriter CompactArray<T>(IReadOnlyCollection<T> items, Action<KafkaWriter, T> write)
    {
        UnsignedVarInt((uint)items.Count + 1);
        foreach (var item in items) write(this, item);
        return this;
    }

    public KafkaWriter NoTags() => UnsignedVarInt(0);
}

/// <summary>A record as a Kafka client sent it.</summary>
public sealed record IncomingRecord(byte[]? Key, byte[]? Value, List<KeyValuePair<string, byte[]>> Headers);

/// <summary>A batch as a Kafka client sent it, with the idempotent producer's numbering.</summary>
public sealed record IncomingBatch(long ProducerId, short ProducerEpoch, int BaseSequence, List<IncomingRecord> Records);

/// <summary>A record to send to a Kafka client.</summary>
public sealed record OutgoingRecord(long Offset, DateTime At, byte[]? Key, byte[]? Value, IReadOnlyList<KeyValuePair<string, byte[]>> Headers);

/// <summary>Kafka's record batches (message format v2): what producers send and consumers read.</summary>
public static class RecordBatches
{
    /// <summary>CRC-32C (Castagnoli), which record batches carry.</summary>
    public static uint Crc32C(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        var i = 0;
        for (; i + 8 <= data.Length; i += 8) crc = BitOperations.Crc32C(crc, BinaryPrimitives.ReadUInt64LittleEndian(data[i..]));
        for (; i < data.Length; i++) crc = BitOperations.Crc32C(crc, data[i]);
        return ~crc;
    }

    /// <summary>Reads the batches in a produce request's records. Uncompressed and gzip batches; others are refused.</summary>
    public static List<IncomingBatch> Decode(byte[] data)
    {
        var batches = new List<IncomingBatch>();
        var r = new KafkaReader(data);
        while (r.Remaining > 0)
        {
            if (r.Remaining < 12) throw new KafkaException(KafkaError.CorruptMessage, "A record batch is cut short.");
            r.Int64(); // Base offset: the producer's own, replaced by the log's.
            var length = r.Int32();
            if (length < 49 || length > r.Remaining) throw new KafkaException(KafkaError.CorruptMessage, "A record batch has a bad length.");
            var body = new KafkaReader(data.AsMemory(r.Position, length));
            r.Position += length;
            body.Int32(); // Partition leader epoch.
            var magic = body.Int8();
            if (magic != 2) throw new KafkaException(KafkaError.UnsupportedVersion, "Only record batches of message format 2 (Kafka 0.11 and later) are accepted.");
            var crc = body.UInt32();
            if (Crc32C(body.Rest().Span) != crc) throw new KafkaException(KafkaError.CorruptMessage, "A record batch does not match its checksum.");
            var attributes = body.Int16();
            if ((attributes & 0x30) != 0) throw new KafkaException(KafkaError.InvalidRequest, "Transactional and control batches are not supported.");
            body.Int32(); // Last offset delta.
            body.Int64(); // First timestamp.
            body.Int64(); // Max timestamp.
            var producerId = body.Int64();
            var epoch = body.Int16();
            var baseSequence = body.Int32();
            var count = body.Int32();
            var records = body.Rest().ToArray();
            records = (attributes & 0x07) switch
            {
                0 => records,
                1 => Gunzip(records),
                var c => throw new KafkaException(KafkaError.UnsupportedCompressionType,
                    $"Compression {(c switch { 2 => "snappy", 3 => "lz4", 4 => "zstd", _ => c.ToString() })} is not supported: use none or gzip."),
            };
            var rr = new KafkaReader(records);
            var list = new List<IncomingRecord>(count);
            for (var i = 0; i < count; i++)
            {
                var size = rr.VarInt();
                var end = rr.Position + size;
                rr.Int8(); // Attributes.
                rr.VarLong(); // Timestamp delta: the log keeps its own time.
                rr.VarInt(); // Offset delta.
                var key = rr.VarBytes();
                var value = rr.VarBytes();
                var headerCount = rr.VarInt();
                var headers = new List<KeyValuePair<string, byte[]>>(Math.Max(0, headerCount));
                for (var h = 0; h < headerCount; h++)
                {
                    var name = Encoding.UTF8.GetString(rr.VarBytes() ?? []);
                    headers.Add(new(name, rr.VarBytes() ?? []));
                }

                if (rr.Position != end) throw new KafkaException(KafkaError.CorruptMessage, "A record's length does not match its contents.");
                list.Add(new IncomingRecord(key, value, headers));
            }

            batches.Add(new IncomingBatch(producerId, epoch, baseSequence, list));
        }

        return batches;
    }

    private static byte[] Gunzip(byte[] data)
    {
        using var input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress);
        using var output = new MemoryStream();
        input.CopyTo(output);
        return output.ToArray();
    }

    private static long Ms(DateTime at) => new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Utc)).ToUnixTimeMilliseconds();

    public static long Millis(DateTime at) => Ms(at);

    /// <summary>
    /// One uncompressed batch holding these records, in offset order. Offsets need not run on without gaps (a table's
    /// stream skips entries for other tables): each record carries its distance from the first.
    /// </summary>
    public static byte[] Encode(IReadOnlyList<OutgoingRecord> records)
    {
        var baseOffset = records[0].Offset;
        var firstTs = Ms(records[0].At);
        var maxTs = records.Max(r => Ms(r.At));
        var body = new KafkaWriter();
        foreach (var m in records)
        {
            var rec = new KafkaWriter();
            rec.Int8(0).VarLong(Ms(m.At) - firstTs).VarInt((int)(m.Offset - baseOffset)).VarBytes(m.Key).VarBytes(m.Value).VarInt(m.Headers.Count);
            foreach (var (k, v) in m.Headers) rec.VarBytes(Encoding.UTF8.GetBytes(k)).VarBytes(v);
            body.VarInt(rec.Length).Raw(rec.Written);
        }

        var afterCrc = new KafkaWriter();
        afterCrc.Int16(0) // Attributes: no compression, create time (set by the log when it appended).
            .Int32((int)(records[^1].Offset - baseOffset)).Int64(firstTs).Int64(maxTs)
            .Int64(-1).Int16(-1).Int32(-1) // Producer id, epoch and sequence: not kept.
            .Int32(records.Count).Raw(body.Written);

        var batch = new KafkaWriter();
        batch.Int64(baseOffset).Int32(4 + 1 + 4 + afterCrc.Length).Int32(0).Int8(2).UInt32(Crc32C(afterCrc.Written)).Raw(afterCrc.Written);
        return batch.ToArray();
    }
}
