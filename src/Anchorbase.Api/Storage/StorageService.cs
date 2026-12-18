using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Storage;

public sealed record BucketDto(string Name, bool Public, long MaxBytes, IReadOnlyList<string> AllowedTypes, DateTime CreatedAt, int? Files = null, long? Bytes = null)
{
    public static BucketDto From(Bucket b, int? files = null, long? bytes = null) => new(
        b.Name, b.Public, b.MaxBytes,
        (b.AllowedTypes ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
        b.CreatedAt, files, bytes);
}

public sealed record FileDto(string Bucket, string Path, long Size, string ContentType, string Sha256, long Version, DateTime UpdatedAt, string UpdatedBy)
{
    public static FileDto From(StoredFile f) => new(f.Bucket, f.Path, f.Size, f.ContentType, f.Sha256, f.Version, f.UpdatedAt, f.UpdatedBy);
}

/// <summary>
/// File storage. Files live in this region's blob store (disk or Azure Blob), and every upload and delete
/// is written to the audit log with the file's SHA-256. Agents need a grant on "bucket:&lt;name&gt;".
/// </summary>
public sealed partial class StorageService(AnchorDb db, ProjectWriter writer, IOptions<AnchorOptions> options, IBlobStore blobs, Services.QuotaService? quotas = null)
{
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,62}$")]
    private static partial Regex BucketName();

    [GeneratedRegex(@"^[A-Za-z0-9._\- ()]+$")]
    private static partial Regex PathSegment();

    public static string GrantName(string bucket) => $"bucket:{bucket}";

    // ---------------------------------------------------------------- Buckets

    public async Task<IReadOnlyList<BucketDto>> ListBucketsAsync(Principal principal, string projectId, CancellationToken ct)
    {
        var buckets = await db.Buckets.AsNoTracking().Where(b => b.ProjectId == projectId).OrderBy(b => b.Name).ToListAsync(ct);
        var stats = await db.Files.AsNoTracking().Where(f => f.ProjectId == projectId)
            .GroupBy(f => f.Bucket).Select(g => new { g.Key, Count = g.Count(), Bytes = g.Sum(f => f.Size) })
            .ToDictionaryAsync(x => x.Key, ct);
        return buckets.Where(b => b.Public || principal.CanRead(GrantName(b.Name)))
            .Select(b => stats.TryGetValue(b.Name, out var s) ? BucketDto.From(b, s.Count, s.Bytes) : BucketDto.From(b, 0, 0))
            .ToList();
    }

    public Task<BucketDto> CreateBucketAsync(
        Principal owner, string projectId, string name, bool isPublic, long? maxBytes, IReadOnlyList<string>? allowedTypes, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only an owner can create buckets.");
        name = name?.Trim().ToLowerInvariant() ?? "";
        if (!BucketName().IsMatch(name))
            throw new ApiError(422, "invalid", "Bucket names are 2 to 63 lowercase letters, digits and dashes.");
        if (maxBytes is < 1 or > 5L * 1024 * 1024 * 1024)
            throw new ApiError(422, "invalid", "maxBytes must be between 1 byte and 5 GB.");

        return writer.WriteAsync(projectId, async scope =>
        {
            if (await scope.Db.Buckets.AnyAsync(b => b.ProjectId == projectId && b.Name == name, ct))
                throw new ApiError(409, "exists", $"A bucket named '{name}' already exists.");
            var bucket = new Bucket
            {
                ProjectId = projectId,
                Name = name,
                Public = isPublic,
                MaxBytes = maxBytes ?? 50L * 1024 * 1024,
                AllowedTypes = allowedTypes is { Count: > 0 } ? string.Join(',', allowedTypes.Select(t => t.Trim().ToLowerInvariant())) : null,
                CreatedAt = Clock.Now(),
            };
            scope.Db.Buckets.Add(bucket);
            scope.Audit(owner.Actor, "bucket.created", GrantName(name), detail: isPublic ? "public" : "private");
            return BucketDto.From(bucket, 0, 0);
        }, ct);
    }

