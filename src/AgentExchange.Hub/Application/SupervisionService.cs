using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Context;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Application;

/// <summary>
/// The workspace's supervision level (ADR-0008): set from the chat room, else <c>Workspaces:{slug}:Supervision</c>,
/// else <see cref="SupervisionLevels.Supervised"/>. A change is audited, appended as <c>supervision.changed</c> and
/// announced to every agent by <c>hub/coordinator</c>.
/// </summary>
public sealed class SupervisionService(
    HubDbContext db,
    CommandRunner runner,
    EventStore events,
    AuditLog audit,
    Coordinator coordinator,
    HubActivity activity,
    IOptionsMonitor<WorkspaceContextOptions> options,
    TimeProvider clock)
{
    /// <summary>The level from the Hub settings, when the chat room never set one.</summary>
    public string Configured(string slug) =>
        SupervisionLevels.Parse(options.CurrentValue.For(slug).Supervision) ?? SupervisionLevels.Supervised;

    public async Task<string> LevelAsync(Guid workspaceId, string slug, CancellationToken ct) =>
        (await GetAsync(workspaceId, slug, ct)).Level;

    public async Task<SupervisionDto> GetAsync(Guid workspaceId, string slug, CancellationToken ct)
    {
        var ws = await db.Workspaces.AsNoTracking().Where(w => w.Id == workspaceId)
            .Select(w => new { w.Supervision, w.SupervisionChangedAt, w.SupervisionChangedBy })
            .SingleAsync(ct);
        return new SupervisionDto(slug, SupervisionLevels.Parse(ws.Supervision) ?? Configured(slug), ws.SupervisionChangedAt, ws.SupervisionChangedBy);
    }

    /// <summary>A human sets the level. Setting the current level again changes nothing and sends no notice.</summary>
    public async Task<SupervisionDto> SetAsync(SessionContext human, SetSupervisionRequest? request, CancellationToken ct)
    {
        var level = SupervisionLevels.Parse(request?.Level)
            ?? throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"Level must be one of: {string.Join(", ", SupervisionLevels.All)}.");

        var current = await GetAsync(human.WorkspaceId, human.WorkspaceSlug, ct);
        if (current.Level == level)
        {
            return current;
        }

        var changed = await runner.RunAsync(async token =>
        {
            var ws = await db.Workspaces.SingleAsync(w => w.Id == human.WorkspaceId, token);
            var now = clock.GetDbNow();
            ws.Supervision = level;
            ws.SupervisionChangedAt = now;
            ws.SupervisionChangedBy = human.AgentId;
            await events.AppendAsync(db, human.WorkspaceId, EventTypes.SupervisionChanged, ct: token);
            db.AuditEvents.Add(audit.Create("supervision.set", AuditOutcomes.Allowed, nodeId: human.NodeId, sessionId: human.SessionId,
                agentId: human.AgentPk, workspaceId: human.WorkspaceId, detail: $"{current.Level} -> {level}"));
            return new SupervisionDto(human.WorkspaceSlug, level, now, human.AgentId);
        }, ct);

        activity.SupervisionChanged(human, current.Level, level);
        await coordinator.NotifySupervisionAsync(human.WorkspaceId, human.WorkspaceSlug, changed, await StillWaitingAsync(human.WorkspaceId, ct), ct);
        return changed;
    }

    /// <summary>Reviews and scratchpad changes that still need a human, in words for the notice.</summary>
    private async Task<List<string>> StillWaitingAsync(Guid workspaceId, CancellationToken ct)
    {
        var reviews = await db.WorkItems.AsNoTracking()
            .Where(i => i.WorkspaceId == workspaceId && i.ReviewRequestedAt != null && i.CompletedAt == null)
            .OrderBy(i => i.Key)
            .Select(i => i.Key)
            .ToListAsync(ct);
        var changes = await db.ScratchpadChanges.AsNoTracking()
            .CountAsync(c => c.WorkspaceId == workspaceId && c.Status == ScratchpadChangeStatuses.Pending, ct);
        var waiting = reviews.Select(key => $"{key} review").ToList();
        if (changes > 0)
        {
            waiting.Add(changes == 1 ? "1 scratchpad change" : $"{changes} scratchpad changes");
        }

        return waiting;
    }
}
