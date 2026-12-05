namespace AgentExchange.Contracts;

// M4a — attended autonomy through Claude Code hooks (ADR-0006).

/// <summary>One unread message or unanswered question/proposal/request, as shown to a hook (references + subject only).</summary>
public sealed record PendingItem(
    Guid MessageId,
    Guid ThreadId,
    string FromAgentId,
    string FromKind,
    string Subject,
    string Type,
    string? WorkItemKey,
    DateTimeOffset CreatedAt);

/// <summary>
/// What is waiting for an agent right now, for its Claude Code hooks. <see cref="MailVersion"/> increases whenever the
/// Node is told new mail arrived for the agent; pass it back as <c>since</c> together with <c>wait</c> to block until
/// something new arrives (<see cref="Woken"/> = true) or the wait ends. <see cref="Work"/> lists ready work in the
/// epics the agent is working (ADR-0008), so the Stop hook can keep it going. <see cref="StopRequested"/> is true when a
/// human pressed Stop on this agent's unattended run (ADR-0009); it also ends a wait.
/// </summary>
public sealed record PendingSummary(
    string Workspace,
    string AgentId,
    bool SessionAvailable,
    bool HubReachable,
    int Unread,
    IReadOnlyList<PendingItem> UnreadItems,
    IReadOnlyList<PendingItem> AwaitingYou,
    long MailVersion,
    bool Woken,
    DateTimeOffset AsOf,
    WorkDigest? Work = null,
    bool StopRequested = false);

public static class M4Routes
{
    /// <summary><c>GET</c>, authenticated with the agent's launch grant in <see cref="GrantHeader"/>; <c>?wait=&amp;since=</c>.</summary>
    public const string LocalPending = LocalRoutes.Prefix + "/agent/pending";

    public const string GrantHeader = "X-AEX-Grant";

    /// <summary>Longest wait a single pending request may block (seconds).</summary>
    public const int MaxWaitSeconds = 900;
}
