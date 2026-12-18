using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Anchorbase.Client;

/// <summary>Changes held for approval. Approving and rejecting are for people and owner keys, not agents.</summary>
public sealed class ProposalsClient
{
    private readonly Core _core;

    internal ProposalsClient(Core core) => _core = core;

    /// <summary>Proposals. <paramref name="status"/>: pending, applied, rejected or conflict. Agents see only their own.</summary>
    public async Task<Result<List<Proposal>>> ListAsync(string? status = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/proposals", ct), query: [new("status", status)], ct: ct)).As<List<Proposal>>();

    /// <summary>Applies the change. A 409 means the row changed since the proposal was made.</summary>
    public async Task<Result<Decision>> ApproveAsync(string id, string? note = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/proposals/{Core.Encode(id)}/approve", ct), new { note }, ct: ct)).As<Decision>();

    /// <summary>Turns the change down.</summary>
    public async Task<Result<Proposal>> RejectAsync(string id, string? note = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/proposals/{Core.Encode(id)}/reject", ct), new { note }, ct: ct)).As<Proposal>();

    /// <summary>Approves several proposals, each on its own. Each result says how it went.</summary>
    public async Task<Result<BulkResult>> ApproveManyAsync(IEnumerable<string> ids, string? note = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/proposals/approve", ct), new { ids, note }, ct: ct)).As<BulkResult>();

    /// <summary>Rejects several proposals, each on its own.</summary>
    public async Task<Result<BulkResult>> RejectManyAsync(IEnumerable<string> ids, string? note = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/proposals/reject", ct), new { ids, note }, ct: ct)).As<BulkResult>();

    /// <summary>Adds a comment to a proposal, for the people deciding it.</summary>
    public async Task<Result<ProposalComment>> CommentAsync(string id, string text, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/proposals/{Core.Encode(id)}/comments", ct), new { text }, ct: ct)).As<ProposalComment>();
}

/// <summary>
/// Several changes approved, or rejected, together. A part of a set cannot be decided on its own: approving one part
/// answers 409 <c>part_of_change_set</c>.
/// </summary>
public sealed class ChangeSetsClient
{
    private readonly Core _core;

    internal ChangeSetsClient(Core core) => _core = core;

    /// <summary>Submits the changes as one set. With <paramref name="dryRun"/> it says what each would do and saves nothing.</summary>
    public async Task<Result<ChangeSetResult>> SubmitAsync(IEnumerable<Change> changes, string? reason = null, bool dryRun = false, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/changesets", ct), new { reason, changes, dryRun }, ct: ct)).As<ChangeSetResult>();

    /// <summary>Applies every change in the set. Status 202 when it still needs more approvals.</summary>
    public async Task<Result<ChangeSetDecision>> ApproveAsync(string id, string? note = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/changesets/{Core.Encode(id)}/approve", ct), new { note }, ct: ct)).As<ChangeSetDecision>();

    /// <summary>Rejects every change in the set.</summary>
    public async Task<Result<ChangeSetDecision>> RejectAsync(string id, string? note = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/changesets/{Core.Encode(id)}/reject", ct), new { note }, ct: ct)).As<ChangeSetDecision>();
}

/// <summary>The audit log, undo, and what agents read. These need access to the audit log.</summary>
public sealed class AuditClient
{
    private readonly Core _core;

    internal AuditClient(Core core) => _core = core;

    /// <summary>Audit entries after a position, oldest first.</summary>
    public async Task<Result<JsonElement>> ListAsync(long? after = null, int? limit = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/audit", ct),
            query: [new("after", after?.ToString(CultureInfo.InvariantCulture)), new("limit", limit?.ToString(CultureInfo.InvariantCulture))], ct: ct)).As<JsonElement>();

    /// <summary>Checks the log's hash chain, then every row against the log.</summary>
    public async Task<Result<JsonElement>> VerifyAsync(CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/audit/verify", ct), ct: ct)).As<JsonElement>();

    /// <summary>Undoes one change, by its place in the audit log. 202 when the undo waits for approval; 409 when the row changed since.</summary>
    public async Task<Result<UndoResult>> UndoAsync(long seq, string? reason = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/audit/{seq.ToString(CultureInfo.InvariantCulture)}/undo", ct), new { reason }, ct: ct)).As<UndoResult>();

    /// <summary>Undoes every change one key or person made since a time.</summary>
    public async Task<Result<UndoManyResult>> UndoSinceAsync(string actor, DateTimeOffset since, string? reason = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/undo", ct), new { actor, since, reason }, ct: ct)).As<UndoManyResult>();

    /// <summary>What was read, by whom: newest first.</summary>
    public async Task<Result<JsonElement>> AccessLogAsync(string? actor = null, string? collection = null, int? limit = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/access-log", ct),
            query: [new("actor", actor), new("collection", collection), new("limit", limit?.ToString(CultureInfo.InvariantCulture))], ct: ct)).As<JsonElement>();

    /// <summary>Each agent key's reads, changes and proposals over the last <paramref name="days"/> (default 7).</summary>
    public async Task<Result<JsonElement>> AgentActivityAsync(int? days = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/agents/activity", ct),
            query: [new("days", days?.ToString(CultureInfo.InvariantCulture))], ct: ct)).As<JsonElement>();
}

/// <summary>Files in one bucket.</summary>
public sealed class BucketClient
{
    private readonly Core _core;

    internal BucketClient(Core core, string bucket)
    {
        _core = core;
        Bucket = bucket;
    }

    /// <summary>The bucket.</summary>
    public string Bucket { get; }

    private Task<string> PathAsync(string rest, CancellationToken ct) => _core.ProjectPathAsync($"/buckets/{Core.Encode(Bucket)}{rest}", ct);

    /// <summary>Stores a file. Uploading to a path that has a file replaces it (status 200 instead of 201).</summary>
    public async Task<Result<FileObject>> UploadAsync(string path, Stream content, string contentType = "application/octet-stream", CancellationToken ct = default)
    {
        var body = new StreamContent(content);
        body.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return (await _core.SendAsync(HttpMethod.Put, await PathAsync($"/files/{Core.EncodePath(path)}", ct), content: body, ct: ct)).As<FileObject>();
    }

    /// <summary>Stores a file from bytes.</summary>
    public Task<Result<FileObject>> UploadAsync(string path, byte[] content, string contentType = "application/octet-stream", CancellationToken ct = default) =>
        UploadAsync(path, new MemoryStream(content), contentType, ct);

    /// <summary>The file's contents.</summary>
    public async Task<Result<byte[]>> DownloadAsync(string path, CancellationToken ct = default)
    {
        var r = await _core.SendAsync(HttpMethod.Get, await PathAsync($"/files/{Core.EncodePath(path)}", ct), binary: true, ct: ct);
        return new() { Status = r.Status, Error = r.Error, Data = r.Error is null ? r.Bytes : null };
    }

    /// <summary>Files in the bucket, optionally only those under a prefix.</summary>
    public async Task<Result<List<FileObject>>> ListAsync(string? prefix = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await PathAsync("/files", ct), query: [new("prefix", prefix)], ct: ct)).As<List<FileObject>>();

    /// <summary>Deletes a file.</summary>
    public async Task<Result<JsonElement>> RemoveAsync(string path, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Delete, await PathAsync($"/files/{Core.EncodePath(path)}", ct), ct: ct)).As<JsonElement>();

    /// <summary>A link anyone can use to download the file until it expires.</summary>
    public async Task<Result<SignedUrl>> CreateSignedUrlAsync(string path, int expiresIn = 3600, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await PathAsync("/sign", ct), new { path, expiresIn }, ct: ct)).As<SignedUrl>();

    /// <summary>The address of a file in a public bucket.</summary>
    public async Task<string> GetPublicUrlAsync(string path, CancellationToken ct = default) =>
        $"{_core.Url}/storage/v1/public/{Core.Encode(await _core.ProjectAsync(ct))}/{Core.Encode(Bucket)}/{Core.EncodePath(path)}";
}

/// <summary>Buckets and files.</summary>
public sealed class StorageClient
{
    private readonly Core _core;

    internal StorageClient(Core core) => _core = core;

    /// <summary>The files in one bucket.</summary>
    public BucketClient From(string bucket) => new(_core, bucket);

    /// <summary>The project's buckets.</summary>
    public async Task<Result<List<Bucket>>> ListBucketsAsync(CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/buckets", ct), ct: ct)).As<List<Bucket>>();

    /// <summary>Makes a bucket (project admins).</summary>
    public async Task<Result<Bucket>> CreateBucketAsync(string name, bool isPublic = false, long? maxBytes = null, IEnumerable<string>? allowedTypes = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/buckets", ct), new { name, @public = isPublic, maxBytes, allowedTypes }, ct: ct)).As<Bucket>();

    /// <summary>Deletes a bucket (project admins).</summary>
    public async Task<Result<JsonElement>> DeleteBucketAsync(string name, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Delete, await _core.ProjectPathAsync($"/buckets/{Core.Encode(name)}", ct), ct: ct)).As<JsonElement>();
}

/// <summary>Edge functions: call one at its address.</summary>
public sealed class FunctionsClient
{
    private readonly Core _core;

    internal FunctionsClient(Core core) => _core = core;

    /// <summary>
    /// Calls a function and reads its JSON answer as <typeparamref name="T"/> (use string for a text answer).
    /// A string body is sent as text; anything else as JSON.
    /// </summary>
    public async Task<Result<T>> InvokeAsync<T>(string name, object? body = null, HttpMethod? method = null, string? path = null,
        IDictionary<string, string>? query = null, CancellationToken ct = default)
    {
        var rest = $"/functions/{Core.Encode(name)}/invoke" + (path is null ? "" : "/" + Core.EncodePath(path));
        HttpContent? content = body is string s ? new StringContent(s, Encoding.UTF8, "text/plain") : null;
        var r = await _core.SendAsync(method ?? HttpMethod.Post, await _core.ProjectPathAsync(rest, ct), content is null ? body : null, content,
            query?.Select(kv => new KeyValuePair<string, string?>(kv.Key, kv.Value)), ct: ct);
        return r.As<T>();
    }
}

/// <summary>Background jobs: run a function later, at a time, or now, with retries.</summary>
public sealed class JobsClient
{
    private readonly Core _core;

    internal JobsClient(Core core) => _core = core;

    /// <summary>Queues a job. Status 201 with the job, or 202 when a person must approve it first.</summary>
    public async Task<Result<EnqueueResult>> EnqueueAsync(string function, object? payload = null, int? delaySeconds = null, DateTimeOffset? runAt = null,
        int? maxAttempts = null, string? key = null, string? reason = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/jobs", ct),
            new { function, payload, delaySeconds, runAt, maxAttempts, key, reason }, ct: ct)).As<EnqueueResult>();

    /// <summary>One job.</summary>
    public async Task<Result<Job>> GetAsync(string id, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync($"/jobs/{Core.Encode(id)}", ct), ct: ct)).As<Job>();

    /// <summary>Jobs, newest first.</summary>
    public async Task<Result<List<Job>>> ListAsync(string? function = null, string? status = null, int? limit = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/jobs", ct),
            query: [new("function", function), new("status", status), new("limit", limit?.ToString(CultureInfo.InvariantCulture))], ct: ct)).As<List<Job>>();

    /// <summary>Tries a failed job again.</summary>
    public async Task<Result<Job>> RetryAsync(string id, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/jobs/{Core.Encode(id)}/retry", ct), ct: ct)).As<Job>();

    /// <summary>Cancels a job that has not run yet.</summary>
    public async Task<Result<Job>> CancelAsync(string id, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/jobs/{Core.Encode(id)}/cancel", ct), ct: ct)).As<Job>();

    /// <summary>Waits until the job has succeeded, failed or been cancelled.</summary>
    public async Task<Result<Job>> WaitAsync(string id, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (true)
        {
            var r = await GetAsync(id, ct);
            if (r.Error is not null || r.Data is null || r.Data.Status is not ("queued" or "running") || DateTime.UtcNow > deadline) return r;
            await Task.Delay(250, ct);
        }
    }
}

/// <summary>One consumer in a consumer group. It keeps its member id between polls.</summary>
public sealed class ConsumerGroup
{
    private readonly Core _core;

    internal ConsumerGroup(Core core, string name, string? member)
    {
        _core = core;
        Name = name;
        Member = member;
    }

    /// <summary>The group.</summary>
    public string Name { get; }

    /// <summary>This consumer's id in the group. Made by the server on the first poll if not given.</summary>
    public string? Member { get; private set; }

    private Task<string> PathAsync(string rest, CancellationToken ct) => _core.ProjectPathAsync($"/streams/groups/{Core.Encode(Name)}{rest}", ct);

    /// <summary>New messages from the partitions this member holds. <paramref name="commit"/> "manual" leaves committing to you.</summary>
    public async Task<Result<PollResult>> PollAsync(IEnumerable<string> topics, int? max = null, int? waitMs = null, string? commit = null, CancellationToken ct = default)
    {
        var r = (await _core.SendAsync(HttpMethod.Post, await PathAsync("/poll", ct), new { topics, member = Member, max, waitMs, commit }, ct: ct)).As<PollResult>();
        if (r.Data?.Member is { } m) Member = m;
        return r;
    }

    /// <summary>Records where this member got to. Each offset is the next one to read.</summary>
    public async Task<Result<JsonElement>> CommitAsync(IEnumerable<CommitOffset> offsets, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await PathAsync("/commit", ct), new { member = Member, offsets }, ct: ct)).As<JsonElement>();

    /// <summary>Commits past these messages: the next offset after the last one in each partition.</summary>
    public Task<Result<JsonElement>> CommitMessagesAsync(IEnumerable<StreamMessage> messages, CancellationToken ct = default) =>
        CommitAsync(messages.GroupBy(m => (m.Topic, m.Partition)).Select(g => new CommitOffset(g.Key.Topic, g.Key.Partition, g.Max(m => m.Offset) + 1)), ct);

    /// <summary>Leaves the group at once. It first commits what the last poll returned, unless <paramref name="commit"/> is "manual".</summary>
    public async Task<Result<JsonElement>> LeaveAsync(string? commit = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await PathAsync("/leave", ct), new { member = Member, commit }, ct: ct)).As<JsonElement>();
}

/// <summary>Kafka-style topics in the project's database.</summary>
public sealed class StreamsClient
{
    private readonly Core _core;

    internal StreamsClient(Core core) => _core = core;

    private Task<string> PathAsync(string rest, CancellationToken ct) => _core.ProjectPathAsync($"/streams{rest}", ct);

    /// <summary>Makes a topic (project admins).</summary>
    public async Task<Result<JsonElement>> CreateTopicAsync(string name, int? partitions = null, int? retentionHours = null, string? description = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await PathAsync("/topics", ct), new { name, partitions, retentionHours, description }, ct: ct)).As<JsonElement>();

    /// <summary>Topics the key can see.</summary>
    public async Task<Result<JsonElement>> ListTopicsAsync(CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await PathAsync("/topics", ct), ct: ct)).As<JsonElement>();

    /// <summary>Publishes one message. Messages with the same key stay in order.</summary>
    public async Task<Result<PublishResult>> PublishAsync(string topic, object? value, string? key = null, Dictionary<string, string>? headers = null,
        string? reason = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await PathAsync($"/topics/{Core.Encode(topic)}/messages", ct), new { value, key, headers, reason }, ct: ct)).As<PublishResult>();

    /// <summary>Publishes several messages in one request.</summary>
    public async Task<Result<PublishResult>> PublishBatchAsync(string topic, IEnumerable<PublishItem> messages, string? reason = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await PathAsync($"/topics/{Core.Encode(topic)}/messages", ct), new { messages, reason }, ct: ct)).As<PublishResult>();

