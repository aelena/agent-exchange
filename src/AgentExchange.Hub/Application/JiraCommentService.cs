using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Context;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// An agent's comment on the Jira issue behind a work item. Agents may comment; they never transition issues
/// (moving to Done stays with humans). The Hub posts with the workspace's Jira credentials, which agents never see.
/// </summary>
/// <remarks>
/// The Jira call happens outside any transaction: the command runner holds the global event lock, and a slow Jira
/// must not stall messaging. So it is replay check (short transaction), then Jira, then record (short transaction).
/// Two concurrent first attempts with the same key could both post; a retry after a success replays.
/// </remarks>
public sealed class JiraCommentService(
    HubDbContext db,
    CommandRunner runner,
    IdempotencyStore idempotency,
    WorkspaceContextService context,
    AuditLog audit)
{
    public async Task<JiraCommentResponse> CommentAsync(SessionContext ctx, string workItemKey, JiraCommentRequest? request, string? idempotencyKey, CancellationToken ct)
    {
        var key = CommandValidation.RequireIdempotencyKey(idempotencyKey);
        var text = (request?.Text ?? string.Empty).Trim();
        if (text.Length == 0)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "text is required.");
        }

        if (text.Length > JiraCommentRoutes.MaxTextChars)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"text is {text.Length} characters; a comment may have at most {JiraCommentRoutes.MaxTextChars}. Summarise, or link to the details.");
        }

        var hash = RequestHash.Compute(JiraCommentRoutes.Operation, new { workspace = ctx.WorkspaceSlug, workItemKey, text });
        var replay = await runner.RunAsync(token => idempotency.FindAsync<JiraCommentResponse>(ctx.AgentPk, JiraCommentRoutes.Operation, key, hash, token), ct);
        if (replay is not null)
        {
            return replay with { Replayed = true };
        }

        if (context.JiraCommentsRefusal(ctx.WorkspaceSlug) is { } refusal)
        {
            throw new ProblemException(StatusCodes.Status409Conflict, JiraCommentErrorCodes.JiraCommentsDisabled, refusal);
        }

        var item = await db.WorkItems.AsNoTracking().SingleOrDefaultAsync(w => w.WorkspaceId == ctx.WorkspaceId && w.Key == workItemKey, ct)
            ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Work item '{workItemKey}' not found.");
        if (item.Source != WorkItemSources.Jira)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, JiraCommentErrorCodes.NotAJiraItem,
                $"{item.Key} comes from the {item.Source} source, not Jira, so there is no issue to comment on. Use its message thread instead.");
        }

        TrackerComment comment;
        try
        {
            comment = await context.AddJiraCommentAsync(ctx.WorkspaceSlug, item.Key, ctx.AgentId, text, ct);
        }
        catch (SourceFetchException ex)
        {
            await audit.WriteAsync("jira.comment", AuditOutcomes.Denied, ctx.NodeId, ctx.SessionId, ctx.AgentPk, ctx.WorkspaceId,
                $"{item.Key}: {ex.Message}", ct);
            throw new ProblemException(StatusCodes.Status502BadGateway, JiraCommentErrorCodes.JiraUnavailable,
                $"The comment on {item.Key} failed: {ex.Message}. "
                + (ex.Message.Contains("not retried", StringComparison.Ordinal)
                    ? "Check the issue in Jira before retrying: it may have been posted."
                    : "It was not posted; retry later with the same idempotency key."));
        }

        var response = new JiraCommentResponse(item.Key, comment.Id, comment.Url, $"Commented on {item.Key} in Jira as {ctx.AgentId}.");
        await runner.RunAsync(token =>
        {
            idempotency.Record(ctx.AgentPk, JiraCommentRoutes.Operation, key, hash, response);
            db.AuditEvents.Add(audit.Create("jira.comment", AuditOutcomes.Allowed, ctx.NodeId, ctx.SessionId, ctx.AgentPk, ctx.WorkspaceId,
                $"{item.Key} comment {comment.Id} ({text.Length} chars)"));
            return Task.FromResult(0);
        }, ct);
        return response;
    }
}
