using System.Security.Cryptography;
using System.Text;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// The work model (ADR-0007): plan views over work items, <c>work_next</c> (optionally claiming atomically),
/// <c>work_complete</c> (fenced; posts a result, records completion, releases the claim, tells the coordinator what
/// became ready) and the decision log.
/// </summary>
public sealed class WorkPlanService(
    HubDbContext db,
    CommandRunner runner,
    ClaimService claims,
    MessagingService messaging,
    Coordinator coordinator,
    SupervisionService supervision,
    EventStore events,
    AuditLog audit,
    HubActivity activity,
    TimeProvider clock)
{
    /// <summary>An agent stays a member of an epic for this long after its last <c>work_next</c> there (ADR-0008 §7).</summary>
    public static readonly TimeSpan EpicMembership = TimeSpan.FromHours(24);

    public const int MaxReadyInDigest = 5;
    public const int MaxNextAttempts = 10;
    public const int MaxEvidence = 20;
    public const int MaxEvidenceChars = 500;
    public const int DefaultDecisions = 20;
    public const int MaxWaitingOnChars = 150;

    /// <summary>Every work item of the workspace, evaluated (state, effective plan) against the active work claims.</summary>
    public async Task<IReadOnlyDictionary<string, PlannedItem>> PlanAsync(SessionContext ctx, CancellationToken ct)
    {
        var items = await db.WorkItems.AsNoTracking().Where(w => w.WorkspaceId == ctx.WorkspaceId).ToListAsync(ct);
        return WorkPlanner.Evaluate(items, await WorkClaimHoldersAsync(ctx.WorkspaceId, ct), await supervision.LevelAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, ct));
    }

    public async Task<IReadOnlyList<WorkItemDto>> ListAsync(SessionContext ctx, string? epic, string? state, CancellationToken ct)
    {
        if (state is not null && !WorkStates.All.Contains(state))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"Unknown state '{state}'; use one of: {string.Join(", ", WorkStates.All)}.");
        }

        var plan = await PlanAsync(ctx, ct);
        var claimsByItem = await ActiveClaimsAsync(ctx, ct);
        return plan.Values
            .Where(p => (epic is null || p.EpicKey == epic) && (state is null || p.State == state))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => ToDto(ctx, p, claimsByItem))
            .ToList();
    }

    public async Task<EpicDto> EpicAsync(SessionContext ctx, string key, CancellationToken ct)
    {
        var plan = await PlanAsync(ctx, ct);
        if (!plan.ContainsKey(key) && !plan.Values.Any(p => p.EpicKey == key))
        {
            throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Epic '{key}' not found.");
        }

        var claimsByItem = await ActiveClaimsAsync(ctx, ct);
        var children = plan.Values
            .Where(p => p.EpicKey == key)
            .OrderBy(p => p.Rank ?? int.MaxValue)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => ToDto(ctx, p, claimsByItem))
            .ToList();
        return new EpicDto(WorkPlanner.Progress(plan, key), children);
    }

    public async Task<WorkNextResponse> NextAsync(SessionContext ctx, WorkNextRequest? request, string? idempotencyKey, CancellationToken ct)
    {
        request ??= new WorkNextRequest();
        var epic = string.IsNullOrWhiteSpace(request.Epic) ? null : request.Epic.Trim();
        var ttl = CommandValidation.ValidateTtl(request.TtlSeconds);
        var key = request.Claim ? CommandValidation.RequireIdempotencyKey(idempotencyKey) : null;
        var roles = await db.RuntimeAgents.AsNoTracking().Where(a => a.Id == ctx.AgentPk).Select(a => a.Roles).SingleAsync(ct);
        var seeker = new WorkSeeker(ctx.AgentId, roles);

        var plan = await PlanAsync(ctx, ct);
        if (epic is not null && !plan.ContainsKey(epic) && !plan.Values.Any(p => p.EpicKey == epic))
        {
            throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Epic '{epic}' not found.");
        }

        if (epic is not null)
        {
            await JoinEpicAsync(ctx, epic, ct);
        }

        var level = await supervision.LevelAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, ct);
        var claimsByItem = await ActiveClaimsAsync(ctx, ct);
        var progress = epic is null ? null : WorkPlanner.Progress(plan, epic);

        // One item at a time: an agent that already holds work is pointed back at it.
        var held = plan.Values
            .Where(p => p.ClaimedBy == ctx.AgentId && p.State == WorkStates.InProgress && (epic is null || p.EpicKey == epic))
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .FirstOrDefault();
        if (held is not null)
        {
            var heldClaim = claimsByItem[held.Item.Id].FirstOrDefault(c => c.OwnerAgentId == ctx.AgentId);
            var response = new WorkNextResponse(ToDto(ctx, held, claimsByItem), heldClaim, [], WorkPlanner.Waiting(plan, seeker, epic),
                $"You already hold {held.Key} ({held.Item.Title}). Finish it with work_complete (or release it) before taking more.", progress, held.Supervision);
            activity.WorkNext(ctx, response);
            return response;
        }

        var candidates = WorkPlanner.Candidates(plan, seeker, epic);
        PlannedItem? chosen = null;
        ClaimDto? claim = null;
        if (request.Claim)
        {
            foreach (var candidate in candidates.Take(MaxNextAttempts))
            {
                try
                {
                    claim = await claims.AcquireAsync(ctx, candidate.Key, new ClaimRequest(ClaimScopes.Work, ttl), $"{key}:{candidate.Key}", ct);
                    chosen = candidate;
                    break;
                }
                catch (ProblemException ex) when (ex.Code == ErrorCodes.ClaimConflict)
                {
                    // Someone took it between our read and the claim: try the next one.
                    db.ChangeTracker.Clear();
                }
            }

            if (chosen is not null)
            {
                plan = await PlanAsync(ctx, ct);
                claimsByItem = await ActiveClaimsAsync(ctx, ct);
                chosen = plan[chosen.Key];
                progress = epic is null ? null : WorkPlanner.Progress(plan, epic);
            }
        }
        else
        {
            chosen = candidates.Count > 0 ? candidates[0] : null;
        }

        var alsoReady = candidates.Where(c => c.Key != chosen?.Key).Take(5).Select(c => c.Key).ToList();
        var waiting = WorkPlanner.Waiting(plan, seeker, epic);
        var summary = Summary(chosen, claim, request.Claim, waiting, progress, seeker);
        // With an item, the level that governs it (an aex-supervised story in an autonomous room is supervised).
        var result = new WorkNextResponse(chosen is null ? null : ToDto(ctx, chosen, claimsByItem), claim, alsoReady, waiting, summary, progress,
            chosen?.Supervision ?? level);
        activity.WorkNext(ctx, result);
        return result;
    }

    public async Task<WorkCompleteResponse> CompleteAsync(SessionContext ctx, string workItemKey, WorkCompleteRequest? request, CancellationToken ct)
    {
        if (request is null)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body with claimId, fencingToken and summary is required.");
        }

        var summary = CommandValidation.ValidateBody(request.Summary);
        var evidence = (request.Evidence ?? []).Where(e => !string.IsNullOrWhiteSpace(e)).Select(e => e.Trim()).ToList();
        if (evidence.Count > MaxEvidence || evidence.Any(e => e.Length > MaxEvidenceChars))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"Evidence: at most {MaxEvidence} entries of at most {MaxEvidenceChars} characters each.");
        }

        var level = await supervision.LevelAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, ct);
        var outcome = await runner.RunAsync(async token =>
        {
            var item = await LockItemAsync(ctx.WorkspaceId, workItemKey, token);
            var claim = await OwnedClaimAsync(ctx, item, request.ClaimId, request.FencingToken, token);

            // Retry of a completion that already went through with this claim: replay (no new events).
            if (claim.State == ClaimStates.Released && item.CompletedAt is not null && item.CompletedByAgentId == ctx.AgentId
                && claim.EndedAt == item.CompletedAt)
            {
                return new CompletionOutcome(item, claim, [], null, Replayed: true);
            }

            if (claim.State == ClaimStates.Released && item.ReviewRequestedAt is not null && item.ReviewRequestedBy == ctx.AgentId
                && claim.EndedAt == item.ReviewRequestedAt)
            {
                return new CompletionOutcome(item, claim, [], null, Replayed: true, InReview: true);
            }

            var now = clock.GetDbNow();
            if (claim.State != ClaimStates.Active || claim.LeaseUntil <= now)
            {
                throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.ClaimExpired,
                    $"Claim '{claim.Id}' is no longer active; acquire a new claim (work_claim or work_next) to complete {workItemKey}.");
            }

            var all = await db.WorkItems.AsNoTracking().Where(w => w.WorkspaceId == ctx.WorkspaceId).ToListAsync(token);
            var holders = await WorkClaimHoldersAsync(ctx.WorkspaceId, token);
            var before = WorkPlanner.Evaluate(all, holders, level);
            claim.State = ClaimStates.Released;
            claim.EndedAt = now;
            item.UpdatedAt = now;
            item.ReturnedTo = null;
            await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.ClaimReleased, workItemKey: item.Key, refId: claim.Id, ct: token);

            // Supervised (ADR-0008): the item waits in review; nothing is unblocked until a human approves it.
            if (before[item.Key].Supervision == SupervisionLevels.Supervised)
            {
                item.ReviewRequestedAt = now;
                item.ReviewRequestedBy = ctx.AgentId;
                await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.WorkReviewRequested, workItemKey: item.Key, refId: claim.Id, ct: token);
                db.AuditEvents.Add(audit.Create("work.complete", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                    agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"{item.Key} claim={claim.Id} token={claim.FencingToken} review"));
                return new CompletionOutcome(item, claim, [], null, Replayed: false, InReview: true);
            }

            // Plan before and after, to find what this completion unblocks and whether it finishes the epic.
            var me = all.Single(w => w.Id == item.Id);
            me.CompletedAt = now;
            me.CompletedByAgentId = ctx.AgentId;
            var (unblocked, epicCompleted) = Unblocked(before, WorkPlanner.Evaluate(all, holders.Where(h => h.Key != item.Id).ToDictionary(h => h.Key, h => h.Value), level), item);

            item.CompletedAt = now;
            item.CompletedByAgentId = ctx.AgentId;
            await AppendCompletedAsync(ctx.WorkspaceId, item.Key, claim.Id, unblocked, token);
            db.AuditEvents.Add(audit.Create("work.complete", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId,
                detail: $"{item.Key} claim={claim.Id} token={claim.FencingToken} unblocked={string.Join(",", unblocked.Select(u => u.Key))}"));
            return new CompletionOutcome(item, claim, unblocked, epicCompleted, Replayed: false);
        }, ct);

        // The result message is idempotent per claim, so a retry after a failure here converges.
        var subject = outcome.InReview ? $"{outcome.Item.Key} ready for review: {outcome.Item.Title}" : $"{outcome.Item.Key} done: {outcome.Item.Title}";
        var sent = await messaging.SendAsync(ctx,
            new SendMessageRequest(await ResultAudienceAsync(ctx, outcome.Item.Key, ct), subject,
                ResultBody(summary, evidence, outcome.InReview), MessageTypes.Result, outcome.Item.Key),
            $"complete:{outcome.Claim.Id:N}", ct);
        if (outcome.Item.CompletionMessageId != sent.MessageId)
        {
            await db.WorkItems.Where(w => w.Id == outcome.Item.Id).ExecuteUpdateAsync(s => s.SetProperty(w => w.CompletionMessageId, sent.MessageId), ct);
        }

        if (!outcome.Replayed)
        {
            if (outcome.InReview)
            {
                await coordinator.NotifyReviewRequestedAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, outcome.Item, summary, ct);
            }
            else
            {
                await NotifyCompletedAsync(ctx, outcome.Item.Key, ctx.AgentId, outcome.Claim.Id, outcome.Unblocked, outcome.EpicCompleted, ct);
            }
        }

        db.ChangeTracker.Clear();
        var plan = await PlanAsync(ctx, ct);
        var claimsByItem = await ActiveClaimsAsync(ctx, ct);
        var progress = plan[outcome.Item.Key].EpicKey is { } epicOf ? WorkPlanner.Progress(plan, epicOf) : null;
        var response = new WorkCompleteResponse(ToDto(ctx, plan[outcome.Item.Key], claimsByItem), sent.MessageId, sent.ThreadId,
            outcome.Unblocked.Select(u => u.Key).ToList(), progress, outcome.Replayed, outcome.InReview);
        if (outcome.InReview)
        {
            activity.ReviewRequested(ctx, outcome.Item.Key);
        }
        else
        {
            activity.WorkCompleted(ctx, response);
        }

        return response;
    }

    /// <summary>
    /// <c>work_park</c> (ADR-0009): the agent can't go on until a human answers. Fenced like <c>work_complete</c>; releases
    /// the claim and leaves the item <c>waiting</c>, still the agent's. The coordinator asks the humans (and copies the
    /// agent, so a reply in that thread reaches it).
    /// </summary>
    public async Task<WorkParkResponse> ParkAsync(SessionContext ctx, string workItemKey, WorkParkRequest? request, CancellationToken ct)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Reason))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body with claimId, fencingToken and reason is required.");
        }

        var reason = request.Reason.Trim();
        var waitingOn = string.IsNullOrWhiteSpace(request.WaitingOn) ? null : request.WaitingOn.Trim();
        if (reason.Length > M4cRoutes.MaxReasonChars || waitingOn is { Length: > MaxWaitingOnChars })
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"The reason is at most {M4cRoutes.MaxReasonChars} characters, and waitingOn at most {MaxWaitingOnChars}.");
        }

        var outcome = await runner.RunAsync(async token =>
        {
            var item = await LockItemAsync(ctx.WorkspaceId, workItemKey, token);
            var claim = await OwnedClaimAsync(ctx, item, request.ClaimId, request.FencingToken, token);
            if (claim.State == ClaimStates.Released && item.ParkClaimId == claim.Id)
            {
                return new ParkOutcome(item, Replayed: true);
            }

            var now = clock.GetDbNow();
            if (claim.State != ClaimStates.Active || claim.LeaseUntil <= now)
            {
                throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.ClaimExpired,
                    $"Claim '{claim.Id}' is no longer active, so there is nothing to park. Ask the human in the item's thread instead.");
            }

            claim.State = ClaimStates.Released;
            claim.EndedAt = now;
            item.ParkedAt = now;
            item.ParkedBy = ctx.AgentId;
            item.WaitingOn = waitingOn;
            item.WaitingReason = reason;
            item.ParkClaimId = claim.Id;
            item.ParkNoticeId = null;
            item.ParkThreadId = null;
            item.ReturnedTo = ctx.AgentId;
            item.UpdatedAt = now;
            await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.ClaimReleased, workItemKey: item.Key, refId: claim.Id, ct: token);
            await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.WorkParked, workItemKey: item.Key, refId: claim.Id, ct: token);
            db.AuditEvents.Add(audit.Create("work.park", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"{item.Key} claim={claim.Id} waitingOn={waitingOn}"));
            return new ParkOutcome(item, Replayed: false);
        }, ct);

        // The notice is idempotent per claim, so a retry after a failure here converges on the same message.
        var notice = await coordinator.NotifyParkedAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, outcome.Item, ct);
        if (outcome.Item.ParkNoticeId != notice.MessageId)
        {
            var parkClaimId = outcome.Item.ParkClaimId;
            await db.WorkItems.Where(w => w.Id == outcome.Item.Id && w.ParkClaimId == parkClaimId)
                .ExecuteUpdateAsync(s => s.SetProperty(w => w.ParkNoticeId, notice.MessageId).SetProperty(w => w.ParkThreadId, notice.ThreadId), ct);
        }

        // The agent may read the notice's thread (it is given its id) without being a recipient that owes a reply.
        if (!await db.ThreadParticipants.AnyAsync(p => p.ThreadId == notice.ThreadId && p.RuntimeAgentId == ctx.AgentPk, ct))
        {
            db.ThreadParticipants.Add(new ThreadParticipant { ThreadId = notice.ThreadId, RuntimeAgentId = ctx.AgentPk, JoinedAt = clock.GetUtcNow() });
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // A concurrent retry added it first.
            }
        }

        db.ChangeTracker.Clear();
        var plan = await PlanAsync(ctx, ct);
        var claimsByItem = await ActiveClaimsAsync(ctx, ct);
        var progress = plan[outcome.Item.Key].EpicKey is { } epicOf ? WorkPlanner.Progress(plan, epicOf) : null;
        var who = waitingOn ?? "a human";
        activity.Parked(ctx, outcome.Item.Key, who);
        return new WorkParkResponse(ToDto(ctx, plan[outcome.Item.Key], claimsByItem), notice.ThreadId, notice.MessageId,
            $"Parked {outcome.Item.Key}: your claim is released and it waits for {who}. A human's reply in its thread, or Resume on the board, makes it " +
            "ready for you again, and the coordinator tells you. Take other ready work now (work_next claim:true).",
            progress, outcome.Replayed);
    }

    /// <summary>A human resumes a <c>waiting</c> item from the board: it becomes ready for the agent that parked it.</summary>
    public async Task<ResumeWorkResponse> ResumeAsync(SessionContext human, string workItemKey, ResumeWorkRequest? request, CancellationToken ct)
    {
        var note = string.IsNullOrWhiteSpace(request?.Note) ? null : request.Note.Trim();
        if (note is { Length: > M4b2Routes.MaxNoteChars })
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, $"The note is longer than {M4b2Routes.MaxNoteChars} characters.");
        }

        var item = await runner.RunAsync(async token =>
        {
            var item = await LockItemAsync(human.WorkspaceId, workItemKey, token);
            if (item.ParkedAt is null)
            {
                throw new ProblemException(StatusCodes.Status409Conflict, M4b2ErrorCodes.NotPending, $"{workItemKey} is not waiting for a human.");
            }

            await UnparkAsync(human, item, "resume", token);
            return item;
        }, ct);

        await coordinator.NotifyResumedAsync(human.WorkspaceId, human.WorkspaceSlug, item, human.AgentId, note, null, ct);
        db.ChangeTracker.Clear();
        var plan = await PlanAsync(human, ct);
        var claimsByItem = await ActiveClaimsAsync(human, ct);
        var progress = plan[item.Key].EpicKey is { } epicOf ? WorkPlanner.Progress(plan, epicOf) : null;
        activity.Resumed(human, item.Key, item.ParkedBy);
        return new ResumeWorkResponse(ToDto(human, plan[item.Key], claimsByItem), progress);
    }

    /// <summary>
    /// A human posted in a thread: items parked before the post whose notice thread this is, or whose own thread it is
    /// (same work item key), become ready for their agent again. Agents' replies never resume an item.
    /// </summary>
    public async Task<IReadOnlyList<string>> ResumeOnHumanReplyAsync(SessionContext human, Guid threadId, Guid messageId, CancellationToken ct)
    {
        var threadKey = await db.Threads.AsNoTracking()
            .Where(t => t.Id == threadId && t.WorkspaceId == human.WorkspaceId)
            .Select(t => t.WorkItemKey)
            .SingleOrDefaultAsync(ct);
        var keys = await db.WorkItems.AsNoTracking()
            .Where(w => w.WorkspaceId == human.WorkspaceId && w.ParkedAt != null && (w.ParkThreadId == threadId || (threadKey != null && w.Key == threadKey)))
            .Select(w => w.Key)
            .ToListAsync(ct);
        var resumed = new List<WorkItem>();
        foreach (var key in keys)
        {
            var item = await runner.RunAsync(async token =>
            {
                var item = await LockItemAsync(human.WorkspaceId, key, token);
                if (item.ParkedAt is null)
                {
                    return null;
                }

                await UnparkAsync(human, item, $"reply {messageId}", token);
                return item;
            }, ct);
            if (item is not null)
            {
                resumed.Add(item);
            }
        }

        foreach (var item in resumed)
        {
            await coordinator.NotifyResumedAsync(human.WorkspaceId, human.WorkspaceSlug, item, human.AgentId, null, messageId, ct);
            activity.Resumed(human, item.Key, item.ParkedBy);
        }

        db.ChangeTracker.Clear();
        return resumed.Select(i => i.Key).ToList();
    }

    /// <summary>Clears the park; the item stays assigned to its agent (<c>ReturnedTo</c>) and is ready for it.</summary>
    private async Task UnparkAsync(SessionContext human, WorkItem item, string how, CancellationToken ct)
    {
        item.ReturnedTo = item.ParkedBy;
        item.ParkedAt = null;
        item.ParkClaimId = null;
        item.UpdatedAt = clock.GetDbNow();
        await events.AppendAsync(db, human.WorkspaceId, EventTypes.WorkResumed, workItemKey: item.Key, ct: ct);
        db.AuditEvents.Add(audit.Create("work.resume", AuditOutcomes.Allowed, nodeId: human.NodeId, sessionId: human.SessionId,
            agentId: human.AgentPk, workspaceId: human.WorkspaceId, detail: $"{item.Key} agent={item.ParkedBy} by {how}"));
    }

    /// <summary>
    /// The caller's own <c>work</c> claim on <paramref name="item"/>, checked against the fencing token it presented.
    /// A claim of another scope on the same item (scopes are free text) never completes or parks it: that would
    /// bypass the holder of the work claim and the refusal to claim a parked item.
    /// </summary>
    private async Task<WorkClaim> OwnedClaimAsync(SessionContext ctx, WorkItem item, Guid claimId, long fencingToken, CancellationToken ct)
    {
        var claim = await db.Claims.SingleOrDefaultAsync(c => c.Id == claimId && c.WorkspaceId == ctx.WorkspaceId, ct)
            ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Claim '{claimId}' not found.");
        if (claim.WorkItemId != item.Id)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                $"Claim '{claim.Id}' is for {claim.WorkItemKey}, not {item.Key}.");
        }

        if (claim.OwnerAgentId != ctx.AgentPk)
        {
            throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.ClaimNotOwned, "The claim is owned by another agent.");
        }

        if (claim.Scope != ClaimScopes.Work)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                $"Claim '{claim.Id}' has scope '{claim.Scope}'. Completing or parking {item.Key} needs its '{ClaimScopes.Work}' claim (work_claim or work_next).");
        }

        if (fencingToken != claim.FencingToken)
        {
            throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.StaleFencingToken,
                $"Fencing token {fencingToken} is stale; the claim's token is {claim.FencingToken}.");
        }

        return claim;
    }

    /// <summary>
    /// A human approves an item in <c>review</c> (it becomes done, and the coordinator announces what it unblocked) or
    /// sends it back to the agent that completed it, with a note (ADR-0008 §3).
    /// </summary>
    public async Task<ReviewDecisionResponse> ReviewAsync(SessionContext human, string workItemKey, ReviewDecisionRequest? request, CancellationToken ct)
    {
        if (request is null)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body with approve (and an optional note) is required.");
        }

        var note = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim();
        if (note is { Length: > M4b2Routes.MaxNoteChars })
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, $"The note is longer than {M4b2Routes.MaxNoteChars} characters.");
        }

        var level = await supervision.LevelAsync(human.WorkspaceId, human.WorkspaceSlug, ct);
        var outcome = await runner.RunAsync(async token =>
        {
            var item = await LockItemAsync(human.WorkspaceId, workItemKey, token);
            if (item.ReviewRequestedAt is null || item.CompletedAt is not null)
            {
                throw new ProblemException(StatusCodes.Status409Conflict, M4b2ErrorCodes.NotPending, $"{workItemKey} is not waiting for a review.");
            }

            var agent = item.ReviewRequestedBy ?? string.Empty;
            var reviewId = ReviewId(item);
            var now = clock.GetDbNow();
            item.ReviewedBy = human.AgentId;
            item.ReviewNote = note;
            item.UpdatedAt = now;
            await events.AppendAsync(db, human.WorkspaceId, EventTypes.WorkReviewed, workItemKey: item.Key, ct: token);
            db.AuditEvents.Add(audit.Create("work.review", AuditOutcomes.Allowed, nodeId: human.NodeId, sessionId: human.SessionId,
                agentId: human.AgentPk, workspaceId: human.WorkspaceId, detail: $"{item.Key} {(request.Approve ? "approved" : "returned")} agent={agent}"));

            if (!request.Approve)
            {
                item.ReviewRequestedAt = null;
                item.ReviewRequestedBy = null;
                item.ReturnedTo = agent;
                return new ReviewOutcome(item, agent, reviewId, [], null);
            }

            var all = await db.WorkItems.AsNoTracking().Where(w => w.WorkspaceId == human.WorkspaceId).ToListAsync(token);
            var holders = await WorkClaimHoldersAsync(human.WorkspaceId, token);
            var before = WorkPlanner.Evaluate(all, holders, level);
            var me = all.Single(w => w.Id == item.Id);
            me.CompletedAt = now;
            me.CompletedByAgentId = agent;
            var (unblocked, epicCompleted) = Unblocked(before, WorkPlanner.Evaluate(all, holders, level), item);

            item.CompletedAt = now;
            item.CompletedByAgentId = agent;
            item.ReturnedTo = null;
            await AppendCompletedAsync(human.WorkspaceId, item.Key, reviewId, unblocked, token);
            return new ReviewOutcome(item, agent, reviewId, unblocked, epicCompleted);
        }, ct);

        await coordinator.NotifyReviewedAsync(human.WorkspaceId, human.WorkspaceSlug, outcome.Item, outcome.Agent, request.Approve, human.AgentId, note, ct);
        if (request.Approve)
        {
            await NotifyCompletedAsync(human, outcome.Item.Key, outcome.Agent, outcome.ReviewId, outcome.Unblocked, outcome.EpicCompleted, ct);
        }

        db.ChangeTracker.Clear();
        var plan = await PlanAsync(human, ct);
        var claimsByItem = await ActiveClaimsAsync(human, ct);
        var progress = plan[outcome.Item.Key].EpicKey is { } epicOf ? WorkPlanner.Progress(plan, epicOf) : null;
        var keys = outcome.Unblocked.Select(u => u.Key).ToList();
        activity.Reviewed(human, outcome.Item.Key, request.Approve, keys);
        return new ReviewDecisionResponse(ToDto(human, plan[outcome.Item.Key], claimsByItem), keys, progress);
    }

    /// <summary>
    /// What the hooks need to keep an agent working (ADR-0008 §7): the level, the item it holds, and items ready for it
    /// in the epics it joined with <c>work_next</c> during the last <see cref="EpicMembership"/>.
    /// </summary>
    public async Task<WorkDigest> DigestAsync(SessionContext ctx, CancellationToken ct)
    {
        var level = await supervision.LevelAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, ct);
        var since = clock.GetUtcNow() - EpicMembership;
        var epics = await db.EpicMembers.AsNoTracking()
            .Where(m => m.WorkspaceId == ctx.WorkspaceId && m.AgentPk == ctx.AgentPk && m.LastSeenAt > since)
            .OrderBy(m => m.EpicKey)
            .Select(m => m.EpicKey)
            .ToListAsync(ct);
        if (epics.Count == 0)
        {
            return new WorkDigest(ctx.WorkspaceSlug, ctx.AgentId, level, null, [], []);
        }

        var roles = await db.RuntimeAgents.AsNoTracking().Where(a => a.Id == ctx.AgentPk).Select(a => a.Roles).SingleAsync(ct);
        var seeker = new WorkSeeker(ctx.AgentId, roles);
        var plan = await PlanAsync(ctx, ct);
        var holding = plan.Values.Where(p => p.ClaimedBy == ctx.AgentId && p.State == WorkStates.InProgress).Select(p => p.Key).Order(StringComparer.Ordinal).FirstOrDefault();
        var ready = epics
            .SelectMany(e => WorkPlanner.Candidates(plan, seeker, e))
            .DistinctBy(p => p.Key)
            .Take(MaxReadyInDigest)
            .Select(p => new ReadyWork(p.Key, p.Item.Title, p.EpicKey, p.Supervision))
            .ToList();
        return new WorkDigest(ctx.WorkspaceSlug, ctx.AgentId, level, holding, ready, epics);
    }

    private async Task JoinEpicAsync(SessionContext ctx, string epic, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var row = await db.EpicMembers.SingleOrDefaultAsync(m => m.WorkspaceId == ctx.WorkspaceId && m.EpicKey == epic && m.AgentPk == ctx.AgentPk, ct);
        if (row is null)
        {
            db.EpicMembers.Add(new EpicMember { WorkspaceId = ctx.WorkspaceId, EpicKey = epic, AgentPk = ctx.AgentPk, JoinedAt = now, LastSeenAt = now });
        }
        else
        {
            row.LastSeenAt = now;
        }

        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // The same agent joined concurrently: membership is recorded either way.
        }

        db.ChangeTracker.Clear();
    }

    private async Task<WorkItem> LockItemAsync(Guid workspaceId, string key, CancellationToken ct) =>
        (await db.WorkItems
            .FromSqlInterpolated($"SELECT * FROM work_items WHERE \"WorkspaceId\" = {workspaceId} AND \"Key\" = {key} FOR UPDATE")
            .ToListAsync(ct))
        .SingleOrDefault()
        ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Work item '{key}' not found.");

    /// <summary>Items that went from blocked to ready, and the epic progress when this finished the epic.</summary>
    private static (IReadOnlyList<PlannedItem> Unblocked, EpicProgress? EpicCompleted) Unblocked(
        IReadOnlyDictionary<string, PlannedItem> before, IReadOnlyDictionary<string, PlannedItem> after, WorkItem item)
    {
        var unblocked = after.Values
            .Where(p => p.State == WorkStates.Ready && before.TryGetValue(p.Key, out var was) && was.State == WorkStates.Blocked)
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .ToList();
        var epic = WorkPlanner.EpicOf(item) is { } epicKey ? WorkPlanner.Progress(after, epicKey) : null;
        var justCompleted = epic is { Complete: true } && !WorkPlanner.Progress(before, epic.EpicKey).Complete;
        return (unblocked, justCompleted ? epic : null);
    }

    private async Task AppendCompletedAsync(Guid workspaceId, string key, Guid refId, IReadOnlyList<PlannedItem> unblocked, CancellationToken ct)
    {
        await events.AppendAsync(db, workspaceId, EventTypes.WorkCompleted, workItemKey: key, refId: refId, ct: ct);
        foreach (var ready in unblocked)
        {
            await events.AppendAsync(db, workspaceId, EventTypes.WorkReady, workItemKey: ready.Key, refId: refId, ct: ct);
        }
    }

    private async Task NotifyCompletedAsync(SessionContext ctx, string key, string completedBy, Guid refId, IReadOnlyList<PlannedItem> unblocked, EpicProgress? epicCompleted, CancellationToken ct)
    {
        await coordinator.NotifyReadyAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, unblocked, key, completedBy, refId, ct);
        if (epicCompleted is { } done)
        {
            await coordinator.NotifyEpicCompleteAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, done, key, refId, ct);
        }
    }

    /// <summary>Stable id of one review round (item + when it was asked), so the coordinator's notices are idempotent.</summary>
    private static Guid ReviewId(WorkItem item) =>
        new(SHA256.HashData(Encoding.UTF8.GetBytes($"{item.Id:N}:{item.ReviewRequestedAt?.UtcTicks}"))[..16]);

    /// <summary>Every epic with its items (plan order), the latest decisions and the runs: the chat room's work panel.</summary>
    public async Task<WorkBoard> BoardAsync(SessionContext ctx, CancellationToken ct)
    {
        var plan = await PlanAsync(ctx, ct);
        var claimsByItem = await ActiveClaimsAsync(ctx, ct);
        var epics = plan.Values
            .Where(p => p.State == WorkStates.Epic)
            .OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(e => new EpicDto(
                WorkPlanner.Progress(plan, e.Key),
                plan.Values.Where(p => p.EpicKey == e.Key && p.State != WorkStates.Epic)
                    .OrderBy(p => p.Rank ?? int.MaxValue)
                    .ThenBy(p => p.Key, StringComparer.Ordinal)
                    .Select(p => ToDto(ctx, p, claimsByItem))
                    .ToList()))
            .ToList();
        var pending = await db.ScratchpadChanges.AsNoTracking()
            .Where(c => c.WorkspaceId == ctx.WorkspaceId && c.Status == ScratchpadChangeStatuses.Pending)
            .OrderBy(c => c.CreatedAt)
            .Take(50)
            .ToListAsync(ct);
        return new WorkBoard(epics, (await DecisionsAsync(ctx, null, 10, ct)).Decisions,
            await supervision.GetAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, ct),
            pending.Select(c => ScratchpadChangeService.ToDto(ctx.WorkspaceSlug, c)).ToList(),
            await RunService.RecentAsync(db, ctx.WorkspaceId, ctx.WorkspaceSlug, clock.GetUtcNow(), ct));
    }

    public async Task<DecisionLogResponse> DecisionsAsync(SessionContext ctx, string? workItem, int? limit, CancellationToken ct)
    {
        var take = Math.Clamp(limit ?? DefaultDecisions, 1, M4bRoutes.MaxDecisions);
        var query = db.Decisions.AsNoTracking().Where(d => d.WorkspaceId == ctx.WorkspaceId);
        if (!string.IsNullOrWhiteSpace(workItem))
        {
            query = query.Where(d => d.WorkItemKey == workItem);
        }

        var rows = await query.OrderByDescending(d => d.CreatedAt).ThenByDescending(d => d.Id).Take(take).ToListAsync(ct);
        return new DecisionLogResponse(rows.Select(d => ToDto(ctx, d)).ToList());
    }

    public static DecisionDto ToDto(SessionContext ctx, Decision d) =>
        new(d.Id, ctx.WorkspaceSlug, d.WorkItemKey, d.ThreadId, d.MessageId, d.Subject, d.Text, d.DecidedByAgentId, d.With, d.CreatedAt);

    public static WorkItemDto ToDto(SessionContext ctx, PlannedItem planned, ILookup<Guid, ClaimDto> claimsByItem)
    {
        var item = planned.Item;
        return new WorkItemDto(
            ctx.WorkspaceSlug,
            item.Key,
            item.Title,
            item.Description,
            item.AcceptanceCriteria,
            item.ExternalRef,
            claimsByItem[item.Id].ToList(),
            item.Source,
            item.ExternalStatus,
            item.ExternalPriority,
            item.ExternalType,
            item.ExternalUrl,
            item.ExternalUpdatedAt,
            planned.ToDto());
    }

    /// <summary>Active (unexpired) claims of the workspace, by work item id.</summary>
    public async Task<ILookup<Guid, ClaimDto>> ActiveClaimsAsync(SessionContext ctx, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rows = await db.Claims.AsNoTracking()
            .Where(c => c.WorkspaceId == ctx.WorkspaceId && c.State == ClaimStates.Active && c.LeaseUntil > now)
            .OrderBy(c => c.Scope)
            .Join(db.RuntimeAgents, c => c.OwnerAgentId, a => a.Id, (c, a) => new { Claim = c, a.AgentId })
            .ToListAsync(ct);
        return rows.ToLookup(r => r.Claim.WorkItemId, r => ClaimService.ToDto(ctx, r.Claim, r.AgentId));
    }

    private async Task<Dictionary<Guid, string>> WorkClaimHoldersAsync(Guid workspaceId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var rows = await db.Claims.AsNoTracking()
            .Where(c => c.WorkspaceId == workspaceId && c.Scope == ClaimScopes.Work && c.State == ClaimStates.Active && c.LeaseUntil > now)
            .Join(db.RuntimeAgents, c => c.OwnerAgentId, a => a.Id, (c, a) => new { c.WorkItemId, a.AgentId })
            .ToListAsync(ct);
        return rows.GroupBy(r => r.WorkItemId).ToDictionary(g => g.Key, g => g.First().AgentId);
    }

    /// <summary>Who hears about a result: everyone in the item's threads except the sender, else the coordinator.</summary>
    private async Task<IReadOnlyList<string>> ResultAudienceAsync(SessionContext ctx, string key, CancellationToken ct)
    {
        var audience = await db.ThreadParticipants.AsNoTracking()
            .Where(p => p.RuntimeAgentId != ctx.AgentPk
                && db.Threads.Any(t => t.Id == p.ThreadId && t.WorkspaceId == ctx.WorkspaceId && t.WorkItemKey == key))
            .Join(db.RuntimeAgents, p => p.RuntimeAgentId, a => a.Id, (p, a) => new { a.AgentId, a.Kind })
            .Where(a => a.Kind != ParticipantKinds.System)
            .Select(a => a.AgentId)
            .Distinct()
            .OrderBy(a => a)
            .Take(CommandValidation.MaxRecipients)
            .ToListAsync(ct);
        if (audience.Count > 0)
        {
            return audience;
        }

        await coordinator.SessionAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, ct);
        return [SystemAgents.Coordinator];
    }

    private static string ResultBody(string summary, List<string> evidence, bool inReview)
    {
        var text = new StringBuilder(summary.Trim());
        if (evidence.Count > 0)
        {
            text.Append("\n\nEvidence:");
            foreach (var e in evidence)
            {
                text.Append("\n- ").Append(e);
            }
        }

        text.Append(inReview
            ? "\n\n(Supervised: waiting for a human to review it in the chat room; dependents stay blocked until it is approved. Jira is unchanged.)"
            : "\n\n(Recorded as done on the Hub with work_complete; Jira is unchanged until a human transitions it.)");
        return text.ToString();
    }

    private static string Summary(PlannedItem? chosen, ClaimDto? claim, bool wantedClaim, IReadOnlyList<WorkWaiting> waiting, EpicProgress? epic, WorkSeeker seeker)
    {
        if (chosen is not null)
        {
            var why = chosen.AssignedAgentId == seeker.AgentId ? "assigned to you" : chosen.Roles.Count > 0 ? "role " + string.Join("/", chosen.Roles) : "open to anyone";
            return claim is not null
                ? $"Claimed {chosen.Key} ({chosen.Item.Title}; {chosen.Item.ExternalPriority ?? "no priority"}, {why}). Keep claimId and fencingToken; renew before the lease ends; finish with work_complete."
                : wantedClaim
                    ? $"{chosen.Key} looked ready but could not be claimed; call work_next again."
                    : $"{chosen.Key} ({chosen.Item.Title}) is next for you ({why}). Claim it with work_next claim:true or work_claim.";
        }

        if (epic is { Complete: true })
        {
            return $"Epic {epic.EpicKey} is complete ({epic.Done}/{epic.Total}). Nothing left to do there.";
        }

        return waiting.Count > 0
            ? $"Nothing is ready for you right now. Waiting: {string.Join("; ", waiting.Take(3).Select(w => $"{w.Key} {w.Reason}"))}. You will get a message from {SystemAgents.Coordinator} when something becomes ready; meanwhile help unblock (answer questions, review) or stop."
            : "Nothing is ready for your roles. Ask your human or the team what to do next, or stop.";
    }

    private sealed record CompletionOutcome(WorkItem Item, WorkClaim Claim, IReadOnlyList<PlannedItem> Unblocked, EpicProgress? EpicCompleted, bool Replayed, bool InReview = false);

    private sealed record ParkOutcome(WorkItem Item, bool Replayed);

    private sealed record ReviewOutcome(WorkItem Item, string Agent, Guid ReviewId, IReadOnlyList<PlannedItem> Unblocked, EpicProgress? EpicCompleted);
}
