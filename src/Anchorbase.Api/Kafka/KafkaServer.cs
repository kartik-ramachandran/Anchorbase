using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Streams;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Kafka;

/// <summary>
/// The Kafka protocol, so Kafka clients and tools (the Java, Go, Python and .NET clients, kcat, Kafka Connect) produce to
/// and consume from Anchorbase's topics as they would a Kafka cluster. Clients sign in with SASL/PLAIN using a project
/// key as the password and get exactly that key's grants: what it may read, what it may publish, and whether its messages
/// wait for a person's approval. Every table's change stream and the audit log can be consumed too.
/// Not supported: transactions, compression other than gzip, and Kafka's admin APIs beyond creating and deleting topics.
/// </summary>
public sealed class KafkaServer(
    IServiceScopeFactory scopes, IOptions<AnchorOptions> options, KafkaNodes nodes, KafkaCoordinator coordinator, StreamSignals signals,
    StreamAppender appender, ILogger<KafkaServer> log) : BackgroundService
{
    private readonly TaskCompletionSource<int> _bound = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _connections;
    private X509Certificate2? _certificate;

    /// <summary>The port it listens on, once it does (useful with port 0, which takes any free port).</summary>
    public Task<int> Bound => _bound.Task;

    private KafkaOptions Settings => options.Value.Streams.Kafka;

    private sealed class CloseConnection(string reason) : Exception(reason);

    private sealed class Connection
    {
        public Principal? Principal;
        public string ProjectId = "";
        public string ClientId = "";
        public string Password = "";
        public DateTime CheckedAt;
        public bool RawSasl;
        public string Remote = "";
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (!options.Value.Streams.Enabled || !Settings.Enabled) return;
        if (Settings.CertificatePath is { Length: > 0 } path) _certificate = X509CertificateLoader.LoadPkcs12FromFile(path, Settings.CertificatePassword);

        var listener = new TcpListener(IPAddress.Parse(Settings.ListenAddress), Settings.Port);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        nodes.SetSelf(port);
        try { await nodes.HeartbeatAsync(stop); }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Could not register this Kafka node yet"); }
        _bound.TrySetResult(port);
        log.LogInformation("Kafka protocol listening on {Address}:{Port}, advertised as {Host}:{Advertised}, node {Node}, {Security}",
            Settings.ListenAddress, port, nodes.Self.Host, nodes.Self.Port, nodes.Self.Id, _certificate is null ? "SASL_PLAINTEXT" : "SASL_SSL");

        _ = HousekeepAsync(stop);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                var client = await listener.AcceptTcpClientAsync(stop);
                if (Interlocked.Increment(ref _connections) > Settings.MaxConnections)
                {
                    Interlocked.Decrement(ref _connections);
                    client.Dispose();
                    continue;
                }

                _ = Task.Run(async () =>
                {
                    try { await ServeAsync(client, stop); }
                    catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException or SocketException) { }
                    catch (Exception e) { log.LogWarning(e, "A Kafka connection failed"); }
                    finally
                    {
                        Interlocked.Decrement(ref _connections);
                        client.Dispose();
                    }
                }, CancellationToken.None);
            }
        }
        catch (OperationCanceledException) { }
        finally { listener.Stop(); }
    }

    private async Task HousekeepAsync(CancellationToken stop)
    {
        for (var tick = 1; !stop.IsCancellationRequested; tick++)
        {
            try
            {
                coordinator.Tick();
                if (tick % 5 == 0) await nodes.HeartbeatAsync(stop);
            }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Kafka housekeeping failed"); }

            try { await Task.Delay(1000, stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ServeAsync(TcpClient client, CancellationToken stop)
    {
        client.NoDelay = true;
        Stream stream = client.GetStream();
        if (_certificate is not null)
        {
            var ssl = new SslStream(stream, leaveInnerStreamOpen: false);
            await ssl.AuthenticateAsServerAsync(_certificate, clientCertificateRequired: false, checkCertificateRevocation: false);
            stream = ssl;
        }

        var c = new Connection { Remote = client.Client.RemoteEndPoint?.ToString() ?? "" };
        var size = new byte[4];
        while (!stop.IsCancellationRequested)
        {
            try { await stream.ReadExactlyAsync(size, stop); }
            catch (EndOfStreamException) { return; }
            var length = BinaryPrimitives.ReadInt32BigEndian(size);
            if (length <= 0 || length > Settings.MaxRequestBytes) return;
            var frame = new byte[length];
            await stream.ReadExactlyAsync(frame, stop);

            if (c.RawSasl)
            {
                // After a version 0 handshake, the PLAIN token comes bare and success is an empty answer.
                c.RawSasl = false;
                if (await AuthenticateAsync(c, frame, stop) is not null) return;
                await stream.WriteAsync(new byte[4], stop);
                continue;
            }

            byte[]? answer;
            try { answer = await HandleAsync(c, frame, stop); }
            catch (CloseConnection e)
            {
                log.LogDebug("Closing Kafka connection from {Remote}: {Reason}", c.Remote, e.Message);
                return;
            }

            if (answer is not null) await stream.WriteAsync(answer, stop);
        }
    }

    private static byte[] Frame(int correlation, KafkaWriter body)
    {
        var w = new KafkaWriter();
        w.Int32(4 + body.Length).Int32(correlation).Raw(body.Written);
        return w.ToArray();
    }

    private async Task<byte[]?> HandleAsync(Connection c, byte[] frame, CancellationToken ct)
    {
        var r = new KafkaReader(frame);
        var key = r.Int16();
        var version = r.Int16();
        var correlation = r.Int32();
        c.ClientId = r.NullableString() ?? "";
        if (!ApiKey.Supported.TryGetValue(key, out var range)) throw new CloseConnection($"API {key} is not supported.");

        var w = new KafkaWriter();
        if (key == ApiKey.ApiVersions)
        {
            var known = version >= range.Min && version <= range.Max;
            if (known && version >= 3) r.TaggedFields();
            ApiVersions(w, known ? version : (short)0, known ? KafkaError.None : KafkaError.UnsupportedVersion);
            return Frame(correlation, w);
        }

        if (version < range.Min || version > range.Max) throw new CloseConnection($"API {key} version {version} is not supported.");
        if (key == ApiKey.SaslHandshake)
        {
            var mechanism = r.String();
            var ok = mechanism == "PLAIN";
            w.Int16(ok ? KafkaError.None : KafkaError.UnsupportedSaslMechanism).Array(["PLAIN"], (x, m) => x.String(m));
            c.RawSasl = ok && version == 0;
            return Frame(correlation, w);
        }

        if (key == ApiKey.SaslAuthenticate)
        {
            var problem = await AuthenticateAsync(c, r.Bytes(), ct);
            w.Int16(problem is null ? KafkaError.None : KafkaError.SaslAuthenticationFailed).String(problem).Bytes([]);
            if (version >= 1) w.Int64(0);
            return Frame(correlation, w);
        }

        if (c.Principal is null) throw new CloseConnection("Not signed in: use SASL/PLAIN with a project key as the password.");
        if (DateTime.UtcNow - c.CheckedAt > TimeSpan.FromSeconds(60) && await AuthenticateAsync(c, null, ct) is { } revoked)
            throw new CloseConnection(revoked);

        using var scope = scopes.CreateProjectScope(c.ProjectId);
        var sp = scope.ServiceProvider;
        switch (key)
        {
            case ApiKey.Metadata: await MetadataAsync(c, sp, r, w, version, ct); break;
            case ApiKey.Produce:
                if (!await ProduceAsync(c, sp, r, w, version, ct)) return null; // acks=0: no answer.
                break;
            case ApiKey.Fetch: await FetchAsync(c, sp, r, w, version, ct); break;
            case ApiKey.ListOffsets: await ListOffsetsAsync(c, sp, r, w, version, ct); break;
            case ApiKey.FindCoordinator: FindCoordinator(c, r, w, version); break;
            case ApiKey.JoinGroup: await JoinGroupAsync(c, sp, r, w, version, ct); break;
            case ApiKey.SyncGroup: await SyncGroupAsync(c, r, w, version, ct); break;
            case ApiKey.Heartbeat: await HeartbeatAsync(c, sp, r, w, version, ct); break;
            case ApiKey.LeaveGroup: await LeaveGroupAsync(c, sp, r, w, version, ct); break;
            case ApiKey.OffsetCommit: await OffsetCommitAsync(c, sp, r, w, version, ct); break;
            case ApiKey.OffsetFetch: await OffsetFetchAsync(c, sp, r, w, version, ct); break;
            case ApiKey.InitProducerId: InitProducerId(r, w); break;
            case ApiKey.CreateTopics: await CreateTopicsAsync(c, sp, r, w, version, ct); break;
            case ApiKey.DeleteTopics: await DeleteTopicsAsync(c, sp, r, w, ct); break;
            default: throw new CloseConnection($"API {key} is not handled.");
        }

        return Frame(correlation, w);
    }

    // ---------------------------------------------------------------- Signing in

    private static void ApiVersions(KafkaWriter w, short version, short error)
    {
        var apis = ApiKey.Supported.OrderBy(x => x.Key).ToList();
        w.Int16(error);
        if (version >= 3)
        {
            w.CompactArray(apis, (x, a) => x.Int16(a.Key).Int16(a.Value.Min).Int16(a.Value.Max).NoTags());
            w.Int32(0).NoTags();
            return;
        }

        w.Array(apis, (x, a) => x.Int16(a.Key).Int16(a.Value.Min).Int16(a.Value.Max));
        if (version >= 1) w.Int32(0);
    }

    /// <summary>
    /// Signs a connection in from a PLAIN token (user \0 user \0 password), or checks again that its key still works.
    /// Returns null when it is signed in, or why not.
    /// </summary>
    private async Task<string?> AuthenticateAsync(Connection c, byte[]? token, CancellationToken ct)
    {
        var password = c.Password;
        if (token is not null)
        {
            var parts = Encoding.UTF8.GetString(token).Split('\0');
            if (parts.Length != 3) return "Send SASL/PLAIN: a user name and a project key as the password.";
            password = parts[2];
        }

        string? projectId;
        using (var scope = scopes.CreateScope())
        {
            var hash = Keys.Hash(password);
            projectId = await scope.ServiceProvider.GetRequiredService<ControlDb>().KeyDirectory.AsNoTracking()
                .Where(k => k.KeyHash == hash).Select(k => k.ProjectId).FirstOrDefaultAsync(ct);
        }

        if (projectId is null) return "Unknown key.";
        using var projectScope = scopes.CreateProjectScope(projectId);
        var sp = projectScope.ServiceProvider;
        var db = sp.GetRequiredService<AnchorDb>();
        var principal = await KeyAuthMiddleware.ResolveAsync(password, db, options.Value, sp.GetRequiredService<IMemoryCache>(), ct);
        if (principal?.ProjectId != projectId) return "Unknown key.";
        var region = options.Value.Region;
        if (!await db.Projects.AsNoTracking().AnyAsync(p => p.Id == projectId && p.MovedAt == null && p.Region == region, ct))
            return "That project is not in this region.";

        (c.Principal, c.ProjectId, c.Password, c.CheckedAt) = (principal, projectId, password, DateTime.UtcNow);
        return null;
    }

    // ---------------------------------------------------------------- Topics

    private static short ErrorFor(ApiError e, bool group = false) => e.Status switch
    {
        403 => group ? KafkaError.GroupAuthorizationFailed : KafkaError.TopicAuthorizationFailed,
        404 => KafkaError.UnknownTopicOrPartition,
        409 when e.Code == "exists" => KafkaError.TopicAlreadyExists,
        409 when e.Code == "read_only" => KafkaError.TopicAuthorizationFailed,
        409 => group ? KafkaError.InconsistentGroupProtocol : KafkaError.PolicyViolation,
        413 => KafkaError.MessageTooLarge,
        422 => group ? KafkaError.InvalidGroupId : KafkaError.InvalidRequest,
        _ => KafkaError.UnknownServerError,
    };

    private async Task<(StreamService.TopicRef? Topic, short Error)> ResolveAsync(Connection c, StreamService streams, string name, bool publish, CancellationToken ct)
    {
        try { return (await streams.ResolveAsync(c.Principal!, c.ProjectId, name, publish, ct), KafkaError.None); }
        catch (ApiError e) { return (null, ErrorFor(e)); }
    }

    private async Task MetadataAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var requested = r.NullableArray(x => x.String());
        var streams = sp.GetRequiredService<StreamService>();
        var visible = (await streams.ListAsync(c.Principal!, c.ProjectId, ct)).ToDictionary(t => t.Name);
        var names = requested is null || (requested.Count == 0 && v < 1) ? visible.Keys.ToList() : requested;

        if (v >= 3) w.Int32(0);
        w.Array(nodes.Live, (x, n) => x.Int32(n.Id).String(n.Host).Int32(n.Port).String(null));
        if (v >= 2) w.String($"anchorbase-{options.Value.Region}");
        w.Int32(nodes.Live[0].Id);
        w.Array(names, (x, name) =>
        {
            var found = visible.TryGetValue(name, out var t);
            x.Int16(found ? KafkaError.None : KafkaError.UnknownTopicOrPartition).String(name).Bool(false);
            x.Array(found ? Enumerable.Range(0, t!.Partitions).ToList() : [], (y, p) =>
            {
                var leader = nodes.LeaderFor(c.ProjectId, name, p).Id;
                y.Int16(KafkaError.None).Int32(p).Int32(leader);
                if (v >= 7) y.Int32(0);
                y.Array([leader], (z, id) => z.Int32(id)).Array([leader], (z, id) => z.Int32(id));
                if (v >= 5) y.Int32(0);
            });
            if (v >= 8) x.Int32(int.MinValue);
        });
        if (v >= 8) w.Int32(int.MinValue);
    }

    private static readonly ConcurrentDictionary<(string Project, string Topic, int Partition, long Producer), (int Sequence, long Offset)> LastBatch = new();
    private static long _nextProducerId = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() << 12;

    private static void InitProducerId(KafkaReader r, KafkaWriter w)
    {
        var transactional = r.NullableString();
        r.Int32();
        w.Int32(0);
        if (transactional is not null) w.Int16(KafkaError.InvalidRequest).Int64(-1).Int16(-1); // Transactions are not supported.
        else w.Int16(KafkaError.None).Int64(Interlocked.Increment(ref _nextProducerId)).Int16(0);
    }

    private sealed record ProduceResult(string Topic, int Partition, short Error, long Offset, long LogStart, string? Message);

    /// <summary>Appends what producers send. Returns false for acks=0, which gets no answer.</summary>
    private async Task<bool> ProduceAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var transactional = r.NullableString();
        var acks = r.Int16();
        r.Int32();
        var topics = r.Array(x => (Name: x.String(), Partitions: x.Array(y => (Index: y.Int32(), Records: y.NullableBytes()))));
        var streams = sp.GetRequiredService<StreamService>();
        var results = new List<ProduceResult>();
        var appends = new List<Task<ProduceResult>>();
        foreach (var (name, partitions) in topics)
        {
            var (t, error) = await ResolveAsync(c, streams, name, publish: true, ct);
            foreach (var (index, records) in partitions)
            {
                if (t is null || transactional is not null || index < 0 || index >= t.Partitions)
                {
                    results.Add(new ProduceResult(name, index, t is null ? error : transactional is not null ? KafkaError.InvalidRequest : KafkaError.UnknownTopicOrPartition, -1, -1,
                        transactional is not null ? "Transactions are not supported." : null));
                    continue;
                }

                List<IncomingBatch> batches;
                try { batches = RecordBatches.Decode(records ?? []); }
                catch (KafkaException e)
                {
                    results.Add(new ProduceResult(name, index, e.Code, -1, -1, e.Message));
                    continue;
                }

                // An idempotent producer's retry of the batch it sent last: answered from memory, not appended twice.
                var first = batches.FirstOrDefault();
                var dedupe = (c.ProjectId, name, index, first?.ProducerId ?? -1);
                if (first is { ProducerId: >= 0 } && LastBatch.TryGetValue(dedupe, out var last) && last.Sequence == first.BaseSequence)
                {
                    results.Add(new ProduceResult(name, index, KafkaError.None, last.Offset, -1, null));
                    continue;
                }

                var messages = batches.SelectMany(b => b.Records)
                    .Select(rec => (index, new NewMessage(rec.Key, rec.Value, StreamLog.HeadersJson(rec.Headers)))).ToList();
                if (messages.Count == 0)
                {
                    results.Add(new ProduceResult(name, index, KafkaError.None, -1, -1, null));
                    continue;
                }

                if (c.Principal!.NeedsApproval(StreamService.GrantName(name)))
                {
                    // Held for a person: the producer is told it was taken (offset unknown), and it appears once approved.
                    try
                    {
                        await streams.PublishPreparedAsync(c.Principal, c.ProjectId, t, messages, $"Kafka client {c.ClientId}".Trim(), ct);
                        results.Add(new ProduceResult(name, index, KafkaError.None, -1, -1, null));
                    }
                    catch (ApiError e) { results.Add(new ProduceResult(name, index, ErrorFor(e), -1, -1, e.Message)); }
                    continue;
                }

                if (messages.Any(m => m.Item2.Value is { } val && val.Length > options.Value.Streams.MaxMessageBytes))
                {
                    results.Add(new ProduceResult(name, index, KafkaError.MessageTooLarge, -1, -1, $"A message is at most {options.Value.Streams.MaxMessageBytes:N0} bytes."));
                    continue;
                }

                var topicName = name;
                var partition = index;
                var batch = first;
                appends.Add(Task.Run(async () =>
                {
                    try
                    {
                        var landed = await appender.AppendAsync(c.ProjectId, topicName, partition, messages.Select(m => m.Item2).ToList(), c.Principal!.Actor);
                        if (batch is { ProducerId: >= 0 }) LastBatch[(c.ProjectId, topicName, partition, batch.ProducerId)] = (batch.BaseSequence, landed[0].Offset);
                        return new ProduceResult(topicName, partition, KafkaError.None, landed[0].Offset, -1, null);
                    }
                    catch (ApiError e) { return new ProduceResult(topicName, partition, ErrorFor(e), -1, -1, e.Message); }
                    catch (Exception e)
                    {
                        log.LogWarning(e, "A Kafka produce to {Topic}/{Partition} failed", topicName, partition);
                        return new ProduceResult(topicName, partition, KafkaError.UnknownServerError, -1, -1, null);
                    }
                }, CancellationToken.None));
            }
        }

        results.AddRange(await Task.WhenAll(appends));
        if (acks == 0) return false;

        w.Array(results.GroupBy(x => x.Topic).ToList(), (x, g) =>
        {
            x.String(g.Key).Array(g.ToList(), (y, p) =>
            {
                y.Int32(p.Partition).Int16(p.Error).Int64(p.Offset).Int64(-1);
                if (v >= 5) y.Int64(p.LogStart);
                if (v >= 8) y.Int32(0).String(p.Error == KafkaError.None ? null : p.Message);
            });
        });
        w.Int32(0);
        return true;
    }

    private sealed record FetchPartition(int Partition, short Error, long End, long Start, byte[] Records);

    private async Task FetchAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        r.Int32();
        var maxWait = r.Int32();
        r.Int32();
        var maxBytes = Math.Max(1, r.Int32());
        r.Int8();
        if (v >= 7) { r.Int32(); r.Int32(); }
        var topics = r.Array(x => (Name: x.String(), Partitions: x.Array(y =>
        {
            var partition = y.Int32();
            if (v >= 9) y.Int32();
            var offset = y.Int64();
            if (v >= 5) y.Int64();
            return (Partition: partition, Offset: offset, Max: Math.Max(1, y.Int32()));
        })));
        // Forgotten topics (v7+) and the rack (v11) do not matter: there are no fetch sessions or replicas.

        var streams = sp.GetRequiredService<StreamService>();
        var waits = topics.Select(t => signals.Signal(c.ProjectId, t.Name)).ToList(); // Before reading: nothing landing meanwhile is missed.
        var answer = await ReadAllAsync();
        if (maxWait > 0 && answer.All(t => t.Partitions.All(p => p.Records.Length == 0 && p.Error == KafkaError.None)))
        {
            await StreamSignals.WaitAsync(waits, TimeSpan.FromMilliseconds(Math.Min(maxWait, 30_000)), ct);
            answer = await ReadAllAsync();
        }

        w.Int32(0);
        if (v >= 7) w.Int16(KafkaError.None).Int32(0);
        w.Array(answer, (x, t) => x.String(t.Name).Array(t.Partitions, (y, p) =>
        {
            y.Int32(p.Partition).Int16(p.Error).Int64(p.End).Int64(p.End);
            if (v >= 5) y.Int64(p.Start);
            y.Int32(0); // No aborted transactions.
            if (v >= 11) y.Int32(-1);
            y.Bytes(p.Records);
        }));

        async Task<List<(string Name, List<FetchPartition> Partitions)>> ReadAllAsync()
        {
            var budget = maxBytes;
            var result = new List<(string, List<FetchPartition>)>();
            foreach (var (name, partitions) in topics)
            {
                var (t, error) = await ResolveAsync(c, streams, name, publish: false, ct);
                var bounds = t is null ? [] : await streams.BoundsAsync(c.ProjectId, t, ct);
                var list = new List<FetchPartition>();
                foreach (var (partition, offset, max) in partitions)
                {
                    if (t is null || !bounds.TryGetValue(partition, out var b))
                    {
                        list.Add(new FetchPartition(partition, t is null ? error : KafkaError.UnknownTopicOrPartition, -1, -1, []));
                        continue;
                    }

                    if (offset < b.Start || offset > b.End)
                    {
                        list.Add(new FetchPartition(partition, KafkaError.OffsetOutOfRange, b.End, b.Start, []));
                        continue;
                    }

                    var records = offset == b.End || budget <= 0 ? [] : await streams.FetchRawAsync(c.ProjectId, t, partition, offset, Math.Min(max, budget), ct);
                    var bytes = records.Count == 0 ? [] : RecordBatches.Encode(records);
                    budget -= bytes.Length;
                    list.Add(new FetchPartition(partition, KafkaError.None, b.End, b.Start, bytes));
                }

                result.Add((name, list));
            }

            return result;
        }
    }

    private async Task ListOffsetsAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        r.Int32();
        if (v >= 2) r.Int8();
        var topics = r.Array(x => (Name: x.String(), Partitions: x.Array(y =>
        {
            var partition = y.Int32();
            if (v >= 4) y.Int32();
            return (Partition: partition, Time: y.Int64());
        })));
        var streams = sp.GetRequiredService<StreamService>();
        var answer = new List<(string Name, List<(int Partition, short Error, long Time, long Offset)> Partitions)>();
        foreach (var (name, partitions) in topics)
        {
            var (t, error) = await ResolveAsync(c, streams, name, publish: false, ct);
            var bounds = t is null ? [] : await streams.BoundsAsync(c.ProjectId, t, ct);
            var list = new List<(int, short, long, long)>();
            foreach (var (partition, time) in partitions)
            {
                if (t is null || !bounds.TryGetValue(partition, out var b))
                {
                    list.Add((partition, t is null ? error : KafkaError.UnknownTopicOrPartition, -1, -1));
                    continue;
                }

                switch (time)
                {
                    case -1: list.Add((partition, KafkaError.None, -1, b.End)); break; // Latest.
                    case -2: list.Add((partition, KafkaError.None, -1, b.Start)); break; // Earliest.
                    default:
                        var at = DateTimeOffset.FromUnixTimeMilliseconds(Math.Max(0, time)).UtcDateTime;
                        var offset = await streams.OffsetForTimeAsync(c.ProjectId, t, partition, b, at, ct);
                        list.Add(offset >= b.End ? (partition, KafkaError.None, -1, -1) : (partition, KafkaError.None, time, offset));
                        break;
                }
            }

            answer.Add((name, list));
        }

        if (v >= 2) w.Int32(0);
        w.Array(answer, (x, t) => x.String(t.Name).Array(t.Partitions, (y, p) =>
        {
            y.Int32(p.Partition).Int16(p.Error).Int64(p.Time).Int64(p.Offset);
            if (v >= 4) y.Int32(0);
        }));
    }

    private async Task CreateTopicsAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var topics = r.Array(x =>
        {
            var name = x.String();
            var partitions = x.Int32();
            x.Int16();
            x.Array(y => { y.Int32(); y.Array(z => z.Int32()); return 0; });
            var configs = x.Array(y => (Name: y.String(), Value: y.NullableString()));
            return (Name: name, Partitions: partitions, Configs: configs);
        });
        r.Int32();
        var validateOnly = r.Bool();
        var streams = sp.GetRequiredService<StreamService>();
        var answer = new List<(string Name, short Error, string? Message)>();
        foreach (var (name, partitions, configs) in topics)
        {
            int? hours = null;
            long? most = null;
            foreach (var (key, value) in configs)
            {
                if (key == "retention.ms" && long.TryParse(value, out var ms)) hours = ms < 0 ? 0 : (int)Math.Max(1, ms / 3_600_000);
                if (key == "retention.bytes" && long.TryParse(value, out _)) { } // Not kept: a message count limit is set from the studio.
            }

            try
            {
                if (!c.Principal!.IsOwner) throw new ApiError(403, "forbidden", "Creating topics needs an owner key.");
                if (!validateOnly) await streams.CreateAsync(c.Principal, c.ProjectId, new TopicBody(name, null, partitions < 1 ? 1 : partitions, hours, most), ct);
                answer.Add((name, KafkaError.None, null));
            }
            catch (ApiError e)
            {
                answer.Add((name, e.Status == 422 && e.Message.Contains("partitions") ? KafkaError.InvalidPartitions : e.Status == 422 ? KafkaError.InvalidTopic : ErrorFor(e), e.Message));
            }
        }

        w.Int32(0).Array(answer, (x, a) => x.String(a.Name).Int16(a.Error).String(a.Message));
    }

    private async Task DeleteTopicsAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, CancellationToken ct)
    {
        var names = r.Array(x => x.String());
        r.Int32();
        var streams = sp.GetRequiredService<StreamService>();
        var answer = new List<(string Name, short Error)>();
        foreach (var name in names)
        {
            try
            {
                await streams.DeleteAsync(c.Principal!, c.ProjectId, name, ct);
                answer.Add((name, KafkaError.None));
            }
            catch (ApiError e) { answer.Add((name, ErrorFor(e))); }
        }

        w.Int32(0).Array(answer, (x, a) => x.String(a.Name).Int16(a.Error));
    }

    // ---------------------------------------------------------------- Consumer groups

    private void FindCoordinator(Connection c, KafkaReader r, KafkaWriter w, short v)
    {
        var key = r.String();
        var type = v >= 1 ? r.Int8() : (sbyte)0;
        if (v >= 1) w.Int32(0);
        if (type != 0)
        {
            w.Int16(KafkaError.CoordinatorNotAvailable);
            if (v >= 1) w.String("Transactions are not supported.");
            w.Int32(-1).String("").Int32(-1);
            return;
        }

        var node = nodes.CoordinatorFor(c.ProjectId, key);
        w.Int16(KafkaError.None);
        if (v >= 1) w.String(null);
        w.Int32(node.Id).String(node.Host).Int32(node.Port);
    }

    /// <summary>Whether this server coordinates the group, and the key may use it. The error to send otherwise.</summary>
    private async Task<short> CheckGroupAsync(Connection c, IServiceProvider sp, string group, bool create, CancellationToken ct)
    {
        if (!nodes.Coordinates(c.ProjectId, group)) return KafkaError.NotCoordinator;
        try
        {
            var groups = sp.GetRequiredService<ConsumerGroups>();
            if (create) await groups.EnsureAsync(c.Principal!, c.ProjectId, group, "kafka", ct);
            else
            {
                var g = await sp.GetRequiredService<AnchorDb>().StreamGroups.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == c.ProjectId && x.Name == group, ct);
                if (g is not null && g.OwnerKeyId != c.Principal!.KeyId && !c.Principal.IsOwner) return KafkaError.GroupAuthorizationFailed;
            }

            return KafkaError.None;
        }
        catch (ApiError e) { return ErrorFor(e, group: true); }
    }

    private async Task JoinGroupAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var group = r.String();
        var session = r.Int32();
        var rebalance = r.Int32();
        var member = r.String();
        if (v >= 5) r.NullableString();
        var protocolType = r.String();
        var protocols = r.Array(x => (Name: x.String(), Metadata: x.Bytes()));

        var error = await CheckGroupAsync(c, sp, group, create: true, ct);
        var result = error != KafkaError.None
            ? new KafkaCoordinator.JoinResult(error, -1, "", "", member, [])
            : await coordinator.JoinAsync(c.ProjectId, group, member, c.ClientId, session, rebalance, protocolType, protocols, ct);
        if (result.Error == KafkaError.None)
            await TrackMemberAsync(sp, c.ProjectId, group, result.MemberId, c.ClientId, protocols.FirstOrDefault().Metadata, session, ct);

        w.Int32(0).Int16(result.Error).Int32(result.Generation).String(result.Protocol).String(result.Leader).String(result.MemberId);
        w.Array(result.Members, (x, m) =>
        {
            x.String(m.Id);
            if (v >= 5) x.String(m.InstanceId);
            x.Bytes(m.Metadata);
        });
    }

    private async Task SyncGroupAsync(Connection c, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var group = r.String();
        var generation = r.Int32();
        var member = r.String();
        if (v >= 3) r.NullableString();
        var assignments = r.Array(x => (Member: x.String(), Assignment: x.Bytes()));
        var result = nodes.Coordinates(c.ProjectId, group)
            ? await coordinator.SyncAsync(c.ProjectId, group, member, generation, assignments, ct)
            : new KafkaCoordinator.SyncResult(KafkaError.NotCoordinator, []);
        if (v >= 1) w.Int32(0);
        w.Int16(result.Error).Bytes(result.Assignment);
    }

    private readonly ConcurrentDictionary<(string, string, string), DateTime> _seen = new();

    private async Task HeartbeatAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var group = r.String();
        var generation = r.Int32();
        var member = r.String();
        if (v >= 3) r.NullableString();
        var error = nodes.Coordinates(c.ProjectId, group) ? coordinator.Heartbeat(c.ProjectId, group, member, generation) : KafkaError.NotCoordinator;
        if (error is KafkaError.None or KafkaError.RebalanceInProgress)
        {
            // The studio's view of the group: written at most every ten seconds per member.
            var key = (c.ProjectId, group, member);
            var now = Clock.Now();
            if (!_seen.TryGetValue(key, out var last) || now - last > TimeSpan.FromSeconds(10))
            {
                _seen[key] = now;
                await sp.GetRequiredService<AnchorDb>().StreamMembers.Where(m => m.ProjectId == c.ProjectId && m.Group == group && m.MemberId == member)
                    .ExecuteUpdateAsync(u => u.SetProperty(m => m.LastSeen, now), ct);
            }
        }

        if (v >= 1) w.Int32(0);
        w.Int16(error);
    }

    private async Task LeaveGroupAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var group = r.String();
        var members = v >= 3 ? r.Array(x => (Id: x.String(), Instance: x.NullableString())) : [(r.String(), null)];
        var mine = nodes.Coordinates(c.ProjectId, group);
        var results = new List<(string Id, string? Instance, short Error)>();
        foreach (var (id, instance) in members)
        {
            results.Add((id, instance, mine ? coordinator.Leave(c.ProjectId, group, id) : KafkaError.NotCoordinator));
            _seen.TryRemove((c.ProjectId, group, id), out _);
            await sp.GetRequiredService<AnchorDb>().StreamMembers.Where(m => m.ProjectId == c.ProjectId && m.Group == group && m.MemberId == id).ExecuteDeleteAsync(ct);
        }

        if (v >= 1) w.Int32(0);
        w.Int16(mine ? KafkaError.None : KafkaError.NotCoordinator);
        if (v >= 3) w.Array(results, (x, m) => x.String(m.Id).String(m.Instance).Int16(m.Error));
    }

    /// <summary>Shows a Kafka consumer in the studio, with the topics it subscribed to (read from its protocol metadata).</summary>
    private static async Task TrackMemberAsync(IServiceProvider sp, string projectId, string group, string member, string clientId, byte[]? metadata, int sessionMs, CancellationToken ct)
    {
        var topics = new List<string>();
        try
        {
            if (metadata is { Length: > 6 })
            {
                var r = new KafkaReader(metadata);
                r.Int16();
                topics = r.Array(x => x.String());
            }
        }
        catch (KafkaException) { }

        var db = sp.GetRequiredService<AnchorDb>();
        var now = Clock.Now();
        var json = System.Text.Json.JsonSerializer.Serialize(topics);
        var seconds = Math.Max(6, sessionMs / 1000);
        if (await db.StreamMembers.Where(m => m.ProjectId == projectId && m.Group == group && m.MemberId == member)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.LastSeen, now).SetProperty(m => m.TopicsJson, json).SetProperty(m => m.SessionSeconds, seconds), ct) > 0) return;
        db.StreamMembers.Add(new StreamMember
        {
            ProjectId = projectId, Group = group, MemberId = member, ClientName = clientId.Length == 0 ? null : clientId[..Math.Min(clientId.Length, 100)],
            TopicsJson = json, SessionSeconds = seconds, JoinedAt = now, LastSeen = now,
        });
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException) { }
    }

    private async Task OffsetCommitAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var group = r.String();
        var generation = r.Int32();
        var member = r.String();
        if (v <= 4) r.Int64();
        if (v >= 7) r.NullableString();
        var topics = r.Array(x => (Name: x.String(), Partitions: x.Array(y =>
        {
            var index = y.Int32();
            var offset = y.Int64();
            if (v >= 6) y.Int32();
            return (Index: index, Offset: offset, Metadata: y.NullableString());
        })));

        var error = await CheckGroupAsync(c, sp, group, create: true, ct);
        if (error == KafkaError.None) error = coordinator.CheckCommit(c.ProjectId, group, member, generation);
        var streams = sp.GetRequiredService<StreamService>();
        var db = sp.GetRequiredService<AnchorDb>();
        var answer = new List<(string Name, List<(int Index, short Error)> Partitions)>();
        foreach (var (name, partitions) in topics)
        {
            var (t, topicError) = error == KafkaError.None ? await ResolveAsync(c, streams, name, publish: false, ct) : (null, error);
            var list = new List<(int, short)>();
            foreach (var (index, offset, metadata) in partitions)
            {
                if (t is null || index < 0 || index >= t.Partitions)
                {
                    list.Add((index, t is null ? topicError : KafkaError.UnknownTopicOrPartition));
                    continue;
                }

                var now = Clock.Now();
                var meta = metadata is { Length: > 1000 } ? metadata[..1000] : metadata;
                if (await db.StreamCursors.Where(x => x.ProjectId == c.ProjectId && x.Group == group && x.Topic == name && x.Partition == index)
                        .ExecuteUpdateAsync(u => u.SetProperty(x => x.Committed, offset).SetProperty(x => x.Position, offset).SetProperty(x => x.CommittedAt, now).SetProperty(x => x.Metadata, meta), ct) == 0)
                {
                    db.StreamCursors.Add(new StreamCursor { ProjectId = c.ProjectId, Group = group, Topic = name, Partition = index, Committed = offset, Position = offset, CommittedAt = now, Metadata = meta });
                    try { await db.SaveChangesAsync(ct); }
                    catch (DbUpdateException) { }
                    db.ChangeTracker.Clear();
                }

                list.Add((index, KafkaError.None));
            }

            answer.Add((name, list));
        }

        if (v >= 3) w.Int32(0);
        w.Array(answer, (x, t) => x.String(t.Name).Array(t.Partitions, (y, p) => y.Int32(p.Index).Int16(p.Error)));
    }

    private async Task OffsetFetchAsync(Connection c, IServiceProvider sp, KafkaReader r, KafkaWriter w, short v, CancellationToken ct)
    {
        var group = r.String();
        var topics = r.NullableArray(x => (Name: x.String(), Partitions: x.Array(y => y.Int32())));
        var error = await CheckGroupAsync(c, sp, group, create: false, ct);
        var cursors = error == KafkaError.None
            ? await sp.GetRequiredService<AnchorDb>().StreamCursors.AsNoTracking().Where(x => x.ProjectId == c.ProjectId && x.Group == group).ToListAsync(ct)
            : [];
        topics ??= cursors.GroupBy(x => x.Topic).Select(g => (g.Key, g.Select(x => x.Partition).ToList())).ToList();

        if (v >= 3) w.Int32(0);
        w.Array(topics, (x, t) => x.String(t.Name).Array(t.Partitions, (y, p) =>
        {
            var cursor = cursors.FirstOrDefault(k => k.Topic == t.Name && k.Partition == p);
            y.Int32(p).Int64(cursor?.Committed ?? -1);
            if (v >= 5) y.Int32(-1);
            y.String(cursor?.Metadata ?? "").Int16(v >= 2 ? KafkaError.None : error);
        }));
        if (v >= 2) w.Int16(error);
    }
}
