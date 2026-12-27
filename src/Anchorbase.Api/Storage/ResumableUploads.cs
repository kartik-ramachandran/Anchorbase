using System.Collections.Concurrent;
using System.Text;
using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Storage;

/// <summary>
/// An upload sent in parts (tus), not yet finished. Its parts are blobs under "resumable/{project}/{upload}/", so it
/// survives a restart; the file appears only when the last byte is in.
/// </summary>
public sealed class ResumableUpload
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string Path { get; set; } = "";
    public string ContentType { get; set; } = "application/octet-stream";
    public string? CacheControl { get; set; }

    /// <summary>False: refuse to replace a file already at the path.</summary>
    public bool Upsert { get; set; } = true;

    /// <summary>The whole upload's size in bytes, and how many have arrived.</summary>
    public long Length { get; set; }

    public long Offset { get; set; }
    public int Parts { get; set; }

    /// <summary>The Upload-Metadata header as the client sent it, to give back on HEAD.</summary>
    public string Metadata { get; set; } = "";

    /// <summary>The key (or person, or app user) that started it: only they may continue it.</summary>
    public string OwnerId { get; set; } = "";

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
}

/// <summary>One request's worth of bytes of a resumable upload, kept as a blob of its own.</summary>
public sealed class ResumableUploadPart
{
    public string UploadId { get; set; } = "";
    public long Offset { get; set; }
    public string BlobName { get; set; } = "";
    public long Size { get; set; }
}

/// <summary>
/// Resumable uploads with the tus 1.0 protocol, as Supabase Storage has them: core, creation, creation-with-upload,
/// termination and expiration. Every rule a normal upload meets is checked when the upload starts and again when it
/// finishes (grants, app users' folders, the bucket's types and size, the quota, upsert), and the finished file is
/// written and audited exactly as a normal upload is.
/// </summary>
public sealed class ResumableUploads(AnchorDb db, StorageService storage, IBlobStore blobs, IOptions<AnchorOptions> options)
{
    public const string TusVersion = "1.0.0";
    public const string TusExtensions = "creation,creation-with-upload,termination,expiration";

    /// <summary>The largest upload: the largest a bucket can take.</summary>
    public const long MaxSize = 5L * 1024 * 1024 * 1024;

    /// <summary>One request at a time per upload on this server; another server's is caught by the offset check.</summary>
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new(StringComparer.Ordinal);

    private ResumableOptions Limits => options.Value.Storage.Resumable;

    public static string PartPrefix(string projectId, string uploadId) => $"resumable/{projectId}/{uploadId}/";

    public sealed record Appended(ResumableUpload Upload, FileDto? File);

    /// <summary>Starts an upload of <paramref name="length"/> bytes, after checking every rule for it.</summary>
    public async Task<ResumableUpload> CreateAsync(
        Principal principal, string projectId, long length, string? metadataHeader, bool upsert, CancellationToken ct)
    {
        if (length is < 0 or > MaxSize) throw new ApiError(413, "too_large", $"Uploads are up to {MaxSize:N0} bytes.");
        var meta = ParseMetadata(metadataHeader);
        var bucket = meta.GetValueOrDefault("bucketName");
        var objectName = meta.GetValueOrDefault("objectName");
        if (string.IsNullOrWhiteSpace(bucket) || string.IsNullOrWhiteSpace(objectName))
            throw new ApiError(400, "invalid", "Upload-Metadata needs bucketName and objectName.");
        var cacheControl = CacheControl(meta.GetValueOrDefault("cacheControl"));
        var target = await storage.CheckUploadAsync(principal, projectId, bucket, objectName, meta.GetValueOrDefault("contentType"), length, upsert, ct);

        var now = Clock.Now();
        var limits = Limits;
        var pending = db.ResumableUploads.AsNoTracking().Where(u => u.ProjectId == projectId && u.ExpiresAt > now);
        var count = await pending.CountAsync(ct);
        if (count >= limits.MaxPendingPerProject)
            throw new ApiError(429, "too_many_uploads", $"This project has {count} unfinished uploads, the most it may have. Finish or cancel one first.");
        var bytes = await pending.SumAsync(u => (long?)u.Length, ct) ?? 0;
        if (bytes + length > limits.MaxPendingBytesPerProject)
            throw new ApiError(413, "too_large",
                $"This project's unfinished uploads would come to more than {limits.MaxPendingBytesPerProject:N0} bytes. Finish or cancel one first.");

        var upload = new ResumableUpload
        {
            Id = "up_" + Guid.NewGuid().ToString("N"),
            ProjectId = projectId,
            Bucket = target.Bucket.Name,
            Path = target.Path,
            ContentType = target.ContentType,
            CacheControl = cacheControl,
            Upsert = upsert,
            Length = length,
            Metadata = metadataHeader ?? "",
            OwnerId = principal.KeyId,
            CreatedAt = now,
            ExpiresAt = now.AddHours(Math.Max(1, limits.ExpiryHours)),
        };
        db.ResumableUploads.Add(upload);
        await db.SaveChangesAsync(ct);
        return upload;
    }

