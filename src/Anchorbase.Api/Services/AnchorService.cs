using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Services;

public sealed record AnchorDto(long Seq, string Hash, DateTime At, string KeyId, string Signature, string Payload, string? Location)
{
    public static AnchorDto From(AuditAnchor a) => new(a.Seq, a.Hash, a.At, a.KeyId, a.Signature, a.Payload, a.Location);
}

/// <summary>What checking the anchors found: each signature, and whether the live log still has each anchored hash.</summary>
public sealed record AnchorCheck(bool Valid, int Anchors, int Published, IReadOnlyList<string> Problems);

/// <summary>
/// The keys that sign audit anchors, and the store anchors are published to. One per server: the private key is read
/// (or made) once, from configuration or from the control database.
/// </summary>
public sealed class AnchorKeys(IServiceScopeFactory scopes, IOptions<AnchorOptions> options, IDataProtectionProvider protection, IBlobStore regionBlobs)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private (string Id, ECDsa Key)? _current;
    private readonly Lazy<IBlobStore?> _store = new(() => MakeStore(options.Value, regionBlobs));
    private IDataProtector Protector => protection.CreateProtector("Anchorbase.AnchorKeys.v1");

    /// <summary>Where anchors are published, or null when they are only kept in the project's database.</summary>
    public IBlobStore? Store => _store.Value;

    /// <summary>The key that signs new anchors.</summary>
    public async Task<(string Id, ECDsa Key)> CurrentAsync(CancellationToken ct)
    {
        if (_current is { } k) return k;
        await _lock.WaitAsync(ct);
        try
        {
            if (_current is { } again) return again;
            if (options.Value.Anchors.SigningKeyPem is { Length: > 0 } pem)
            {
                var key = ECDsa.Create();
                key.ImportFromPem(pem);
                _current = (IdOf(key), key);
                return _current.Value;
            }

            using var scope = scopes.CreateScope();
            var control = scope.ServiceProvider.GetRequiredService<ControlDb>();
            var stored = await control.AnchorSigningKeys.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
            if (stored is null)
            {
                var made = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                stored = new AnchorSigningKey
                {
                    Id = IdOf(made), PublicKeyPem = made.ExportSubjectPublicKeyInfoPem(),
                    PrivateKeyProtected = Protector.Protect(made.ExportPkcs8PrivateKeyPem()), CreatedAt = Clock.Now(),
                };
                control.AnchorSigningKeys.Add(stored);
                try { await control.SaveChangesAsync(ct); }
                catch (DbUpdateException)
                {
                    // Another server made one at the same moment: use the oldest, as every server will.
                    control.ChangeTracker.Clear();
                    stored = await control.AnchorSigningKeys.AsNoTracking().OrderBy(x => x.CreatedAt).ThenBy(x => x.Id).FirstAsync(ct);
                }
            }

            var privateKey = ECDsa.Create();
            privateKey.ImportFromPem(Protector.Unprotect(stored.PrivateKeyProtected));
            _current = (stored.Id, privateKey);
            return _current.Value;
        }
        finally
        {
            _lock.Release();
        }
    }

    /// <summary>Every public key that has signed anchors here: the current one, and any kept in the control database.</summary>
    public async Task<IReadOnlyDictionary<string, ECDsa>> AllAsync(CancellationToken ct)
    {
        var all = new Dictionary<string, ECDsa>(StringComparer.Ordinal);
        var (id, key) = await CurrentAsync(ct);
        all[id] = key;
        using var scope = scopes.CreateScope();
        foreach (var k in await scope.ServiceProvider.GetRequiredService<ControlDb>().AnchorSigningKeys.AsNoTracking().ToListAsync(ct))
        {
            if (all.ContainsKey(k.Id)) continue;
            var pub = ECDsa.Create();
            pub.ImportFromPem(k.PublicKeyPem);
            all[k.Id] = pub;
        }

        return all;
    }

    /// <summary>The public keys as a JSON Web Key Set, for anyone checking anchors without this server.</summary>
    public async Task<object> JwksAsync(CancellationToken ct) => new
    {
        keys = (await AllAsync(ct)).Select(kv =>
        {
            var p = kv.Value.ExportParameters(false);
            return new { kty = "EC", crv = "P-256", alg = "ES256", use = "sig", kid = kv.Key, x = Base64Url(p.Q.X!), y = Base64Url(p.Q.Y!) };
        }).ToList(),
    };

    private static string IdOf(ECDsa key) => "ak_" + Convert.ToHexStringLower(SHA256.HashData(key.ExportSubjectPublicKeyInfo()))[..16];

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static byte[] FromBase64Url(string s)
    {
        var t = s.Replace('-', '+').Replace('_', '/');
        return Convert.FromBase64String(t + new string('=', (4 - t.Length % 4) % 4));
    }

    private static IBlobStore? MakeStore(AnchorOptions o, IBlobStore region) =>
        BlobStores.Make(o.Anchors.Store, o.Anchors.Blobs, o.Anchors.Folder, region, "Anchorbase:Anchors");
}

