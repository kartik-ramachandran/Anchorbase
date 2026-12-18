using System.Text.Json;
using System.Text.Json.Serialization;

namespace Anchorbase.Client;

/// <summary>A row as the server returns it. Your fields are in <see cref="Data"/>.</summary>
/// <typeparam name="T">The type to read the row's fields as. Use <see cref="JsonElement"/> to keep them as JSON.</typeparam>
public sealed record Row<T>
{
    /// <summary>The row's id.</summary>
    public string Id { get; init; } = "";

    /// <summary>The table.</summary>
    public string Collection { get; init; } = "";

    /// <summary>Goes up by one on every change. Send it back as baseVersion so you never overwrite a newer change.</summary>
    public long Version { get; init; }

    /// <summary>The change's place in the project's audit log.</summary>
    public long Seq { get; init; }

    /// <summary>True for a deleted row.</summary>
    public bool Deleted { get; init; }

    /// <summary>The row's fields. Missing on a deleted row.</summary>
    public T? Data { get; init; }

    /// <summary>When it last changed.</summary>
    public DateTime UpdatedAt { get; init; }

    /// <summary>Who last changed it.</summary>
    public string UpdatedBy { get; init; } = "";
}

/// <summary>A change held for a person to approve.</summary>
public sealed record Proposal
{
    /// <summary>The proposal's id.</summary>
    public string Id { get; init; } = "";

    /// <summary>The table.</summary>
    public string? Collection { get; init; }

    /// <summary>The row it changes.</summary>
    public string? RecordId { get; init; }

    /// <summary>create, update or delete.</summary>
    public string? Operation { get; init; }

    /// <summary>The values proposed.</summary>
    public JsonElement? Data { get; init; }

    /// <summary>Why, as the proposer said.</summary>
    public string? Reason { get; init; }

    /// <summary>The key that proposed it.</summary>
    public string? ProposedBy { get; init; }

    /// <summary>That key's name.</summary>
    public string? ProposedByName { get; init; }

    /// <summary>pending, applied, rejected or conflict.</summary>
    public string Status { get; init; } = "";

    /// <summary>When it was proposed.</summary>
    public DateTime? CreatedAt { get; init; }

    /// <summary>Anything else the server sent.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

/// <summary>What approving a proposal answers: the proposal, and the row as it now is.</summary>
public sealed record Decision
{
    /// <summary>The proposal, now decided.</summary>
    public Proposal Proposal { get; init; } = new();

    /// <summary>The row the approved change wrote.</summary>
    public Row<JsonElement>? Record { get; init; }
}

/// <summary>A field of a table.</summary>
public sealed record Field(string Name, string Type, bool Required = false, IReadOnlyList<string>? Values = null);

/// <summary>A table and its fields.</summary>
public sealed record Collection(string Name, IReadOnlyList<Field> Fields, string? Description = null);

/// <summary>What a key may do with a table, topic (<c>topic:name</c>) or function (<c>function:name</c>).</summary>
public sealed record Grant(string Collection, bool Read = false, bool Write = false, bool Delete = false, bool RequireApproval = true);

/// <summary>A project key, without its secret.</summary>
public sealed record ApiKey(string Id, string Name, string Kind, string Prefix, IReadOnlyList<Grant> Grants, DateTime CreatedAt);

/// <summary>A new key and its secret, which is shown only once.</summary>
public sealed record CreatedKey(ApiKey Key, string Secret);

/// <summary>A new project and its owner key.</summary>
public sealed record CreatedProject(ProjectInfo Project, CreatedKey OwnerKey);

/// <summary>A project.</summary>
public sealed record ProjectInfo(string Id, string Name, string Region, DateTime CreatedAt);

/// <summary>One of your app's users.</summary>
public sealed record AppUser
{
    /// <summary>The user's id.</summary>
    public string Id { get; init; } = "";

    /// <summary>Their email address.</summary>
    public string Email { get; init; } = "";

    /// <summary>True once they confirmed it.</summary>
    public bool Confirmed { get; init; }

    /// <summary>True when they have an authenticator.</summary>
    public bool Mfa { get; init; }

    /// <summary>True when the account is turned off.</summary>
    public bool Disabled { get; init; }

    /// <summary>When they signed up.</summary>
    public DateTime CreatedAt { get; init; }

    /// <summary>When they last signed in.</summary>
    public DateTime? LastSignInAt { get; init; }

    /// <summary>Providers they sign in with.</summary>
    public IReadOnlyList<string> Providers { get; init; } = [];

