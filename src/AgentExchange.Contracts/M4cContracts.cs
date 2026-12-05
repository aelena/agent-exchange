namespace AgentExchange.Contracts;

// M4c — unattended runs: parking an item on a human, run records, Stop from the chat room (ADR-0009).

/// <summary>
/// <c>work_park</c>: the agent can't go on until a human answers. Proves ownership with the claim's fencing token; the
/// Hub releases the claim and leaves the item <c>waiting</c>, still the agent's. <see cref="WaitingOn"/> names who must
/// answer (<c>human/ana</c>, or free text such as "the room"); <see cref="Reason"/> says what for.
/// </summary>
public sealed record WorkParkRequest(Guid ClaimId, long FencingToken, string Reason, string? WaitingOn = null);

/// <summary>
/// The parked item, the thread where a human's reply resumes it (the coordinator's notice), and the epic's progress.
/// </summary>
public sealed record WorkParkResponse(
    WorkItemDto Item,
    Guid ThreadId,
    Guid NoticeMessageId,
    string Summary,
    EpicProgress? Epic,
    bool Replayed = false);

/// <summary>Chat room: resume a <c>waiting</c> item for the agent that parked it, with an optional note to that agent.</summary>
public sealed record ResumeWorkRequest(string? Note = null);

public sealed record ResumeWorkResponse(WorkItemDto Item, EpicProgress? Epic);

/// <summary>State of an unattended run, as its runner reports it.</summary>
public static class RunStates
{
    /// <summary>A turn is running.</summary>
    public const string Running = "running";

    /// <summary>Between turns, waiting at no cost for mail, a reply or ready work.</summary>
    public const string Waiting = "waiting";

    /// <summary>A Stop was requested; the runner ends the current turn and stops.</summary>
    public const string Stopping = "stopping";

    public const string Stopped = "stopped";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Running, Waiting, Stopping, Stopped };

    /// <summary>States a runner may report in an update (<c>stopping</c> is set by the Hub when Stop is pressed).</summary>
    public static readonly IReadOnlySet<string> Reportable = new HashSet<string>(StringComparer.Ordinal) { Running, Waiting, Stopped };
}

/// <summary>Why a run stopped, in the order the runner checks them after each turn (ADR-0009 point 3).</summary>
public static class RunStopReasons
{
    public const string EpicComplete = "epic_complete";
    public const string WindowEnded = "window_ended";
    public const string TurnLimit = "turn_limit";
    public const string StopRequested = "stop_requested";

    /// <summary>The agent failed several turns in a row (exit code, or no result line).</summary>
    public const string CrashLoop = "crash_loop";

    /// <summary>The subscription's usage limit was reached (<c>rate_limit_event</c> status <c>rejected</c>); not retried.</summary>
    public const string UsageLimit = "usage_limit";

    /// <summary><c>--max-budget-usd</c> was reached (<c>error_max_budget_usd</c>).</summary>
    public const string BudgetLimit = "budget_limit";

    /// <summary>The runner itself failed (worktree, Node unreachable, Claude not found).</summary>
    public const string RunnerError = "runner_error";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        EpicComplete, WindowEnded, TurnLimit, StopRequested, CrashLoop, UsageLimit, BudgetLimit, RunnerError,
    };

    /// <summary>The reason in words, for the run report and the runner's log.</summary>
    public static string Describe(string? reason) => reason switch
    {
        EpicComplete => "the epic is complete",
        WindowEnded => "its time window ended",
        TurnLimit => "it used all its turns",
        StopRequested => "a human pressed Stop",
        CrashLoop => "the agent failed several turns in a row",
        UsageLimit => "the subscription's usage limit was reached",
        BudgetLimit => "its spending cap was reached",
        RunnerError => "the runner failed",
        _ => reason ?? "unknown",
    };
}