    public Task<BucketDto> DeleteBucketAsync(Principal owner, string projectId, string name, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only an owner can delete buckets.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var bucket = await scope.Db.Buckets.SingleOrDefaultAsync(b => b.ProjectId == projectId && b.Name == name, ct)
                         ?? throw new ApiError(404, "not_found", $"No bucket '{name}'.");
            if (await scope.Db.Files.AnyAsync(f => f.ProjectId == projectId && f.Bucket == name, ct))
                throw new ApiError(409, "not_empty", "Delete the bucket's files first.");
            scope.Db.Buckets.Remove(bucket);
            scope.Audit(owner.Actor, "bucket.deleted", GrantName(name));
            return BucketDto.From(bucket);
        }, ct);
    }

    // ---------------------------------------------------------------- Files

    public async Task<IReadOnlyList<FileDto>> ListFilesAsync(Principal? principal, string projectId, string bucket, string? prefix, CancellationToken ct)
    {
        var b = await RequireBucketAsync(projectId, bucket, ct);
        if (!b.Public && principal?.CanRead(GrantName(bucket)) != true)
            throw new ApiError(403, "forbidden", $"This key may not read bucket '{bucket}'.");
        // An app user held to their own folder lists only it.
        if (!b.Public && principal is not null && Auth.AppRules.OwnFolder(principal, bucket, writing: false) is { } own)
        {
            if (!string.IsNullOrEmpty(prefix) && !prefix.StartsWith(own, StringComparison.Ordinal)) return [];
            if (string.IsNullOrEmpty(prefix)) prefix = own;
        }

        var q = db.Files.AsNoTracking().Where(f => f.ProjectId == projectId && f.Bucket == bucket);
        if (!string.IsNullOrEmpty(prefix)) q = q.Where(f => f.Path.StartsWith(prefix));
        return (await q.OrderBy(f => f.Path).Take(1000).ToListAsync(ct)).Select(FileDto.From).ToList();
    }

    public async Task<FileDto> UploadAsync(
        Principal principal, string projectId, string bucket, string path, string? contentType, Stream body, CancellationToken ct)
    {
        path = CheckPath(path);
        var b = await RequireBucketAsync(projectId, bucket, ct);
        var grant = GrantName(bucket);
        if (!principal.CanDo(grant, "create"))
            throw new ApiError(403, "forbidden", $"This key may not upload to '{bucket}'. It needs a write grant on '{grant}'.");
        if (Auth.AppRules.OwnFolder(principal, bucket, writing: true) is { } own && !path.StartsWith(own, StringComparison.Ordinal))
            throw new ApiError(403, "forbidden", $"Upload into your own folder: {own}…");
        if (principal.NeedsApproval(grant))
            throw new ApiError(403, "approval_not_supported",
                $"File uploads cannot wait for approval yet. Give this key a grant on '{grant}' with requireApproval false, or upload as the owner.");

        contentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Split(';')[0].Trim().ToLowerInvariant();
        var allowed = BucketDto.From(b).AllowedTypes;
        if (allowed.Count > 0 && !allowed.Any(a => a == contentType || (a.EndsWith("/*") && contentType.StartsWith(a[..^1]))))
            throw new ApiError(415, "type_not_allowed", $"Bucket '{bucket}' accepts {string.Join(", ", allowed)}, not {contentType}.");

        // Stream to a new blob, hashing as we go, and refuse it the moment it passes the bucket's limit.
        var blobName = Guid.NewGuid().ToString("N");
        var blobKey = BlobKey(projectId, blobName);
        long size;
        string sha;
        ApiError TooLarge() => new(413, "too_large", $"Bucket '{bucket}' takes files up to {b.MaxBytes:N0} bytes.");
        await using (var hashing = new HashingStream(body, b.MaxBytes, TooLarge))
        {
            try
            {
                await blobs.WriteAsync(blobKey, hashing, contentType, ct);
            }
            catch (Exception e)
            {
                await blobs.DeleteAsync(blobKey, CancellationToken.None);
                if (e is not ApiError && hashing.BytesRead > b.MaxBytes) throw TooLarge(); // The store wrapped our refusal.
                throw;
            }

            size = hashing.BytesRead;
            sha = hashing.Sha256;
        }

        string? oldBlob = null;
        FileDto saved;
        try
        {
            saved = await writer.WriteAsync(projectId, async scope =>
            {
                var existing = await scope.Db.Files.SingleOrDefaultAsync(
                    f => f.ProjectId == projectId && f.Bucket == bucket && f.Path == path, ct);
                var before = existing is null ? null : Describe(existing);
                if (quotas is not null && size > (existing?.Size ?? 0))
                    await quotas.CheckStorageAsync(scope.Db, projectId, size - (existing?.Size ?? 0), ct);
                if (existing is null)
                {
                    existing = new StoredFile { ProjectId = projectId, Bucket = bucket, Path = path };
                    scope.Db.Files.Add(existing);
                }

                oldBlob = existing.BlobName is { Length: > 0 } ob ? ob : null;
                existing.BlobName = blobName;
                existing.Size = size;
                existing.ContentType = contentType;
                existing.Sha256 = sha;
                existing.Version += 1;
                existing.UpdatedAt = Clock.Now();
                existing.UpdatedBy = principal.Name;
                scope.Audit(principal.Actor, "file.uploaded", grant, path, before, Describe(existing));
                return FileDto.From(existing);
            }, ct);
        }
        catch
        {
            await blobs.DeleteAsync(blobKey, CancellationToken.None);
            throw;
        }

        if (oldBlob is not null) await blobs.DeleteAsync(BlobKey(projectId, oldBlob), CancellationToken.None);
        return saved;
    }

    public async Task<FileDto> DeleteFileAsync(Principal principal, string projectId, string bucket, string path, CancellationToken ct)
    {
        path = CheckPath(path);
        await RequireBucketAsync(projectId, bucket, ct);
        var grant = GrantName(bucket);
        if (!principal.CanDo(grant, "delete"))
            throw new ApiError(403, "forbidden", $"This key may not delete from '{bucket}'.");
        if (Auth.AppRules.OwnFolder(principal, bucket, writing: true) is { } own && !path.StartsWith(own, StringComparison.Ordinal))
            throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
        if (principal.NeedsApproval(grant))
            throw new ApiError(403, "approval_not_supported", "File deletes cannot wait for approval yet.");

        string? blob = null;
        var deleted = await writer.WriteAsync(projectId, async scope =>
        {
            var f = await scope.Db.Files.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Bucket == bucket && x.Path == path, ct)
                    ?? throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
            blob = f.BlobName;
            scope.Db.Files.Remove(f);
            scope.Audit(principal.Actor, "file.deleted", grant, path, before: Describe(f));
            return FileDto.From(f);
        }, ct);
        if (blob is not null) await blobs.DeleteAsync(BlobKey(projectId, blob), CancellationToken.None);
        return deleted;
    }

    /// <summary>Opens a file for download, checking the key (or the bucket being public).</summary>
    public async Task<(StoredFile File, Stream Content)> OpenAsync(
        Principal? principal, string projectId, string bucket, string path, bool trusted, CancellationToken ct)
    {
        path = CheckPath(path);
        var b = await RequireBucketAsync(projectId, bucket, ct);
        if (!trusted && !b.Public && principal?.CanRead(GrantName(bucket)) != true)
            throw new ApiError(403, "forbidden", $"This key may not read bucket '{bucket}'.");
        if (!trusted && !b.Public && principal is not null && Auth.AppRules.OwnFolder(principal, bucket, writing: false) is { } own && !path.StartsWith(own, StringComparison.Ordinal))
            throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
        var f = await db.Files.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Bucket == bucket && x.Path == path, ct)
                ?? throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
        var stream = await blobs.OpenReadAsync(BlobKey(projectId, f.BlobName), ct);
        return (f, stream);
    }

    // ---------------------------------------------------------------- Signed links

    public async Task<(string Url, DateTime ExpiresAt)> SignAsync(
        Principal principal, string projectId, string bucket, string path, int expiresInSeconds, CancellationToken ct)
    {
        path = CheckPath(path);
        await RequireBucketAsync(projectId, bucket, ct);
        if (!principal.CanRead(GrantName(bucket)))
            throw new ApiError(403, "forbidden", $"This key may not read bucket '{bucket}'.");
        if (Auth.AppRules.OwnFolder(principal, bucket, writing: false) is { } own && !path.StartsWith(own, StringComparison.Ordinal))
            throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
        if (!await db.Files.AnyAsync(f => f.ProjectId == projectId && f.Bucket == bucket && f.Path == path, ct))
            throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");

        var seconds = Math.Clamp(expiresInSeconds, 10, 7 * 24 * 3600);
        var exp = DateTimeOffset.UtcNow.AddSeconds(seconds).ToUnixTimeSeconds();
        var sig = Signature(projectId, bucket, path, exp);
        var url = $"/storage/v1/signed/{projectId}/{bucket}/{EncodePath(path)}?exp={exp}&sig={sig}";
        return (url, DateTimeOffset.FromUnixTimeSeconds(exp).UtcDateTime);
    }

    public bool VerifySignature(string projectId, string bucket, string path, long exp, string sig)
    {
        if (DateTimeOffset.UtcNow.ToUnixTimeSeconds() > exp) return false;
        var expected = Encoding.ASCII.GetBytes(Signature(projectId, bucket, path, exp));
        return CryptographicOperations.FixedTimeEquals(expected, Encoding.ASCII.GetBytes(sig ?? ""));
    }

    private string Signature(string projectId, string bucket, string path, long exp)
    {
        var key = options.Value.SigningKey;
        if (string.IsNullOrEmpty(key))
            throw new ApiError(501, "signing_not_configured", "Set Anchorbase:SigningKey to hand out signed links.");
        var data = Encoding.UTF8.GetBytes($"{projectId}\n{bucket}\n{path}\n{exp.ToString(CultureInfo.InvariantCulture)}");
        return Base64Url.EncodeToString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(key), data));
    }

    // ---------------------------------------------------------------- Helpers

    private async Task<Bucket> RequireBucketAsync(string projectId, string bucket, CancellationToken ct) =>
        await db.Buckets.AsNoTracking().SingleOrDefaultAsync(b => b.ProjectId == projectId && b.Name == bucket, ct)
        ?? throw new ApiError(404, "not_found", $"No bucket '{bucket}'.");

    /// <summary>Paths are relative, use plain characters and never climb out with "..".</summary>
    public static string CheckPath(string path)
    {
        path = Uri.UnescapeDataString(path ?? "").Replace('\\', '/').Trim('/');
        var segments = path.Split('/');
        if (path.Length is 0 or > 512 || segments.Any(s => s is "" or "." or ".." || !PathSegment().IsMatch(s)))
            throw new ApiError(422, "invalid_path",
                "File paths are up to 512 characters of letters, digits, spaces and . _ - ( ), separated by /.");
        return path;
    }

    private static string EncodePath(string path) => string.Join('/', path.Split('/').Select(Uri.EscapeDataString));

    /// <summary>Where a project's file blob is kept: the same layout on disk as before blob stores existed.</summary>
    public static string BlobKey(string projectId, string blobName) => $"{projectId}/{blobName}";

    private static string Describe(StoredFile f) =>
        JsonSerializer.Serialize(new { size = f.Size, contentType = f.ContentType, sha256 = f.Sha256, version = f.Version }, Json.Web);

}
