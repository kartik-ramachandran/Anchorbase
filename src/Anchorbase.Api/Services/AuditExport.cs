using System.Globalization;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Anchorbase.Api.Accounts;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Services;

/// <summary>An organisation's log entry, as the API shows it.</summary>
public sealed record OrgAuditDto(long Id, DateTime At, string ActorId, string ActorName, string Action, string? Target, string? Detail, string? Ip)
{
    public static OrgAuditDto From(OrgAuditEntry e) => new(e.Id, e.At, e.ActorId, e.ActorName, e.Action, e.Target, e.Detail, e.Ip);
}

/// <summary>A sink as the API shows it: never the header's value.</summary>
public sealed record AuditSinkDto(string Id, string Name, string Url, string Format, string? HeaderName, bool IncludeData, long Cursor, DateTime? LastSentAt, string? LastError, DateTime CreatedAt)
{
    public static AuditSinkDto From(AuditSink s) => new(s.Id, s.Name, s.Url, s.Format, s.HeaderName, s.IncludeData, s.Cursor, s.LastSentAt, s.LastError, s.CreatedAt);
}

public sealed record AuditSinkBody(string? Name, string? Url, string? Format, string? HeaderName, string? HeaderValue, bool? IncludeData, bool? FromStart);

/// <summary>Writes the organisation's log. Entries are added to the control database's context and saved with it.</summary>
public static class OrgAudit
{
    public static void Add(ControlDb db, string orgId, string actorId, string actorName, string action, string? target = null, string? detail = null, string? ip = null) =>
        db.OrgAudit.Add(new OrgAuditEntry
        {
            OrganizationId = orgId, At = Clock.Now(), ActorId = actorId, ActorName = actorName, Action = action, Target = target, Detail = detail, Ip = ip,
        });

    /// <summary>The same event in every organisation the person belongs to (sign-ins, second factor changes).</summary>
    public static async Task AddForMemberAsync(ControlDb db, User user, string action, string? detail, string? ip, CancellationToken ct)
    {
        foreach (var org in await db.Memberships.AsNoTracking().Where(m => m.UserId == user.Id).Select(m => m.OrganizationId).ToListAsync(ct))
            Add(db, org, user.Id, user.Name, action, user.Email, detail, ip);
    }
}

/// <summary>
/// Audit entries in the shapes SIEMs take: one JSON object per line (NDJSON), Splunk's HTTP Event Collector, Datadog's
/// log intake, and ArcSight's Common Event Format. Project and organisation entries share one event shape.
/// </summary>
public static class AuditExport
{
    public static readonly string[] Formats = ["ndjson", "splunk", "datadog", "cef"];

    public static JsonObject Event(string projectId, AuditEntry e, bool includeData)
    {
        var o = new JsonObject
        {
            ["source"] = "anchorbase", ["log"] = "project", ["project"] = projectId, ["seq"] = e.Seq, ["at"] = Clock.Format(e.At),
            ["actor"] = new JsonObject { ["id"] = e.ActorId, ["name"] = e.ActorName, ["kind"] = e.ActorKind },
            ["action"] = e.Action, ["collection"] = e.Collection, ["recordId"] = e.RecordId, ["detail"] = e.Detail, ["hash"] = e.Hash,
        };
        if (includeData)
        {
            o["before"] = Json.Parse(e.BeforeJson);
            o["after"] = Json.Parse(e.AfterJson);
        }

        return o;
    }

    public static JsonObject Event(OrgAuditEntry e) => new()
    {
        ["source"] = "anchorbase", ["log"] = "organisation", ["organisation"] = e.OrganizationId, ["id"] = e.Id, ["at"] = Clock.Format(e.At),
        ["actor"] = new JsonObject { ["id"] = e.ActorId, ["name"] = e.ActorName, ["kind"] = "person" },
        ["action"] = e.Action, ["target"] = e.Target, ["detail"] = e.Detail, ["ip"] = e.Ip,
    };

    /// <summary>A batch of events as one request body, and its content type.</summary>
    public static (string Body, string ContentType) Batch(string format, IReadOnlyList<JsonObject> events) => format switch
    {
        "splunk" => (string.Concat(events.Select(e => new JsonObject
        {
            ["time"] = Epoch(e), ["source"] = "anchorbase", ["sourcetype"] = $"anchorbase:{e["log"]}", ["event"] = e.DeepClone(),
        }.ToJsonString())), "application/json"),
        "datadog" => (new JsonArray(events.Select(e => (JsonNode)new JsonObject
        {
            ["ddsource"] = "anchorbase", ["service"] = "anchorbase", ["ddtags"] = $"log:{e["log"]},action:{e["action"]}",
            ["message"] = e.ToJsonString(),
        }).ToArray()).ToJsonString(), "application/json"),
        "cef" => (string.Concat(events.Select(e => Cef(e) + "\n")), "text/plain"),
        _ => (string.Concat(events.Select(e => e.ToJsonString() + "\n")), "application/x-ndjson"),
    };

