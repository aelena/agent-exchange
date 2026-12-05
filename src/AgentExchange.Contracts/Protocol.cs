using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentExchange.Contracts;

/// <summary>Wire-level constants shared by Hub, Node, Bridge and Simulator.</summary>
public static class AexProtocol
{
    public const string Version = "1";

    /// <summary>SignalR endpoint every Node connects to (outbound).</summary>
    public const string NodesHubPath = "/hubs/nodes";

    public const string NodeTokenPrefix = "aexn_";
    public const string DelegationTokenPrefix = "aexd_";
    public const string GrantPrefix = "aexg_";
    public const string LocalTokenPrefix = "aexl_";

    /// <summary>Default maximum message body size (spec §9: 32 KiB).</summary>
    public const int MaxBodyBytes = 32 * 1024;
    public const int MaxSubjectLength = 300;

    /// <summary>JSON options used on every wire: camelCase, string enums, no nulls.</summary>
    public static readonly JsonSerializerOptions Json = CreateJsonOptions();

    public static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        return options;
    }
}

public static class AexHeaders
{
    /// <summary>Server-minted session delegation, sent by a Node alongside its own bearer token.</summary>
    public const string Delegation = "X-AEX-Delegation";

    /// <summary>Client-chosen idempotency key for commands (send, reply, claim).</summary>
    public const string IdempotencyKey = "Idempotency-Key";

    public const string CorrelationId = "X-Correlation-Id";

    /// <summary>Why a bridge made a read (e.g. <c>session-snapshot</c> at startup); informational only.</summary>
    public const string Purpose = "X-AEX-Purpose";

    public const string SessionSnapshotPurpose = "session-snapshot";

    /// <summary>A Claude Code hook asking the Node what is pending (ADR-0006); the agent itself did not look.</summary>
    public const string HookPeekPurpose = "hook-peek";
}

/// <summary>Stable machine-readable error codes carried in RFC 9457 problem details (<c>code</c> extension).</summary>
public static class ErrorCodes
{
    public const string Unauthenticated = "unauthenticated";
    public const string NodeMismatch = "node_mismatch";
    public const string NodeNotEnrolled = "node_not_enrolled";
    public const string AlreadyEnrolled = "already_enrolled";
    public const string AgentNotHosted = "agent_not_hosted";
    public const string DelegationRequired = "delegation_required";
    public const string DelegationInvalid = "delegation_invalid";
    public const string SessionExpired = "session_expired";
    public const string WorkspaceForbidden = "workspace_forbidden";
    public const string NotFound = "not_found";
    public const string NotRecipient = "not_recipient";
    public const string NotParticipant = "not_participant";
    public const string ValidationFailed = "validation_failed";
    public const string BodyTooLarge = "body_too_large";
    public const string IdempotencyKeyRequired = "idempotency_key_required";
    public const string IdempotencyConflict = "idempotency_conflict";
    public const string ClaimConflict = "claim_conflict";
    public const string StaleFencingToken = "stale_fencing_token";
    public const string ClaimNotOwned = "claim_not_owned";
    public const string ClaimExpired = "claim_expired";
    public const string NotSupportedYet = "not_supported_yet";
    public const string HubUnavailable = "hub_unavailable";

    /// <summary>The Hub cannot reach or use PostgreSQL (503, retryable; nothing was saved).</summary>
    public const string DatabaseUnavailable = "database_unavailable";

    /// <summary>PostgreSQL cancelled the statement (deadlock, serialization, lock timeout): retry (503).</summary>
    public const string DatabaseBusy = "database_busy";

    /// <summary>A unique or foreign-key constraint, or a concurrency check, refused the change (409).</summary>
    public const string DatabaseConflict = "database_conflict";

    /// <summary>Any other database failure (500); the detail names the cause, report it with the correlation id.</summary>
    public const string DatabaseError = "database_error";

    /// <summary>An unexpected Hub failure (500); the detail names the exception, report it with the correlation id.</summary>
    public const string InternalError = "internal_error";

