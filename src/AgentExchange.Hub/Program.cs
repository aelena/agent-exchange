using System.Threading.RateLimiting;
using AgentExchange.Contracts;
using AgentExchange.Hub;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Infrastructure;
using AgentExchange.Hub.Realtime;
using AgentExchange.Terminal;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);

// The content root is the working directory. When the Hub is launched from elsewhere (the demo scripts run
// from the repo root), load appsettings from beside the binary so logging filters and defaults still apply;
// environment variables and the command line keep precedence.
if (!File.Exists(Path.Combine(builder.Environment.ContentRootPath, "appsettings.json")))
{
    builder.Configuration.AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true);
    builder.Configuration.AddJsonFile(Path.Combine(AppContext.BaseDirectory, $"appsettings.{builder.Environment.EnvironmentName}.json"), optional: true);
    builder.Configuration.AddEnvironmentVariables();
    builder.Configuration.AddCommandLine(args);
}

// Optional non-secret settings file, e.g. `--settings examples/local-dual-node/hub.settings.example.json`.
if (builder.Configuration["settings"] is { Length: > 0 } settingsFile)
{
    builder.Configuration.AddJsonFile(Path.GetFullPath(settingsFile), optional: false);
    builder.Configuration.AddEnvironmentVariables();
    builder.Configuration.AddCommandLine(args);
}

builder.Logging.AddAexConsole();

// No-op unless started by the Windows Service Control Manager (deploy/windows-service.md).
builder.Host.UseWindowsService(o => o.ServiceName = "AgentExchangeHub");

builder.Services.AddOptions<HubOptions>()
    .Bind(builder.Configuration.GetSection(HubOptions.Section))
    .PostConfigure(o => o.AdminToken ??= Environment.GetEnvironmentVariable("AEX_ADMIN_TOKEN"));

var connectionString = builder.Configuration.GetConnectionString("Hub")
    ?? throw new InvalidOperationException("ConnectionStrings:Hub is not configured (env ConnectionStrings__Hub).");
builder.Services.AddDbContextFactory<HubDbContext>(o => o.UseNpgsql(connectionString));

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<EventSignal>();
builder.Services.AddSingleton<NodeConnectionTracker>();
builder.Services.AddScoped<AuditLog>();
builder.Services.AddSingleton<HubActivity>();
builder.Services.AddScoped<CatchUpService>();
builder.Services.AddScoped<EventStore>();
builder.Services.AddScoped<SessionContextResolver>();
builder.Services.AddScoped<NodeService>();
builder.Services.AddScoped<AdminService>();
builder.Services.AddScoped<CommandRunner>();
builder.Services.AddScoped<IdempotencyStore>();
builder.Services.AddScoped<MessagingService>();
builder.Services.AddScoped<ClaimService>();
builder.Services.AddScoped<WorkspaceService>();
builder.Services.AddScoped<WorkPlanService>();
builder.Services.AddScoped<RunService>();
builder.Services.AddScoped<Coordinator>();
builder.Services.AddScoped<SupervisionService>();
builder.Services.AddScoped<ScratchpadChangeService>();
builder.Services.AddScoped<JiraCommentService>();
builder.Services.AddScoped<UsageService>();
builder.Services.AddScoped<ReactionService>();
builder.Services.Configure<UsageOptions>(builder.Configuration.GetSection("Usage"));
builder.Services.AddScoped<EnrollmentCodeService>();
builder.Services.AddSingleton<EventDispatcher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<EventDispatcher>());

// Workspace context sources (ADR-0005). Relative fixture paths resolve against the --settings file's directory.
builder.Services.AddWorkspaceContext(builder.Configuration,
    builder.Configuration["settings"] is { Length: > 0 } settingsPath
        ? Path.GetDirectoryName(Path.GetFullPath(settingsPath))!
        : builder.Environment.ContentRootPath);

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = AexProtocol.Json.PropertyNamingPolicy;
    o.SerializerOptions.DefaultIgnoreCondition = AexProtocol.Json.DefaultIgnoreCondition;
});

