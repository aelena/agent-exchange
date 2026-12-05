using AgentExchange.Hub.Domain;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Infrastructure;

public sealed class HubDbContext(DbContextOptions<HubDbContext> options) : DbContext(options)
{
    public const string EventSequence = "event_seq";

    /// <summary>Message ordinals; drawn only under the event append lock (see <see cref="Message.Ordinal"/>).</summary>
    public const string MessageOrdinalSequence = "message_ordinal_seq";

    /// <summary>Partial unique index: at most one active claim per (work item, scope).</summary>
    public const string ActiveClaimIndex = "ux_claims_active_work_item_scope";

    public const string IdempotencyPrimaryKey = "PK_idempotency_records";

    public const string RuntimeAgentIdIndex = "IX_runtime_agents_WorkspaceId_AgentId";

    public DbSet<Workspace> Workspaces => Set<Workspace>();

    public DbSet<Principal> Principals => Set<Principal>();

    public DbSet<Node> Nodes => Set<Node>();

    public DbSet<NodeEnrollment> NodeEnrollments => Set<NodeEnrollment>();

    public DbSet<RuntimeAgent> RuntimeAgents => Set<RuntimeAgent>();

    public DbSet<AgentSession> AgentSessions => Set<AgentSession>();

    public DbSet<WorkItem> WorkItems => Set<WorkItem>();

    public DbSet<Decision> Decisions => Set<Decision>();

    public DbSet<ScratchpadChange> ScratchpadChanges => Set<ScratchpadChange>();

    public DbSet<EpicMember> EpicMembers => Set<EpicMember>();

    public DbSet<AgentRun> Runs => Set<AgentRun>();

    public DbSet<EventRecord> Events => Set<EventRecord>();

    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();

    public DbSet<MessageThread> Threads => Set<MessageThread>();

    public DbSet<ThreadParticipant> ThreadParticipants => Set<ThreadParticipant>();

    public DbSet<Message> Messages => Set<Message>();

    public DbSet<MessageRecipient> MessageRecipients => Set<MessageRecipient>();

    public DbSet<MessageReaction> MessageReactions => Set<MessageReaction>();

    public DbSet<MessageAttachment> MessageAttachments => Set<MessageAttachment>();

    public DbSet<WorkClaim> Claims => Set<WorkClaim>();

    public DbSet<IdempotencyRecord> IdempotencyRecords => Set<IdempotencyRecord>();

    public DbSet<HumanToken> HumanTokens => Set<HumanToken>();

    public DbSet<WorkspaceSource> WorkspaceSources => Set<WorkspaceSource>();

    public DbSet<EnrollmentCode> EnrollmentCodes => Set<EnrollmentCode>();

    public DbSet<Application.TokenUsage> TokenUsage => Set<Application.TokenUsage>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasSequence<long>(EventSequence);
        modelBuilder.HasSequence<long>(MessageOrdinalSequence);

        modelBuilder.Entity<Workspace>(e =>
        {
            e.ToTable("workspaces");
            e.HasIndex(x => x.Slug).IsUnique();
            e.Property(x => x.Slug).HasMaxLength(100);
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.Property(x => x.Supervision).HasMaxLength(20);
            e.Property(x => x.SupervisionChangedBy).HasMaxLength(150);
        });

        modelBuilder.Entity<Principal>(e =>
        {
            e.ToTable("principals");
            e.HasIndex(x => x.Handle).IsUnique();
            e.Property(x => x.Handle).HasMaxLength(100);
            e.Property(x => x.Kind).HasMaxLength(20);
        });

