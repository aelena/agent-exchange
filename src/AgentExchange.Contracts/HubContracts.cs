namespace AgentExchange.Contracts;

// ---------------------------------------------------------------------------------------------
// Identity references
// ---------------------------------------------------------------------------------------------

/// <summary>A runtime agent within a workspace, e.g. (<c>demo-engineering</c>, <c>demo/claude-b</c>).</summary>
public sealed record AgentRef(string Workspace, string AgentId);

// ---------------------------------------------------------------------------------------------
// Admin (operator token) — used by `aex admin seed`
// ---------------------------------------------------------------------------------------------

public sealed record UpsertWorkspaceRequest(string Slug, string DisplayName);

public sealed record UpsertAgentRequest(
    string Workspace,
    string AgentId,
    string Owner,
    string Kind,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Capabilities,
    string? DisplayName = null);

public sealed record UpsertWorkItemRequest(
    string Workspace,
    string Key,
    string Title,
    string? Description = null,
    IReadOnlyList<string>? AcceptanceCriteria = null,
    string? ExternalRef = null);

public sealed record EnrollNodeRequest(
    string NodeId,
    string Owner,
    string? DeviceAlias,
    IReadOnlyList<AgentRef> AllowedAgents,
    bool RotateCredential = false);

/// <summary>The node token is returned exactly once; the Hub keeps only its hash.</summary>
public sealed record EnrollNodeResponse(string NodeId, string NodeToken, IReadOnlyList<AgentRef> AllowedAgents);

/// <summary>Non-secret demo fixture (examples/local-dual-node/work-item-demo.json).</summary>
public sealed record SeedFixture(
    UpsertWorkspaceRequest Workspace,
    IReadOnlyList<UpsertAgentRequest> Agents,
    IReadOnlyList<SeedNode> Nodes,
    IReadOnlyList<UpsertWorkItemRequest> WorkItems);

public sealed record SeedNode(string NodeId, string Owner, string? DeviceAlias, IReadOnlyList<AgentRef> AllowedAgents);

// ---------------------------------------------------------------------------------------------
// Node registration, presence, sessions (node token)
// ---------------------------------------------------------------------------------------------

public sealed record NodeConnectRequest(string NodeVersion, string? Os, string? DeviceAlias);

public sealed record NodeConnectResponse(
    string NodeId,
    string Owner,
    IReadOnlyList<AgentRef> HostedAgents,
    long EventFrontier,
    DateTimeOffset ServerTime,
    int HeartbeatSeconds);

public sealed record LeaseResponse(DateTimeOffset LeaseUntil);

public sealed record NodeStatusResponse(
    string NodeId,
    string Owner,
    string Presence,
    DateTimeOffset? LastSeenAt,
    bool SignalRConnected,
    IReadOnlyList<AgentRef> HostedAgents,
    IReadOnlyList<SessionSummary> Sessions);

public sealed record SessionSummary(
    Guid SessionId,
    string Workspace,
    string AgentId,
    string NodeId,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset LastSeenAt,
    DateTimeOffset LeaseUntil);

public sealed record StartSessionRequest(string Workspace, string AgentId, string? RuntimeRef = null);

/// <summary>The delegation token is returned once to the Node and never leaves it.</summary>
public sealed record StartSessionResponse(
    Guid SessionId,
    string Workspace,
    string AgentId,
    string NodeId,
    string DelegationToken,
    DateTimeOffset LeaseUntil);

// ---------------------------------------------------------------------------------------------
// Durable event feed (ADR-0003)
// ---------------------------------------------------------------------------------------------

public sealed record EventRecordDto(
    long Seq,
    string Workspace,
    string Type,
    string? AgentId,
    string? WorkItemKey,
    Guid? RefId,
    DateTimeOffset CreatedAt);

/// <summary>
/// An ordered page strictly after the requested cursor. <see cref="NextCursor"/> may exceed the last
/// returned event when events for other nodes were filtered out; it never skips a visible event.
/// </summary>
public sealed record EventPage(IReadOnlyList<EventRecordDto> Events, long NextCursor, bool HasMore);

// ---------------------------------------------------------------------------------------------
// SignalR hub → node hints. IDs and cursors only; every hint means "fetch authoritative state".
// ---------------------------------------------------------------------------------------------

