using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Anchorbase.Api.Infrastructure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Storage;

/// <summary>
/// Where bytes are kept: uploaded files, the raw sources of imports, and lake exports. Keys are paths such as
/// "prj_x/blob" or "lake/prj_x/bronze/audit/part-1.parquet". Either a folder on this server's disk or an Azure Blob
/// container; in both cases it must be in the deployment's region.
/// </summary>
public interface IBlobStore
{
    /// <summary>Writes the stream to a new blob. The caller hands a stream that can be read once.</summary>
    Task WriteAsync(string key, Stream content, string contentType, CancellationToken ct);

    Task<Stream> OpenReadAsync(string key, CancellationToken ct);

    Task<bool> ExistsAsync(string key, CancellationToken ct);

    /// <summary>Best effort: a blob that is already gone is not an error.</summary>
    Task DeleteAsync(string key, CancellationToken ct);

    IAsyncEnumerable<string> ListAsync(string prefix, CancellationToken ct);

    /// <summary>Where a key is kept, for people (a disk path or a blob URL).</summary>
    string Describe(string key);
}

public sealed class DiskBlobStore(IOptions<AnchorOptions> options) : IBlobStore
{
    private string Root => Path.GetFullPath(options.Value.StorageRoot);

    private string PathOf(string key)
    {
        var full = Path.GetFullPath(Path.Combine(Root, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(Root, StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Key leaves the storage root.", nameof(key));
        return full;
    }

    public async Task WriteAsync(string key, Stream content, string contentType, CancellationToken ct)
    {
        var path = PathOf(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Written beside, then moved into place: a reader never sees half a blob.
        var temp = path + ".partial-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            await using (var file = File.Create(temp)) await content.CopyToAsync(file, ct);
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken ct) =>
        Task.FromResult<Stream>(File.OpenRead(PathOf(key)));

    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(File.Exists(PathOf(key)));

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        TryDelete(PathOf(key));
        return Task.CompletedTask;
    }

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        var dir = PathOf(prefix.TrimEnd('/'));
        if (!Directory.Exists(dir)) yield break;
        foreach (var file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            ct.ThrowIfCancellationRequested();
            if (file.Contains(".partial-", StringComparison.Ordinal)) continue;
            yield return Path.GetRelativePath(Root, file).Replace(Path.DirectorySeparatorChar, '/');
        }

        await Task.CompletedTask;
    }

    public string Describe(string key) => PathOf(key);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

public sealed class AzureBlobStore : IBlobStore
{
    private readonly BlobContainerClient _container;
    private readonly Lazy<Task> _created;

    public AzureBlobStore(IOptions<AnchorOptions> options)
    {
        var o = options.Value.Blobs;
        if (string.IsNullOrWhiteSpace(o.AzureConnectionString))
            throw new InvalidOperationException("Set Anchorbase:Blobs:AzureConnectionString to keep files in Azure Blob storage.");
        _container = new BlobContainerClient(o.AzureConnectionString, o.AzureContainer);
        _created = new Lazy<Task>(() => _container.CreateIfNotExistsAsync());
    }

    public async Task WriteAsync(string key, Stream content, string contentType, CancellationToken ct)
    {
        await _created.Value;
        await _container.GetBlobClient(key).UploadAsync(content, new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken ct)
    {
        await _created.Value;
        return await _container.GetBlobClient(key).OpenReadAsync(cancellationToken: ct);
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        await _created.Value;
        return await _container.GetBlobClient(key).ExistsAsync(ct);
    }

    public async Task DeleteAsync(string key, CancellationToken ct)
    {
        await _created.Value;
        await _container.GetBlobClient(key).DeleteIfExistsAsync(cancellationToken: ct);
    }

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        await _created.Value;
        await foreach (var item in _container.GetBlobsAsync(new GetBlobsOptions { Prefix = prefix }, ct)) yield return item.Name;
    }

    public string Describe(string key) => _container.GetBlobClient(key).Uri.ToString();
}

/// <summary>
/// Passes a stream through while hashing it (SHA-256) and counting its bytes, and stops it the moment it passes a
/// size limit, so a too-large upload is refused without being kept.
/// </summary>
public sealed class HashingStream(Stream inner, long maxBytes, Func<Exception> tooLarge) : Stream
{
    private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    public long BytesRead { get; private set; }

    public string Sha256 => Convert.ToHexStringLower(_hash.GetHashAndReset());

    public override int Read(byte[] buffer, int offset, int count) => Count(inner.Read(buffer, offset, count), buffer.AsSpan(offset));

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken);
        return Count(read, buffer.Span);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    private int Count(int read, ReadOnlySpan<byte> data)
    {
        BytesRead += read;
        if (BytesRead > maxBytes) throw tooLarge();
        _hash.AppendData(data[..read]);
        return read;
    }

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => BytesRead; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _hash.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>
/// AWS S3, or any store that speaks the S3 protocol: Cloudflare R2, MinIO, Google Cloud Storage (with HMAC keys),
/// Wasabi, Backblaze B2. Lets a region run on AWS or Google Cloud as easily as on Azure.
/// </summary>
public sealed class S3BlobStore : IBlobStore
{
    private readonly Amazon.S3.IAmazonS3 _s3;
    private readonly string _bucket;

    public S3BlobStore(IOptions<AnchorOptions> options)
    {
        var o = options.Value.Blobs;
        if (string.IsNullOrWhiteSpace(o.S3Bucket)) throw new InvalidOperationException("Set Anchorbase:Blobs:S3Bucket to keep files in S3.");
        _bucket = o.S3Bucket;
        var config = new Amazon.S3.AmazonS3Config { ForcePathStyle = o.S3ForcePathStyle };
        if (!string.IsNullOrWhiteSpace(o.S3ServiceUrl))
        {
            config.ServiceURL = o.S3ServiceUrl;
            config.AuthenticationRegion = o.S3Region ?? "auto";
        }
        else if (!string.IsNullOrWhiteSpace(o.S3Region))
        {
            config.RegionEndpoint = Amazon.RegionEndpoint.GetBySystemName(o.S3Region);
        }

        _s3 = string.IsNullOrWhiteSpace(o.S3AccessKey)
            ? new Amazon.S3.AmazonS3Client(config)
            : new Amazon.S3.AmazonS3Client(new Amazon.Runtime.BasicAWSCredentials(o.S3AccessKey, o.S3SecretKey), config);
    }

    public async Task WriteAsync(string key, Stream content, string contentType, CancellationToken ct)
    {
        // S3 wants to know the length before it starts; an upload of unknown length goes through a temporary file.
        var temp = content.CanSeek ? null : Path.Combine(Path.GetTempPath(), "anchorbase-" + Guid.NewGuid().ToString("N"));
        try
        {
            Stream body = content;
            if (temp is not null)
            {
                await using (var file = File.Create(temp)) await content.CopyToAsync(file, ct);
                body = File.OpenRead(temp);
            }

            await using (body)
            {
                await _s3.PutObjectAsync(new Amazon.S3.Model.PutObjectRequest
                {
                    BucketName = _bucket, Key = key, InputStream = body, ContentType = contentType, AutoCloseStream = false,
                }, ct);
            }
        }
        finally
        {
            if (temp is not null) File.Delete(temp);
        }
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken ct)
    {
        var response = await _s3.GetObjectAsync(_bucket, key, ct);
        return response.ResponseStream;
    }

    public async Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        try
        {
            await _s3.GetObjectMetadataAsync(_bucket, key, ct);
            return true;
        }
        catch (Amazon.S3.AmazonS3Exception e) when (e.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return false;
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct) => _s3.DeleteObjectAsync(_bucket, key, ct);

    public async IAsyncEnumerable<string> ListAsync(string prefix, [EnumeratorCancellation] CancellationToken ct)
    {
        string? token = null;
        do
        {
            var page = await _s3.ListObjectsV2Async(new Amazon.S3.Model.ListObjectsV2Request { BucketName = _bucket, Prefix = prefix, ContinuationToken = token }, ct);
            foreach (var o in page.S3Objects ?? []) yield return o.Key;
            token = page.IsTruncated == true ? page.NextContinuationToken : null;
        } while (token is not null);
    }

    public string Describe(string key) => $"s3://{_bucket}/{key}";
}
