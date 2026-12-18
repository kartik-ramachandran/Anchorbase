using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Regions;
using Anchorbase.Api.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Services;

/// <summary>A backup, as its manifest and its last check describe it.</summary>
public sealed record BackupDto(
    string Key, string ProjectId, long Seq, string Head, long Bytes, string Sha256, DateTime CreatedAt, string CreatedBy,
    DateTime? VerifiedAt, bool? Valid, string? Problem);

/// <summary>Where backups go: one store per server, made once.</summary>
public sealed class BackupStore(IOptions<AnchorOptions> options, IBlobStore region)
{
    private readonly Lazy<IBlobStore?> _store = new(() => BlobStores.Make(options.Value.Backups.Store, options.Value.Backups.Blobs, options.Value.Backups.Folder, region, "Anchorbase:Backups"));

    public IBlobStore Store => _store.Value ?? throw new ApiError(409, "backups_off", "Backups are off here (Anchorbase:Backups:Store is none).");

    public bool On => _store.Value is not null;
}

/// <summary>
/// Backups of a project: everything a region move carries (rows, the audit log, settings, keys, app users, files,
/// streams), as one gzipped file and a manifest, taken under the project's write lock so it is one consistent moment.
/// Each backup is checked by reading it back from where it was stored: its SHA-256, its audit chain end to end, and
/// every row against the last change the log records for it. Restoring brings a lost project back under its own id
/// (its chain names it), and adds a "restored" entry to the same chain.
/// </summary>
public sealed class BackupService(IServiceScopeFactory scopes, ProjectDatabases databases, BackupStore store, IOptions<AnchorOptions> options)
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    private static string Prefix(string projectId) => $"backups/{projectId}/";

    public async Task<BackupDto> CreateAsync(string projectId, string by, CancellationToken ct)
    {
        ProjectBundle bundle;
        using (var scope = scopes.CreateProjectScope(projectId))
        {
            var mover = scope.ServiceProvider.GetRequiredService<RegionMover>();
            // Under the write lock: nothing changes while it is read.
            bundle = await scope.ServiceProvider.GetRequiredService<ProjectWriter>().WriteAsync(projectId, async w =>
            {
                var b = await mover.BundleAsync(w.Db, w.Project, ct);
                var p = w.Project;
                b.Project = new Project
                {
                    Id = p.Id, Name = p.Name, Region = p.Region, CreatedAt = p.CreatedAt, LastSeq = p.LastSeq, LastAuditHash = p.LastAuditHash,
                    OrganizationId = p.OrganizationId, BranchOf = p.BranchOf, BranchName = p.BranchName,
                };
                return b;
            }, ct);
        }

        byte[] packed;
        using (var buffer = new MemoryStream())
        {
            await using (var gz = new GZipStream(buffer, CompressionLevel.SmallestSize, leaveOpen: true))
                await JsonSerializer.SerializeAsync(gz, bundle, Wire, ct);
            packed = buffer.ToArray();
        }

        var at = Clock.Now();
        var key = $"{Prefix(projectId)}{at:yyyyMMdd'T'HHmmss'Z'}-{bundle.Project.LastSeq:D12}";
        var manifest = new BackupDto(key, projectId, bundle.Project.LastSeq, bundle.Project.LastAuditHash, packed.Length,
            Convert.ToHexStringLower(SHA256.HashData(packed)), at, by, null, null, null);
        using (var content = new MemoryStream(packed)) await store.Store.WriteAsync(key + ".json.gz", content, "application/gzip", ct);
        await WriteJsonAsync(key + ".manifest.json", manifest, ct);

        var checkedOne = await VerifyAsync(projectId, key, ct);
        await PruneAsync(projectId, ct);
        return checkedOne;
    }

    public async Task<IReadOnlyList<BackupDto>> ListAsync(string projectId, CancellationToken ct)
    {
        var list = new List<BackupDto>();
        var names = new List<string>();
        await foreach (var name in store.Store.ListAsync(Prefix(projectId), ct)) names.Add(name);
        foreach (var name in names.Where(n => n.EndsWith(".manifest.json", StringComparison.Ordinal)))
        {
            var manifest = await ReadJsonAsync<BackupDto>(name, ct);
            if (manifest is null) continue;
            var check = names.Contains(manifest.Key + ".verified.json") ? await ReadJsonAsync<JsonObject>(manifest.Key + ".verified.json", ct) : null;
            list.Add(check is null ? manifest : manifest with
            {
                VerifiedAt = check["verifiedAt"]?.GetValue<DateTime>(), Valid = check["valid"]?.GetValue<bool>(), Problem = check["problem"]?.GetValue<string>(),
            });
        }

        return list.OrderByDescending(b => b.CreatedAt).ToList();
    }

    /// <summary>Reads a backup back from its store and checks it whole. The result is kept beside it.</summary>
    public async Task<BackupDto> VerifyAsync(string projectId, string key, CancellationToken ct)
    {
        var manifest = await ManifestAsync(projectId, key, ct);
        string? problem = null;
        try
        {
            // The bytes first: a damaged file is caught by its hash before anything tries to read it.
            var bytes = await ReadBytesAsync(key, ct);
            problem = Convert.ToHexStringLower(SHA256.HashData(bytes)) != manifest.Sha256
                ? "The file does not match the SHA-256 it was stored with."
                : Check(await UnpackAsync(bytes, ct));
        }
        catch (Exception e) when (e is IOException or InvalidDataException or JsonException)
        {
            problem = $"It could not be read: {e.Message}";
        }

        var verifiedAt = Clock.Now();
        await WriteJsonAsync(key + ".verified.json", new { verifiedAt, valid = problem is null, problem }, ct);
        return manifest with { VerifiedAt = verifiedAt, Valid = problem is null, Problem = problem };
    }

    /// <summary>What is wrong with a backup's contents, or null: the chain end to end, and each row against its last change.</summary>
    private static string? Check(ProjectBundle b)
    {
        var chain = AuditChain.Verify(b.Audit.OrderBy(e => e.Seq), b.Project);
        if (!chain.Valid) return $"Audit chain: {chain.Problem}";
        var last = b.Audit.Where(e => e.Action is "record.created" or "record.updated" or "record.deleted" or "record.erased" && e.RecordId is not null)
            .GroupBy(e => (e.Collection, e.RecordId)).ToDictionary(g => g.Key, g => g.MaxBy(e => e.Seq)!);
        foreach (var r in b.Records)
        {
            // Rows of renamed or dropped tables, or rewritten by field changes, are left to the full audit check.
            if (!last.TryGetValue((r.Collection, r.Id), out var e) || e.ErasedAt is not null || e.Action == "record.erased") continue;
            var logged = e.Action == "record.deleted" ? null : JsonNode.Parse(e.AfterJson ?? "null");
            var stored = r.Deleted ? null : JsonNode.Parse(r.DataJson ?? "null");
            if (r.Seq == e.Seq && !JsonNode.DeepEquals(logged, stored)) return $"Row {r.Collection}/{r.Id} does not match its last change (entry {e.Seq}).";
        }

        return null;
    }

    /// <summary>
    /// Brings a project back from a backup, under its own id: it must not exist here now (deleted, or lost with a
    /// database). Its audit chain is checked again on the way in, and a "restored" entry is added to it.
    /// </summary>
    public async Task<(long Entries, string Head)> RestoreAsync(Security.Principal admin, string projectId, string key, CancellationToken ct)
    {
        if (admin.Kind != Security.PrincipalKind.Admin) throw new ApiError(403, "forbidden", "Restoring a project needs the platform admin key.");
        await ManifestAsync(projectId, key, ct);
        await using (var home = databases.OpenHome())
        {
            if (await home.ProjectPlacements.AnyAsync(x => x.ProjectId == projectId, ct) || await home.Projects.AnyAsync(x => x.Id == projectId && x.MovedAt == null, ct))
                throw new ApiError(409, "exists", $"Project {projectId} is here. Restore a copy of it as of a moment instead, or delete it first.");
        }

        var (bundle, _) = await ReadBundleAsync(key, ct);
        if (bundle.Project.Id != projectId) throw new ApiError(422, "invalid", "That backup is of another project.");
        await databases.CreateDatabaseAsync(projectId, ct);
        using var scope = scopes.CreateProjectScope(projectId);
        return await scope.ServiceProvider.GetRequiredService<RegionMover>().ReceiveAsync(bundle, ct, "project.restored", $"from backup {key}, chain checked");
    }

    private async Task PruneAsync(string projectId, CancellationToken ct)
    {
        var all = await ListAsync(projectId, ct);
        var cutoff = Clock.Now().AddDays(-Math.Max(1, options.Value.Backups.KeepDays));
        foreach (var old in all.Skip(1).Where(b => b.CreatedAt < cutoff))
            foreach (var suffix in new[] { ".json.gz", ".manifest.json", ".verified.json" })
                await store.Store.DeleteAsync(old.Key + suffix, ct);
    }

    private async Task<BackupDto> ManifestAsync(string projectId, string key, CancellationToken ct)
    {
        if (!key.StartsWith(Prefix(projectId), StringComparison.Ordinal) || key.Contains("..", StringComparison.Ordinal))
            throw new ApiError(404, "not_found", "No such backup of this project.");
        return await ReadJsonAsync<BackupDto>(key + ".manifest.json", ct) ?? throw new ApiError(404, "not_found", "No such backup of this project.");
    }

    private async Task<(ProjectBundle Bundle, string Sha256)> ReadBundleAsync(string key, CancellationToken ct)
    {
        var bytes = await ReadBytesAsync(key, ct);
        return (await UnpackAsync(bytes, ct), Convert.ToHexStringLower(SHA256.HashData(bytes)));
    }

    private async Task<byte[]> ReadBytesAsync(string key, CancellationToken ct)
    {
        await using var stream = await store.Store.OpenReadAsync(key + ".json.gz", ct);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private static async Task<ProjectBundle> UnpackAsync(byte[] bytes, CancellationToken ct)
    {
        await using var gz = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
        return await JsonSerializer.DeserializeAsync<ProjectBundle>(gz, Wire, ct) ?? throw new InvalidDataException("Empty backup.");
    }

    private async Task WriteJsonAsync(string name, object value, CancellationToken ct)
    {
        using var content = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(value, Wire));
        await store.Store.WriteAsync(name, content, "application/json", ct);
    }

    private async Task<T?> ReadJsonAsync<T>(string name, CancellationToken ct)
    {
        try
        {
            await using var s = await store.Store.OpenReadAsync(name, ct);
            return await JsonSerializer.DeserializeAsync<T>(s, Wire, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return default; // Missing (each store says so its own way) or unreadable.
        }
    }
}
