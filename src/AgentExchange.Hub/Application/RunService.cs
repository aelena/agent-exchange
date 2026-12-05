using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Unattended runs (ADR-0009). A runner (<c>aex agent run</c>) registers its run through its Node and reports after each
/// turn; humans see runs on the board and can press Stop. The Hub never starts a run: starting means running code on
/// someone's PC, so only that PC does it.
/// </summary>
public sealed class RunService(
    HubDbContext db,
    CommandRunner runner,
    Coordinator coordinator,
    EventStore events,
    AuditLog audit,
    HubActivity activity,
    TimeProvider clock)
{
    /// <summary>Stopped runs stay on the board this long.</summary>
    public static readonly TimeSpan ShownAfterStop = TimeSpan.FromHours(24);

    public const int MaxRunsShown = 20;
    public const int MaxTurnsPerHourLimit = 120;
    public const int MaxTurnsLimit = 10_000;
    public const int MaxDetailChars = 1000;

    public async Task<RunResponse> StartAsync(SessionContext ctx, StartRunRequest? request, CancellationToken ct)
    {
        if (request is null || request.RunId == Guid.Empty || string.IsNullOrWhiteSpace(request.EpicKey) || string.IsNullOrWhiteSpace(request.StartedBy))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body with runId, agentId, epicKey and startedBy is required.");
        }

        if (!string.Equals(request.AgentId, ctx.AgentId, StringComparison.Ordinal))
        {
            throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.AgentNotHosted,
                $"A run is registered through the session of the agent it runs; this session is {ctx.AgentId}, not {request.AgentId}.");
        }

        var now = clock.GetUtcNow();
        if (request.MaxTurnsPerHour is < 1 or > MaxTurnsPerHourLimit
            || request.MaxTurns is < 1 or > MaxTurnsLimit
            || request.Until is { } until && until <= now
            || request.MaxBudgetUsd is <= 0
            || request.StartedBy.Trim().Length > 150
            || request.Branch is { Length: > 250 })
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"Limits: maxTurnsPerHour 1–{MaxTurnsPerHourLimit}, maxTurns 1–{MaxTurnsLimit}, until in the future, maxBudgetUsd above 0, " +
                "startedBy at most 150 characters, branch at most 250.");
        }

        var epic = request.EpicKey.Trim();
        var epicExists = await db.WorkItems.AsNoTracking()
            .AnyAsync(w => w.WorkspaceId == ctx.WorkspaceId && (w.Key == epic || w.JiraEpicKey == epic || w.PadEpicKey == epic), ct);
        if (!epicExists)
        {
            throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Epic '{epic}' not found.");
        }

        var (run, replayed) = await runner.RunAsync(async token =>
        {
            var existing = await db.Runs.SingleOrDefaultAsync(r => r.Id == request.RunId, token);
            if (existing is not null)
            {
                if (existing.AgentPk != ctx.AgentPk || existing.WorkspaceId != ctx.WorkspaceId)
                {
                    throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.IdempotencyConflict, $"Run '{request.RunId}' already exists for another agent.");
                }

                return (existing, true);
            }

            // One runner per agent. A run left open on this Node is a runner that died: close it. Elsewhere, refuse.
            var open = await db.Runs.Where(r => r.AgentPk == ctx.AgentPk && r.State != RunStates.Stopped).ToListAsync(token);
            if (open.FirstOrDefault(r => r.NodeId != ctx.NodeId) is { } other)
            {
                throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.ValidationFailed,
                    $"{ctx.AgentId} already has run {other.Id} on node {other.NodeId} ({other.State}). Stop it first.");
            }

            foreach (var stale in open)
            {
                stale.State = RunStates.Stopped;
                stale.StoppedAt = now;
                stale.StopReason = RunStopReasons.RunnerError;
                stale.StopDetail = $"superseded by run {request.RunId} on the same node (its runner had stopped reporting)";
                stale.UpdatedAt = now;
                await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.RunStopped, targetAgentId: ctx.AgentPk, refId: stale.Id, ct: token);
            }

            var created = new AgentRun
            {
                Id = request.RunId,
                WorkspaceId = ctx.WorkspaceId,
                AgentPk = ctx.AgentPk,
                AgentId = ctx.AgentId,
                NodeId = ctx.NodeId,
                EpicKey = epic,
                State = RunStates.Waiting,
                StartedBy = request.StartedBy.Trim(),
                StartedAt = now,
                // Postgres stores UTC only; runners send their local time.
                Until = request.Until?.ToUniversalTime(),
                MaxTurns = request.MaxTurns,
                MaxTurnsPerHour = request.MaxTurnsPerHour,
                MaxBudgetUsd = request.MaxBudgetUsd,
                Branch = string.IsNullOrWhiteSpace(request.Branch) ? null : request.Branch.Trim(),
                UpdatedAt = now,
            };
            db.Runs.Add(created);
            await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.RunStarted, targetAgentId: ctx.AgentPk, refId: created.Id, ct: token);
            db.AuditEvents.Add(audit.Create("run.start", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"run={created.Id} epic={epic} by={created.StartedBy}"));
            return (created, false);
        }, ct);

        if (!replayed)
        {
            await coordinator.NotifyRunStartedAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, run, ct);
        }

        var dto = ToDto(ctx.WorkspaceSlug, run);
        activity.Run(ctx, replayed ? "registered again" : "started", dto);
        return new RunResponse(dto, replayed);
    }

    /// <summary>The runner reports after each turn, and when it stops. A pending Stop shows as <c>stopping</c>.</summary>
    public async Task<RunResponse> UpdateAsync(SessionContext ctx, Guid runId, RunUpdateRequest? request, CancellationToken ct)
    {
        if (request is null || !RunStates.Reportable.Contains(request.State) || request.TurnsUsed < 0 || request.CostUsd < 0)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"Request body with state ({string.Join(", ", RunStates.Reportable)}), turnsUsed and costUsd (not negative) is required.");
        }

        var stopping = request.State == RunStates.Stopped;
        if (stopping && (request.StopReason is null || !RunStopReasons.All.Contains(request.StopReason)))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"A stopped run needs stopReason: one of {string.Join(", ", RunStopReasons.All)}.");
        }

        var detail = string.IsNullOrWhiteSpace(request.StopDetail) ? null : request.StopDetail.Trim();
        if (detail is { Length: > MaxDetailChars })
        {
            detail = detail[..MaxDetailChars];
        }

        var (run, stoppedNow, replayed) = await runner.RunAsync(async token =>
        {
            var run = await OwnRunAsync(ctx, runId, token);
            if (run.State == RunStates.Stopped)
            {
                return stopping ? (run, false, true) : throw Stopped(run);
            }

            var now = clock.GetUtcNow();
            run.TurnsUsed = request.TurnsUsed;
            run.CostUsd = request.CostUsd;
            run.UpdatedAt = now;
            if (stopping)
            {
                run.State = RunStates.Stopped;
                run.StoppedAt = now;
                run.StopReason = request.StopReason;
                run.StopDetail = detail;
                await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.RunStopped, targetAgentId: ctx.AgentPk, refId: run.Id, ct: token);
                db.AuditEvents.Add(audit.Create("run.stop", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                    agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"run={run.Id} reason={run.StopReason} turns={run.TurnsUsed}"));
            }
            else
            {
                run.State = run.StopRequestedAt is null ? request.State : RunStates.Stopping;
            }

            return (run, stopping, false);
        }, ct);

        if (stoppedNow)
        {
            var report = await coordinator.PostRunReportAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, run, ct);
            if (report is { } reportId)
            {
                await db.Runs.Where(r => r.Id == run.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.ReportMessageId, reportId), ct);
                run.ReportMessageId = reportId;
            }
        }

        var dto = ToDto(ctx.WorkspaceSlug, run);
        if (stoppedNow)
        {
            activity.Run(ctx, "stopped", dto);
        }

        return new RunResponse(dto, replayed);
    }

    /// <summary>A human presses Stop: the run's Node is told (<c>run.stop_requested</c>) and its runner stops after the current turn.</summary>
    public async Task<RunResponse> StopAsync(SessionContext human, Guid runId, CancellationToken ct)
    {
        var (run, replayed) = await runner.RunAsync(async token =>
        {
            var run = await db.Runs.SingleOrDefaultAsync(r => r.Id == runId && r.WorkspaceId == human.WorkspaceId, token) ?? throw NotFound(runId);
            if (run.State == RunStates.Stopped)
            {
                throw Stopped(run);
            }

            if (run.StopRequestedAt is not null)
            {
                return (run, true);
            }

            var now = clock.GetUtcNow();
            run.StopRequestedAt = now;
            run.StopRequestedBy = human.AgentId;
            run.State = RunStates.Stopping;
            run.UpdatedAt = now;
            await events.AppendAsync(db, human.WorkspaceId, EventTypes.RunStopRequested, targetAgentId: run.AgentPk, refId: run.Id, ct: token);
            db.AuditEvents.Add(audit.Create("run.stop_request", AuditOutcomes.Allowed, nodeId: human.NodeId, sessionId: human.SessionId,
                agentId: human.AgentPk, workspaceId: human.WorkspaceId, detail: $"run={run.Id} agent={run.AgentId}"));
            return (run, false);
        }, ct);

        var dto = ToDto(human.WorkspaceSlug, run);
        if (!replayed)
        {
            activity.Run(human, $"stop requested by {human.AgentId}", dto);
        }

        return new RunResponse(dto, replayed);
    }

    public async Task<RunResponse> GetAsync(SessionContext ctx, Guid runId, CancellationToken ct)
    {
        var run = await db.Runs.AsNoTracking().SingleOrDefaultAsync(r => r.Id == runId && r.WorkspaceId == ctx.WorkspaceId, ct) ?? throw NotFound(runId);
        return new RunResponse(ToDto(ctx.WorkspaceSlug, run));
    }

    public async Task<RunsResponse> ListAsync(SessionContext ctx, CancellationToken ct) =>
        new(await RecentAsync(db, ctx.WorkspaceId, ctx.WorkspaceSlug, clock.GetUtcNow(), ct));

    /// <summary>Runs still going, and those stopped within <see cref="ShownAfterStop"/>, newest first.</summary>
    public static async Task<IReadOnlyList<RunDto>> RecentAsync(HubDbContext db, Guid workspaceId, string workspaceSlug, DateTimeOffset now, CancellationToken ct)
    {
        var since = now - ShownAfterStop;
        var rows = await db.Runs.AsNoTracking()
            .Where(r => r.WorkspaceId == workspaceId && (r.State != RunStates.Stopped || r.StoppedAt > since))
            .OrderByDescending(r => r.StartedAt)
            .Take(MaxRunsShown)
            .ToListAsync(ct);
        return rows.Select(r => ToDto(workspaceSlug, r)).ToList();
    }

    public static RunDto ToDto(string workspaceSlug, AgentRun r) => new(
        r.Id, workspaceSlug, r.AgentId, r.NodeId, r.EpicKey, r.State, r.StartedBy, r.StartedAt, r.Until, r.MaxTurns, r.MaxTurnsPerHour,
        r.TurnsUsed, r.CostUsd, r.Branch, r.UpdatedAt, r.StopRequestedAt, r.StopRequestedBy, r.StoppedAt, r.StopReason, r.StopDetail, r.ReportMessageId);

    private async Task<AgentRun> OwnRunAsync(SessionContext ctx, Guid runId, CancellationToken ct) =>
        await db.Runs.SingleOrDefaultAsync(r => r.Id == runId && r.WorkspaceId == ctx.WorkspaceId && r.AgentPk == ctx.AgentPk, ct) ?? throw NotFound(runId);

    private static ProblemException NotFound(Guid runId) =>
        new(StatusCodes.Status404NotFound, M4cErrorCodes.RunNotFound, $"Run '{runId}' not found.");

    private static ProblemException Stopped(AgentRun run) =>
        new(StatusCodes.Status409Conflict, M4cErrorCodes.RunStopped, $"Run '{run.Id}' already stopped ({run.StopReason}).");
}