    /// <summary>An upload the caller started, if it has not expired.</summary>
    public async Task<ResumableUpload> FindAsync(Principal principal, string projectId, string id, CancellationToken ct)
    {
        var upload = await db.ResumableUploads.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id && u.ProjectId == projectId, ct);
        if (upload is null || upload.OwnerId != principal.KeyId) throw new ApiError(404, "not_found", "No such upload.");
        if (upload.ExpiresAt <= Clock.Now()) throw new ApiError(410, "expired", "This upload has expired. Start it again.");
        return upload;
    }

    /// <summary>
    /// Adds the bytes in <paramref name="body"/> at <paramref name="offset"/>, which must be where the upload is. If the
    /// client goes away part way, the bytes that arrived are kept, so it can ask where it got to and go on from there.
    /// The last byte in finishes the upload: the rules are checked again and the file is written.
    /// </summary>
    public async Task<Appended> AppendAsync(Principal principal, string projectId, string id, long offset, Stream body, CancellationToken ct)
    {
        var gate = Gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct)) throw Locked();
        try
        {
            // Not cancelled with the request from here on: what arrives is kept and recorded, even if the client goes.
            var upload = await FindAsync(principal, projectId, id, CancellationToken.None);
            if (offset != upload.Offset)
                throw new ApiError(409, "offset_mismatch", $"The upload is at byte {upload.Offset:N0}, not {offset:N0}. Ask with HEAD, then send from there.");

            if (upload.Offset < upload.Length)
            {
                if (upload.Parts >= Limits.MaxParts)
                    throw new ApiError(400, "too_many_parts", $"An upload may take up to {Limits.MaxParts:N0} requests. Send larger parts.");
                var name = Guid.NewGuid().ToString("N");
                var key = PartPrefix(projectId, id) + name;
                var part = new PartStream(body, upload.Length - upload.Offset);
                try
                {
                    await blobs.WriteAsync(key, part, "application/octet-stream", CancellationToken.None);
                }
                catch
                {
                    await blobs.DeleteAsync(key, CancellationToken.None);
                    throw;
                }

                if (part.BytesRead == 0) await blobs.DeleteAsync(key, CancellationToken.None);
                else if (!await RecordPartAsync(upload, name, part.BytesRead))
                {
                    await blobs.DeleteAsync(key, CancellationToken.None);
                    throw new ApiError(409, "offset_mismatch", "Another request added to this upload first. Ask with HEAD, then send from there.");
                }
                else
                {
                    upload.Offset += part.BytesRead;
                    upload.Parts += 1;
                }
            }

            var file = upload.Offset == upload.Length ? await CompleteAsync(principal, upload) : null;
            return new Appended(upload, file);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Cancels an upload and deletes what it had received (tus termination).</summary>
    public async Task TerminateAsync(Principal principal, string projectId, string id, CancellationToken ct)
    {
        var upload = await db.ResumableUploads.AsNoTracking().SingleOrDefaultAsync(u => u.Id == id && u.ProjectId == projectId, ct);
        if (upload is null || upload.OwnerId != principal.KeyId) throw new ApiError(404, "not_found", "No such upload.");
        var gate = Gates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
        if (!await gate.WaitAsync(0, ct)) throw Locked();
        try
        {
            await DeleteAsync(db, blobs, projectId, id);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>Deletes expired uploads and their parts in one database. Returns how many.</summary>
    public static async Task<int> SweepAsync(AnchorDb db, IBlobStore blobs, DateTime now, CancellationToken ct)
    {
        var expired = await db.ResumableUploads.AsNoTracking().Where(u => u.ExpiresAt <= now)
            .Select(u => new { u.ProjectId, u.Id }).Take(500).ToListAsync(ct);
        foreach (var u in expired) await DeleteAsync(db, blobs, u.ProjectId, u.Id);
        return expired.Count;
    }

    // ---------------------------------------------------------------- Helpers

    /// <summary>Moves the upload on by one part, unless another request moved it first.</summary>
    private async Task<bool> RecordPartAsync(ResumableUpload upload, string blobName, long size)
    {
        await using var tx = await db.Database.BeginTransactionAsync(CancellationToken.None);
        var moved = await db.ResumableUploads.Where(u => u.Id == upload.Id && u.Offset == upload.Offset)
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.Offset, upload.Offset + size).SetProperty(u => u.Parts, u => u.Parts + 1), CancellationToken.None);
        if (moved == 0) return false;
        db.ResumableUploadParts.Add(new ResumableUploadPart { UploadId = upload.Id, Offset = upload.Offset, BlobName = blobName, Size = size });
        await db.SaveChangesAsync(CancellationToken.None);
        await tx.CommitAsync(CancellationToken.None);
        return true;
    }

    /// <summary>
    /// Joins the parts into the file's blob and writes the file. A refusal by the rules ends the upload; anything else
    /// (the store or the database failing) leaves it, so a PATCH with no bytes at the end tries again.
    /// </summary>
    private async Task<FileDto> CompleteAsync(Principal principal, ResumableUpload upload)
    {
        var ct = CancellationToken.None;
        StorageService.UploadTarget target;
        try
        {
            // The key may have lost its grant, or the bucket or project its room, while the bytes came in.
            target = await storage.CheckUploadAsync(principal, upload.ProjectId, upload.Bucket, upload.Path, upload.ContentType, upload.Length, upload.Upsert, ct);
        }
        catch (ApiError)
        {
            await DeleteAsync(db, blobs, upload.ProjectId, upload.Id);
            throw;
        }

        var parts = await db.ResumableUploadParts.AsNoTracking().Where(p => p.UploadId == upload.Id).OrderBy(p => p.Offset).ToListAsync(ct);
        long at = 0;
        foreach (var p in parts)
        {
            if (p.Offset != at) throw new InvalidOperationException($"Upload {upload.Id} is missing bytes at {at}.");
            at += p.Size;
        }

        if (at != upload.Length) throw new InvalidOperationException($"Upload {upload.Id} has {at} of {upload.Length} bytes.");

        var blobName = Guid.NewGuid().ToString("N");
        var key = StorageService.BlobKey(upload.ProjectId, blobName);
        string sha;
        await using (var joined = new JoinedStream(blobs, parts.Select(p => PartPrefix(upload.ProjectId, upload.Id) + p.BlobName).ToList()))
        await using (var hashing = new HashingStream(joined, upload.Length, () => new InvalidOperationException("The parts are longer than the upload.")))
        {
            try
            {
                await blobs.WriteAsync(key, hashing, target.ContentType, ct);
            }
            catch
            {
                await blobs.DeleteAsync(key, CancellationToken.None);
                throw;
            }

            sha = hashing.Sha256;
        }

        FileDto file;
        try
        {
            file = await storage.CommitAsync(principal, upload.ProjectId, target, new StorageService.StoredBlob(blobName, upload.Length, sha),
                upload.Upsert, upload.CacheControl, "resumable", ct);
        }
        catch (ApiError)
        {
            await DeleteAsync(db, blobs, upload.ProjectId, upload.Id);
            throw;
        }

        await DeleteAsync(db, blobs, upload.ProjectId, upload.Id);
        return file;
    }

    private static async Task DeleteAsync(AnchorDb db, IBlobStore blobs, string projectId, string id)
    {
        var keys = new List<string>();
        await foreach (var key in blobs.ListAsync(PartPrefix(projectId, id), CancellationToken.None)) keys.Add(key);
        foreach (var key in keys) await blobs.DeleteAsync(key, CancellationToken.None);
        await db.ResumableUploadParts.Where(p => p.UploadId == id).ExecuteDeleteAsync(CancellationToken.None);
        await db.ResumableUploads.Where(u => u.Id == id && u.ProjectId == projectId).ExecuteDeleteAsync(CancellationToken.None);
        Gates.TryRemove(id, out _);
    }

    private static ApiError Locked() => new(423, "locked", "This upload is taking another request. Try again in a moment.");

    /// <summary>tus Upload-Metadata: comma-separated pairs of a key and its value in base64.</summary>
    public static Dictionary<string, string> ParseMetadata(string? header)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(header)) return result;
        if (header.Length > 4096) throw new ApiError(400, "invalid", "Upload-Metadata is up to 4,096 characters.");
        foreach (var pair in header.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var bits = pair.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            try
            {
                result[bits[0]] = bits.Length > 1 ? Encoding.UTF8.GetString(Convert.FromBase64String(bits[1])) : "";
            }
            catch (FormatException)
            {
                throw new ApiError(400, "invalid", $"Upload-Metadata: the value of '{bits[0]}' is not base64.");
            }
        }

        return result;
    }

    /// <summary>cacheControl is a number of seconds, as Supabase takes it.</summary>
    private static string? CacheControl(string? seconds)
    {
        if (string.IsNullOrWhiteSpace(seconds)) return null;
        return int.TryParse(seconds, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n <= 31_536_000
            ? $"max-age={n}"
            : throw new ApiError(400, "invalid", "cacheControl is a number of seconds, up to a year.");
    }
}

