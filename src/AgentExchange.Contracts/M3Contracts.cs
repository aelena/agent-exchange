namespace AgentExchange.Contracts;

// M3 wire contracts: humans and the chat room (ADR-0004), workspace context sources (ADR-0005),
// enrollment codes for remote Nodes (docs/history/MILESTONE_PLANS.md, M3 plan §2 track F).

/// <summary>Who wrote a message: a coding agent or a human teammate (<see cref="MessageDto.FromKind"/>).</summary>
public static class ParticipantKinds
{
    public const string Agent = "agent";
    public const string Human = "human";

    /// <summary>Built-in Hub participants such as <see cref="SystemAgents.Coordinator"/> (ADR-0007).</summary>
    public const string System = "system";
}

/// <summary>Special recipients accepted in <see cref="SendMessageRequest.To"/>.</summary>
public static class Recipients
{
    /// <summary>Every runtime agent in the workspace except the sender, expanded at send time.</summary>
    public const string All = "@all";
}

/// <summary>Chat-room UI authentication (ADR-0004).</summary>
public static class UiAuth
{
    /// <summary>Prefix of an operator-issued UI token (<c>aexh_…</c>); only its SHA-256 hash is stored.</summary>
    public const string TokenPrefix = "aexh_";

    /// <summary>HttpOnly, SameSite=Strict session cookie issued by <c>POST /api/v1/ui/login</c>, scoped to <c>/api/v1/ui</c>.</summary>
    public const string CookieName = "aex_ui";
}

/// <summary>Built-in system identities.</summary>
public static class SystemNodes
{
    /// <summary>System node hosting human participants' sessions; it has no usable credential.</summary>
    public const string HubUi = "hub-ui";

    /// <summary>Runtime agent id prefix for humans: <c>human/&lt;handle&gt;</c>.</summary>
    public const string HumanAgentPrefix = "human/";
}

// ---------------------------------------------------------------------------------------------
// Humans (admin) and the chat-room UI (cookie-authenticated)
// ---------------------------------------------------------------------------------------------

/// <summary>
/// Create a human participant (or add workspaces to an existing one). An existing human keeps their UI token
/// (<c>409 already_enrolled</c>, workspaces still added) unless <see cref="RotateToken"/> is set, which revokes the
/// old token(s), ends their UI logins and returns a new one.
/// </summary>
public sealed record CreateHumanRequest(string Handle, string? DisplayName, IReadOnlyList<string> Workspaces, bool RotateToken = false);

/// <summary>The UI token is returned exactly once; the Hub keeps only its hash.</summary>
public sealed record CreateHumanResponse(string Handle, IReadOnlyList<AgentRef> Agents, string UiToken);

/// <summary>
/// Result of <c>aex admin human revoke</c>: every UI token of the human is revoked and their chat-room logins
/// ended. The human and their <c>human/&lt;handle&gt;</c> agents stay (history keeps its author); a new token
/// comes from <c>aex admin human add --rotate</c>.
/// </summary>
public sealed record RevokeHumanResponse(string Handle, int RevokedTokens, int EndedLogins);

public sealed record UiLoginRequest(string Token);

public sealed record UiMe(string Handle, string? DisplayName, IReadOnlyList<AgentRef> Agents);

/// <summary>Workspace-wide message log for humans (all threads), oldest first within the page.</summary>
public sealed record RoomPage(IReadOnlyList<MessageDto> Messages, string? NextCursor, string? PreviousCursor);

/// <summary>
/// A human's post. <c>@agent</c> mentions in <see cref="Text"/> become the recipients (type
/// <c>action_request</c>); without mentions the post goes to <see cref="Recipients.All"/> (type <c>information</c>).
/// With <see cref="ParentMessageId"/> it is a reply in that message's thread. <see cref="AttachmentIds"/> are images
/// uploaded first (<see cref="AttachmentRoutes.Ui"/>); with images the text may be empty.
/// </summary>
public sealed record HumanPostRequest(string Text, Guid? ParentMessageId = null, IReadOnlyList<Guid>? AttachmentIds = null);

public sealed record RoomParticipant(
    string AgentId,
    string Kind,
    string? DisplayName,
    IReadOnlyList<string> Roles,
    bool Online,
    IReadOnlyList<string> Nodes,
    IReadOnlyList<ClaimDto> Claims);

/// <summary>Server-Sent Event kinds on <c>/api/v1/ui/workspaces/{ws}/stream</c>; data is a reference, never content.</summary>
public static class RoomEventKinds
{
    public const string Message = "message";
    public const string Receipt = "receipt";
    public const string Claim = "claim";
    public const string Context = "context";

    /// <summary>An item was completed or became ready (ADR-0007).</summary>
    public const string Work = "work";

    /// <summary>A decision was recorded in the decision log (ADR-0007).</summary>
    public const string Decision = "decision";

    /// <summary>The workspace's supervision level changed (ADR-0008).</summary>
    public const string Supervision = "supervision";

    /// <summary>A scratchpad change was proposed, applied, rejected or failed (ADR-0008).</summary>
    public const string Scratchpad = "scratchpad";

