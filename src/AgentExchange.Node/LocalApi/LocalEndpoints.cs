using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Terminal;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.LocalApi;

/// <summary>
/// The loopback API of PROTOCOL §6: operator routes (admin token), session bootstrap (launch grant) and
/// agent routes (local token) that forward to the Hub with the node token plus <em>that</em> session's
/// delegation. Hub answers — success or problem — are relayed byte for byte; transport failures become
/// <c>503 hub_unavailable</c>, never a fabricated success.
/// </summary>
public static class LocalEndpoints
{
    private static readonly HttpMethod Get = HttpMethod.Get;
    private static readonly HttpMethod Post = HttpMethod.Post;

    public static void Map(WebApplication app, string adminToken)
    {
        MapOperator(app, adminToken);
        app.MapPost(LocalRoutes.Sessions, StartSessionAsync);
        PendingEndpoint.Map(app);
        UsageEndpoint.Map(app);

        var agent = app.MapGroup(string.Empty).AddEndpointFilter(AuthenticateLocalTokenAsync);
        agent.MapPost(LocalRoutes.SessionHeartbeat, SessionHeartbeatAsync);
        agent.MapPost(LocalRoutes.SessionEnd, EndSessionAsync);
        agent.MapGet(LocalRoutes.WhoAmI, WhoAmIAsync);

        agent.MapGet(LocalRoutes.Agents, Handler(h => ForwardAsync(h, Get, HubRoutes.Agents)));
        agent.MapPost(LocalRoutes.Messages, Handler(h => ForwardAsync(h, Post, HubRoutes.Messages, requireIdempotencyKey: true)));
        agent.MapGet(LocalRoutes.Inbox, (HttpContext h, NodeStatusTracker status) =>
            ForwardAsync(h, Get, HubRoutes.Inbox, withQuery: true,
                onSuccess: s => status.ClearInboxHints(s.Workspace, s.AgentId)));
        agent.MapGet(LocalRoutes.Thread, (HttpContext h, string threadId) =>
            ForwardAsync(h, Get, HubRoutes.ThreadMessages, withQuery: true, values: [("threadId", threadId)]));
        agent.MapPost(LocalRoutes.ThreadReplies, (HttpContext h, string threadId) =>
            ForwardAsync(h, Post, HubRoutes.ThreadReplies, requireIdempotencyKey: true, values: [("threadId", threadId)]));
        agent.MapPost(LocalRoutes.MessageRead, (HttpContext h, string messageId) =>
            ForwardAsync(h, Post, HubRoutes.MessageRead, values: [("messageId", messageId)]));
        agent.MapPost(LocalRoutes.MessageAck, (HttpContext h, string messageId) =>
            ForwardAsync(h, Post, HubRoutes.MessageAck, values: [("messageId", messageId)]));
        agent.MapPost(ReactionRoutes.Local, (HttpContext h, string messageId) =>
            ForwardAsync(h, Post, ReactionRoutes.Hub, values: [("messageId", messageId)]));
        agent.MapGet(CatchUpRoutes.Local, (HttpContext h, NodeStatusTracker status) =>
            ForwardAsync(h, Get, CatchUpRoutes.Hub, withQuery: true));
        agent.MapGet(LocalRoutes.OpenLoops, Handler(h => ForwardAsync(h, Get, HubRoutes.OpenLoops)));
        agent.MapGet(LocalRoutes.WorkItems, Handler(h => ForwardAsync(h, Get, HubRoutes.WorkItems, withQuery: true)));
        agent.MapGet(LocalRoutes.WorkItem, (HttpContext h, string key) =>
            ForwardAsync(h, Get, HubRoutes.WorkItem, values: [("key", key)]));
        agent.MapPost(JiraCommentRoutes.LocalComments, (HttpContext h, string key) =>
            ForwardAsync(h, Post, JiraCommentRoutes.Comments, requireIdempotencyKey: true, values: [("key", key)]));
        agent.MapPost(LocalRoutes.WorkItemClaims, (HttpContext h, string key) =>
            ForwardAsync(h, Post, HubRoutes.WorkItemClaims, requireIdempotencyKey: true, emptyBody: "{}", values: [("key", key)]));
        agent.MapPost(LocalRoutes.ClaimRenew, (HttpContext h, string claimId) =>
            ForwardAsync(h, Post, HubRoutes.ClaimRenew, values: [("claimId", claimId)]));
        agent.MapPost(LocalRoutes.ClaimRelease, (HttpContext h, string claimId) =>
            ForwardAsync(h, Post, HubRoutes.ClaimRelease, values: [("claimId", claimId)]));

        // Workspace context (ADR-0005): the Hub holds the Jira/Confluence snapshot; the Node only relays it.
        agent.MapGet(M3Routes.LocalWorkspaceInfo, Handler(h => ForwardAsync(h, Get, M3Routes.WorkspaceInfo)));
        agent.MapGet(M3Routes.LocalScratchpad, Handler(h => ForwardAsync(h, Get, M3Routes.Scratchpad)));

        // Work model (ADR-0007): planning and completion happen on the Hub; the Node only relays.
        agent.MapPost(M4bRoutes.LocalWorkNext, Handler(h => ForwardAsync(h, Post, M4bRoutes.WorkNext, emptyBody: "{}")));
        agent.MapPost(M4bRoutes.LocalWorkComplete, (HttpContext h, string key) =>
            ForwardAsync(h, Post, M4bRoutes.WorkComplete, values: [("key", key)]));
        agent.MapGet(M4bRoutes.LocalEpic, (HttpContext h, string key) =>
            ForwardAsync(h, Get, M4bRoutes.Epic, values: [("key", key)]));
        agent.MapGet(M4bRoutes.LocalDecisions, Handler(h => ForwardAsync(h, Get, M4bRoutes.Decisions, withQuery: true)));

        // Supervision (ADR-0008): scratchpad changes are decided and applied on the Hub.
        agent.MapPost(M4b2Routes.LocalScratchpadChanges, Handler(h => ForwardAsync(h, Post, M4b2Routes.ScratchpadChanges)));
        agent.MapGet(M4b2Routes.LocalScratchpadChanges, Handler(h => ForwardAsync(h, Get, M4b2Routes.ScratchpadChanges, withQuery: true)));

        // Unattended runs (ADR-0009): parking, and the runner's own run record. The Hub decides; the Node relays.
        agent.MapPost(M4cRoutes.LocalWorkPark, (HttpContext h, string key) =>
            ForwardAsync(h, Post, M4cRoutes.WorkPark, values: [("key", key)]));
        agent.MapPost(M4cRoutes.LocalRuns, Handler(h => ForwardAsync(h, Post, M4cRoutes.Runs)));
        agent.MapGet(M4cRoutes.LocalRuns, Handler(h => ForwardAsync(h, Get, M4cRoutes.Runs)));
        agent.MapGet(M4cRoutes.LocalRun, (HttpContext h, string runId) =>
            ForwardAsync(h, Get, M4cRoutes.Run, values: [("runId", runId)]));
        agent.MapPost(M4cRoutes.LocalRun, (HttpContext h, string runId) =>
            ForwardAsync(h, Post, M4cRoutes.Run, values: [("runId", runId)]));
    }

