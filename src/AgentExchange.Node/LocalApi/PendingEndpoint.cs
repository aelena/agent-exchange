using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.LocalApi;

/// <summary>
/// <c>GET /local/v1/agent/pending?wait=&amp;since=</c> for an agent's Claude Code hooks (ADR-0006). Authenticated with the
/// agent's launch grant (<c>X-AEX-Grant</c>), read-only, and answered on behalf of that agent's most recently active
/// local session (the bridge of the Claude whose hook is asking). With <c>wait</c> it blocks until the Node is told of
/// new mail for the agent after <c>since</c> (the SignalR hint path, so within about a second) or the wait ends.
/// It never marks anything read and never starts a Hub session of its own.
/// </summary>
public static class PendingEndpoint
{
    private const int MaxItems = 10;

    public static void Map(WebApplication app) => app.MapGet(M4Routes.LocalPending, HandleAsync);

    private static async Task<IResult> HandleAsync(
        HttpContext http,
        GrantStore grants,
        LocalSessionManager sessions,
        NodeStatusTracker status,
        HubClient hub,
        TimeProvider clock,
        int? wait,
        long? since,
        CancellationToken ct)
    {
        var grant = grants.Validate(http.Request.Headers[M4Routes.GrantHeader].ToString());
        if (grant is null)
        {
            return LocalAuth.Problem(StatusCodes.Status401Unauthorized, ErrorCodes.GrantInvalid,
                $"A valid launch grant is required in the {M4Routes.GrantHeader} header.");
        }

        var woken = false;
        var waitSeconds = Math.Clamp(wait ?? 0, 0, M4Routes.MaxWaitSeconds);
        if (waitSeconds > 0 && since is { } from)
        {
            woken = await status.WaitForMailAsync(grant.Workspace, grant.AgentId, from, TimeSpan.FromSeconds(waitSeconds), ct);
        }

        var version = status.MailVersion(grant.Workspace, grant.AgentId);
        var session = sessions.LatestFor(grant.Workspace, grant.AgentId);
        if (session is null)
        {
            // No bridge running for this agent on this Node: nothing to read on its behalf.
            return Results.Json(Summary(grant, false, false, 0, [], [], version, woken, clock, status), AexProtocol.Json);
        }

        try
        {
            var inbox = await hub.SendAsync<InboxPage>(HttpMethod.Get,
                HubRoutes.Format(HubRoutes.Inbox, ("workspace", session.Workspace)) + $"?unread=true&limit={MaxItems}",
                delegation: session.Delegation, ct: ct, purpose: AexHeaders.HookPeekPurpose);
            var loops = await hub.SendAsync<OpenLoopsResponse>(HttpMethod.Get,
                HubRoutes.Format(HubRoutes.OpenLoops, ("workspace", session.Workspace)), delegation: session.Delegation, ct: ct);

            var work = await DigestAsync(hub, session, ct);
            var unread = inbox.Messages.Select(m => new PendingItem(m.MessageId, m.ThreadId, m.FromAgentId, m.FromKind, m.Subject, m.Type, m.WorkItemKey, m.CreatedAt)).ToList();
            var awaiting = loops.AwaitingYou.Take(MaxItems).Select(l => new PendingItem(l.MessageId, l.ThreadId, l.FromAgentId,
                l.FromAgentId.StartsWith(SystemNodes.HumanAgentPrefix, StringComparison.Ordinal) ? ParticipantKinds.Human : ParticipantKinds.Agent,
                l.Subject, l.Type, l.WorkItemKey, l.CreatedAt)).ToList();
            return Results.Json(Summary(grant, true, true, unread.Count, unread, awaiting, version, woken, clock, status) with { Work = work }, AexProtocol.Json);
        }
        catch (HubException ex) when (ex.IsUnavailable || ex.Status >= 500)
        {
            return Results.Json(Summary(grant, true, false, 0, [], [], version, woken, clock, status), AexProtocol.Json);
        }
    }

    /// <summary>Ready work in the agent's epics (ADR-0008); null when the Hub doesn't have it (older Hub, or an error).</summary>
    private static async Task<WorkDigest?> DigestAsync(HubClient hub, LocalSession session, CancellationToken ct)
    {
        try
        {
            return await hub.SendAsync<WorkDigest>(HttpMethod.Get, HubRoutes.Format(M4b2Routes.WorkDigest, ("workspace", session.Workspace)),
                delegation: session.Delegation, ct: ct, purpose: AexHeaders.HookPeekPurpose);
        }
        catch (HubException ex) when (ex.Status is 404 or >= 500 || ex.IsUnavailable)
        {
            return null;
        }
    }

    private static PendingSummary Summary(GrantRecord grant, bool session, bool hubReachable, int unread,
        IReadOnlyList<PendingItem> unreadItems, IReadOnlyList<PendingItem> awaiting, long version, bool woken, TimeProvider clock, NodeStatusTracker status) =>
        new(grant.Workspace, grant.AgentId, session, hubReachable, unread, unreadItems, awaiting, version, woken, clock.GetUtcNow(),
            StopRequested: status.StopRequested(grant.Workspace, grant.AgentId) is not null);
}
