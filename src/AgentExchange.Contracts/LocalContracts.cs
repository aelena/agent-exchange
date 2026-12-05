namespace AgentExchange.Contracts;

/// <summary>
/// Loopback-only Node API used by MCP bridges and the operator CLI. Every agent route requires
/// <c>Authorization: Bearer aexl_…</c> (a local session token); admin routes require the Node's
/// local admin token. Requests carrying an <c>Origin</c> header are rejected.
/// </summary>
public static class LocalRoutes
{
    public const string Prefix = "/local/v1";

    // Session bootstrap (grant → fresh AgentSession) and lifecycle
    public const string Sessions = Prefix + "/sessions";
    public const string SessionHeartbeat = Prefix + "/sessions/current/heartbeat";
    public const string SessionEnd = Prefix + "/sessions/current/end";

    // Agent tools
    public const string WhoAmI = Prefix + "/whoami";
    public const string Agents = Prefix + "/agents";
    public const string Messages = Prefix + "/messages";
    public const string Inbox = Prefix + "/inbox";
    public const string Thread = Prefix + "/threads/{threadId}";
    public const string ThreadReplies = Prefix + "/threads/{threadId}/replies";
    public const string MessageRead = Prefix + "/messages/{messageId}/read";
    public const string MessageAck = Prefix + "/messages/{messageId}/ack";
    public const string OpenLoops = Prefix + "/open-loops";
    public const string WorkItems = Prefix + "/work-items";
    public const string WorkItem = Prefix + "/work-items/{key}";
    public const string WorkItemClaims = Prefix + "/work-items/{key}/claims";
    public const string ClaimRenew = Prefix + "/claims/{claimId}/renew";
    public const string ClaimRelease = Prefix + "/claims/{claimId}/release";

    // Operator (local admin token)
    public const string Status = Prefix + "/status";
    public const string Grants = Prefix + "/admin/grants";
}

/// <summary>A bridge presents its launch grant and receives a fresh session.</summary>
public sealed record LocalSessionRequest(string Grant, string? RuntimeRef = null, int? ProcessId = null);

/// <summary>The local token lives only in bridge and Node memory.</summary>
public sealed record LocalSessionResponse(
    string LocalToken,
    Guid SessionId,
    string Workspace,
    string AgentId,
    string NodeId,
    DateTimeOffset LeaseUntil);

public sealed record WhoAmIResponse(
    string NodeId,
    string Workspace,
    string AgentId,
    Guid SessionId,
    IReadOnlyList<string> Roles,
    IReadOnlyList<string> Capabilities,
    string NodeState,
    bool HubConnected,
    string HubUrl,
    long EventCursor,
    int PendingInboxHints);

public sealed record LocalSessionInfo(
    Guid SessionId,
    string Workspace,
    string AgentId,
    DateTimeOffset StartedAt,
    DateTimeOffset LastSeenAt,
    int? ProcessId);

/// <summary>Node lifecycle per spec §4: unconfigured → enrolled → connecting → online ⇄ degraded → stopped.</summary>
public static class NodeStates
{
    public const string Unconfigured = "unconfigured";
    public const string Enrolled = "enrolled";
    public const string Connecting = "connecting";
    public const string Online = "online";
    public const string Degraded = "degraded";
    public const string Stopped = "stopped";
}

public sealed record LocalNodeStatus(
    string NodeId,
    string State,
    string HubUrl,
    string ListenUrl,
    string StateDir,
    int ProcessId,
    bool SignalRConnected,
    long EventCursor,
    DateTimeOffset? LastCatchUpAt,
    DateTimeOffset? LastHubContactAt,
    int ReconnectAttempts,
    long HintsReceived,
    IReadOnlyList<AgentRef> HostedAgents,
    IReadOnlyList<LocalSessionInfo> Sessions,
    IReadOnlyList<PendingMail>? PendingMail = null);

/// <summary>
/// "Inbox may have changed" hints received for an agent since it last fetched its inbox. A hint count, not a
/// message count, and never a read receipt: it shows mail is waiting for the agent to pull it.
/// </summary>
public sealed record PendingMail(string Workspace, string AgentId, int Hints);

public sealed record CreateGrantRequest(string Workspace, string AgentId, string? Label = null);

/// <summary>The grant secret is written to <see cref="GrantFile"/> (owner-only); it is also returned once.</summary>
public sealed record CreateGrantResponse(string GrantId, string Workspace, string AgentId, string GrantFile, string Grant);

public sealed record GrantInfo(string GrantId, string Workspace, string AgentId, string? Label, DateTimeOffset CreatedAt, bool Revoked);
