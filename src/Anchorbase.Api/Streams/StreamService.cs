using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Streams;

public sealed record TopicBody(string? Name, string? Description, int? Partitions, int? RetentionHours, long? RetentionMessages);

public sealed record PartitionDto(int Partition, long Start, long End, long Messages, DateTime? LastAt, string? Head);

public sealed record TopicDto(
    string Name, string Kind, string? Description, int Partitions, int? RetentionHours, long? RetentionMessages, long? Messages,
    DateTime? LastAt, bool CanRead, bool CanPublish, bool NeedsApproval, DateTime? CreatedAt, string? CreatedBy,
    IReadOnlyList<PartitionDto>? PartitionHeads = null);

/// <summary>A message to publish. The value is any JSON (or raw bytes in valueBase64); headers are text.</summary>
public sealed record PublishItem(string? Key, JsonNode? Value, string? ValueBase64, Dictionary<string, string>? Headers, int? Partition);

public sealed record PublishBody(PublishItem[]? Messages, string? Key, JsonNode? Value, string? ValueBase64, Dictionary<string, string>? Headers, int? Partition, string? Reason);

public sealed record PublishedDto(int Partition, long Offset, DateTime At);

/// <summary>published (with where each message landed) or pending_approval (with the proposal a person decides).</summary>
public sealed record PublishResult(string Status, IReadOnlyList<PublishedDto>? Offsets, string? Proposal);

public sealed record ProducerDto(string Id, string Name);

public sealed record MessageDto(
    string Topic, int Partition, long Offset, DateTime At, string? Key, string? KeyBase64, JsonNode? Value, string? ValueBase64, string Format,
    Dictionary<string, string>? Headers, ProducerDto? Producer, string? Hash);

public sealed record ReadResult(
    IReadOnlyList<MessageDto> Messages, IReadOnlyDictionary<int, long> Next, IReadOnlyDictionary<int, long> Start, IReadOnlyDictionary<int, long> End);

public sealed record PartitionCheck(int Partition, bool Valid, long Checked, long Start, long End, long? BrokenAt, string? Problem, string Head);

/// <summary>
/// Streams: topics of messages, Kafka-style. Besides the topics people create, every table is a read-only stream of its
/// changes ("table.orders", taken from the audit log, so a change and its event can never disagree), and the audit log
/// itself is one ("audit"). Agents publish with a grant on "topic:name" and, unless the grant says otherwise, their
/// messages wait for a person's approval like their row changes do.
/// </summary>
public sealed partial class StreamService(AnchorDb db, ProjectWriter writer, StreamAppender appender, StreamSignals signals, Microsoft.Extensions.Options.IOptions<AnchorOptions> options)
{
    public const string TablePrefix = "table.";
    public const string AuditTopic = "audit";
    private StreamOptions Settings => options.Value.Streams;

    /// <summary>How far one read of a table stream looks through the audit log for that table's entries.</summary>
    private const int ScanWindow = 20_000;

