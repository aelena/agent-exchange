using System.Security.Claims;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Application;

/// <summary>A successful UI login: who logged in and the id that ties the cookie to its hub-ui sessions.</summary>
public sealed record HumanLogin(Guid PrincipalId, string Handle, Guid TokenId, Guid LoginId, UiMe Me);

/// <summary>
/// Human participants' UI logins (ADR-0004). A UI token is exchanged for a cookie; every login gets its own
/// AgentSession on <see cref="SystemNodes.HubUi"/> per workspace (tagged <c>RuntimeRef = ui-login:&lt;loginId&gt;</c>),
/// so messages are attributed session → agent → node exactly as an agent's are. The sessions' delegation tokens
/// are discarded at creation: nothing but the cookie can act through them, and <c>hub-ui</c> has no usable node
/// credential, so node routes can never reach them.
/// </summary>
public sealed class HumanSessions(HubDbContext db, AuditLog audit, TimeProvider clock, HubActivity activity, IOptions<HubOptions> options)
{
    public const string PrincipalClaim = "aex:human";
    public const string HandleClaim = "aex:handle";
    public const string TokenClaim = "aex:ui-token";
    public const string LoginClaim = "aex:ui-login";

    private const string RuntimeRefPrefix = "ui-login:";
    private static readonly TimeSpan TouchInterval = TimeSpan.FromSeconds(15);

    /// <summary>Validate a UI token and start the login's sessions. Failures are audited and return 401.</summary>
    public async Task<HumanLogin> LoginAsync(UiLoginRequest? request, CancellationToken ct)
    {
        var token = request?.Token?.Trim();
        if (string.IsNullOrEmpty(token) || token.Length > 200)
        {
            throw await RefuseAsync("missing token", ErrorCodes.Unauthenticated, "A UI token is required.", ct);
        }

        if (!token.StartsWith(UiAuth.TokenPrefix, StringComparison.Ordinal))
        {
            // Node tokens, delegations, grants and the admin token are never accepted here.
            throw await RefuseAsync("not a UI token", M3ErrorCodes.NotAHuman, "Only a human's UI token (aexh_…) can log in to the chat room.", ct);
        }

        var hash = Tokens.Hash(token);
        var row = await db.HumanTokens.Include(t => t.Principal).SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (row is null || row.Revoked || row.Principal is not { Kind: PrincipalKinds.Human })
        {
            throw await RefuseAsync(row is null ? "unknown token" : row.Revoked ? $"revoked token of {row.Principal?.Handle}" : "not a human principal",
                ErrorCodes.Unauthenticated, "Invalid or revoked UI token.", ct);
        }

        var agents = await HumanAgentsAsync(row.PrincipalId, ct);
        if (agents.Count == 0)
        {
            throw await RefuseAsync($"{row.Principal.Handle} has no workspace", M3ErrorCodes.NotAHuman, "This human is not a member of any workspace.", ct);
        }

        var now = clock.GetUtcNow();
        row.LastUsedAt = now;
        var loginId = Guid.CreateVersion7();
        foreach (var agent in agents)
        {
            StartSession(agent, loginId, now);
        }

        db.AuditEvents.Add(audit.Create("ui.login", AuditOutcomes.Allowed, nodeId: SystemNodes.HubUi,
            detail: $"human={row.Principal.Handle} login={loginId}"));
        await db.SaveChangesAsync(ct);
        activity.HumanLoggedIn(row.Principal.Handle, agents.Select(a => a.Workspace!.Slug));

        var displayName = agents.Select(a => a.DisplayName).FirstOrDefault(d => d is not null);
        var me = new UiMe(row.Principal.Handle, displayName, agents.Select(a => new AgentRef(a.Workspace!.Slug, a.AgentId)).ToList());
        return new HumanLogin(row.PrincipalId, row.Principal.Handle, row.Id, loginId, me);
    }

    public static ClaimsPrincipal ToClaimsPrincipal(HumanLogin login, string scheme) => new(new ClaimsIdentity(
        [
            new Claim(PrincipalClaim, login.PrincipalId.ToString()),
            new Claim(HandleClaim, login.Handle),
            new Claim(TokenClaim, login.TokenId.ToString()),
            new Claim(LoginClaim, login.LoginId.ToString()),
        ],
        scheme));

    /// <summary>End this login's sessions (presence goes offline at once).</summary>
    public async Task LogoutAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var (_, loginId, handle) = ReadClaims(user);
        var now = clock.GetUtcNow();
        var runtimeRef = RuntimeRefPrefix + loginId;
        var sessions = await db.AgentSessions
            .Where(s => s.NodeId == SystemNodes.HubUi && s.RuntimeRef == runtimeRef && s.Status != SessionStatuses.Ended)
            .ToListAsync(ct);
        foreach (var session in sessions)
        {
            session.Status = SessionStatuses.Ended;
            session.EndedAt = now;
            session.LeaseUntil = now;
        }