    /// <summary>The local Node API is unreachable from the MCP bridge (bridge-side, never sent by a server).</summary>
    public const string NodeUnavailable = "node_unavailable";
    public const string GrantInvalid = "grant_invalid";
    public const string LocalTokenInvalid = "local_token_invalid";
    public const string OriginRejected = "origin_rejected";
    public const string RateLimited = "rate_limited";
}

/// <summary>Event types in the durable Hub event feed (ADR-0003).</summary>
public static class EventTypes
{
    public const string MessageDelivered = "message.delivered";
    public const string MessageRead = "message.read";
    public const string MessageAcked = "message.acked";

    /// <summary>A reaction was added or taken back (refId = the message, target = its sender).</summary>
    public const string MessageReacted = "message.reacted";
    public const string ClaimAcquired = "claim.acquired";
    public const string ClaimRenewed = "claim.renewed";
    public const string ClaimReleased = "claim.released";
    public const string ClaimExpired = "claim.expired";
    public const string NodeConfigChanged = "node.config_changed";
    public const string WorkspaceContextChanged = "workspace.context_changed";
    public const string WorkCompleted = "work.completed";
    public const string WorkReady = "work.ready";
    public const string DecisionRecorded = "decision.recorded";
    public const string SupervisionChanged = "supervision.changed";
    public const string WorkReviewRequested = "work.review_requested";
    public const string WorkReviewed = "work.reviewed";
    public const string ScratchpadChanged = "scratchpad.changed";
    public const string WorkParked = "work.parked";
    public const string WorkResumed = "work.resumed";
    public const string RunStarted = "run.started";

    /// <summary>A human pressed Stop; the run's Node tells its runner (ADR-0009).</summary>
    public const string RunStopRequested = "run.stop_requested";
    public const string RunStopped = "run.stopped";
}

/// <summary>Message intent, so agents can react without parsing prose.</summary>
public static class MessageTypes
{
    public const string Information = "information";
    public const string Question = "question";
    public const string Answer = "answer";
    public const string Proposal = "proposal";
    public const string Decision = "decision";
    public const string ActionRequest = "action_request";
    public const string Handoff = "handoff";
    public const string Result = "result";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Information, Question, Answer, Proposal, Decision, ActionRequest, Handoff, Result,
    };

    /// <summary>Types that ask the recipients for a reply; unanswered ones are open loops.</summary>
    public static readonly IReadOnlySet<string> ExpectingReply = new HashSet<string>(StringComparer.Ordinal)
    {
        Question, Proposal, ActionRequest,
    };

    /// <summary>What each type means; shown to agents in tool descriptions.</summary>
    public static readonly IReadOnlyDictionary<string, string> Meanings = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Information] = "FYI, no reply needed",
        [Question] = "asks for an answer",
        [Answer] = "answers a question; may still leave points open",
        [Proposal] = "suggests something that needs the other side's agreement",
        [Decision] = "records something both sides agreed (or a human decided); do not use it for your own unconfirmed choices",
        [ActionRequest] = "asks the recipient to do something",
        [Handoff] = "transfers responsibility for work, with evidence",
        [Result] = "reports finished work, with evidence",
    };
}

/// <summary>Stable MCP tool names (spec §7).</summary>
public static class McpToolNames
{
    public const string AgentWhoami = "agent_whoami";
    public const string AgentList = "agent_list";
    public const string MessageSend = "message_send";
    public const string MessageInbox = "message_inbox";
    public const string MessageThread = "message_thread";
    public const string MessageReply = "message_reply";
    public const string MessageMarkRead = "message_mark_read";
    public const string MessageAck = "message_ack";
    public const string WorkList = "work_list";
    public const string WorkClaim = "work_claim";
    public const string WorkRenew = "work_renew";
    public const string WorkRelease = "work_release";
    public const string WorkGetContext = "work_get_context";
    public const string MessageOpenLoops = "message_open_loops";
    public const string MessageCatchUp = "message_catch_up";
    public const string WorkspaceInfo = "workspace_info";
    public const string WorkspaceScratchpad = "workspace_scratchpad";
    public const string WorkNext = "work_next";
    public const string WorkComplete = "work_complete";
    public const string DecisionLog = "decision_log";
    public const string ScratchpadUpdate = "scratchpad_update";
    public const string WorkPark = "work_park";
    public const string JiraComment = "jira_comment";
}
