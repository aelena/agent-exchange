using System.Net;
using System.Security.Cryptography;
using System.Text;
using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;
using AgentExchange.Terminal;

namespace AgentExchange.Node.LocalApi;

/// <summary>Builds and runs the Node process: Hub link services plus the loopback-only local API.</summary>
public static class NodeHost
{
    public static WebApplication Build(NodeConfig config, string[]? extraArgs = null, NodeHostOptions? options = null)
    {
        options ??= new NodeHostOptions();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = extraArgs ?? [],
            ContentRootPath = AppContext.BaseDirectory,
            ApplicationName = "aex",
        });

        builder.Logging.AddAexConsole();
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.SignalR.Client", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Http.Connections.Client", LogLevel.Warning);

        var listen = new Uri(config.ListenUrl);
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.Listen(IPAddress.Parse(listen.Host.Trim('[', ']')), listen.Port);
            k.Limits.MaxRequestBodySize = MaxLocalRequestBytes;
        });

        var state = new NodeStateStore(config.StateDir);
        builder.Services.AddSingleton(config);
        builder.Services.AddSingleton(state);
        builder.Services.AddSingleton(options.Clock ?? TimeProvider.System);
        builder.Services.AddSingleton(new GrantStore(state));
        builder.Services.AddSingleton(options.Sessions);
        builder.Services.AddSingleton<LocalSessionManager>();
        builder.Services.AddSingleton<NodeStatusTracker>();
        builder.Services.AddSingleton(sp => new HubClient(
            new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(2) })
            {
                BaseAddress = new Uri(config.HubUrl),
                Timeout = TimeSpan.FromSeconds(15),
            },
            config,
            state,
            sp.GetRequiredService<NodeStatusTracker>()));
        builder.Services.AddSingleton<CatchUpService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<CatchUpService>());
        builder.Services.AddSingleton<HubConnectionService>();
        builder.Services.AddHostedService(sp => sp.GetRequiredService<HubConnectionService>());
        builder.Services.AddHostedService<LocalSessionSweeper>();

        var app = builder.Build();
        var adminToken = state.GetOrCreateAdminToken();

        app.UseMiddleware<LoopbackGuardMiddleware>();
        LocalEndpoints.Map(app, adminToken);

        return app;
    }

    /// <summary>Local request bodies are relayed to the Hub, which caps message bodies at 32 KiB.</summary>
    public const long MaxLocalRequestBytes = 1024 * 1024;

    public static LocalNodeStatus BuildStatus(NodeConfig config, NodeStatusTracker status, NodeStateStore store, LocalSessionManager sessions) => new(
        config.NodeId,
        status.State,
        config.HubUrl,
        config.ListenUrl,
        store.Root,
        Environment.ProcessId,
        status.SignalRConnected,
        status.EventCursor,
        status.LastCatchUpAt,
        status.LastHubContactAt,
        status.ReconnectAttempts,
        status.HintsReceived,
        status.HostedAgents,
        sessions.Snapshot(),
        status.HostedAgents.Select(a => new PendingMail(a.Workspace, a.AgentId, status.PendingInboxHints(a.Workspace, a.AgentId))).ToList());
}

/// <summary>Test and embedding hooks for <see cref="NodeHost.Build"/>; defaults match production.</summary>
public sealed class NodeHostOptions
{
    public TimeProvider? Clock { get; init; }

    public LocalSessionOptions Sessions { get; init; } = new();
}

/// <summary>
/// Defence in depth for a loopback HTTP API: refuse anything that looks like a browser or a rebound DNS
/// name (an <c>Origin</c> header, or a Host other than a loopback literal/localhost).
/// </summary>
public sealed class LoopbackGuardMiddleware(RequestDelegate next)
{
    public async Task InvokeAsync(HttpContext context)
    {
        if (context.Request.Headers.Origin.Count > 0)
        {
            await LocalAuth.Problem(StatusCodes.Status403Forbidden, ErrorCodes.OriginRejected,
                "Cross-origin requests are not accepted by the local Node API.").ExecuteAsync(context);
            return;
        }

        var host = context.Request.Host.Host;
        var loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip));
        var remote = context.Connection.RemoteIpAddress;
        if (!loopback || (remote is not null && !IPAddress.IsLoopback(remote)))
        {
            await LocalAuth.Problem(StatusCodes.Status403Forbidden, ErrorCodes.OriginRejected,
                "The local Node API only serves loopback clients.").ExecuteAsync(context);
            return;
        }

        await next(context);
    }
}

public static class LocalAuth
{
    public static string? BearerToken(HttpContext http)
    {
        var header = http.Request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header["Bearer ".Length..].Trim() : null;
    }

    public static bool IsAdmin(HttpContext http, string adminToken) =>
        BearerToken(http) is { } token
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(token), Encoding.UTF8.GetBytes(adminToken));

    public static IResult Problem(int status, string code, string detail) =>
        Results.Problem(statusCode: status, title: code, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });
}