/// <summary>Signs the audit chain's head, keeps the anchor, publishes it (never overwriting), and checks anchors later.</summary>
public sealed class AnchorService(AnchorDb db, ProjectWriter writer, AnchorKeys keys, IOptions<AnchorOptions> options, IHttpClientFactory http, ILogger<AnchorService> log)
{
    public static string KeyFor(string projectId, long seq) => $"anchors/{projectId}/{seq:D12}.json";

    /// <summary>Anchors the head as it is now. Returns the anchor (an existing one when the head has not moved).</summary>
    public async Task<AnchorDto?> PublishAsync(string projectId, CancellationToken ct)
    {
        var p = await db.Projects.AsNoTracking().Where(x => x.Id == projectId).Select(x => new { x.LastSeq, x.LastAuditHash, x.Region }).SingleAsync(ct);
        if (p.LastSeq == 0) return null;
        if (await db.AuditAnchors.AsNoTracking().SingleOrDefaultAsync(a => a.ProjectId == projectId && a.Seq == p.LastSeq, ct) is { } done) return AnchorDto.From(done);

        var (kid, key) = await keys.CurrentAsync(ct);
        var at = Clock.Now();
        var payload = Payload(projectId, p.Region, p.LastSeq, p.LastAuditHash, at);
        var signature = AnchorKeys.Base64Url(key.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation));
        var document = Document(payload, kid, signature);

        string? location = null;
        if (keys.Store is { } store)
        {
            var name = KeyFor(projectId, p.LastSeq);
            // Write-once: an anchor already there is never replaced.
            if (!await store.ExistsAsync(name, ct))
            {
                using var content = new MemoryStream(Encoding.UTF8.GetBytes(document));
                await store.WriteAsync(name, content, "application/json", ct);
            }

            location = store.Describe(name);
        }

        if (options.Value.Anchors.WebhookUrl is { Length: > 0 } url)
        {
            try
            {
                using var body = new StringContent(document, Encoding.UTF8, "application/json");
                (await http.CreateClient(Notifier.HttpClientName).PostAsync(url, body, ct)).EnsureSuccessStatusCode();
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            {
                log.LogWarning(e, "Could not send the anchor for {Project} to the anchor webhook", projectId);
            }
        }

        var row = new AuditAnchor { ProjectId = projectId, Seq = p.LastSeq, Hash = p.LastAuditHash, At = at, Payload = payload, KeyId = kid, Signature = signature, Location = location };
        await writer.WriteAsync(projectId, async scope =>
        {
            if (await scope.Db.AuditAnchors.AnyAsync(a => a.ProjectId == projectId && a.Seq == row.Seq, ct)) return false;
            scope.Db.AuditAnchors.Add(row);
            scope.MarkChanged();
            return true;
        }, ct);
        return AnchorDto.From(row);
    }

    public async Task<IReadOnlyList<AnchorDto>> ListAsync(string projectId, int limit, CancellationToken ct) =>
        (await db.AuditAnchors.AsNoTracking().Where(a => a.ProjectId == projectId).OrderByDescending(a => a.Seq).Take(Math.Clamp(limit, 1, 1000)).ToListAsync(ct))
        .Select(AnchorDto.From).ToList();

