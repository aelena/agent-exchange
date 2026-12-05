namespace AgentExchange.Hub.Domain;

// M3 groundwork (docs/history/MILESTONE_PLANS.md, M3 plan §3): humans' UI tokens, workspace context snapshots, enrollment codes.

/// <summary>UI login token of a human principal (ADR-0004). Only the SHA-256 hash is stored.</summary>
public sealed class HumanToken
{
    public Guid Id { get; set; }

    public Guid PrincipalId { get; set; }

    public Principal? Principal { get; set; }

    public required string TokenHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? LastUsedAt { get; set; }

    public bool Revoked { get; set; }
}

/// <summary>
/// Last-known snapshot of an external context source for a workspace (ADR-0005): the scratchpad's bounded
/// Markdown, or the Jira sync status. Survives Hub restarts; agents get it with its freshness and last error.
/// </summary>
public sealed class WorkspaceSource
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    /// <summary><c>jira</c> or <c>scratchpad</c> (unique per workspace).</summary>
    public required string Kind { get; set; }

    public required string Mode { get; set; }

    public required string Status { get; set; }

    public string? Title { get; set; }

    public string? Url { get; set; }

    public string? Version { get; set; }

    /// <summary>Bounded Markdown (scratchpad); null for Jira.</summary>
    public string? Content { get; set; }

    public bool Truncated { get; set; }

    public int? ItemCount { get; set; }

    public DateTimeOffset? FetchedAt { get; set; }

    public DateTimeOffset? LastAttemptAt { get; set; }

    public string? Error { get; set; }

    /// <summary>Non-fatal findings, e.g. scratchpad work-plan rows that could not be read (ADR-0007).</summary>
    public string[] Problems { get; set; } = [];
}

/// <summary>Single-use, expiring code a remote machine redeems to obtain its node token (track F).</summary>
public sealed class EnrollmentCode
{
    public Guid Id { get; set; }

    public required string NodeId { get; set; }

    public required string CodeHash { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? RedeemedAt { get; set; }
}

public static class WorkItemSources
{
    public const string Internal = "internal";
    public const string Jira = "jira";

    /// <summary>Defined only by the scratchpad's work-plan table (ADR-0007).</summary>
    public const string Scratchpad = "scratchpad";
}
