using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Anchorbase.Api.A2a;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Realtime;
using Anchorbase.Api.Security;
using Anchorbase.Api.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Webhooks;

public sealed record WebhookDto(
    string Id, string Url, IReadOnlyList<string> Collections, bool Active, long LastSeq, int Failures,
    DateTime? NextAttemptAt, string? LastError, DateTime CreatedAt)
{
    public static WebhookDto From(Webhook w) => new(
        w.Id, w.Url, Split(w.Collections), w.Active, w.LastSeq, w.Failures, w.NextAttemptAt, w.LastError, w.CreatedAt);

    public static IReadOnlyList<string> Split(string? s) =>
        (s ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
}

public sealed record CreatedWebhook(WebhookDto Webhook, string Secret);

public sealed class WebhookService(AnchorDb db, ProjectWriter writer, IOptions<AnchorOptions> options, Security.SecretBox secrets)
{
    public async Task<IReadOnlyList<WebhookDto>> ListAsync(string projectId, CancellationToken ct) =>
        (await db.Webhooks.AsNoTracking().Where(w => w.ProjectId == projectId).OrderBy(w => w.CreatedAt).ToListAsync(ct))
        .Select(WebhookDto.From).ToList();

    public async Task<CreatedWebhook> CreateAsync(Principal owner, string projectId, string url, IReadOnlyList<string>? collections, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only an owner can add webhooks.");
        await NetworkGuard.CheckAsync(url, options.Value, ct);
        var secret = "whsec_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));

        var dto = await writer.WriteAsync(projectId, scope =>
        {
            var hook = new Webhook
            {
                Id = Ids.New("whk"),
                ProjectId = projectId,
                Url = url,
                Collections = collections is { Count: > 0 } ? string.Join(',', collections) : null,
                Secret = secrets.Protect(secret), // Encrypted at rest; shown to the owner once, now.
                // Start from now: a new webhook is not sent the project's whole history.
                LastSeq = scope.Project.LastSeq + 1,
                CreatedAt = Clock.Now(),
            };
            scope.Db.Webhooks.Add(hook);
            scope.Audit(owner.Actor, "webhook.created", detail: $"{hook.Id} to {url}" +
                (hook.Collections is null ? " for all collections" : $" for {hook.Collections}"));
            return Task.FromResult(WebhookDto.From(hook));
        }, ct);
        return new CreatedWebhook(dto, secret);
    }

    public Task<WebhookDto> SetActiveAsync(Principal owner, string projectId, string id, bool active, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only an owner can change webhooks.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var hook = await LoadAsync(scope, id, ct);
            hook.Active = active;
            if (active)
            {
                hook.Failures = 0;
                hook.NextAttemptAt = null;
            }

            scope.Audit(owner.Actor, active ? "webhook.resumed" : "webhook.paused", detail: hook.Id);
            return WebhookDto.From(hook);
        }, ct);
    }

    public Task<WebhookDto> DeleteAsync(Principal owner, string projectId, string id, CancellationToken ct)
    {
        if (!owner.IsOwner) throw new ApiError(403, "forbidden", "Only an owner can delete webhooks.");
        return writer.WriteAsync(projectId, async scope =>
        {
            var hook = await LoadAsync(scope, id, ct);
            scope.Db.Webhooks.Remove(hook);
            scope.Audit(owner.Actor, "webhook.deleted", detail: $"{hook.Id} to {hook.Url}");
            return WebhookDto.From(hook);
        }, ct);
    }

    public async Task<IReadOnlyList<WebhookDelivery>> DeliveriesAsync(string projectId, string id, CancellationToken ct) =>
        await db.WebhookDeliveries.AsNoTracking()
            .Where(d => d.ProjectId == projectId && d.WebhookId == id)
            .OrderByDescending(d => d.Id).Take(50).ToListAsync(ct);

    private static async Task<Webhook> LoadAsync(WriteScope scope, string id, CancellationToken ct) =>
        await scope.Db.Webhooks.SingleOrDefaultAsync(w => w.ProjectId == scope.Project.Id && w.Id == id, ct)
        ?? throw new ApiError(404, "not_found", $"No webhook '{id}'.");

    /// <summary>The signature header value: t=&lt;unix seconds&gt;,v1=&lt;hex HMAC-SHA256 of "t.body"&gt;.</summary>
    public static string Sign(string secret, long timestamp, string body)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret),
            Encoding.UTF8.GetBytes($"{timestamp.ToString(CultureInfo.InvariantCulture)}.{body}"));
        return $"t={timestamp.ToString(CultureInfo.InvariantCulture)},v1={Convert.ToHexStringLower(mac)}";
    }
}

