using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Prudence.Domain.Audit;
using Prudence.Domain.Common;
using Prudence.Domain.Decisions;
using Prudence.Domain.Identity;
using Prudence.Domain.Ingestion;
using Prudence.Domain.Integrations;
using Prudence.Domain.Intelligence;
using Prudence.Domain.Predictions;
using Prudence.Domain.Knowledge;
using Prudence.Domain.Notifications;
using Prudence.Domain.Organizations;
using Prudence.Infrastructure.Security;

namespace Prudence.Infrastructure.Persistence;

public sealed class PrudenceDbContext(DbContextOptions<PrudenceDbContext> options, ICurrentActor actor) : DbContext(options)
{
    /// <summary>Referenced by the tenant query filter; EF parameterizes it per context instance.</summary>
    public Guid? CurrentOrganizationId => actor.OrganizationId;

    public DbSet<User> Users => Set<User>();
    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();
    public DbSet<Organization> Organizations => Set<Organization>();
    public DbSet<Membership> Memberships => Set<Membership>();
    public DbSet<Team> Teams => Set<Team>();
    public DbSet<TeamMember> TeamMembers => Set<TeamMember>();
    public DbSet<Invitation> Invitations => Set<Invitation>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<IntegrationInstallation> IntegrationInstallations => Set<IntegrationInstallation>();
    public DbSet<DiscoveredResource> DiscoveredResources => Set<DiscoveredResource>();
    public DbSet<DemoSandboxItem> DemoSandboxItems => Set<DemoSandboxItem>();
    public DbSet<OAuthAuthorization> OAuthAuthorizations => Set<OAuthAuthorization>();
    public DbSet<CustomConnector> CustomConnectors => Set<CustomConnector>();
    public DbSet<CustomConnectorVersion> CustomConnectorVersions => Set<CustomConnectorVersion>();
    public DbSet<SyncJob> SyncJobs => Set<SyncJob>();
    public DbSet<SyncState> SyncStates => Set<SyncState>();
    public DbSet<RawRecord> RawRecords => Set<RawRecord>();
    public DbSet<RawRecordVersion> RawRecordVersions => Set<RawRecordVersion>();
    public DbSet<KnowledgeEntity> Entities => Set<KnowledgeEntity>();
    public DbSet<PersonIdentity> PersonIdentities => Set<PersonIdentity>();
    public DbSet<Relationship> Relationships => Set<Relationship>();
    public DbSet<TimelineEvent> TimelineEvents => Set<TimelineEvent>();
    public DbSet<MemoryItem> MemoryItems => Set<MemoryItem>();
    public DbSet<IdentitySuggestion> IdentitySuggestions => Set<IdentitySuggestion>();
    public DbSet<UnresolvedReference> UnresolvedReferences => Set<UnresolvedReference>();
    public DbSet<BusinessEvent> BusinessEvents => Set<BusinessEvent>();
    public DbSet<EventRuleSetting> EventRuleSettings => Set<EventRuleSetting>();
    public DbSet<EventSubscription> EventSubscriptions => Set<EventSubscription>();
    public DbSet<AgentProfile> Agents => Set<AgentProfile>();
    public DbSet<AgentRun> AgentRuns => Set<AgentRun>();
    public DbSet<AgentStep> AgentSteps => Set<AgentStep>();
    public DbSet<Investigation> Investigations => Set<Investigation>();
    public DbSet<EvidenceItem> EvidenceItems => Set<EvidenceItem>();
    public DbSet<Finding> Findings => Set<Finding>();
    public DbSet<InvestigationSchedule> InvestigationSchedules => Set<InvestigationSchedule>();
    public DbSet<PredictionModel> PredictionModels => Set<PredictionModel>();
    public DbSet<Prediction> Predictions => Set<Prediction>();
    public DbSet<Simulation> Simulations => Set<Simulation>();
    public DbSet<SimulationScenario> SimulationScenarios => Set<SimulationScenario>();
    public DbSet<Recommendation> Recommendations => Set<Recommendation>();
    public DbSet<RecommendationActivity> RecommendationActivities => Set<RecommendationActivity>();
    public DbSet<ActionPlan> ActionPlans => Set<ActionPlan>();
    public DbSet<ActionTask> ActionTasks => Set<ActionTask>();
    public DbSet<CalendarBooking> CalendarBookings => Set<CalendarBooking>();
    public DbSet<ActionExecution> ActionExecutions => Set<ActionExecution>();
    public DbSet<Prudence.Domain.Analytics.AnalyticsDashboard> AnalyticsDashboards => Set<Prudence.Domain.Analytics.AnalyticsDashboard>();
    public DbSet<Prudence.Domain.Analytics.OperationalAlert> OperationalAlerts => Set<Prudence.Domain.Analytics.OperationalAlert>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.HasPostgresExtension("vector");
        b.HasPostgresExtension("pg_trgm");