    /// <summary>Reads without joining a group. Carry on with <paramref name="offsets"/> set to the last result's <see cref="ReadResult.Next"/>.</summary>
    public async Task<Result<ReadResult>> ReadAsync(string topic, string? from = null, IDictionary<string, long>? offsets = null, int? limit = null, int? waitMs = null,
        CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await PathAsync($"/topics/{Core.Encode(topic)}/messages", ct), query:
        [
            new("from", from),
            new("offsets", offsets is null ? null : string.Join(',', offsets.Select(kv => $"{kv.Key}:{kv.Value}"))),
            new("limit", limit?.ToString(CultureInfo.InvariantCulture)),
            new("wait", waitMs?.ToString(CultureInfo.InvariantCulture)),
        ], ct: ct)).As<ReadResult>();

    /// <summary>A consumer in a group.</summary>
    public ConsumerGroup Group(string name, string? member = null) => new(_core, name, member);
}

/// <summary>Live row changes, broadcast messages and presence.</summary>
public sealed class RealtimeClient
{
    private readonly Core _core;

    internal RealtimeClient(Core core) => _core = core;

    /// <summary>
    /// Events as they come, until <paramref name="ct"/> is cancelled: ready, change (a row), broadcast and presence.
    /// </summary>
    public async IAsyncEnumerable<RealtimeEvent> ListenAsync(IEnumerable<string>? collections = null, IEnumerable<string>? channels = null,
        object? presence = null, long? since = null, [EnumeratorCancellation] CancellationToken ct = default)
    {
        var url = _core.BuildUrl(await _core.ProjectPathAsync("/realtime", ct),
        [
            new("since", since?.ToString(CultureInfo.InvariantCulture)),
            new("collections", collections is null ? null : string.Join(',', collections)),
            new("channels", channels is null ? null : string.Join(',', channels)),
            new("presence", presence is null ? null : JsonSerializer.Serialize(presence, Core.Json)),
        ]);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("text/event-stream");
        using var response = await _core.OpenAsync(request, AuthMode.User, ct);
        if (!response.IsSuccessStatusCode)
        {
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            JsonElement? json = null;
            try { json = JsonDocument.Parse(bytes).RootElement.Clone(); } catch (JsonException) { }
            throw Core.ToError((int)response.StatusCode, json, bytes, response.ReasonPhrase);
        }

        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct));
        string name = "message";
        string? id = null;
        var data = new StringBuilder();
        while (!ct.IsCancellationRequested)
        {
            string? line;
            try { line = await reader.ReadLineAsync(ct); }
            catch (OperationCanceledException) { yield break; }
            if (line is null) yield break;
            if (line.Length == 0)
            {
                if (data.Length > 0 && name != "cursor")
                {
                    JsonElement value;
                    var text = data.ToString();
                    try { value = JsonDocument.Parse(text).RootElement.Clone(); }
                    catch (JsonException) { value = JsonSerializer.SerializeToElement(text); }
                    yield return new RealtimeEvent(name, value, id);
                }

                name = "message";
                id = null;
                data.Clear();
                continue;
            }

            if (line.StartsWith(':')) continue;
            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var val = colon < 0 ? "" : line[(colon + 1)..].TrimStart(' ');
            switch (field)
            {
                case "event": name = val; break;
                case "id": id = val; break;
                case "data":
                    if (data.Length > 0) data.Append('\n');
                    data.Append(val);
                    break;
            }
        }
    }

    /// <summary>Sends a message to everyone in a channel.</summary>
    public async Task<Result<JsonElement>> BroadcastAsync(string channel, string @event, object? payload = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/realtime/broadcast", ct), new { channel, @event, payload }, ct: ct)).As<JsonElement>();
}

