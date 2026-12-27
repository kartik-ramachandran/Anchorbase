using Anchorbase.Api.Domain;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Data;

/// <summary>
/// The regional data plane: projects and everything in them (tables, rows, audit log, keys, files, gold). It lives
/// in the deployment's region and never leaves it. People, organisations and the project directory are in
/// <see cref="ControlDb"/>, the global control plane.
/// </summary>
public sealed class AnchorDb(DbContextOptions<AnchorDb> options) : DbContext(options)
{
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<CollectionDef> Collections => Set<CollectionDef>();
    public DbSet<DroppedTable> DroppedTables => Set<DroppedTable>();
    public DbSet<ProjectPlacement> ProjectPlacements => Set<ProjectPlacement>();
    public DbSet<FunctionDef> Functions => Set<FunctionDef>();
    public DbSet<FunctionSecret> FunctionSecrets => Set<FunctionSecret>();
    public DbSet<FunctionRun> FunctionRuns => Set<FunctionRun>();
    public DbSet<FunctionJob> FunctionJobs => Set<FunctionJob>();
    public DbSet<AppAuthConfig> AppAuthConfigs => Set<AppAuthConfig>();
    public DbSet<AppUser> AppUsers => Set<AppUser>();
    public DbSet<AppIdentity> AppIdentities => Set<AppIdentity>();
    public DbSet<AppToken> AppTokens => Set<AppToken>();
    public DbSet<AppPhoneCode> AppPhoneCodes => Set<AppPhoneCode>();
    public DbSet<RecordRow> Records => Set<RecordRow>();
    public DbSet<ApiKey> ApiKeys => Set<ApiKey>();
    public DbSet<Proposal> Proposals => Set<Proposal>();
    public DbSet<AuditEntry> AuditEntries => Set<AuditEntry>();
    public DbSet<A2aTask> A2aTasks => Set<A2aTask>();
    public DbSet<RemoteAgent> RemoteAgents => Set<RemoteAgent>();
    public DbSet<Handoff> Handoffs => Set<Handoff>();
    public DbSet<Bucket> Buckets => Set<Bucket>();
    public DbSet<StoredFile> Files => Set<StoredFile>();
    public DbSet<Storage.ResumableUpload> ResumableUploads => Set<Storage.ResumableUpload>();
    public DbSet<Storage.ResumableUploadPart> ResumableUploadParts => Set<Storage.ResumableUploadPart>();
    public DbSet<Webhook> Webhooks => Set<Webhook>();
    public DbSet<WebhookDelivery> WebhookDeliveries => Set<WebhookDelivery>();
    public DbSet<GoldView> GoldViews => Set<GoldView>();
    public DbSet<GoldRow> GoldRows => Set<GoldRow>();
    public DbSet<LakeExport> LakeExports => Set<LakeExport>();
    public DbSet<PresenceRow> Presence => Set<PresenceRow>();
    public DbSet<EmbeddingState> Embeddings => Set<EmbeddingState>();
    public DbSet<StreamTopic> StreamTopics => Set<StreamTopic>();
    public DbSet<StreamPartition> StreamPartitions => Set<StreamPartition>();
    public DbSet<StreamMessage> StreamMessages => Set<StreamMessage>();
    public DbSet<StreamGroup> StreamGroups => Set<StreamGroup>();
    public DbSet<StreamMember> StreamMembers => Set<StreamMember>();
    public DbSet<StreamCursor> StreamCursors => Set<StreamCursor>();
    public DbSet<KafkaNode> KafkaNodes => Set<KafkaNode>();
    public DbSet<ProposalComment> ProposalComments => Set<ProposalComment>();
    public DbSet<ProjectGovernance> Governance => Set<ProjectGovernance>();
    public DbSet<AccessLogEntry> AccessLog => Set<AccessLogEntry>();
    public DbSet<AgentSqlRole> AgentSqlRoles => Set<AgentSqlRole>();
    public DbSet<AuditAnchor> AuditAnchors => Set<AuditAnchor>();
    public DbSet<AuditSink> AuditSinks => Set<AuditSink>();
    public DbSet<IdempotencyRecord> Idempotency => Set<IdempotencyRecord>();
    public DbSet<ProjectBranch> Branches => Set<ProjectBranch>();
    public DbSet<DatabaseServer> DatabaseServers => Set<DatabaseServer>();
    public DbSet<RegionStamp> RegionStamps => Set<RegionStamp>();