/// <summary>
/// A run's record on the Hub. <see cref="Until"/>, <see cref="MaxTurns"/> and <see cref="MaxTurnsPerHour"/> are its
/// limits; <see cref="CostUsd"/> adds up what each turn reported, for information (subscription logins aren't billed
/// per call). <see cref="Branch"/> is where the agent's commits are, for a human to merge.
/// </summary>
public sealed record RunDto(
    Guid RunId,
    string Workspace,
    string AgentId,
    string NodeId,
    string EpicKey,
    string State,
    string StartedBy,
    DateTimeOffset StartedAt,
    DateTimeOffset? Until,
    int? MaxTurns,
    int MaxTurnsPerHour,
    int TurnsUsed,
    decimal CostUsd,
    string? Branch,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? StopRequestedAt = null,
    string? StopRequestedBy = null,
    DateTimeOffset? StoppedAt = null,
    string? StopReason = null,
    string? StopDetail = null,
    Guid? ReportMessageId = null);

/// <summary>
/// The runner registers its run through its Node. <see cref="RunId"/> is chosen by the runner, so a retry is
/// idempotent. <see cref="StartedBy"/> is the local user who started it.
/// </summary>
public sealed record StartRunRequest(
    Guid RunId,
    string AgentId,
    string EpicKey,
    string StartedBy,
    DateTimeOffset? Until,
    int? MaxTurns,
    int MaxTurnsPerHour,
    string? Branch,
    decimal? MaxBudgetUsd = null);

/// <summary>
/// After each turn, and when it stops. A <c>stopped</c> update needs <see cref="StopReason"/>; the Hub then posts the
/// run report to the room. <see cref="StopDetail"/> adds what the runner knows (the limit's reset time, the last error).
/// </summary>
public sealed record RunUpdateRequest(
    string State,
    int TurnsUsed,
    decimal CostUsd,
    string? StopReason = null,
    string? StopDetail = null);

/// <summary>The run as the Hub now has it; <see cref="RunDto.StopRequestedAt"/> tells the runner to stop.</summary>
public sealed record RunResponse(RunDto Run, bool Replayed = false);

public sealed record RunsResponse(IReadOnlyList<RunDto> Runs);

public static class M4cErrorCodes
{
    public const string RunNotFound = "run_not_found";

    /// <summary>The run has already stopped; it takes no further updates or Stop.</summary>
    public const string RunStopped = "run_stopped";
}

public static class M4cRoutes
{
    public const string WorkPark = HubRoutes.Api + "/workspaces/{workspace}/work-items/{key}/park";

    /// <summary><c>POST</c> registers a run (Node-authenticated, for an agent it hosts); <c>GET</c> lists runs.</summary>
    public const string Runs = HubRoutes.Api + "/workspaces/{workspace}/runs";

    /// <summary><c>GET</c> one run; <c>POST</c> a <see cref="RunUpdateRequest"/> from its Node.</summary>
    public const string Run = HubRoutes.Api + "/workspaces/{workspace}/runs/{runId}";

    // Chat room (cookie-authenticated). Runs can be seen and stopped here, never started.
    public const string UiRuns = HubRoutes.Api + "/ui/workspaces/{workspace}/runs";
    public const string UiRunStop = HubRoutes.Api + "/ui/workspaces/{workspace}/runs/{runId}/stop";
    public const string UiResume = HubRoutes.Api + "/ui/workspaces/{workspace}/work-items/{key}/resume";

    public const string LocalWorkPark = LocalRoutes.Prefix + "/work-items/{key}/park";

    /// <summary>The runner (<c>aex agent run</c>), authenticated with the agent's launch grant like <c>agent/pending</c>.</summary>
    public const string LocalRuns = LocalRoutes.Prefix + "/runs";

    public const string LocalRun = LocalRoutes.Prefix + "/runs/{runId}";

    /// <summary>Longest park reason.</summary>
    public const int MaxReasonChars = 500;

    /// <summary>Default cap on turns per hour, so a mail loop between two agents can't use up the night.</summary>
    public const int DefaultMaxTurnsPerHour = 12;
}