/// <summary>
/// Delivers record changes to webhooks, in sequence order, from the audit log. A webhook that fails backs
/// off (doubling, up to an hour) and is paused after 20 failures in a row; it never skips a change.
/// </summary>
public sealed class WebhookDispatcher(
    IServiceScopeFactory scopes, ProjectDatabases databases, ChangeNotifier notifier, IHttpClientFactory httpFactory,
    IOptions<AnchorOptions> options, Security.SecretBox secrets, ILogger<WebhookDispatcher> log) : BackgroundService
{
    public const string HttpClientName = "webhooks";
    private const int BatchSize = 100, MaxFailures = 20;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            var changed = notifier.AnySignal();
            try
            {
                await RunOnceAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Webhook delivery pass failed");
            }

            try
            {
                await Task.WhenAny(changed, Task.Delay(TimeSpan.FromSeconds(5), stoppingToken));
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>One pass over every webhook that is due. Public so tests can drive delivery directly.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        // Every project's database in turn: each holds its own webhooks.
        await databases.ForEachAsync(db => RunOnceAsync(db, ct), ct);
    }

    private async Task RunOnceAsync(AnchorDb db, CancellationToken ct)
    {
        var now = Clock.Now();
        var due = await db.Webhooks
            .Where(w => w.Active && (w.NextAttemptAt == null || w.NextAttemptAt <= now))
            .ToListAsync(ct);

        // Unique to this pass, not just this server: two passes on one server must not share a lease either.
        var me = $"{options.Value.InstanceId}/{Guid.NewGuid():N}";
        foreach (var hook in due)
        {
            // Several servers may share this database: only the one holding a webhook's lease delivers it, so no
            // event goes out twice and order holds. A lease outlives a slow delivery; a crashed holder's expires.
            var leaseUntil = now.Add(LeaseTime);
            var claimed = await db.Webhooks
                .Where(w => w.Id == hook.Id && (w.LeaseUntil == null || w.LeaseUntil < now))
                .ExecuteUpdateAsync(u => u.SetProperty(w => w.LeaseOwner, me).SetProperty(w => w.LeaseUntil, leaseUntil), ct);
            if (claimed == 0) continue;

            try
            {
                await db.Entry(hook).ReloadAsync(ct); // Another server may have delivered since this pass read it.
                if (hook.Active && (hook.NextAttemptAt is null || hook.NextAttemptAt <= now)) await DeliverAsync(db, hook, ct);
            }
            finally
            {
                await db.Webhooks.Where(w => w.Id == hook.Id && w.LeaseOwner == me)
                    .ExecuteUpdateAsync(u => u.SetProperty(w => w.LeaseOwner, (string?)null).SetProperty(w => w.LeaseUntil, (DateTime?)null), CancellationToken.None);
            }
        }
    }

    /// <summary>Longer than one delivery can take (15 s timeout), so a lease never lapses mid-delivery.</summary>
    private static readonly TimeSpan LeaseTime = TimeSpan.FromSeconds(60);

    private async Task DeliverAsync(AnchorDb db, Webhook hook, CancellationToken ct)
    {
        var head = await db.Projects.AsNoTracking().Where(p => p.Id == hook.ProjectId).Select(p => p.LastSeq).SingleAsync(ct);
        if (hook.LastSeq >= head) return;

        var scanned = await db.AuditEntries.AsNoTracking()
            .Where(e => e.ProjectId == hook.ProjectId && e.Seq > hook.LastSeq && e.Seq <= head)
            .OrderBy(e => e.Seq).Take(500).ToListAsync(ct);
        if (scanned.Count == 0) return;

        var wanted = WebhookDto.Split(hook.Collections);
        var events = scanned
            .Where(e => e.Action.StartsWith("record.", StringComparison.Ordinal) || e.Action.StartsWith("file.", StringComparison.Ordinal))
            .Where(e => wanted.Count == 0 || (e.Collection is not null && wanted.Contains(e.Collection)))
            .Take(BatchSize)
            .ToList();

        // The last sequence this batch covers: everything scanned when it all fits, or up to the last event sent.
        var upTo = events.Count == BatchSize ? events[^1].Seq : scanned[^1].Seq;

        if (events.Count == 0)
        {
            hook.LastSeq = upTo;
            await db.SaveChangesAsync(ct);
            return;
        }

        var deliveryId = Ids.New("dlv");
        var body = JsonSerializer.Serialize(new
        {
            id = deliveryId,
            webhookId = hook.Id,
            projectId = hook.ProjectId,
            events = events.Select(e => new
            {
                seq = e.Seq,
                type = e.Action,
                collection = e.Collection,
                id = e.RecordId,
                at = Clock.Format(e.At),
                actor = new { e.ActorName, e.ActorKind },
                before = Json.Parse(e.BeforeJson),
                after = Json.Parse(e.AfterJson),
                via = e.Detail,
            }),
        }, Json.Web);

        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var watch = Stopwatch.StartNew();
        int? status = null;
        string? error = null;
        try
        {
            await NetworkGuard.CheckAsync(hook.Url, options.Value, ct);
            using var req = new HttpRequestMessage(HttpMethod.Post, hook.Url)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            };
            req.Headers.Add("X-Anchorbase-Signature", WebhookService.Sign(secrets.Unprotect(hook.Secret), timestamp, body));
            req.Headers.Add("X-Anchorbase-Webhook", hook.Id);
            req.Headers.Add("X-Anchorbase-Delivery", deliveryId);
            var client = httpFactory.CreateClient(HttpClientName);
            client.Timeout = TimeSpan.FromSeconds(15);
            using var res = await client.SendAsync(req, ct);
            status = (int)res.StatusCode;
            if (!res.IsSuccessStatusCode) error = $"HTTP {status}";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or ApiError)
        {
            error = e.Message;
        }

        var ok = error is null;
        db.WebhookDeliveries.Add(new WebhookDelivery
        {
            WebhookId = hook.Id,
            ProjectId = hook.ProjectId,
            FromSeq = events[0].Seq,
            ToSeq = events[^1].Seq,
            Count = events.Count,
            StatusCode = status,
            Succeeded = ok,
            Error = error,
            DurationMs = (int)watch.ElapsedMilliseconds,
            At = Clock.Now(),
        });

        if (ok)
        {
            hook.LastSeq = upTo;
            hook.Failures = 0;
            hook.NextAttemptAt = null;
            hook.LastError = null;
        }
        else
        {
            hook.Failures += 1;
            hook.LastError = error;
            hook.NextAttemptAt = Clock.Now().AddSeconds(Math.Min(3600, Math.Pow(2, hook.Failures)));
            if (hook.Failures >= MaxFailures) hook.Active = false;
        }

        await db.SaveChangesAsync(ct);
    }
}