    /// <summary>An unattended run started, was asked to stop, or stopped (ADR-0009).</summary>
    public const string Run = "run";
}

/// <summary>SSE payload: <c>id</c> is the durable event seq (use it as <c>Last-Event-ID</c>).</summary>
public sealed record RoomEvent(long Seq, string Kind, string Type, Guid? RefId, string? AgentId, string? WorkItemKey);

// ---------------------------------------------------------------------------------------------
// Workspace context sources (Jira, Confluence scratchpad)
// ---------------------------------------------------------------------------------------------

public static class SourceKinds
{
    public const string Jira = "jira";
    public const string Scratchpad = "scratchpad";
}

public static class SourceStatuses
{
    public const string Ok = "ok";
    public const string Stale = "stale";
    public const string Error = "error";
    public const string Disabled = "disabled";
}

/// <summary>What agents may know about a source: never credentials, emails or tokens.</summary>
public sealed record SourceInfo(
    string Kind,
    string Mode,
    string Status,
    string? Title,
    string? Url,
    string? Version,
    DateTimeOffset? FetchedAt,
    string? Error,
    IReadOnlyList<string>? ProjectKeys = null,
    int? ItemCount = null,
    IReadOnlyList<string>? Problems = null);

public sealed record WorkspaceInfoDto(string Workspace, string DisplayName, SourceInfo Jira, SourceInfo Scratchpad);

/// <summary>Bounded Markdown snapshot of the scratchpad page (≤ 32 KiB); untrusted content.</summary>
public sealed record ScratchpadDto(SourceInfo Source, string Markdown, bool Truncated);

public sealed record ReloadResponse(string Workspace, IReadOnlyList<SourceInfo> Sources);

// ---------------------------------------------------------------------------------------------
// Enrollment codes for Nodes on other machines
// ---------------------------------------------------------------------------------------------

public sealed record CreateEnrollmentCodeRequest(
    string NodeId,
    string Owner,
    string? DeviceAlias,
    IReadOnlyList<AgentRef> AllowedAgents,
    int TtlHours = 24);

/// <summary>Single-use code (shown once) the other machine redeems with <c>aex node init</c>.</summary>
public sealed record EnrollmentCodeResponse(string NodeId, string Code, DateTimeOffset ExpiresAt, IReadOnlyList<AgentRef> AllowedAgents);

public sealed record RedeemEnrollmentRequest(string NodeId, string Code);

/// <summary>Shape and lifetime limits of enrollment codes (PROTOCOL §11).</summary>
public static class EnrollmentCodeFormat
{
    public const string Prefix = "aexe_";
    public const int DefaultTtlHours = 24;
    public const int MaxTtlHours = 7 * 24;

    /// <summary>Upper bound accepted on the wire; real codes are the prefix plus 43 base64url characters.</summary>
    public const int MaxLength = 100;
}

public static class M3ErrorCodes
{
    public const string EnrollmentCodeInvalid = "enrollment_code_invalid";
    public const string NotAHuman = "not_a_human";

    /// <summary>UI POSTs must be <c>application/json</c> (CSRF defence alongside the SameSite=Strict cookie).</summary>
    public const string UnsupportedMediaType = "unsupported_media_type";
    public const string SourceDisabled = "source_disabled";
}

public static class M3Routes
{
    // Admin
    public const string AdminHumans = HubRoutes.Api + "/admin/humans";
    public const string AdminHumanRevoke = HubRoutes.Api + "/admin/humans/{handle}/revoke";
    public const string AdminReload = HubRoutes.Api + "/admin/workspaces/{workspace}/reload";
    public const string AdminEnrollmentCodes = HubRoutes.Api + "/admin/nodes/enrollment-codes";

    // Remote node bootstrap (authenticated by the enrollment code itself)
    public const string NodeRedeem = HubRoutes.Api + "/nodes/enroll/redeem";

    // Agent-facing (node token + delegation), and their local Node equivalents
    public const string WorkspaceInfo = HubRoutes.Api + "/workspaces/{workspace}/info";
    public const string Scratchpad = HubRoutes.Api + "/workspaces/{workspace}/scratchpad";
    public const string LocalWorkspaceInfo = LocalRoutes.Prefix + "/workspace";
    public const string LocalScratchpad = LocalRoutes.Prefix + "/scratchpad";

    // Chat-room UI (cookie auth)
    public const string UiPage = "/ui";
    public const string UiLogin = HubRoutes.Api + "/ui/login";
    public const string UiLogout = HubRoutes.Api + "/ui/logout";
    public const string UiMe = HubRoutes.Api + "/ui/me";
    public const string UiRoom = HubRoutes.Api + "/ui/workspaces/{workspace}/room";
    public const string UiStream = HubRoutes.Api + "/ui/workspaces/{workspace}/stream";
    public const string UiMessages = HubRoutes.Api + "/ui/workspaces/{workspace}/messages";
    public const string UiParticipants = HubRoutes.Api + "/ui/workspaces/{workspace}/participants";
    public const string UiThread = HubRoutes.Api + "/ui/workspaces/{workspace}/threads/{threadId}";
}