public sealed record InboxChangedHint(string Workspace, string AgentId, long EventCursor);

public sealed record ClaimChangedHint(string Workspace, string WorkItemKey, long EventCursor);

public sealed record NodeConfigChangedHint(long EventCursor);

/// <summary>Strongly typed client contract for <c>/hubs/nodes</c>; method names are the wire names.</summary>
public interface INodeClient
{
    Task InboxChanged(InboxChangedHint hint);

    Task ClaimChanged(ClaimChangedHint hint);

    Task NodeConfigChanged(NodeConfigChangedHint hint);
}

// ---------------------------------------------------------------------------------------------
// Agents
// ---------------------------------------------------------------------------------------------

public sealed record AgentDto(
    string Workspace,
    string AgentId,
    string Owner,
    string Kind,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Capabilities,
    string? DisplayName,
    bool HasActiveSession);

// ---------------------------------------------------------------------------------------------
// Messaging (session delegation)
// ---------------------------------------------------------------------------------------------

/// <summary>
/// Start a new thread (<see cref="ThreadId"/> null) or post into an existing one. Recipients are
/// runtime agent ids; <c>role:</c> addresses are reserved for a later milestone.
/// </summary>
public sealed record SendMessageRequest(
    IReadOnlyList<string> To,
    string Subject,
    string Body,
    string Type = MessageTypes.Information,
    string? WorkItemKey = null,
    Guid? ThreadId = null);

/// <summary>Reply within a thread. Recipients default to the parent's sender (and other recipients).</summary>
public sealed record ReplyRequest(
    Guid ParentMessageId,
    string Body,
    IReadOnlyList<string>? To = null,
    string? Type = null);

public sealed record SendMessageResponse(Guid MessageId, Guid ThreadId, DateTimeOffset CreatedAt, bool Replayed);

public sealed record ReceiptDto(string AgentId, DateTimeOffset? ReadAt, DateTimeOffset? AckedAt);

public sealed record MessageDto(
    Guid MessageId,
    Guid ThreadId,
    string Workspace,
    string Subject,
    string Body,
    string Type,
    string FromAgentId,
    Guid FromSessionId,
    string FromNodeId,
    IReadOnlyList<string> To,
    string? WorkItemKey,
    Guid? InReplyToId,
    DateTimeOffset CreatedAt,
    IReadOnlyList<ReceiptDto> Receipts,
    string FromKind = ParticipantKinds.Agent,
    IReadOnlyList<ReactionDto>? Reactions = null,
    IReadOnlyList<AttachmentDto>? Attachments = null);

/// <summary>Opaque cursor; pass it back as <c>after</c> to continue.</summary>
public sealed record InboxPage(IReadOnlyList<MessageDto> Messages, string? NextCursor);

public sealed record ThreadPage(
    Guid ThreadId,
    string Subject,
    string? WorkItemKey,
    IReadOnlyList<MessageDto> Messages,
    string? NextCursor);

public sealed record ReceiptResponse(Guid MessageId, string AgentId, DateTimeOffset? ReadAt, DateTimeOffset? AckedAt);

/// <summary>
/// A question, proposal or action request that has not been replied to yet. Tracking is computed by the Hub from
/// the thread: a loop closes when a recipient posts a reply to that message (<c>inReplyToId</c>).
/// </summary>
public sealed record OpenLoop(
    Guid MessageId,
    Guid ThreadId,
    string Subject,
    string Type,
    string FromAgentId,
    IReadOnlyList<string> To,
    string? WorkItemKey,
    DateTimeOffset CreatedAt);

/// <summary><see cref="AwaitingYou"/>: others are waiting for your reply. <see cref="AwaitingOthers"/>: you are waiting for theirs.</summary>
public sealed record OpenLoopsResponse(IReadOnlyList<OpenLoop> AwaitingYou, IReadOnlyList<OpenLoop> AwaitingOthers);

// ---------------------------------------------------------------------------------------------
// Work items and claims (session delegation)
// ---------------------------------------------------------------------------------------------

public sealed record ClaimRequest(string Scope = "work", int TtlSeconds = 900);

public sealed record FencedRequest(long FencingToken, int? TtlSeconds = null);

