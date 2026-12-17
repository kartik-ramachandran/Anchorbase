namespace Anchorbase.Api.Domain;

/// <summary>
/// A tenant. The project row doubles as the per-project write lock: every change bumps
/// <see cref="ConcurrencyStamp"/>, so two writers racing on one project serialise, and the
/// change sequence and audit hash chain never fork.
/// </summary>
public sealed class Project
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>The region this project's data is pinned to. Set at creation, never changed.</summary>
    public string Region { get; set; } = "";

    public DateTime CreatedAt { get; set; }

    /// <summary>Last sequence number handed out. Shared by the audit log and the sync change feed.</summary>
    public long LastSeq { get; set; }

    /// <summary>Hash of the newest audit entry: the head of the tamper-evident chain.</summary>
    public string LastAuditHash { get; set; } = "";

    public Guid ConcurrencyStamp { get; set; } = Guid.NewGuid();

    /// <summary>The organisation that owns the project. Null for projects made with the platform admin key.</summary>
    public string? OrganizationId { get; set; }

    /// <summary>
    /// PostgreSQL schema holding the project's silver tables: one typed table per table, kept in step with every write
    /// in the same transaction. Null when silver is off (SQLite, or a project made before silver that was never enabled).
    /// </summary>
    public string? SilverSchema { get; set; }

    /// <summary>Login role that may only read the silver schema: used by the SQL endpoint and handed to BI tools.</summary>
    public string? SilverRole { get; set; }

    /// <summary>The silver role's password, encrypted with ASP.NET Data Protection.</summary>
    public string? SilverPasswordProtected { get; set; }

    /// <summary>Set when the project moved to another region: this row is only a forwarding stub, with no data left here.</summary>
    public DateTime? MovedAt { get; set; }
}

