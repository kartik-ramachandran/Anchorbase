using System.Collections.Concurrent;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Anchorbase.Api.Data;

/// <summary>
/// Which project a request (or a piece of background work) is about. Set before anything opens <see cref="AnchorDb"/>,
/// which then connects to that project's own database; unset, it connects to the region's own (home) database.
/// </summary>
public sealed class ProjectScope
{
    public string? ProjectId { get; set; }
}

/// <summary>
/// Every project's database: finds it, opens it, creates it and drops it. A project's placement (kept in the home
/// database) says where its data lives: in the home database (shared), in a database of its own on the region's server
/// (a SQLite file of its own on SQLite), or on a dedicated server. See docs/design/PROJECT-DATABASES.md.
/// </summary>
public sealed class ProjectDatabases(IConfiguration config, IDataProtectionProvider protection, ILogger<ProjectDatabases> log)
{
    private const string Purpose = "Anchorbase.ProjectDatabase";

    /// <summary>CREATE and DROP DATABASE one at a time on this server: PostgreSQL serialises them anyway, and a queue beats a pile-up.</summary>
    private static readonly SemaphoreSlim Ddl = new(1, 1);
    private static readonly TimeSpan CacheTime = TimeSpan.FromSeconds(30);
    private readonly ConcurrentDictionary<string, (string Connection, DateTime At)> _cache = new(StringComparer.Ordinal);

    /// <summary>The region's own database: placements, and every project that shares it.</summary>
    public string Home => config.GetConnectionString("Anchorbase") ?? "Data Source=anchorbase.db";

    public bool OnPostgres => AnchorDb.IsPostgres(Home);

    public static DbContextOptions<AnchorDb> Options(string connection)
    {
        var o = new DbContextOptionsBuilder<AnchorDb>();
        if (AnchorDb.IsPostgres(connection)) o.UseNpgsql(connection);
        else o.UseSqlite(connection);
        return o.Options;
    }

    public AnchorDb OpenHome() => new(Options(Home));

    /// <summary>A new context on the project's database (the caller disposes it).</summary>
    public AnchorDb Open(string? projectId) => new(Options(ConnectionFor(projectId)));

    public void Forget(string projectId) => _cache.TryRemove(projectId, out _);

    /// <summary>The connection string for the project's data: its own database once it is ready, else the home database.</summary>
    public string ConnectionFor(string? projectId)
    {
        if (string.IsNullOrEmpty(projectId)) return Home;
        if (_cache.TryGetValue(projectId, out var hit) && DateTime.UtcNow - hit.At < CacheTime) return hit.Connection;
        using var home = OpenHome();
        var placement = home.ProjectPlacements.AsNoTracking().SingleOrDefault(p => p.ProjectId == projectId);
        var connection = placement is { Status: "ready" } && placement.Kind != "shared" ? ConnectionFor(placement) : Home;
        _cache[projectId] = (connection, DateTime.UtcNow);
        return connection;
    }

    public string ConnectionFor(ProjectPlacement p)
    {
        if (p.Kind == "shared") return Home;
        if (!OnPostgres) return $"Data Source={p.Database}";
        // A pool per database: kept small, and idle connections closed quickly, so many quiet projects hold few connections.
        var b = new NpgsqlConnectionStringBuilder(Home) { Database = p.Database };
        b.MaxPoolSize = Math.Min(b.MaxPoolSize, 10);
        b.ConnectionIdleLifetime = 20;
        b.ConnectionPruningInterval = 5;
        if (p.Host is not null) b.Host = p.Host;
        if (p.Port is not null) b.Port = p.Port.Value;
        if (p.Username is not null) b.Username = p.Username;
        if (p.PasswordProtected is not null) b.Password = protection.CreateProtector(Purpose).Unprotect(p.PasswordProtected);
        return b.ConnectionString;
    }

    public string Protect(string secret) => protection.CreateProtector(Purpose).Protect(secret);

    /// <summary>The home database, then every project database that is ready: for work that spans projects.</summary>
    public async Task<IReadOnlyList<string>> ConnectionsAsync(CancellationToken ct)
    {
        await using var home = OpenHome();
        var placements = await home.ProjectPlacements.AsNoTracking().Where(p => p.Kind != "shared" && p.Status == "ready").ToListAsync(ct);
        return [Home, .. placements.Select(ConnectionFor).Distinct()];
    }

