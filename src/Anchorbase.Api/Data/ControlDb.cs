using Anchorbase.Api.Domain;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Data;

/// <summary>
/// The global control plane: people, organisations, sessions, single sign-on, who may open which project, the
/// directory of where every project lives, and the Data Protection keys every region shares. It holds no project
/// data, so one copy can serve every region. A single-region install points it at the regional database.
/// </summary>
public sealed class ControlDb(DbContextOptions<ControlDb> options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<OneTimeToken> OneTimeTokens => Set<OneTimeToken>();
    public DbSet<ProjectMember> ProjectMembers => Set<ProjectMember>();
    public DbSet<ProjectDirectoryEntry> Directory => Set<ProjectDirectoryEntry>();
    public DbSet<KeyDirectoryEntry> KeyDirectory => Set<KeyDirectoryEntry>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();
    public DbSet<AnchorSigningKey> AnchorSigningKeys => Set<AnchorSigningKey>();
    public DbSet<OrgAuditEntry> OrgAudit => Set<OrgAuditEntry>();
    public DbSet<PlatformAuditEntry> PlatformAudit => Set<PlatformAuditEntry>();
    public DbSet<AuditSink> AuditSinks => Set<AuditSink>();
    public DbSet<OAuthClient> OAuthClients => Set<OAuthClient>();
    public DbSet<OAuthGrant> OAuthGrants => Set<OAuthGrant>();
    public DbSet<SamlMessageId> SamlMessageIds => Set<SamlMessageId>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<User>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Email).IsUnique();
        });

        b.Entity<Organization>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.Slug).IsUnique();
            e.Ignore(x => x.SsoEnabled);
        });

        b.Entity<Membership>(e =>
        {
            e.HasKey(x => new { x.OrganizationId, x.UserId });
            e.HasIndex(x => x.UserId);
        });

        b.Entity<UserSession>(e =>
        {
            e.HasKey(x => x.TokenHash);
            e.HasIndex(x => x.UserId);
        });

        b.Entity<ProjectMember>(e =>
        {
            e.HasKey(x => new { x.ProjectId, x.UserId });
            e.HasIndex(x => x.UserId);
        });

        b.Entity<OneTimeToken>(e =>
        {
            e.HasKey(x => x.TokenHash);
            e.HasIndex(x => new { x.Email, x.Purpose });
        });

        b.Entity<ProjectDirectoryEntry>(e =>
        {
            e.ToTable("ProjectDirectory");
            e.HasKey(x => x.ProjectId);
            e.HasIndex(x => x.OrganizationId);
        });

        b.Entity<KeyDirectoryEntry>(e =>
        {
            e.ToTable("KeyDirectory");
            e.HasKey(x => x.KeyHash);
            e.HasIndex(x => x.ProjectId);
        });

        b.Entity<AnchorSigningKey>(e => e.HasKey(x => x.Id));
        b.Entity<OrgAuditEntry>(e =>
        {
            e.ToTable("OrgAudit");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
            e.HasIndex(x => new { x.OrganizationId, x.Id });
        });
        b.Entity<PlatformAuditEntry>(e =>
        {
            e.ToTable("PlatformAudit");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).ValueGeneratedOnAdd();
        });
        b.Entity<AuditSink>(e => { e.HasKey(x => x.Id); e.HasIndex(x => x.OwnerId); });
        b.Entity<OAuthClient>(e => e.HasKey(x => x.Id));
        b.Entity<OAuthGrant>(e =>
        {
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.CodeHash).IsUnique();
            e.HasIndex(x => x.RefreshHash).IsUnique();
            e.HasIndex(x => x.KeyId);
        });
        b.Entity<SamlMessageId>(e =>
        {
            e.ToTable("SamlMessageIds");
            e.HasKey(x => x.Id);
            e.HasIndex(x => x.ExpiresAt);
        });
    }
}
