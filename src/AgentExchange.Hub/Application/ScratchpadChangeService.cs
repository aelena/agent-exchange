using System.Globalization;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Context;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// <c>scratchpad_update</c> (ADR-0008 §5–6): an agent asks for one of the limited edits; in an autonomous context the
/// Hub applies it at once, in a supervised one it waits for a human to approve it in the chat room. Every request is
/// kept as a <see cref="ScratchpadChange"/>, the record of who changed what.
/// </summary>
public sealed class ScratchpadChangeService(
    HubDbContext db,
    CommandRunner runner,
    EventStore events,
    AuditLog audit,
    WorkspaceContextService context,
    WorkPlanService plans,
    SupervisionService supervision,
    Coordinator coordinator,
    HubActivity activity,
    TimeProvider clock)
{
    public const int MaxListed = 50;

    public async Task<ScratchpadUpdateResponse> RequestAsync(SessionContext ctx, ScratchpadUpdateRequest? request, string? idempotencyKey, CancellationToken ct)
    {
        if (request is null || !ScratchpadOps.All.Contains(request.Op ?? string.Empty))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"op must be one of: {string.Join(", ", ScratchpadOps.All)}.");
        }

        var text = ScratchpadEdits.CleanLine(request.Text);
        if (text.Length == 0)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "text is required (one line).");
        }

        var question = request.Question is null ? null : ScratchpadEdits.NormalizeQuestion(request.Question);
        if (request.Op == ScratchpadOps.ResolveQuestion && string.IsNullOrEmpty(question))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                "question is required for resolve_question: the open question's text exactly as on the scratchpad, without '- [ ]'.");
        }

        if (question is { Length: > M4b2Routes.MaxLineChars })
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, $"question is longer than {M4b2Routes.MaxLineChars} characters.");
        }

        var clientKey = string.IsNullOrWhiteSpace(idempotencyKey) ? null : CommandValidation.RequireIdempotencyKey(idempotencyKey);
        if (clientKey is not null
            && await db.ScratchpadChanges.AsNoTracking().SingleOrDefaultAsync(c => c.RequestedByAgentPk == ctx.AgentPk && c.ClientKey == clientKey, ct) is { } existing)
        {
            return new ScratchpadUpdateResponse(ToDto(ctx.WorkspaceSlug, existing), Summary(existing), Replayed: true);
        }

        var key = string.IsNullOrWhiteSpace(request.WorkItem) ? null : request.WorkItem.Trim();
        string level;
        if (key is not null)
        {
            var plan = await plans.PlanAsync(ctx, ct);
            level = plan.TryGetValue(key, out var item)
                ? item.Supervision
                : throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Work item '{key}' not found.");
        }
        else
        {
            level = await supervision.LevelAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, ct);
        }

        var change = new ScratchpadChange
        {
            Id = Guid.CreateVersion7(),
            WorkspaceId = ctx.WorkspaceId,
            Op = request.Op!,
            Text = text,
            WorkItemKey = key,
            Question = question,
            DecisionMessageId = request.DecisionMessageId,
            RequestedByAgentPk = ctx.AgentPk,
            RequestedBy = ctx.AgentId,
            ClientKey = clientKey,
            Supervision = level,
            Status = ScratchpadChangeStatuses.Pending,
            CreatedAt = clock.GetUtcNow(),
        };
        await SaveAsync(change, ctx, "scratchpad.request", ct);

        if (level == SupervisionLevels.Supervised)
        {
            change.NoticeMessageId = await coordinator.NotifyScratchpadPendingAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, change, ct);
            if (change.NoticeMessageId is not null)
            {
                await db.SaveChangesAsync(ct);
            }
        }
        else
        {
            await ApplyAsync(change, ctx, ct);
        }

        var dto = ToDto(ctx.WorkspaceSlug, change);
        activity.ScratchpadChange(ctx, dto);
        if (change.Status == ScratchpadChangeStatuses.Failed)
        {
            throw new ProblemException(StatusCodes.Status409Conflict, change.Error!.StartsWith("read-only", StringComparison.Ordinal)
                ? M4b2ErrorCodes.ScratchpadReadOnly : M4b2ErrorCodes.ScratchpadConflict, change.Error);
        }

        return new ScratchpadUpdateResponse(dto, Summary(change));
    }

    /// <summary>A human approves (the Hub applies it to the page as it is now) or rejects a pending change.</summary>
    public async Task<ScratchpadChangeDto> DecideAsync(SessionContext human, Guid changeId, ReviewDecisionRequest? request, CancellationToken ct)
    {
        if (request is null)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body with approve (and an optional note) is required.");
        }

        var change = await db.ScratchpadChanges.SingleOrDefaultAsync(c => c.Id == changeId && c.WorkspaceId == human.WorkspaceId, ct)
            ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Scratchpad change '{changeId}' not found.");
        if (change.Status != ScratchpadChangeStatuses.Pending)
        {
            throw new ProblemException(StatusCodes.Status409Conflict, M4b2ErrorCodes.NotPending, $"That change is already {change.Status}.");
        }

        change.DecidedBy = human.AgentId;
        change.DecidedAt = clock.GetUtcNow();
        change.Note = string.IsNullOrWhiteSpace(request.Note) ? null : ScratchpadEdits.CleanLine(request.Note, M4b2Routes.MaxNoteChars);
        if (request.Approve)
        {
            await ApplyAsync(change, human, ct);
        }
        else
        {
            change.Status = ScratchpadChangeStatuses.Rejected;
            await SaveAsync(change, human, "scratchpad.reject", ct);
        }

        var dto = ToDto(human.WorkspaceSlug, change);
        activity.ScratchpadChange(human, dto);
        await coordinator.NotifyScratchpadDecidedAsync(human.WorkspaceId, human.WorkspaceSlug, change, ct);
        return dto;
    }

    public async Task<ScratchpadChangesResponse> ListAsync(SessionContext ctx, string? status, CancellationToken ct)
    {
        var query = db.ScratchpadChanges.AsNoTracking().Where(c => c.WorkspaceId == ctx.WorkspaceId);
        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(c => c.Status == status);
        }

        var rows = await query.OrderByDescending(c => c.CreatedAt).Take(MaxListed).ToListAsync(ct);
        return new ScratchpadChangesResponse(rows.Select(r => ToDto(ctx.WorkspaceSlug, r)).ToList());
    }

    public static ScratchpadChangeDto ToDto(string workspace, ScratchpadChange c) =>
        new(c.Id, workspace, c.Op, c.Text, c.WorkItemKey, c.Question, c.DecisionMessageId, c.RequestedBy, c.Supervision, c.Status,
            c.CreatedAt, c.DecidedBy, c.DecidedAt, c.Note, c.Error, c.PageVersion, c.NoticeMessageId);

    /// <summary>The line as it goes on the page: the agent's text plus who recorded it, when, and for what.</summary>
    public static ScratchpadEdit Edit(ScratchpadChange c, DateTimeOffset now)
    {
        var date = now.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var decision = c.DecisionMessageId is { } id ? ", decision " + id.ToString("N")[..8] : string.Empty;
        var item = c.WorkItemKey is null ? string.Empty : c.WorkItemKey + "; ";
        var approved = c.DecidedBy is { } human ? $", approved by {human}" : string.Empty;
        var text = WithoutDate(c.Text, date);
        return c.Op switch
        {
            ScratchpadOps.AddDecision => new(c.Op, $"{date}: {text} ({item}recorded by {c.RequestedBy}{decision}{approved})"),
            ScratchpadOps.ResolveQuestion => new(c.Op, $"{text} ({item}resolved by {c.RequestedBy}, {date}{decision}{approved})", c.Question),
            _ => new(c.Op, $"{date} {c.RequestedBy}: {text}{(c.WorkItemKey is null ? string.Empty : $" ({c.WorkItemKey})")}{approved}"),
        };
    }

    /// <summary>Agents often start the text with today's date; the Hub adds it already, so drop that one (not an earlier date).</summary>
    public static string WithoutDate(string text, string date)
    {
        if (!text.StartsWith(date, StringComparison.Ordinal))
        {
            return text;
        }

        var rest = text[date.Length..].TrimStart(' ', ':', '-', '–', '—', ',');
        return rest.Length == 0 ? text : rest;
    }

    private async Task ApplyAsync(ScratchpadChange change, SessionContext actor, CancellationToken ct)
    {
        try
        {
            change.PageVersion = await context.WriteScratchpadAsync(actor.WorkspaceSlug, Edit(change, clock.GetUtcNow()), change.RequestedBy, ct);
            change.Status = ScratchpadChangeStatuses.Applied;
            change.Error = null;
        }
        catch (ScratchpadWriteException ex)
        {
            change.Status = ScratchpadChangeStatuses.Failed;
            change.Error = (ex.Code == M4b2ErrorCodes.ScratchpadReadOnly ? "read-only: " : "conflict: ") + Truncate(ex.Message, 480);
        }

        await SaveAsync(change, actor, "scratchpad." + change.Status, ct);
    }

    private async Task SaveAsync(ScratchpadChange change, SessionContext actor, string action, CancellationToken ct) =>
        await runner.RunAsync(async token =>
        {
            if (db.Entry(change).State == EntityState.Detached)
            {
                db.ScratchpadChanges.Add(change);
            }

            await events.AppendAsync(db, actor.WorkspaceId, EventTypes.ScratchpadChanged, workItemKey: change.WorkItemKey, refId: change.Id, ct: token);
            db.AuditEvents.Add(audit.Create(action, AuditOutcomes.Allowed, nodeId: actor.NodeId, sessionId: actor.SessionId,
                agentId: actor.AgentPk, workspaceId: actor.WorkspaceId, detail: $"{change.Op} {change.Id} by {change.RequestedBy}"));
            return true;
        }, ct);

    private static string Summary(ScratchpadChange c) => c.Status switch
    {
        ScratchpadChangeStatuses.Applied => $"Applied to the scratchpad (version {c.PageVersion}). Don't ask a human to copy it.",
        ScratchpadChangeStatuses.Pending => "Supervised: waiting for a human to approve it in the chat room. You get a notice when they decide; don't ask them to copy it as well.",
        ScratchpadChangeStatuses.Rejected => $"Rejected by {c.DecidedBy}." + (c.Note is null ? string.Empty : " Note: " + c.Note),
        _ => "Not applied: " + c.Error,
    };

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