public sealed record ClaimDto(
    Guid ClaimId,
    string Workspace,
    string WorkItemKey,
    string Scope,
    string OwnerAgentId,
    Guid OwnerSessionId,
    long FencingToken,
    string State,
    DateTimeOffset AcquiredAt,
    DateTimeOffset LeaseUntil,
    bool Replayed = false);

public sealed record WorkItemDto(
    string Workspace,
    string Key,
    string Title,
    string? Description,
    IReadOnlyList<string> AcceptanceCriteria,
    string? ExternalRef,
    IReadOnlyList<ClaimDto> ActiveClaims,
    string Source = "internal",
    string? Status = null,
    string? Priority = null,
    string? IssueType = null,
    string? Url = null,
    DateTimeOffset? SourceUpdatedAt = null,
    WorkPlanDto? Plan = null);

public sealed record ThreadSummary(Guid ThreadId, string Subject, int MessageCount, DateTimeOffset LastMessageAt);

/// <summary>
/// Bounded work context. <see cref="Source"/> is the item's source (<c>internal</c> or <c>jira</c>); for Jira items
/// <see cref="Freshness"/> tells when the Hub last synced Jira and whether that snapshot is stale (ADR-0005).
/// </summary>
public sealed record WorkContextDto(
    WorkItemDto Item,
    IReadOnlyList<ThreadSummary> RecentThreads,
    string Source,
    DateTimeOffset RetrievedAt,
    SourceInfo? Freshness = null,
    IReadOnlyList<DecisionDto>? Decisions = null);

/// <summary>Hub REST routes (spec §6, refined in docs/history/MILESTONE_PLANS.md, M0–M2 plan §4).</summary>
public static class HubRoutes
{
    public const string Api = "/api/v1";

    public const string HealthLive = "/health/live";
    public const string HealthReady = "/health/ready";

    public const string AdminWorkspaces = Api + "/admin/workspaces";
    public const string AdminAgents = Api + "/admin/agents";
    public const string AdminWorkItems = Api + "/admin/work-items";
    public const string AdminEnrollNode = Api + "/admin/nodes/enroll";

    public const string NodeConnect = Api + "/nodes/{nodeId}/connect";
    public const string NodeHeartbeat = Api + "/nodes/{nodeId}/heartbeat";
    public const string NodeStatus = Api + "/nodes/{nodeId}/status";
    public const string NodeEvents = Api + "/nodes/{nodeId}/events";
    public const string NodeSessions = Api + "/nodes/{nodeId}/sessions";
    public const string SessionHeartbeat = Api + "/nodes/{nodeId}/sessions/{sessionId}/heartbeat";
    public const string SessionEnd = Api + "/nodes/{nodeId}/sessions/{sessionId}/end";

    public const string Agents = Api + "/workspaces/{workspace}/agents";
    public const string Messages = Api + "/workspaces/{workspace}/messages";
    public const string Inbox = Api + "/workspaces/{workspace}/inbox";
    public const string ThreadMessages = Api + "/workspaces/{workspace}/threads/{threadId}/messages";
    public const string ThreadReplies = Api + "/workspaces/{workspace}/threads/{threadId}/replies";
    public const string MessageRead = Api + "/workspaces/{workspace}/messages/{messageId}/read";
    public const string MessageAck = Api + "/workspaces/{workspace}/messages/{messageId}/ack";
    public const string OpenLoops = Api + "/workspaces/{workspace}/open-loops";
    public const string WorkItems = Api + "/workspaces/{workspace}/work-items";
    public const string WorkItem = Api + "/workspaces/{workspace}/work-items/{key}";
    public const string WorkItemClaims = Api + "/workspaces/{workspace}/work-items/{key}/claims";
    public const string ClaimRenew = Api + "/workspaces/{workspace}/claims/{claimId}/renew";
    public const string ClaimRelease = Api + "/workspaces/{workspace}/claims/{claimId}/release";

    /// <summary>Fill a route template, URL-escaping each value (agent ids contain '/').</summary>
    public static string Format(string template, params (string Name, object Value)[] values)
    {
        var result = template;
        foreach (var (name, value) in values)
        {
            result = result.Replace("{" + name + "}", Uri.EscapeDataString(Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture)!), StringComparison.Ordinal);
        }

        return result;
    }
}