builder.Services.AddSingleton<AdminAuthThrottle>();
builder.Services.AddAuthentication()
    .AddScheme<AuthenticationSchemeOptions, NodeTokenAuthenticationHandler>(AuthSchemes.Node, null)
    .AddScheme<AuthenticationSchemeOptions, AdminTokenAuthenticationHandler>(AuthSchemes.Admin, null);
builder.Services.AddAuthorizationBuilder()
    .AddPolicy(AuthSchemes.NodePolicy, p => p.AddAuthenticationSchemes(AuthSchemes.Node).RequireClaim(AuthSchemes.NodeIdClaim))
    .AddPolicy(AuthSchemes.AdminPolicy, p => p.AddAuthenticationSchemes(AuthSchemes.Admin).RequireClaim(AuthSchemes.RoleClaim, "admin"));

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    o.AddPolicy(RateLimits.PerNode, http =>
    {
        var limit = http.RequestServices.GetRequiredService<IOptions<HubOptions>>().Value.NodeRequestsPerMinute;
        return RateLimitPartition.GetFixedWindowLimiter(
            http.User.GetNodeId() ?? "anonymous",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1) });
    });
    o.AddPolicy(RateLimits.PerIpRedeem, http =>
    {
        var limit = http.RequestServices.GetRequiredService<IOptions<HubOptions>>().Value.RedeemRequestsPerMinutePerIp;
        return RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions { PermitLimit = limit, Window = TimeSpan.FromMinutes(1) });
    });
});

// Behind a TLS-terminating reverse proxy (opt-in, Hub:ForwardedHeaders:Enabled). HTTPS served by the Hub itself
// needs no code: Kestrel reads Kestrel:Endpoints:Https:Url and :Certificate:Path/Password (docs/CONFIGURATION.md).
var behindProxy = ReverseProxy.Configure(builder.Services, builder.Configuration);

builder.Services.AddSignalR(o =>
{
    o.EnableDetailedErrors = builder.Environment.IsDevelopment();
    o.KeepAliveInterval = TimeSpan.FromSeconds(10);
    o.ClientTimeoutInterval = TimeSpan.FromSeconds(30);
}).AddJsonProtocol(o =>
{
    o.PayloadSerializerOptions.PropertyNamingPolicy = AexProtocol.Json.PropertyNamingPolicy;
});

builder.Services.AddChatRoom(builder.Configuration);

builder.Services.AddProblemDetails();
builder.Services.AddHealthChecks().AddCheck<DatabaseReadyCheck>("database", tags: ["ready"]);

var app = builder.Build();

if (app.Services.GetRequiredService<IOptions<HubOptions>>().Value.ApplyMigrationsOnStartup)
{
    await using var scope = app.Services.CreateAsyncScope();
    var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
    await db.Database.MigrateAsync();
    await SystemSeed.EnsureAsync(db, scope.ServiceProvider.GetRequiredService<TimeProvider>(), CancellationToken.None);
}

if (behindProxy)
{
    app.UseForwardedHeaders();
}

app.UseMiddleware<CorrelationMiddleware>();
app.UseMiddleware<ProblemExceptionMiddleware>();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapHealthChecks(HubRoutes.HealthLive, new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks(HubRoutes.HealthReady, new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });

app.MapAdminEndpoints();
app.MapNodeEndpoints();
app.MapWorkspaceEndpoints();
app.MapContextEndpoints();
app.MapEnrollmentEndpoints();
app.MapHub<NodesHub>(AexProtocol.NodesHubPath);
app.MapChatRoom();

await app.RunAsync();

/// <summary>Ready = PostgreSQL reachable and no pending migrations.</summary>
internal sealed class DatabaseReadyCheck(IDbContextFactory<HubDbContext> factory) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            if (!await db.Database.CanConnectAsync(cancellationToken))
            {
                return HealthCheckResult.Unhealthy("PostgreSQL unreachable");
            }

            var pending = await db.Database.GetPendingMigrationsAsync(cancellationToken);
            return pending.Any()
                ? HealthCheckResult.Unhealthy("Pending migrations: " + string.Join(", ", pending))
                : HealthCheckResult.Healthy();
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("PostgreSQL check failed", ex);
        }
    }
}

/// <summary>Entry point marker for WebApplicationFactory in integration tests.</summary>
public partial class Program;
