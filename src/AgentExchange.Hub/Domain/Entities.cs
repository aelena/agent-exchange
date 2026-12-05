namespace AgentExchange.Hub.Domain;

// Hub-authoritative entities (spec §5). Hub, Node, RuntimeAgent, AgentSession and the MCP bridge are
// distinct concepts; the bridge never appears here because the Hub never sees it.

public sealed class Workspace
{
    public Guid Id { get; set; }

    public required string Slug { get; set; }

    public required string DisplayName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Supervision level set from the chat room (ADR-0008); null = the Hub settings' level.</summary>
    public string? Supervision { get; set; }

    public DateTimeOffset? SupervisionChangedAt { get; set; }

    public string? SupervisionChangedBy { get; set; }
}

/// <summary>An accountable human or service that owns nodes and runtime agents.</summary>
public sealed class Principal
{
    public Guid Id { get; set; }

    public required string Handle { get; set; }

    public string Kind { get; set; } = PrincipalKinds.Human;

    public DateTimeOffset CreatedAt { get; set; }
}

public static class PrincipalKinds
{
    public const string Human = "human";
    public const string Service = "service";
}

/// <summary>A developer machine (or a simulated one). Its id is the operator-chosen node id.</summary>
public sealed class Node
{
    public required string Id { get; set; }

    public Guid OwnerPrincipalId { get; set; }

    public Principal? Owner { get; set; }

    public string? DeviceAlias { get; set; }

    /// <summary>SHA-256 of the node token secret. The token itself is never stored.</summary>
    public required string CredentialHash { get; set; }

    public int CredentialVersion { get; set; } = 1;

    public DateTimeOffset RegisteredAt { get; set; }

    public DateTimeOffset? LastConnectedAt { get; set; }

    public DateTimeOffset? LastSeenAt { get; set; }

    public DateTimeOffset? PresenceLeaseUntil { get; set; }

    public string? NodeVersion { get; set; }

    public string? Os { get; set; }

    public bool Revoked { get; set; }

    public List<NodeEnrollment> Enrollments { get; set; } = [];
}

/// <summary>Which runtime agents a node may host (and therefore start sessions for and receive events of).</summary>
public sealed class NodeEnrollment
{
    public required string NodeId { get; set; }

    public Guid RuntimeAgentId { get; set; }

    public RuntimeAgent? RuntimeAgent { get; set; }

    public DateTimeOffset GrantedAt { get; set; }
}