    /// <summary>Their own data.</summary>
    public JsonElement? Metadata { get; init; }
}

/// <summary>A signed-in user's tokens. The refresh token changes every time it is used.</summary>
public sealed record Session
{
    /// <summary>The access token (a JWT) sent with each request.</summary>
    public string AccessToken { get; init; } = "";

    /// <summary>Swapped for new tokens when the access token ends.</summary>
    public string RefreshToken { get; init; } = "";

    /// <summary>bearer.</summary>
    public string TokenType { get; init; } = "bearer";

    /// <summary>Seconds the access token lasts.</summary>
    public int ExpiresIn { get; init; }

    /// <summary>When the access token ends, in seconds since 1970.</summary>
    public long ExpiresAt { get; init; }

    /// <summary>Who is signed in.</summary>
    public AppUser? User { get; init; }
}

/// <summary>What a sign-in answers: a session, a second-factor challenge, or (after sign-up) a confirmation email.</summary>
public sealed record AuthResponse
{
    /// <summary>The user, when known.</summary>
    public AppUser? User { get; init; }

    /// <summary>The session, when signed in.</summary>
    public Session? Session { get; init; }

    /// <summary>Set when the password was right but a second factor is needed: send it with the code to VerifyMfaAsync.</summary>
    public string? MfaToken { get; init; }

    /// <summary>After sign-up, when the user must confirm their email first.</summary>
    public bool ConfirmationSent { get; init; }
}

/// <summary>A new authenticator: show <see cref="Uri"/> as a QR code, or <see cref="Secret"/> to type in.</summary>
public sealed record MfaEnrollment(string Secret, string Uri);

/// <summary>A bucket of files.</summary>
public sealed record Bucket(string Name, bool Public, long MaxBytes, IReadOnlyList<string> AllowedTypes, DateTime CreatedAt, int Files, long Bytes);

/// <summary>A stored file.</summary>
public sealed record FileObject(string Bucket, string Path, long Size, string ContentType, string Sha256, int Version, DateTime UpdatedAt, string UpdatedBy);

/// <summary>A link to download a file without a key, until it expires.</summary>
public sealed record SignedUrl(string Url, DateTime ExpiresAt);

/// <summary>A background job.</summary>
public sealed record Job
{
    /// <summary>The job's id.</summary>
    public string Id { get; init; } = "";

    /// <summary>The function it runs.</summary>
    public string Function { get; init; } = "";

    /// <summary>queued, running, succeeded, failed or cancelled.</summary>
    public string Status { get; init; } = "";

    /// <summary>When it runs (or ran).</summary>
    public DateTime RunAt { get; init; }

    /// <summary>Tries so far.</summary>
    public int Attempts { get; init; }

    /// <summary>The most tries.</summary>
    public int MaxAttempts { get; init; }

    /// <summary>The last failure, if any.</summary>
    public string? LastError { get; init; }

    /// <summary>The function's input.</summary>
    public JsonElement? Payload { get; init; }

    /// <summary>A job with the same key is queued only once.</summary>
    public string? Key { get; init; }

    /// <summary>Anything else the server sent.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? Extra { get; init; }
}

/// <summary>What queueing a job answers.</summary>
/// <param name="Status">queued, or pending_approval when a person must approve the job first.</param>
/// <param name="Job">The job, when queued.</param>
/// <param name="Proposal">The proposal's id, when it waits for approval.</param>
public sealed record EnqueueResult(string Status, Job? Job, string? Proposal);

/// <summary>A message in a topic.</summary>
public sealed record StreamMessage
{
    /// <summary>The topic.</summary>
    public string Topic { get; init; } = "";

    /// <summary>The partition.</summary>
    public int Partition { get; init; }

    /// <summary>Its place in the partition.</summary>
    public long Offset { get; init; }

    /// <summary>When it was appended.</summary>
    public DateTime At { get; init; }

    /// <summary>Messages with the same key stay in order.</summary>
    public string? Key { get; init; }

    /// <summary>JSON when it parses as JSON, text when it is text.</summary>
    public JsonElement? Value { get; init; }

    /// <summary>Raw bytes, when the value is neither JSON nor text.</summary>
    public string? ValueBase64 { get; init; }

    /// <summary>Headers sent with it.</summary>
    public Dictionary<string, string>? Headers { get; init; }