    public static string GrantName(string topic) => $"topic:{topic}";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,199}$")]
    private static partial Regex NamePattern();

    private static void RequireOwner(Principal p)
    {
        if (!p.IsOwner) throw new ApiError(403, "forbidden", "Only a project admin manages topics.");
    }

    /// <summary>A topic as it is read: one people created, a table's changes, or the audit log.</summary>
    public sealed record TopicRef(string Name, string Kind, int Partitions, string? Table, StreamTopic? Def);

    public static bool IsVirtual(string name) => name == AuditTopic || name.StartsWith(TablePrefix, StringComparison.Ordinal);

    /// <summary>Finds a topic the caller may read (or, with <paramref name="publish"/>, publish to). 404 when it cannot see it.</summary>
    public async Task<TopicRef> ResolveAsync(Principal p, string projectId, string name, bool publish, CancellationToken ct)
    {
        if (name == AuditTopic)
        {
            if (publish) throw new ApiError(409, "read_only", "The audit log is written by Anchorbase itself.");
            if (!p.CanReadAudit) throw new ApiError(403, "forbidden", "Reading the audit stream needs a project admin, editor or viewer.");
            return new TopicRef(name, "audit", 1, null, null);
        }

        if (name.StartsWith(TablePrefix, StringComparison.Ordinal))
        {
            var table = name[TablePrefix.Length..];
            if (publish) throw new ApiError(409, "read_only", $"'{name}' is the stream of the table's changes: change its rows to add to it.");
            if (!await db.Collections.AsNoTracking().AnyAsync(c => c.ProjectId == projectId && c.Name == table, ct) || !p.CanRead(table))
                throw new ApiError(404, "not_found", $"No table '{table}' you can read.");
            // A key held to some rows or fields of the table would see everything in its change stream: it reads through the API instead.
            if (Security.FieldAccess.Limited(p, table))
                throw new ApiError(403, "forbidden", $"This key may read only some rows or fields of '{table}', so not its whole change stream. Read the rows through the API.");
            return new TopicRef(name, "table", 1, table, null);
        }

        var def = await db.StreamTopics.AsNoTracking().SingleOrDefaultAsync(t => t.ProjectId == projectId && t.Name == name, ct);
        var grant = GrantName(name);
        if (def is null || !(p.CanRead(grant) || p.CanDo(grant, "write"))) throw new ApiError(404, "not_found", $"No topic '{name}'.");
        if (publish ? !p.CanDo(grant, "write") : !p.CanRead(grant))
            throw new ApiError(403, "forbidden", publish ? $"Your key may not publish to '{name}'. It needs a grant on '{grant}' with write." : $"Your key may not read '{name}'. It needs a grant on '{grant}' with read.");
        return new TopicRef(name, "topic", def.Partitions, null, def);
    }

    // ---------------------------------------------------------------- Topics

    public async Task<IReadOnlyList<TopicDto>> ListAsync(Principal p, string projectId, CancellationToken ct)
    {
        var topics = await db.StreamTopics.AsNoTracking().Where(t => t.ProjectId == projectId).OrderBy(t => t.Name).ToListAsync(ct);
        var heads = await db.StreamPartitions.AsNoTracking().Where(x => x.ProjectId == projectId).ToListAsync(ct);
        var list = new List<TopicDto>();
        foreach (var t in topics)
        {
            var grant = GrantName(t.Name);
            var (read, write) = (p.CanRead(grant), p.CanDo(grant, "write"));
            if (!read && !write) continue;
            var mine = heads.Where(h => h.Topic == t.Name).ToList();
            list.Add(new TopicDto(t.Name, "topic", t.Description, t.Partitions, t.RetentionHours, t.RetentionMessages,
                mine.Sum(h => h.NextOffset - h.LogStartOffset), mine.Max(h => h.LastAt), read, write, write && p.NeedsApproval(grant), t.CreatedAt, t.CreatedBy));
        }

        var project = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == projectId, ct);
        var tables = await db.Collections.AsNoTracking().Where(c => c.ProjectId == projectId).Select(c => c.Name).OrderBy(n => n).ToListAsync(ct);
        foreach (var table in tables.Where(p.CanRead))
            list.Add(new TopicDto(TablePrefix + table, "table", $"Every change to the {table} table, from the audit log.", 1, null, null, null, null, true, false, false, null, null));
        if (p.CanReadAudit)
            list.Add(new TopicDto(AuditTopic, "audit", "The project's audit log: every change, by everyone, hash-chained.", 1, null, null, project.LastSeq, null, true, false, false, null, null));
        return list;
    }

    public async Task<TopicDto> GetAsync(Principal p, string projectId, string name, CancellationToken ct)
    {
        TopicRef t;
        try { t = await ResolveAsync(p, projectId, name, publish: false, ct); }
        catch (ApiError e) when (e.Status == 403) { t = await ResolveAsync(p, projectId, name, publish: true, ct); } // A key that may only publish still sees it.
        if (t.Def is null)
        {
            var project = await db.Projects.AsNoTracking().SingleAsync(x => x.Id == projectId, ct);
            return new TopicDto(t.Name, t.Kind, t.Kind == "audit" ? "The project's audit log." : $"Every change to the {t.Table} table.", 1, null, null,
                t.Kind == "audit" ? project.LastSeq : null, null, true, false, false, null, null,
                [new PartitionDto(0, 1, project.LastSeq + 1, project.LastSeq, null, project.LastAuditHash)]);
        }

        var grant = GrantName(t.Name);
        var heads = await db.StreamPartitions.AsNoTracking().Where(x => x.ProjectId == projectId && x.Topic == t.Name).OrderBy(x => x.Partition).ToListAsync(ct);
        return new TopicDto(t.Name, "topic", t.Def.Description, t.Def.Partitions, t.Def.RetentionHours, t.Def.RetentionMessages,
            heads.Sum(h => h.NextOffset - h.LogStartOffset), heads.Max(h => h.LastAt), p.CanRead(grant), p.CanDo(grant, "write"),
            p.CanDo(grant, "write") && p.NeedsApproval(grant), t.Def.CreatedAt, t.Def.CreatedBy,
            heads.Select(h => new PartitionDto(h.Partition, h.LogStartOffset, h.NextOffset, h.NextOffset - h.LogStartOffset, h.LastAt, h.LastHash)).ToList());
    }

    private static JsonObject Summary(StreamTopic t) => new()
    {
        ["partitions"] = t.Partitions, ["retentionHours"] = t.RetentionHours, ["retentionMessages"] = t.RetentionMessages, ["description"] = t.Description,
    };

    private static void Apply(StreamTopic t, TopicBody body)
    {
        if (body.Description is not null) t.Description = body.Description.Trim() is { Length: > 0 } d ? d : null;
        if (body.RetentionHours is { } hours)
        {
            if (hours < 0 || hours > 24 * 365 * 10) throw new ApiError(422, "invalid", "retentionHours is 1 to 87,600, or 0 to keep messages for ever.");
            t.RetentionHours = hours == 0 ? null : hours;
        }

        if (body.RetentionMessages is { } most)
        {
            if (most < 0) throw new ApiError(422, "invalid", "retentionMessages is at least 1, or 0 for no limit.");
            t.RetentionMessages = most == 0 ? null : most;
        }
    }

    public async Task<TopicDto> CreateAsync(Principal p, string projectId, TopicBody body, CancellationToken ct)
    {
        RequireOwner(p);
        var name = body.Name?.Trim() ?? "";
        if (!NamePattern().IsMatch(name))
            throw new ApiError(422, "invalid", "A topic name is letters, digits, '.', '_' and '-', starting with a letter or digit: orders.created.");
        if (IsVirtual(name) || name.StartsWith("__", StringComparison.Ordinal))
            throw new ApiError(422, "invalid", $"'{name}' is reserved: table.* are the tables' own streams, audit is the audit log.");
        var partitions = body.Partitions ?? 1;
        if (partitions < 1 || partitions > Settings.MaxPartitions) throw new ApiError(422, "invalid", $"A topic has 1 to {Settings.MaxPartitions} partitions.");

        await writer.WriteAsync(projectId, async scope =>
        {
            if (await scope.Db.StreamTopics.AnyAsync(t => t.ProjectId == projectId && t.Name == name, ct))
                throw new ApiError(409, "exists", $"A topic named '{name}' exists already.");
            var now = Clock.Now();
            var t = new StreamTopic
            {
                ProjectId = projectId, Name = name, Partitions = partitions, RetentionHours = Settings.DefaultRetentionHours > 0 ? Settings.DefaultRetentionHours : null, CreatedAt = now, UpdatedAt = now, CreatedBy = p.Actor.Name,
            };
            Apply(t, body);
            scope.Db.StreamTopics.Add(t);
            for (var i = 0; i < partitions; i++) scope.Db.StreamPartitions.Add(NewHead(projectId, name, i));
            scope.Audit(p.Actor, "topic.created", detail: name, after: Summary(t).ToJsonString());
            return true;
        }, ct);
        return await GetAsync(p, projectId, name, ct);
    }

    private static StreamPartition NewHead(string projectId, string topic, int partition) => new()
    {
        ProjectId = projectId, Topic = topic, Partition = partition, LastHash = StreamLog.Genesis, StartPrevHash = StreamLog.Genesis,
    };

    /// <summary>Changes a topic. Partitions can be added (as in Kafka), never taken away: keys may then map elsewhere.</summary>
    public async Task<TopicDto> UpdateAsync(Principal p, string projectId, string name, TopicBody body, CancellationToken ct)
    {
        RequireOwner(p);
        await writer.WriteAsync(projectId, async scope =>
        {
            var t = await scope.Db.StreamTopics.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct)
                    ?? throw new ApiError(404, "not_found", $"No topic '{name}'.");
            var before = Summary(t);
            Apply(t, body);
            if (body.Partitions is { } partitions && partitions != t.Partitions)
            {
                if (partitions < t.Partitions) throw new ApiError(422, "invalid", "Partitions can be added, never removed: messages already in them would be lost.");
                if (partitions > Settings.MaxPartitions) throw new ApiError(422, "invalid", $"A topic has at most {Settings.MaxPartitions} partitions.");
                for (var i = t.Partitions; i < partitions; i++) scope.Db.StreamPartitions.Add(NewHead(projectId, name, i));
                t.Partitions = partitions;
            }

            t.UpdatedAt = Clock.Now();
            scope.Audit(p.Actor, "topic.changed", detail: name, before: before.ToJsonString(), after: Summary(t).ToJsonString());
            return true;
        }, ct);
        return await GetAsync(p, projectId, name, ct);
    }

    public async Task DeleteAsync(Principal p, string projectId, string name, CancellationToken ct)
    {
        RequireOwner(p);
        await writer.WriteAsync(projectId, async scope =>
        {
            var t = await scope.Db.StreamTopics.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct)
                    ?? throw new ApiError(404, "not_found", $"No topic '{name}'.");
            var heads = await scope.Db.StreamPartitions.Where(x => x.ProjectId == projectId && x.Topic == name).ToListAsync(ct);
            var after = Summary(t);
            after["messages"] = heads.Sum(h => h.NextOffset - h.LogStartOffset);
            scope.Db.StreamTopics.Remove(t);
            await scope.Db.StreamPartitions.Where(x => x.ProjectId == projectId && x.Topic == name).ExecuteDeleteAsync(ct);
            await scope.Db.StreamMessages.Where(x => x.ProjectId == projectId && x.Topic == name).ExecuteDeleteAsync(ct);
            await scope.Db.StreamCursors.Where(x => x.ProjectId == projectId && x.Topic == name).ExecuteDeleteAsync(ct);
            scope.Audit(p.Actor, "topic.deleted", detail: name, before: after.ToJsonString());
            return true;
        }, ct);
        signals.Notify(projectId, name);
    }

    // ---------------------------------------------------------------- Publishing

    public static IReadOnlyList<PublishItem> Items(PublishBody body) =>
        body.Messages is { Length: > 0 } many ? many
        : body.Value is not null || body.ValueBase64 is not null || body.Key is not null ? [new PublishItem(body.Key, body.Value, body.ValueBase64, body.Headers, body.Partition)]
        : [];

    /// <summary>
    /// Publishes messages. With no partition named, a message's key picks it (the same way Kafka's producer does); a message
    /// with no key goes to the partitions in turn. When the caller's grant needs approval, nothing is published yet: the
    /// messages wait as one proposal, and are appended, in order, when a person approves it.
    /// </summary>
    public async Task<PublishResult> PublishAsync(Principal p, string projectId, string topic, IReadOnlyList<PublishItem> items, string? reason, CancellationToken ct)
    {
        var t = await ResolveAsync(p, projectId, topic, publish: true, ct);
        if (items.Count == 0) throw new ApiError(422, "invalid", "Send a message: {\"key\": \"...\", \"value\": {...}}, or several in \"messages\".");
        if (items.Count > Settings.MaxMessagesPerRequest) throw new ApiError(413, "too_large", $"At most {Settings.MaxMessagesPerRequest} messages a request.");

        var prepared = new List<(int Partition, NewMessage Message)>(items.Count);
        foreach (var item in items) prepared.Add(Prepare(projectId, t, item, Settings.MaxMessageBytes));
        return await PublishPreparedAsync(p, projectId, t, prepared, reason, ct);
    }

    /// <summary>Publishes messages already given a partition (from the HTTP API or a Kafka client): at once, or held for approval.</summary>
    public async Task<PublishResult> PublishPreparedAsync(Principal p, string projectId, TopicRef t, IReadOnlyList<(int Partition, NewMessage Message)> prepared, string? reason, CancellationToken ct)
    {
        var topic = t.Name;
        foreach (var (_, m) in prepared)
            if (m.Value is { } v && v.Length > Settings.MaxMessageBytes) throw new ApiError(413, "too_large", $"A message is at most {Settings.MaxMessageBytes:N0} bytes.");

        if (p.NeedsApproval(GrantName(topic)))
        {
            var held = new JsonArray();
            foreach (var (partition, m) in prepared)
            {
                held.Add(new JsonObject
                {
                    ["partition"] = partition, ["keyBase64"] = m.Key is null ? null : Convert.ToBase64String(m.Key),
                    ["valueBase64"] = m.Value is null ? null : Convert.ToBase64String(m.Value), ["headers"] = m.Headers,
                    ["key"] = StreamLog.Utf8(m.Key), ["value"] = StreamLog.Describe(m.Value).Value?.DeepClone(),
                });
            }

            var proposal = await writer.WriteAsync(projectId, scope =>
            {
                var prop = new Proposal
                {
                    Id = Ids.New("prop"), ProjectId = projectId, Collection = GrantName(topic), RecordId = "", Operation = "publish",
                    DataJson = new JsonObject { ["topic"] = topic, ["messages"] = held }.ToJsonString(), Reason = reason,
                    ProposedBy = p.KeyId, ProposedByName = p.Name, CreatedAt = Clock.Now(),
                };
                scope.Db.Proposals.Add(prop);
                scope.Audit(p.Actor, "proposal.created", GrantName(topic), detail: $"{prop.Id}: publish {held.Count} message{(held.Count == 1 ? "" : "s")} to {topic}" + (reason is null ? "" : $" ({reason})"));
                return Task.FromResult(prop.Id);
            }, ct);
            return new PublishResult("pending_approval", null, proposal);
        }

        var landed = await AppendAsync(projectId, topic, prepared, p.Actor);
        return new PublishResult("published", landed, null);
    }

    /// <summary>Appends prepared messages, each partition's in one go, and says where each landed (in the order given).</summary>
    public async Task<IReadOnlyList<PublishedDto>> AppendAsync(string projectId, string topic, IReadOnlyList<(int Partition, NewMessage Message)> prepared, Actor producer)
    {
        var results = new PublishedDto[prepared.Count];
        var groups = prepared.Select((x, i) => (x.Partition, x.Message, Index: i)).GroupBy(x => x.Partition).ToList();
        await Task.WhenAll(groups.Select(async g =>
        {
            var list = g.ToList();
            var landed = await appender.AppendAsync(projectId, topic, g.Key, list.Select(x => x.Message).ToList(), producer);
            for (var i = 0; i < list.Count; i++) results[list[i].Index] = new PublishedDto(landed[i].Partition, landed[i].Offset, landed[i].At);
        }));
        return results;
    }

    internal static (int, NewMessage) Prepare(string projectId, TopicRef t, PublishItem item, int maxValueBytes)
    {
        byte[]? key = item.Key is null ? null : Encoding.UTF8.GetBytes(item.Key);
        if (key is { Length: > StreamLog.MaxKeyBytes }) throw new ApiError(413, "too_large", $"A key is at most {StreamLog.MaxKeyBytes} bytes.");
        byte[]? value;
        if (item.ValueBase64 is not null)
        {
            try { value = Convert.FromBase64String(item.ValueBase64); }
            catch (FormatException) { throw new ApiError(422, "invalid", "valueBase64 is not base64."); }
        }
        else value = item.Value is null ? null : Encoding.UTF8.GetBytes(item.Value.ToJsonString());

        if (value is not null && value.Length > maxValueBytes) throw new ApiError(413, "too_large", $"A message is at most {maxValueBytes:N0} bytes.");
        if (item.Headers is { Count: > 64 }) throw new ApiError(422, "invalid", "At most 64 headers a message.");
        var headers = StreamLog.HeadersJson(item.Headers?.Select(h => new KeyValuePair<string, byte[]>(h.Key, Encoding.UTF8.GetBytes(h.Value))).ToList());

        int partition;
        if (item.Partition is { } chosen)
        {
            if (chosen < 0 || chosen >= t.Partitions) throw new ApiError(422, "invalid", $"'{t.Name}' has partitions 0 to {t.Partitions - 1}.");
            partition = chosen;
        }
        else partition = key is null ? StreamLog.NextPartition(projectId, t.Name, t.Partitions) : StreamLog.PartitionFor(key, t.Partitions);

        return (partition, new NewMessage(key, value, headers));
    }
    // ---------------------------------------------------------------- Reading

    /// <summary>Where each partition starts (the oldest message kept) and ends (the next offset to be written).</summary>
    public async Task<Dictionary<int, (long Start, long End)>> BoundsAsync(string projectId, TopicRef t, CancellationToken ct)
    {
        if (t.Def is null)
        {
            var last = await db.Projects.AsNoTracking().Where(x => x.Id == projectId).Select(x => x.LastSeq).SingleAsync(ct);
            return new() { [0] = (1, last + 1) };
        }

        return await db.StreamPartitions.AsNoTracking().Where(x => x.ProjectId == projectId && x.Topic == t.Name)
            .ToDictionaryAsync(x => x.Partition, x => (x.LogStartOffset, x.NextOffset), ct);
    }

    /// <summary>
    /// Reads messages from one partition (or all), starting at an offset, at the start ("earliest", the default), at the
    /// end ("latest": only what comes next), at the last few ("tail"), or at a time. With a wait, a read that finds nothing
    /// waits up to that long for the next message (long polling).
    /// </summary>
    public async Task<ReadResult> ReadAsync(
        Principal p, string projectId, string topic, int? partition, long? offset, string? from, DateTime? since, int limit, int waitMs, CancellationToken ct,
        IReadOnlyDictionary<int, long>? offsets = null)
    {
        var t = await ResolveAsync(p, projectId, topic, publish: false, ct);
        limit = Math.Clamp(limit, 1, 1000);
        if (t.Def is null && string.Equals(from, "tail", StringComparison.OrdinalIgnoreCase) && offset is null && offsets is null && since is null)
            return await TailAuditAsync(projectId, t, limit, ct);
        if (partition is { } one && (one < 0 || one >= t.Partitions)) throw new ApiError(422, "invalid", $"'{t.Name}' has partitions 0 to {t.Partitions - 1}.");
        var bounds = await BoundsAsync(projectId, t, ct);
        var starts = new Dictionary<int, long>();
        foreach (var part in partition is { } only ? [only] : Enumerable.Range(0, t.Partitions))
        {
            if (!bounds.TryGetValue(part, out var b)) continue;
            starts[part] = offsets is not null && offsets.TryGetValue(part, out var resume) ? Math.Clamp(resume, b.Start, b.End)
                : offset is { } at ? Math.Clamp(at, b.Start, b.End)
                : since is { } time ? await OffsetForTimeAsync(projectId, t, part, b, time, ct)
                : (from ?? "earliest").ToLowerInvariant() switch
                {
                    "earliest" or "start" => b.Start,
                    "latest" or "end" => b.End,
                    "tail" => Math.Max(b.Start, b.End - limit),
                    var other => throw new ApiError(422, "invalid", $"from is earliest, latest or tail, not '{other}'."),
                };
        }

        var signal = signals.Signal(projectId, t.Name); // Taken before reading, so a message landing meanwhile is not missed.
        var (messages, next) = await FetchManyAsync(projectId, t, starts, limit, ct);
        if (messages.Count == 0 && waitMs > 0)
        {
            await StreamSignals.WaitAsync([signal], TimeSpan.FromMilliseconds(Math.Min(waitMs, 30_000)), ct);
            (messages, next) = await FetchManyAsync(projectId, t, next, limit, ct);
            bounds = await BoundsAsync(projectId, t, ct);
        }

        return new ReadResult(messages, next, bounds.ToDictionary(x => x.Key, x => x.Value.Start), bounds.ToDictionary(x => x.Key, x => x.Value.End));
    }

    /// <summary>
    /// The latest changes of a table (or the audit log), looking back through at most 200,000 entries of the log: a
    /// table's stream has gaps where other tables changed, so "the last few" cannot be counted back by offset.
    /// </summary>
    private async Task<ReadResult> TailAuditAsync(string projectId, TopicRef t, int limit, CancellationToken ct)
    {
        var head = await db.Projects.AsNoTracking().Where(x => x.Id == projectId).Select(x => x.LastSeq).SingleAsync(ct);
        var floor = head - 200_000;
        var q = db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.Seq > floor);
        if (t.Table is { } table) q = q.Where(e => e.Collection == table && e.Action.StartsWith("record."));
        var entries = (await q.OrderByDescending(e => e.Seq).Take(limit).ToListAsync(ct)).OrderBy(e => e.Seq).ToList();
        return new ReadResult(entries.Select(e => FromAudit(t, e)).ToList(), new Dictionary<int, long> { [0] = head + 1 },
            new Dictionary<int, long> { [0] = 1 }, new Dictionary<int, long> { [0] = head + 1 });
    }

    /// <summary>The largest response a read builds, in message bytes: past it, the rest waits for the next read.</summary>
    private const int MaxReadBytes = 8 * 1024 * 1024;

    /// <summary>Reads several partitions from their offsets; the messages come in time order, with where each partition got to.</summary>
    public async Task<(List<MessageDto> Messages, Dictionary<int, long> Next)> FetchManyAsync(
        string projectId, TopicRef t, IReadOnlyDictionary<int, long> starts, int limit, CancellationToken ct)
    {
        var fetched = new List<(int Partition, List<MessageDto> Messages, long Next)>();
        foreach (var (part, start) in starts)
        {
            var (messages, next) = await FetchAsync(projectId, t, part, start, limit, ct);
            fetched.Add((part, messages, next));
        }

        // The oldest first across partitions, up to the limit and the size budget.
        var kept = new List<MessageDto>();
        var bytes = 0L;
        foreach (var m in fetched.SelectMany(f => f.Messages).OrderBy(m => m.At).ThenBy(m => m.Partition).ThenBy(m => m.Offset))
        {
            var size = (m.Value?.ToJsonString().Length ?? 0) + (m.ValueBase64?.Length ?? 0);
            if (kept.Count >= limit || (kept.Count > 0 && bytes + size > MaxReadBytes)) break;
            kept.Add(m);
            bytes += size;
        }

        var nextOffsets = new Dictionary<int, long>();
        foreach (var (part, messages, next) in fetched)
        {
            var mine = kept.Where(m => m.Partition == part).ToList();
            nextOffsets[part] = mine.Count > 0 ? mine[^1].Offset + 1 : messages.Count > 0 ? messages[0].Offset : next;
        }

        return (kept, nextOffsets);
    }

    /// <summary>
    /// Up to <paramref name="limit"/> messages of one partition from an offset, and the offset to read from next. A table's
    /// stream reads that table's entries from the audit log, a window at a time: the next offset may move past entries
    /// for other tables even when it returns nothing.
    /// </summary>
    public async Task<(List<MessageDto> Messages, long Next)> FetchAsync(string projectId, TopicRef t, int partition, long from, int limit, CancellationToken ct)
    {
        if (t.Def is not null)
        {
            var rows = await db.StreamMessages.AsNoTracking()
                .Where(m => m.ProjectId == projectId && m.Topic == t.Name && m.Partition == partition && m.Offset >= from)
                .OrderBy(m => m.Offset).Take(limit).ToListAsync(ct);
            return (rows.Select(ToDto).ToList(), rows.Count > 0 ? rows[^1].Offset + 1 : from);
        }

        var (found, next) = await ScanAuditAsync(projectId, t, from, limit, 5, ct);
        return (found.Select(e => FromAudit(t, e)).ToList(), next);
    }

    /// <summary>A table's (or the audit log's) entries from a sequence number, looking through at most so many windows of the log.</summary>
    private async Task<(List<AuditEntry> Entries, long Next)> ScanAuditAsync(string projectId, TopicRef t, long from, int limit, int windows, CancellationToken ct)
    {
        var head = await db.Projects.AsNoTracking().Where(x => x.Id == projectId).Select(x => x.LastSeq).SingleAsync(ct);
        var found = new List<AuditEntry>();
        var scanned = Math.Max(1, from);
        for (var window = 0; window < windows && found.Count < limit && scanned <= head; window++)
        {
            var to = scanned + ScanWindow;
            var q = db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.Seq >= scanned && e.Seq < to);
            if (t.Table is { } table) q = q.Where(e => e.Collection == table && e.Action.StartsWith("record."));
            var want = limit - found.Count;
            var got = await q.OrderBy(e => e.Seq).Take(want).ToListAsync(ct);
            found.AddRange(got);
            scanned = got.Count == want ? got[^1].Seq + 1 : Math.Min(to, head + 1);
        }

        return (found, Math.Max(from, scanned));
    }

    /// <summary>
    /// Messages as bytes for a Kafka client: from an offset, up to about <paramref name="maxBytes"/> (always at least one
    /// message, however large, so a consumer is never stuck). A table's stream looks further through the audit log than
    /// a read over HTTP does, because a Kafka client can only move on by receiving a record.
    /// </summary>
    public async Task<List<Kafka.OutgoingRecord>> FetchRawAsync(string projectId, TopicRef t, int partition, long from, int maxBytes, CancellationToken ct)
    {
        var result = new List<Kafka.OutgoingRecord>();
        long bytes = 0;
        if (t.Def is null)
        {
            var (entries, _) = await ScanAuditAsync(projectId, t, from, 500, 50, ct);
            foreach (var e in entries)
            {
                var value = AuditBytes(t, e);
                if (result.Count > 0 && bytes + value.Length > maxBytes) break;
                result.Add(new Kafka.OutgoingRecord(e.Seq, e.At, e.RecordId is null ? null : Encoding.UTF8.GetBytes(e.RecordId), value, []));
                bytes += value.Length;
            }

            return result;
        }

        var next = from;
        while (true)
        {
            var rows = await db.StreamMessages.AsNoTracking()
                .Where(m => m.ProjectId == projectId && m.Topic == t.Name && m.Partition == partition && m.Offset >= next)
                .OrderBy(m => m.Offset).Take(500).ToListAsync(ct);
            foreach (var m in rows)
            {
                var size = (m.Key?.Length ?? 0) + (m.Value?.Length ?? 0) + (m.Headers?.Length ?? 0) + 32;
                if (result.Count > 0 && bytes + size > maxBytes) return result;
                result.Add(new Kafka.OutgoingRecord(m.Offset, m.At, m.Key, m.Value, StreamLog.ReadHeaders(m.Headers)));
                bytes += size;
            }

            if (rows.Count < 500) return result;
            next = rows[^1].Offset + 1;
        }
    }

    /// <summary>The first offset at or after a time (the end, when every message is older).</summary>
    public async Task<long> OffsetForTimeAsync(string projectId, TopicRef t, int partition, (long Start, long End) b, DateTime since, CancellationToken ct)
    {
        since = DateTime.SpecifyKind(since.ToUniversalTime(), DateTimeKind.Utc);
        long lo = b.Start, hi = b.End; // Times only go forward within a partition: search by offset.
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            DateTime? at = t.Def is not null
                ? await db.StreamMessages.AsNoTracking().Where(m => m.ProjectId == projectId && m.Topic == t.Name && m.Partition == partition && m.Offset >= mid)
                    .OrderBy(m => m.Offset).Select(m => (DateTime?)m.At).FirstOrDefaultAsync(ct)
                : await db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.Seq >= mid).OrderBy(e => e.Seq).Select(e => (DateTime?)e.At).FirstOrDefaultAsync(ct);
            if (at is null || at.Value >= since) hi = mid;
            else lo = mid + 1;
        }

        return lo;
    }

    public static MessageDto ToDto(StreamMessage m)
    {
        var (value, base64, format) = StreamLog.Describe(m.Value);
        var key = StreamLog.Utf8(m.Key);
        Dictionary<string, string>? headers = null;
        if (m.Headers is not null)
        {
            headers = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (k, v) in StreamLog.ReadHeaders(m.Headers)) headers[k] = StreamLog.Utf8(v) ?? Convert.ToBase64String(v);
        }

        return new MessageDto(m.Topic, m.Partition, m.Offset, m.At, key, key is null && m.Key is not null ? Convert.ToBase64String(m.Key) : null,
            value, base64, format, headers, new ProducerDto(m.ProducerId, m.ProducerName), m.Hash);
    }

    /// <summary>An audit entry as a message: for a table's stream, the change (op, id, before, after, who); for the audit stream, the whole entry.</summary>
    public static MessageDto FromAudit(TopicRef t, AuditEntry e)
    {
        var actor = new JsonObject { ["id"] = e.ActorId, ["name"] = e.ActorName, ["kind"] = e.ActorKind };
        JsonObject value;
        if (t.Table is not null)
        {
            value = new JsonObject
            {
                ["op"] = e.Action switch { "record.created" => "create", "record.updated" => "update", _ => "delete" },
                ["table"] = e.Collection, ["id"] = e.RecordId, ["before"] = Json.Parse(e.BeforeJson), ["after"] = Json.Parse(e.AfterJson),
                ["actor"] = actor, ["via"] = e.Detail, ["seq"] = e.Seq, ["hash"] = e.Hash,
            };
        }
        else
        {
            value = new JsonObject
            {
                ["seq"] = e.Seq, ["action"] = e.Action, ["table"] = e.Collection, ["id"] = e.RecordId, ["before"] = Json.Parse(e.BeforeJson),
                ["after"] = Json.Parse(e.AfterJson), ["detail"] = e.Detail, ["actor"] = actor, ["prevHash"] = e.PrevHash, ["hash"] = e.Hash,
            };
        }

        return new MessageDto(t.Name, 0, e.Seq, e.At, e.RecordId, null, value, null, "json", null, new ProducerDto(e.ActorId, e.ActorName), e.Hash);
    }

    /// <summary>The bytes of an audit entry as a message, for Kafka clients.</summary>
    public static byte[] AuditBytes(TopicRef t, AuditEntry e) => Encoding.UTF8.GetBytes(FromAudit(t, e).Value!.ToJsonString());

    // ---------------------------------------------------------------- Checking

    /// <summary>
    /// Walks each partition from its oldest message to its head, checking offsets run on without gaps, each message's hash
    /// matches its contents and links to the one before, and the last one is the head's.
    /// </summary>
    public async Task<IReadOnlyList<PartitionCheck>> VerifyAsync(Principal p, string projectId, string topic, CancellationToken ct)
    {
        var t = await ResolveAsync(p, projectId, topic, publish: false, ct);
        if (t.Def is null)
            throw new ApiError(409, "audit_stream", $"'{topic}' is read from the audit log: check that with GET /v1/projects/{projectId}/audit/verify.");

        var heads = await db.StreamPartitions.AsNoTracking().Where(x => x.ProjectId == projectId && x.Topic == t.Name).OrderBy(x => x.Partition).ToListAsync(ct);
        var checks = new List<PartitionCheck>();
        foreach (var head in heads)
        {
            var prev = head.StartPrevHash;
            var expected = head.LogStartOffset;
            string? problem = null;
            long? brokenAt = null;
            long count = 0;
            while (problem is null && expected < head.NextOffset)
            {
                var page = await db.StreamMessages.AsNoTracking()
                    .Where(m => m.ProjectId == projectId && m.Topic == t.Name && m.Partition == head.Partition && m.Offset >= expected && m.Offset < head.NextOffset)
                    .OrderBy(m => m.Offset).Take(2000).ToListAsync(ct);
                if (page.Count == 0)
                {
                    (problem, brokenAt) = ($"Messages from offset {expected} are missing.", expected);
                    break;
                }

                foreach (var m in page)
                {
                    problem = m.Offset != expected ? $"Offset gap: expected {expected}, found {m.Offset}."
                        : StreamLog.Hash(prev, m) != m.Hash ? "The message does not match its hash, or does not link to the message before."
                        : null;
                    if (problem is not null)
                    {
                        brokenAt = m.Offset;
                        break;
                    }

                    prev = m.Hash;
                    expected++;
                    count++;
                }
            }

            if (problem is null && prev != head.LastHash) problem = "The last message is not the partition's recorded head.";
            checks.Add(new PartitionCheck(head.Partition, problem is null, count, head.LogStartOffset, head.NextOffset, brokenAt, problem, head.LastHash));
        }

        return checks;
    }
}