    /// <summary>A connection string that starts with Host= is PostgreSQL; anything else is SQLite.</summary>
    public static bool IsPostgres(string connectionString) =>
        connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase) || connectionString.Contains("Server=", StringComparison.OrdinalIgnoreCase);

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Project>(e =>
        {
            e.HasKey(x => x.Id);
            e.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
        });

        b.Entity<CollectionDef>(e => e.HasKey(x => new { x.ProjectId, x.Name }));

        b.Entity<RecordRow>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.Collection, x.Id });
            e.HasIndex(x => new { x.ProjectId, x.Seq });
            if (Database.IsNpgsql())
            {
                // JSONB, so filters run in PostgreSQL with a GIN index instead of in memory.
                e.Property(x => x.DataJson).HasColumnType("jsonb");
            }
        });

        b.Entity<ApiKey>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.KeyHash).IsUnique();
            e.HasIndex(x => x.ProjectId);
        });

        b.Entity<Proposal>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.Status });
        });

        b.Entity<AuditEntry>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.Seq });
            e.HasIndex(x => new { x.ProjectId, x.Collection, x.RecordId });
        });

        b.Entity<A2aTask>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.KeyId });
        });

        b.Entity<RemoteAgent>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.Name });
        });

        b.Entity<Handoff>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.Status });
        });

        b.Entity<Bucket>(e => e.HasKey(x => new { x.ProjectId, x.Name }));
        b.Entity<ProposalComment>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.ProposalId });
        });
        b.Entity<ProjectGovernance>(e => e.HasKey(x => x.ProjectId));
        b.Entity<AuditAnchor>(e => e.HasKey(x => new { x.ProjectId, x.Seq }));
        b.Entity<AgentSqlRole>(e => e.HasKey(x => new { x.ProjectId, x.KeyId }));
        b.Entity<AuditSink>(e => { e.HasKey(x => x.Id); e.HasIndex(x => x.OwnerId); });
        b.Entity<ProjectBranch>(e => e.HasKey(x => new { x.ParentId, x.BranchId }));
        b.Entity<DatabaseServer>(e => e.HasKey(x => x.Name));
        b.Entity<RegionStamp>(e => { e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever(); });
        b.Entity<IdempotencyRecord>(e => { e.HasKey(x => new { x.ProjectId, x.ActorId, x.Key }); e.HasIndex(x => x.CreatedAt); });

        b.Entity<AccessLogEntry>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.ActorId, x.At });
            e.HasIndex(x => new { x.ProjectId, x.At });
        });
        b.Entity<Proposal>().HasIndex(x => new { x.ProjectId, x.ChangeSetId });
        b.Entity<StoredFile>(e => e.HasKey(x => new { x.ProjectId, x.Bucket, x.Path }));
        b.Entity<Storage.ResumableUpload>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.ExpiresAt });
        });
        b.Entity<Storage.ResumableUploadPart>(e => e.HasKey(x => new { x.UploadId, x.Offset }));

        b.Entity<Webhook>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ProjectId);
        });

        b.Entity<WebhookDelivery>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.WebhookId, x.Id });
        });

        b.Entity<Project>().HasIndex(x => x.OrganizationId);

        b.Entity<ProjectPlacement>(e => e.HasKey(x => x.ProjectId));

        b.Entity<AppAuthConfig>(e =>
        {
            e.HasKey(x => x.ProjectId);
            e.HasIndex(x => x.PublicKey);
        });
        b.Entity<AppUser>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.Email }).IsUnique();
            e.HasIndex(x => new { x.ProjectId, x.Phone }).IsUnique();
        });
        b.Entity<AppIdentity>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.Provider, x.Subject });
            e.HasIndex(x => x.UserId);
        });
        b.Entity<AppToken>(e =>
        {
            e.HasKey(x => x.Hash);
            e.HasIndex(x => new { x.ProjectId, x.UserId, x.Kind });
        });
        b.Entity<AppPhoneCode>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.Phone, x.CreatedAt });
            e.HasIndex(x => new { x.ProjectId, x.IpHash, x.CreatedAt });
            e.HasIndex(x => new { x.ProjectId, x.CreatedAt });
        });

        b.Entity<FunctionDef>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.Name });
            e.HasIndex(x => x.NextRunAt);
        });
        b.Entity<FunctionSecret>(e => e.HasKey(x => new { x.ProjectId, x.Name }));
        b.Entity<FunctionJob>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.Status, x.RunAt });
            e.HasIndex(x => new { x.ProjectId, x.Function, x.CreatedAt });
            e.HasIndex(x => new { x.ProjectId, x.Function, x.Key }).IsUnique();
        });
        b.Entity<FunctionRun>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.ProjectId, x.Function, x.StartedAt });
        });

        b.Entity<DroppedTable>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.Name });
            e.HasIndex(x => x.PurgeAfter);
        });

        b.Entity<GoldView>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.Name });
            e.HasIndex(x => new { x.ProjectId, x.Source });
        });

        b.Entity<GoldRow>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.View, x.Key });
            if (Database.IsNpgsql())
            {
                e.Property(x => x.KeyJson).HasColumnType("jsonb");
                e.Property(x => x.DataJson).HasColumnType("jsonb");
            }
        });

        b.Entity<LakeExport>(e => e.HasKey(x => new { x.ProjectId, x.Dataset }));

        b.Entity<EmbeddingState>(e => e.HasKey(x => new { x.ProjectId, x.Collection, x.Field }));

        // Streams. Messages are found by their offset only (the key is the whole address), so appending costs one index.
        b.Entity<StreamTopic>(e => e.HasKey(x => new { x.ProjectId, x.Name }));
        b.Entity<StreamPartition>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.Topic, x.Partition });
            e.Property(x => x.NextOffset).IsConcurrencyToken();
        });
        b.Entity<StreamMessage>(e => e.HasKey(x => new { x.ProjectId, x.Topic, x.Partition, x.Offset }));
        b.Entity<StreamGroup>(e => e.HasKey(x => new { x.ProjectId, x.Name }));
        b.Entity<StreamMember>(e => e.HasKey(x => new { x.ProjectId, x.Group, x.MemberId }));
        b.Entity<StreamCursor>(e => e.HasKey(x => new { x.ProjectId, x.Group, x.Topic, x.Partition }));
        b.Entity<KafkaNode>(e =>
        {
            e.HasKey(x => x.NodeId);
            e.Property(x => x.NodeId).ValueGeneratedNever();
        });

        b.Entity<PresenceRow>(e =>
        {
            e.HasKey(x => new { x.ConnectionId, x.Channel });
            e.HasIndex(x => new { x.ProjectId, x.Channel });
        });
    }
}