/// <summary>Tables (project admins create them).</summary>
public sealed class CollectionsClient
{
    private readonly Core _core;

    internal CollectionsClient(Core core) => _core = core;

    /// <summary>The tables this key can read.</summary>
    public async Task<Result<List<Collection>>> ListAsync(CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/collections", ct), ct: ct)).As<List<Collection>>();

    /// <summary>Makes a table.</summary>
    public async Task<Result<Collection>> CreateAsync(string name, IEnumerable<Field> fields, string? description = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/collections", ct), new { name, fields, description }, ct: ct)).As<Collection>();
}

/// <summary>Project keys (owner keys only).</summary>
public sealed class KeysClient
{
    private readonly Core _core;

    internal KeysClient(Core core) => _core = core;

    /// <summary>Makes a key. Its secret is shown only here.</summary>
    public async Task<Result<CreatedKey>> CreateAsync(string name, string kind = "agent", IEnumerable<Grant>? grants = null, string? role = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync("/keys", ct), new { name, kind, grants, role }, ct: ct)).As<CreatedKey>();

    /// <summary>The project's keys.</summary>
    public async Task<Result<List<ApiKey>>> ListAsync(CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Get, await _core.ProjectPathAsync("/keys", ct), ct: ct)).As<List<ApiKey>>();

