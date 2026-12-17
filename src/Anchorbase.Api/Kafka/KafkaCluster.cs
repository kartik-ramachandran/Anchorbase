using System.Collections.Concurrent;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Kafka;

/// <summary>
/// The servers speaking Kafka. Each writes itself into the home database every few seconds; those seen lately are the
/// cluster. Every server works out the same leader for a partition and the same coordinator for a group from that list,
/// so they agree without talking. Any server can actually serve any partition (the data is all in the database);
/// leaders only spread the load. Groups must each be coordinated by one server, which keeps their members in memory.
/// </summary>
public sealed class KafkaNodes(ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<KafkaNodes> log)
{
    public sealed record Node(int Id, string Host, int Port);

    private static readonly TimeSpan Alive = TimeSpan.FromSeconds(20);
    private volatile IReadOnlyList<Node> _live = [];

    public Node Self { get; private set; } = new(0, "localhost", 9092);

    public IReadOnlyList<Node> Live => _live.Count > 0 ? _live : [Self];

    public void SetSelf(int port)
    {
        var k = options.Value.Streams.Kafka;
        Self = new Node(k.NodeId, k.AdvertisedHost, k.AdvertisedPort ?? port);
    }

    /// <summary>Checks in, and reads who else is alive.</summary>
    public async Task HeartbeatAsync(CancellationToken ct)
    {
        await using var db = databases.OpenHome();
        var now = Clock.Now();
        var me = options.Value.InstanceId;
        var row = await db.KafkaNodes.SingleOrDefaultAsync(n => n.NodeId == Self.Id, ct);
        if (row is null)
        {
            db.KafkaNodes.Add(new KafkaNode { NodeId = Self.Id, InstanceId = me, Host = Self.Host, Port = Self.Port, LastSeen = now });
        }
        else
        {
            if (row.InstanceId != me && row.LastSeen > now - Alive)
                log.LogError("Kafka node id {Node} is also used by {Other}. Give each server its own Anchorbase:Streams:Kafka:NodeId.", Self.Id, row.InstanceId);
            (row.InstanceId, row.Host, row.Port, row.LastSeen) = (me, Self.Host, Self.Port, now);
        }

        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { } // Another server registered the same id at the same moment; logged next time.

        var since = now - Alive;
        _live = (await db.KafkaNodes.AsNoTracking().Where(n => n.LastSeen >= since).OrderBy(n => n.NodeId).ToListAsync(ct))
            .Select(n => new Node(n.NodeId, n.Host, n.Port)).ToList();
    }

    private Node Pick(string key)
    {
        var live = Live;
        return live[(int)((uint)Streams.StreamLog.Murmur2(System.Text.Encoding.UTF8.GetBytes(key)) % (uint)live.Count)];
    }

    public Node LeaderFor(string projectId, string topic, int partition) => Pick($"{projectId}/{topic}/{partition}");

    public Node CoordinatorFor(string projectId, string group) => Pick($"{projectId}/group/{group}");

    public bool Coordinates(string projectId, string group) => CoordinatorFor(projectId, group).Id == Self.Id;
}

/// <summary>
/// The group coordinator for Kafka clients (the "classic" consumer group protocol). Members join; once every member has
/// rejoined (or the rebalance time runs out) the group moves to a new generation and its leader, one of the clients,
/// works out who reads what and hands that back through SyncGroup. Heartbeats tell members when to rejoin. A member that
/// stops heartbeating for its session time is dropped and the rest rebalance. Committed offsets live in the database.
/// </summary>
public sealed class KafkaCoordinator(IOptions<AnchorOptions> options)
{
    public sealed record JoinResult(short Error, int Generation, string Protocol, string Leader, string MemberId, IReadOnlyList<(string Id, string? InstanceId, byte[] Metadata)> Members);

    public sealed record SyncResult(short Error, byte[] Assignment);

    private enum State { Empty, Preparing, Completing, Stable }

    private sealed class Member
    {
        public string Id = "";
        public string ClientId = "";
        public int SessionMs;
        public int RebalanceMs;
        public List<(string Name, byte[] Metadata)> Protocols = [];
        public DateTime LastSeen;
        public TaskCompletionSource<JoinResult>? Join;
        public TaskCompletionSource<SyncResult>? Sync;
        public byte[] Assignment = [];
    }

    private sealed class Group
    {
        public readonly object Gate = new();
        public int Generation;
        public State State = State.Empty;
        public string? ProtocolType;
        public string Protocol = "";
        public string? Leader;
        public DateTime Deadline;
        public DateTime NotBefore;
        public readonly Dictionary<string, Member> Members = new(StringComparer.Ordinal);
    }

