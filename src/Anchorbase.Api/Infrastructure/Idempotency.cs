using System.Security.Cryptography;
using System.Text;
using Anchorbase.Api.Data;
using Anchorbase.Api.Domain;
using Anchorbase.Api.Security;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Infrastructure;

/// <summary>
/// Idempotency keys, as Stripe has them: a write to a project sent with an <c>Idempotency-Key</c> header is done once.
/// The same key again, from the same caller with the same request, gets the first answer back (marked
/// <c>Idempotent-Replayed: true</c>); with a different request it is refused; while the first is still running, a
/// second gets 409 and can retry. An agent that lost a response can retry safely. Answers are kept for a day.
/// </summary>
public static class Idempotency
{
    public const string Header = "Idempotency-Key";
    public static readonly TimeSpan KeepFor = TimeSpan.FromHours(24);
    private const int MaxStoredBody = 1 << 20;

    public static async Task MiddlewareAsync(HttpContext http, Func<Task> next)
    {
        var key = http.Request.Headers[Header].ToString();
        var write = HttpMethods.IsPost(http.Request.Method) || HttpMethods.IsPatch(http.Request.Method)
                    || HttpMethods.IsPut(http.Request.Method) || HttpMethods.IsDelete(http.Request.Method);
        if (key.Length == 0 || !write || http.GetRouteValue("projectId") is not string projectId)
        {
            await next();
            return;
        }

        if (key.Length > 200)
        {
            await Problem(http, 422, "invalid", "An Idempotency-Key is at most 200 characters.");
            return;
        }

        // Keys belong to whoever sent them: one caller's key never answers another's request.
        var actor = http.GetPrincipal()?.KeyId ?? (http.Items[Accounts.AccountApi.UserItem] as Accounts.SessionUser)?.User.Id;
        if (actor is null)
        {
            await next(); // Not signed in: the request fails on its own.
            return;
        }

        http.Request.EnableBuffering();
        string body;
        using (var reader = new StreamReader(http.Request.Body, Encoding.UTF8, leaveOpen: true)) body = await reader.ReadToEndAsync(http.RequestAborted);
        http.Request.Body.Position = 0;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{http.Request.Method} {http.Request.Path}{http.Request.QueryString}\n{body}")));

        var db = http.RequestServices.GetRequiredService<AnchorDb>();
        var ct = http.RequestAborted;
        var seen = await db.Idempotency.AsNoTracking().SingleOrDefaultAsync(r => r.ProjectId == projectId && r.ActorId == actor && r.Key == key, ct);
        if (seen is not null && seen.CreatedAt < Clock.Now().Subtract(KeepFor))
        {
            await db.Idempotency.Where(r => r.ProjectId == projectId && r.ActorId == actor && r.Key == key).ExecuteDeleteAsync(ct);
            seen = null;
        }

        if (seen is not null)
        {
            if (seen.RequestHash != hash) await Problem(http, 422, "idempotency_key_reused", "This Idempotency-Key was used for a different request. Use a new key for a new request.");
            else if (seen.CompletedAt is null) await Problem(http, 409, "in_progress", "A request with this Idempotency-Key is still being handled. Retry shortly.");
            else
            {
                http.Response.StatusCode = seen.Status;
                http.Response.Headers["Idempotent-Replayed"] = "true";
                if (seen.ContentType is not null) http.Response.ContentType = seen.ContentType;
                if (seen.Body is not null) await http.Response.WriteAsync(seen.Body, ct);
            }

            return;
        }

        // Claimed before running: of two identical requests at once, one runs and the other waits its turn.
        var record = new IdempotencyRecord { ProjectId = projectId, ActorId = actor, Key = key, RequestHash = hash, CreatedAt = Clock.Now() };
        db.Idempotency.Add(record);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException)
        {
            await Problem(http, 409, "in_progress", "A request with this Idempotency-Key is still being handled. Retry shortly.");
            return;
        }
        finally { db.Entry(record).State = EntityState.Detached; }

        var original = http.Response.Body;
        await using var buffer = new MemoryStream();
        http.Response.Body = buffer;
        var kept = false;
        try
        {
            await next();
            buffer.Position = 0;
            var text = buffer.Length <= MaxStoredBody ? Encoding.UTF8.GetString(buffer.ToArray()) : null;
            // A server error, or an answer too big to keep, is not remembered: the key can be tried again.
            if (http.Response.StatusCode < 500 && text is not null)
            {
                await db.Idempotency.Where(r => r.ProjectId == projectId && r.ActorId == actor && r.Key == key).ExecuteUpdateAsync(u => u
                    .SetProperty(r => r.Status, http.Response.StatusCode).SetProperty(r => r.ContentType, http.Response.ContentType)
                    .SetProperty(r => r.Body, text).SetProperty(r => r.CompletedAt, Clock.Now()), CancellationToken.None);
                kept = true;
            }

            buffer.Position = 0;
            await buffer.CopyToAsync(original, ct);
        }
        finally
        {
            http.Response.Body = original;
            if (!kept)
                await db.Idempotency.Where(r => r.ProjectId == projectId && r.ActorId == actor && r.Key == key).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    private static Task Problem(HttpContext http, int status, string error, string message)
    {
        http.Response.StatusCode = status;
        return http.Response.WriteAsJsonAsync(new { error, message });
    }
}
