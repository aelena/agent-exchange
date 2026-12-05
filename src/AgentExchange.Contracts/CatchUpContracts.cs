namespace AgentExchange.Contracts;

/// <summary>
/// "What is new for me?" in one call: new messages in any thread the agent takes part in (including new threads
/// and replies addressed to others in shared threads), receipts on the agent's own messages, unread count and open
/// loops. <see cref="Cursor"/> is opaque: pass it as <c>since</c> next time. Without <c>since</c> the window starts
/// when the calling session started. The inbox stays authoritative; this is a convenience view.
/// </summary>
public sealed record CatchUpResponse(
    string Cursor,
    DateTimeOffset Since,
    DateTimeOffset AsOf,
    int UnreadCount,
    IReadOnlyList<MessageDto> NewMessages,
    int MoreNewMessages,
    IReadOnlyList<ThreadActivity> Threads,
    IReadOnlyList<ReceiptUpdate> ReceiptsOnYourMessages,
    OpenLoopsResponse OpenLoops,
    string? Supervision = null);

/// <summary>Per-thread summary of new activity in the window.</summary>
public sealed record ThreadActivity(
    Guid ThreadId,
    string Subject,
    string? WorkItemKey,
    int NewMessages,
    DateTimeOffset LastMessageAt,
    string LastFromAgentId,
    bool StartedInWindow);

/// <summary>Someone read, acknowledged (<c>acked</c>) or gave a <c>thumbs_up</c> to a message you sent.</summary>
public sealed record ReceiptUpdate(Guid MessageId, Guid ThreadId, string Subject, string AgentId, string Kind, DateTimeOffset At);

public static class CatchUpRoutes
{
    public const string Hub = HubRoutes.Api + "/workspaces/{workspace}/catch-up";
    public const string Local = LocalRoutes.Prefix + "/catch-up";
    public const string ToolName = McpToolNames.MessageCatchUp;
}