/// <summary>Stable logical coding-agent identity, e.g. <c>demo/claude-b</c>. Owns the inbox.</summary>
public sealed class RuntimeAgent
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Workspace? Workspace { get; set; }

    public required string AgentId { get; set; }

    public Guid OwnerPrincipalId { get; set; }

    public Principal? Owner { get; set; }

    public required string Kind { get; set; }

    public string[] Roles { get; set; } = [];

    public string[] Capabilities { get; set; } = [];

    public string? DisplayName { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>One concrete running invocation of a coding assistant, bound to one node and one runtime agent.</summary>
public sealed class AgentSession
{
    public Guid Id { get; set; }

    public Guid RuntimeAgentId { get; set; }

    public RuntimeAgent? RuntimeAgent { get; set; }

    public Guid WorkspaceId { get; set; }

    public required string NodeId { get; set; }

    /// <summary>SHA-256 of the delegation token handed to the node.</summary>
    public required string DelegationHash { get; set; }

    public string? RuntimeRef { get; set; }

    public string Status { get; set; } = SessionStatuses.Active;

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>Presence lease; past it the session reports as disconnected.</summary>
    public DateTimeOffset LeaseUntil { get; set; }

    /// <summary>Hard expiry of the delegation.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }
}

public static class SessionStatuses
{
    public const string Active = "active";
    public const string Disconnected = "disconnected";
    public const string Ended = "ended";
    public const string Expired = "expired";
}

/// <summary>Bounded work in AgentExchange; an external Jira key is optional and never a lock.</summary>
public sealed class WorkItem
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public required string Key { get; set; }

    public required string Title { get; set; }

    public string? Description { get; set; }

    public string[] AcceptanceCriteria { get; set; } = [];

    public string? ExternalRef { get; set; }

    /// <summary>Monotonic counter from which claim fencing tokens are drawn.</summary>
    public long FencingCounter { get; set; }

    /// <summary><c>internal</c>, or <c>jira</c> when synced from Jira (ADR-0005).</summary>
    public string Source { get; set; } = WorkItemSources.Internal;

    public string? ExternalStatus { get; set; }

    public string? ExternalPriority { get; set; }

    public string? ExternalType { get; set; }

    public string? ExternalUrl { get; set; }

    public DateTimeOffset? ExternalUpdatedAt { get; set; }

    // Plan detail (ADR-0007), kept per source so each sync replaces only its own contribution.

    /// <summary>Jira <c>status.statusCategory.key</c>: new, indeterminate or done.</summary>
    public string? StatusCategory { get; set; }

    public string? JiraEpicKey { get; set; }

    /// <summary>Keys this item "is blocked by" in Jira.</summary>
    public string[] JiraDependsOn { get; set; } = [];

    /// <summary>Roles from Jira labels with the role prefix (e.g. <c>role-backend</c> → <c>backend</c>).</summary>
    public string[] JiraRoles { get; set; } = [];

    /// <summary>Position in the Jira search result.</summary>
    public int? JiraRank { get; set; }

    /// <summary>True while the item has a row in the scratchpad's work-plan table.</summary>
    public bool InScratchpadPlan { get; set; }

    public string? PadEpicKey { get; set; }

    public string[] PadDependsOn { get; set; } = [];

    public string[] PadRoles { get; set; } = [];

    public string? PadAgentId { get; set; }

    /// <summary>Row position in the scratchpad's work-plan table.</summary>
    public int? PadRank { get; set; }

    // Completion recorded by work_complete; the only stored progress fact (the Hub never changes Jira issues; agents may only comment).

    public DateTimeOffset? CompletedAt { get; set; }

    public string? CompletedByAgentId { get; set; }

    public Guid? CompletionMessageId { get; set; }

    // Supervision (ADR-0008): each source's own level, and the review of a completion made in a supervised context.

    /// <summary>From a Jira label <c>aex-supervised</c> / <c>aex-autonomous</c>.</summary>
    public string? JiraSupervision { get; set; }

    /// <summary>From the scratchpad work plan's Supervision column.</summary>
    public string? PadSupervision { get; set; }

    /// <summary>Set by <c>work_complete</c> when the item needs a human's approval; the state is then <c>review</c>.</summary>
    public DateTimeOffset? ReviewRequestedAt { get; set; }

    public string? ReviewRequestedBy { get; set; }

    /// <summary>The human who approved or rejected the last review.</summary>
    public string? ReviewedBy { get; set; }

    public string? ReviewNote { get; set; }

    /// <summary>After a rejection or a park: the agent the item belongs to (acts as its assignment until completed).</summary>
    public string? ReturnedTo { get; set; }

    // Parked (ADR-0009): the agent released its claim to wait for a human; the state is then waiting.

    public DateTimeOffset? ParkedAt { get; set; }

    public string? ParkedBy { get; set; }

    /// <summary>Who must answer: a human's agent id, or free text such as "the room".</summary>
    public string? WaitingOn { get; set; }

    public string? WaitingReason { get; set; }

    /// <summary>The claim released by the park, so a retried <c>work_park</c> replays.</summary>
    public Guid? ParkClaimId { get; set; }

    /// <summary>The coordinator's notice; a human's reply in its thread (or any thread of the item) resumes the item.</summary>
    public Guid? ParkNoticeId { get; set; }

    public Guid? ParkThreadId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// A change an agent asked to make to the scratchpad (ADR-0008 §5–6): applied at once in an autonomous context, or
/// waiting for a human. Kept after it is decided, as the record of who changed what.
/// </summary>
public sealed class ScratchpadChange
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public required string Op { get; set; }

    public required string Text { get; set; }

    public string? WorkItemKey { get; set; }

    public string? Question { get; set; }

    public Guid? DecisionMessageId { get; set; }

    public Guid RequestedByAgentPk { get; set; }

    public required string RequestedBy { get; set; }

    /// <summary>The caller's idempotency key, so a retry returns the same change.</summary>
    public string? ClientKey { get; set; }

    /// <summary>Effective level when it was asked.</summary>
    public required string Supervision { get; set; }

    public required string Status { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public string? DecidedBy { get; set; }

    public DateTimeOffset? DecidedAt { get; set; }

    public string? Note { get; set; }

    public string? Error { get; set; }

    /// <summary>Page version after the change was written.</summary>
    public string? PageVersion { get; set; }

    /// <summary>The coordinator's "waiting for you" message, so the chat room can show approve/reject on it.</summary>
    public Guid? NoticeMessageId { get; set; }
}

/// <summary>An agent working an epic: recorded by <c>work_next</c> with an epic, read by the keep-working nudge (ADR-0008 §7).</summary>
public sealed class EpicMember
{
    public Guid WorkspaceId { get; set; }

    public required string EpicKey { get; set; }

    public Guid AgentPk { get; set; }

    public DateTimeOffset JoinedAt { get; set; }

    public DateTimeOffset LastSeenAt { get; set; }
}

/// <summary>A recorded agreement: a copy of every <c>decision</c> message's essentials (ADR-0007).</summary>
public sealed class Decision
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public string? WorkItemKey { get; set; }

    public Guid ThreadId { get; set; }

    public Guid MessageId { get; set; }

    public required string Subject { get; set; }

    /// <summary>The message body, bounded.</summary>
    public required string Text { get; set; }

    public required string DecidedByAgentId { get; set; }

    /// <summary>Other thread participants at the time of the decision.</summary>
    public string[] With { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// Durable, ordered event (ADR-0003). Holds references only, never message bodies.
/// <see cref="Seq"/> is assigned under a transaction-scoped advisory lock so seq order equals commit order.
/// </summary>
public sealed class EventRecord
{
    public long Seq { get; set; }

    public Guid WorkspaceId { get; set; }

    public required string Type { get; set; }

    /// <summary>Runtime agent the event concerns (audience = nodes hosting it).</summary>
    public Guid? TargetAgentId { get; set; }

    public string? WorkItemKey { get; set; }

    public Guid? RefId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// An unattended run (ADR-0009), registered by its runner through its Node. Its id is chosen by the runner. The Hub
/// never starts one; it records it, shows it, sets <see cref="StopRequestedAt"/> on Stop and posts the report.
/// </summary>
public sealed class AgentRun
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid AgentPk { get; set; }

    public required string AgentId { get; set; }

    public required string NodeId { get; set; }

    public required string EpicKey { get; set; }

    public required string State { get; set; }

    public required string StartedBy { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? Until { get; set; }

    public int? MaxTurns { get; set; }

    public int MaxTurnsPerHour { get; set; }

    public decimal? MaxBudgetUsd { get; set; }

    public int TurnsUsed { get; set; }

    public decimal CostUsd { get; set; }

    public string? Branch { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? StopRequestedAt { get; set; }

    public string? StopRequestedBy { get; set; }

    public DateTimeOffset? StoppedAt { get; set; }

    public string? StopReason { get; set; }

    public string? StopDetail { get; set; }

    public Guid? ReportMessageId { get; set; }
}

/// <summary>Immutable record of a significant action, allowed or denied. Never holds secrets or bodies.</summary>
public sealed class AuditEvent
{
    public Guid Id { get; set; }

    public DateTimeOffset At { get; set; }

    public required string Action { get; set; }

    public required string Outcome { get; set; }

    public string? NodeId { get; set; }

    public Guid? SessionId { get; set; }

    public Guid? AgentId { get; set; }

    public Guid? WorkspaceId { get; set; }

    public string? Detail { get; set; }

    public string? CorrelationId { get; set; }
}

public static class AuditOutcomes
{
    public const string Allowed = "allowed";
    public const string Denied = "denied";
}
