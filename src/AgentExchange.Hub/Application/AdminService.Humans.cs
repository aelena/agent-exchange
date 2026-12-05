using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

// Human participants (ADR-0004): a principal of kind human, one runtime agent `human/<handle>` per workspace
// enrolled to the built-in `hub-ui` node, and an operator-issued UI token (hash stored, shown once).
public sealed partial class AdminService
{
    /// <summary>
    /// Create a human or add workspaces to an existing one. Returns the new UI token for a new human or when
    /// <see cref="CreateHumanRequest.RotateToken"/> is set; otherwise <c>AlreadyExists</c> (the existing token is
    /// kept, the workspace agents are still ensured). Rotation revokes every previous token, which also ends
    /// existing UI logins at their next request.
    /// </summary>
    public async Task<(CreateHumanResponse? Response, bool AlreadyExists)> CreateHumanAsync(CreateHumanRequest request, CancellationToken ct)
    {
        RequireSlug(request.Handle, "human handle");
        if (string.Equals(request.Handle, SystemSeed.SystemPrincipal, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProblemException(StatusCodes.Status409Conflict, M3ErrorCodes.NotAHuman, $"'{request.Handle}' is reserved for the system.");
        }

        if (request.Workspaces is not { Count: > 0 })
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "At least one workspace is required.");
        }

        if (request.DisplayName is { Length: > 200 })
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Display name must be at most 200 characters.");
        }

        var workspaces = new List<Workspace>();
        foreach (var slug in request.Workspaces.Distinct(StringComparer.Ordinal))
        {
            workspaces.Add(await RequireWorkspaceAsync(slug, ct));
        }

        var now = clock.GetUtcNow();
        var principal = await db.Principals.SingleOrDefaultAsync(p => p.Handle == request.Handle, ct);
        if (principal is { Kind: not PrincipalKinds.Human })
        {
            throw new ProblemException(StatusCodes.Status409Conflict, M3ErrorCodes.NotAHuman,
                $"Principal '{request.Handle}' is a {principal.Kind} principal, not a human.");
        }

        if (principal is null)
        {
            principal = new Principal { Id = Guid.CreateVersion7(), Handle = request.Handle, Kind = PrincipalKinds.Human, CreatedAt = now };
            db.Principals.Add(principal);
        }

        var agentId = SystemNodes.HumanAgentPrefix + request.Handle;
        foreach (var ws in workspaces)
        {
            var agent = await db.RuntimeAgents.SingleOrDefaultAsync(a => a.WorkspaceId == ws.Id && a.AgentId == agentId, ct);
            if (agent is not null && (agent.Kind != ParticipantKinds.Human || agent.OwnerPrincipalId != principal.Id))
            {
                throw new ProblemException(StatusCodes.Status409Conflict, M3ErrorCodes.NotAHuman,
                    $"Agent '{agentId}' already exists in workspace '{ws.Slug}' and is not this human's participant identity.");
            }

            if (agent is null)
            {
                agent = new RuntimeAgent
                {
                    Id = Guid.CreateVersion7(),
                    WorkspaceId = ws.Id,
                    AgentId = agentId,
                    OwnerPrincipalId = principal.Id,
                    Kind = ParticipantKinds.Human,
                    Roles = [ParticipantKinds.Human],
                    Capabilities = ["messaging"],
                    CreatedAt = now,
                };
                db.RuntimeAgents.Add(agent);
            }

            agent.DisplayName = request.DisplayName ?? agent.DisplayName;
            if (!await db.NodeEnrollments.AnyAsync(e => e.NodeId == SystemNodes.HubUi && e.RuntimeAgentId == agent.Id, ct))
            {
                db.NodeEnrollments.Add(new NodeEnrollment { NodeId = SystemNodes.HubUi, RuntimeAgentId = agent.Id, GrantedAt = now });
            }
        }

        var activeTokens = await db.HumanTokens.Where(t => t.PrincipalId == principal.Id && !t.Revoked).ToListAsync(ct);
        string? token = null;
        if (activeTokens.Count == 0 || request.RotateToken)
        {
            foreach (var old in activeTokens)
            {
                old.Revoked = true;
            }

            token = UiAuth.TokenPrefix + Tokens.NewSecret();
            db.HumanTokens.Add(new HumanToken { Id = Guid.CreateVersion7(), PrincipalId = principal.Id, TokenHash = Tokens.Hash(token), CreatedAt = now });
        }

        var action = token is null ? "human.update" : activeTokens.Count > 0 ? "human.rotate" : "human.create";
        db.AuditEvents.Add(audit.Create(action, AuditOutcomes.Allowed,
            detail: $"human={request.Handle} workspaces={string.Join(',', workspaces.Select(w => w.Slug))}"));
        await db.SaveChangesAsync(ct);

        if (token is null)
        {
            return (null, true);
        }

        var agents = await db.RuntimeAgents.AsNoTracking()
            .Where(a => a.OwnerPrincipalId == principal.Id && a.Kind == ParticipantKinds.Human)
            .OrderBy(a => a.Workspace!.Slug)
            .Select(a => new AgentRef(a.Workspace!.Slug, a.AgentId))
            .ToListAsync(ct);
        return (new CreateHumanResponse(principal.Handle, agents, token), false);
    }

    /// <summary>
    /// Revoke every UI token of a human and end their chat-room logins now (presence goes offline, cookies stop
    /// working at their next request). The principal and their workspace agents are kept so message history keeps
    /// its author; <see cref="CreateHumanAsync"/> with <c>rotateToken</c> issues a new token. Idempotent: a human
    /// with nothing to revoke returns zeros. Unknown handle → <c>404 not_found</c>; a non-human principal →
    /// <c>409 not_a_human</c>.
    /// </summary>
    public async Task<RevokeHumanResponse> RevokeHumanAsync(string handle, CancellationToken ct)
    {
        RequireSlug(handle, "human handle");
        var principal = await db.Principals.SingleOrDefaultAsync(p => p.Handle == handle, ct)
            ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Unknown human '{handle}'.");
        if (principal.Kind != PrincipalKinds.Human)
        {
            throw new ProblemException(StatusCodes.Status409Conflict, M3ErrorCodes.NotAHuman,
                $"Principal '{handle}' is a {principal.Kind} principal, not a human.");
        }

        var now = clock.GetUtcNow();
        var tokens = await db.HumanTokens.Where(t => t.PrincipalId == principal.Id && !t.Revoked).ToListAsync(ct);
        foreach (var token in tokens)
        {
            token.Revoked = true;
        }

        var sessions = await db.AgentSessions
            .Where(s => s.NodeId == SystemNodes.HubUi && s.Status != SessionStatuses.Ended
                && db.RuntimeAgents.Any(a => a.Id == s.RuntimeAgentId && a.OwnerPrincipalId == principal.Id && a.Kind == ParticipantKinds.Human))
            .ToListAsync(ct);
        foreach (var session in sessions)
        {
            session.Status = SessionStatuses.Ended;
            session.EndedAt = now;
            session.LeaseUntil = now;
        }

        var logins = sessions.Select(s => s.RuntimeRef).Distinct(StringComparer.Ordinal).Count();
        db.AuditEvents.Add(audit.Create("human.revoke", AuditOutcomes.Allowed,
            detail: $"human={handle} tokens={tokens.Count} logins={logins}"));
        await db.SaveChangesAsync(ct);
        return new RevokeHumanResponse(principal.Handle, tokens.Count, logins);
    }
}