    /// <summary>The message's hash in the partition's chain.</summary>
    public string Hash { get; init; } = "";
}

/// <summary>A message to publish.</summary>
public sealed record PublishItem(object? Value, string? Key = null, Dictionary<string, string>? Headers = null, int? Partition = null);

/// <summary>Where a published message landed.</summary>
public sealed record Published(int Partition, long Offset, DateTime At);

/// <summary>What publishing answers.</summary>
/// <param name="Status">published, or pending_approval when the key's messages wait for a person.</param>
/// <param name="Offsets">Where each message landed.</param>
/// <param name="Proposal">The proposal's id, when they wait for approval.</param>
public sealed record PublishResult(string Status, IReadOnlyList<Published>? Offsets, string? Proposal);

/// <summary>Messages read from a topic, and where to carry on.</summary>
public sealed record ReadResult(IReadOnlyList<StreamMessage> Messages, Dictionary<string, long> Next, Dictionary<string, long> Start, Dictionary<string, long> End);

/// <summary>A partition a group member holds.</summary>
public sealed record Assignment(string Topic, int Partition, long Committed, long Position, long End);

/// <summary>What a group poll answers.</summary>
public sealed record PollResult(string Member, IReadOnlyList<Assignment> Assignment, IReadOnlyList<StreamMessage> Messages, long Lag);

/// <summary>Where a group member got to in a partition: <see cref="Offset"/> is the next one to read.</summary>
public sealed record CommitOffset(string Topic, int Partition, long Offset);

/// <summary>An event from the realtime stream.</summary>
/// <param name="Event">ready, change, broadcast or presence.</param>
/// <param name="Data">The event's JSON. For a change, the row.</param>
/// <param name="Id">For a change, its audit-log position.</param>
public sealed record RealtimeEvent(string Event, JsonElement Data, string? Id);

/// <summary>One change in a change set.</summary>
/// <param name="Collection">The table.</param>
/// <param name="Operation">create, update or delete.</param>
/// <param name="Id">The row's id (needed for update and delete).</param>
/// <param name="Data">The fields.</param>
/// <param name="BaseVersion">The version you read.</param>
/// <param name="Reason">Why.</param>
public sealed record Change(string Collection, string Operation, string? Id = null, object? Data = null, long? BaseVersion = null, string? Reason = null);

/// <summary>What submitting a change set answers.</summary>
/// <param name="ChangeSet">The set's id, when its changes wait for approval.</param>
/// <param name="Status">applied, pending_approval or dry_run.</param>
/// <param name="Results">One per change, in order: its status and its record, proposal or preview.</param>
public sealed record ChangeSetResult(string? ChangeSet, string Status, IReadOnlyList<JsonElement> Results);

/// <summary>What deciding a change set answers.</summary>
public sealed record ChangeSetDecision(string ChangeSet, string? Status, IReadOnlyList<Proposal> Proposals);

/// <summary>One result of a bulk decision.</summary>
/// <param name="Id">The proposal.</param>
/// <param name="Status">The proposal's status, or error.</param>
/// <param name="Error">The error code, when it failed.</param>
/// <param name="Message">What went wrong.</param>
public sealed record BulkItem(string Id, string Status, string? Error = null, string? Message = null);

/// <summary>What a bulk decision answers.</summary>
public sealed record BulkResult(IReadOnlyList<BulkItem> Results);

/// <summary>A comment on a proposal.</summary>
public sealed record ProposalComment(string Id, string ByName, string ByKind, string Text, DateTime At);

/// <summary>Changes to a key. Null keeps the value.</summary>
public sealed record KeyChanges
{
    /// <summary>A new name.</summary>
    public string? Name { get; init; }

    /// <summary>When the key stops working.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }

    /// <summary>True to remove the expiry.</summary>
    public bool? NoExpiry { get; init; }

    /// <summary>The most writes a day.</summary>
    public int? WritesPerDay { get; init; }

    /// <summary>True to remove the daily budget.</summary>
    public bool? NoBudget { get; init; }

    /// <summary>New grants.</summary>
    public IReadOnlyList<Grant>? Grants { get; init; }
}

/// <summary>What undoing a change answers.</summary>
/// <param name="Seq">The change's place in the audit log.</param>
/// <param name="Collection">The table.</param>
/// <param name="RecordId">The row.</param>
/// <param name="Status">undone, pending_approval, or why it could not be undone.</param>
/// <param name="Message">More about the status.</param>
/// <param name="Proposal">The undo's proposal, when it waits for approval.</param>
public sealed record UndoResult(long Seq, string Collection, string RecordId, string Status, string? Message, Proposal? Proposal);

/// <summary>What undoing someone's changes answers.</summary>
public sealed record UndoManyResult(int Undone, int Held, IReadOnlyList<UndoResult> Results);
