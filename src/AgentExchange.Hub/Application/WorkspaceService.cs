using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Context;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>Read-only workspace views for agents: the agent directory, work items and bounded work context.</summary>
public sealed class WorkspaceService(HubDbContext db, TimeProvider clock, WorkspaceContextService context, WorkPlanService plans)
{
    public const int RecentThreadLimit = 10;

    /// <summary>All runtime agents; <c>hasActiveSession</c> = any non-ended session whose presence lease is live.</summary>
    public async Task<IReadOnlyList<AgentDto>> ListAgentsAsync(SessionContext ctx, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var agents = await db.RuntimeAgents.AsNoTracking()
            .Where(a => a.WorkspaceId == ctx.WorkspaceId)
            .OrderBy(a => a.AgentId)
            .Select(a => new
            {
                a.AgentId,
                Owner = a.Owner!.Handle,
                a.Kind,
                a.Roles,
                a.Capabilities,
                a.DisplayName,
                Live = db.AgentSessions.Any(s => s.RuntimeAgentId == a.Id
                    && (s.Status == SessionStatuses.Active || s.Status == SessionStatuses.Disconnected)
                    && s.EndedAt == null
                    && s.LeaseUntil > now
                    && s.ExpiresAt > now),
            })
            .ToListAsync(ct);

        return agents
            .Select(a => new AgentDto(ctx.WorkspaceSlug, a.AgentId, a.Owner, a.Kind, a.Roles, a.Capabilities, a.DisplayName, a.Live))
            .ToList();
    }

    /// <summary>Work items with their plan (ADR-0007) and currently active (unexpired) claims.</summary>
    public Task<IReadOnlyList<WorkItemDto>> ListWorkItemsAsync(SessionContext ctx, CancellationToken ct) => plans.ListAsync(ctx, null, null, ct);

    /// <summary>
    /// The item plus up to <see cref="RecentThreadLimit"/> most recent linked threads the caller participates in
    /// (thread subjects are participant-only data, consistent with <c>not_participant</c>).
    /// </summary>
    public async Task<WorkContextDto> GetWorkContextAsync(SessionContext ctx, string key, CancellationToken ct)
    {
        var plan = await plans.PlanAsync(ctx, ct);
        if (!plan.TryGetValue(key, out var planned))
        {
            throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Work item '{key}' not found.");
        }

        var item = planned.Item;
        var claims = await plans.ActiveClaimsAsync(ctx, ct);

        var threads = await db.Threads.AsNoTracking()
            .Where(t => t.WorkspaceId == ctx.WorkspaceId && t.WorkItemKey == key
                && db.ThreadParticipants.Any(p => p.ThreadId == t.Id && p.RuntimeAgentId == ctx.AgentPk))
            .OrderByDescending(t => t.LastMessageAt)
            .Take(RecentThreadLimit)
            .Select(t => new ThreadSummary(t.Id, t.Subject, t.MessageCount, t.LastMessageAt))
            .ToListAsync(ct);

        var freshness = item.Source == WorkItemSources.Jira ? await context.GetJiraInfoAsync(db, ctx.WorkspaceId, ctx.WorkspaceSlug, ct) : null;
        var decisions = await plans.DecisionsAsync(ctx, key, RecentThreadLimit, ct);
        return new WorkContextDto(WorkPlanService.ToDto(ctx, planned, claims), threads, item.Source, clock.GetUtcNow(), freshness, decisions.Decisions);
    }
}
