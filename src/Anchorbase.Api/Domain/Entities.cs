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

    /// <summary>For a preview branch: the project it was made from, which its changes merge back into.</summary>
    public string? BranchOf { get; set; }

    /// <summary>For a preview branch: its name, such as a git branch ("feature/credit-limits").</summary>
    public string? BranchName { get; set; }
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

    /// <summary>After this, the key stops working. Null: it does not expire.</summary>
    public DateTime? ExpiresAt { get; set; }

    /// <summary>Set while the key is paused: it is refused until someone resumes it. The reason says who or what paused it.</summary>
    public DateTime? PausedAt { get; set; }

    public string? PausedReason { get; set; }

    /// <summary>The most changes (applied or proposed) the key may make in a day. Null: no limit.</summary>
    public int? WritesPerDay { get; set; }

    /// <summary>When the key last made a request (to the minute).</summary>
    public DateTime? LastUsedAt { get; set; }

    /// <summary>The key this one replaced when it was rotated, so the studio can show the line of keys.</summary>
    public string? RotatedFrom { get; set; }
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

    /// <summary>How many different people must approve before it applies (a policy can ask for two).</summary>
    public int RequiredApprovals { get; set; } = 1;

    /// <summary>Approvals so far, while more are needed: [{ id, name, at, note }].</summary>
    public string ApprovalsJson { get; set; } = "[]";

    /// <summary>The policy that held it, if one did.</summary>
    public string? Policy { get; set; }

    /// <summary>Changes asked for together share a set: approved or rejected as one.</summary>
    public string? ChangeSetId { get; set; }

    /// <summary>What it rested on besides its own row (a ProposalBasis): rows it points at, and what a delete takes with it.</summary>
    public string? BasisJson { get; set; }

    /// <summary>A pending proposal past this is expired and can no longer be approved.</summary>
    public DateTime? ExpiresAt { get; set; }

    public DateTime? NotifiedAt { get; set; }
    public DateTime? RemindedAt { get; set; }
}

/// <summary>A note on a proposal, by the agent or a person: questions, answers, why it was rejected.</summary>
public sealed class ProposalComment
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string ProposalId { get; set; } = "";
    public string ById { get; set; } = "";
    public string ByName { get; set; } = "";
    public string ByKind { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime At { get; set; }
}

/// <summary>
/// How a project governs changes: approval policies, who may approve, notifications, the agents' kill switch and
/// scheduled checks. One row per project; changing it is audited.
/// </summary>
public sealed class ProjectGovernance
{
    public string ProjectId { get; set; } = "";

    /// <summary>Approval policies, first match wins (see Services.ApprovalPolicy).</summary>
    public string PoliciesJson { get; set; } = "[]";

    /// <summary>Only signed-in people approve; keys (even owner keys) cannot.</summary>
    public bool ApprovalsByPeopleOnly { get; set; }

    /// <summary>People approve only from a session with a second factor (an authenticator, or single sign-on).</summary>
    public bool RequireStrongAuthToApprove { get; set; }

    /// <summary>Pending proposals expire after this many hours. 0: never.</summary>
    public int ProposalLifetimeHours { get; set; } = 168;

    /// <summary>Remind approvers about a proposal still pending after this many hours. 0: no reminder.</summary>
    public int RemindAfterHours { get; set; } = 24;

    /// <summary>Who hears about new proposals, problems and paused agents. Empty: the organisation's owners and admins.</summary>
    public string NotifyEmailsJson { get; set; } = "[]";

    /// <summary>Slack and Microsoft Teams incoming-webhook addresses, encrypted.</summary>
    public string? SlackWebhookProtected { get; set; }

    public string? TeamsWebhookProtected { get; set; }

    /// <summary>The kill switch: every agent key in the project is refused while set.</summary>
    public DateTime? AgentsPausedAt { get; set; }

    public string? AgentsPausedBy { get; set; }

    /// <summary>An agent key making more changes than this in a minute is paused at once and people are told. 0: off.</summary>
    public int PauseAgentAbovePerMinute { get; set; } = 600;

    /// <summary>How often the audit check runs by itself, in hours. 0: only when asked.</summary>
    public int VerifyEveryHours { get; set; } = 24;

