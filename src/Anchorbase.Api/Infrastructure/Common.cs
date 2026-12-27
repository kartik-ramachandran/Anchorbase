using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Anchorbase.Api.Infrastructure;

/// <summary>
/// Proxies in front of Anchorbase. Only with Enabled are X-Forwarded-For and X-Forwarded-Proto believed, and then only from
/// the proxies and networks listed (none listed: from anyone, for a proxy whose address changes; keep the app unreachable
/// except through it). Without this, behind a proxy every client shares one rate limit and cookies lose Secure.
/// </summary>
public sealed class ProxyOptions
{
    public bool Enabled { get; set; }

    /// <summary>Proxy addresses, e.g. 10.0.0.4.</summary>
    public List<string> KnownProxies { get; set; } = [];

    /// <summary>Proxy networks, e.g. 10.0.0.0/8.</summary>
    public List<string> KnownNetworks { get; set; } = [];

    /// <summary>How many proxies deep to look: 1 for one load balancer.</summary>
    public int ForwardLimit { get; set; } = 1;
}

public sealed class AnchorOptions
{
    /// <summary>The region this deployment serves. Every project created here is pinned to it.</summary>
    public string Region { get; set; } = "";

    /// <summary>Platform admin key. It can create projects and nothing else; it cannot read project data.</summary>
    public string AdminKey { get; set; } = "";

    /// <summary>
    /// Email addresses of accounts that may open the admin dashboard (/admin) when signed in, besides anyone holding the
    /// admin key. Like the key, they see and run the platform, never a project's data.
    /// </summary>
    public List<string> PlatformAdmins { get; set; } = [];

    /// <summary>Those accounts must have signed in with a second factor or SSO to use the dashboard. On by default.</summary>
    public bool PlatformAdminsNeedStrongSignIn { get; set; } = true;

    /// <summary>Rows, audit entries or messages sent in each part when a project moves region. Files go one at a time.</summary>
    public int MoveBatchSize { get; set; } = 2000;

    /// <summary>Where stored files live on disk. Keep it on a disk in this deployment's region.</summary>
    public string StorageRoot { get; set; } = "data/files";

    /// <summary>Signs short-lived file links. Required to hand out signed links.</summary>
    public string SigningKey { get; set; } = "";

    /// <summary>The address other agents reach this deployment on, for agent cards. Defaults to the request's host.</summary>
    public string? PublicUrl { get; set; }

    /// <summary>
    /// Allow webhooks and remote agents on private network addresses (localhost, 10.x, 192.168.x).
    /// Off in production so a key holder cannot make the server call into its own network.
    /// </summary>
    public bool AllowPrivateNetworkTargets { get; set; }

    /// <summary>PBKDF2-SHA256 iterations for account passwords. OWASP recommends 600,000.</summary>
    public int PasswordIterations { get; set; } = 600_000;

    /// <summary>Requests per minute, per client address, to the sign-in, sign-up and reset endpoints.</summary>
    public int AuthRequestsPerMinute { get; set; } = 30;

    /// <summary>Lets people create accounts themselves. Off means invitations only.</summary>
    public bool AllowSignup { get; set; } = true;

    /// <summary>
    /// Requests per minute for each key (or signed-in person, or address), across the API, MCP and GraphQL. Stops one
    /// runaway agent from starving everyone else. 0 turns the limit off (benchmarks, bulk loads from one key).
    /// </summary>
    public int RequestsPerMinutePerKey { get; set; } = 6000;

    /// <summary>
    /// How often, in seconds, the governance worker tells approvers about new proposals, sends reminders, expires stale
    /// proposals and runs scheduled audit checks. 0 turns it off (tests run it themselves).
    /// </summary>
    public int GovernanceWorkerSeconds { get; set; } = 30;

    /// <summary>How often new audit entries are streamed to SIEM sinks, in seconds. 0: never by itself.</summary>
    public int AuditForwardSeconds { get; set; } = 10;

    /// <summary>How long the record of what agents read is kept, in days.</summary>
    public int AccessLogDays { get; set; } = 90;

    /// <summary>When Anchorbase runs behind a load balancer or proxy that does TLS: which ones to believe about the client.</summary>
    public ProxyOptions Proxy { get; set; } = new();

