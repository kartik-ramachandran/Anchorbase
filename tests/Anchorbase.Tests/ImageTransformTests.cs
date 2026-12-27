using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using SkiaSharp;

namespace Anchorbase.Tests;

/// <summary>Images resized and converted on download: sizes, formats, access, limits and the cache.</summary>
public sealed class ImageTransformTests(TestHost host) : IClassFixture<TestHost>
{
    // ---------------------------------------------------------------- Images to test with

    /// <summary>A product photo stand-in: left half one colour, right half another.</summary>
    internal static byte[] Photo(int width, int height, SKEncodedImageFormat format = SKEncodedImageFormat.Png, SKColor? left = null, SKColor? right = null)
    {
        using var surface = SKSurface.Create(new SKImageInfo(width, height));
        using (var paint = new SKPaint { Color = left ?? SKColors.Red }) surface.Canvas.DrawRect(0, 0, width / 2f, height, paint);
        using (var paint = new SKPaint { Color = right ?? SKColors.Blue }) surface.Canvas.DrawRect(width / 2f, 0, width / 2f, height, paint);
        using var image = surface.Snapshot();
        using var data = image.Encode(format, 90);
        return data.ToArray();
    }

    /// <summary>Random pixels: a PNG that does not compress (about 4 bytes a pixel).</summary>
    internal static byte[] Noise(int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        System.Security.Cryptography.RandomNumberGenerator.Fill(bitmap.GetPixelSpan());
        using var data = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    /// <summary>A JPEG with an EXIF orientation, as phones write them.</summary>
    internal static byte[] WithOrientation(byte[] jpeg, ushort orientation)
    {
        // APP1 "Exif": a little-endian TIFF header and one IFD entry, Orientation (0x0112), SHORT, 1 value.
        var tiff = new byte[26];
        "II"u8.CopyTo(tiff);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(2), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(4), 8);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(8), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(10), 0x0112);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(12), 3);
        BinaryPrimitives.WriteUInt32LittleEndian(tiff.AsSpan(14), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(tiff.AsSpan(18), orientation);
        var payload = "Exif\0\0"u8.ToArray().Concat(tiff).ToArray();
        var segment = new byte[4 + payload.Length];
        segment[0] = 0xFF;
        segment[1] = 0xE1;
        BinaryPrimitives.WriteUInt16BigEndian(segment.AsSpan(2), (ushort)(payload.Length + 2));
        payload.CopyTo(segment, 4);
        return [.. jpeg[..2], .. segment, .. jpeg[2..]];
    }

    /// <summary>A PNG whose header claims a huge size: decoding it would take gigabytes.</summary>
    internal static byte[] Bomb(int width, int height)
    {
        static byte[] Chunk(string type, byte[] data)
        {
            var chunk = new byte[12 + data.Length];
            BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
            Encoding.ASCII.GetBytes(type).CopyTo(chunk, 4);
            data.CopyTo(chunk, 8);
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(8 + data.Length), Crc(chunk.AsSpan(4, 4 + data.Length)));
            return chunk;
        }

        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), height);
        ihdr[8] = 8; // 8 bits, RGB.
        ihdr[9] = 2;
        byte[] idat = [0x78, 0x9C, 0x03, 0x00, 0x00, 0x00, 0x00, 0x01];
        return [.. new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, .. Chunk("IHDR", ihdr), .. Chunk("IDAT", idat), .. Chunk("IEND", [])];
    }

    private static uint Crc(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1;
        }

        return crc ^ 0xFFFFFFFFu;
    }

    internal static (int Width, int Height, SKEncodedImageFormat Format) Measure(byte[] bytes)
    {
        using var codec = SKCodec.Create(new MemoryStream(bytes));
        Assert.NotNull(codec);
        return (codec.Info.Width, codec.Info.Height, codec.EncodedFormat);
    }

    internal static SKColor PixelAt(byte[] bytes, int x, int y)
    {
        using var bitmap = SKBitmap.Decode(bytes);
        return bitmap.GetPixel(x, y);
    }

    private static bool Close(SKColor a, SKColor b) => Math.Abs(a.Red - b.Red) < 40 && Math.Abs(a.Green - b.Green) < 40 && Math.Abs(a.Blue - b.Blue) < 40;

    private static async Task UploadAsync(HttpClient client, string url, byte[] bytes, string type)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(type);
        var res = await client.PutAsync(url, content);
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
    }

    // ---------------------------------------------------------------- Tests

    [Fact]
    public async Task Images_are_resized_and_converted_on_download()
    {
        var p = await host.CreateProjectAsync("Images");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets", new { name = "products" })).EnsureSuccessStatusCode();
        var files = $"/v1/projects/{p.Id}/buckets/products/files";
        await UploadAsync(p.Owner, $"{files}/kettle.png", Photo(400, 200), "image/png");

        async Task<(int, int)> SizeOf(string query) => await Get(query) is var (w, h, _, _) ? (w, h) : default;

        async Task<(int, int, SKEncodedImageFormat, HttpResponseMessage)> Get(string query)
        {
            var res = await p.Owner.GetAsync($"{files}/kettle.png?{query}");
            Assert.True(res.IsSuccessStatusCode, $"{query}: {await res.Content.ReadAsStringAsync()}");
            var (w, h, f) = Measure(await res.Content.ReadAsByteArrayAsync());
            return (w, h, f, res);
        }

        Assert.Equal((100, 50), await SizeOf("width=100"));
        Assert.Equal((300, 150), await SizeOf("height=150"));
        Assert.Equal((100, 100), await SizeOf("width=100&height=100&resize=cover"));
        Assert.Equal((100, 50), await SizeOf("width=100&height=100&resize=contain"));
        Assert.Equal((100, 100), await SizeOf("width=100&height=100&resize=fill"));

        // Cover crops the middle: the left half of a 100 by 100 crop of 400 by 200 is still red, the right half blue.
        var cover = await (await p.Owner.GetAsync($"{files}/kettle.png?width=100&height=100")).Content.ReadAsByteArrayAsync();
        Assert.True(Close(PixelAt(cover, 10, 50), SKColors.Red));
        Assert.True(Close(PixelAt(cover, 90, 50), SKColors.Blue));

        // Formats: the file's own by default, or webp, png or jpeg.
        var (_, _, origin, originRes) = await Get("width=80");
        Assert.Equal(SKEncodedImageFormat.Png, origin);
        Assert.Equal("image/png", originRes.Content.Headers.ContentType?.MediaType);
        var (_, _, webp, webpRes) = await Get("width=80&format=webp");
        Assert.Equal(SKEncodedImageFormat.Webp, webp);
        Assert.Equal("image/webp", webpRes.Content.Headers.ContentType?.MediaType);
        var (_, _, jpeg, _) = await Get("width=80&format=jpeg&quality=40");
        Assert.Equal(SKEncodedImageFormat.Jpeg, jpeg);

        // The same path under /storage/v1/render/image/authenticated, and a 304 for an image the client has.
        var rendered = await p.Owner.GetAsync($"/storage/v1/render/image/authenticated/{p.Id}/products/kettle.png?width=40");
        Assert.Equal((40, 20, SKEncodedImageFormat.Png), Measure(await rendered.Content.ReadAsByteArrayAsync()));
        var again = new HttpRequestMessage(HttpMethod.Get, $"{files}/kettle.png?width=40");
        again.Headers.IfNoneMatch.Add(rendered.Headers.ETag!);
        Assert.Equal(HttpStatusCode.NotModified, (await p.Owner.SendAsync(again)).StatusCode);

        // Photos taken on their side are turned upright: the left (red) of the stored image becomes the top.
        await UploadAsync(p.Owner, $"{files}/side.jpg", WithOrientation(Photo(200, 100, SKEncodedImageFormat.Jpeg), 6), "image/jpeg");
        var upright = await (await p.Owner.GetAsync($"{files}/side.jpg?width=50")).Content.ReadAsByteArrayAsync();
        Assert.Equal((50, 100, SKEncodedImageFormat.Jpeg), Measure(upright));
        Assert.True(Close(PixelAt(upright, 25, 15), SKColors.Red));
        Assert.True(Close(PixelAt(upright, 25, 85), SKColors.Blue));

        // Bad requests.
        foreach (var bad in new[] { "width=0", "width=9000", "width=abc", "resize=stretch", "format=gif", "quality=5" })
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.GetAsync($"{files}/kettle.png?{bad}")).StatusCode);
    }

    [Fact]
    public async Task Transformed_images_need_the_same_access_as_the_file()
    {
        var p = await host.CreateProjectAsync("Image access");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets", new { name = "private-photos" })).EnsureSuccessStatusCode();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets", new { name = "shop", @public = true })).EnsureSuccessStatusCode();
        await UploadAsync(p.Owner, $"/v1/projects/{p.Id}/buckets/private-photos/files/lamp.png", Photo(300, 300), "image/png");
        await UploadAsync(p.Owner, $"/v1/projects/{p.Id}/buckets/shop/files/lamp.png", Photo(300, 300), "image/png");
        var anonymous = host.CreateClient();

        // Private: not through the public path, not without a key, not with a key that has no grant.
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync($"/storage/v1/render/image/public/{p.Id}/private-photos/lamp.png?width=50")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync($"/storage/v1/public/{p.Id}/private-photos/lamp.png?width=50")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/storage/v1/render/image/authenticated/{p.Id}/private-photos/lamp.png?width=50")).StatusCode);
        var outsider = await host.CreateAgentAsync(p, new { name = "outsider", kind = "agent", grants = new[] { new { collection = "bucket:shop", read = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/storage/v1/render/image/authenticated/{p.Id}/private-photos/lamp.png?width=50")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync($"/v1/projects/{p.Id}/buckets/private-photos/files/lamp.png?width=50")).StatusCode);

        // A signed link with a transformation: the resized image, and only while the signature holds.
        var signed = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets/private-photos/sign", new
        {
            path = "lamp.png", expiresIn = 60, transform = new { width = 64, height = 32, resize = "fill", format = "webp" },
        })).Json();
        var link = signed["path"]!.GetValue<string>();
        Assert.StartsWith($"/storage/v1/render/image/signed/{p.Id}/private-photos/lamp.png?", link);
        var small = await anonymous.GetAsync(link);
        Assert.Equal(HttpStatusCode.OK, small.StatusCode);
        Assert.Equal((64, 32, SKEncodedImageFormat.Webp), Measure(await small.Content.ReadAsByteArrayAsync()));
        Assert.Equal(HttpStatusCode.Forbidden, (await anonymous.GetAsync(link.Replace("sig=", "sig=x"))).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets/private-photos/sign", new
        {
            path = "lamp.png", transform = new { width = 99999 },
        })).StatusCode);
        // A plain signed link takes a transformation in its query too.
        var plain = (await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets/private-photos/sign", new { path = "lamp.png" })).Json())["path"]!.GetValue<string>();
        Assert.Equal((30, 30, SKEncodedImageFormat.Png), Measure(await anonymous.GetByteArrayAsync(plain + "&width=30")));

        // Public: anyone, on either path.
        Assert.Equal((50, 50, SKEncodedImageFormat.Png), Measure(await anonymous.GetByteArrayAsync($"/storage/v1/render/image/public/{p.Id}/shop/lamp.png?width=50")));
        Assert.Equal((20, 20, SKEncodedImageFormat.Png), Measure(await anonymous.GetByteArrayAsync($"/storage/v1/public/{p.Id}/shop/lamp.png?width=20")));
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/storage/v1/render/image/public/{p.Id}/shop/missing.png?width=50")).StatusCode);
    }

    [Fact]
    public async Task Files_that_are_not_images_and_images_too_large_are_refused()
    {
        using var small = new TestHost();
        small.Settings["Anchorbase:Storage:Transforms:MaxInputBytes"] = "200000";
        var p = await small.CreateProjectAsync("Limits");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets", new { name = "docs" })).EnsureSuccessStatusCode();
        var files = $"/v1/projects/{p.Id}/buckets/docs/files";

        await UploadAsync(p.Owner, $"{files}/receipt.txt", "Receipt 1001: 2 x desk lamp"u8.ToArray(), "text/plain");
        await UploadAsync(p.Owner, $"{files}/fake.png", "this is not a png at all"u8.ToArray(), "image/png");
        await UploadAsync(p.Owner, $"{files}/drawing.svg", "<svg xmlns='http://www.w3.org/2000/svg'/>"u8.ToArray(), "image/svg+xml");
        await UploadAsync(p.Owner, $"{files}/bomb.png", Bomb(60_000, 60_000), "image/png");
        await UploadAsync(p.Owner, $"{files}/noise.png", Noise(300, 300), "image/png");

        async Task<string> Refused(string path, HttpStatusCode status)
        {
            var res = await p.Owner.GetAsync($"{files}/{path}?width=50");
            Assert.True(res.StatusCode == status, $"{path}: {res.StatusCode} {await res.Content.ReadAsStringAsync()}");
            return (await res.Json())["error"]!.GetValue<string>();
        }

        Assert.Equal("not_an_image", await Refused("receipt.txt", HttpStatusCode.UnprocessableEntity));
        Assert.Equal("not_an_image", await Refused("fake.png", HttpStatusCode.UnprocessableEntity));
        Assert.Equal("not_an_image", await Refused("drawing.svg", HttpStatusCode.UnprocessableEntity));
        Assert.Equal("too_many_pixels", await Refused("bomb.png", HttpStatusCode.RequestEntityTooLarge));
        Assert.Equal("too_large", await Refused("noise.png", HttpStatusCode.RequestEntityTooLarge));

        // The files themselves still download as they are.
        Assert.Equal("Receipt 1001: 2 x desk lamp", await p.Owner.GetStringAsync($"{files}/receipt.txt"));
    }

    [Fact]
    public async Task Cached_images_are_dropped_when_the_file_changes()
    {
        var p = await host.CreateProjectAsync("Image cache");
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets", new { name = "products" })).EnsureSuccessStatusCode();
        var url = $"/v1/projects/{p.Id}/buckets/products/files/mug.png";
        await UploadAsync(p.Owner, url, Photo(200, 100, left: SKColors.Red, right: SKColors.Red), "image/png");
        string Blob() { var name = ""; host.WithDb(p.Id, db => name = db.Files.Single(f => f.ProjectId == p.Id && f.Path == "mug.png").BlobName); return name; }
        string Cache(string blob) => Path.Combine(host.StorageRoot, "transforms", p.Id, blob);

        var firstBlob = Blob();
        var first = await p.Owner.GetByteArrayAsync($"{url}?width=50");
        Assert.True(Close(PixelAt(first, 25, 12), SKColors.Red));
        Assert.Single(ResumableUploadTests.FilesIn(Cache(firstBlob)));
        Assert.Equal(first, await p.Owner.GetByteArrayAsync($"{url}?width=50")); // From the cache.
        await p.Owner.GetByteArrayAsync($"{url}?width=60");
        Assert.Equal(2, ResumableUploadTests.FilesIn(Cache(firstBlob)).Length);

        // A new version: new images, and the old ones are gone.
        await UploadAsync(p.Owner, url, Photo(300, 100, left: SKColors.Blue, right: SKColors.Blue), "image/png");
        var second = await p.Owner.GetByteArrayAsync($"{url}?width=50");
        Assert.Equal((50, 17, SKEncodedImageFormat.Png), Measure(second));
        Assert.True(Close(PixelAt(second, 25, 8), SKColors.Blue));
        Assert.Empty(ResumableUploadTests.FilesIn(Cache(firstBlob)));
        var secondBlob = Blob();
        Assert.Single(ResumableUploadTests.FilesIn(Cache(secondBlob)));

        // Deleting the file deletes its images.
        (await p.Owner.DeleteAsync(url)).EnsureSuccessStatusCode();
        Assert.Empty(ResumableUploadTests.FilesIn(Cache(secondBlob)));
    }
}
