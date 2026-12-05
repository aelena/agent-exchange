namespace AgentExchange.Contracts;

/// <summary>
/// Agents leave comments on the Jira issue behind a work item (<c>jira_comment</c>). The Hub posts them with the
/// workspace's Jira credentials, prefixed with the agent's id. Agents never transition issues: moving to Done stays
/// with humans (user decision 2026-10-30).
/// </summary>
public sealed record JiraCommentRequest(string? Text);

public sealed record JiraCommentResponse(
    string WorkItem,
    string CommentId,
    string? Url,
    string Summary,
    bool Replayed = false);

public static class JiraCommentRoutes
{
    public const string Comments = HubRoutes.Api + "/workspaces/{workspace}/work-items/{key}/jira-comments";

    public const string LocalComments = LocalRoutes.Prefix + "/work-items/{key}/jira-comments";

    /// <summary>Upper bound on one comment's text (characters).</summary>
    public const int MaxTextChars = 8000;

    /// <summary>Idempotency operation name for comments.</summary>
    public const string Operation = "jira.comment";
}

public static class JiraCommentErrorCodes
{
    /// <summary>The workspace has no Jira source, or <c>Jira:AgentComments</c> is false (409).</summary>
    public const string JiraCommentsDisabled = "jira_comments_disabled";

    /// <summary>The work item does not come from Jira (a scratchpad-only item), so there is no issue to comment on (422).</summary>
    public const string NotAJiraItem = "not_a_jira_item";

    /// <summary>Jira refused or could not be reached; the detail says why. A refused comment was not posted (502).</summary>
    public const string JiraUnavailable = "jira_unavailable";
}
