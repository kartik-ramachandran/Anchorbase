using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Streams;

public sealed record PollBody(string[]? Topics, string? Member, string? Name, int? Max, int? WaitMs, string? From, string? Commit, int? SessionSeconds);

public sealed record AssignmentDto(string Topic, int Partition, long Committed, long Position, long End);

public sealed record PollResult(string Member, IReadOnlyList<AssignmentDto> Assignment, IReadOnlyList<MessageDto> Messages, long Lag);

public sealed record CommitOffset(string Topic, int Partition, long Offset, string? Metadata);

public sealed record CommitBody(string? Member, CommitOffset[]? Offsets);

public sealed record LeaveBody(string? Member, string? Commit);

public sealed record ResetBody(string? Topic, int? Partition, string? To, long? Offset, DateTime? At, bool? Force);

public sealed record GroupMemberDto(string Id, string? Name, IReadOnlyList<string> Topics, DateTime JoinedAt, DateTime LastSeen, bool Alive);

public sealed record GroupCursorDto(string Topic, int Partition, long Committed, DateTime? CommittedAt, long End, long Lag, string? Owner, DateTime? LeaseUntil);

public sealed record GroupDto(
    string Name, string Kind, string Owner, DateTime CreatedAt, int Members, long Lag, IReadOnlyList<string> Topics,
    IReadOnlyList<GroupMemberDto>? MemberList = null, IReadOnlyList<GroupCursorDto>? Cursors = null);