    public DateTime? LastVerifiedAt { get; set; }
    public long LastVerifiedSeq { get; set; }
    public string? LastVerifiedHash { get; set; }
    public bool? LastVerifyValid { get; set; }

    /// <summary>
    /// The last check of the whole log and every row. Checks in between only walk the entries written since the last
    /// one (cheap on a long log); a full one runs every <see cref="FullVerifyEveryDays"/> days.
    /// </summary>
    public DateTime? LastFullVerifiedAt { get; set; }

    /// <summary>When this project was last backed up on schedule (claimed by one server at a time).</summary>
    public DateTime? LastBackupAt { get; set; }

    public int FullVerifyEveryDays { get; set; } = 7;

    public DateTime UpdatedAt { get; set; }
    public string UpdatedBy { get; set; } = "";
}

/// <summary>
/// A signed statement of the audit chain's head (project, sequence number, hash, time), kept here and published to
/// storage outside the database: a write-once bucket, a folder, or another service. Rewriting the log, even all of it
/// consistently, no longer matches the anchors already published.
/// </summary>
public sealed class AuditAnchor
{
    public string ProjectId { get; set; } = "";
    public long Seq { get; set; }
    public string Hash { get; set; } = "";
    public DateTime At { get; set; }

    /// <summary>The signed text: a small JSON object, signed byte for byte.</summary>
    public string Payload { get; set; } = "";

    public string KeyId { get; set; } = "";

    /// <summary>ES256 (ECDSA P-256 with SHA-256), raw r||s, base64url.</summary>
    public string Signature { get; set; } = "";

    /// <summary>Where it was published, for people; null when only kept here.</summary>
    public string? Location { get; set; }
}

/// <summary>A key that signs audit anchors. Its public half is served at /.well-known/anchorbase-anchor-keys.</summary>
public sealed class AnchorSigningKey
{
    public string Id { get; set; } = "";
    public string PublicKeyPem { get; set; } = "";

    /// <summary>The private key, encrypted with the deployment's data protection keys.</summary>
    public string PrivateKeyProtected { get; set; } = "";

    public DateTime CreatedAt { get; set; }
}

/// <summary>What agents read: counted per agent, table and minute, kept apart from the audit chain (reads change nothing).</summary>
public sealed class AccessLogEntry
{
    public long Id { get; set; }
    public string ProjectId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string ActorName { get; set; } = "";
    public string Collection { get; set; } = "";

    /// <summary>read, query, search, history, pull or stream.</summary>
    public string Action { get; set; } = "";

    public int Count { get; set; }

    /// <summary>A few of the row ids read, for a person looking at what an agent saw.</summary>
    public string? SampleIds { get; set; }

    /// <summary>rest, mcp, graphql, a2a, sync, kafka.</summary>
    public string? Via { get; set; }

    public DateTime At { get; set; }
}

public static class ProposalStatus
{
    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Rejected = "rejected";
    public const string Conflicted = "conflicted";

    /// <summary>Nobody decided it before the project's time limit.</summary>
    public const string Expired = "expired";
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

    /// <summary>
    /// How <see cref="Hash"/> was made. 0: over the before and after JSON themselves. 1: over their SHA-256 digests, so
    /// the JSON can later be erased (a person's data, on request) while the chain still verifies.
    /// </summary>
    public int Format { get; set; }

    /// <summary>Set when the entry's data was erased: the digests of the JSON that was there (format 1), and when.</summary>
    public string? BeforeDigest { get; set; }
    public string? AfterDigest { get; set; }
    public DateTime? ErasedAt { get; set; }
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
    string[]? EmbedFrom = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool Unique = false,
    System.Text.Json.Nodes.JsonNode? Default = null,
    decimal? Min = null,
    decimal? Max = null,
    int? MinLength = null,
    int? MaxLength = null,
    string? Pattern = null,
    string? OnDelete = null);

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

    /// <summary>The Cache-Control header the file is served with, e.g. "max-age=3600". Null: none.</summary>
    public string? CacheControl { get; set; }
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

    /// <summary>The authenticator app's secret (TOTP), encrypted. Set: sign-in with a password also needs a code.</summary>
    public string? MfaSecretProtected { get; set; }

    /// <summary>A secret being set up, until the person proves their app has it with a first code.</summary>
    public string? MfaPendingProtected { get; set; }

    public bool MfaEnabled => MfaSecretProtected is not null;

    public int FailedLogins { get; set; }
    public DateTime? LockedUntil { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? LastLoginAt { get; set; }

    /// <summary>Set by the platform admin: the person cannot sign in, and their sessions stop working, until it is lifted.</summary>
    public DateTime? SuspendedAt { get; set; }

    public string? SuspendedReason { get; set; }
}

