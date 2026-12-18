using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Data;

/// <summary>
/// After startup, every project database is brought up to date in the background, a few at a time: its schema, the
/// vector extension, its directory entries, partitions, and secrets stored before they were encrypted. A database used
/// before its turn is upgraded on the spot (<see cref="ProjectDatabases"/>), so nothing waits for the whole region.
/// </summary>
public sealed class DatabaseMaintenance(IServiceScopeFactory scopes, ProjectDatabases databases, IOptions<AnchorOptions> options, ILogger<DatabaseMaintenance> log) : BackgroundService
{
    public const int Parallelism = 4;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        var connections = (await databases.ConnectionsAsync(stoppingToken)).Where(c => c != databases.Home).ToList();
        if (connections.Count == 0) return;
        var started = DateTime.UtcNow;
        await Parallel.ForEachAsync(connections, new ParallelOptions { MaxDegreeOfParallelism = Parallelism, CancellationToken = stoppingToken }, async (connection, ct) =>
        {
            try
            {
                using var scope = scopes.CreateScope();
                databases.Ready(connection); // The same once-per-server upgrade a request would do.
                await MaintainAsync(connection, databases.Home, scope.ServiceProvider.GetRequiredService<ControlDb>(), options.Value.Region,
                    scope.ServiceProvider.GetRequiredService<SecretBox>(), log, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Upkeep of a project database failed; it is retried at the next start, and upgraded when used");
            }
        });
        log.LogInformation("Brought {Count} project databases up to date in {Seconds:0.0} s", connections.Count, (DateTime.UtcNow - started).TotalSeconds);
    }

    /// <summary>One database's upkeep: the same for the home database at startup and each project's afterwards.</summary>
    public static async Task MaintainAsync(string connection, string home, ControlDb control, string region, SecretBox secrets, ILogger log, CancellationToken ct)
    {
        await using var db = new AnchorDb(ProjectDatabases.Options(connection));
        if (connection != home) await Silver.SilverService.EnsurePgVectorAsync(db, log);

        await Regions.ControlPlane.SyncLocalAsync(db, control, region, ct);
        await Partitions.EnsureAllAsync(db, ct);
        await secrets.EncryptExistingAsync(db, ct);
    }
}