    /// <summary>Marks a lambda as a route handler (so its IResult is executed), not a raw RequestDelegate.</summary>
    private static Delegate Handler(Func<HttpContext, Task<IResult>> handler) => handler;

    // -----------------------------------------------------------------------------------------
    // Operator (local admin token)
    // -----------------------------------------------------------------------------------------

    private static void MapOperator(WebApplication app, string adminToken)
    {
        app.MapGet(LocalRoutes.Status, (HttpContext http, NodeConfig config, NodeStatusTracker status, NodeStateStore store, LocalSessionManager sessions) =>
            LocalAuth.IsAdmin(http, adminToken)
                ? Results.Json(NodeHost.BuildStatus(config, status, store, sessions), AexProtocol.Json)
                : AdminRequired());

        app.MapGet(LocalRoutes.Grants, (HttpContext http, GrantStore grants) =>
            LocalAuth.IsAdmin(http, adminToken) ? Results.Json(grants.List(), AexProtocol.Json) : AdminRequired());

        app.MapPost(LocalRoutes.Grants, async (HttpContext http, GrantStore grants, CancellationToken ct) =>
        {
            if (!LocalAuth.IsAdmin(http, adminToken))
            {
                return AdminRequired();
            }

            var request = await ReadJsonAsync<CreateGrantRequest>(http, ct);
            if (request is null || string.IsNullOrWhiteSpace(request.Workspace) || string.IsNullOrWhiteSpace(request.AgentId))
            {
                return LocalAuth.Problem(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                    "Body must be CreateGrantRequest JSON with 'workspace' and 'agentId'.");
            }

            return Results.Json(grants.Create(request.Workspace, request.AgentId, request.Label), AexProtocol.Json);
        });
    }

    private static IResult AdminRequired() =>
        LocalAuth.Problem(StatusCodes.Status401Unauthorized, ErrorCodes.Unauthenticated, "Local admin token required (see <stateDir>/admin.token).");

    // -----------------------------------------------------------------------------------------
    // Session bootstrap and lifecycle
    // -----------------------------------------------------------------------------------------