/// <summary>
/// An agent's own PostgreSQL reader for SQL: a login role that can only read a schema of views made for it, one per
/// table it may read, with its hidden fields left out, masked ones masked and its row filter applied. Rebuilt when its
/// grants or the tables change (the fingerprint says what it was built from).
/// </summary>
public sealed class AgentSqlRole
{
    public string ProjectId { get; set; } = "";
    public string KeyId { get; set; } = "";

    /// <summary>The role's name, which is also the name of its schema of views.</summary>
    public string Role { get; set; } = "";

    public string PasswordProtected { get; set; } = "";
    public string Fingerprint { get; set; } = "";
    public DateTime BuiltAt { get; set; }
}

/// <summary>
/// What the platform admin did, from the admin dashboard or with the admin key: suspending people, pausing agents,
/// deleting or restoring projects, changing limits and servers. Kept in the control database.
/// </summary>
public sealed class PlatformAuditEntry
{
    public long Id { get; set; }
    public DateTime At { get; set; }
    public string ActorId { get; set; } = "";
    public string ActorName { get; set; } = "";
    public string Action { get; set; } = "";

    /// <summary>What it was done to: a project, organisation, person or server.</summary>
    public string? Target { get; set; }

    public string? Detail { get; set; }
    public string? Ip { get; set; }
}

/// <summary>A team. Owns projects; its members open them in the studio. Can sign its people in with SSO.</summary>
public sealed class Organization
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";

    /// <summary>Regions its projects may live in (comma separated); null, any. Checked when a project is made or moved.</summary>
    public string? AllowedRegions { get; set; }

    /// <summary>Limits set by the platform: projects in all, rows in each project, file bytes in each. Null, no limit.</summary>
    public int? MaxProjects { get; set; }
    public long? MaxRowsPerProject { get; set; }
    public long? MaxStorageBytesPerProject { get; set; }
    public string Slug { get; set; } = "";
    public DateTime CreatedAt { get; set; }

    /// <summary>OpenID Connect issuer (authority) URL, e.g. https://login.microsoftonline.com/{tenant}/v2.0.</summary>
    public string? SsoIssuer { get; set; }

    public string? SsoClientId { get; set; }

    /// <summary>Encrypted with ASP.NET Data Protection.</summary>
    public string? SsoClientSecretProtected { get; set; }

    /// <summary>Comma-separated email domains that sign in through this organisation's SSO.</summary>
    public string? SsoDomains { get; set; }

    /// <summary>
    /// The domains among <see cref="SsoDomains"/> the organisation has proved it controls, with a DNS TXT record. Only these
    /// sign anyone in: otherwise anyone could claim someone else's domain and sign in as its people.
    /// </summary>
    public string? SsoVerifiedDomains { get; set; }

    /// <summary>The value the organisation's TXT records must carry (see DomainProof).</summary>
    public string? SsoDomainToken { get; set; }

    /// <summary>When true, people with those domains cannot sign in with a password.</summary>
    public bool SsoEnforced { get; set; }

    /// <summary>Role given to someone who signs in with SSO for the first time.</summary>
    public string SsoDefaultRole { get; set; } = OrgRoles.Member;

    /// <summary>Which kind of identity provider signs people in: "oidc" (also when null) or "saml".</summary>
    public string? SsoProtocol { get; set; }

    /// <summary>SAML: the identity provider's entity id, the Issuer its responses must carry.</summary>
    public string? SamlEntityId { get; set; }

    /// <summary>SAML: where the browser is sent to sign in (the provider's HTTP-Redirect single sign-on URL).</summary>
    public string? SamlSsoUrl { get; set; }

    /// <summary>
    /// SAML: the certificates whose keys may sign responses (base64 DER, comma separated; more than one while the
    /// provider rotates its key). Only these are trusted; a certificate sent inside a response never is.
    /// </summary>
    public string? SamlCertificates { get; set; }

    /// <summary>SAML: where the metadata was read from, if it came from a URL, so an owner can read it again.</summary>
    public string? SamlMetadataUrl { get; set; }

    public bool SsoEnabled => SsoProtocol == "saml"
        ? !string.IsNullOrEmpty(SamlEntityId) && !string.IsNullOrEmpty(SamlSsoUrl) && !string.IsNullOrEmpty(SamlCertificates)
        : !string.IsNullOrEmpty(SsoIssuer) && !string.IsNullOrEmpty(SsoClientId);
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

