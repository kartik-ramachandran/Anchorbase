using System.Text.Json;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;
using Npgsql;

namespace Anchorbase.Api.Realtime;

/// <summary>
/// Lets several servers share one PostgreSQL database as one cluster, using LISTEN/NOTIFY. A write tells the others
/// a project changed (sent inside the write's transaction, so it arrives only if the write commits), which wakes their
/// realtime streams, webhook delivery and gold refresh at once instead of at their next poll. Broadcasts and presence
/// changes travel the same way. On SQLite there is only ever one server and the bus is off.
/// </summary>
public sealed class ClusterBus(IConfiguration config, IOptions<AnchorOptions> options, ChangeNotifier notifier, ILogger<ClusterBus> log)
    : BackgroundService
{
    public const string ChannelName = "anchorbase_cluster";

    /// <summary>k: c (a project changed), s (new messages on a stream, the topic in the channel), b (broadcast) or p (presence). o: the server that sent it.</summary>
    public sealed record Message(string Kind, string Project, string Origin, string? Channel = null, string? Data = null);

    private readonly string? _connectionString = config.GetConnectionString("Anchorbase") is { } cs && AnchorDb.IsPostgres(cs) ? cs : null;
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool Enabled => _connectionString is not null;
    public string InstanceId => options.Value.InstanceId;

    /// <summary>Completes once this server listens to the others (at once when the bus is off).</summary>
    public Task Ready => Enabled ? _ready.Task : Task.CompletedTask;

    /// <summary>Broadcasts and presence changes from other servers.</summary>
    public event Action<Message>? Received;

    public static string ChangePayload(string projectId, string origin) =>
        JsonSerializer.Serialize(new Message("c", projectId, origin), Json.Web);

    public async Task PublishAsync(Message message)
    {
        if (!Enabled) return;
        var payload = JsonSerializer.Serialize(message, Json.Web);
        try
        {
            await using var conn = new NpgsqlConnection(_connectionString);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("SELECT pg_notify(@c, @p)", conn);
            cmd.Parameters.AddWithValue("c", ChannelName);
            cmd.Parameters.AddWithValue("p", payload);
            await cmd.ExecuteNonQueryAsync();
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException)
        {
            log.LogWarning(e, "Could not tell other servers about a {Kind} message", message.Kind);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        var delay = TimeSpan.FromSeconds(1);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var builder = new NpgsqlConnectionStringBuilder(_connectionString) { KeepAlive = 30, Pooling = false };
                await using var conn = new NpgsqlConnection(builder.ConnectionString);
                await conn.OpenAsync(stoppingToken);
                conn.Notification += (_, e) => Handle(e.Payload);
                await using (var listen = new NpgsqlCommand($"LISTEN {ChannelName}", conn))
                    await listen.ExecuteNonQueryAsync(stoppingToken);

                // Anything may have changed while not listening.
                notifier.NotifyAll();
                _ready.TrySetResult();
                delay = TimeSpan.FromSeconds(1);
                while (!stoppingToken.IsCancellationRequested) await conn.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e)
            {
                log.LogWarning(e, "Lost the connection that listens to other servers; reconnecting in {Delay}", delay);
                try { await Task.Delay(delay, stoppingToken); }
                catch (OperationCanceledException) { return; }
                delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
            }
        }
    }

    private void Handle(string payload)
    {
        Message? message;
        try { message = JsonSerializer.Deserialize<Message>(payload, Json.Web); }
        catch (JsonException) { return; }
        if (message is null || message.Origin == InstanceId) return;

        if (message.Kind == "c") notifier.Notify(message.Project);
        else if (message.Kind == "s" && message.Channel is { } topic) notifier.Notify(Streams.StreamSignals.Key(message.Project, topic), wakeAny: false);
        else
        {
            try { Received?.Invoke(message); }
            catch (Exception e) { log.LogWarning(e, "A message from another server could not be handled"); }
        }
    }
}
