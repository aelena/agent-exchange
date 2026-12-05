namespace AgentExchange.Contracts;

// M4b — work model: epics, dependencies, work_next, work_complete, coordinator, decision log (ADR-0007).

/// <summary>Computed state of a work item (never stored; derived from sources, completion, claims and dependencies).</summary>
public static class WorkStates
{
    public const string Epic = "epic";
    public const string Done = "done";
    public const string InProgress = "in_progress";
    public const string Blocked = "blocked";
    public const string Ready = "ready";

    /// <summary>Completed by an agent in a supervised context, waiting for a human to approve (ADR-0008). Not done.</summary>
    public const string Review = "review";

    /// <summary>
    /// Parked by its agent until a human answers (ADR-0009). Still that agent's, not offered to anyone else, not done.
    /// </summary>
    public const string Waiting = "waiting";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Epic, Done, InProgress, Blocked, Ready, Review, Waiting };
}

/// <summary>Jira's status categories (<c>status.statusCategory.key</c>).</summary>
public static class StatusCategories
{
    public const string ToDo = "new";
    public const string InProgress = "indeterminate";
    public const string Done = "done";
}

/// <summary>Claim scopes with a meaning in the work model; <c>work</c> (the default) marks an item in progress.</summary>
public static class ClaimScopes
{
    public const string Work = "work";
}

/// <summary>Built-in participants that are neither agents nor humans.</summary>
public static class SystemAgents
{
    /// <summary>Posts "this is ready for you" and "the epic is complete" notices (ADR-0007). <c>fromKind: system</c>.</summary>
    public const string Coordinator = "hub/coordinator";
}

/// <summary>
/// The plan view of a work item. <see cref="DependsOn"/> is the union of Jira "is blocked by" links and the
/// scratchpad's "Depends on"; <see cref="Roles"/> and <see cref="AssignedAgentId"/> come from the scratchpad first,
/// then Jira labels (<c>role-…</c>). <see cref="BlockedBy"/> lists dependencies that are not done (or unknown).
/// <see cref="PlanSources"/> names the sources that contributed (<c>jira</c>, <c>scratchpad</c>).
/// <see cref="Supervision"/> is the effective level (ADR-0008); the review fields describe a completion waiting for, or
/// returned by, a human. <see cref="AssignedAgentId"/> is the agent a rejected item went back to, when there is one.
/// The parked fields describe a <c>waiting</c> item: who parked it, on whom it waits and why (ADR-0009).
/// </summary>
public sealed record WorkPlanDto(
    string State,
    string? EpicKey,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string> BlockedBy,
    IReadOnlyList<string> Roles,
    string? AssignedAgentId,
    int? Rank,
    string? StatusCategory,
    IReadOnlyList<string> PlanSources,
    DateTimeOffset? CompletedAt = null,
    string? CompletedBy = null,
    Guid? CompletionMessageId = null,
    string? Supervision = null,
    DateTimeOffset? ReviewRequestedAt = null,
    string? ReviewRequestedBy = null,
    string? ReviewedBy = null,
    string? ReviewNote = null,
    DateTimeOffset? ParkedAt = null,
    string? ParkedBy = null,
    string? WaitingOn = null,
    string? WaitingReason = null);

/// <summary>Progress of an epic over its children. <see cref="Cycles"/> lists dependency cycles found among them.</summary>
public sealed record EpicProgress(
    string EpicKey,
    string Title,
    int Total,
    int Done,
    int InProgress,
    int Blocked,
    int Ready,
    bool Complete,
    IReadOnlyList<string> Cycles,
    int Review = 0,
    int Waiting = 0);

public sealed record EpicDto(EpicProgress Progress, IReadOnlyList<WorkItemDto> Items);

/// <summary><c>work_next</c>: optionally restricted to an epic; with <see cref="Claim"/> the chosen item is claimed atomically.</summary>
public sealed record WorkNextRequest(string? Epic = null, bool Claim = false, int TtlSeconds = 3600);

/// <summary>Why an item that concerns the caller is not offered (blocked, claimed by someone, assigned elsewhere).</summary>
public sealed record WorkWaiting(string Key, string Title, string State, string Reason);

/// <summary>
/// The chosen item (null when nothing is ready for the caller), its claim when one was requested, the next few
/// ready keys, what is waiting and why, and a one-line explanation. <c>Supervision</c> is the item's effective level,
/// or the workspace's when no item is returned.
/// </summary>
public sealed record WorkNextResponse(
    WorkItemDto? Item,
    ClaimDto? Claim,
    IReadOnlyList<string> AlsoReady,
    IReadOnlyList<WorkWaiting> Waiting,
    string Summary,
    EpicProgress? Epic = null,
    string? Supervision = null);

/// <summary><c>work_complete</c>: proves ownership with the claim's fencing token; evidence = commits, tests, paths.</summary>
public sealed record WorkCompleteRequest(Guid ClaimId, long FencingToken, string Summary, IReadOnlyList<string>? Evidence = null);

public sealed record WorkCompleteResponse(
    WorkItemDto Item,
    Guid ResultMessageId,
    Guid ThreadId,
    IReadOnlyList<string> Unblocked,
    EpicProgress? Epic,
    bool Replayed = false,
    bool InReview = false);

/// <summary>A recorded agreement: every <c>decision</c> message, with where it was made and who took part.</summary>
public sealed record DecisionDto(
    Guid DecisionId,
    string Workspace,
    string? WorkItemKey,
    Guid ThreadId,
    Guid MessageId,
    string Subject,
    string Text,
    string DecidedBy,
    IReadOnlyList<string> With,
    DateTimeOffset CreatedAt);

public sealed record DecisionLogResponse(IReadOnlyList<DecisionDto> Decisions);

/// <summary>
/// The chat room's work panel: every epic with its items, the latest decisions, the workspace's supervision level and
/// the scratchpad changes waiting for a human (ADR-0008), and the unattended runs (ADR-0009).
/// </summary>
public sealed record WorkBoard(
    IReadOnlyList<EpicDto> Epics,
    IReadOnlyList<DecisionDto> Decisions,
    SupervisionDto? Supervision = null,
    IReadOnlyList<ScratchpadChangeDto>? PendingChanges = null,
    IReadOnlyList<RunDto>? Runs = null);

public static class M4bRoutes
{
    public const string WorkNext = HubRoutes.Api + "/workspaces/{workspace}/work-next";
    public const string WorkComplete = HubRoutes.Api + "/workspaces/{workspace}/work-items/{key}/complete";
    public const string Epic = HubRoutes.Api + "/workspaces/{workspace}/epics/{key}";
    public const string Decisions = HubRoutes.Api + "/workspaces/{workspace}/decisions";

    /// <summary>Chat room (cookie-authenticated): <see cref="WorkBoard"/>.</summary>
    public const string UiBoard = HubRoutes.Api + "/ui/workspaces/{workspace}/board";

    public const string LocalWorkNext = LocalRoutes.Prefix + "/work-next";
    public const string LocalWorkComplete = LocalRoutes.Prefix + "/work-items/{key}/complete";
    public const string LocalEpic = LocalRoutes.Prefix + "/epics/{key}";
    public const string LocalDecisions = LocalRoutes.Prefix + "/decisions";

    /// <summary>Most decisions one <c>decision_log</c> call returns.</summary>
    public const int MaxDecisions = 100;
}