    private static async Task<IResult> StartSessionAsync(
        HttpContext http, GrantStore grants, HubClient hub, LocalSessionManager sessions, ILoggerFactory logs, CancellationToken ct)
    {
        var request = await ReadJsonAsync<LocalSessionRequest>(http, ct);
        var grant = grants.Validate(request?.Grant);
        if (request is null || grant is null)
        {
            return LocalAuth.Problem(StatusCodes.Status401Unauthorized, ErrorCodes.GrantInvalid,
                "The launch grant is unknown or revoked. Create one with 'aex session grant'.");
        }

        try
        {
            // The grant stays on this machine: the Hub only learns which agent to start a session for.
            var started = await hub.StartSessionAsync(new StartSessionRequest(grant.Workspace, grant.AgentId, request.RuntimeRef), ct);
            var (token, session) = sessions.Add(started, grant.GrantId, request.ProcessId, request.RuntimeRef);
            logs.CreateLogger(AexConsoleFormatter.ActivityCategory).LogInformation(
                "{Icon} session {SessionId} opened for {AgentId} by bridge pid {ProcessId}",
                "▶", Ansi.ShortId(session.SessionId), Ansi.Cyan(session.AgentId), request.ProcessId);
            return Results.Json(
                new LocalSessionResponse(token, session.SessionId, session.Workspace, session.AgentId, session.NodeId, started.LeaseUntil),
                AexProtocol.Json);
        }
        catch (HubException ex)
        {
            return FromHubException(ex);
        }
    }

    private static async Task<IResult> SessionHeartbeatAsync(HttpContext http, HubClient hub, CancellationToken ct)
    {
        var session = CurrentSession(http);
        try
        {
            return Results.Json(await hub.SessionHeartbeatAsync(session.SessionId, session.Delegation, ct), AexProtocol.Json);
        }
        catch (HubException ex)
        {
            return FromHubException(ex);
        }
    }

    private static async Task<IResult> EndSessionAsync(HttpContext http, HubClient hub, LocalSessionManager sessions, CancellationToken ct)
    {
        var session = CurrentSession(http);

        // Forget the token first: even if the Hub is unreachable the bridge is done, and the Hub lease lapses.
        sessions.Remove(LocalAuth.BearerToken(http)!);
        try
        {
            await hub.EndSessionAsync(session.SessionId, session.Delegation, ct);
            return Results.NoContent();
        }
        catch (HubException ex)
        {
            return FromHubException(ex);
        }
    }

    private static async Task<IResult> WhoAmIAsync(HttpContext http, HubClient hub, NodeConfig config, NodeStatusTracker status, CancellationToken ct)
    {
        var session = CurrentSession(http);
        IReadOnlyList<string> roles = [];
        IReadOnlyList<string> capabilities = [];
        var hubConnected = status.State == NodeStates.Online;
        try
        {
            var agents = await hub.SendAsync<List<AgentDto>>(Get,
                HubRoutes.Format(HubRoutes.Agents, ("workspace", session.Workspace)), delegation: session.Delegation, ct: ct);
            var me = agents?.FirstOrDefault(a => string.Equals(a.AgentId, session.AgentId, StringComparison.Ordinal));
            roles = me?.Roles ?? [];
            capabilities = me?.Capabilities ?? [];
        }
        catch (HubException ex) when (ex.IsUnavailable)
        {
            hubConnected = false;
        }
        catch (HubException)
        {
            // Roles are informative; whoami still answers from local state.
        }
        catch (JsonException)
        {
            // Same.
        }

        return Results.Json(new WhoAmIResponse(
            config.NodeId,
            session.Workspace,
            session.AgentId,
            session.SessionId,
            roles,
            capabilities,
            status.State,
            hubConnected,
            config.HubUrl,
            status.EventCursor,
            status.PendingInboxHints(session.Workspace, session.AgentId)), AexProtocol.Json);
    }

    // -----------------------------------------------------------------------------------------
    // Local token authentication and forwarding
    // -----------------------------------------------------------------------------------------

    private static async ValueTask<object?> AuthenticateLocalTokenAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var session = http.RequestServices.GetRequiredService<LocalSessionManager>().Authenticate(LocalAuth.BearerToken(http));
        if (session is null)
        {
            return LocalAuth.Problem(StatusCodes.Status401Unauthorized, ErrorCodes.LocalTokenInvalid,
                "Missing or unknown local session token. Exchange the launch grant again (POST /local/v1/sessions).");
        }