    public SmtpOptions Smtp { get; set; } = new();

    /// <summary>Text messages, for app users who sign in by phone. See <see cref="SmsOptions"/>.</summary>
    public SmsOptions Sms { get; set; } = new();

    /// <summary>
    /// Every region and the address its deployment answers on, e.g. { "nz-north": "https://nz.example.com" }.
    /// Used to send callers to the region that holds a project, and for one region to call another.
    /// </summary>
    public Dictionary<string, string> Regions { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Shared secret regions use to call each other (create a project elsewhere, move one, run cross-region gold
    /// reports). Empty turns those calls off.
    /// </summary>
    public string InterRegionKey { get; set; } = "";

    /// <summary>Names this server among several sharing one database. Defaults to a random id per process.</summary>
    public string InstanceId { get; set; } = $"{Environment.MachineName}-{Guid.NewGuid():N}";

    /// <summary>Set to share the sign-in cookie across regional hosts, e.g. ".example.com".</summary>
    public string? CookieDomain { get; set; }

    /// <summary>Where files and lake exports are kept: on disk (default) or in Azure Blob storage in this region.</summary>
    public BlobOptions Blobs { get; set; } = new();

    public LakeOptions Lake { get; set; } = new();

    /// <summary>Resumable uploads and image transformations. See <see cref="Anchorbase.Api.Storage.StorageOptions"/>.</summary>
    public Anchorbase.Api.Storage.StorageOptions Storage { get; set; } = new();

    /// <summary>Where signed audit anchors are published. See <see cref="AnchorPublishOptions"/>.</summary>
    public AnchorPublishOptions Anchors { get; set; } = new();

    /// <summary>Scheduled backups of every project. See <see cref="BackupOptions"/>.</summary>
    public BackupOptions Backups { get; set; } = new();

    public EmbeddingOptions Embeddings { get; set; } = new();

    /// <summary>Limits on GraphQL subscriptions (WebSockets). See <see cref="Graph.GraphQLOptions"/>.</summary>
    public Graph.GraphQLOptions GraphQL { get; set; } = new();

    /// <summary>Octa, the studio's assistant: which model answers it.</summary>
    public AssistantOptions Assistant { get; set; } = new();

    /// <summary>
    /// New projects get silver (typed tables kept in step with every write) unless this is false. Each project can turn
    /// it on or off later; off made a 500-row push about 10% faster when measured.
    /// </summary>
    public bool SilverByDefault { get; set; } = true;

    /// <summary>How often, in seconds, gold tables behind the audit log are brought up to date. 0 turns the background refresh off.</summary>
    public int GoldRefreshSeconds { get; set; } = 5;

    /// <summary>
    /// How many days a dropped table can be restored, rows and all, before it is deleted for good. 0 deletes it at once.
    /// </summary>
    public int DroppedTableDays { get; set; } = 7;

    /// <summary>The longest an edge function may run, in seconds. Each function sets its own limit up to this.</summary>
    public int FunctionMaxSeconds { get; set; } = 60;

    /// <summary>
    /// The cloud this deployment runs on (azure, aws, gcp, or anything else, such as on-premises). Reported with
    /// residency, so a reviewer sees both where and with whom the data is kept. Regions may run on different clouds.
    /// </summary>
    public string Cloud { get; set; } = "unspecified";

    /// <summary>The cloud each region runs on, for listing regions: { "nz-north": "aws", "au-east": "azure" }.</summary>
    public Dictionary<string, string> RegionClouds { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The address of this region's own deployment, from <see cref="Regions"/>.</summary>
    public string? EndpointFor(string region) => Regions.TryGetValue(region, out var url) ? url.TrimEnd('/') : null;

    /// <summary>Streams: Kafka-style topics, and the Kafka protocol listener.</summary>
    public StreamOptions Streams { get; set; } = new();

    /// <summary>Jobs: functions run later, at a time, or on their schedule, with retries.</summary>
    public JobOptions Jobs { get; set; } = new();
}

/// <summary>Jobs (Anchorbase:Jobs).</summary>
public sealed class JobOptions
{
    /// <summary>The longest any job may run, in seconds. Each function sets its own job time limit up to this.</summary>
    public int MaxSeconds { get; set; } = 900;

    /// <summary>How many jobs one server runs at once. Each function also has its own limit, across servers.</summary>
    public int SlotsPerServer { get; set; } = 8;

    /// <summary>How often servers look for jobs that are due, in milliseconds (a job queued on this server wakes it at once).</summary>
    public int PollMilliseconds { get; set; } = 1000;

    /// <summary>The first wait before trying a failed job again, in seconds. Each further try waits twice as long.</summary>
    public int BackoffSeconds { get; set; } = 10;

    /// <summary>The longest wait between tries, in seconds.</summary>
    public int MaxBackoffSeconds { get; set; } = 3600;

    /// <summary>The most attempts a job may have.</summary>
    public int MaxAttempts { get; set; } = 25;

    /// <summary>How many days finished and cancelled jobs are kept. Failed jobs stay until a person deals with them.</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>The most missed scheduled runs made up at once, when a function runs each one it missed.</summary>
    public int MaxCatchUp { get; set; } = 100;
}

/// <summary>Streams (Anchorbase:Streams). Every limit here applies to every project on this deployment.</summary>
public sealed class StreamOptions
{
    /// <summary>Off: the streams API, its workers and the Kafka listener are not started.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How long a new topic keeps messages unless it says otherwise, in hours. 0 keeps them for ever. Kafka's default is 168 (7 days).</summary>
    public int DefaultRetentionHours { get; set; } = 168;

    /// <summary>The most partitions a topic may have.</summary>
    public int MaxPartitions { get; set; } = 256;

    /// <summary>The largest message value, in bytes (Kafka's default is about 1 MiB).</summary>
    public int MaxMessageBytes { get; set; } = 1024 * 1024;

    /// <summary>The most messages one publish request may carry over HTTP.</summary>
    public int MaxMessagesPerRequest { get; set; } = 1000;

    /// <summary>How often expired messages are removed, in seconds.</summary>
    public int RetentionCheckSeconds { get; set; } = 60;

    /// <summary>How often functions triggered by a topic look for new messages, in milliseconds.</summary>
    public int TriggerPollMilliseconds { get; set; } = 1000;

    /// <summary>The most messages a topic-triggered function is given in one run.</summary>
    public int TriggerBatch { get; set; } = 100;

    /// <summary>How long a consumer group member may go without polling before its partitions go to others, unless it asks for a different time.</summary>
    public int SessionSeconds { get; set; } = 30;

    public KafkaOptions Kafka { get; set; } = new();
}

/// <summary>
/// The Kafka protocol listener (Anchorbase:Streams:Kafka). Kafka clients sign in with SASL/PLAIN: any user name (the
/// project id, by convention) and a project key as the password, and get exactly that key's grants. Use TLS
/// (<see cref="CertificatePath"/>) anywhere the network is not private: PLAIN sends the key as it is.
/// </summary>
public sealed class KafkaOptions
{
    /// <summary>Off by default: turn it on to let Kafka clients connect.</summary>
    public bool Enabled { get; set; }

    /// <summary>The address to listen on: 0.0.0.0 for every interface, 127.0.0.1 for this machine only.</summary>
    public string ListenAddress { get; set; } = "0.0.0.0";

    public int Port { get; set; } = 9092;

    /// <summary>The host name clients are told to connect to (Kafka's advertised.listeners). Must reach this server.</summary>
    public string AdvertisedHost { get; set; } = "localhost";

    /// <summary>The port clients are told to use, when it differs from <see cref="Port"/> (behind a port mapping).</summary>
    public int? AdvertisedPort { get; set; }

    /// <summary>
    /// This server's broker id. With several servers, give each its own (0, 1, 2...) and its own advertised address:
    /// they share the partitions and the group coordinators between them.
    /// </summary>
    public int NodeId { get; set; }

    /// <summary>A .pfx certificate: with it, the listener speaks TLS (SASL_SSL); without, SASL_PLAINTEXT.</summary>
    public string? CertificatePath { get; set; }

    public string? CertificatePassword { get; set; }

    /// <summary>The largest request a client may send, in bytes (Kafka's socket.request.max.bytes).</summary>
    public int MaxRequestBytes { get; set; } = 100 * 1024 * 1024;

    /// <summary>How long a new consumer group waits for more members before its first assignment, in milliseconds (Kafka's group.initial.rebalance.delay.ms).</summary>
    public int InitialRebalanceDelayMs { get; set; } = 3000;

    /// <summary>The most connections at once, from every client together.</summary>
    public int MaxConnections { get; set; } = 1000;
}

public sealed class BlobOptions
{
    /// <summary>"disk", "azure" or "s3" (AWS S3, or anything that speaks S3: Cloudflare R2, MinIO, Google Cloud Storage).</summary>
    public string Provider { get; set; } = "disk";

    /// <summary>S3 bucket. Use one in this deployment's region.</summary>
    public string? S3Bucket { get; set; }

    /// <summary>AWS region of the bucket, e.g. ap-southeast-6 (Auckland). Also the signing region for S3-compatible stores.</summary>
    public string? S3Region { get; set; }

    /// <summary>
    /// For S3-compatible stores only: their address, e.g. https://storage.googleapis.com, https://&lt;account&gt;.r2.cloudflarestorage.com
    /// or http://localhost:9000 (MinIO). Leave empty for AWS.
    /// </summary>
    public string? S3ServiceUrl { get; set; }

    /// <summary>Access key and secret. Leave empty on AWS to use the instance's role (the default credential chain).</summary>
    public string? S3AccessKey { get; set; }

    public string? S3SecretKey { get; set; }

    /// <summary>Path-style addresses (bucket in the path, not the host name): MinIO needs this.</summary>
    public bool S3ForcePathStyle { get; set; }

    /// <summary>Azure Storage connection string. Use an account in this deployment's region.</summary>
    public string? AzureConnectionString { get; set; }

    /// <summary>Azure Blob container. Created if missing.</summary>
    public string AzureContainer { get; set; } = "anchorbase";
}

/// <summary>
/// Where embeddings come from. "hashing" (the default) runs here: no text leaves the server, and similar wording gives
/// similar vectors, but it does not understand meaning. For real semantic search use a model: "openai" (any
/// OpenAI-compatible endpoint: OpenAI, Ollama, vLLM, LM Studio) or "azure-openai". Text sent to a model leaves this
/// deployment: use an endpoint in this region to keep the residency promise.
/// </summary>
public sealed class EmbeddingOptions
{
    /// <summary>hashing, openai, azure-openai, or none.</summary>
    public string Provider { get; set; } = "hashing";

    /// <summary>
    /// openai: the API base, e.g. https://api.openai.com/v1 or http://localhost:11434/v1 (Ollama).
    /// azure-openai: the resource, e.g. https://my-resource.openai.azure.com.
    /// </summary>
    public string? Endpoint { get; set; }

    public string? ApiKey { get; set; }

    /// <summary>The model (openai) or deployment name (azure-openai), e.g. text-embedding-3-small.</summary>
    public string? Model { get; set; }

    public string AzureApiVersion { get; set; } = "2024-10-21";

    /// <summary>Texts sent to the provider in one call.</summary>
    public int BatchSize { get; set; } = 64;

    /// <summary>How often, in seconds, the embedding worker looks for rows to embed. 0 turns the background worker off.</summary>
    public int WorkerSeconds { get; set; } = 3;
}

/// <summary>
/// Octa, the assistant in the studio. Provider: "anthropic" (Claude, through Anthropic's API), "openai" (any
/// OpenAI-compatible chat API: OpenAI, Ollama, LM Studio, vLLM), "azure-openai", or "none" (off, the default).
/// The model reads what Octa looks up for the person (rows, schema, audit entries). With a hosted model that text
/// leaves this deployment; a model running on your own machine or in this region keeps the residency promise.
/// </summary>
public sealed class AssistantOptions
{
    public string Provider { get; set; } = "none";

    /// <summary>
    /// openai: the API base, e.g. http://localhost:11434/v1 (Ollama) or https://api.openai.com/v1.
    /// azure-openai: the resource, e.g. https://my-resource.openai.azure.com. anthropic: leave empty.
    /// </summary>
    public string? Endpoint { get; set; }

    /// <summary>anthropic: leave empty to use ANTHROPIC_API_KEY or an `ant auth login` sign-in on this machine.</summary>
    public string? ApiKey { get; set; }

    /// <summary>The model, or the deployment name on Azure. anthropic defaults to claude-opus-5-5.</summary>
    public string? Model { get; set; }

    public string AzureApiVersion { get; set; } = "2024-10-21";

    /// <summary>anthropic: how hard Claude thinks before answering (low, medium, high, xhigh, max).</summary>
    public string Effort { get; set; } = "medium";

    /// <summary>Most rounds of tool calls in one answer.</summary>
    public int MaxSteps { get; set; } = 10;

    public int MaxTokens { get; set; } = 16000;

    /// <summary>Seconds to wait for the model; local models on a laptop can be slow.</summary>
    public int TimeoutSeconds { get; set; } = 240;

    public bool Enabled => !string.Equals(Provider, "none", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(Provider);
}

/// <summary>
/// Signed audit anchors: after each scheduled audit check that passes, the chain's head is signed and published outside
/// the database, never overwritten. For real write-once storage, point Store at a bucket with S3 Object Lock (compliance
/// mode) or an Azure container with an immutability policy: then not even this server can change what it published.
/// </summary>
/// <summary>
/// Backups: each project, whole (rows, audit log, settings, files), as one compressed file, on a schedule, kept for a
/// while, and each one checked by reading it back and verifying its audit chain. For a database server's own
/// point-in-time recovery (PostgreSQL WAL archiving, a cloud database's PITR), see DEPLOYMENT.md: these sit on top.
/// </summary>
public sealed class BackupOptions
{
    /// <summary>How often each project is backed up, in hours. 0: only when asked.</summary>
    public int EveryHours { get; set; } = 24;

    /// <summary>How long backups are kept, in days. The newest is always kept.</summary>
    public int KeepDays { get; set; } = 14;

    /// <summary>"blobs" (the region's store, under backups/; the default), "disk", "s3", "azure" or "none".</summary>
    public string Store { get; set; } = "blobs";

    public BlobOptions Blobs { get; set; } = new();

    public string? Folder { get; set; }
}

public sealed class AnchorPublishOptions
{
    /// <summary>
    /// "blobs": the region's own blob store, under anchors/ (the default). "disk", "s3" or "azure": a store of their own,
    /// set in <see cref="Blobs"/> (with <see cref="Folder"/> for disk). "none": kept in the project's database only.
    /// </summary>
    public string Store { get; set; } = "blobs";

    public BlobOptions Blobs { get; set; } = new();

    /// <summary>For Store "disk": the folder.</summary>
    public string? Folder { get; set; }

    /// <summary>Also POST each anchor here as JSON: a transparency log, or another organisation keeping a copy.</summary>
    public string? WebhookUrl { get; set; }

    /// <summary>
    /// An ECDSA P-256 private key (PEM) to sign with, from a secret store or KMS export. Without it a key is made once and
    /// kept in the control database, encrypted with the data protection keys.
    /// </summary>
    public string? SigningKeyPem { get; set; }
}

public sealed class LakeOptions
{
    /// <summary>How often, in seconds, every project's new audit entries are exported to Parquet. 0 means only on request.</summary>
    public int ExportSeconds { get; set; }

    /// <summary>Most audit entries in one Parquet file.</summary>
    public int MaxRowsPerPart { get; set; } = 100_000;
}

/// <summary>Outgoing email. Without a host, emails are written to the outbox folder and logged instead of sent.</summary>
public sealed class SmtpOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public string? User { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = "Anchorbase <no-reply@anchorbase.local>";
    public bool UseTls { get; set; } = true;
    public string OutboxFolder { get; set; } = "data/outbox";
}

/// <summary>
/// Text messages (Anchorbase:Sms): the one-time codes app users sign in with by phone. Provider "outbox" (the default)
/// keeps them in a folder instead of sending them; "twilio" sends them. The limits apply to every project here.
/// </summary>
public sealed class SmsOptions
{
    /// <summary>outbox or twilio.</summary>
    public string Provider { get; set; } = "outbox";

    /// <summary>Where the outbox provider writes messages.</summary>
    public string OutboxFolder { get; set; } = "data/sms-outbox";

    public TwilioOptions Twilio { get; set; } = new();

    /// <summary>How long a code works, in minutes.</summary>
    public int CodeMinutes { get; set; } = 5;

    /// <summary>Wrong tries a code allows before it stops working.</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>The wait before another code goes to the same number, in seconds.</summary>
    public int ResendSeconds { get; set; } = 60;

    /// <summary>The most codes one number gets in an hour, per project.</summary>
    public int SendsPerPhonePerHour { get; set; } = 5;

    /// <summary>The most codes asked for from one client address in an hour, per project.</summary>
    public int SendsPerIpPerHour { get; set; } = 20;

    /// <summary>The most codes one project sends in an hour, from everyone together. Caps the cost of an attack from many addresses.</summary>
    public int SendsPerProjectPerHour { get; set; } = 1000;
}

/// <summary>Twilio's Messages API. The auth token is a secret: keep it in a secret store, not in appsettings.json.</summary>
public sealed class TwilioOptions
{
    /// <summary>The account SID, AC….</summary>
    public string? AccountSid { get; set; }

    public string? AuthToken { get; set; }

    /// <summary>The number messages come from, in E.164 (+1…). Or set <see cref="MessagingServiceSid"/> instead.</summary>
    public string? From { get; set; }

    /// <summary>A messaging service, MG…: Twilio picks the sending number. Used instead of From when set.</summary>
    public string? MessagingServiceSid { get; set; }

    /// <summary>Twilio's API address. Change it only for a proxy or a test double.</summary>
    public string ApiBase { get; set; } = "https://api.twilio.com";
}

public static class Clock
{
    /// <summary>Now, truncated to milliseconds so a timestamp hashes the same after a database round trip.</summary>
    public static DateTime Now()
    {
        var t = DateTime.UtcNow;
        return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    /// <summary>A time in UTC, to the millisecond, as <see cref="Now"/> gives it.</summary>
    public static DateTime Truncate(DateTime at)
    {
        var t = at.Kind == DateTimeKind.Local ? at.ToUniversalTime() : at;
        return new DateTime(t.Ticks - t.Ticks % TimeSpan.TicksPerMillisecond, DateTimeKind.Utc);
    }

    public static string Format(DateTime at) =>
        DateTime.SpecifyKind(at, DateTimeKind.Utc).ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
}

public static class Ids
{
    public static string New(string prefix) => $"{prefix}_{Guid.NewGuid():N}";
}

public static class Keys
{
    public static string New() => "ab_" + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string key) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}

public static class Json
{
    public static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Web);

    public static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, Web)!;

    public static JsonNode? Parse(string? json) => json is null ? null : JsonNode.Parse(json);
}

/// <summary>An error with an HTTP status, thrown from inside a write and turned into a JSON response.</summary>
public sealed class ApiError(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;

    /// <summary>For wrong_region: the region holding the project.</summary>
    public string? Region { get; init; }

    /// <summary>For wrong_region: the address of that region's deployment, when known.</summary>
    public string? Endpoint { get; init; }

    /// <summary>The 421 a request gets when its project lives in another region, naming where to go instead.</summary>
    public static ApiError WrongRegion(string projectId, string region, AnchorOptions options) => new(421, "wrong_region",
        $"Project {projectId} is pinned to {region}; this deployment serves {options.Region}." +
        (options.EndpointFor(region) is { } url ? $" Send the request to {url}." : ""))
    {
        Region = region,
        Endpoint = options.EndpointFor(region),
    };
}

/// <summary>How an <see cref="ApiError"/> is written: a JSON error with its status (and, for 421, where to go).</summary>
public static class ErrorResponse
{
    public const string RegionEndpointHeader = "Anchorbase-Region-Endpoint";

    public static Task WriteAsync(Microsoft.AspNetCore.Http.HttpContext http, ApiError e)
    {
        http.Response.StatusCode = e.Status;
        if (e.Endpoint is not null) http.Response.Headers[RegionEndpointHeader] = e.Endpoint;
        return Microsoft.AspNetCore.Http.HttpResponseJsonExtensions.WriteAsJsonAsync(http.Response,
            new { error = e.Code, message = e.Message, region = e.Region, endpoint = e.Endpoint },
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull });
    }
}