        db.AuditEvents.Add(audit.Create("ui.logout", AuditOutcomes.Allowed, nodeId: SystemNodes.HubUi, detail: $"human={handle} login={loginId}"));
        await db.SaveChangesAsync(ct);
        activity.HumanLoggedOut(handle);
    }

    public async Task<UiMe> MeAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        var (principalId, _, handle) = ReadClaims(user);
        var agents = await HumanAgentsAsync(principalId, ct);
        var displayName = agents.Select(a => a.DisplayName).FirstOrDefault(d => d is not null);
        return new UiMe(handle, displayName, agents.Select(a => new AgentRef(a.Workspace!.Slug, a.AgentId)).ToList());
    }

    /// <summary>
    /// The human's acting context in <paramref name="workspace"/>: their <c>human/&lt;handle&gt;</c> agent and this
    /// login's live hub-ui session (re-created if it expired), with oversight. Not a member → <c>403 workspace_forbidden</c>.
    /// </summary>
    public async Task<SessionContext> ResolveAsync(ClaimsPrincipal user, string workspace, CancellationToken ct)
    {
        var (principalId, loginId, handle) = ReadClaims(user);
        var agent = await db.RuntimeAgents.Include(a => a.Workspace)
            .SingleOrDefaultAsync(a => a.OwnerPrincipalId == principalId && a.Kind == ParticipantKinds.Human && a.Workspace!.Slug == workspace, ct);
        if (agent is null)
        {
            await audit.WriteAsync("ui.resolve", AuditOutcomes.Denied, nodeId: SystemNodes.HubUi,
                detail: $"human={handle} workspace {workspace} not allowed", ct: ct);
            throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.WorkspaceForbidden, "You are not a member of that workspace.");
        }

        var now = clock.GetUtcNow();
        var runtimeRef = RuntimeRefPrefix + loginId;
        var session = await db.AgentSessions
            .Where(s => s.RuntimeAgentId == agent.Id && s.NodeId == SystemNodes.HubUi && s.RuntimeRef == runtimeRef
                && s.Status != SessionStatuses.Ended && s.Status != SessionStatuses.Expired && s.ExpiresAt > now)
            .OrderByDescending(s => s.StartedAt)
            .FirstOrDefaultAsync(ct);
        if (session is null)
        {
            session = StartSession(agent, loginId, now);
            await db.SaveChangesAsync(ct);
        }
        else if (now - session.LastSeenAt > TouchInterval)
        {
            SessionContextResolver.Touch(session, now, options.Value);
            await db.SaveChangesAsync(ct);
        }

        return new SessionContext(SystemNodes.HubUi, session.Id, agent.Id, agent.AgentId, agent.WorkspaceId, agent.Workspace!.Slug, Oversight: true);
    }

    /// <summary>Keep a session's presence lease alive (the SSE stream calls this while it is open).</summary>
    public async Task TouchAsync(Guid sessionId, CancellationToken ct)
    {
        var session = await db.AgentSessions.SingleOrDefaultAsync(s => s.Id == sessionId && s.Status != SessionStatuses.Ended, ct);
        if (session is not null)
        {
            SessionContextResolver.Touch(session, clock.GetUtcNow(), options.Value);
            await db.SaveChangesAsync(ct);
        }
    }

    /// <summary>
    /// Cookie validation on every UI request: the token behind the cookie must still be valid, and the login must
    /// not have been logged out (cookies are stateless, so a copy kept after logout is refused here).
    /// </summary>
    public static async Task<bool> IsLoginValidAsync(HubDbContext db, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!Guid.TryParse(user.FindFirstValue(TokenClaim), out var tokenId)
            || !Guid.TryParse(user.FindFirstValue(PrincipalClaim), out var principalId)
            || !Guid.TryParse(user.FindFirstValue(LoginClaim), out var loginId))
        {
            return false;
        }

        var runtimeRef = RuntimeRefPrefix + loginId;
        return await db.HumanTokens.AnyAsync(t => t.Id == tokenId && t.PrincipalId == principalId && !t.Revoked, ct)
            && !await db.AgentSessions.AnyAsync(s => s.NodeId == SystemNodes.HubUi && s.Status == SessionStatuses.Ended && s.RuntimeRef == runtimeRef, ct);
    }

    private AgentSession StartSession(RuntimeAgent agent, Guid loginId, DateTimeOffset now)
    {
        var session = new AgentSession
        {
            Id = Guid.CreateVersion7(),
            RuntimeAgentId = agent.Id,
            WorkspaceId = agent.WorkspaceId,
            NodeId = SystemNodes.HubUi,
            // Never handed out: hub-ui sessions are reachable only through the UI cookie.
            DelegationHash = Tokens.Hash(Tokens.NewDelegationToken()),
            RuntimeRef = RuntimeRefPrefix + loginId,
            StartedAt = now,
        };
        SessionContextResolver.Touch(session, now, options.Value);
        db.AgentSessions.Add(session);
        db.AuditEvents.Add(audit.Create("session.start", AuditOutcomes.Allowed, nodeId: SystemNodes.HubUi, sessionId: session.Id,
            agentId: agent.Id, workspaceId: agent.WorkspaceId, detail: "ui login"));
        return session;
    }

    private async Task<List<RuntimeAgent>> HumanAgentsAsync(Guid principalId, CancellationToken ct) =>
        await db.RuntimeAgents.Include(a => a.Workspace)
            .Where(a => a.OwnerPrincipalId == principalId && a.Kind == ParticipantKinds.Human)
            .OrderBy(a => a.Workspace!.Slug)
            .ToListAsync(ct);

    private static (Guid PrincipalId, Guid LoginId, string Handle) ReadClaims(ClaimsPrincipal user) =>
        Guid.TryParse(user.FindFirstValue(PrincipalClaim), out var principalId)
        && Guid.TryParse(user.FindFirstValue(LoginClaim), out var loginId)
        && user.FindFirstValue(HandleClaim) is { } handle
            ? (principalId, loginId, handle)
            : throw new ProblemException(StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated, "Log in to the chat room first.");

    private async Task<ProblemException> RefuseAsync(string reason, string code, string detail, CancellationToken ct)
    {
        await audit.WriteAsync("ui.login", AuditOutcomes.Denied, nodeId: SystemNodes.HubUi, detail: reason, ct: ct);
        activity.LoginRefused(reason);
        return new ProblemException(StatusCodes.Status401Unauthorized, code, detail);
    }
}