    /// <summary>
    /// Checks every anchor: kept here and, more to the point, published outside, where the database cannot reach. Each
    /// must carry a good signature, and the live log must still hold the hash it anchored at that sequence number.
    /// </summary>
    public async Task<AnchorCheck> VerifyAsync(string projectId, CancellationToken ct)
    {
        var all = await keys.AllAsync(ct);
        var problems = new List<string>();
        var rows = await db.AuditAnchors.AsNoTracking().Where(a => a.ProjectId == projectId).OrderBy(a => a.Seq).ToListAsync(ct);
        foreach (var a in rows) await CheckAsync(Document(a.Payload, a.KeyId, a.Signature), "kept here", projectId, all, problems, ct);

        var published = 0;
        if (keys.Store is { } store)
        {
            var bySeq = rows.ToDictionary(a => a.Seq);
            await foreach (var name in store.ListAsync($"anchors/{projectId}/", ct))
            {
                published++;
                string text;
                await using (var s = await store.OpenReadAsync(name, ct))
                using (var reader = new StreamReader(s)) text = await reader.ReadToEndAsync(ct);
                var seq = await CheckAsync(text, $"published ({name})", projectId, all, problems, ct);
                if (seq is { } n && !bySeq.ContainsKey(n)) problems.Add($"The anchor of entry {n} is published but missing from the database.");
            }
        }

        return new AnchorCheck(problems.Count == 0, rows.Count, published, problems);
    }

    /// <summary>Checks one anchor document. Returns the sequence number it anchors, when it can be read.</summary>
    private async Task<long?> CheckAsync(string document, string where, string projectId, IReadOnlyDictionary<string, ECDsa> all, List<string> problems, CancellationToken ct)
    {
        try
        {
            var doc = JsonNode.Parse(document)!;
            var payload = doc["payload"]!.GetValue<string>();
            var kid = doc["kid"]!.GetValue<string>();
            var signature = AnchorKeys.FromBase64Url(doc["signature"]!.GetValue<string>());
            var body = JsonNode.Parse(payload)!;
            var seq = body["seq"]!.GetValue<long>();
            var hash = body["hash"]!.GetValue<string>();
            if (body["project"]?.GetValue<string>() != projectId) { problems.Add($"An anchor {where} names another project."); return seq; }
            if (!all.TryGetValue(kid, out var key)) { problems.Add($"The anchor of entry {seq} ({where}) is signed with a key this server does not know ({kid})."); return seq; }
            if (!key.VerifyData(Encoding.UTF8.GetBytes(payload), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
            {
                problems.Add($"The anchor of entry {seq} ({where}) has a signature that does not match.");
                return seq;
            }

            var live = await db.AuditEntries.AsNoTracking().Where(e => e.ProjectId == projectId && e.Seq == seq).Select(e => e.Hash).FirstOrDefaultAsync(ct);
            if (live is null) problems.Add($"Entry {seq}, anchored {where}, is no longer in the audit log.");
            else if (live != hash) problems.Add($"Entry {seq} no longer has the hash anchored {where}: the log was rewritten.");
            return seq;
        }
        catch (Exception e) when (e is JsonException or NullReferenceException or InvalidOperationException or FormatException or CryptographicException)
        {
            problems.Add($"An anchor {where} could not be read.");
            return null;
        }
    }

    /// <summary>The signed text, written field by field in a fixed order so it reads the same everywhere.</summary>
    public static string Payload(string projectId, string region, long seq, string hash, DateTime at)
    {
        using var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteNumber("v", 1);
            w.WriteString("project", projectId);
            w.WriteString("region", region);
            w.WriteNumber("seq", seq);
            w.WriteString("hash", hash);
            w.WriteString("at", Clock.Format(at));
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string Document(string payload, string kid, string signature) =>
        new JsonObject { ["payload"] = payload, ["alg"] = "ES256", ["kid"] = kid, ["signature"] = signature }.ToJsonString();
}
