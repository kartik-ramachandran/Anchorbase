namespace Anchorbase.Api.Storage;

/// <summary>Settings under Anchorbase:Storage.</summary>
public sealed class StorageOptions
{
    public ResumableOptions Resumable { get; set; } = new();

    public TransformOptions Transforms { get; set; } = new();
}

/// <summary>Resumable (tus) uploads: how long an unfinished one is kept, and how many a project may have at once.</summary>
public sealed class ResumableOptions
{
    /// <summary>Hours an unfinished upload is kept after it was started. Then its parts are deleted.</summary>
    public int ExpiryHours { get; set; } = 24;

    /// <summary>Unfinished uploads one project may have at once.</summary>
    public int MaxPendingPerProject { get; set; } = 20;

    /// <summary>The total size, in bytes, of one project's unfinished uploads (what they will be once finished).</summary>
    public long MaxPendingBytesPerProject { get; set; } = 20L * 1024 * 1024 * 1024;

    /// <summary>The most requests (parts) one upload may take. Clients send parts of a few MB each.</summary>
    public int MaxParts { get; set; } = 10_000;

    /// <summary>How often, in minutes, expired uploads are cleaned up. 0 turns the background sweep off.</summary>
    public int SweepMinutes { get; set; } = 10;
}

/// <summary>Image transformations on download: limits that keep one request from taking the server down.</summary>
public sealed class TransformOptions
{
    public bool Enabled { get; set; } = true;

    /// <summary>The largest source file, in bytes, that is transformed.</summary>
    public long MaxInputBytes { get; set; } = 25L * 1024 * 1024;

    /// <summary>The most pixels (width times height) a source image may have. Stops decompression bombs.</summary>
    public long MaxInputPixels { get; set; } = 40_000_000;

    /// <summary>The largest width or height asked for, in pixels.</summary>
    public int MaxDimension { get; set; } = 2500;

    /// <summary>The largest result, in bytes.</summary>
    public long MaxOutputBytes { get; set; } = 20L * 1024 * 1024;

    /// <summary>How long one transformation may take, in seconds.</summary>
    public int TimeoutSeconds { get; set; } = 15;

    /// <summary>Transformations run at once on this server. 0: one per processor.</summary>
    public int Concurrency { get; set; }
}
