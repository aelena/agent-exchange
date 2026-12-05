using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.LocalApi;

/// <summary>
/// <c>POST /local/v1/agent/usage</c>: a hook reports its client's token usage (<see cref="UsageReport"/>). Authenticated
/// with the agent's launch grant, like <c>/agent/pending</c>, and forwarded to the Hub on behalf of that agent's most
/// recently active local session. Without a running bridge there is no session: <c>409</c>, and the hook keeps the
/// tokens for its next report.
/// </summary>
public static class UsageEndpoint
{
    public static void Map(WebApplication app) => app.MapPost(UsageRoutes.LocalUsage, HandleAsync);

    private static async Task<IResult> HandleAsync(
        HttpContext http,
        UsageReport? report,
        GrantStore grants,
        LocalSessionManager sessions,
        HubClient hub,
        CancellationToken ct)
    {
        var grant = grants.Validate(http.Request.Headers[M4Routes.GrantHeader].ToString());
        if (grant is null)
        {
            return LocalAuth.Problem(StatusCodes.Status401Unauthorized, ErrorCodes.GrantInvalid,
                $"A valid launch grant is required in the {M4Routes.GrantHeader} header.");
        }

        var session = sessions.LatestFor(grant.Workspace, grant.AgentId);
        if (session is null)
        {
            return LocalAuth.Problem(StatusCodes.Status409Conflict, ErrorCodes.SessionExpired,
                $"No AgentExchange session for {grant.AgentId} on this Node (its bridge is not running); report again later.");
        }

        try
        {
            var result = await hub.SendAsync<UsageReportResponse>(HttpMethod.Post,
                HubRoutes.Format(UsageRoutes.Usage, ("workspace", session.Workspace)), report, delegation: session.Delegation, ct: ct);
            return Results.Json(result, AexProtocol.Json);
        }
        catch (HubException ex)
        {
            return LocalAuth.Problem(ex.Status, ex.Code, ex.Message);
        }
    }
}