/// <summary>
/// A SAML request this server sent, or a SAML assertion it accepted, kept until it expires so that each is used once.
/// The id is a hash: of the request id, or of the identity provider's entity id and the assertion id.
/// </summary>
public sealed class SamlMessageId
{
    public string Id { get; set; } = "";

    /// <summary>request or assertion.</summary>
    public string Kind { get; set; } = "";

    public string OrganizationId { get; set; } = "";
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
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
    /// <summary>The source as written: JavaScript, or TypeScript (see <see cref="Language"/>).</summary>
    public string Code { get; set; } = "";

    /// <summary>javascript or typescript.</summary>
    public string Language { get; set; } = "javascript";

    /// <summary>For TypeScript: the JavaScript made from it when it was saved, which is what runs.</summary>
    public string? Compiled { get; set; }

    /// <summary>What runs: the code itself, or what TypeScript compiled to.</summary>
    public string RunnableCode => Language == "typescript" ? Compiled ?? "" : Code;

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

    /// <summary>Sign-in by phone with a code sent by text message. Off until the project turns it on.</summary>
    public bool PhoneSignIn { get; set; }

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

    /// <summary>Websites whose browser code may call this project's API (CORS), e.g. https://app.example.com. "*" for any.</summary>
    public string AllowedOriginsJson { get; set; } = "[]";

    /// <summary>What app users may do with each bucket's files (<see cref="Auth.AppBucketRule"/>), as JSON.</summary>
    public string StorageRulesJson { get; set; } = "[]";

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

    /// <summary>The user's phone number in E.164 (+64210000000), set once a code sent to it was entered. Null for none.</summary>
    public string? Phone { get; set; }

    public DateTime? PhoneConfirmedAt { get; set; }

    /// <summary>What the app keeps about the user (name, avatar…), as JSON. The user can change it.</summary>
    public string MetadataJson { get; set; } = "{}";

    /// <summary>What the project says about the user (team, plan, role…), for policies. Only the project sets it.</summary>
    public string ClaimsJson { get; set; } = "{}";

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

/// <summary>
/// A one-time code sent by text message: to sign in by phone (purpose sms) or to add a number to an account
/// (phone_change). Kept only as a salted hash. Every request for a code leaves a row, sent or not, so the send limits
/// count the same for numbers with and without an account.
/// </summary>
public sealed class AppPhoneCode
{
    public string Id { get; set; } = "";
    public string ProjectId { get; set; } = "";

    /// <summary>The number in E.164.</summary>
    public string Phone { get; set; } = "";

    /// <summary>sms or phone_change.</summary>
    public string Purpose { get; set; } = "";

    /// <summary>For phone_change: the user adding the number.</summary>
    public string? UserId { get; set; }

    /// <summary>For sms: whether entering the code may make a new account.</summary>
    public bool CreateUser { get; set; }

    public string Salt { get; set; } = "";
    public string CodeHash { get; set; } = "";

    /// <summary>A hash of the client address that asked, for the per-address limit.</summary>
    public string IpHash { get; set; } = "";

    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public int Attempts { get; set; }

    /// <summary>When it was used, replaced or given up on. Set at once for a request that sent nothing.</summary>
    public DateTime? UsedAt { get; set; }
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

/// <summary>
/// The organisation's own log: who joined, left or changed role, who changed sign-in settings, which projects were
/// created or deleted, and sign-ins. Kept in the control database (projects keep their own, hash-chained, logs).
/// </summary>
public sealed class OrgAuditEntry
{
    public long Id { get; set; }
    public string OrganizationId { get; set; } = "";
    public DateTime At { get; set; }
    public string ActorId { get; set; } = "";
    public string ActorName { get; set; } = "";
    public string Action { get; set; } = "";

