using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Microsoft.Extensions.Options;
using SkiaSharp;

namespace Anchorbase.Api.Storage;

/// <summary>
/// What to make of an image, as Supabase asks for it: width and height in pixels, how to fit them (cover crops to fill
/// the box, contain fits inside it, fill stretches to it), quality (20 to 100) and format (origin keeps the file's own).
/// </summary>
public sealed record ImageTransform(int? Width, int? Height, string Resize, int Quality, string Format)
{
    public static readonly string[] Modes = ["cover", "contain", "fill"];
    public static readonly string[] Formats = ["origin", "webp", "png", "jpeg"];
    private static readonly string[] Keys = ["width", "height", "resize", "quality", "format"];

    /// <summary>Whether a download asks for a transformation at all.</summary>
    public static bool Requested(IQueryCollection query) => Keys.Any(query.ContainsKey);

    public static ImageTransform Parse(IQueryCollection query, int maxDimension) => From(
        Number(query, "width"), Number(query, "height"), query["resize"].ToString(), Number(query, "quality"), query["format"].ToString(), maxDimension);

    public static ImageTransform From(int? width, int? height, string? resize, int? quality, string? format, int maxDimension)
    {
        if (width is { } w && (w < 1 || w > maxDimension) || height is { } ht && (ht < 1 || ht > maxDimension))
            throw new ApiError(422, "invalid", $"width and height are 1 to {maxDimension} pixels.");
        resize = string.IsNullOrWhiteSpace(resize) ? "cover" : resize.Trim().ToLowerInvariant();
        if (!Modes.Contains(resize)) throw new ApiError(422, "invalid", "resize is cover, contain or fill.");
        if (quality is < 20 or > 100) throw new ApiError(422, "invalid", "quality is 20 to 100.");
        format = string.IsNullOrWhiteSpace(format) ? "origin" : format.Trim().ToLowerInvariant();
        if (format == "jpg") format = "jpeg";
        if (!Formats.Contains(format)) throw new ApiError(422, "invalid", "format is origin, webp, png or jpeg.");
        return new ImageTransform(width, height, resize, quality ?? 80, format);
    }

    /// <summary>The transformation as a query string, always written the same way.</summary>
    public string Query()
    {
        var parts = new List<string>();
        if (Width is { } w) parts.Add($"width={w}");
        if (Height is { } h) parts.Add($"height={h}");
        parts.Add($"resize={Resize}");
        parts.Add($"quality={Quality}");
        parts.Add($"format={Format}");
        return string.Join('&', parts);
    }

    /// <summary>Names this transformation among a file's cached images.</summary>
    public string Id => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Query())))[..16];

    private static int? Number(IQueryCollection query, string name)
    {
        var text = query[name].ToString();
        if (string.IsNullOrWhiteSpace(text)) return null;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            ? n : throw new ApiError(422, "invalid", $"{name} is a whole number.");
    }
}

/// <summary>
/// Resizes and converts images as they are downloaded (SkiaSharp). Results are kept in the blob store under the file's
/// blob, so the same request again is a plain read; a new upload has a new blob, so a changed file is never served from
/// an old result, and the old results are deleted with the old blob. Limits on the source's bytes and pixels, the
/// result's size, the time taken and how many run at once keep a hostile image from taking the server down.
/// </summary>
public sealed class ImageTransformer(IBlobStore blobs, IOptions<AnchorOptions> options, ILogger<ImageTransformer> log)
{
    private SemaphoreSlim? _slots;

    private TransformOptions Limits => options.Value.Storage.Transforms;

    public int MaxDimension => Limits.MaxDimension;

    public sealed record Rendered(Stream Content, string ContentType);

    /// <summary>Where a file's transformed images are kept.</summary>
    public static string CachePrefix(string projectId, string blobName) => $"transforms/{projectId}/{blobName}/";

    /// <summary>The ETag of a file's transformed image, known before any work is done.</summary>
    public static string ETag(StoredFile file, ImageTransform t) => $"\"{file.Sha256}-{t.Id}\"";

    public static bool IsImage(string contentType) =>
        contentType.StartsWith("image/", StringComparison.Ordinal) && contentType != "image/svg+xml";

    /// <summary>The format a result is written in: the one asked for, or for origin the file's own where it can be written.</summary>
    public static string OutputFormat(ImageTransform t, string contentType) => t.Format != "origin" ? t.Format : contentType switch
    {
        "image/jpeg" or "image/jpg" => "jpeg",
        "image/webp" => "webp",
        _ => "png",
    };