    private static double Epoch(JsonObject e) =>
        DateTime.TryParse(e["at"]?.GetValue<string>(), CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var at)
            ? Math.Round((at - DateTime.UnixEpoch).TotalSeconds, 3) : 0;

    /// <summary>One event as a CEF line: CEF:0|vendor|product|version|class|name|severity|extension.</summary>
    public static string Cef(JsonObject e)
    {
        var action = e["action"]?.GetValue<string>() ?? "";
        var severity = action.Contains("fail", StringComparison.Ordinal) || action.Contains("erased", StringComparison.Ordinal)
                       || action.Contains("paused", StringComparison.Ordinal) || action.StartsWith("sso.", StringComparison.Ordinal) ? 7
            : action.StartsWith("record.", StringComparison.Ordinal) ? 3 : 5;
        var ext = new List<string>
        {
            $"rt={(long)(Epoch(e) * 1000)}", $"suser={Ext(e["actor"]?["name"])}", $"suid={Ext(e["actor"]?["id"])}",
            $"cs1Label=log cs1={Ext(e["log"])}", $"cs2Label=scope cs2={Ext(e["project"] ?? e["organisation"])}",
        };
        if (e["collection"] is not null) ext.Add($"cs3Label=table cs3={Ext(e["collection"])}");
        if (e["recordId"] is not null || e["target"] is not null) ext.Add($"cs4Label=target cs4={Ext(e["recordId"] ?? e["target"])}");
        if (e["hash"] is not null) ext.Add($"cs5Label=hash cs5={Ext(e["hash"])}");
        if (e["ip"] is not null) ext.Add($"src={Ext(e["ip"])}");
        if (e["detail"] is not null) ext.Add($"msg={Ext(e["detail"])}");
        return $"CEF:0|Anchorbase|Anchorbase|1|{Head(action)}|{Head(action.Replace('.', ' '))}|{severity}|{string.Join(' ', ext)}";
    }

    private static string Head(string s) => s.Replace("\\", "\\\\").Replace("|", "\\|");

    private static string Ext(JsonNode? n) =>
        (n?.GetValueKind() == System.Text.Json.JsonValueKind.String ? n.GetValue<string>() : n?.ToJsonString() ?? "")
        .Replace("\\", "\\\\").Replace("=", "\\=").Replace("\r", " ").Replace("\n", " ");
}