    private readonly ConcurrentDictionary<(string Project, string Group), Group> _groups = new();

    /// <summary>The members of a group now, for showing in the studio.</summary>
    public IReadOnlyList<(string Id, string ClientId, int Generation)> MembersOf(string projectId, string group)
    {
        if (!_groups.TryGetValue((projectId, group), out var g)) return [];
        lock (g.Gate) return g.Members.Values.Select(m => (m.Id, m.ClientId, g.Generation)).ToList();
    }

    public async Task<JoinResult> JoinAsync(string projectId, string groupId, string memberId, string clientId, int sessionMs, int rebalanceMs,
        string protocolType, List<(string Name, byte[] Metadata)> protocols, CancellationToken ct)
    {
        var g = _groups.GetOrAdd((projectId, groupId), _ => new Group());
        TaskCompletionSource<JoinResult> wait;
        lock (g.Gate)
        {
            if (g.State != State.Empty && g.ProtocolType != protocolType)
                return Failed(KafkaError.InconsistentGroupProtocol, memberId);
            if (g.State != State.Empty && !protocols.Any(p => g.Members.Values.All(m => m.Id == memberId || m.Protocols.Any(x => x.Name == p.Name))))
                return Failed(KafkaError.InconsistentGroupProtocol, memberId);

            if (memberId.Length == 0) memberId = $"{clientId}-{Guid.NewGuid():N}";
            else if (!g.Members.ContainsKey(memberId)) return Failed(KafkaError.UnknownMemberId, memberId);

            if (!g.Members.TryGetValue(memberId, out var m)) g.Members[memberId] = m = new Member { Id = memberId };
            m.ClientId = clientId;
            m.SessionMs = sessionMs;
            m.RebalanceMs = rebalanceMs;
            m.Protocols = protocols;
            m.LastSeen = DateTime.UtcNow;
            m.Join?.TrySetResult(Failed(KafkaError.UnknownMemberId, memberId)); // An older join by the same member.
            m.Join = wait = new TaskCompletionSource<JoinResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            g.ProtocolType = protocolType;

            if (g.State != State.Preparing)
            {
                var fresh = g.State == State.Empty;
                Prepare(g);
                // A new group waits a moment for its other members, so it does not rebalance once for each.
                if (fresh) g.NotBefore = DateTime.UtcNow.AddMilliseconds(Math.Max(0, options.Value.Streams.Kafka.InitialRebalanceDelayMs));
            }

            TryComplete(g, timedOut: false);
        }

        using var reg = ct.Register(() => wait.TrySetCanceled(ct));
        return await wait.Task;
    }

    private static JoinResult Failed(short error, string memberId) => new(error, -1, "", "", memberId, []);

    private static void Prepare(Group g)
    {
        g.State = State.Preparing;
        g.Deadline = DateTime.UtcNow.AddMilliseconds(Math.Clamp(g.Members.Values.Select(m => m.RebalanceMs).DefaultIfEmpty(30_000).Max(), 1000, 300_000));
        foreach (var m in g.Members.Values)
        {
            m.Sync?.TrySetResult(new SyncResult(KafkaError.RebalanceInProgress, []));
            m.Sync = null;
        }
    }

    /// <summary>Moves the group on once everyone has rejoined (or time is up), handing each member its join answer.</summary>
    private static void TryComplete(Group g, bool timedOut)
    {
        if (g.State != State.Preparing) return;
        var now = DateTime.UtcNow;
        if (now < g.NotBefore && !timedOut) return;
        if (!timedOut && g.Members.Values.Any(m => m.Join is null)) return;

        foreach (var gone in g.Members.Values.Where(m => m.Join is null).Select(m => m.Id).ToList()) g.Members.Remove(gone);
        if (g.Members.Count == 0)
        {
            g.State = State.Empty;
            g.Leader = null;
            return;
        }

        g.Generation++;
        if (g.Leader is null || !g.Members.ContainsKey(g.Leader)) g.Leader = g.Members.Keys.First();
        var leader = g.Members[g.Leader];
        g.Protocol = leader.Protocols.Select(p => p.Name).First(name => g.Members.Values.All(m => m.Protocols.Any(p => p.Name == name)));
        g.State = State.Completing;
        var all = g.Members.Values.Select(m => (m.Id, (string?)null, m.Protocols.First(p => p.Name == g.Protocol).Metadata)).ToList();
        foreach (var m in g.Members.Values)
        {
            m.LastSeen = now;
            m.Assignment = [];
            m.Join!.TrySetResult(new JoinResult(KafkaError.None, g.Generation, g.Protocol, g.Leader, m.Id, m.Id == g.Leader ? all : []));
            m.Join = null;
        }
    }