/// <summary>A typed collection of records, defined by its fields.</summary>
public sealed class CollectionDef
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string FieldsJson { get; set; } = "[]";

    /// <summary>The domain pack that created this collection, if any.</summary>
    public string? Pack { get; set; }

    /// <summary>Indexes on its fields, as JSON (see IndexDef).</summary>
    public string? IndexesJson { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>
    /// Names this table had before it was renamed, comma-separated. Audit entries keep the name a row had when it
    /// changed, so history and as-of reads look under these too.
    /// </summary>
    public string? FormerNames { get; set; }

    public IReadOnlyList<string> AllNames() =>
        [Name, .. (FormerNames ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
}

/// <summary>
/// A dropped table, kept for a while so a drop made by mistake can be undone. Its rows stay where they were, under
/// <see cref="Name"/>: a name no table can have, so nothing reads or writes them until the table is restored. After
/// <see cref="PurgeAfter"/> they are deleted for good.
/// </summary>
public sealed class DroppedTable
{
    public string ProjectId { get; set; } = "";

    /// <summary>"~" and an id. Table names never start with "~".</summary>
    public string Name { get; set; } = "";

    /// <summary>The name the table had when it was dropped.</summary>
    public string Table { get; set; } = "";

    /// <summary>The table's definition when it was dropped (a <see cref="CollectionDef"/>, indexes included).</summary>
    public string DefinitionJson { get; set; } = "{}";

    /// <summary>Gold tables built on it, dropped with it and rebuilt if it comes back.</summary>
    public string? GoldJson { get; set; }

    public long Rows { get; set; }
    public string DroppedBy { get; set; } = "";
    public DateTime DroppedAt { get; set; }
    public DateTime PurgeAfter { get; set; }
}

/// <summary>
/// The current state of one record. A delete leaves a tombstone, so sync clients learn about it.
/// Full history lives in the audit log, not here.
/// </summary>
public sealed class RecordRow
{
    public string ProjectId { get; set; } = "";
    public string Collection { get; set; } = "";
    public string Id { get; set; } = "";
    public string? DataJson { get; set; }
    public long Version { get; set; }

    /// <summary>Sequence number of the audit entry that last changed this record: the sync cursor.</summary>
    public long Seq { get; set; }

    public bool Deleted { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

public sealed class ApiKey
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>"owner" or "agent".</summary>
    public string Kind { get; set; } = "";

    public string KeyHash { get; set; } = "";

    /// <summary>First characters of the key, so a person can tell keys apart without the secret.</summary>
    public string Prefix { get; set; } = "";

    public string GrantsJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>A change an agent asked for that waits for a person to approve or reject it.</summary>
public sealed class Proposal
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Collection { get; set; } = "";
    public string RecordId { get; set; } = "";
    public string Operation { get; set; } = "";
    public string? DataJson { get; set; }
    public long? BaseVersion { get; set; }
    public string? Reason { get; set; }
    public string ProposedBy { get; set; } = "";
    public string ProposedByName { get; set; } = "";

    /// <summary>pending, applied, rejected or conflicted.</summary>
    public string Status { get; set; } = ProposalStatus.Pending;

    public string? DecidedBy { get; set; }
    public string? DecisionNote { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? DecidedAt { get; set; }
    public long? ResultVersion { get; set; }
}

public static class ProposalStatus
{
    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Rejected = "rejected";
    public const string Conflicted = "conflicted";
}

/// <summary>
/// One entry in the append-only, hash-chained audit log. Every change to a project, by a person
/// or an agent, lands here with its before and after state.
/// </summary>
public sealed class AuditEntry
{
    public string ProjectId { get; set; } = "";
    public long Seq { get; set; }
    public DateTime At { get; set; }
    public string ActorId { get; set; } = "";
    public string ActorName { get; set; } = "";
    public string ActorKind { get; set; } = "";
    public string Action { get; set; } = "";
    public string? Collection { get; set; }
    public string? RecordId { get; set; }
    public string? BeforeJson { get; set; }
    public string? AfterJson { get; set; }
    public string? Detail { get; set; }
    public string PrevHash { get; set; } = "";
    public string Hash { get; set; } = "";
}

/// <summary>One field of a collection.</summary>
/// <summary>
/// One field of a table. <see cref="References"/> names another table: the field holds the id of a row there, like a
/// foreign key. Writes are checked so it never points at a row that does not exist, and GraphQL follows it both ways.
/// </summary>
/// <remarks>
/// A <c>vector</c> field holds an embedding: an array of <see cref="Dimensions"/> numbers. With <see cref="EmbedFrom"/>
/// set, Anchorbase fills it itself, from the text of those fields, whenever they change.
/// </remarks>
public sealed record FieldDef(
    string Name,
    string Type,
    bool Required = false,
    string[]? Values = null,
    string? Description = null,
    string? References = null,
    int? Dimensions = null,
    string[]? EmbedFrom = null);

// ---------------------------------------------------------------- Agent2Agent

/// <summary>
/// A task another agent sent us over the Agent2Agent protocol. A write that needs approval keeps the
/// task in "auth-required" until a person decides the proposal behind it.
/// </summary>
public sealed class A2aTask
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string ContextId { get; set; } = "";
    public string KeyId { get; set; } = "";
    public string Skill { get; set; } = "";
    public string InputJson { get; set; } = "{}";

    /// <summary>A2A task state: submitted, working, auth-required, completed, failed, rejected or canceled.</summary>
    public string State { get; set; } = "submitted";

    public string? StatusText { get; set; }
    public string? ResultJson { get; set; }
    public string? ProposalId { get; set; }
    public string? RequestMessageJson { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}

/// <summary>Another A2A agent this project may hand work to. An owner registers it.</summary>
public sealed class RemoteAgent
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>The remote agent's JSON-RPC endpoint.</summary>
    public string Url { get; set; } = "";

    /// <summary>The agent card as fetched (or supplied) when it was registered.</summary>
    public string? CardJson { get; set; }

    /// <summary>Sent as the Authorization header on every call to the remote agent.</summary>
    public string? AuthHeader { get; set; }

    /// <summary>When true (the default), every handoff to this agent waits for a person's approval.</summary>
    public bool RequireApproval { get; set; } = true;

    public DateTime CreatedAt { get; set; }
    public DateTime? RemovedAt { get; set; }
}

/// <summary>One piece of work handed from an agent here to a remote agent.</summary>
public sealed class Handoff
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string RemoteAgentId { get; set; } = "";
    public string RemoteAgentName { get; set; } = "";
    public string RequestedBy { get; set; } = "";
    public string RequestedByName { get; set; } = "";
    public string MessageJson { get; set; } = "{}";
    public string? Reason { get; set; }

    /// <summary>pending (waiting for approval), sent, failed or rejected.</summary>
    public string Status { get; set; } = "pending";

    public string? RemoteTaskId { get; set; }
    public string? RemoteState { get; set; }
    public string? ResponseJson { get; set; }
    public string? Error { get; set; }
    public string? DecidedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? SentAt { get; set; }
}

// ---------------------------------------------------------------- Storage

public sealed class Bucket
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>A public bucket serves its files to anyone with the path; a private one needs a key or a signed link.</summary>
    public bool Public { get; set; }

    public long MaxBytes { get; set; } = 50L * 1024 * 1024;

    /// <summary>Comma-separated content types, e.g. "image/png,image/jpeg". Empty allows any.</summary>
    public string? AllowedTypes { get; set; }

    public DateTime CreatedAt { get; set; }
}

public sealed class StoredFile
{
    public string ProjectId { get; set; } = "";
    public string Bucket { get; set; } = "";
    public string Path { get; set; } = "";
    public long Size { get; set; }
    public string ContentType { get; set; } = "application/octet-stream";
    public string Sha256 { get; set; } = "";

    /// <summary>Name of the blob on disk; a new upload writes a new blob, so a reader never sees half a file.</summary>
    public string BlobName { get; set; } = "";

    public long Version { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

// ---------------------------------------------------------------- Webhooks

/// <summary>Posts every change in its collections to a URL, signed, in order, retried until it lands.</summary>
public sealed class Webhook
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>Comma-separated collections; empty means all.</summary>
    public string? Collections { get; set; }

    /// <summary>Signs each delivery with HMAC-SHA256. Shown once at creation.</summary>
    public string Secret { get; set; } = "";

    public bool Active { get; set; } = true;

    /// <summary>The last sequence number delivered. Deliveries resume after it.</summary>
    public long LastSeq { get; set; }

    public int Failures { get; set; }
    public DateTime? NextAttemptAt { get; set; }

    /// <summary>The server delivering this webhook right now. Several servers share one database; only the lease holder delivers.</summary>
    public string? LeaseOwner { get; set; }

    public DateTime? LeaseUntil { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class WebhookDelivery
{
    public long Id { get; set; }
    public string WebhookId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public long FromSeq { get; set; }
    public long ToSeq { get; set; }
    public int Count { get; set; }
    public int? StatusCode { get; set; }
    public bool Succeeded { get; set; }
    public string? Error { get; set; }
    public int DurationMs { get; set; }
    public DateTime At { get; set; }
}

// ---------------------------------------------------------------- Accounts

/// <summary>A person with an Anchorbase account. Signs in with a password, or through their organisation's SSO.</summary>
public sealed class User
{
    public string Id { get; set; } = "";

    /// <summary>Lower-cased and trimmed; unique.</summary>
    public string Email { get; set; } = "";

    public string Name { get; set; } = "";

    /// <summary>Null for people who only ever sign in with SSO.</summary>
    public string? PasswordHash { get; set; }

    public DateTime? EmailVerifiedAt { get; set; }
    public int FailedLogins { get; set; }
    public DateTime? LockedUntil { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }
}

/// <summary>A team. Owns projects; its members open them in the studio. Can sign its people in with SSO.</summary>
public sealed class Organization
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Slug { get; set; } = "";
    public DateTime CreatedAt { get; set; }

    /// <summary>OpenID Connect issuer (authority) URL, e.g. https://login.microsoftonline.com/{tenant}/v2.0.</summary>
    public string? SsoIssuer { get; set; }

    public string? SsoClientId { get; set; }

    /// <summary>Encrypted with ASP.NET Data Protection.</summary>
    public string? SsoClientSecretProtected { get; set; }

    /// <summary>Comma-separated email domains that sign in through this organisation's SSO.</summary>
    public string? SsoDomains { get; set; }

    /// <summary>When true, people with those domains cannot sign in with a password.</summary>
    public bool SsoEnforced { get; set; }

    /// <summary>Role given to someone who signs in with SSO for the first time.</summary>
    public string SsoDefaultRole { get; set; } = OrgRoles.Member;

    public bool SsoEnabled => !string.IsNullOrEmpty(SsoIssuer) && !string.IsNullOrEmpty(SsoClientId);
}

public static class OrgRoles
{
    public const string Owner = "owner", Admin = "admin", Member = "member", Viewer = "viewer";
    public static readonly string[] All = [Owner, Admin, Member, Viewer];
    public static bool CanManage(string role) => role is Owner or Admin;
}

public sealed class Membership
{
    public string OrganizationId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Role { get; set; } = OrgRoles.Member;
    public DateTime CreatedAt { get; set; }
}

/// <summary>A signed-in browser. The cookie holds a random token; only its hash is stored.</summary>
public sealed class UserSession
{
    public string TokenHash { get; set; } = "";
    public string UserId { get; set; } = "";
    public string Method { get; set; } = "password";
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public string? UserAgent { get; set; }
}

/// <summary>A single-use link sent by email: verify an address, reset a password, or join an organisation.</summary>
public sealed class OneTimeToken
{
    public string TokenHash { get; set; } = "";

    /// <summary>verify_email, reset_password or invite.</summary>
    public string Purpose { get; set; } = "";

    public string Email { get; set; } = "";
    public string? UserId { get; set; }
    public string? OrganizationId { get; set; }
    public string? Role { get; set; }
    public string? InvitedBy { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
}

/// <summary>
/// One person's access to one project, overriding what their organisation role gives them (owner and admin always
/// have full control). Like SQL GRANT: a role, or custom grants per table, schema or bucket.
/// </summary>
public sealed class ProjectMember
{
    public string ProjectId { get; set; } = "";
    public string UserId { get; set; } = "";

    /// <summary>admin, editor, viewer, custom or none.</summary>
    public string Role { get; set; } = "editor";

    /// <summary>For custom: the grants, as JSON.</summary>
    public string GrantsJson { get; set; } = "[]";

    /// <summary>For custom: may decide proposals.</summary>
    public bool CanApprove { get; set; }

    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

// ---------------------------------------------------------------- Control plane

/// <summary>
/// Where every project lives. Kept in the global control plane, so any region can list an organisation's projects
/// and send a caller to the region that holds one. Holds no project data: only its name, organisation and region.
/// </summary>
public sealed class ProjectDirectoryEntry
{
    public string ProjectId { get; set; } = "";
    public string? OrganizationId { get; set; }
    public string Name { get; set; } = "";
    public string Region { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    /// <summary>The region the project was moved from, if it was ever moved.</summary>
    public string? MovedFrom { get; set; }
}

/// <summary>
/// Which region holds the project a key belongs to. Only the key's SHA-256 is kept, never the key. Lets any region
/// send a key's holder to the right place (421 with the address) instead of a bare "unknown key".
/// </summary>
public sealed class KeyDirectoryEntry
{
    public string KeyHash { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Region { get; set; } = "";
}

// ---------------------------------------------------------------- Gold

/// <summary>
/// A gold table: an aggregate over one silver table (group by fields, count, sum, average, min, max), kept up to date
/// incrementally from the audit log. <see cref="LastSeq"/> and <see cref="LastHash"/> say exactly which audit entries
/// it was built from, so anyone can rebuild it from the chain and check it.
/// </summary>
public sealed class GoldView
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string DefinitionJson { get; set; } = "{}";

    /// <summary>The source table, copied out of the definition so changes to it can be found quickly.</summary>
    public string Source { get; set; } = "";

    /// <summary>The audit sequence number this table is built up to.</summary>
    public long LastSeq { get; set; }

    /// <summary>The audit chain's hash at <see cref="LastSeq"/>.</summary>
    public string LastHash { get; set; } = "";

    public long Rows { get; set; }
    public DateTime? BuiltAt { get; set; }

    /// <summary>May be read by the organisation's cross-region reports. Off by default; turning it on is audited.</summary>
    public bool Shared { get; set; }

    /// <summary>Groups with fewer rows than this are left out of cross-region reports, so no single record can be picked out.</summary>
    public int MinGroupSize { get; set; } = 1;

    /// <summary>The domain pack that defined it, if any.</summary>
    public string? Pack { get; set; }

    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>One group of a gold table: its key values, the running totals that keep it incremental, and its output.</summary>
public sealed class GoldRow
{
    public string ProjectId { get; set; } = "";
    public string View { get; set; } = "";

    /// <summary>Hash of the group's key values.</summary>
    public string Key { get; set; } = "";

    public string KeyJson { get; set; } = "{}";
    public string StateJson { get; set; } = "{}";
    public string DataJson { get; set; } = "{}";
    public long Count { get; set; }
}

// ---------------------------------------------------------------- Lake

/// <summary>How far one dataset of a project has been exported to the lake (Parquet files in the region's storage).</summary>
public sealed class LakeExport
{
    public string ProjectId { get; set; } = "";

    /// <summary>bronze/audit, silver/{table} or gold/{view}.</summary>
    public string Dataset { get; set; } = "";

    public long LastSeq { get; set; }
    public string LastHash { get; set; } = "";
    public int Parts { get; set; }
    public long Rows { get; set; }
    public DateTime UpdatedAt { get; set; }
}

// ---------------------------------------------------------------- Embeddings

/// <summary>
/// How far the embedding worker has got with one vector field: first every existing row (the backfill), then each
/// change after that, from the audit log.
/// </summary>
public sealed class EmbeddingState
{
    public string ProjectId { get; set; } = "";
    public string Collection { get; set; } = "";
    public string Field { get; set; } = "";

    /// <summary>Changes after this audit entry are still to be looked at.</summary>
    public long LastSeq { get; set; }

    /// <summary>While filling in existing rows: rows after this sequence number are next. Null once done.</summary>
    public long? BackfillAfterSeq { get; set; }

    /// <summary>The backfill covers rows up to this sequence number; later changes come through the audit log.</summary>
    public long BackfillUntilSeq { get; set; }

    public long Embedded { get; set; }
    public string? LastError { get; set; }
    public DateTime UpdatedAt { get; set; }
}

// ---------------------------------------------------------------- Realtime across servers

/// <summary>Someone connected to a realtime channel, on any server. Rows whose heartbeat stops are ignored and cleared.</summary>
public sealed class PresenceRow
{
    public string ConnectionId { get; set; } = "";
    public string Channel { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string InstanceId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? StateJson { get; set; }
    public DateTime HeartbeatAt { get; set; }
}

// ---------------------------------------------------------------- Edge functions

/// <summary>
/// A JavaScript function the project runs: on a request to its address, on a schedule (cron), or from the studio.
/// It reads and writes the project through Anchorbase, as an agent of its own, so every change it makes is audited.
/// </summary>
public sealed class FunctionDef
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Description { get; set; }
    public string Code { get; set; } = "";
    public bool Enabled { get; set; } = true;

    /// <summary>Callable without a key (a webhook from another service, say). Off: callers need a key or a session.</summary>
    public bool Public { get; set; }

    /// <summary>Its row changes wait for a person's approval, like an agent's.</summary>
    public bool Approval { get; set; }

    public int TimeoutSeconds { get; set; } = 10;

    /// <summary>A cron expression (minute hour day month weekday), or null to run only on request.</summary>
    public string? Schedule { get; set; }

    /// <summary>The time zone the schedule is read in (IANA, e.g. Pacific/Auckland). Null means UTC.</summary>
    public string? TimeZone { get; set; }

    /// <summary>A topic whose new messages it runs on (a table's changes: table.orders). Null: not triggered by a topic.</summary>
    public string? Topic { get; set; }

    /// <summary>How many times a failed scheduled run, or a queued job that does not say, is tried again.</summary>
    public int Retries { get; set; }

    /// <summary>
    /// What happens to scheduled runs missed while every server was down: once (one run makes up for all of them, as soon
    /// as a server is back: the default), each (every missed occurrence runs, oldest first, up to a limit) or skip (a run
    /// more than five minutes late is dropped, and the next one runs as usual).
    /// </summary>
    public string MissedRuns { get; set; } = "once";

    /// <summary>The longest one job (a queued or scheduled run) may take, in seconds. Requests have <see cref="TimeoutSeconds"/>.</summary>
    public int JobTimeoutSeconds { get; set; } = 300;

    /// <summary>The most of its jobs that run at once, across every server.</summary>
    public int Concurrency { get; set; } = 5;

    public DateTime? NextRunAt { get; set; }
    public DateTime? LastRunAt { get; set; }
    public string? LastStatus { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>
/// A job: one run of a function, with a payload, now, later or at a set time. A job that fails is tried again after a
/// growing wait, up to its attempts; after the last it is held as failed until a person retries or cancels it. Scheduled
/// runs are jobs too. A server running a job holds it under a lease; if the server dies, the lease runs out and the job
/// is taken up again.
/// </summary>
public sealed class FunctionJob
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Function { get; set; } = "";

    /// <summary>The request body the function gets (JSON), or null.</summary>
    public string? PayloadJson { get; set; }

    /// <summary>job (queued by someone) or schedule (an occurrence of its cron schedule).</summary>
    public string Trigger { get; set; } = "job";

    /// <summary>For a scheduled run: the occurrence it is for.</summary>
    public DateTime? ScheduledFor { get; set; }

    /// <summary>Optional: a second job with the same key is not queued again (the first is returned).</summary>
    public string? Key { get; set; }

    /// <summary>queued, running, succeeded, failed (out of attempts, waiting for a person) or cancelled.</summary>
    public string Status { get; set; } = JobStatus.Queued;

    public DateTime RunAt { get; set; }
    public int Attempts { get; set; }
    public int MaxAttempts { get; set; } = 1;
    public string? LastError { get; set; }
    public string? LastRunId { get; set; }
    public string? LeaseOwner { get; set; }
    public DateTime? LeaseUntil { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public string CreatedByName { get; set; } = "";
    public DateTime? StartedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

public static class JobStatus
{
    public const string Queued = "queued", Running = "running", Succeeded = "succeeded", Failed = "failed", Cancelled = "cancelled";
}

/// <summary>A value a project's functions read as secrets.NAME, kept encrypted. Its value is never shown again.</summary>
public sealed class FunctionSecret
{
    public string ProjectId { get; set; } = "";
    public string Name { get; set; } = "";
    public string ValueProtected { get; set; } = "";
    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>One run of a function: what started it, how it ended, and what it logged.</summary>
public sealed class FunctionRun
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Function { get; set; } = "";

    /// <summary>request, schedule or studio.</summary>
    public string Trigger { get; set; } = "";

    public DateTime StartedAt { get; set; }
    public int Ms { get; set; }

    /// <summary>ok, error or timeout.</summary>
    public string Status { get; set; } = "";

    public int? StatusCode { get; set; }
    public string? Logs { get; set; }
    public string? Error { get; set; }
}

// ---------------------------------------------------------------- Sign-in for a project's own app users

/// <summary>How a project's app signs its users in, and what they may do with its tables.</summary>
public sealed class AppAuthConfig
{
    public string ProjectId { get; set; } = "";
    public bool Enabled { get; set; }
    public bool AllowSignUp { get; set; } = true;
    public bool PasswordSignIn { get; set; } = true;
    public bool ConfirmEmail { get; set; } = true;
    public bool MagicLinks { get; set; } = true;

    /// <summary>Data needs a second factor: users without one (or who did not use it) cannot read or change rows.</summary>
    public bool RequireMfa { get; set; }

    /// <summary>Where emailed links and sign-ins send people back to, and the other addresses allowed for that.</summary>
    public string? SiteUrl { get; set; }
    public string RedirectUrlsJson { get; set; } = "[]";

    /// <summary>The publishable key: an app sends it before anyone signs in. It may be public; the rules decide what it can see.</summary>
    public string PublicKey { get; set; } = "";

    /// <summary>Signs the project's user tokens (HS256), encrypted with the server's data protection keys.</summary>
    public string JwtSecretProtected { get; set; } = "";

    public int AccessTokenMinutes { get; set; } = 60;

    /// <summary>OAuth and OpenID Connect providers (see AppProvider), client secrets encrypted.</summary>
    public string ProvidersJson { get; set; } = "[]";

    /// <summary>Per table: who may read and change which rows (see AppTableRule).</summary>
    public string RulesJson { get; set; } = "[]";

    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>One of a project's app users: someone who signs in to the project's own app, not to Anchorbase.</summary>
public sealed class AppUser
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string Email { get; set; } = "";
    public DateTime? EmailConfirmedAt { get; set; }
    public string? PasswordHash { get; set; }

    /// <summary>What the app keeps about the user (name, avatar…), as JSON. The user can change it.</summary>
    public string MetadataJson { get; set; } = "{}";

    public DateTime CreatedAt { get; set; }
    public DateTime? LastSignInAt { get; set; }
    public DateTime? DisabledAt { get; set; }
    public string? MfaSecretProtected { get; set; }
    public DateTime? MfaEnabledAt { get; set; }
    public int FailedSignIns { get; set; }
    public DateTime? LockedUntil { get; set; }
}

/// <summary>An outside account (Google, GitHub…) linked to an app user.</summary>
public sealed class AppIdentity
{
    public string ProjectId { get; set; } = "";
    public string Provider { get; set; } = "";
    public string Subject { get; set; } = "";
    public string UserId { get; set; } = "";
    public string? Email { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>A one-time or refresh token, kept only as a hash: confirm, magic, recovery, refresh, mfa or oauth.</summary>
public sealed class AppToken
{
    public string Hash { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string? UserId { get; set; }
    public string Kind { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }

    /// <summary>What the token carries besides the user: a redirect, a PKCE verifier, a session id…</summary>
    public string? DataJson { get; set; }
}

// ---------------------------------------------------------------- Where each project's data lives

/// <summary>
/// Where a project's data lives: shared (the region's own database), database (a PostgreSQL database of its own on the
/// region's server, or a SQLite file of its own), or dedicated (a managed PostgreSQL server of its own, in a cloud).
/// Kept in the region's own (home) database.
/// </summary>
public sealed class ProjectPlacement
{
    public string ProjectId { get; set; } = "";

    /// <summary>shared, database or dedicated.</summary>
    public string Kind { get; set; } = "shared";

    /// <summary>local (the region's own server), azure, aws or gcp.</summary>
    public string Provider { get; set; } = "local";

    /// <summary>The server's host for a dedicated server; null means the region's own server.</summary>
    public string? Host { get; set; }
    public int? Port { get; set; }

    /// <summary>The database's name (PostgreSQL), or the file (SQLite).</summary>
    public string Database { get; set; } = "";

    /// <summary>A dedicated server's login; null means the region's own.</summary>
    public string? Username { get; set; }
    public string? PasswordProtected { get; set; }

    /// <summary>The size asked for (a dedicated server's tier), and the cloud's own id for it.</summary>
    public string? Size { get; set; }
    public string? ResourceId { get; set; }

    /// <summary>provisioning, ready or failed.</summary>
    public string Status { get; set; } = "ready";
    public string? Detail { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }
}
