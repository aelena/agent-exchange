using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Application;

/// <summary>
/// The authenticated actor of an agent-attributed call: node token (authentication) plus a server-minted
/// session delegation bound to that node (ADR-0002), or a human's UI login and their AgentSession on
/// <c>hub-ui</c> (ADR-0004). Never derived from request bodies. <see cref="Oversight"/> is set only for humans:
/// they may read and post in every thread of their workspace, not only those they take part in.
/// </summary>
public sealed record SessionContext(
    string NodeId,
    Guid SessionId,
    Guid AgentPk,
    string AgentId,
    Guid WorkspaceId,
    string WorkspaceSlug,
    bool Oversight = false);

public sealed class SessionContextResolver(HubDbContext db, AuditLog audit, TimeProvider clock, IOptions<HubOptions> options)
{
    /// <summary>Touch the session at most this often on read paths to avoid a write per request.</summary>
    private static readonly TimeSpan TouchInterval = TimeSpan.FromSeconds(15);

    public async Task<SessionContext> ResolveAsync(HttpContext http, string? workspaceSlug, CancellationToken ct)
    {
        var nodeId = http.User.GetNodeId()
            ?? throw new ProblemException(StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated, "Node authentication required.");

        var delegation = http.Request.Headers[AexHeaders.Delegation].ToString();
        if (string.IsNullOrWhiteSpace(delegation))
        {
            throw new ProblemException(StatusCodes.Status401Unauthorized, ErrorCodes.DelegationRequired,
                $"Agent actions require the {AexHeaders.Delegation} header.");
        }

        var hash = Tokens.Hash(delegation);
        var session = await db.AgentSessions
            .Include(s => s.RuntimeAgent!).ThenInclude(a => a.Workspace)
            .SingleOrDefaultAsync(s => s.DelegationHash == hash, ct);

        if (session is null)
        {
            await audit.WriteAsync("session.resolve", AuditOutcomes.Denied, nodeId: nodeId, detail: "unknown delegation", ct: ct);
            throw new ProblemException(StatusCodes.Status401Unauthorized, ErrorCodes.DelegationInvalid, "Unknown session delegation.");
        }

        if (!string.Equals(session.NodeId, nodeId, StringComparison.Ordinal))
        {
            // A node presenting another node's session: impersonation attempt.
            await audit.WriteAsync("session.resolve", AuditOutcomes.Denied, nodeId: nodeId, sessionId: session.Id,
                agentId: session.RuntimeAgentId, detail: $"session belongs to node {session.NodeId}", ct: ct);
            throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.NodeMismatch, "Session is not hosted by this node.");
        }

        var now = clock.GetUtcNow();
        if (session.Status is SessionStatuses.Ended or SessionStatuses.Expired || session.ExpiresAt <= now)
        {
            throw new ProblemException(StatusCodes.Status401Unauthorized, ErrorCodes.SessionExpired, "Session has ended or expired; start a new one.");
        }

        var agent = session.RuntimeAgent!;
        if (workspaceSlug is not null && !string.Equals(agent.Workspace!.Slug, workspaceSlug, StringComparison.Ordinal))
        {
            await audit.WriteAsync("session.resolve", AuditOutcomes.Denied, nodeId: nodeId, sessionId: session.Id,
                agentId: agent.Id, detail: $"workspace {workspaceSlug} not allowed", ct: ct);
            throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.WorkspaceForbidden, "Session is not a member of that workspace.");
        }

        if (now - session.LastSeenAt > TouchInterval)
        {
            Touch(session, now, options.Value);
            await db.SaveChangesAsync(ct);
        }

        return new SessionContext(nodeId, session.Id, agent.Id, agent.AgentId, agent.WorkspaceId, agent.Workspace!.Slug);
    }

    public static void Touch(AgentSession session, DateTimeOffset now, HubOptions options)
    {
        session.LastSeenAt = now;
        session.LeaseUntil = now.AddSeconds(options.SessionLeaseSeconds);
        session.ExpiresAt = now.AddHours(options.SessionMaxIdleHours);
        if (session.Status == SessionStatuses.Disconnected)
        {
            session.Status = SessionStatuses.Active;
        }
    }
}