        modelBuilder.Entity<Node>(e =>
        {
            e.ToTable("nodes");
            e.Property(x => x.Id).HasMaxLength(100);
            e.Property(x => x.CredentialHash).HasMaxLength(64);
            e.Property(x => x.DeviceAlias).HasMaxLength(200);
            e.Property(x => x.NodeVersion).HasMaxLength(50);
            e.Property(x => x.Os).HasMaxLength(200);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerPrincipalId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Enrollments).WithOne().HasForeignKey(x => x.NodeId);
        });

        modelBuilder.Entity<NodeEnrollment>(e =>
        {
            e.ToTable("node_enrollments");
            e.HasKey(x => new { x.NodeId, x.RuntimeAgentId });
            e.HasOne(x => x.RuntimeAgent).WithMany().HasForeignKey(x => x.RuntimeAgentId);
            e.HasIndex(x => x.RuntimeAgentId);
        });

        modelBuilder.Entity<RuntimeAgent>(e =>
        {
            e.ToTable("runtime_agents");
            e.HasIndex(x => new { x.WorkspaceId, x.AgentId }).IsUnique();
            e.Property(x => x.AgentId).HasMaxLength(150);
            e.Property(x => x.Kind).HasMaxLength(50);
            e.Property(x => x.DisplayName).HasMaxLength(200);
            e.HasOne(x => x.Workspace).WithMany().HasForeignKey(x => x.WorkspaceId);
            e.HasOne(x => x.Owner).WithMany().HasForeignKey(x => x.OwnerPrincipalId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AgentSession>(e =>
        {
            e.ToTable("agent_sessions");
            e.HasIndex(x => x.DelegationHash).IsUnique();
            e.HasIndex(x => new { x.NodeId, x.Status });
            e.HasIndex(x => x.RuntimeAgentId);
            e.Property(x => x.NodeId).HasMaxLength(100);
            e.Property(x => x.DelegationHash).HasMaxLength(64);
            e.Property(x => x.RuntimeRef).HasMaxLength(200);
            e.Property(x => x.Status).HasMaxLength(20);
            e.HasOne(x => x.RuntimeAgent).WithMany().HasForeignKey(x => x.RuntimeAgentId);
            e.HasOne<Node>().WithMany().HasForeignKey(x => x.NodeId);
        });

        modelBuilder.Entity<WorkItem>(e =>
        {
            e.ToTable("work_items");
            e.HasIndex(x => new { x.WorkspaceId, x.Key }).IsUnique();
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.ExternalRef).HasMaxLength(500);
            e.Property(x => x.Source).HasMaxLength(20).HasDefaultValue(WorkItemSources.Internal);
            e.Property(x => x.ExternalStatus).HasMaxLength(100);
            e.Property(x => x.ExternalPriority).HasMaxLength(100);
            e.Property(x => x.ExternalType).HasMaxLength(100);
            e.Property(x => x.ExternalUrl).HasMaxLength(1000);
            e.Property(x => x.StatusCategory).HasMaxLength(20);
            e.Property(x => x.JiraEpicKey).HasMaxLength(100);
            e.Property(x => x.PadEpicKey).HasMaxLength(100);
            e.Property(x => x.PadAgentId).HasMaxLength(150);
            e.Property(x => x.CompletedByAgentId).HasMaxLength(150);
            e.Property(x => x.JiraSupervision).HasMaxLength(20);
            e.Property(x => x.PadSupervision).HasMaxLength(20);
            e.Property(x => x.ReviewRequestedBy).HasMaxLength(150);
            e.Property(x => x.ReviewedBy).HasMaxLength(150);
            e.Property(x => x.ReviewNote).HasMaxLength(1000);
            e.Property(x => x.ReturnedTo).HasMaxLength(150);
            e.Property(x => x.ParkedBy).HasMaxLength(150);
            e.Property(x => x.WaitingOn).HasMaxLength(150);
            e.Property(x => x.WaitingReason).HasMaxLength(500);
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
        });

        modelBuilder.Entity<ScratchpadChange>(e =>
        {
            e.ToTable("scratchpad_changes");
            e.Property(x => x.Op).HasMaxLength(30);
            e.Property(x => x.Text).HasMaxLength(500);
            e.Property(x => x.WorkItemKey).HasMaxLength(100);
            e.Property(x => x.Question).HasMaxLength(500);
            e.Property(x => x.RequestedBy).HasMaxLength(150);
            e.Property(x => x.ClientKey).HasMaxLength(200);
            e.Property(x => x.Supervision).HasMaxLength(20);
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.DecidedBy).HasMaxLength(150);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.Property(x => x.Error).HasMaxLength(500);
            e.Property(x => x.PageVersion).HasMaxLength(100);
            e.HasIndex(x => new { x.WorkspaceId, x.Status, x.CreatedAt });
            e.HasIndex(x => new { x.RequestedByAgentPk, x.ClientKey }).IsUnique().HasFilter("\"ClientKey\" IS NOT NULL");
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
        });

        modelBuilder.Entity<Application.TokenUsage>(e =>
        {
            e.ToTable("token_usage");
            e.Property(x => x.AgentId).HasMaxLength(150);
            e.Property(x => x.Model).HasMaxLength(120);
            e.Property(x => x.Client).HasMaxLength(40);
            e.HasIndex(x => new { x.WorkspaceId, x.AgentPk, x.Day, x.Model, x.Client }).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.Day });
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
        });

        modelBuilder.Entity<AgentRun>(e =>
        {
            e.ToTable("agent_runs");
            e.Property(x => x.AgentId).HasMaxLength(150);
            e.Property(x => x.NodeId).HasMaxLength(100);
            e.Property(x => x.EpicKey).HasMaxLength(100);
            e.Property(x => x.State).HasMaxLength(20);
            e.Property(x => x.StartedBy).HasMaxLength(150);
            e.Property(x => x.Branch).HasMaxLength(250);
            e.Property(x => x.StopRequestedBy).HasMaxLength(150);
            e.Property(x => x.StopReason).HasMaxLength(30);
            e.Property(x => x.StopDetail).HasMaxLength(1000);
            e.Property(x => x.CostUsd).HasPrecision(12, 4);
            e.Property(x => x.MaxBudgetUsd).HasPrecision(12, 4);
            e.HasIndex(x => new { x.WorkspaceId, x.StartedAt });
            e.HasIndex(x => new { x.AgentPk, x.State });
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
        });

        modelBuilder.Entity<EpicMember>(e =>
        {
            e.ToTable("epic_members");
            e.HasKey(x => new { x.WorkspaceId, x.EpicKey, x.AgentPk });
            e.Property(x => x.EpicKey).HasMaxLength(100);
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
        });

        modelBuilder.Entity<Decision>(e =>
        {
            e.ToTable("decisions");
            e.Property(x => x.WorkItemKey).HasMaxLength(100);
            e.Property(x => x.Subject).HasMaxLength(500);
            e.Property(x => x.DecidedByAgentId).HasMaxLength(150);
            e.HasIndex(x => x.MessageId).IsUnique();
            e.HasIndex(x => new { x.WorkspaceId, x.CreatedAt });
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
        });

        modelBuilder.Entity<EventRecord>(e =>
        {
            e.ToTable("events");
            e.HasKey(x => x.Seq);
            // Assigned explicitly via nextval under the append advisory lock (ADR-0003), never by default.
            e.Property(x => x.Seq).ValueGeneratedNever();
            e.Property(x => x.Type).HasMaxLength(50);
            e.Property(x => x.WorkItemKey).HasMaxLength(100);
            e.HasIndex(x => new { x.TargetAgentId, x.Seq });
            e.HasIndex(x => new { x.WorkspaceId, x.Seq });
        });

        modelBuilder.Entity<AuditEvent>(e =>
        {
            e.ToTable("audit_events");
            e.HasIndex(x => x.At);
            e.Property(x => x.Action).HasMaxLength(100);
            e.Property(x => x.Outcome).HasMaxLength(20);
            e.Property(x => x.NodeId).HasMaxLength(100);
            e.Property(x => x.Detail).HasMaxLength(2000);
            e.Property(x => x.CorrelationId).HasMaxLength(100);
        });

        modelBuilder.Entity<MessageThread>(e =>
        {
            e.ToTable("message_threads");
            e.Property(x => x.Subject).HasMaxLength(300);
            e.Property(x => x.WorkItemKey).HasMaxLength(100);
            e.HasIndex(x => new { x.WorkspaceId, x.WorkItemKey, x.LastMessageAt });
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
            e.HasOne<RuntimeAgent>().WithMany().HasForeignKey(x => x.CreatedByAgentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ThreadParticipant>(e =>
        {
            e.ToTable("thread_participants");
            e.HasKey(x => new { x.ThreadId, x.RuntimeAgentId });
            e.HasIndex(x => x.RuntimeAgentId);
            e.HasOne<MessageThread>().WithMany().HasForeignKey(x => x.ThreadId);
            e.HasOne<RuntimeAgent>().WithMany().HasForeignKey(x => x.RuntimeAgentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Message>(e =>
        {
            e.ToTable("messages");
            // Assigned explicitly via nextval under the append advisory lock, never by default.
            e.Property(x => x.Ordinal).ValueGeneratedNever();
            e.HasIndex(x => x.Ordinal).IsUnique();
            e.HasIndex(x => new { x.ThreadId, x.Ordinal });
            e.Property(x => x.Type).HasMaxLength(50);
            e.Property(x => x.SenderNodeId).HasMaxLength(100);
            e.Property(x => x.WorkItemKey).HasMaxLength(100);
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
            e.HasOne<MessageThread>().WithMany().HasForeignKey(x => x.ThreadId);
            e.HasOne<RuntimeAgent>().WithMany().HasForeignKey(x => x.SenderAgentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AgentSession>().WithMany().HasForeignKey(x => x.SenderSessionId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Message>().WithMany().HasForeignKey(x => x.InReplyToId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(x => x.Recipients).WithOne().HasForeignKey(x => x.MessageId);
        });

        modelBuilder.Entity<MessageRecipient>(e =>
        {
            e.ToTable("message_recipients");
            e.HasKey(x => new { x.MessageId, x.RecipientAgentId });
            e.HasIndex(x => new { x.RecipientAgentId, x.Ordinal });
            e.HasOne<RuntimeAgent>().WithMany().HasForeignKey(x => x.RecipientAgentId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MessageReaction>(e =>
        {
            e.ToTable("message_reactions");
            e.Property(x => x.Emoji).HasMaxLength(20);
            e.HasKey(x => new { x.MessageId, x.AgentPk, x.Emoji });
            e.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId);
            e.HasOne<RuntimeAgent>().WithMany().HasForeignKey(x => x.AgentPk).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MessageAttachment>(e =>
        {
            e.ToTable("message_attachments");
            e.Property(x => x.ContentType).HasMaxLength(40);
            e.Property(x => x.FileName).HasMaxLength(AgentExchange.Contracts.Attachments.MaxFileNameLength);
            e.HasIndex(x => x.MessageId);
            e.HasIndex(x => new { x.UploaderAgentPk, x.MessageId });
            e.HasOne<Message>().WithMany().HasForeignKey(x => x.MessageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<RuntimeAgent>().WithMany().HasForeignKey(x => x.UploaderAgentPk).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<WorkClaim>(e =>
        {
            e.ToTable("claims");
            e.Property(x => x.WorkItemKey).HasMaxLength(100);
            e.Property(x => x.Scope).HasMaxLength(50);
            e.Property(x => x.State).HasMaxLength(20);
            e.HasIndex(x => new { x.WorkItemId, x.Scope })
                .IsUnique()
                .HasFilter($"\"State\" = '{ClaimStates.Active}'")
                .HasDatabaseName(ActiveClaimIndex);
            e.HasIndex(x => new { x.WorkspaceId, x.State });
            e.HasOne<WorkItem>().WithMany().HasForeignKey(x => x.WorkItemId);
            e.HasOne<RuntimeAgent>().WithMany().HasForeignKey(x => x.OwnerAgentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<AgentSession>().WithMany().HasForeignKey(x => x.OwnerSessionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<IdempotencyRecord>(e =>
        {
            e.ToTable("idempotency_records");
            e.HasKey(x => new { x.RuntimeAgentId, x.Operation, x.Key }).HasName(IdempotencyPrimaryKey);
            e.Property(x => x.Operation).HasMaxLength(50);
            e.Property(x => x.Key).HasMaxLength(100);
            e.Property(x => x.RequestHash).HasMaxLength(64);
            e.HasIndex(x => x.CreatedAt);
            e.HasOne<RuntimeAgent>().WithMany().HasForeignKey(x => x.RuntimeAgentId);
        });

        modelBuilder.Entity<HumanToken>(e =>
        {
            e.ToTable("human_tokens");
            e.HasIndex(x => x.TokenHash).IsUnique();
            e.Property(x => x.TokenHash).HasMaxLength(64);
            e.HasOne(x => x.Principal).WithMany().HasForeignKey(x => x.PrincipalId);
        });

        modelBuilder.Entity<WorkspaceSource>(e =>
        {
            e.ToTable("workspace_sources");
            e.HasIndex(x => new { x.WorkspaceId, x.Kind }).IsUnique();
            e.Property(x => x.Kind).HasMaxLength(20);
            e.Property(x => x.Mode).HasMaxLength(20);
            e.Property(x => x.Status).HasMaxLength(20);
            e.Property(x => x.Title).HasMaxLength(500);
            e.Property(x => x.Url).HasMaxLength(1000);
            e.Property(x => x.Version).HasMaxLength(100);
            e.Property(x => x.Error).HasMaxLength(2000);
            e.HasOne<Workspace>().WithMany().HasForeignKey(x => x.WorkspaceId);
        });

        modelBuilder.Entity<EnrollmentCode>(e =>
        {
            e.ToTable("enrollment_codes");
            e.HasIndex(x => x.CodeHash).IsUnique();
            e.HasIndex(x => x.NodeId);
            e.Property(x => x.NodeId).HasMaxLength(100);
            e.Property(x => x.CodeHash).HasMaxLength(64);
        });
    }
}
