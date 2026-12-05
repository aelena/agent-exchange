using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Context;
using AgentExchange.Hub.Infrastructure;

namespace AgentExchange.Hub.Api;

/// <summary>Workspace context sources (ADR-0005): operator reload and the two agent reads.</summary>
public static class ContextEndpoints
{
    public static IEndpointRouteBuilder MapContextEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost(M3Routes.AdminReload, (string workspace, WorkspaceContextService context, CancellationToken ct) =>
                context.ReloadAsync(workspace, ct))
            .RequireAuthorization(AuthSchemes.AdminPolicy)
            .WithTags("admin");

        var agents = app.MapGroup(string.Empty)
            .RequireAuthorization(AuthSchemes.NodePolicy)
            .RequireRateLimiting(RateLimits.PerNode)
            .WithTags("workspaces");

        agents.MapGet(M3Routes.WorkspaceInfo, async (string workspace, HttpContext http, SessionContextResolver sessions, HubDbContext db, WorkspaceContextService context, CancellationToken ct) =>
        {
            var ctx = await sessions.ResolveAsync(http, workspace, ct);
            return await context.GetInfoAsync(db, ctx.WorkspaceId, ctx.WorkspaceSlug, ct);
        });

        agents.MapGet(M3Routes.Scratchpad, async (string workspace, HttpContext http, SessionContextResolver sessions, HubDbContext db, WorkspaceContextService context, CancellationToken ct) =>
        {
            var ctx = await sessions.ResolveAsync(http, workspace, ct);
            return await context.GetScratchpadAsync(db, ctx.WorkspaceId, ctx.WorkspaceSlug, ct);
        });

        return app;
    }

    /// <summary>Options, adapters' HTTP client and the refresher. Relative fixture paths resolve against <paramref name="baseDirectory"/>.</summary>
    public static IServiceCollection AddWorkspaceContext(this IServiceCollection services, IConfiguration configuration, string baseDirectory)
    {
        services.AddOptions<WorkspaceContextOptions>().Bind(configuration);
        services.AddSingleton(new ContextPaths(baseDirectory));
        services.AddSingleton(AtlassianRetryPolicy.Default);
        services.AddHttpClient(AtlassianHttp.ClientName, client =>
        {
            // Per-request timeouts come from the retry policy; this is the outer bound.
            client.Timeout = TimeSpan.FromMinutes(2);
            client.MaxResponseContentBufferSize = AtlassianHttp.MaxResponseBytes;
            client.DefaultRequestHeaders.UserAgent.ParseAdd("AgentExchange-Hub/1");
        });
        services.AddSingleton<WorkspaceContextService>();
        services.AddSingleton<ContextRefreshSignal>();
        services.AddHostedService<ContextRefreshService>();
        return services;
    }
}
