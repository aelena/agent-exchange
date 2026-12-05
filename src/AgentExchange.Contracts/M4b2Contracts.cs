namespace AgentExchange.Contracts;

// M4b.2 — supervision levels, review, scratchpad writes, the keep-working nudge (ADR-0008).

/// <summary>How much agents decide on their own. The stricter of the workspace's and the item's own level applies.</summary>
public static class SupervisionLevels
{
    /// <summary>Agents ask a human first; completions wait in <c>review</c>, scratchpad changes wait for approval.</summary>
    public const string Supervised = "supervised";

    /// <summary>Agents decide, record it and continue; completions are done at once, scratchpad changes apply at once.</summary>
    public const string Autonomous = "autonomous";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { Supervised, Autonomous };

    /// <summary>Normalised level, or null for an empty or unknown value.</summary>
    public static string? Parse(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        Supervised or "supervise" or "ask" or "ask first" => Supervised,
        Autonomous or "auto" or "decide" => Autonomous,
        _ => null,
    };

    /// <summary>The strictest of the workspace's level and an item's own levels (unset ones ignored).</summary>
    public static string Strictest(string workspace, params string?[] levels) =>
        workspace == Supervised || levels.Any(l => l == Supervised) ? Supervised : Autonomous;
}

/// <summary>Jira labels that set an item's level (ADR-0008).</summary>
public static class SupervisionLabels
{
    public const string Supervised = "aex-supervised";
    public const string Autonomous = "aex-autonomous";
}

/// <summary>The workspace's level, and who last changed it (null when it comes from the Hub settings).</summary>
public sealed record SupervisionDto(string Workspace, string Level, DateTimeOffset? ChangedAt, string? ChangedBy);

/// <summary>Chat room: set the workspace's level.</summary>
public sealed record SetSupervisionRequest(string Level);

/// <summary>Chat room: approve or reject an item in <c>review</c>, or a pending scratchpad change.</summary>
public sealed record ReviewDecisionRequest(bool Approve, string? Note = null);

public sealed record ReviewDecisionResponse(WorkItemDto Item, IReadOnlyList<string> Unblocked, EpicProgress? Epic);

/// <summary>The only ways an agent may change the scratchpad (ADR-0008 §5): insert lines or tick one open question.</summary>
public static class ScratchpadOps
{
    /// <summary>Append a dated line to the Decisions section.</summary>
    public const string AddDecision = "add_decision";

    /// <summary>Tick one open question (<c>- [ ]</c> → <c>- [x]</c>) whose text still matches, and note how it was settled.</summary>
    public const string ResolveQuestion = "resolve_question";

    /// <summary>Append a line to the Agent notes section (created at the end of the page when missing).</summary>
    public const string AddNote = "add_note";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { AddDecision, ResolveQuestion, AddNote };
}

public static class ScratchpadChangeStatuses
{
    public const string Pending = "pending";
    public const string Applied = "applied";
    public const string Rejected = "rejected";
    public const string Failed = "failed";
}

/// <summary>
/// <c>scratchpad_update</c>. <see cref="Text"/> is the line to add (or, for <c>resolve_question</c>, how it was settled);
/// <see cref="Question"/> is the open question's text exactly as on the page, without the <c>- [ ]</c>.
/// </summary>
public sealed record ScratchpadUpdateRequest(
    string Op,
    string Text,
    string? WorkItem = null,
    string? Question = null,
    Guid? DecisionMessageId = null);

public sealed record ScratchpadChangeDto(
    Guid ChangeId,
    string Workspace,
    string Op,
    string Text,
    string? WorkItemKey,
    string? Question,
    Guid? DecisionMessageId,
    string RequestedBy,
    string Supervision,
    string Status,
    DateTimeOffset CreatedAt,
    string? DecidedBy = null,
    DateTimeOffset? DecidedAt = null,
    string? Note = null,
    string? Error = null,
    string? PageVersion = null,
    Guid? NoticeMessageId = null);

public sealed record ScratchpadUpdateResponse(ScratchpadChangeDto Change, string Summary, bool Replayed = false);

public sealed record ScratchpadChangesResponse(IReadOnlyList<ScratchpadChangeDto> Changes);

/// <summary>An item ready for the agent in an epic it is working (ADR-0008 §7).</summary>
public sealed record ReadyWork(string Key, string Title, string? EpicKey, string Supervision);

/// <summary>
/// What the hooks need to keep an agent working: the workspace level, the item it holds (if any), and the items
/// ready for it in the epics it joined with <c>work_next</c>.
/// </summary>
public sealed record WorkDigest(string Workspace, string AgentId, string Supervision, string? Holding, IReadOnlyList<ReadyWork> Ready, IReadOnlyList<string> Epics);

public static class M4b2ErrorCodes
{
    /// <summary>The page changed so that the operation no longer applies cleanly (the target line is gone or edited).</summary>
    public const string ScratchpadConflict = "scratchpad_conflict";

    /// <summary>The scratchpad of this workspace can't be written (off, no working copy for the fake, or Confluence refused).</summary>
    public const string ScratchpadReadOnly = "scratchpad_read_only";

    /// <summary>The item is not in <c>review</c>, or the change is not pending.</summary>
    public const string NotPending = "not_pending";
}

public static class M4b2Routes
{
    public const string ScratchpadChanges = HubRoutes.Api + "/workspaces/{workspace}/scratchpad/changes";
    public const string WorkDigest = HubRoutes.Api + "/workspaces/{workspace}/work-digest";

    // Chat room (cookie-authenticated).
    public const string UiSupervision = HubRoutes.Api + "/ui/workspaces/{workspace}/supervision";
    public const string UiReview = HubRoutes.Api + "/ui/workspaces/{workspace}/work-items/{key}/review";
    public const string UiScratchpadChange = HubRoutes.Api + "/ui/workspaces/{workspace}/scratchpad/changes/{changeId}";

    public const string LocalScratchpadChanges = LocalRoutes.Prefix + "/scratchpad/changes";

    /// <summary>Longest line an agent may add to the scratchpad.</summary>
    public const int MaxLineChars = 500;

    /// <summary>Longest reviewer note.</summary>
    public const int MaxNoteChars = 1000;
}