/// <summary>
/// A request body read as one part of a resumable upload. It refuses bytes past the end of the upload, and treats the
/// client going away as the end of the part, so what did arrive is kept and the client can go on from there.
/// </summary>
internal sealed class PartStream(Stream inner, long remaining) : Stream
{
    public long BytesRead { get; private set; }

    public bool Interrupted { get; private set; }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Interrupted) return 0;
        int read;
        try
        {
            read = await inner.ReadAsync(buffer, CancellationToken.None);
        }
        catch (Exception e) when (e is IOException or OperationCanceledException or Microsoft.AspNetCore.Http.BadHttpRequestException)
        {
            Interrupted = true;
            return 0;
        }

        BytesRead += read;
        if (BytesRead > remaining) throw new ApiError(413, "too_large", "This part goes past the upload's Upload-Length.");
        return read;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>Reads several blobs one after another, as one stream, opening each only when it is reached.</summary>
internal sealed class JoinedStream(IBlobStore blobs, IReadOnlyList<string> keys) : Stream
{
    private int _next;
    private Stream? _current;

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        while (true)
        {
            if (_current is null)
            {
                if (_next >= keys.Count) return 0;
                _current = await blobs.OpenReadAsync(keys[_next++], cancellationToken);
            }

            var read = await _current.ReadAsync(buffer, cancellationToken);
            if (read > 0) return read;
            await _current.DisposeAsync();
            _current = null;
        }
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer, offset, count, CancellationToken.None).GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override async ValueTask DisposeAsync()
    {
        if (_current is not null) await _current.DisposeAsync();
        _current = null;
        await base.DisposeAsync();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _current?.Dispose();
        _current = null;
        base.Dispose(disposing);
    }
}

/// <summary>Deletes expired resumable uploads and their parts, every few minutes, in every project database.</summary>
public sealed class ResumableSweeper(ProjectDatabases databases, IBlobStore blobs, IOptions<AnchorOptions> options, ILogger<ResumableSweeper> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var minutes = options.Value.Storage.Resumable.SweepMinutes;
        if (minutes <= 0) return;
        while (!stoppingToken.IsCancellationRequested)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(minutes), stoppingToken); }
            catch (OperationCanceledException) { return; }

            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Cleaning up expired uploads failed; trying again later");
            }
        }
    }

    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        var now = Clock.Now();
        var count = 0;
        await databases.ForEachAsync(async db => count += await ResumableUploads.SweepAsync(db, blobs, now, ct), ct);
        return count;
    }
}