    public async Task<Rendered> RenderAsync(StoredFile file, ImageTransform t, CancellationToken ct)
    {
        var limits = Limits;
        if (!limits.Enabled) throw new ApiError(501, "not_enabled", "Image transformations are turned off on this server.");
        if (!IsImage(file.ContentType))
            throw new ApiError(422, "not_an_image", $"'{file.Path}' is {file.ContentType}, not an image that can be transformed.");
        if (file.Size > limits.MaxInputBytes)
            throw new ApiError(413, "too_large", $"Images up to {limits.MaxInputBytes:N0} bytes can be transformed; this one is {file.Size:N0}.");

        var format = OutputFormat(t, file.ContentType);
        var mime = $"image/{format}";
        var key = CachePrefix(file.ProjectId, file.BlobName) + t.Id;
        try
        {
            if (await blobs.ExistsAsync(key, ct)) return new Rendered(await blobs.OpenReadAsync(key, ct), mime);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Deleted between the two calls: make it again.
        }

        byte[] source;
        await using (var stream = await blobs.OpenReadAsync(StorageService.BlobKey(file.ProjectId, file.BlobName), ct))
            source = await ReadAllAsync(stream, limits.MaxInputBytes, ct);
        var bytes = await RunAsync(token => Transform(source, t, format, limits, token), ct);

        try
        {
            await blobs.WriteAsync(key, new MemoryStream(bytes), mime, CancellationToken.None);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Could not keep a transformed image; it will be made again next time");
        }

        return new Rendered(new MemoryStream(bytes), mime);
    }

    /// <summary>Deletes the transformed images of a file's blob, best effort.</summary>
    public static async Task ForgetAsync(IBlobStore blobs, string projectId, string blobName)
    {
        try
        {
            var keys = new List<string>();
            await foreach (var key in blobs.ListAsync(CachePrefix(projectId, blobName), CancellationToken.None)) keys.Add(key);
            foreach (var key in keys) await blobs.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Left behind, they are never served: a new upload has a new blob name.
        }
    }

    /// <summary>Runs one transformation in its own slot, within the time allowed.</summary>
    private async Task<byte[]> RunAsync(Func<CancellationToken, byte[]> work, CancellationToken ct)
    {
        var limits = Limits;
        var timeout = TimeSpan.FromSeconds(Math.Max(1, limits.TimeoutSeconds));
        var slots = LazyInitializer.EnsureInitialized(ref _slots, () =>
        {
            var n = limits.Concurrency > 0 ? limits.Concurrency : Environment.ProcessorCount;
            return new SemaphoreSlim(n, n);
        });
        if (!await slots.WaitAsync(timeout, ct))
            throw new ApiError(503, "busy", "The server is busy with other images. Try again in a moment.");

        using var deadline = new CancellationTokenSource(timeout);
        // The slot is freed when the work really ends, not when the caller stops waiting: a slow image keeps its slot.
        var task = Task.Run(() =>
        {
            try { return work(deadline.Token); }
            finally { slots.Release(); }
        }, CancellationToken.None);
        try
        {
            return await task.WaitAsync(timeout, ct);
        }
        catch (Exception e) when (e is TimeoutException || (e is OperationCanceledException && deadline.IsCancellationRequested && !ct.IsCancellationRequested))
        {
            throw new ApiError(422, "too_slow", $"This image took more than {timeout.TotalSeconds:0} seconds to transform.");
        }
    }

    private static async Task<byte[]> ReadAllAsync(Stream stream, long max, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) throw new ApiError(413, "too_large", $"Images up to {max:N0} bytes can be transformed.");
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    // ---------------------------------------------------------------- The work

    /// <summary>The size of the result and the part of the (upright) source it shows.</summary>
    internal sealed record Plan(int Width, int Height, SKRect Source);

    internal static Plan PlanFor(int sourceWidth, int sourceHeight, ImageTransform t, int maxDimension)
    {
        float w = sourceWidth, h = sourceHeight;
        var full = new SKRect(0, 0, w, h);
        int outW, outH;
        var source = full;
        if (t.Width is { } tw && t.Height is { } th)
        {
            switch (t.Resize)
            {
                case "fill":
                    (outW, outH) = (tw, th);
                    break;
                case "contain":
                    var fit = Math.Min(tw / w, th / h);
                    (outW, outH) = (Round(w * fit), Round(h * fit));
                    break;
                default: // cover: fill the box, cropping the middle.
                    var scale = Math.Max(tw / w, th / h);
                    var (cw, ch) = (tw / scale, th / scale);
                    source = SKRect.Create((w - cw) / 2, (h - ch) / 2, cw, ch);
                    (outW, outH) = (tw, th);
                    break;
            }
        }
        else if (t.Width is { } onlyW) (outW, outH) = (onlyW, Round(h * onlyW / w));
        else if (t.Height is { } onlyH) (outW, outH) = (Round(w * onlyH / h), onlyH);
        else (outW, outH) = (sourceWidth, sourceHeight);

        // Never larger than the limit on either side, whatever the source's shape.
        if (outW > maxDimension || outH > maxDimension)
        {
            var shrink = Math.Min((float)maxDimension / outW, (float)maxDimension / outH);
            (outW, outH) = (Round(outW * shrink), Round(outH * shrink));
        }

        return new Plan(outW, outH, source);
    }

