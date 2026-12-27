using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Storage;
using Anchorbase.Api.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Anchorbase.Tests;

/// <summary>Resumable uploads (tus): parts, resuming, ending, expiry, and the rules every upload meets.</summary>
public sealed class ResumableUploadTests(TestHost host) : IClassFixture<TestHost>
{
    private static readonly byte[] Invoice = Encoding.UTF8.GetBytes("INVOICE 2026-0042\nTotal: 1,250.00 NZD\n");

    // ---------------------------------------------------------------- tus helpers

    internal static string Meta(params (string Key, string Value)[] pairs) =>
        string.Join(',', pairs.Select(p => $"{p.Key} {Convert.ToBase64String(Encoding.UTF8.GetBytes(p.Value))}"));

    internal static HttpRequestMessage Tus(HttpMethod method, string url, byte[]? body = null)
    {
        var req = new HttpRequestMessage(method, url);
        req.Headers.Add("Tus-Resumable", "1.0.0");
        if (body is not null)
        {
            req.Content = new ByteArrayContent(body);
            req.Content.Headers.ContentType = new MediaTypeHeaderValue("application/offset+octet-stream");
        }

        return req;
    }

    /// <summary>Starts an upload and returns its address (the path part of Location).</summary>
    internal static async Task<string> CreateAsync(HttpClient client, string endpoint, long length, string bucket, string path,
        string? contentType = "text/plain", HttpStatusCode expect = HttpStatusCode.Created, Action<HttpRequestMessage>? tweak = null)
    {
        var req = Tus(HttpMethod.Post, endpoint);
        req.Headers.Add("Upload-Length", length.ToString());
        var meta = new List<(string, string)> { ("bucketName", bucket), ("objectName", path) };
        if (contentType is not null) meta.Add(("contentType", contentType));
        req.Headers.Add("Upload-Metadata", Meta([.. meta]));
        tweak?.Invoke(req);
        var res = await client.SendAsync(req);
        Assert.True(res.StatusCode == expect, $"{res.StatusCode}: {await res.Content.ReadAsStringAsync()}");
        return res.Headers.Location is { } location ? location.AbsolutePath : "";
    }

    internal static async Task<HttpResponseMessage> PatchAsync(HttpClient client, string upload, long offset, byte[] bytes)
    {
        var req = Tus(HttpMethod.Patch, upload, bytes);
        req.Headers.Add("Upload-Offset", offset.ToString());
        return await client.SendAsync(req);
    }

    internal static async Task<long?> OffsetAsync(HttpClient client, string upload)
    {
        var res = await client.SendAsync(Tus(HttpMethod.Head, upload));
        return res.StatusCode == HttpStatusCode.OK ? long.Parse(res.Headers.GetValues("Upload-Offset").Single()) : null;
    }

    internal static string[] FilesIn(string dir) => Directory.Exists(dir) ? Directory.GetFiles(dir, "*", SearchOption.AllDirectories) : [];

    private static string Endpoint(string projectId) => $"/v1/projects/{projectId}/storage/upload/resumable";

    private static async Task BucketAsync(TestHost.NewProject p, string name, object? extra = null)
    {
        var body = new JsonObject { ["name"] = name };
        if (extra is not null) foreach (var (k, v) in JsonNode.Parse(System.Text.Json.JsonSerializer.Serialize(extra, HttpExtensions.Web))!.AsObject()) body[k] = v?.DeepClone();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/buckets", body)).EnsureSuccessStatusCode();
    }

    // ---------------------------------------------------------------- Tests

