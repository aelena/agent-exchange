namespace AgentExchange.Hub.Domain;

/// <summary>
/// A leased, fenced claim on a work item scope (PROTOCOL §5). At most one <see cref="ClaimStates.Active"/> claim
/// exists per (work item, scope); a partial unique index backs the row-lock protocol.
/// </summary>
public sealed class WorkClaim
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid WorkItemId { get; set; }

    public required string WorkItemKey { get; set; }

    public required string Scope { get; set; }

    public Guid OwnerAgentId { get; set; }

    public Guid OwnerSessionId { get; set; }

    /// <summary>Drawn from <see cref="WorkItem.FencingCounter"/>; strictly increasing per work item.</summary>
    public long FencingToken { get; set; }

    public string State { get; set; } = ClaimStates.Active;

    public int TtlSeconds { get; set; }

    public DateTimeOffset AcquiredAt { get; set; }

    public DateTimeOffset LeaseUntil { get; set; }

    public DateTimeOffset? EndedAt { get; set; }
}

public static class ClaimStates
{
    public const string Active = "active";
    public const string Released = "released";
    public const string Expired = "expired";
}

/// <summary>
/// Stored outcome of an idempotent command, keyed by (runtime agent, operation, client key) — the runtime
/// agent, not the session, so a retry from a restarted session still deduplicates (ADR-0002 §6).
/// </summary>
public sealed class IdempotencyRecord
{
    public Guid RuntimeAgentId { get; set; }

    public required string Operation { get; set; }

    public required string Key { get; set; }

    /// <summary>SHA-256 (hex) of the canonical request: route values plus body.</summary>
    public required string RequestHash { get; set; }

    /// <summary>The original success response, as wire JSON.</summary>
    public required string ResponseJson { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