        b.Entity<User>(e =>
        {
            e.ToTable("users");
            e.Property(x => x.Email).HasMaxLength(320);
            e.Property(x => x.NormalizedEmail).HasMaxLength(320);
            e.HasIndex(x => x.NormalizedEmail).IsUnique();
            e.Property(x => x.DisplayName).HasMaxLength(120);
        });

        b.Entity<RefreshToken>(e =>
        {
            e.ToTable("refresh_tokens");
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => x.FamilyId);
            e.HasIndex(x => x.UserId);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Organization>(e =>
        {
            e.ToTable("organizations");
            e.Property(x => x.Name).HasMaxLength(160);
            e.Property(x => x.Slug).HasMaxLength(64);
            e.HasIndex(x => x.Slug).IsUnique();
            e.Property(x => x.TimeZone).HasMaxLength(64);
            e.Property(x => x.Origin).HasConversion<string>().HasMaxLength(16);
        });

        b.Entity<Membership>(e =>
        {
            e.ToTable("memberships");
            e.HasIndex(x => new { x.OrganizationId, x.UserId }).IsUnique();
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(16);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Team>(e =>
        {
            e.ToTable("teams");
            e.Property(x => x.Name).HasMaxLength(120);
            e.HasIndex(x => new { x.OrganizationId, x.Name }).IsUnique();
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Members).WithOne().HasForeignKey(x => x.TeamId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<TeamMember>(e =>
        {
            e.ToTable("team_members");
            e.HasKey(x => new { x.TeamId, x.MembershipId });
            e.HasOne(x => x.Membership).WithMany().HasForeignKey(x => x.MembershipId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Invitation>(e =>
        {
            e.ToTable("invitations");
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.NormalizedEmail });
            e.Property(x => x.Role).HasConversion<string>().HasMaxLength(16);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<AuditEvent>(e =>
        {
            e.ToTable("audit_events");
            e.HasIndex(x => new { x.OrganizationId, x.OccurredAt });
            e.HasIndex(x => new { x.OrganizationId, x.Action });
            e.Property(x => x.Action).HasMaxLength(80);
            e.Property(x => x.ActorKind).HasMaxLength(16);
            e.Property(x => x.Details).HasColumnType("jsonb").HasConversion(
                v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
                v => JsonSerializer.Deserialize<Dictionary<string, string?>>(v, JsonSerializerOptions.Default) ?? new(),
                new ValueComparer<Dictionary<string, string?>>(
                    (a, c) => JsonSerializer.Serialize(a, JsonSerializerOptions.Default) == JsonSerializer.Serialize(c, JsonSerializerOptions.Default),
                    v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default).GetHashCode(),
                    v => new Dictionary<string, string?>(v)));
        });

        b.Entity<Notification>(e =>
        {
            e.ToTable("notifications");
            e.HasIndex(x => new { x.OrganizationId, x.UserId, x.CreatedAt });
            e.Property(x => x.Severity).HasConversion<string>().HasMaxLength(16);
            e.Property(x => x.Category).HasMaxLength(48);
        });

        b.Entity<IntegrationInstallation>(e =>
        {
            e.ToTable("integration_installations");
            e.HasIndex(x => new { x.OrganizationId, x.ConnectorKey });
            e.HasIndex(x => x.Status);
            e.Property(x => x.ConnectorKey).HasMaxLength(80);
            e.Property(x => x.ConnectorVersion).HasMaxLength(32);
            e.Property(x => x.DisplayName).HasMaxLength(120);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(32);
            e.Property(x => x.ConfigJson).HasColumnType("jsonb");
            e.Property(x => x.SchemasJson).HasColumnType("jsonb");
            e.Property(x => x.LastCheckStatus).HasMaxLength(32);
            e.Property(x => x.LastCheckMessage).HasMaxLength(600);
            e.Property(x => x.LastSyncStatus).HasMaxLength(16);
            e.Property(x => x.Identity).HasMaxLength(300);
            e.Property(x => x.CredentialHints).HasColumnType("jsonb").HasConversion(
                v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default),
                v => JsonSerializer.Deserialize<Dictionary<string, string>>(v, JsonSerializerOptions.Default) ?? new(),
                new ValueComparer<Dictionary<string, string>>(
                    (a, c) => JsonSerializer.Serialize(a, JsonSerializerOptions.Default) == JsonSerializer.Serialize(c, JsonSerializerOptions.Default),
                    v => JsonSerializer.Serialize(v, JsonSerializerOptions.Default).GetHashCode(),
                    v => new Dictionary<string, string>(v)));
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<CustomConnector>().WithMany().HasForeignKey(x => x.CustomConnectorId).OnDelete(DeleteBehavior.Restrict);
        });

        b.Entity<DiscoveredResource>(e =>
        {
            e.ToTable("discovered_resources");
            e.HasIndex(x => new { x.InstallationId, x.Key }).IsUnique();
            e.HasIndex(x => x.OrganizationId);
            e.Property(x => x.Key).HasMaxLength(600);
            e.Property(x => x.Name).HasMaxLength(400);
            e.Property(x => x.Type).HasMaxLength(48);
            e.Property(x => x.Access).HasMaxLength(16);
            e.Property(x => x.ParentKey).HasMaxLength(600);
            e.Property(x => x.ProviderId).HasMaxLength(200);
            e.Property(x => x.Url).HasMaxLength(1000);
            e.Property(x => x.LimitationReason).HasMaxLength(600);
            e.Property(x => x.FieldsJson).HasColumnType("jsonb");
            e.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => x.InstallationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<DemoSandboxItem>(e =>
        {
            e.ToTable("demo_sandbox_items");
            e.HasIndex(x => new { x.InstallationId, x.Kind, x.ExternalId }).IsUnique();
            e.HasIndex(x => x.OrganizationId);
            e.Property(x => x.Kind).HasMaxLength(32);
            e.Property(x => x.Container).HasMaxLength(300);
            e.Property(x => x.ExternalId).HasMaxLength(200);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Json).HasColumnType("jsonb");
            e.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => x.InstallationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<OAuthAuthorization>(e =>
        {
            e.ToTable("oauth_authorizations");
            e.HasIndex(x => x.StateHash).IsUnique();
            e.HasIndex(x => x.ExpiresAt);
            e.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => x.InstallationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CustomConnector>(e =>
        {
            e.ToTable("custom_connectors");
            e.HasIndex(x => new { x.OrganizationId, x.Key }).IsUnique();
            e.Property(x => x.Key).HasMaxLength(40);
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.PublishedVersion).HasMaxLength(32);
            e.Ignore(x => x.Draft);
            e.Ignore(x => x.Published);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Cascade);
            e.HasMany(x => x.Versions).WithOne().HasForeignKey(x => x.CustomConnectorId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<CustomConnectorVersion>(e =>
        {
            e.ToTable("custom_connector_versions");
            e.HasIndex(x => new { x.CustomConnectorId, x.Version }).IsUnique();
            e.Property(x => x.Version).HasMaxLength(32);
            e.Property(x => x.Name).HasMaxLength(80);
            e.Property(x => x.SpecJson).HasColumnType("jsonb");
        });

        b.Entity<SyncJob>(e =>
        {
            e.ToTable("sync_jobs");
            e.HasIndex(x => new { x.OrganizationId, x.CreatedAt });
            e.HasIndex(x => new { x.InstallationId, x.CreatedAt });
            e.HasIndex(x => new { x.Status, x.CreatedAt });
            // At most one queued or running job per installation, enforced by the database.
            e.HasIndex(x => x.InstallationId).IsUnique().HasFilter("status in ('queued', 'running')").HasDatabaseName("ix_sync_jobs_one_active_per_installation");
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.Mode).HasMaxLength(16);
            e.Property(x => x.Trigger).HasMaxLength(16);
            e.Property(x => x.Message).HasMaxLength(1000);
            e.Property(x => x.Results).HasColumnType("jsonb").HasConversion(
                v => JsonSerializer.Serialize(v, JsonSerializerOptions.Web),
                v => JsonSerializer.Deserialize<List<SyncResourceResult>>(v, JsonSerializerOptions.Web) ?? new(),
                new ValueComparer<List<SyncResourceResult>>(
                    (a, c) => JsonSerializer.Serialize(a, JsonSerializerOptions.Web) == JsonSerializer.Serialize(c, JsonSerializerOptions.Web),
                    v => JsonSerializer.Serialize(v, JsonSerializerOptions.Web).GetHashCode(),
                    v => v.ToList()));
            e.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => x.InstallationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<SyncState>(e =>
        {
            e.ToTable("sync_states");
            e.HasIndex(x => new { x.InstallationId, x.ResourceKey, x.StateKey }).IsUnique();
            e.HasIndex(x => x.OrganizationId);
            e.Property(x => x.ResourceKey).HasMaxLength(600);
            e.Property(x => x.StateKey).HasMaxLength(120);
            e.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => x.InstallationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RawRecord>(e =>
        {
            e.ToTable("raw_records");
            e.HasIndex(x => new { x.InstallationId, x.ResourceKey, x.Stream, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.ChangedAt });
            e.HasIndex(x => new { x.InstallationId, x.ResourceKey, x.LastJobId });
            e.Property(x => x.NormalizationError).HasMaxLength(1000);
            e.HasIndex(x => x.SearchText).HasMethod("gin").HasOperators("gin_trgm_ops");
            e.Property(x => x.ResourceKey).HasMaxLength(600);
            e.Property(x => x.Stream).HasMaxLength(120);
            e.Property(x => x.ExternalId).HasMaxLength(400);
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.SourceUrl).HasMaxLength(2000);
            e.Property(x => x.ProviderUpdatedAt).HasMaxLength(64);
            e.Property(x => x.ConnectorKey).HasMaxLength(80);
            e.Property(x => x.ConnectorVersion).HasMaxLength(32);
            e.Property(x => x.SearchText).HasMaxLength(4000);
            e.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => x.InstallationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<RawRecordVersion>(e =>
        {
            e.ToTable("raw_record_versions");
            e.HasIndex(x => new { x.RecordId, x.Version }).IsUnique();
            e.HasIndex(x => x.OrganizationId);
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.HasOne<RawRecord>().WithMany().HasForeignKey(x => x.RecordId).OnDelete(DeleteBehavior.Cascade);
        });

        MapKnowledge(b);
        MapIntelligence(b);
        MapPredictions(b);
        MapDecisions(b);
        b.Entity<Prudence.Domain.Analytics.AnalyticsDashboard>(e =>
        {
            e.ToTable("analytics_dashboards");
            e.HasIndex(x => new { x.OrganizationId, x.OwnerUserId });
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Config).HasColumnType("jsonb");
        });
        b.Entity<Prudence.Domain.Analytics.OperationalAlert>(e =>
        {
            e.ToTable("operational_alerts");
            e.HasIndex(x => new { x.OrganizationId, x.Key }).IsUnique().HasFilter("resolved_at IS NULL");
            e.HasIndex(x => new { x.OrganizationId, x.LastSeenAt });
            e.Property(x => x.Key).HasMaxLength(200);
            e.Property(x => x.Severity).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Detail).HasMaxLength(2000);
            e.Property(x => x.Link).HasMaxLength(500);
        });
        ApplyTenantFilters(b);
    }

    private static void MapKnowledge(ModelBuilder b)
    {
        b.Entity<KnowledgeEntity>(e =>
        {
            e.ToTable("entities");
            e.HasIndex(x => new { x.OrganizationId, x.Key }).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.Kind });
            e.HasIndex(x => new { x.OrganizationId, x.RefKey });
            e.HasIndex(x => x.PrimaryRecordId);
            e.HasIndex(x => x.SearchText).HasMethod("gin").HasOperators("gin_trgm_ops");
            e.Property(x => x.Kind).HasMaxLength(32);
            e.Property(x => x.Key).HasMaxLength(400);
            e.Property(x => x.RefKey).HasMaxLength(300);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.Status).HasMaxLength(120);
            e.Property(x => x.StatusCategory).HasMaxLength(32);
            e.Property(x => x.Attributes).HasColumnType("jsonb");
            e.Property(x => x.SourceUrl).HasMaxLength(2048);
            e.Property(x => x.ConnectorKey).HasMaxLength(120);
            e.Property(x => x.NormalizerVersion).HasMaxLength(40);
            e.Property(x => x.OutdatedNote).HasMaxLength(1000);
            e.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => x.InstallationId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<RawRecord>().WithMany().HasForeignKey(x => x.PrimaryRecordId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<PersonIdentity>(e =>
        {
            e.ToTable("person_identities");
            e.HasIndex(x => new { x.OrganizationId, x.Namespace, x.ExternalId }).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.Email });
            e.HasIndex(x => x.PersonId);
            e.Property(x => x.Namespace).HasMaxLength(80);
            e.Property(x => x.ExternalId).HasMaxLength(320);
            e.Property(x => x.Email).HasMaxLength(320);
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.Property(x => x.Handle).HasMaxLength(200);
            e.Property(x => x.Method).HasMaxLength(32);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.PersonId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<IntegrationInstallation>().WithMany().HasForeignKey(x => x.InstallationId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<Relationship>(e =>
        {
            e.ToTable("relationships");
            e.HasIndex(x => new { x.OrganizationId, x.FromId });
            e.HasIndex(x => new { x.OrganizationId, x.ToId });
            e.HasIndex(x => x.SourceRecordId);
            e.HasIndex(x => x.ViaIdentityId);
            e.Property(x => x.Type).HasMaxLength(40);
            e.Property(x => x.Method).HasMaxLength(32);
            e.Property(x => x.NormalizerVersion).HasMaxLength(40);
            e.Property(x => x.RejectedReason).HasMaxLength(1000);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.FromId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.ToId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<RawRecord>().WithMany().HasForeignKey(x => x.SourceRecordId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<PersonIdentity>().WithMany().HasForeignKey(x => x.ViaIdentityId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<TimelineEvent>(e =>
        {
            e.ToTable("timeline_events");
            e.HasIndex(x => new { x.OrganizationId, x.Key }).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.OccurredAt });
            e.HasIndex(x => x.EntityId);
            e.HasIndex(x => x.SourceRecordId);
            e.Property(x => x.Key).HasMaxLength(400);
            e.Property(x => x.Kind).HasMaxLength(40);
            e.Property(x => x.Summary).HasMaxLength(500);
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.Property(x => x.NormalizerVersion).HasMaxLength(40);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.EntityId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<RawRecord>().WithMany().HasForeignKey(x => x.SourceRecordId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<PersonIdentity>().WithMany().HasForeignKey(x => x.ViaIdentityId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<MemoryItem>(e =>
        {
            e.ToTable("memory_items");
            e.HasIndex(x => new { x.RawRecordId, x.RecordVersion, x.ChunkIndex }).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.OccurredAt });
            e.HasIndex(x => x.EntityId);
            e.HasIndex(x => x.Tags).HasMethod("gin");
            e.Property(x => x.Kind).HasMaxLength(40);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.Property(x => x.SourceUrl).HasMaxLength(2048);
            e.Property(x => x.NormalizerVersion).HasMaxLength(40);
            e.Property(x => x.OutdatedNote).HasMaxLength(1000);
            e.Property(x => x.EmbeddingModel).HasMaxLength(120);
            e.HasOne<RawRecord>().WithMany().HasForeignKey(x => x.RawRecordId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.EntityId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<PersonIdentity>().WithMany().HasForeignKey(x => x.ViaIdentityId).OnDelete(DeleteBehavior.SetNull);
        });

        b.Entity<IdentitySuggestion>(e =>
        {
            e.ToTable("identity_suggestions");
            e.HasIndex(x => new { x.OrganizationId, x.PersonAId, x.PersonBId }).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.Status });
            e.Property(x => x.Reason).HasMaxLength(40);
            e.Property(x => x.Detail).HasMaxLength(500);
            e.Property(x => x.Status).HasMaxLength(16);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.PersonAId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.PersonBId).OnDelete(DeleteBehavior.Cascade);
        });

        b.Entity<UnresolvedReference>(e =>
        {
            e.ToTable("unresolved_references");
            e.HasIndex(x => new { x.SourceRecordId, x.RefKey }).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.RefKey });
            e.Property(x => x.RefKey).HasMaxLength(300);
            e.HasOne<RawRecord>().WithMany().HasForeignKey(x => x.SourceRecordId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void MapIntelligence(ModelBuilder b)
    {
        b.Entity<BusinessEvent>(e =>
        {
            e.ToTable("business_events");
            // One active event per correlation key: re-detections update it instead of duplicating.
            e.HasIndex(x => new { x.OrganizationId, x.CorrelationKey }).IsUnique().HasFilter("cleared_at IS NULL");
            e.HasIndex(x => new { x.OrganizationId, x.Status, x.LastDetectedAt });
            e.HasIndex(x => x.SubjectId);
            e.Property(x => x.RuleKey).HasMaxLength(60);
            e.Property(x => x.Category).HasMaxLength(40);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Certainty).HasMaxLength(16);
            e.Property(x => x.Severity).HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.CorrelationKey).HasMaxLength(400);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Summary).HasMaxLength(2000);
            e.Property(x => x.ResolutionNote).HasMaxLength(1000);
            e.Property(x => x.NotifiedSeverity).HasMaxLength(16);
            e.Property(x => x.ScoreFactors).HasColumnType("jsonb");
            e.Property(x => x.Evidence).HasColumnType("jsonb");
            e.Property(x => x.Data).HasColumnType("jsonb");
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.SubjectId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<EventRuleSetting>(e =>
        {
            e.ToTable("event_rule_settings");
            e.HasIndex(x => new { x.OrganizationId, x.RuleKey }).IsUnique();
            e.Property(x => x.RuleKey).HasMaxLength(60);
            e.Property(x => x.Thresholds).HasColumnType("jsonb");
            e.Property(x => x.NotifySeverity).HasMaxLength(16);
            e.Property(x => x.AutoInvestigateSeverity).HasMaxLength(16);
            e.Property(x => x.NotifyRole).HasMaxLength(16);
        });
        b.Entity<EventSubscription>(e =>
        {
            e.ToTable("event_subscriptions");
            e.HasIndex(x => new { x.OrganizationId, x.UserId, x.RuleKey }).IsUnique();
            e.Property(x => x.RuleKey).HasMaxLength(60);
            e.Property(x => x.Mode).HasMaxLength(16);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<AgentProfile>(e =>
        {
            e.ToTable("agents");
            e.HasIndex(x => new { x.OrganizationId, x.Key }).IsUnique();
            e.Property(x => x.Key).HasMaxLength(40);
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Responsibility).HasMaxLength(1000);
            e.Property(x => x.Objectives).HasMaxLength(2000);
            e.Property(x => x.Instructions).HasMaxLength(4000);
            e.Property(x => x.Model).HasMaxLength(120);
        });
        b.Entity<AgentRun>(e =>
        {
            e.ToTable("agent_runs");
            e.HasIndex(x => new { x.OrganizationId, x.AgentId, x.CreatedAt });
            e.HasIndex(x => x.InvestigationId);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.Task).HasMaxLength(1000);
            e.Property(x => x.Model).HasMaxLength(120);
            e.Property(x => x.Output).HasColumnType("jsonb");
            e.Property(x => x.Error).HasMaxLength(2000);
            e.HasOne<AgentProfile>().WithMany().HasForeignKey(x => x.AgentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Investigation>().WithMany().HasForeignKey(x => x.InvestigationId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<AgentStep>(e =>
        {
            e.ToTable("agent_steps");
            e.HasIndex(x => new { x.RunId, x.Index });
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(400);
            e.Property(x => x.Detail).HasColumnType("jsonb");
            e.HasOne<AgentRun>().WithMany().HasForeignKey(x => x.RunId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Investigation>(e =>
        {
            e.ToTable("investigations");
            e.HasIndex(x => new { x.OrganizationId, x.CreatedAt });
            e.HasIndex(x => new { x.OrganizationId, x.DedupKey, x.Status });
            e.HasIndex(x => x.Status);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Question).HasMaxLength(1000);
            e.Property(x => x.Trigger).HasMaxLength(16);
            e.Property(x => x.DedupKey).HasMaxLength(200);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.Phase).HasMaxLength(200);
            e.Property(x => x.Plan).HasColumnType("jsonb");
            e.Property(x => x.Impact).HasColumnType("jsonb");
            e.Property(x => x.Conclusion).HasMaxLength(4000);
            e.Property(x => x.AiNote).HasMaxLength(1000);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.HasOne<KnowledgeEntity>().WithMany().HasForeignKey(x => x.SubjectId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<BusinessEvent>().WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Organization>().WithMany().HasForeignKey(x => x.OrganizationId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<EvidenceItem>(e =>
        {
            e.ToTable("evidence_items");
            e.HasIndex(x => new { x.InvestigationId, x.Ref }).IsUnique();
            e.Property(x => x.Ref).HasMaxLength(8);
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(400);
            e.Property(x => x.Excerpt).HasMaxLength(2000);
            e.Property(x => x.System).HasMaxLength(120);
            e.Property(x => x.SourceUrl).HasMaxLength(2048);
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasOne<Investigation>().WithMany().HasForeignKey(x => x.InvestigationId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Finding>(e =>
        {
            e.ToTable("findings");
            e.HasIndex(x => new { x.InvestigationId, x.Order });
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Statement).HasMaxLength(2000);
            e.Property(x => x.Basis).HasMaxLength(16);
            e.Property(x => x.Feedback).HasMaxLength(16);
            e.Property(x => x.FeedbackNote).HasMaxLength(1000);
            e.HasOne<Investigation>().WithMany().HasForeignKey(x => x.InvestigationId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<InvestigationSchedule>(e =>
        {
            e.ToTable("investigation_schedules");
            e.HasIndex(x => new { x.OrganizationId, x.Name }).IsUnique();
            e.HasIndex(x => x.NextRunAt);
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Interval).HasMaxLength(16);
        });
    }

    private static void MapPredictions(ModelBuilder b)
    {
        b.Entity<PredictionModel>(e =>
        {
            e.ToTable("prediction_models");
            e.HasIndex(x => new { x.OrganizationId, x.Kind, x.Version }).IsUnique();
            // At most one active model per kind.
            e.HasIndex(x => new { x.OrganizationId, x.Kind }).IsUnique().HasFilter("active");
            e.Property(x => x.Kind).HasMaxLength(40);
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.Algorithm).HasMaxLength(60);
            e.Property(x => x.Metrics).HasColumnType("jsonb");
            e.Property(x => x.Features).HasColumnType("jsonb");
            e.Property(x => x.DataSummary).HasColumnType("jsonb");
            e.Property(x => x.Versions).HasColumnType("jsonb");
            e.Property(x => x.Reason).HasMaxLength(1000);
            e.Property(x => x.Signature).HasMaxLength(128);
        });
        b.Entity<Prediction>(e =>
        {
            e.ToTable("predictions");
            e.HasIndex(x => new { x.OrganizationId, x.Kind, x.Status });
            e.HasIndex(x => new { x.SubjectId, x.Kind, x.MadeAt });
            e.HasIndex(x => x.ModelId);
            e.Property(x => x.Kind).HasMaxLength(40);
            e.Property(x => x.Basis).HasMaxLength(16);
            e.Property(x => x.Unit).HasMaxLength(40);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.FeaturesHash).HasMaxLength(64);
            e.Property(x => x.Factors).HasColumnType("jsonb");
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasOne<PredictionModel>().WithMany().HasForeignKey(x => x.ModelId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<Simulation>(e =>
        {
            e.ToTable("simulations");
            e.HasIndex(x => new { x.OrganizationId, x.UpdatedAt });
            e.Property(x => x.Name).HasMaxLength(160);
        });
        b.Entity<SimulationScenario>(e =>
        {
            e.ToTable("simulation_scenarios");
            e.HasIndex(x => x.SimulationId);
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Parameters).HasColumnType("jsonb");
            e.Property(x => x.Result).HasColumnType("jsonb");
            e.Property(x => x.DataHash).HasMaxLength(64);
            e.HasOne<Simulation>().WithMany().HasForeignKey(x => x.SimulationId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private static void MapDecisions(ModelBuilder b)
    {
        b.Entity<Recommendation>(e =>
        {
            e.ToTable("recommendations");
            // One live recommendation per problem; decided ones keep their key so a re-detection does not resurrect them.
            e.HasIndex(x => new { x.OrganizationId, x.DedupKey }).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.Status, x.Priority });
            e.HasIndex(x => x.GroupId);
            e.Property(x => x.Source).HasMaxLength(24);
            e.Property(x => x.Template).HasMaxLength(60);
            e.Property(x => x.DedupKey).HasMaxLength(200);
            e.Property(x => x.GroupTitle).HasMaxLength(300);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Problem).HasMaxLength(4000);
            e.Property(x => x.RootCause).HasMaxLength(2000);
            e.Property(x => x.Urgency).HasMaxLength(16);
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.OutcomeStatus).HasMaxLength(24);
            e.Property(x => x.ApprovalRole).HasMaxLength(16);
            e.Property(x => x.ConfidenceBasis).HasMaxLength(300);
            e.Property(x => x.EffortBasis).HasMaxLength(300);
            e.Property(x => x.DeadlineBasis).HasMaxLength(300);
            e.Property(x => x.DecisionReason).HasMaxLength(2000);
            e.Property(x => x.OutcomeNote).HasMaxLength(2000);
            foreach (var p in new[] { nameof(Recommendation.PriorityFactors), nameof(Recommendation.Evidence), nameof(Recommendation.Affected), nameof(Recommendation.Alternatives),
                         nameof(Recommendation.Dependencies), nameof(Recommendation.ProposedTasks), nameof(Recommendation.SuggestedOwner), nameof(Recommendation.ExpectedOutcome) })
                e.Property(p).HasColumnType("jsonb");
        });
        b.Entity<RecommendationActivity>(e =>
        {
            e.ToTable("recommendation_activities");
            e.HasIndex(x => new { x.RecommendationId, x.At });
            e.Property(x => x.Kind).HasMaxLength(40);
            e.Property(x => x.Note).HasMaxLength(4000);
            e.Property(x => x.Changes).HasColumnType("jsonb");
            e.HasOne<Recommendation>().WithMany().HasForeignKey(x => x.RecommendationId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<ActionPlan>(e =>
        {
            e.ToTable("action_plans");
            e.HasIndex(x => new { x.OrganizationId, x.Status });
            e.HasIndex(x => x.RecommendationId);
            e.Property(x => x.Title).HasMaxLength(300);
            e.Property(x => x.Goal).HasMaxLength(2000);
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.TimeZone).HasMaxLength(64);
            e.Property(x => x.ApprovalNote).HasMaxLength(2000);
            e.HasOne<Recommendation>().WithMany().HasForeignKey(x => x.RecommendationId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<ActionTask>(e =>
        {
            e.ToTable("action_tasks");
            e.HasIndex(x => new { x.PlanId, x.Order });
            e.HasIndex(x => x.Marker).IsUnique();
            e.HasIndex(x => new { x.OrganizationId, x.State });
            e.Property(x => x.Title).HasMaxLength(250);
            e.Property(x => x.Description).HasMaxLength(8000);
            e.Property(x => x.CompletionCriteria).HasMaxLength(2000);
            e.Property(x => x.Priority).HasMaxLength(16);
            e.Property(x => x.OwnerName).HasMaxLength(200);
            e.Property(x => x.OwnerBasis).HasMaxLength(300);
            e.Property(x => x.DueBasis).HasMaxLength(16);
            e.Property(x => x.DueExplanation).HasMaxLength(1000);
            e.Property(x => x.TargetContainer).HasMaxLength(200);
            e.Property(x => x.TargetConnector).HasMaxLength(100);
            e.Property(x => x.Marker).HasMaxLength(64);
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.ExternalId).HasMaxLength(100);
            e.Property(x => x.ExternalKey).HasMaxLength(100);
            e.Property(x => x.ExternalUrl).HasMaxLength(1000);
            e.Property(x => x.ExternalStatus).HasMaxLength(100);
            e.Property(x => x.ExternalAssignee).HasMaxLength(200);
            e.Property(x => x.VerifiedBy).HasMaxLength(16);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.HasOne<ActionPlan>().WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CalendarBooking>(e =>
        {
            e.ToTable("calendar_bookings");
            e.HasIndex(x => x.PlanId);
            e.HasIndex(x => new { x.OrganizationId, x.Start });
            e.HasIndex(x => x.ExternalId).IsUnique();
            e.Property(x => x.Kind).HasMaxLength(16);
            e.Property(x => x.Title).HasMaxLength(250);
            e.Property(x => x.Description).HasMaxLength(4000);
            e.Property(x => x.TimeZone).HasMaxLength(64);
            e.Property(x => x.CalendarId).HasMaxLength(300);
            e.Property(x => x.Availability).HasMaxLength(16);
            e.Property(x => x.Conflicts).HasColumnType("jsonb");
            e.Property(x => x.Alternatives).HasColumnType("jsonb");
            e.Property(x => x.State).HasMaxLength(16);
            e.Property(x => x.ExternalId).HasMaxLength(64);
            e.Property(x => x.ExternalUrl).HasMaxLength(1000);
            e.Property(x => x.LastError).HasMaxLength(1000);
            e.Property(x => x.RescheduleReason).HasMaxLength(500);
            e.HasOne<ActionPlan>().WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ActionTask>().WithMany().HasForeignKey(x => x.TaskId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<ActionExecution>(e =>
        {
            e.ToTable("action_executions");
            e.HasIndex(x => new { x.PlanId, x.StartedAt });
            e.HasIndex(x => x.IdempotencyKey);
            e.Property(x => x.Operation).HasMaxLength(32);
            e.Property(x => x.Connector).HasMaxLength(100);
            e.Property(x => x.Target).HasMaxLength(300);
            e.Property(x => x.IdempotencyKey).HasMaxLength(100);
            e.Property(x => x.Status).HasMaxLength(16);
            e.Property(x => x.Request).HasColumnType("jsonb");
            e.Property(x => x.Result).HasColumnType("jsonb");
            e.Property(x => x.Error).HasMaxLength(1000);
            e.HasOne<ActionPlan>().WithMany().HasForeignKey(x => x.PlanId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    private void ApplyTenantFilters(ModelBuilder b)
    {
        foreach (var type in b.Model.GetEntityTypes().Where(t => typeof(ITenantScoped).IsAssignableFrom(t.ClrType)))
        {
            var param = Expression.Parameter(type.ClrType, "e");
            var orgId = Expression.Convert(Expression.Property(param, nameof(ITenantScoped.OrganizationId)), typeof(Guid?));
            var current = Expression.Property(Expression.Constant(this), nameof(CurrentOrganizationId));
            b.Entity(type.ClrType).HasQueryFilter(Expression.Lambda(Expression.Equal(orgId, current), param));
        }
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        GuardTenantWrites();
        return base.SaveChangesAsync(cancellationToken);
    }

    public override int SaveChanges()
    {
        GuardTenantWrites();
        return base.SaveChanges();
    }

    /// <summary>
    /// Defence in depth: when a tenant is active, refuse to write tenant-scoped rows belonging to any other tenant.
    /// </summary>
    private void GuardTenantWrites()
    {
        if (CurrentOrganizationId is not { } tenant) return;
        foreach (var entry in ChangeTracker.Entries<ITenantScoped>())
        {
            if (entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted && entry.Entity.OrganizationId != tenant)
                throw new TenantIsolationException(entry.Entity.GetType().Name);
        }
    }
}

public sealed class TenantIsolationException(string entity)
    : InvalidOperationException($"Refused to write {entity} belonging to a different organization than the active tenant.");