    public async Task<SyncResult> SyncAsync(string projectId, string groupId, string memberId, int generation, List<(string Member, byte[] Assignment)> assignments, CancellationToken ct)
    {
        if (!_groups.TryGetValue((projectId, groupId), out var g)) return new SyncResult(KafkaError.UnknownMemberId, []);
        TaskCompletionSource<SyncResult> wait;
        lock (g.Gate)
        {
            if (!g.Members.TryGetValue(memberId, out var m)) return new SyncResult(KafkaError.UnknownMemberId, []);
            if (generation != g.Generation) return new SyncResult(KafkaError.IllegalGeneration, []);
            if (g.State == State.Preparing) return new SyncResult(KafkaError.RebalanceInProgress, []);
            m.LastSeen = DateTime.UtcNow;
            if (g.State == State.Stable) return new SyncResult(KafkaError.None, m.Assignment);

            m.Sync = wait = new TaskCompletionSource<SyncResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (memberId == g.Leader)
            {
                foreach (var (id, assignment) in assignments)
                    if (g.Members.TryGetValue(id, out var target)) target.Assignment = assignment;
                g.State = State.Stable;
                foreach (var x in g.Members.Values)
                {
                    x.Sync?.TrySetResult(new SyncResult(KafkaError.None, x.Assignment));
                    x.Sync = null;
                }
            }
        }

        using var reg = ct.Register(() => wait.TrySetCanceled(ct));
        return await wait.Task;
    }

    public short Heartbeat(string projectId, string groupId, string memberId, int generation)
    {
        if (!_groups.TryGetValue((projectId, groupId), out var g)) return KafkaError.UnknownMemberId;
        lock (g.Gate)
        {
            if (!g.Members.TryGetValue(memberId, out var m)) return KafkaError.UnknownMemberId;
            m.LastSeen = DateTime.UtcNow;
            if (generation != g.Generation) return KafkaError.IllegalGeneration;
            return g.State == State.Preparing ? KafkaError.RebalanceInProgress : KafkaError.None;
        }
    }

    public short Leave(string projectId, string groupId, string memberId)
    {
        if (!_groups.TryGetValue((projectId, groupId), out var g)) return KafkaError.UnknownMemberId;
        lock (g.Gate)
        {
            if (!g.Members.Remove(memberId, out var m)) return KafkaError.UnknownMemberId;
            m.Join?.TrySetResult(Failed(KafkaError.UnknownMemberId, memberId));
            m.Sync?.TrySetResult(new SyncResult(KafkaError.UnknownMemberId, []));
            if (g.Members.Count == 0) (g.State, g.Leader) = (State.Empty, null);
            else
            {
                Prepare(g);
                TryComplete(g, timedOut: false);
            }

            return KafkaError.None;
        }
    }

    /// <summary>Whether a commit comes from a member of the current generation (or from a client outside any group).</summary>
    public short CheckCommit(string projectId, string groupId, string memberId, int generation)
    {
        if (generation < 0) return KafkaError.None; // A client that assigns its own partitions.
        if (!_groups.TryGetValue((projectId, groupId), out var g)) return KafkaError.UnknownMemberId;
        lock (g.Gate)
        {
            if (!g.Members.TryGetValue(memberId, out var m)) return KafkaError.UnknownMemberId;
            m.LastSeen = DateTime.UtcNow;
            if (generation != g.Generation) return KafkaError.IllegalGeneration;
            return g.State == State.Preparing ? KafkaError.RebalanceInProgress : KafkaError.None;
        }
    }

    /// <summary>Drops members whose session ran out, and ends rebalances whose time is up. Called every second.</summary>
    public void Tick()
    {
        var now = DateTime.UtcNow;
        foreach (var g in _groups.Values)
        {
            lock (g.Gate)
            {
                var expired = g.Members.Values.Where(m => m.Join is null && m.Sync is null && m.LastSeen.AddMilliseconds(m.SessionMs) < now).Select(m => m.Id).ToList();
                foreach (var id in expired) g.Members.Remove(id);
                if (expired.Count > 0)
                {
                    if (g.Members.Count == 0) (g.State, g.Leader) = (State.Empty, null);
                    else if (g.State != State.Preparing) Prepare(g);
                }

                if (g.State == State.Preparing) TryComplete(g, timedOut: now >= g.Deadline);
            }
        }
    }
}
