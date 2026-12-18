using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Storage;

/// <summary>A blob store of its own, for something kept apart from the region's files: anchors, backups.</summary>
public static class BlobStores
{
    /// <summary>
    /// "blobs": the region's own store. "disk" (with a folder), "s3" or "azure" (with their settings): a store of its own.
    /// "none": nowhere (null).
    /// </summary>
    public static IBlobStore? Make(string kind, BlobOptions blobs, string? folder, IBlobStore region, string setting) => kind.ToLowerInvariant() switch
    {
        "none" => null,
        "blobs" => region,
        "disk" => new DiskBlobStore(Options.Create(new AnchorOptions { StorageRoot = folder ?? throw new InvalidOperationException($"Set {setting}:Folder for the disk store.") })),
        "s3" => new S3BlobStore(Options.Create(new AnchorOptions { Blobs = blobs })),
        "azure" => new AzureBlobStore(Options.Create(new AnchorOptions { Blobs = blobs })),
        var other => throw new InvalidOperationException($"{setting}:Store is blobs, disk, s3, azure or none, not '{other}'."),
    };
}
