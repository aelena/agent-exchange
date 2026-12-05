using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Infrastructure;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Api;

public static class AdminEndpoints
{
    public static IEndpointRouteBuilder MapAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var admin = app.MapGroup(string.Empty)
            .RequireAuthorization(AuthSchemes.AdminPolicy)
            .WithTags("admin");

        admin.MapPost(HubRoutes.AdminWorkspaces, async (UpsertWorkspaceRequest request, AdminService svc, Context.ContextRefreshSignal contextRefresh, CancellationToken ct) =>
        {
            var ws = await svc.UpsertWorkspaceAsync(request, ct);
            contextRefresh.Signal(); // a configured workspace may just have appeared: fetch its context now
            return Results.Ok(new { ws.Slug, ws.DisplayName });
        });

        admin.MapPost(HubRoutes.AdminAgents, async (UpsertAgentRequest request, AdminService svc, CancellationToken ct) =>
        {
            var agent = await svc.UpsertAgentAsync(request, ct);
            return Results.Ok(new { request.Workspace, agent.AgentId, agent.Kind });
        });

        admin.MapPost(HubRoutes.AdminWorkItems, async (UpsertWorkItemRequest request, AdminService svc, CancellationToken ct) =>
        {
            var item = await svc.UpsertWorkItemAsync(request, ct);
            return Results.Ok(new { request.Workspace, item.Key, item.Title });
        });

        admin.MapPost(HubRoutes.AdminEnrollNode, async (EnrollNodeRequest request, AdminService svc, CancellationToken ct) =>
        {
            var (response, alreadyEnrolled) = await svc.EnrollNodeAsync(request, ct);
            return alreadyEnrolled
                ? Problems.Conflict(ErrorCodes.AlreadyEnrolled,
                    $"Node '{request.NodeId}' is already enrolled; its allowed agents were updated. Pass rotateCredential=true to issue a new token.")
                : Results.Ok(response);
        });

        return app;
    }
}

public static class NodeEndpoints
{
    public static IEndpointRouteBuilder MapNodeEndpoints(this IEndpointRouteBuilder app)
    {
        var nodes = app.MapGroup(string.Empty)
            .RequireAuthorization(AuthSchemes.NodePolicy)
            .AddEndpointFilter<NodeRouteFilter>()
            .RequireRateLimiting(RateLimits.PerNode)
            .WithTags("nodes");

        nodes.MapPost(HubRoutes.NodeConnect, (string nodeId, NodeConnectRequest request, NodeService svc, CancellationToken ct) =>
            svc.ConnectAsync(nodeId, request, ct));

        nodes.MapPost(HubRoutes.NodeHeartbeat, (string nodeId, NodeService svc, CancellationToken ct) =>
            svc.HeartbeatAsync(nodeId, ct));

        nodes.MapGet(HubRoutes.NodeStatus, (string nodeId, NodeService svc, CancellationToken ct) =>
            svc.StatusAsync(nodeId, ct));

        nodes.MapGet(HubRoutes.NodeEvents, async (string nodeId, long? after, int? limit, HubDbContext db, IOptions<HubOptions> options, CancellationToken ct) =>
        {
            var max = options.Value.EventPageMaxSize;
            var size = Math.Clamp(limit ?? max, 1, max);
            return await EventStore.ReadPageAsync(db, nodeId, Math.Max(0, after ?? 0), size, ct);
        });

        nodes.MapPost(HubRoutes.NodeSessions, (string nodeId, StartSessionRequest request, NodeService svc, CancellationToken ct) =>
            svc.StartSessionAsync(nodeId, request, ct));

        nodes.MapPost(HubRoutes.SessionHeartbeat, async (string nodeId, Guid sessionId, HttpContext http, SessionContextResolver sessions, NodeService svc, CancellationToken ct) =>
        {
            var ctx = await sessions.ResolveAsync(http, null, ct);
            return await svc.SessionHeartbeatAsync(ctx, sessionId, ct);
        });

        nodes.MapPost(HubRoutes.SessionEnd, async (string nodeId, Guid sessionId, HttpContext http, SessionContextResolver sessions, NodeService svc, CancellationToken ct) =>
        {
            var ctx = await sessions.ResolveAsync(http, null, ct);
            await svc.EndSessionAsync(ctx, sessionId, ct);
            return Results.NoContent();
        });

        return app;
    }
}

/// <summary>Rejects node-scoped routes whose <c>{nodeId}</c> differs from the authenticated node (AC-02).</summary>
public sealed class NodeRouteFilter(AuditLog audit) : IEndpointFilter
{
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var authenticated = http.User.GetNodeId();
        if (http.Request.RouteValues.TryGetValue("nodeId", out var routeValue)
            && !string.Equals(routeValue as string, authenticated, StringComparison.Ordinal))
        {
            await audit.WriteAsync("node.route", Domain.AuditOutcomes.Denied, nodeId: authenticated,
                detail: $"attempted to act as node {routeValue} on {http.Request.Path}", ct: http.RequestAborted);
            return Problems.Forbidden(ErrorCodes.NodeMismatch, "A node may only act as itself.");
        }

        return await next(context);
    }
}

/// <summary>
/// Maps <see cref="ProblemException"/> to its problem response, and every other exception to an actionable one
/// (<see cref="ServerErrors"/>): code, cause, correlation id. The full exception goes to the log.
/// </summary>
public sealed class ProblemExceptionMiddleware(RequestDelegate next, ILogger<ProblemExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (ProblemException ex) when (!context.Response.HasStarted)
        {
            await ex.ToResult().ExecuteAsync(context);
        }
        catch (BadHttpRequestException ex) when (!context.Response.HasStarted)
        {
            await Problems.BadRequest(ErrorCodes.ValidationFailed, ex.Message).ExecuteAsync(context);
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // The caller went away; nobody is left to answer.
        }
        catch (Exception ex) when (!context.Response.HasStarted)
        {
            var mapped = ServerErrors.Map(ex);
            logger.LogError(ex, "{Method} {Path} failed: {Code} {Detail} (correlation {CorrelationId})",
                context.Request.Method, context.Request.Path, mapped.Code, mapped.Detail, context.TraceIdentifier);
            await Problems.Server(mapped.Status, mapped.Code, mapped.Detail, context.TraceIdentifier, mapped.Retryable).ExecuteAsync(context);
        }
    }
}

/// <summary>Echoes/assigns <c>X-Correlation-Id</c> and puts it in the logging scope.</summary>
public sealed class CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var incoming = context.Request.Headers[AexHeaders.CorrelationId].ToString();
        var id = !string.IsNullOrWhiteSpace(incoming) && incoming.Length <= 64 ? incoming : Guid.NewGuid().ToString("N");
        context.TraceIdentifier = id;
        context.Response.Headers[AexHeaders.CorrelationId] = id;
        using (logger.BeginScope(new Dictionary<string, object> { ["CorrelationId"] = id }))
        {
            await next(context);
        }
    }
}

public static class RateLimits
{
    public const string PerNode = "per-node";

    /// <summary>Anonymous enrollment-code redemption, partitioned by client IP (after forwarded headers, if enabled).</summary>
    public const string PerIpRedeem = "per-ip-redeem";
}
