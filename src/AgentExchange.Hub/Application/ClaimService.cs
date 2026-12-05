using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Leased, fenced work claims (PROTOCOL §5). Every command takes the event append lock first, then the row
/// lock (<c>SELECT … FOR UPDATE</c>) on the work item or claim; the partial unique index on active claims is a
/// second line of defence. Time comes only from the injected <see cref="TimeProvider"/>.
/// </summary>
public sealed class ClaimService(
    HubDbContext db,
    CommandRunner runner,
    IdempotencyStore idempotency,
    EventStore events,
    AuditLog audit,
    TimeProvider clock)
{
    public async Task<ClaimDto> AcquireAsync(SessionContext ctx, string workItemKey, ClaimRequest? request, string? idempotencyKey, CancellationToken ct)
    {
        var key = CommandValidation.RequireIdempotencyKey(idempotencyKey);
        request ??= new ClaimRequest();
        var scope = CommandValidation.ValidateScope(request.Scope);
        var ttl = CommandValidation.ValidateTtl(request.TtlSeconds);
        var hash = RequestHash.Compute(IdempotencyStore.ClaimOperation, new { workspace = ctx.WorkspaceSlug, workItemKey, scope, ttl });

        try
        {
            return await runner.RunAsync(async token =>
            {
                var replay = await idempotency.FindAsync<ClaimDto>(ctx.AgentPk, IdempotencyStore.ClaimOperation, key, hash, token);
                if (replay is not null)
                {
                    return replay with { Replayed = true };
                }

                var item = (await db.WorkItems
                        .FromSqlInterpolated($"SELECT * FROM work_items WHERE \"WorkspaceId\" = {ctx.WorkspaceId} AND \"Key\" = {workItemKey} FOR UPDATE")
                        .ToListAsync(token))
                    .SingleOrDefault()
                    ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Work item '{workItemKey}' not found.");

                // Parked on a human (ADR-0009): only a human's reply or Resume makes it claimable again, even for its agent.
                if (scope == ClaimScopes.Work && item.ParkedAt is not null)
                {
                    throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.ClaimConflict,
                        $"{workItemKey} is waiting for {item.WaitingOn ?? "a human"} ({item.WaitingReason}), parked by {item.ParkedBy}. " +
                        "It becomes ready again when a human replies in its thread or presses Resume; take other work meanwhile.");
                }

                var now = clock.GetDbNow();
                var active = await db.Claims.SingleOrDefaultAsync(c => c.WorkItemId == item.Id && c.Scope == scope && c.State == ClaimStates.Active, token);
                if (active is not null)
                {
                    if (active.LeaseUntil <= now)
                    {
                        await ExpireAsync(ctx, active, now, token);
                        // Persist the transition before inserting the successor so the partial unique index never
                        // sees two active rows, whatever order EF would batch the commands in.
                        await db.SaveChangesAsync(token);
                    }
                    else if (active.OwnerAgentId == ctx.AgentPk)
                    {
                        var existing = ToDto(ctx, active, ctx.AgentId) with { Replayed = true };
                        idempotency.Record(ctx.AgentPk, IdempotencyStore.ClaimOperation, key, hash, existing);
                        return existing;
                    }
                    else
                    {
                        var holder = await AgentIdAsync(active.OwnerAgentId, token);
                        await audit.WriteAsync("claim.acquire", AuditOutcomes.Denied, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                            agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"{workItemKey}/{scope} held by {holder}", ct: token);
                        throw Conflict(workItemKey, scope, holder, active.LeaseUntil);
                    }
                }

                item.FencingCounter++;
                var claim = new WorkClaim
                {
                    Id = Guid.CreateVersion7(),
                    WorkspaceId = ctx.WorkspaceId,
                    WorkItemId = item.Id,
                    WorkItemKey = item.Key,
                    Scope = scope,
                    OwnerAgentId = ctx.AgentPk,
                    OwnerSessionId = ctx.SessionId,
                    FencingToken = item.FencingCounter,
                    State = ClaimStates.Active,
                    TtlSeconds = ttl,
                    AcquiredAt = now,
                    LeaseUntil = now.AddSeconds(ttl),
                };
                db.Claims.Add(claim);
                await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.ClaimAcquired, workItemKey: item.Key, refId: claim.Id, ct: token);
                db.AuditEvents.Add(audit.Create("claim.acquire", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                    agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"claim={claim.Id} {item.Key}/{scope} token={claim.FencingToken}"));

                var dto = ToDto(ctx, claim, ctx.AgentId);
                idempotency.Record(ctx.AgentPk, IdempotencyStore.ClaimOperation, key, hash, dto);
                return dto;
            }, ct);
        }
        catch (DbUpdateException ex) when (CommandRunner.IsUniqueViolation(ex, HubDbContext.ActiveClaimIndex))
        {
            // Second line of defence: the row lock should make this unreachable.
            throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.ClaimConflict,
                $"Work item '{workItemKey}' scope '{scope}' is already claimed.");
        }
    }

    public Task<ClaimDto> RenewAsync(SessionContext ctx, Guid claimId, FencedRequest? request, CancellationToken ct) =>
        FencedAsync(ctx, claimId, request, release: false, ct);

    public Task<ClaimDto> ReleaseAsync(SessionContext ctx, Guid claimId, FencedRequest? request, CancellationToken ct) =>
        FencedAsync(ctx, claimId, request, release: true, ct);

    private async Task<ClaimDto> FencedAsync(SessionContext ctx, Guid claimId, FencedRequest? request, bool release, CancellationToken ct)
    {
        if (request is null)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body with fencingToken is required.");
        }

        int? ttl = request.TtlSeconds is { } requested ? CommandValidation.ValidateTtl(requested) : null;
        var action = release ? "claim.release" : "claim.renew";

        var (dto, failure) = await runner.RunAsync<(ClaimDto? Dto, ProblemException? Failure)>(async token =>
        {
            var claim = (await db.Claims
                    .FromSqlInterpolated($"SELECT * FROM claims WHERE \"Id\" = {claimId} AND \"WorkspaceId\" = {ctx.WorkspaceId} FOR UPDATE")
                    .ToListAsync(token))
                .SingleOrDefault()
                ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Claim '{claimId}' not found.");

            if (claim.OwnerAgentId != ctx.AgentPk)
            {
                await audit.WriteAsync(action, AuditOutcomes.Denied, nodeId: ctx.NodeId, sessionId: ctx.SessionId, agentId: ctx.AgentPk,
                    workspaceId: ctx.WorkspaceId, detail: $"claim {claim.Id} is owned by another agent", ct: token);
                throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.ClaimNotOwned, "The claim is owned by another agent.");
            }

            var counter = await db.WorkItems.Where(w => w.Id == claim.WorkItemId).Select(w => w.FencingCounter).SingleAsync(token);
            if (request.FencingToken != claim.FencingToken || (claim.State != ClaimStates.Active && counter > claim.FencingToken))
            {
                throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.StaleFencingToken,
                    $"Fencing token {request.FencingToken} is stale; the current token for '{claim.WorkItemKey}' is {counter}.");
            }

            if (claim.State != ClaimStates.Active)
            {
                throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.ClaimExpired,
                    $"Claim '{claim.Id}' is {claim.State}; acquire a new claim.");
            }

            var now = clock.GetDbNow();
            if (claim.LeaseUntil <= now)
            {
                // The lease lapsed without a takeover: record the expiry (committed), then refuse.
                await ExpireAsync(ctx, claim, now, token);
                return (null, new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.ClaimExpired,
                    $"Claim '{claim.Id}' lease ended at {claim.LeaseUntil:O}; acquire a new claim."));
            }

            string type;
            if (release)
            {
                claim.State = ClaimStates.Released;
                claim.EndedAt = now;
                type = EventTypes.ClaimReleased;
            }
            else
            {
                claim.LeaseUntil = now.AddSeconds(ttl ?? claim.TtlSeconds);
                type = EventTypes.ClaimRenewed;
            }

            await events.AppendAsync(db, ctx.WorkspaceId, type, workItemKey: claim.WorkItemKey, refId: claim.Id, ct: token);
            db.AuditEvents.Add(audit.Create(action, AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"claim={claim.Id} token={claim.FencingToken}"));
            return (ToDto(ctx, claim, ctx.AgentId), null);
        }, ct);

        return failure is null ? dto! : throw failure;
    }

    /// <summary>Mark a lapsed active claim expired and emit <c>claim.expired</c>. Caller holds the append lock.</summary>
    private async Task ExpireAsync(SessionContext ctx, WorkClaim claim, DateTimeOffset now, CancellationToken ct)
    {
        claim.State = ClaimStates.Expired;
        claim.EndedAt = now;
        await events.AppendAsync(db, claim.WorkspaceId, EventTypes.ClaimExpired, workItemKey: claim.WorkItemKey, refId: claim.Id, ct: ct);
        db.AuditEvents.Add(audit.Create("claim.expire", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
            agentId: claim.OwnerAgentId, workspaceId: claim.WorkspaceId, detail: $"claim={claim.Id} token={claim.FencingToken} lease={claim.LeaseUntil:O}"));
    }

    private Task<string> AgentIdAsync(Guid agentPk, CancellationToken ct) =>
        db.RuntimeAgents.Where(a => a.Id == agentPk).Select(a => a.AgentId).SingleAsync(ct);

    private static ProblemException Conflict(string workItemKey, string scope, string holder, DateTimeOffset leaseUntil) =>
        new(StatusCodes.Status409Conflict, ErrorCodes.ClaimConflict,
            $"Work item '{workItemKey}' scope '{scope}' is claimed by {holder} until {leaseUntil:O}.");

    public static ClaimDto ToDto(SessionContext ctx, WorkClaim claim, string ownerAgentId) => new(
        claim.Id,
        ctx.WorkspaceSlug,
        claim.WorkItemKey,
        claim.Scope,
        ownerAgentId,
        claim.OwnerSessionId,
        claim.FencingToken,
        claim.State,
        claim.AcquiredAt,
        claim.LeaseUntil);
}