    private static int Round(float v) => Math.Max(1, (int)MathF.Round(v));

    /// <summary>Decodes, turns upright (EXIF orientation), resizes and encodes one image.</summary>
    internal static byte[] Transform(byte[] source, ImageTransform t, string format, TransformOptions limits, CancellationToken ct)
    {
        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data)
                          ?? throw new ApiError(422, "not_an_image", "This file is not an image that can be read.");
        var info = codec.Info;
        if (info.Width <= 0 || info.Height <= 0) throw new ApiError(422, "not_an_image", "This file is not an image that can be read.");
        if ((long)info.Width * info.Height > limits.MaxInputPixels)
            throw new ApiError(413, "too_many_pixels",
                $"This image is {info.Width:N0} by {info.Height:N0} pixels; images up to {limits.MaxInputPixels:N0} pixels can be transformed.");

        var origin = codec.EncodedOrigin;
        var turned = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var (uprightW, uprightH) = turned ? (info.Height, info.Width) : (info.Width, info.Height);
        var plan = PlanFor(uprightW, uprightH, t, limits.MaxDimension);

        // Decode smaller where the codec can do it for free (JPEG at 1/2, 1/4, 1/8).
        var scale = Math.Max(plan.Width / plan.Source.Width, plan.Height / plan.Source.Height);
        var decoded = scale < 1 ? codec.GetScaledDimensions(scale) : info.Size;
        var decodeInfo = new SKImageInfo(decoded.Width, decoded.Height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using var bitmap = new SKBitmap(decodeInfo);
        var result = codec.GetPixels(decodeInfo, bitmap.GetPixels());
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
            throw new ApiError(422, "not_an_image", $"This image could not be read ({result}).");
        ct.ThrowIfCancellationRequested();

        var opaque = format == "jpeg";
        using var surface = SKSurface.Create(new SKImageInfo(plan.Width, plan.Height, SKColorType.Rgba8888, opaque ? SKAlphaType.Opaque : SKAlphaType.Premul))
                            ?? throw new ApiError(422, "too_large", "The result would be too large.");
        var canvas = surface.Canvas;
        canvas.Clear(opaque ? SKColors.White : SKColors.Transparent);
        // Output ← the part of the upright source shown ← upright at full size ← upright at decoded size ← as decoded.
        canvas.Scale(plan.Width / plan.Source.Width, plan.Height / plan.Source.Height);
        canvas.Translate(-plan.Source.Left, -plan.Source.Top);
        var f = (float)decoded.Width / info.Width;
        canvas.Scale(1 / f);
        canvas.Concat(Upright(origin, decoded.Width, decoded.Height));
        using (var image = SKImage.FromBitmap(bitmap))
        {
            var shrinking = scale / f < 1;
            var sampling = shrinking ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : new SKSamplingOptions(SKCubicResampler.Mitchell);
            canvas.DrawImage(image, 0, 0, sampling);
        }

        ct.ThrowIfCancellationRequested();
        using var snapshot = surface.Snapshot();
        var encodeAs = format switch { "jpeg" => SKEncodedImageFormat.Jpeg, "webp" => SKEncodedImageFormat.Webp, _ => SKEncodedImageFormat.Png };
        using var encoded = snapshot.Encode(encodeAs, t.Quality)
                            ?? throw new ApiError(422, "not_an_image", $"This image could not be written as {format}.");
        if (encoded.Size > limits.MaxOutputBytes)
            throw new ApiError(422, "too_large", $"The result would be {encoded.Size:N0} bytes; the limit is {limits.MaxOutputBytes:N0}. Ask for a smaller size.");
        return encoded.ToArray();
    }

    /// <summary>Maps an image as stored onto the way it is meant to be seen, from its EXIF orientation.</summary>
    private static SKMatrix Upright(SKEncodedOrigin origin, int w, int h) => origin switch
    {
        SKEncodedOrigin.TopRight => new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1),
        SKEncodedOrigin.BottomRight => new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.BottomLeft => new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1),
        SKEncodedOrigin.LeftTop => new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightTop => new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1),
        SKEncodedOrigin.RightBottom => new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1),
        SKEncodedOrigin.LeftBottom => new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1),
        _ => SKMatrix.Identity,
    };
}
