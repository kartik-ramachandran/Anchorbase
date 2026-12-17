using Anchorbase.Api.Data;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;
using Anchorbase.Api.Streams;
using Microsoft.Extensions.Options;

namespace Anchorbase.Api.Endpoints;

/// <summary>
/// Streams over HTTP: topics, publishing, reading (with long polling), consumer groups and checking a topic's chain.
/// Kafka clients reach the same topics over the Kafka protocol.
/// </summary>
public static class StreamsApi
{
    public static void MapStreams(this WebApplication app)
    {
        var s = app.MapGroup("/v1/projects/{projectId}/streams");

        Task<ProjectAccess> Access(HttpContext http, string projectId) =>
            Security.Access.ForProjectAsync(http, http.RequestServices.GetRequiredService<AnchorDb>(),
                http.RequestServices.GetRequiredService<IOptions<AnchorOptions>>().Value, projectId);

        // How to connect: the Kafka listener (if on) and the limits this deployment sets.
        s.MapGet("/info", async (string projectId, HttpContext http, IOptions<AnchorOptions> opt, Kafka.KafkaNodes nodes) =>
        {
            await Access(http, projectId);
            var o = opt.Value.Streams;
            return Results.Ok(new
            {
                kafka = new
                {
                    enabled = o.Kafka.Enabled,
                    bootstrap = o.Kafka.Enabled ? string.Join(",", nodes.Live.Select(n => $"{n.Host}:{n.Port}")) : null,
                    security = string.IsNullOrEmpty(o.Kafka.CertificatePath) ? "SASL_PLAINTEXT" : "SASL_SSL",
                    mechanism = "PLAIN",
                    username = projectId,
                    brokers = o.Kafka.Enabled ? nodes.Live.Count : 0,
                },
                limits = new { o.MaxPartitions, o.MaxMessageBytes, o.MaxMessagesPerRequest, o.DefaultRetentionHours },
            });
        });

        s.MapGet("/topics", async (string projectId, HttpContext http, StreamService streams, CancellationToken ct) =>
            Results.Ok(await streams.ListAsync((await Access(http, projectId)).Principal, projectId, ct)));

        s.MapPost("/topics", async (string projectId, TopicBody body, HttpContext http, StreamService streams, CancellationToken ct) =>
            Results.Json(await streams.CreateAsync((await Access(http, projectId)).Principal, projectId, body, ct), statusCode: 201));

        s.MapGet("/topics/{topic}", async (string projectId, string topic, HttpContext http, StreamService streams, CancellationToken ct) =>
            Results.Ok(await streams.GetAsync((await Access(http, projectId)).Principal, projectId, topic, ct)));

        s.MapPatch("/topics/{topic}", async (string projectId, string topic, TopicBody body, HttpContext http, StreamService streams, CancellationToken ct) =>
            Results.Ok(await streams.UpdateAsync((await Access(http, projectId)).Principal, projectId, topic, body, ct)));

        s.MapDelete("/topics/{topic}", async (string projectId, string topic, HttpContext http, StreamService streams, CancellationToken ct) =>
        {
            await streams.DeleteAsync((await Access(http, projectId)).Principal, projectId, topic, ct);
            return Results.NoContent();
        });

        // One message ({key, value}) or several ({messages: [...]}).
        s.MapPost("/topics/{topic}/messages", async (string projectId, string topic, PublishBody body, HttpContext http, StreamService streams, CancellationToken ct) =>
        {
            var result = await streams.PublishAsync((await Access(http, projectId)).Principal, projectId, topic, StreamService.Items(body), body.Reason, ct);
            return Results.Json(result, statusCode: result.Status == "published" ? 201 : 202);
        });

        // ?partition=&offset= | offsets=0:12,1:40 (each partition from its own offset, as "next" gave them) | from=earliest|latest|tail
        // | since=<time>, limit, wait (milliseconds, up to 30,000).
        s.MapGet("/topics/{topic}/messages", async (string projectId, string topic, int? partition, long? offset, string? offsets, string? from, DateTime? since,
            int? limit, int? wait, HttpContext http, StreamService streams, CancellationToken ct) =>
        {
            Dictionary<int, long>? resume = null;
            if (!string.IsNullOrWhiteSpace(offsets))
            {
                resume = [];
                foreach (var pair in offsets.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var bits = pair.Split(':');
                    if (bits.Length != 2 || !int.TryParse(bits[0], out var part) || !long.TryParse(bits[1], out var at))
                        throw new ApiError(422, "invalid", "offsets is partition:offset pairs, separated by commas: 0:12,1:40.");
                    resume[part] = at;
                }
            }

            return Results.Ok(await streams.ReadAsync((await Access(http, projectId)).Principal, projectId, topic, partition, offset, from, since,
                limit ?? 100, wait ?? 0, ct, resume));
        });

        s.MapGet("/topics/{topic}/verify", async (string projectId, string topic, HttpContext http, StreamService streams, CancellationToken ct) =>
        {
            var checks = await streams.VerifyAsync((await Access(http, projectId)).Principal, projectId, topic, ct);
            return Results.Ok(new { valid = checks.All(c => c.Valid), messages = checks.Sum(c => c.Checked), partitions = checks });
        });

        s.MapGet("/groups", async (string projectId, HttpContext http, ConsumerGroups groups, CancellationToken ct) =>
            Results.Ok(await groups.ListAsync((await Access(http, projectId)).Principal, projectId, ct)));

        s.MapGet("/groups/{group}", async (string projectId, string group, HttpContext http, ConsumerGroups groups, CancellationToken ct) =>
            Results.Ok(await groups.GetAsync((await Access(http, projectId)).Principal, projectId, group, ct)));

        s.MapPost("/groups/{group}/poll", async (string projectId, string group, PollBody body, HttpContext http, ConsumerGroups groups, CancellationToken ct) =>
            Results.Ok(await groups.PollAsync((await Access(http, projectId)).Principal, projectId, group, body, ct)));

        s.MapPost("/groups/{group}/commit", async (string projectId, string group, CommitBody body, HttpContext http, ConsumerGroups groups, CancellationToken ct) =>
            Results.Ok(await groups.CommitAsync((await Access(http, projectId)).Principal, projectId, group, body, ct)));

        s.MapPost("/groups/{group}/leave", async (string projectId, string group, LeaveBody body, HttpContext http, ConsumerGroups groups, CancellationToken ct) =>
        {
            await groups.LeaveAsync((await Access(http, projectId)).Principal, projectId, group, body, ct);
            return Results.NoContent();
        });

        s.MapPost("/groups/{group}/reset", async (string projectId, string group, ResetBody body, HttpContext http, ConsumerGroups groups, CancellationToken ct) =>
            Results.Ok(await groups.ResetAsync((await Access(http, projectId)).Principal, projectId, group, body, ct)));

        s.MapDelete("/groups/{group}", async (string projectId, string group, HttpContext http, ConsumerGroups groups, CancellationToken ct) =>
        {
            await groups.DeleteAsync((await Access(http, projectId)).Principal, projectId, group, ct);
            return Results.NoContent();
        });
    }
}
