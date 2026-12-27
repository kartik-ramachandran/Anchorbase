using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

/// <summary>A file, or (with <see cref="Proposal"/>) an upload or delete waiting for a person's approval.</summary>
public sealed record FileDto(string Bucket, string Path, long Size, string ContentType, string Sha256, long Version, DateTime UpdatedAt, string UpdatedBy,
    Services.ProposalDto? Proposal = null)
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

    /// <summary>
    /// Uploads a file in one request. <paramref name="upsert"/> false refuses to replace a file that is already there.
    /// </summary>
    public async Task<FileDto> UploadAsync(
        Principal principal, string projectId, string bucket, string path, string? contentType, Stream body, CancellationToken ct,
        bool upsert = true, string? reason = null)
    {
        var target = await CheckUploadAsync(principal, projectId, bucket, path, contentType, size: null, upsert, ct);

        // Stream to a new blob, hashing as we go, and refuse it the moment it passes the bucket's limit.
        var blobName = Guid.NewGuid().ToString("N");
        var blobKey = BlobKey(projectId, blobName);
        long size;
        string sha;
        await using (var hashing = new HashingStream(body, target.Bucket.MaxBytes, () => TooLarge(target.Bucket)))
        {
            try
            {
                await blobs.WriteAsync(blobKey, hashing, target.ContentType, ct);
            }
            catch (Exception e)
            {
                await blobs.DeleteAsync(blobKey, CancellationToken.None);
                if (e is not ApiError && hashing.BytesRead > target.Bucket.MaxBytes) throw TooLarge(target.Bucket); // The store wrapped our refusal.
                throw;
            }

            size = hashing.BytesRead;
            sha = hashing.Sha256;
        }

        return await CommitAsync(principal, projectId, target, new StoredBlob(blobName, size, sha), upsert, cacheControl: null, detail: null, ct, reason);
    }

    /// <summary>Where an upload may go and as what, once every rule for it has passed.</summary>
    public sealed record UploadTarget(Bucket Bucket, string Path, string ContentType);

    /// <summary>A blob already written to the store, waiting to become a file's content.</summary>
    public sealed record StoredBlob(string Name, long Size, string Sha256);

    /// <summary>
    /// The rules every upload meets before any bytes are kept: the key's grant on the bucket (and no approval needed),
    /// an app user's own folder, the bucket's types and size limit, and, when the size is known, the storage quota. With
    /// <paramref name="upsert"/> false, a file already at the path is refused.
    /// </summary>
    public async Task<UploadTarget> CheckUploadAsync(
        Principal principal, string projectId, string bucket, string path, string? contentType, long? size, bool upsert, CancellationToken ct)
    {
        path = CheckPath(path);
        var b = await RequireBucketAsync(projectId, bucket, ct);
        var grant = GrantName(bucket);
        if (!principal.CanDo(grant, "create"))
            throw new ApiError(403, "forbidden", $"This key may not upload to '{bucket}'. It needs a write grant on '{grant}'.");
        if (Auth.AppRules.OwnFolder(principal, bucket, writing: true) is { } own && !path.StartsWith(own, StringComparison.Ordinal))
            throw new ApiError(403, "forbidden", $"Upload into your own folder: {own}…");

        contentType = string.IsNullOrWhiteSpace(contentType) ? "application/octet-stream" : contentType.Split(';')[0].Trim().ToLowerInvariant();
        var allowed = BucketDto.From(b).AllowedTypes;
        if (allowed.Count > 0 && !allowed.Any(a => a == contentType || (a.EndsWith("/*") && contentType.StartsWith(a[..^1]))))
            throw new ApiError(415, "type_not_allowed", $"Bucket '{bucket}' accepts {string.Join(", ", allowed)}, not {contentType}.");
        if (size > b.MaxBytes) throw TooLarge(b);

        if (!upsert || size is not null)
        {
            var existing = await db.Files.AsNoTracking().Where(f => f.ProjectId == projectId && f.Bucket == bucket && f.Path == path)
                .Select(f => (long?)f.Size).FirstOrDefaultAsync(ct);
            if (!upsert && existing is not null) throw Exists(bucket, path);
            if (quotas is not null && size is { } n && n > (existing ?? 0))
                await quotas.CheckStorageAsync(db, projectId, n - (existing ?? 0), ct);
        }

        return new UploadTarget(b, path, contentType);
    }

    /// <summary>
    /// Makes a blob already in the store the file's new content, in one audited write: the quota is checked inside it,
    /// the version goes up, and the old blob and its transformed images are deleted afterwards. On failure the new blob
    /// is deleted.
    /// </summary>
    public async Task<FileDto> CommitAsync(
        Principal principal, string projectId, UploadTarget target, StoredBlob blob, bool upsert, string? cacheControl, string? detail, CancellationToken ct,
        string? reason = null)
    {
        // An upload that needs approval waits, kept apart, until a person lets it through; nothing is visible before.
        if (principal.NeedsApproval(GrantName(target.Bucket.Name)))
            return await HoldAsync(principal, projectId, "upload", target.Bucket.Name, target.Path,
                new JsonObject
                {
                    ["blob"] = blob.Name, ["size"] = blob.Size, ["sha256"] = blob.Sha256, ["contentType"] = target.ContentType,
                    ["cacheControl"] = cacheControl, ["upsert"] = upsert, ["via"] = detail,
                }, reason, ct, blob.Name);
        return await CommitApprovedAsync(principal, projectId, target, blob, upsert, cacheControl, detail, ct);
    }

    private async Task<FileDto> CommitApprovedAsync(
        Principal principal, string projectId, UploadTarget target, StoredBlob blob, bool upsert, string? cacheControl, string? detail, CancellationToken ct)
    {
        var (bucket, path) = (target.Bucket.Name, target.Path);
        var grant = GrantName(bucket);
        string? oldBlob = null;
        FileDto saved;
        try
        {
            saved = await writer.WriteAsync(projectId, async scope =>
            {
                var existing = await scope.Db.Files.SingleOrDefaultAsync(
                    f => f.ProjectId == projectId && f.Bucket == bucket && f.Path == path, ct);
                if (!upsert && existing is not null) throw Exists(bucket, path);
                var before = existing is null ? null : Describe(existing);
                if (quotas is not null && blob.Size > (existing?.Size ?? 0))
                    await quotas.CheckStorageAsync(scope.Db, projectId, blob.Size - (existing?.Size ?? 0), ct);
                if (existing is null)
                {
                    existing = new StoredFile { ProjectId = projectId, Bucket = bucket, Path = path };
                    scope.Db.Files.Add(existing);
                }

                oldBlob = existing.BlobName is { Length: > 0 } ob ? ob : null;
                existing.BlobName = blob.Name;
                existing.Size = blob.Size;
                existing.ContentType = target.ContentType;
                existing.Sha256 = blob.Sha256;
                existing.CacheControl = cacheControl;
                existing.Version += 1;
                existing.UpdatedAt = Clock.Now();
                existing.UpdatedBy = principal.Name;
                scope.Audit(principal.Actor, "file.uploaded", grant, path, before, Describe(existing), detail);
                return FileDto.From(existing);
            }, ct);
        }
        catch
        {
            await blobs.DeleteAsync(BlobKey(projectId, blob.Name), CancellationToken.None);
            throw;
        }

        if (oldBlob is not null) await ForgetBlobAsync(projectId, oldBlob);
        return saved;
    }

    // ---------------------------------------------------------------- Uploads and deletes that wait for approval

    /// <summary>Holds an agent's upload or delete as a proposal, with the new content (if any) kept but not yet a file.</summary>
    private async Task<FileDto> HoldAsync(
        Principal who, string projectId, string operation, string bucket, string path, JsonObject data, string? reason, CancellationToken ct, string? blobName = null)
    {
        try
        {
            var proposal = await writer.WriteAsync(projectId, async scope =>
            {
                var gov = await scope.GovernanceAsync(ct);
                var p = new Proposal
                {
                    Id = Ids.New("chg"), ProjectId = projectId, Collection = GrantName(bucket), RecordId = path, Operation = operation,
                    DataJson = data.ToJsonString(), Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(),
                    ProposedBy = who.KeyId, ProposedByName = who.Name, Status = ProposalStatus.Pending, CreatedAt = Clock.Now(), RequiredApprovals = 1,
                    ExpiresAt = gov is { ProposalLifetimeHours: > 0 } ? Clock.Now().AddHours(gov.ProposalLifetimeHours) : null,
                };
                scope.Db.Proposals.Add(p);
                scope.Audit(who.Actor, "proposal.created", p.Collection, path, after: p.DataJson,
                    detail: $"{p.Id}: {(operation == "upload" ? "upload" : "delete")} {path}" + (p.Reason is null ? "" : $" ({p.Reason})"));
                return Services.ProposalDto.From(p);
            }, ct);
            var size = data["size"]?.GetValue<long>() ?? 0;
            return new FileDto(bucket, path, size, data["contentType"]?.GetValue<string>() ?? "", data["sha256"]?.GetValue<string>() ?? "", 0, Clock.Now(), who.Name, proposal);
        }
        catch
        {
            if (blobName is not null) await blobs.DeleteAsync(BlobKey(projectId, blobName), CancellationToken.None);
            throw;
        }
    }

    /// <summary>A held upload's content, for the person deciding it to look at first.</summary>
    public async Task<(Stream Content, string ContentType, string Path)> HeldContentAsync(Principal approver, string projectId, string proposalId, CancellationToken ct)
    {
        if (!approver.CanApprove) throw new ApiError(403, "forbidden", "Only people who approve changes can open a held upload.");
        var p = await db.Proposals.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Id == proposalId && x.Operation == "upload", ct)
                ?? throw new ApiError(404, "not_found", $"No held upload '{proposalId}'.");
        if (p.Status != ProposalStatus.Pending) throw new ApiError(410, "gone", $"This upload was {p.Status}; its held copy is gone.");
        var data = Json.Parse(p.DataJson) as JsonObject ?? [];
        return (await blobs.OpenReadAsync(BlobKey(projectId, data["blob"]!.GetValue<string>()), ct), data["contentType"]?.GetValue<string>() ?? "application/octet-stream", p.RecordId);
    }

    /// <summary>
    /// Approves a held upload or delete: the usual checks (not one's own, people only, strong sign-in, not expired), then
    /// the change as the approver, with the agent named in the log. If it can no longer apply (the bucket went, the
    /// quota is full) it is marked conflicted, and a held upload's content is deleted.
    /// </summary>
    public async Task<Services.ProposalService.Decision> ApproveHeldAsync(Principal approver, string projectId, string proposalId, string? note, CancellationToken ct)
    {
        var held = await writer.WriteAsync(projectId, async scope =>
        {
            var p = await Services.ProposalService.LoadPendingAsync(scope, proposalId, ct);
            return await Services.ProposalService.GateAsync(scope, approver, p, note, ct) is { } others ? (p, others) : ((Proposal, string)?)null;
        }, ct);
        if (held is not { } h)
            return new Services.ProposalService.Decision(Services.ProposalDto.From(await db.Proposals.AsNoTracking().SingleAsync(p => p.Id == proposalId, ct)), null);

        var (proposal, others) = h;
        var data = Json.Parse(proposal.DataJson) as JsonObject ?? [];
        var bucket = proposal.Collection["bucket:".Length..];
        var via = $"approved {proposal.Id}, proposed by {proposal.ProposedByName}{others}" + (proposal.Reason is null ? "" : $" ({proposal.Reason})") + (note is null ? "" : $": {note}");
        string? problem = null;
        try
        {
            if (proposal.Operation == "upload")
            {
                var b = await RequireBucketAsync(projectId, bucket, ct);
                var target = new UploadTarget(b, proposal.RecordId, data["contentType"]?.GetValue<string>() ?? "application/octet-stream");
                await CommitApprovedAsync(approver, projectId, target,
                    new StoredBlob(data["blob"]!.GetValue<string>(), data["size"]!.GetValue<long>(), data["sha256"]!.GetValue<string>()),
                    data["upsert"]?.GetValue<bool>() ?? true, data["cacheControl"]?.GetValue<string>(), via, ct);
            }
            else
            {
                await DeleteApprovedAsync(approver, projectId, bucket, proposal.RecordId, via, ct);
            }
        }
        catch (ApiError e) when (e.Status is 404 or 409 or 413 or 415 or 403)
        {
            problem = e.Message;
            await ForgetHeldAsync(projectId, proposal);
        }

        var decided = await writer.WriteAsync(projectId, async scope =>
        {
            var p = await Services.ProposalService.LoadPendingAsync(scope, proposalId, ct);
            Services.ProposalService.Decide(p, approver, problem ?? note);
            p.Status = problem is null ? ProposalStatus.Applied : ProposalStatus.Conflicted;
            scope.Audit(approver.Actor, problem is null ? "proposal.approved" : "proposal.conflicted", p.Collection, p.RecordId,
                detail: $"{p.Id}: {(p.Operation == "upload" ? "upload" : "delete")} {p.RecordId}" + (problem is null ? others : $": {problem}"));
            return Services.ProposalDto.From(p);
        }, ct);
        return new Services.ProposalService.Decision(decided, null);
    }

    /// <summary>A held upload that will not become a file (rejected, withdrawn, could not apply): its content goes.</summary>
    public async Task ForgetHeldAsync(string projectId, Proposal p)
    {
        if (p.Operation == "upload" && (Json.Parse(p.DataJson) as JsonObject)?["blob"]?.GetValue<string>() is { } blobName)
            await blobs.DeleteAsync(BlobKey(projectId, blobName), CancellationToken.None);
    }

    /// <summary>Deletes a file's old blob and the images made from it, best effort.</summary>
    private async Task ForgetBlobAsync(string projectId, string blobName)
    {
        await blobs.DeleteAsync(BlobKey(projectId, blobName), CancellationToken.None);
        await ImageTransformer.ForgetAsync(blobs, projectId, blobName);
    }

    private static ApiError TooLarge(Bucket b) => new(413, "too_large", $"Bucket '{b.Name}' takes files up to {b.MaxBytes:N0} bytes.");

    private static ApiError Exists(string bucket, string path) =>
        new(409, "exists", $"'{path}' is already in '{bucket}'. Send x-upsert: true to replace it.");

    public async Task<FileDto> DeleteFileAsync(Principal principal, string projectId, string bucket, string path, CancellationToken ct, string? reason = null)
    {
        path = CheckPath(path);
        await RequireBucketAsync(projectId, bucket, ct);
        var grant = GrantName(bucket);
        if (!principal.CanDo(grant, "delete"))
            throw new ApiError(403, "forbidden", $"This key may not delete from '{bucket}'.");
        if (Auth.AppRules.OwnFolder(principal, bucket, writing: true) is { } own && !path.StartsWith(own, StringComparison.Ordinal))
            throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
        if (principal.NeedsApproval(grant))
        {
            if (!await db.Files.AnyAsync(f => f.ProjectId == projectId && f.Bucket == bucket && f.Path == path, ct))
                throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
            return await HoldAsync(principal, projectId, "delete_file", bucket, path, [], reason, ct);
        }

        return await DeleteApprovedAsync(principal, projectId, bucket, path, null, ct);
    }

    private async Task<FileDto> DeleteApprovedAsync(Principal principal, string projectId, string bucket, string path, string? detail, CancellationToken ct)
    {
        var grant = GrantName(bucket);
        string? blob = null;
        var deleted = await writer.WriteAsync(projectId, async scope =>
        {
            var f = await scope.Db.Files.SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Bucket == bucket && x.Path == path, ct)
                    ?? throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
            blob = f.BlobName;
            scope.Db.Files.Remove(f);
            scope.Audit(principal.Actor, "file.deleted", grant, path, before: Describe(f), detail: detail);
            return FileDto.From(f);
        }, ct);
        if (blob is not null) await ForgetBlobAsync(projectId, blob);
        return deleted;
    }

    public Task<Stream> OpenBlobAsync(StoredFile f, CancellationToken ct) => blobs.OpenReadAsync(BlobKey(f.ProjectId, f.BlobName), ct);

    /// <summary>
    /// A file someone may download, checking the key (or the bucket being public). <paramref name="trusted"/>: the caller
    /// has already checked (a signed link).
    /// </summary>
    public async Task<StoredFile> FindAsync(
        Principal? principal, string projectId, string bucket, string path, bool trusted, CancellationToken ct)
    {
        path = CheckPath(path);
        var b = await RequireBucketAsync(projectId, bucket, ct);
        if (!trusted && !b.Public && principal?.CanRead(GrantName(bucket)) != true)
            throw new ApiError(403, "forbidden", $"This key may not read bucket '{bucket}'.");
        if (!trusted && !b.Public && principal is not null && Auth.AppRules.OwnFolder(principal, bucket, writing: false) is { } own && !path.StartsWith(own, StringComparison.Ordinal))
            throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
        return await db.Files.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == projectId && x.Bucket == bucket && x.Path == path, ct)
               ?? throw new ApiError(404, "not_found", $"No file '{path}' in '{bucket}'.");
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