    [Fact]
    public async Task An_upload_in_parts_becomes_a_file_only_when_its_last_byte_is_in()
    {
        var p = await host.CreateProjectAsync("Resumable");
        await BucketAsync(p, "invoices", new { maxBytes = 1000, allowedTypes = new[] { "text/plain", "application/pdf" } });
        var files = $"/v1/projects/{p.Id}/buckets/invoices/files";

        // The server says what it supports, and refuses clients of another version.
        var options = await host.CreateClient().SendAsync(new HttpRequestMessage(HttpMethod.Options, "/storage/v1/upload/resumable"));
        Assert.Equal(HttpStatusCode.NoContent, options.StatusCode);
        Assert.Equal("1.0.0", options.Headers.GetValues("Tus-Version").Single());
        Assert.Contains("creation-with-upload", options.Headers.GetValues("Tus-Extension").Single());
        var old = new HttpRequestMessage(HttpMethod.Post, Endpoint(p.Id));
        old.Headers.Add("Upload-Length", "5");
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await p.Owner.SendAsync(old)).StatusCode);

        var upload = await CreateAsync(p.Owner, Endpoint(p.Id), Invoice.Length, "invoices", "2026/inv-0042.txt",
            tweak: r => r.Headers.Add("Upload-Metadata", "cacheControl " + Convert.ToBase64String("3600"u8.ToArray())));
        Assert.StartsWith(Endpoint(p.Id) + "/up_", upload);
        Assert.Equal(0, await OffsetAsync(p.Owner, upload));
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"{files}/2026/inv-0042.txt")).StatusCode);

        var head = await p.Owner.SendAsync(Tus(HttpMethod.Head, upload));
        Assert.Equal(Invoice.Length.ToString(), head.Headers.GetValues("Upload-Length").Single());
        Assert.True(head.Headers.CacheControl?.NoStore);
        Assert.True(head.Headers.Contains("Upload-Expires"));

        var first = await PatchAsync(p.Owner, upload, 0, Invoice[..10]);
        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal("10", first.Headers.GetValues("Upload-Offset").Single());

        // The wrong offset, the wrong content type, and bytes past the end are refused.
        Assert.Equal(HttpStatusCode.Conflict, (await PatchAsync(p.Owner, upload, 4, Invoice[4..])).StatusCode);
        var wrongType = Tus(HttpMethod.Patch, upload);
        wrongType.Headers.Add("Upload-Offset", "10");
        wrongType.Content = new ByteArrayContent(Invoice[10..]);
        wrongType.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, (await p.Owner.SendAsync(wrongType)).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await PatchAsync(p.Owner, upload, 10, [.. Invoice[10..], .. "extra"u8.ToArray()])).StatusCode);
        Assert.Equal(10, await OffsetAsync(p.Owner, upload));
        Assert.Empty((await (await p.Owner.GetAsync(files)).Json()).AsArray());

        var last = await PatchAsync(p.Owner, upload, 10, Invoice[10..]);
        Assert.Equal(HttpStatusCode.NoContent, last.StatusCode);
        Assert.Equal(Invoice.Length.ToString(), last.Headers.GetValues("Upload-Offset").Single());
        var sha = Convert.ToHexStringLower(SHA256.HashData(Invoice));
        Assert.Equal(sha, last.Headers.GetValues("X-Anchorbase-Sha256").Single());

        var download = await p.Owner.GetAsync($"{files}/2026/inv-0042.txt");
        Assert.Equal(Invoice, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(TimeSpan.FromHours(1), download.Headers.CacheControl?.MaxAge);
        Assert.Null(await OffsetAsync(p.Owner, upload)); // Finished uploads are gone.
        Assert.DoesNotContain(Directory.EnumerateFiles(host.StorageRoot, "*", SearchOption.AllDirectories),
            f => f.Contains(Path.Combine("resumable", p.Id), StringComparison.Ordinal));

        // Supabase's path takes the project from the key; the first bytes may come with the creation.
        var whole = Tus(HttpMethod.Post, "/storage/v1/upload/resumable", Invoice);
        whole.Headers.Add("Upload-Length", Invoice.Length.ToString());
        whole.Headers.Add("Upload-Metadata", Meta(("bucketName", "invoices"), ("objectName", "2026/inv-0043.txt"), ("contentType", "text/plain")));
        var created = await p.Owner.SendAsync(whole);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(Invoice.Length.ToString(), created.Headers.GetValues("Upload-Offset").Single());
        Assert.StartsWith("/storage/v1/upload/resumable/up_", created.Headers.Location!.AbsolutePath);
        Assert.Equal(Invoice, await p.Owner.GetByteArrayAsync($"{files}/2026/inv-0043.txt"));

        // Upsert: a file already there is replaced (a new version), unless x-upsert is false.
        await CreateAsync(p.Owner, Endpoint(p.Id), 4, "invoices", "2026/inv-0043.txt", expect: HttpStatusCode.Conflict,
            tweak: r => r.Headers.Add("x-upsert", "false"));
        var again = await CreateAsync(p.Owner, Endpoint(p.Id), 4, "invoices", "2026/inv-0043.txt");
        (await PatchAsync(p.Owner, again, 0, "paid"u8.ToArray())).EnsureSuccessStatusCode();
        var put = new HttpRequestMessage(HttpMethod.Put, $"{files}/2026/inv-0043.txt") { Content = new ByteArrayContent(Invoice) };
        put.Content.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        put.Headers.Add("x-upsert", "false");
        Assert.Equal(HttpStatusCode.Conflict, (await p.Owner.SendAsync(put)).StatusCode); // The same for a plain upload.
        var listed = (await (await p.Owner.GetAsync(files)).Json()).AsArray();
        Assert.Equal(2, listed.Single(f => f!["path"]!.GetValue<string>() == "2026/inv-0043.txt")!["version"]!.GetValue<long>());

        // The bucket's limits hold when the upload starts.
        await CreateAsync(p.Owner, Endpoint(p.Id), 5000, "invoices", "big.txt", expect: HttpStatusCode.RequestEntityTooLarge);
        await CreateAsync(p.Owner, Endpoint(p.Id), 10, "invoices", "photo.png", "image/png", expect: HttpStatusCode.UnsupportedMediaType);
        await CreateAsync(p.Owner, Endpoint(p.Id), 10, "invoices", "../escape.txt", expect: HttpStatusCode.UnprocessableEntity);
        await CreateAsync(p.Owner, Endpoint(p.Id), 10, "receipts", "a.txt", expect: HttpStatusCode.NotFound);

        // Each finished upload is in the audit log like any other.
        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit")).Json()).AsArray()
            .Where(e => e!["action"]!.GetValue<string>() == "file.uploaded").ToList();
        Assert.Equal(3, audit.Count);
        Assert.All(audit, e => Assert.Equal("resumable", e!["detail"]!.GetValue<string>()));
        Assert.Equal(sha, audit[0]!["after"]!["sha256"]!.GetValue<string>());
    }

    [Fact]
    public async Task An_upload_can_be_ended_and_expired_ones_are_swept_away()
    {
        var p = await host.CreateProjectAsync("Ending");
        await BucketAsync(p, "receipts");
        string PartsOf(string upload) => Path.Combine(host.StorageRoot, "resumable", p.Id, upload.Split('/').Last());

        var ended = await CreateAsync(p.Owner, Endpoint(p.Id), 100, "receipts", "r1.txt");
        (await PatchAsync(p.Owner, ended, 0, new byte[40])).EnsureSuccessStatusCode();
        Assert.Single(Directory.GetFiles(PartsOf(ended)));
        Assert.Equal(HttpStatusCode.NoContent, (await p.Owner.SendAsync(Tus(HttpMethod.Delete, ended))).StatusCode);
        Assert.Null(await OffsetAsync(p.Owner, ended));
        Assert.Empty(FilesIn(PartsOf(ended)));
        Assert.Equal(HttpStatusCode.NotFound, (await PatchAsync(p.Owner, ended, 40, new byte[60])).StatusCode);

        var stale = await CreateAsync(p.Owner, Endpoint(p.Id), 100, "receipts", "r2.txt");
        (await PatchAsync(p.Owner, stale, 0, new byte[30])).EnsureSuccessStatusCode();
        var id = stale.Split('/').Last();
        host.WithDb(p.Id, db => db.ResumableUploads.Where(u => u.Id == id)
            .ExecuteUpdate(s => s.SetProperty(u => u.ExpiresAt, DateTime.UtcNow.AddMinutes(-1))));
        Assert.Equal(HttpStatusCode.Gone, (await p.Owner.SendAsync(Tus(HttpMethod.Head, stale))).StatusCode);
        Assert.Equal(HttpStatusCode.Gone, (await PatchAsync(p.Owner, stale, 30, new byte[70])).StatusCode);

        Assert.True(await host.Services.GetRequiredService<ResumableSweeper>().RunOnceAsync(default) >= 1);
        Assert.Empty(FilesIn(PartsOf(stale)));
        host.WithDb(p.Id, db =>
        {
            Assert.False(db.ResumableUploads.Any(u => u.Id == id));
            Assert.False(db.ResumableUploadParts.Any(u => u.UploadId == id));
        });
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.SendAsync(Tus(HttpMethod.Head, stale))).StatusCode);
    }

    [Fact]
    public async Task Grants_and_app_user_rules_hold_when_an_upload_starts_and_when_it_ends()
    {
        var p = await host.CreateProjectAsync("Resumable rules");
        await BucketAsync(p, "photos");
        await BucketAsync(p, "avatars");

        // Agents: a grant on the bucket, with no approval, and only the key that started an upload may go on with it.
        var reader = await host.CreateAgentAsync(p, new { name = "reader", kind = "agent", grants = new[] { new { collection = "bucket:photos", read = true } } });
        await CreateAsync(reader, Endpoint(p.Id), 5, "photos", "a.txt", expect: HttpStatusCode.Forbidden);
        var gated = await host.CreateAgentAsync(p, new
        {
            name = "gated", kind = "agent", grants = new[] { new { collection = "bucket:photos", read = true, write = true, requireApproval = true } },
        });
        // A key whose uploads need approval: the upload finishes, then waits for a person (UploadApprovalTests).
        var heldUpload = await CreateAsync(gated, Endpoint(p.Id), 5, "photos", "a.txt");
        var finished = await PatchAsync(gated, heldUpload, 0, new byte[5]);
        Assert.Equal(HttpStatusCode.NoContent, finished.StatusCode);
        Assert.StartsWith("chg_", finished.Headers.GetValues("X-Anchorbase-Proposal").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"/v1/projects/{p.Id}/buckets/photos/files/a.txt")).StatusCode);

        var made = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/keys", new
        {
            name = "uploader", kind = "agent", grants = new[] { new { collection = "bucket:photos", read = true, write = true, requireApproval = false } },
        })).Json();
        var uploader = host.As(made["secret"]!.GetValue<string>());
        var keyId = made["key"]!["id"]!.GetValue<string>();
        var upload = await CreateAsync(uploader, $"/storage/v1/upload/resumable", 10, "photos", "shelf/sku-001.txt");
        Assert.Equal(HttpStatusCode.NotFound, (await PatchAsync(reader, upload, 0, new byte[10])).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.SendAsync(Tus(HttpMethod.Head, upload))).StatusCode);
        (await PatchAsync(uploader, upload, 0, new byte[4])).EnsureSuccessStatusCode();

        // The grant is taken away part way: the last part is refused, and the upload with it.
        (await p.Owner.PatchAsJsonAsync($"/v1/projects/{p.Id}/keys/{keyId}", new
        {
            grants = new[] { new { collection = "bucket:photos", read = true, write = false } },
        })).EnsureSuccessStatusCode();
        var refused = await PatchAsync(uploader, upload, 4, new byte[6]);
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Null(await OffsetAsync(uploader, upload));
        Assert.Equal(HttpStatusCode.NotFound, (await p.Owner.GetAsync($"/v1/projects/{p.Id}/buckets/photos/files/shelf/sku-001.txt")).StatusCode);

        // App users: their own folder only, on either path.
        var config = await p.Owner.PutAsJsonAsync($"/v1/projects/{p.Id}/auth-config", new
        {
            enabled = true, confirmEmail = false,
            storageRules = new object[] { new { bucket = "avatars", read = "own", write = "own" } },
        });
        Assert.True(config.IsSuccessStatusCode, await config.Content.ReadAsStringAsync());
        var publicKey = (await config.Json())["publicKey"]!.GetValue<string>();
        var signup = await (await host.CreateClient().PostAsJsonAsync($"/v1/projects/{p.Id}/auth/signup", new { email = "ana@uploads.test", password = "a long enough passphrase" })).Json();
        var aliceId = signup["user"]!["id"]!.GetValue<string>();
        var alice = host.As(signup["accessToken"]!.GetValue<string>());

        await CreateAsync(alice, Endpoint(p.Id), 5, "avatars", "someone-else/me.png", "image/png", expect: HttpStatusCode.Forbidden);
        await CreateAsync(alice, Endpoint(p.Id), 5, "photos", $"{aliceId}/me.png", "image/png", expect: HttpStatusCode.Forbidden);
        await CreateAsync(host.As(publicKey), Endpoint(p.Id), 5, "avatars", "anon/me.png", "image/png", expect: HttpStatusCode.Forbidden);
        var mine = await CreateAsync(alice, "/storage/v1/upload/resumable", 5, "avatars", $"{aliceId}/me.png", "image/png");
        (await PatchAsync(alice, mine, 0, "hello"u8.ToArray())).EnsureSuccessStatusCode();
        Assert.Equal("hello", await alice.GetStringAsync($"/v1/projects/{p.Id}/buckets/avatars/files/{aliceId}/me.png"));
    }

    [Fact]
    public async Task The_quota_is_checked_again_when_an_upload_finishes()
    {
        using var limited = new TestHost();
        var (browser, orgId) = await limited.SignUpAsync($"u{Guid.NewGuid():N}"[..12] + "@quota.test", "Tight Files Ltd");
        (await limited.As(TestHost.AdminKey).PutAsJsonAsync($"/v1/admin/orgs/{orgId}/limits", new { maxStorageBytesPerProject = 16 })).EnsureSuccessStatusCode();
        var created = await browser.PostAsJsonAsync($"/v1/orgs/{orgId}/projects", new { name = "Receipts" });
        created.EnsureSuccessStatusCode();
        var projectId = (await created.Json())["id"]!.GetValue<string>();
        var api = $"/v1/projects/{projectId}";
        (await browser.PostAsJsonAsync($"{api}/buckets", new { name = "receipts" })).EnsureSuccessStatusCode();

        // Too big for the quota from the start.
        await CreateAsync(browser, Endpoint(projectId), 20, "receipts", "big.txt", expect: HttpStatusCode.Forbidden);

        // Fits when it starts; another upload takes the room while it is on its way.
        var upload = await CreateAsync(browser, Endpoint(projectId), 10, "receipts", "r1.txt");
        (await PatchAsync(browser, upload, 0, new byte[3])).EnsureSuccessStatusCode();
        var put = new ByteArrayContent(new byte[12]);
        put.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        Assert.Equal(HttpStatusCode.Created, (await browser.PutAsync($"{api}/buckets/receipts/files/other.txt", put)).StatusCode);
        var last = await PatchAsync(browser, upload, 3, new byte[7]);
        Assert.Equal(HttpStatusCode.Forbidden, last.StatusCode);
        Assert.Equal("quota", (await last.Json())["error"]!.GetValue<string>());
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync($"{api}/buckets/receipts/files/r1.txt")).StatusCode);
        Assert.Null(await OffsetAsync(browser, upload));
        Assert.Equal(12, (await (await browser.GetAsync($"{api}/usage")).Json())["storageBytes"]!.GetValue<long>());
    }

    [Fact]
    public async Task An_upload_goes_on_after_a_restart_and_after_a_dropped_connection()
    {
        var first = new TestHost();
        first.Settings["Anchorbase:Storage:Resumable:MaxPendingPerProject"] = "2";
        try
        {
            var p = await first.CreateProjectAsync("Restart");
            await BucketAsync(p, "catalogue");
            var photo = RandomNumberGenerator.GetBytes(64 * 1024);
            var upload = await CreateAsync(p.Owner, Endpoint(p.Id), photo.Length, "catalogue", "products/kettle.bin", "application/octet-stream");
            (await PatchAsync(p.Owner, upload, 0, photo[..20_000])).EnsureSuccessStatusCode();

            // Only so many unfinished uploads at once.
            var other = await CreateAsync(p.Owner, Endpoint(p.Id), 10, "catalogue", "products/two.bin");
            await CreateAsync(p.Owner, Endpoint(p.Id), 10, "catalogue", "products/three.bin", expect: HttpStatusCode.TooManyRequests);
            Assert.Equal(HttpStatusCode.NoContent, (await p.Owner.SendAsync(Tus(HttpMethod.Delete, other))).StatusCode);

            // A new server over the same database and files: nothing it needs was only in the first one's memory.
            using var second = new TestHost { SharedWith = first };
            second.Settings["Anchorbase:StorageRoot"] = first.StorageRoot;
            var owner = second.As(p.OwnerKey);
            Assert.Equal(20_000, await OffsetAsync(owner, upload));

            // The connection drops part way through a part: what arrived is kept, and the client goes on from there.
            // (The test server cannot drop a connection half way, so the request body is handed over directly.)
            var id = upload.Split('/').Last();
            var ownerId = "";
            second.WithDb(p.Id, db => ownerId = db.ResumableUploads.Single(u => u.Id == id).OwnerId);
            using (var scope = second.Services.GetRequiredService<IServiceScopeFactory>().CreateProjectScope(p.Id))
            {
                var uploads = scope.ServiceProvider.GetRequiredService<ResumableUploads>();
                var owner0 = new Anchorbase.Api.Security.Principal(ownerId, "owner", Anchorbase.Api.Security.PrincipalKind.Owner, p.Id, []);
                var cut = await uploads.AppendAsync(owner0, p.Id, id, 20_000, new DroppingStream(photo[20_000..], dropAfter: 30_000), default);
                Assert.Equal(50_000, cut.Upload.Offset);
                Assert.Null(cut.File);
            }

            var at = await OffsetAsync(owner, upload);
            Assert.Equal(50_000, at);
            var done = await PatchAsync(owner, upload, 50_000, photo[50_000..]);
            Assert.Equal(HttpStatusCode.NoContent, done.StatusCode);
            Assert.Equal(photo, await owner.GetByteArrayAsync($"/v1/projects/{p.Id}/buckets/catalogue/files/products/kettle.bin"));
        }
        finally
        {
            first.Dispose();
        }
    }

    /// <summary>A request body whose connection breaks after some bytes (a moment later, once the server is reading).</summary>
    private sealed class DroppingStream(byte[] data, int dropAfter) : Stream
    {
        private int _at;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_at >= dropAfter)
            {
                await Task.Delay(500, cancellationToken);
                throw new IOException("The connection dropped.");
            }

            var n = Math.Min(Math.Min(buffer.Length, dropAfter - _at), data.Length - _at);
            data.AsMemory(_at, n).CopyTo(buffer);
            _at += n;
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_at >= dropAfter) throw new IOException("The connection dropped.");
            var n = Math.Min(Math.Min(count, dropAfter - _at), data.Length - _at);
            Array.Copy(data, _at, buffer, offset, n);
            _at += n;
            return n;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _at; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