/// <summary>
/// Consumer groups. Consumers poll with a member id; the group's partitions are shared out among the members alive at
/// the time (each polls within its session), each partition held by one member under a lease. A member that stops is
/// noticed when its lease runs out, and its partitions go to the others, who carry on from the last committed offset:
/// messages it had not committed are delivered again (at least once), never skipped. Everything is kept in the database,
/// so members on different servers make up one group.
/// </summary>
public sealed partial class ConsumerGroups(AnchorDb db, StreamService streams, StreamSignals signals, Microsoft.Extensions.Options.IOptions<AnchorOptions> options)
{
    /// <summary>A function triggered by a topic reads it as the group "function.&lt;name&gt;".</summary>
    public const string FunctionPrefix = "function.";

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]{0,199}$")]
    private static partial Regex GroupPattern();

    internal async Task<StreamGroup> EnsureAsync(Principal p, string projectId, string name, string kind, CancellationToken ct)
    {
        if (!GroupPattern().IsMatch(name)) throw new ApiError(422, "invalid", "A group name is letters, digits, '.', ':', '_' and '-': billing-workers.");
        if (name.StartsWith(FunctionPrefix, StringComparison.Ordinal) && p.KeyId != "function:" + name[FunctionPrefix.Length..] && kind != "admin")
            throw new ApiError(403, "forbidden", $"Groups named {FunctionPrefix}* belong to the functions of that name.");
        var g = await db.StreamGroups.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct);
        if (g is null)
        {
            db.StreamGroups.Add(new StreamGroup { ProjectId = projectId, Name = name, OwnerKeyId = p.KeyId, OwnerName = p.Name, Kind = kind, CreatedAt = Clock.Now() });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { } // Created by another member at the same moment.
            db.ChangeTracker.Clear();
            g = await db.StreamGroups.AsNoTracking().SingleAsync(x => x.ProjectId == projectId && x.Name == name, ct);
        }

        if (g.OwnerKeyId != p.KeyId && !p.IsOwner)
            throw new ApiError(403, "forbidden", $"The group '{name}' belongs to {g.OwnerName}. Use a group name of your own.");
        if ((g.Kind == "kafka") != (kind == "kafka") && kind != "admin")
            throw new ApiError(409, "other_protocol", g.Kind == "kafka"
                ? $"'{name}' is a Kafka clients' group: its members are coordinated over the Kafka protocol. Use another group name here."
                : $"'{name}' is read through Anchorbase's own API. Use another group name for Kafka clients.");
        return g;
    }

    private async Task<StreamGroup> FindAsync(Principal p, string projectId, string name, CancellationToken ct)
    {
        var g = await db.StreamGroups.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Name == name, ct);
        if (g is null || (g.OwnerKeyId != p.KeyId && !p.IsOwner)) throw new ApiError(404, "not_found", $"No group '{name}'.");
        return g;
    }

    /// <summary>Joins (or stays in) a group, takes the partitions that are this member's now, and gives it the next messages.</summary>
    public async Task<PollResult> PollAsync(Principal p, string projectId, string group, PollBody body, CancellationToken ct, string kind = "http")
    {
        var topics = (body.Topics ?? []).Select(t => t?.Trim() ?? "").Where(t => t.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
        if (topics.Length is 0 or > 50) throw new ApiError(422, "invalid", "Name the topics to read: \"topics\": [\"orders\"].");
        var refs = new List<StreamService.TopicRef>();
        foreach (var topic in topics) refs.Add(await streams.ResolveAsync(p, projectId, topic, publish: false, ct));
        await EnsureAsync(p, projectId, group, kind, ct);

        var max = Math.Clamp(body.Max ?? 100, 1, 1000);
        var wait = Math.Clamp(body.WaitMs ?? 0, 0, 20_000);
        var session = Math.Max(Math.Clamp(body.SessionSeconds ?? options.Value.Streams.SessionSeconds, 6, 300), wait / 1000 * 2 + 5);
        var member = string.IsNullOrWhiteSpace(body.Member) ? Ids.New("mem") : body.Member.Trim();
        if (member.Length > 200) throw new ApiError(422, "invalid", "A member id is at most 200 characters.");
        var autoCommit = (body.Commit ?? "auto").ToLowerInvariant() switch
        {
            "auto" => true,
            "manual" => false,
            var other => throw new ApiError(422, "invalid", $"commit is auto or manual, not '{other}'."),
        };
        var from = (body.From ?? "earliest").ToLowerInvariant();
        if (from is not ("earliest" or "latest")) throw new ApiError(422, "invalid", "from is earliest or latest: where a group starts in a partition it has never read.");

        await JoinAsync(projectId, group, member, body.Name, topics, session, ct);
        var owned = await RebalanceAsync(projectId, group, member, refs, session, autoCommit, from, ct);
        var waits = topics.Select(t => signals.Signal(projectId, t)).ToList(); // Before reading: nothing landing meanwhile is missed.
        var messages = await DeliverAsync(projectId, group, member, refs, owned, max, ct);
        if (messages.Count == 0 && wait > 0)
        {
            await StreamSignals.WaitAsync(waits, TimeSpan.FromMilliseconds(wait), ct);
            owned = await RebalanceAsync(projectId, group, member, refs, session, autoCommit: false, from, ct);
            messages = await DeliverAsync(projectId, group, member, refs, owned, max, ct);
        }

        var assignment = await AssignmentAsync(projectId, group, member, refs, ct);
        return new PollResult(member, assignment, messages, assignment.Sum(a => Math.Max(0, a.End - a.Committed)));
    }

    private async Task JoinAsync(string projectId, string group, string member, string? name, string[] topics, int session, CancellationToken ct)
    {
        var now = Clock.Now();
        var topicsJson = System.Text.Json.JsonSerializer.Serialize(topics);
        var updated = await db.StreamMembers.Where(x => x.ProjectId == projectId && x.Group == group && x.MemberId == member)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.LastSeen, now).SetProperty(x => x.TopicsJson, topicsJson).SetProperty(x => x.SessionSeconds, session), ct);
        if (updated == 0)
        {
            db.StreamMembers.Add(new StreamMember
            {
                ProjectId = projectId, Group = group, MemberId = member, ClientName = name?.Trim() is { Length: > 0 } n ? n[..Math.Min(n.Length, 100)] : null,
                TopicsJson = topicsJson, SessionSeconds = session, JoinedAt = now, LastSeen = now,
            });
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException) { } // The same member, joining twice at once.
            db.ChangeTracker.Clear();
        }

        // Members gone for an hour are forgotten.
        var gone = now.AddHours(-1);
        await db.StreamMembers.Where(x => x.ProjectId == projectId && x.Group == group && x.LastSeen < gone).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Which partitions are this member's: each topic's partitions dealt in turn to the members reading it, in member id
    /// order (starting at a place that depends on the topic, so single-partition topics do not all go to one member).
    /// Every member works this out the same way, so they agree without talking to each other.
    /// </summary>
    private static HashSet<(string Topic, int Partition)> Desired(IReadOnlyList<StreamMember> live, string member, IEnumerable<StreamService.TopicRef> refs)
    {
        var mine = new HashSet<(string, int)>();
        foreach (var t in refs)
        {
            var readers = live.Where(m => System.Text.Json.JsonSerializer.Deserialize<string[]>(m.TopicsJson)?.Contains(t.Name) == true)
                .Select(m => m.MemberId).OrderBy(id => id, StringComparer.Ordinal).ToList();
            var index = readers.IndexOf(member);
            if (index < 0) continue;
            var shift = (int)((uint)StreamLog.Murmur2(System.Text.Encoding.UTF8.GetBytes(t.Name)) % (uint)readers.Count);
            for (var part = 0; part < t.Partitions; part++)
                if ((part + shift) % readers.Count == index) mine.Add((t.Name, part));
        }

        return mine;
    }

    private async Task<List<StreamCursor>> RebalanceAsync(
        string projectId, string group, string member, IReadOnlyList<StreamService.TopicRef> refs, int session, bool autoCommit, string from, CancellationToken ct)
    {
        var now = Clock.Now();
        var members = await db.StreamMembers.AsNoTracking().Where(x => x.ProjectId == projectId && x.Group == group).ToListAsync(ct);
        var live = members.Where(m => m.LastSeen.AddSeconds(m.SessionSeconds) >= now).ToList();
        var desired = Desired(live, member, refs);

        IQueryable<StreamCursor> Mine() => db.StreamCursors.Where(c => c.ProjectId == projectId && c.Group == group && c.Owner == member);

        // What was delivered before this poll is done: it is committed (unless the consumer commits itself).
        if (autoCommit)
        {
            await Mine().Where(c => c.Position > c.Committed)
                .ExecuteUpdateAsync(u => u.SetProperty(c => c.Committed, c => c.Position).SetProperty(c => c.CommittedAt, now), ct);
        }

        // Partitions that are no longer this member's are let go, for their new owner to take.
        var held = await Mine().AsNoTracking().ToListAsync(ct);
        foreach (var c in held.Where(c => !desired.Contains((c.Topic, c.Partition))))
        {
            await Mine().Where(x => x.Topic == c.Topic && x.Partition == c.Partition)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Owner, (string?)null).SetProperty(x => x.LeaseUntil, (DateTime?)null).SetProperty(x => x.Position, x => x.Committed), ct);
        }

        var names = refs.Select(r => r.Name).ToList();
        var cursors = await db.StreamCursors.AsNoTracking().Where(c => c.ProjectId == projectId && c.Group == group && names.Contains(c.Topic)).ToListAsync(ct);
        var until = now.AddSeconds(session);
        var bounds = new Dictionary<string, Dictionary<int, (long Start, long End)>>(StringComparer.Ordinal);
        foreach (var (topic, part) in desired)
        {
            var c = cursors.FirstOrDefault(x => x.Topic == topic && x.Partition == part);
            if (c is null)
            {
                if (!bounds.TryGetValue(topic, out var b)) bounds[topic] = b = await streams.BoundsAsync(projectId, refs.First(r => r.Name == topic), ct);
                var start = from == "latest" ? b[part].End : b[part].Start;
                db.StreamCursors.Add(new StreamCursor
                {
                    ProjectId = projectId, Group = group, Topic = topic, Partition = part, Committed = start, Position = start, Owner = member, LeaseUntil = until,
                });
                try { await db.SaveChangesAsync(ct); }
                catch (DbUpdateException) { } // Another member made it first; this one tries again on its next poll.
                db.ChangeTracker.Clear();
            }
            else if (c.Owner == member)
            {
                await db.StreamCursors.Where(x => x.ProjectId == projectId && x.Group == group && x.Topic == topic && x.Partition == part && x.Owner == member)
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.LeaseUntil, until), ct);
            }
            else
            {
                // Free, or its holder stopped polling: take it, from the last committed offset.
                await db.StreamCursors.Where(x => x.ProjectId == projectId && x.Group == group && x.Topic == topic && x.Partition == part
                                                  && (x.Owner == null || x.LeaseUntil < now))
                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.Owner, member).SetProperty(x => x.LeaseUntil, until).SetProperty(x => x.Position, x => x.Committed), ct);
            }
        }

        return await Mine().AsNoTracking().Where(c => names.Contains(c.Topic)).OrderBy(c => c.Topic).ThenBy(c => c.Partition).ToListAsync(ct);
    }

    private async Task<List<MessageDto>> DeliverAsync(
        string projectId, string group, string member, IReadOnlyList<StreamService.TopicRef> refs, List<StreamCursor> owned, int max, CancellationToken ct)
    {
        var result = new List<MessageDto>();
        if (owned.Count == 0) return result;
        var share = Math.Max(10, max / owned.Count);
        foreach (var c in owned)
        {
            var left = max - result.Count;
            if (left <= 0) break;
            var t = refs.First(r => r.Name == c.Topic);
            var (messages, next) = await streams.FetchAsync(projectId, t, c.Partition, c.Position, Math.Min(share, left), ct);
            if (next == c.Position) continue;
            // Only if it still holds the partition, and nothing else moved it meanwhile.
            var moved = await db.StreamCursors.Where(x => x.ProjectId == projectId && x.Group == group && x.Topic == c.Topic && x.Partition == c.Partition
                                                          && x.Owner == member && x.Position == c.Position)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.Position, next), ct);
            if (moved == 1) result.AddRange(messages);
        }

        return result;
    }

    private async Task<List<AssignmentDto>> AssignmentAsync(string projectId, string group, string member, IReadOnlyList<StreamService.TopicRef> refs, CancellationToken ct)
    {
        var owned = await db.StreamCursors.AsNoTracking().Where(c => c.ProjectId == projectId && c.Group == group && c.Owner == member)
            .OrderBy(c => c.Topic).ThenBy(c => c.Partition).ToListAsync(ct);
        var list = new List<AssignmentDto>();
        foreach (var byTopic in owned.GroupBy(c => c.Topic))
        {
            var t = refs.FirstOrDefault(r => r.Name == byTopic.Key);
            if (t is null) continue;
            var b = await streams.BoundsAsync(projectId, t, ct);
            list.AddRange(byTopic.Select(c => new AssignmentDto(c.Topic, c.Partition, c.Committed, c.Position, b.TryGetValue(c.Partition, out var x) ? x.End : c.Position)));
        }

        return list;
    }

    /// <summary>
    /// Records how far the group has got. With a member, only in partitions that member holds (if a partition has moved
    /// to another member, its commit is refused rather than undoing the new owner's work); without one, only in partitions
    /// no live member holds.
    /// </summary>
    public async Task<IReadOnlyList<GroupCursorDto>> CommitAsync(Principal p, string projectId, string group, CommitBody body, CancellationToken ct)
    {
        await EnsureAsync(p, projectId, group, "http", ct);
        if (body.Offsets is not { Length: > 0 }) throw new ApiError(422, "invalid", "Send offsets: [{\"topic\": \"orders\", \"partition\": 0, \"offset\": 42}].");
        var now = Clock.Now();
        foreach (var o in body.Offsets)
        {
            var t = await streams.ResolveAsync(p, projectId, o.Topic, publish: false, ct);
            if (o.Partition < 0 || o.Partition >= t.Partitions) throw new ApiError(422, "invalid", $"'{t.Name}' has partitions 0 to {t.Partitions - 1}.");
            if (o.Offset < 0) throw new ApiError(422, "invalid", "An offset is 0 or more: the next one to read.");
            var row = db.StreamCursors.Where(x => x.ProjectId == projectId && x.Group == group && x.Topic == t.Name && x.Partition == o.Partition);
            int n;
            if (!string.IsNullOrWhiteSpace(body.Member))
            {
                n = await row.Where(x => x.Owner == body.Member).ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Committed, o.Offset).SetProperty(x => x.CommittedAt, now).SetProperty(x => x.Metadata, o.Metadata)
                    .SetProperty(x => x.Position, x => x.Position > o.Offset ? x.Position : o.Offset), ct);
                if (n == 0) throw new ApiError(409, "rebalanced", $"Partition {o.Partition} of '{t.Name}' is no longer this member's: another member has it now.");
            }
            else
            {
                n = await row.Where(x => x.Owner == null || x.LeaseUntil < now).ExecuteUpdateAsync(u => u
                    .SetProperty(x => x.Committed, o.Offset).SetProperty(x => x.CommittedAt, now).SetProperty(x => x.Metadata, o.Metadata)
                    .SetProperty(x => x.Position, o.Offset).SetProperty(x => x.Owner, (string?)null), ct);
                if (n == 0 && await row.AnyAsync(ct))
                    throw new ApiError(409, "in_use", $"A member of '{group}' holds partition {o.Partition} of '{t.Name}': commit as that member.");
                if (n == 0)
                {
                    db.StreamCursors.Add(new StreamCursor
                    {
                        ProjectId = projectId, Group = group, Topic = t.Name, Partition = o.Partition, Committed = o.Offset, Position = o.Offset, CommittedAt = now, Metadata = o.Metadata,
                    });
                    await db.SaveChangesAsync(ct);
                    db.ChangeTracker.Clear();
                }
            }
        }

        return (await GetAsync(p, projectId, group, ct)).Cursors ?? [];
    }

    /// <summary>For a function reading a topic: what it was given is done.</summary>
    public Task CommitDeliveredAsync(string projectId, string group, string member, CancellationToken ct)
    {
        var now = Clock.Now();
        return db.StreamCursors.Where(c => c.ProjectId == projectId && c.Group == group && c.Owner == member && c.Position > c.Committed)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.Committed, c => c.Position).SetProperty(c => c.CommittedAt, now), ct);
    }

    /// <summary>For a function that failed: what it was given is delivered again.</summary>
    public Task RewindAsync(string projectId, string group, string member, CancellationToken ct) =>
        db.StreamCursors.Where(c => c.ProjectId == projectId && c.Group == group && c.Owner == member)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.Position, c => c.Committed), ct);

    /// <summary>A member leaving: its partitions go to the others at once rather than when its lease runs out.</summary>
    public async Task LeaveAsync(Principal p, string projectId, string group, LeaveBody body, CancellationToken ct)
    {
        await FindAsync(p, projectId, group, ct);
        var member = body.Member?.Trim() ?? throw new ApiError(422, "invalid", "Name the member that is leaving.");
        if (!string.Equals(body.Commit, "manual", StringComparison.OrdinalIgnoreCase)) await CommitDeliveredAsync(projectId, group, member, ct);
        await db.StreamCursors.Where(c => c.ProjectId == projectId && c.Group == group && c.Owner == member)
            .ExecuteUpdateAsync(u => u.SetProperty(c => c.Owner, (string?)null).SetProperty(c => c.LeaseUntil, (DateTime?)null).SetProperty(c => c.Position, c => c.Committed), ct);
        await db.StreamMembers.Where(m => m.ProjectId == projectId && m.Group == group && m.MemberId == member).ExecuteDeleteAsync(ct);
    }

    /// <summary>
    /// Moves a group's place in a topic: to the start (replay everything), the end (skip what is waiting), an offset, or a
    /// time. Only while none of its members is running, unless forced (then members lose their partitions and start again).
    /// </summary>
    public async Task<GroupDto> ResetAsync(Principal p, string projectId, string group, ResetBody body, CancellationToken ct)
    {
        await FindAsync(p, projectId, group, ct);
        var now = Clock.Now();
        var running = await db.StreamMembers.AsNoTracking().Where(m => m.ProjectId == projectId && m.Group == group).ToListAsync(ct);
        if (running.Any(m => m.LastSeen.AddSeconds(m.SessionSeconds) >= now) && body.Force != true)
            throw new ApiError(409, "running", $"'{group}' has consumers running. Stop them first, or send \"force\": true.");
        var t = await streams.ResolveAsync(p, projectId, body.Topic ?? throw new ApiError(422, "invalid", "Name the topic."), publish: false, ct);
        var bounds = await streams.BoundsAsync(projectId, t, ct);
        foreach (var part in body.Partition is { } one ? [one] : Enumerable.Range(0, t.Partitions))
        {
            if (!bounds.TryGetValue(part, out var b)) throw new ApiError(422, "invalid", $"'{t.Name}' has partitions 0 to {t.Partitions - 1}.");
            var target = (body.To ?? "earliest").ToLowerInvariant() switch
            {
                "earliest" or "start" => b.Start,
                "latest" or "end" => b.End,
                "offset" => Math.Clamp(body.Offset ?? throw new ApiError(422, "invalid", "Send the offset."), b.Start, b.End),
                "time" => await streams.OffsetForTimeAsync(projectId, t, part, b, body.At ?? throw new ApiError(422, "invalid", "Send the time, as at."), ct),
                var other => throw new ApiError(422, "invalid", $"to is earliest, latest, offset or time, not '{other}'."),
            };
            var row = db.StreamCursors.Where(x => x.ProjectId == projectId && x.Group == group && x.Topic == t.Name && x.Partition == part);
            if (await row.ExecuteUpdateAsync(u => u.SetProperty(x => x.Committed, target).SetProperty(x => x.Position, target).SetProperty(x => x.CommittedAt, now)
                    .SetProperty(x => x.Owner, (string?)null).SetProperty(x => x.LeaseUntil, (DateTime?)null), ct) == 0)
            {
                db.StreamCursors.Add(new StreamCursor { ProjectId = projectId, Group = group, Topic = t.Name, Partition = part, Committed = target, Position = target, CommittedAt = now });
                await db.SaveChangesAsync(ct);
                db.ChangeTracker.Clear();
            }
        }

        return await GetAsync(p, projectId, group, ct);
    }

    public async Task<IReadOnlyList<GroupDto>> ListAsync(Principal p, string projectId, CancellationToken ct)
    {
        var groups = await db.StreamGroups.AsNoTracking().Where(g => g.ProjectId == projectId).OrderBy(g => g.Name).ToListAsync(ct);
        var list = new List<GroupDto>();
        foreach (var g in groups.Where(g => p.IsOwner || g.OwnerKeyId == p.KeyId)) list.Add(await DescribeAsync(p, projectId, g, detail: false, ct));
        return list;
    }

    public async Task<GroupDto> GetAsync(Principal p, string projectId, string group, CancellationToken ct) =>
        await DescribeAsync(p, projectId, await FindAsync(p, projectId, group, ct), detail: true, ct);

    private async Task<GroupDto> DescribeAsync(Principal p, string projectId, StreamGroup g, bool detail, CancellationToken ct)
    {
        var now = Clock.Now();
        var members = await db.StreamMembers.AsNoTracking().Where(m => m.ProjectId == projectId && m.Group == g.Name).OrderBy(m => m.JoinedAt).ToListAsync(ct);
        var cursors = await db.StreamCursors.AsNoTracking().Where(c => c.ProjectId == projectId && c.Group == g.Name).OrderBy(c => c.Topic).ThenBy(c => c.Partition).ToListAsync(ct);
        var rows = new List<GroupCursorDto>();
        foreach (var byTopic in cursors.GroupBy(c => c.Topic))
        {
            Dictionary<int, (long Start, long End)> bounds;
            try { bounds = await streams.BoundsAsync(projectId, await streams.ResolveAsync(p, projectId, byTopic.Key, publish: false, ct), ct); }
            catch (ApiError) { continue; } // A topic this caller cannot read, or one deleted since.
            rows.AddRange(byTopic.Select(c =>
            {
                var end = bounds.TryGetValue(c.Partition, out var b) ? b.End : c.Committed;
                var owner = c.Owner is not null && c.LeaseUntil >= now ? c.Owner : null;
                return new GroupCursorDto(c.Topic, c.Partition, c.Committed, c.CommittedAt, end, Math.Max(0, end - Math.Max(c.Committed, b.Start)), owner, owner is null ? null : c.LeaseUntil);
            }));
        }

        var memberRows = members.Select(m => new GroupMemberDto(m.MemberId, m.ClientName, System.Text.Json.JsonSerializer.Deserialize<string[]>(m.TopicsJson) ?? [],
            m.JoinedAt, m.LastSeen, m.LastSeen.AddSeconds(m.SessionSeconds) >= now)).ToList();
        return new GroupDto(g.Name, g.Kind, g.OwnerName, g.CreatedAt, memberRows.Count(m => m.Alive), rows.Sum(r => r.Lag),
            cursors.Select(c => c.Topic).Distinct().ToList(), detail ? memberRows : null, detail ? rows : null);
    }

    public async Task DeleteAsync(Principal p, string projectId, string group, CancellationToken ct)
    {
        await FindAsync(p, projectId, group, ct);
        await db.StreamCursors.Where(c => c.ProjectId == projectId && c.Group == group).ExecuteDeleteAsync(ct);
        await db.StreamMembers.Where(m => m.ProjectId == projectId && m.Group == group).ExecuteDeleteAsync(ct);
        await db.StreamGroups.Where(g => g.ProjectId == projectId && g.Name == group).ExecuteDeleteAsync(ct);
    }
}