    /// <summary>What it was done to: a person's email, a project id, a domain.</summary>
    public string? Target { get; set; }

    public string? Detail { get; set; }
    public string? Ip { get; set; }
}

/// <summary>
/// Where a log is streamed as it grows: a SIEM's HTTP collector (Splunk HEC, Datadog logs, anything taking NDJSON or
/// CEF). OwnerId is the project (a project's sink, in its database) or the organisation (in the control database).
/// </summary>
public sealed class AuditSink
{
    public string Id { get; set; } = "";
    public string OwnerId { get; set; } = "";
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";

    /// <summary>ndjson, splunk, datadog or cef.</summary>
    public string Format { get; set; } = "ndjson";

    /// <summary>A header sent with every batch (Authorization for Splunk, DD-API-KEY for Datadog); its value encrypted.</summary>
    public string? HeaderName { get; set; }
    public string? HeaderValueProtected { get; set; }

    /// <summary>Send each change's before and after data too. Off by default: logs often go further than the data should.</summary>
    public bool IncludeData { get; set; }

    /// <summary>The last entry sent (sequence number for a project, id for an organisation).</summary>
    public long Cursor { get; set; }

    public DateTime? LeaseUntil { get; set; }
    public DateTime? LastSentAt { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
}

/// <summary>An MCP client that registered itself (OAuth dynamic client registration). Public: it has no secret, and uses PKCE.</summary>
public sealed class OAuthClient
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string RedirectUrisJson { get; set; } = "[]";
    public DateTime CreatedAt { get; set; }
    public DateTime? LastUsedAt { get; set; }
}

/// <summary>
/// A person let an MCP client use one project: the client works as an agent key made for it (listed, paused and revoked
/// under Access like any other), with short-lived access tokens and a refresh token that changes each time it is used.
/// </summary>
public sealed class OAuthGrant
{
    public string Id { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string UserId { get; set; } = "";
    public string ProjectId { get; set; } = "";
    public string KeyId { get; set; } = "";

    /// <summary>Of the authorization code that made it: a code works once.</summary>
    public string CodeHash { get; set; } = "";

    public string RefreshHash { get; set; } = "";
    public DateTime RefreshExpiresAt { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? RevokedAt { get; set; }
}

/// <summary>
/// A write sent with an Idempotency-Key header, and the answer it got: the same key again (from the same caller, with the
/// same request) gets the same answer, without the write happening twice. Kept for a day.
/// </summary>
public sealed class IdempotencyRecord
{
    public string ProjectId { get; set; } = "";
    public string ActorId { get; set; } = "";
    public string Key { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public int Status { get; set; }
    public string? ContentType { get; set; }
    public string? Body { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? CompletedAt { get; set; }
}

/// <summary>A preview branch of a project, kept in the parent's database: when it was made, merged and deleted.</summary>
public sealed class ProjectBranch
{
    public string ParentId { get; set; } = "";
    public string BranchId { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime CreatedAt { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? MergedAt { get; set; }
    public string? MergedBy { get; set; }
    public DateTime? DeletedAt { get; set; }
}

/// <summary>
/// A PostgreSQL server the region may put projects on (a dedicated server): one the operator runs or rents, registered
/// with a login that may create databases. Projects placed there get a database (and, where allowed, a login) of their
/// own on it. OrganizationId: only that organisation's projects may use it; null, any.
/// </summary>
public sealed class DatabaseServer
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 5432;
    public string AdminUsername { get; set; } = "";
    public string AdminPasswordProtected { get; set; } = "";

    /// <summary>disable, prefer or require (Npgsql's SSL modes).</summary>
    public string SslMode { get; set; } = "prefer";

    /// <summary>Where it runs, for people: self, azure, aws, gcp.</summary>
    public string Provider { get; set; } = "self";

    public string? OrganizationId { get; set; }
    public DateTime CreatedAt { get; set; }
}

/// <summary>The region a database belongs to, written the first time a server uses it and checked every time after.</summary>
public sealed class RegionStamp
{
    public int Id { get; set; } = 1;
    public string Region { get; set; } = "";
    public DateTime StampedAt { get; set; }
}