    /// <summary>Runs <paramref name="work"/> on the home database and on every project database, one after another.</summary>
    public async Task ForEachAsync(Func<AnchorDb, Task> work, CancellationToken ct)
    {
        foreach (var connection in await ConnectionsAsync(ct))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await using var db = new AnchorDb(Options(connection));
                await work(db);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Work on one project database failed; the others go on");
            }
        }
    }

    // ---------------------------------------------------------------- Creating and dropping

    /// <summary>
    /// ab_ and the project id, then a few characters naming the region's own database: two regions (or two installs)
    /// sharing one PostgreSQL server never give a project the same database name.
    /// </summary>
    private string NameFor(string projectId)
    {
        var id = new string(projectId.Replace("prj_", "", StringComparison.Ordinal).ToLowerInvariant().Where(c => c is >= 'a' and <= 'z' or >= '0' and <= '9').ToArray());
        var home = OnPostgres ? new NpgsqlConnectionStringBuilder(Home).Database ?? "" : Home;
        return $"ab_{id}_{Keys.Hash(home)[..6]}";
    }

    /// <summary>The file a project's SQLite database lives in: next to the home file, named after it.</summary>
    private string SqliteFileFor(string projectId)
    {
        var home = new SqliteConnectionStringBuilder(Home).DataSource;
        var dir = Path.GetDirectoryName(Path.GetFullPath(home)) ?? ".";
        return Path.Combine(dir, $"{Path.GetFileNameWithoutExtension(home)}.{NameFor(projectId)}.db");
    }

    /// <summary>
    /// Gives a new project a database of its own on the region's server, with the full schema, and records it. On
    /// PostgreSQL this needs the CREATEDB privilege; without it the project shares the home database (and says so).
    /// </summary>
    public async Task<ProjectPlacement> CreateDatabaseAsync(string projectId, CancellationToken ct)
    {
        var placement = new ProjectPlacement { ProjectId = projectId, Kind = "database", Provider = "local", CreatedAt = Clock.Now(), UpdatedAt = Clock.Now() };
        try
        {
            if (OnPostgres)
            {
                placement.Database = NameFor(projectId);
                await Ddl.WaitAsync(ct);
                try
                {
                await using var conn = new NpgsqlConnection(Home);
                await conn.OpenAsync(ct);
#pragma warning disable CA2100 // The name is made from the project id's letters and digits only, and quoted.
                await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{placement.Database}\"", conn) { CommandTimeout = 300 }) await create.ExecuteNonQueryAsync(ct);
                // Nobody but this server's login (and superusers) connects to it.
                await using (var revoke = new NpgsqlCommand($"REVOKE ALL ON DATABASE \"{placement.Database}\" FROM PUBLIC", conn)) await revoke.ExecuteNonQueryAsync(ct);
#pragma warning restore CA2100
                }
                finally
                {
                    Ddl.Release();
                }
            }
            else
            {
                placement.Database = SqliteFileFor(projectId);
            }
        }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.InsufficientPrivilege)
        {
            log.LogWarning("This server's database login may not create databases (CREATEDB), so project {Project} shares the region's database", projectId);
            placement = new ProjectPlacement { ProjectId = projectId, Kind = "shared", Detail = "The database login may not create databases (CREATEDB).", CreatedAt = Clock.Now(), UpdatedAt = Clock.Now() };
        }

        if (placement.Kind == "database")
        {
            await using var db = new AnchorDb(Options(ConnectionFor(placement)));
            SchemaUpgrader.Upgrade(db, "regional", SchemaUpgrader.Regional);
            if (OnPostgres) await Silver.SilverService.EnsurePgVectorAsync(db, log);
        }

        await using (var home = OpenHome())
        {
            home.ProjectPlacements.Add(placement);
            await home.SaveChangesAsync(ct);
        }

        Forget(projectId);
        return placement;
    }

    /// <summary>Drops a project's own database (after its data is gone) and its placement.</summary>
    public async Task DropAsync(string projectId, CancellationToken ct)
    {
        await using var home = OpenHome();
        var placement = await home.ProjectPlacements.SingleOrDefaultAsync(p => p.ProjectId == projectId, ct);
        if (placement is null) return;
        Forget(projectId);
        if (placement is { Kind: "database" })
        {
            if (OnPostgres)
            {
                await using (var pooled = new NpgsqlConnection(ConnectionFor(placement))) NpgsqlConnection.ClearPool(pooled);
                await Ddl.WaitAsync(ct);
                try
                {
                    await using var conn = new NpgsqlConnection(Home);
                    await conn.OpenAsync(ct);
#pragma warning disable CA2100
                    await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{placement.Database}\" WITH (FORCE)", conn) { CommandTimeout = 300 };
#pragma warning restore CA2100
                    await drop.ExecuteNonQueryAsync(ct);
                }
                finally
                {
                    Ddl.Release();
                }
            }
            else
            {
                SqliteConnection.ClearAllPools();
                foreach (var suffix in new[] { "", "-wal", "-shm" })
                {
                    try { File.Delete(placement.Database + suffix); }
                    catch (IOException e) { log.LogWarning(e, "Could not delete {File}", placement.Database + suffix); }
                }
            }
        }

        home.ProjectPlacements.Remove(placement);
        await home.SaveChangesAsync(ct);
    }
}

public static class ProjectScopes
{
    /// <summary>A DI scope whose <see cref="AnchorDb"/> (and everything built on it) is the project's own database.</summary>
    public static IServiceScope CreateProjectScope(this IServiceScopeFactory scopes, string? projectId)
    {
        var scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<ProjectScope>().ProjectId = projectId;
        return scope;
    }
}
