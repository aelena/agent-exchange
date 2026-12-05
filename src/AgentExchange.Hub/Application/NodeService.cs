using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using AgentExchange.Hub.Realtime;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Application;

/// <summary>Node registration, presence and session delegation (spec §6, ADR-0002).</summary>
public sealed class NodeService(
    HubDbContext db,
    AuditLog audit,
    TimeProvider clock,
    NodeConnectionTracker connections,
    HubActivity activity,
    IOptions<HubOptions> options)
{
    private HubOptions Options => options.Value;

    public async Task<NodeConnectResponse> ConnectAsync(string nodeId, NodeConnectRequest request, CancellationToken ct)
    {
        var node = await LoadNodeAsync(nodeId, ct);
        var now = clock.GetUtcNow();
        node.LastConnectedAt = now;
        node.LastSeenAt = now;
        node.PresenceLeaseUntil = now.AddSeconds(Options.NodePresenceLeaseSeconds);
        node.NodeVersion = Truncate(request.NodeVersion, 50);
        node.Os = Truncate(request.Os, 200);
        if (!string.IsNullOrWhiteSpace(request.DeviceAlias))
        {
            node.DeviceAlias = Truncate(request.DeviceAlias, 200);
        }

        db.AuditEvents.Add(audit.Create("node.connect", AuditOutcomes.Allowed, nodeId: nodeId));
        await db.SaveChangesAsync(ct);

        return new NodeConnectResponse(
            node.Id,
            node.Owner!.Handle,
            await HostedAgentsAsync(nodeId, ct),
            await EventStore.GetFrontierAsync(db, ct),
            now,
            Options.NodeHeartbeatSeconds);
    }

    public async Task<LeaseResponse> HeartbeatAsync(string nodeId, CancellationToken ct)
    {
        var node = await LoadNodeAsync(nodeId, ct);
        var now = clock.GetUtcNow();
        node.LastSeenAt = now;
        node.PresenceLeaseUntil = now.AddSeconds(Options.NodePresenceLeaseSeconds);
        await db.SaveChangesAsync(ct);
        return new LeaseResponse(node.PresenceLeaseUntil.Value);
    }

    public async Task<NodeStatusResponse> StatusAsync(string nodeId, CancellationToken ct)
    {
        var node = await LoadNodeAsync(nodeId, ct);
        var now = clock.GetUtcNow();
        var sessions = await db.AgentSessions.AsNoTracking()
            .Where(s => s.NodeId == nodeId && s.Status != SessionStatuses.Ended && s.Status != SessionStatuses.Expired && s.ExpiresAt > now)
            .OrderBy(s => s.StartedAt)
            .Select(s => new { s, s.RuntimeAgent!.AgentId, s.RuntimeAgent.Workspace!.Slug })
            .ToListAsync(ct);

        return new NodeStatusResponse(
            node.Id,
            node.Owner!.Handle,
            Presence(node, now),
            node.LastSeenAt,
            connections.IsConnected(node.Id),
            await HostedAgentsAsync(nodeId, ct),
            sessions.Select(x => ToSummary(x.s, x.Slug, x.AgentId, now)).ToList());
    }

    public async Task<StartSessionResponse> StartSessionAsync(string nodeId, StartSessionRequest request, CancellationToken ct)
    {
        var agent = await db.NodeEnrollments
            .Where(e => e.NodeId == nodeId
                && e.RuntimeAgent!.AgentId == request.AgentId
                && e.RuntimeAgent.Workspace!.Slug == request.Workspace)
            .Select(e => e.RuntimeAgent!)
            .SingleOrDefaultAsync(ct);

        if (agent is null)
        {
            await audit.WriteAsync("session.start", AuditOutcomes.Denied, nodeId: nodeId,
                detail: $"agent {request.Workspace}:{request.AgentId} not enrolled for node", ct: ct);
            throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.AgentNotHosted,
                $"Node '{nodeId}' is not enrolled to host agent '{request.AgentId}' in workspace '{request.Workspace}'.");
        }

        var now = clock.GetUtcNow();
        var delegation = Tokens.NewDelegationToken();
        var session = new AgentSession
        {
            Id = Guid.CreateVersion7(),
            RuntimeAgentId = agent.Id,
            WorkspaceId = agent.WorkspaceId,
            NodeId = nodeId,
            DelegationHash = Tokens.Hash(delegation),
            RuntimeRef = Truncate(request.RuntimeRef, 200),
            StartedAt = now,
        };
        SessionContextResolver.Touch(session, now, Options);
        db.AgentSessions.Add(session);
        db.AuditEvents.Add(audit.Create("session.start", AuditOutcomes.Allowed, nodeId: nodeId, sessionId: session.Id,
            agentId: agent.Id, workspaceId: agent.WorkspaceId));
        await db.SaveChangesAsync(ct);
        activity.SessionStarted(nodeId, agent.AgentId, session.Id);

        return new StartSessionResponse(session.Id, request.Workspace, agent.AgentId, nodeId, delegation, session.LeaseUntil);
    }

    public async Task<LeaseResponse> SessionHeartbeatAsync(SessionContext ctx, Guid sessionId, CancellationToken ct)
    {
        var session = await RequireOwnSessionAsync(ctx, sessionId, ct);
        SessionContextResolver.Touch(session, clock.GetUtcNow(), Options);
        await db.SaveChangesAsync(ct);
        return new LeaseResponse(session.LeaseUntil);
    }

    public async Task EndSessionAsync(SessionContext ctx, Guid sessionId, CancellationToken ct)
    {
        var session = await RequireOwnSessionAsync(ctx, sessionId, ct);
        var now = clock.GetUtcNow();
        session.Status = SessionStatuses.Ended;
        session.EndedAt = now;
        session.LeaseUntil = now;
        db.AuditEvents.Add(audit.Create("session.end", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: session.Id,
            agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId));
        await db.SaveChangesAsync(ct);
        activity.SessionEnded(ctx);
    }

    public async Task<IReadOnlyList<AgentRef>> HostedAgentsAsync(string nodeId, CancellationToken ct) =>
        await db.NodeEnrollments.AsNoTracking()
            .Where(e => e.NodeId == nodeId)
            .OrderBy(e => e.RuntimeAgent!.Workspace!.Slug).ThenBy(e => e.RuntimeAgent!.AgentId)
            .Select(e => new AgentRef(e.RuntimeAgent!.Workspace!.Slug, e.RuntimeAgent.AgentId))
            .ToListAsync(ct);

    public static string Presence(Node node, DateTimeOffset now) =>
        node.PresenceLeaseUntil is { } lease && lease > now ? "online" : "offline";

    public static SessionSummary ToSummary(AgentSession s, string workspace, string agentId, DateTimeOffset now) => new(
        s.Id,
        workspace,
        agentId,
        s.NodeId,
        s.Status == SessionStatuses.Active && s.LeaseUntil <= now ? SessionStatuses.Disconnected : s.Status,
        s.StartedAt,
        s.LastSeenAt,
        s.LeaseUntil);

    private async Task<Node> LoadNodeAsync(string nodeId, CancellationToken ct) =>
        await db.Nodes.Include(n => n.Owner).SingleOrDefaultAsync(n => n.Id == nodeId, ct)
            ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NodeNotEnrolled, $"Node '{nodeId}' is not enrolled.");

    private async Task<AgentSession> RequireOwnSessionAsync(SessionContext ctx, Guid sessionId, CancellationToken ct)
    {
        if (ctx.SessionId != sessionId)
        {
            // The delegation presented must be the session's own; one session cannot manage another.
            await audit.WriteAsync("session.manage", AuditOutcomes.Denied, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                detail: $"attempted to manage session {sessionId}", ct: ct);
            throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.DelegationInvalid, "Delegation does not match the session.");
        }

        return await db.AgentSessions.SingleAsync(s => s.Id == sessionId, ct);
    }

    private static string? Truncate(string? value, int max) =>
        value is null ? null : value.Length <= max ? value : value[..max];
}