    /// <summary>Revokes a key.</summary>
    public async Task<Result<JsonElement>> RevokeAsync(string id, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Delete, await _core.ProjectPathAsync($"/keys/{Core.Encode(id)}", ct), ct: ct)).As<JsonElement>();

    /// <summary>Changes a key. Leave a value null to keep it.</summary>
    public async Task<Result<ApiKey>> UpdateAsync(string id, KeyChanges changes, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Patch, await _core.ProjectPathAsync($"/keys/{Core.Encode(id)}", ct), changes, ct: ct)).As<ApiKey>();

    /// <summary>A new secret for the key. The old one stops working after <paramref name="graceMinutes"/>.</summary>
    public async Task<Result<CreatedKey>> RotateAsync(string id, int graceMinutes = 0, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/keys/{Core.Encode(id)}/rotate", ct), new { graceMinutes }, ct: ct)).As<CreatedKey>();

    /// <summary>Stops a key at once. Its requests answer 403 <c>key_paused</c> until it is resumed.</summary>
    public async Task<Result<ApiKey>> PauseAsync(string id, string? reason = null, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/keys/{Core.Encode(id)}/pause", ct), new { reason }, ct: ct)).As<ApiKey>();

    /// <summary>Lets a paused key work again.</summary>
    public async Task<Result<ApiKey>> ResumeAsync(string id, CancellationToken ct = default) =>
        (await _core.SendAsync(HttpMethod.Post, await _core.ProjectPathAsync($"/keys/{Core.Encode(id)}/resume", ct), ct: ct)).As<ApiKey>();
}