/// <summary>Adds, lists and removes sinks, for a project (in its database) or an organisation (in the control database).</summary>
public static class AuditSinks
{
    public static AuditSink Make(string ownerId, AuditSinkBody body, string by, SecretBox secrets)
    {
        if (string.IsNullOrWhiteSpace(body.Url) || !Uri.TryCreate(body.Url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != "https")
            throw new ApiError(422, "invalid", "The collector's address must be an https URL.");
        var format = (body.Format ?? "ndjson").Trim().ToLowerInvariant();
        if (!AuditExport.Formats.Contains(format)) throw new ApiError(422, "invalid", $"format is one of {string.Join(", ", AuditExport.Formats)}.");
        if (body.HeaderName is { Length: > 0 } h && (h.Contains(':') || h.Any(char.IsWhiteSpace)))
            throw new ApiError(422, "invalid", "headerName is a single header name, such as Authorization or DD-API-KEY.");
        return new AuditSink
        {
            Id = Ids.New("snk"), OwnerId = ownerId, Name = string.IsNullOrWhiteSpace(body.Name) ? uri.Host : body.Name.Trim(), Url = uri.ToString(),
            Format = format, HeaderName = string.IsNullOrWhiteSpace(body.HeaderName) ? null : body.HeaderName.Trim(),
            HeaderValueProtected = string.IsNullOrEmpty(body.HeaderValue) ? null : secrets.Protect(body.HeaderValue),
            IncludeData = body.IncludeData ?? false, CreatedAt = Clock.Now(), CreatedBy = by,
        };
    }
}

/// <summary>
/// Streams logs to their sinks as they grow: every few seconds, the entries after each sink's cursor, in batches. A
/// sink is leased while a batch is out, so two servers never send the same entries; a failed batch is tried again.
/// </summary>
public sealed class AuditForwarder(IServiceScopeFactory scopes, ProjectDatabases databases, Realtime.ChangeNotifier changes, IHttpClientFactory http, SecretBox secrets,
    IOptions<AnchorOptions> options, ILogger<AuditForwarder> log) : BackgroundService
{
    public const int BatchSize = 500;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var every = options.Value.AuditForwardSeconds;
        if (every <= 0) return;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(every));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try { await RunOnceAsync(stoppingToken, _sweep.Next(forceFull: _failing)); }
            catch (Exception e) when (e is not OperationCanceledException) { log.LogWarning(e, "Forwarding audit logs failed; trying again shortly"); }
        }
    }

    /// <summary>One pass over every sink. Tests call it directly.</summary>
    private readonly Sweep _sweep = new(Sweep.Default);
    private bool _failing; // A sink failed last time: look at every database until it is through.

    /// <summary>One pass over every sink (or those in databases changed since). Tests call it directly.</summary>
    public async Task RunOnceAsync(CancellationToken ct, DateTime? changedSince = null)
    {
        var failing = false;
        Func<Func<AnchorDb, Task>, Task> each = changedSince is { } since
            ? work => databases.ForEachChangedAsync(changes, since, work, ct)
            : work => databases.ForEachAsync(work, ct);
        await each(async db =>
        {
            foreach (var sink in await db.AuditSinks.AsNoTracking().ToListAsync(ct))
            {
                if (!await LeaseAsync(db.AuditSinks, sink.Id, ct)) continue;
                var (sent, cursor, error) = await SendAsync(sink, async () => (await db.AuditEntries.AsNoTracking()
                    .Where(e => e.ProjectId == sink.OwnerId && e.Seq > sink.Cursor).OrderBy(e => e.Seq).Take(BatchSize).ToListAsync(ct))
                    .Select(e => (e.Seq, AuditExport.Event(sink.OwnerId, e, sink.IncludeData))).ToList(), ct);
                await ReleaseAsync(db.AuditSinks, sink.Id, sent, cursor, error, ct);
                failing |= error is not null;
            }
        });

        using var scope = scopes.CreateScope();
        var control = scope.ServiceProvider.GetRequiredService<ControlDb>();
        foreach (var sink in await control.AuditSinks.AsNoTracking().ToListAsync(ct))
        {
            if (!await LeaseAsync(control.AuditSinks, sink.Id, ct)) continue;
            var (sent, cursor, error) = await SendAsync(sink, async () => (await control.OrgAudit.AsNoTracking()
                .Where(e => e.OrganizationId == sink.OwnerId && e.Id > sink.Cursor).OrderBy(e => e.Id).Take(BatchSize).ToListAsync(ct))
                .Select(e => (e.Id, AuditExport.Event(e))).ToList(), ct);
            await ReleaseAsync(control.AuditSinks, sink.Id, sent, cursor, error, ct);
            failing |= error is not null;
        }

        _failing = failing;
    }

    private static async Task<bool> LeaseAsync(DbSet<AuditSink> sinks, string id, CancellationToken ct)
    {
        var now = Clock.Now();
        return await sinks.Where(s => s.Id == id && (s.LeaseUntil == null || s.LeaseUntil < now))
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.LeaseUntil, now.AddMinutes(2)), ct) == 1;
    }

    private static Task ReleaseAsync(DbSet<AuditSink> sinks, string id, bool sent, long cursor, string? error, CancellationToken ct) => sent
        ? sinks.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.Cursor, cursor).SetProperty(s => s.LastSentAt, Clock.Now())
            .SetProperty(s => s.LastError, (string?)null).SetProperty(s => s.LeaseUntil, (DateTime?)null), ct)
        : sinks.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.LastError, error).SetProperty(s => s.LeaseUntil, (DateTime?)null), ct);

    /// <summary>Sends the next batch. Returns whether anything was sent, the new cursor, and the error if it failed.</summary>
    private async Task<(bool Sent, long Cursor, string? Error)> SendAsync(AuditSink sink, Func<Task<List<(long Key, JsonObject Event)>>> next, CancellationToken ct)
    {
        var batch = await next();
        if (batch.Count == 0) return (false, sink.Cursor, sink.LastError);
        var (body, type) = AuditExport.Batch(sink.Format, batch.Select(b => b.Event).ToList());
        using var request = new HttpRequestMessage(HttpMethod.Post, sink.Url) { Content = new StringContent(body, Encoding.UTF8) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
        if (sink.HeaderName is { } name && secrets.UnprotectOrNull(sink.HeaderValueProtected) is { } value) request.Headers.TryAddWithoutValidation(name, value);
        try
        {
            using var res = await http.CreateClient(Notifier.HttpClientName).SendAsync(request, ct);
            if (!res.IsSuccessStatusCode) return (false, sink.Cursor, $"The collector answered {(int)res.StatusCode} {res.ReasonPhrase}.");
            return (true, batch[^1].Key, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return (false, sink.Cursor, $"Could not reach the collector: {e.Message}");
        }
    }
}