        http.Items[typeof(LocalSession)] = session;
        return await next(context);
    }

    private static LocalSession CurrentSession(HttpContext http) => (LocalSession)http.Items[typeof(LocalSession)]!;

    private static async Task<IResult> ForwardAsync(
        HttpContext http,
        HttpMethod method,
        string hubTemplate,
        bool requireIdempotencyKey = false,
        bool withQuery = false,
        string? emptyBody = null,
        Action<LocalSession>? onSuccess = null,
        (string Name, object Value)[]? values = null)
    {
        var session = CurrentSession(http);
        var idempotencyKey = HeaderOrNull(http, AexHeaders.IdempotencyKey);
        if (requireIdempotencyKey && idempotencyKey is null)
        {
            return LocalAuth.Problem(StatusCodes.Status400BadRequest, ErrorCodes.IdempotencyKeyRequired,
                $"This command requires an '{AexHeaders.IdempotencyKey}' header (1-100 chars).");
        }

        // The workspace is always the session's, never caller-chosen.
        var path = HubRoutes.Format(hubTemplate, [("workspace", session.Workspace), .. values ?? []]);
        if (withQuery)
        {
            path += http.Request.QueryString.Value;
        }

        var ct = http.RequestAborted;
        HttpContent? content = null;
        if (method == HttpMethod.Post)
        {
            var body = await ReadBodyAsync(http, ct);
            if (body.Length == 0 && emptyBody is not null)
            {
                body = Encoding.UTF8.GetBytes(emptyBody);
            }

            if (body.Length > 0)
            {
                content = new ByteArrayContent(body);
                content.Headers.ContentType = MediaTypeHeaderValue.TryParse(http.Request.ContentType, out var type)
                    ? type
                    : new MediaTypeHeaderValue("application/json");
            }
        }

        var hub = http.RequestServices.GetRequiredService<HubClient>();
        try
        {
            using var response = await hub.ForwardAsync(method, path, content, session.Delegation, idempotencyKey,
                HeaderOrNull(http, AexHeaders.CorrelationId), HeaderOrNull(http, AexHeaders.Purpose), ct);
            if (response.IsSuccessStatusCode)
            {
                onSuccess?.Invoke(session);
            }

            return await RelayedResult.FromAsync(response, ct);
        }
        catch (HubException ex)
        {
            return FromHubException(ex);
        }
        finally
        {
            content?.Dispose();
        }
    }

    private static IResult FromHubException(HubException ex) =>
        ex.RawProblem is not null
            ? new RelayedResult(ex.Status, "application/problem+json", Encoding.UTF8.GetBytes(ex.RawProblem))
            : LocalAuth.Problem(ex.Status, ex.Code, ex.Message);

    private static string? HeaderOrNull(HttpContext http, string name)
    {
        var value = http.Request.Headers[name].ToString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static async Task<byte[]> ReadBodyAsync(HttpContext http, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, ct);
        return buffer.ToArray();
    }

    private static async Task<T?> ReadJsonAsync<T>(HttpContext http, CancellationToken ct)
        where T : class
    {
        try
        {
            var body = await ReadBodyAsync(http, ct);
            return body.Length == 0 ? null : JsonSerializer.Deserialize<T>(body, AexProtocol.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>A Hub response relayed unchanged: status, content type and body bytes.</summary>
public sealed class RelayedResult(int status, string? contentType, byte[] body) : IResult
{
    public int Status { get; } = status;

    public static async Task<IResult> FromAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await response.Content.ReadAsByteArrayAsync(ct);
        var contentType = response.Content.Headers.ContentType?.ToString();
        var isJson = response.Content.Headers.ContentType?.MediaType?.EndsWith("json", StringComparison.OrdinalIgnoreCase) == true;
        if (response.IsSuccessStatusCode || isJson)
        {
            return new RelayedResult((int)response.StatusCode, contentType, body);
        }

        // Not a problem document (e.g. an intermediary's HTML error page): describe it with a stable code
        // instead of relaying bytes the bridge cannot parse.
        var status = (int)response.StatusCode;
        if (status >= 500)
        {
            return LocalAuth.Problem(StatusCodes.Status503ServiceUnavailable, ErrorCodes.HubUnavailable,
                $"Hub answered {status} {response.ReasonPhrase} without a problem document.");
        }

        var code = status switch
        {
            StatusCodes.Status401Unauthorized => ErrorCodes.Unauthenticated,
            StatusCodes.Status404NotFound => ErrorCodes.NotFound,
            _ => ErrorCodes.ValidationFailed,
        };
        return LocalAuth.Problem(status, code, $"Hub answered {status} {response.ReasonPhrase}.");
    }

    public async Task ExecuteAsync(HttpContext httpContext)
    {
        httpContext.Response.StatusCode = Status;
        if (contentType is not null)
        {
            httpContext.Response.ContentType = contentType;
        }

        if (body.Length > 0)
        {
            await httpContext.Response.Body.WriteAsync(body, httpContext.RequestAborted);
        }
    }
}
