using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Connections;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AgentExchange.IntegrationTests.Infrastructure;

/// <summary>An in-process Hub on its own fresh database, with helpers for admin, node and SignalR access.</summary>
public sealed class HubFactory(
    string connectionString,
    Action<IServiceCollection>? configureServices = null,
    IReadOnlyDictionary<string, string?>? settings = null)
    : WebApplicationFactory<Program>
{
    public const string AdminToken = "test-admin-token";
    public const string WorkspaceSlug = "demo-engineering";
    public const string AgentA = "demo/claude-a";
    public const string AgentB = "demo/claude-b";
    public const string NodeA = "demo-node-a";
    public const string NodeB = "demo-node-b";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Hub", connectionString);
        builder.UseSetting("Hub:AdminToken", AdminToken);
        builder.UseSetting("Hub:ApplyMigrationsOnStartup", "true");
        builder.UseSetting("Logging:LogLevel:Default", "Warning");
        builder.UseSetting("Logging:LogLevel:Microsoft.EntityFrameworkCore", "None");
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            builder.UseSetting(key, value);
        }

        builder.ConfigureTestServices(services => configureServices?.Invoke(services));
    }

    public HttpClient CreateAdminClient() => CreateBearerClient(AdminToken);

    public HttpClient CreateBearerClient(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    public HttpClient CreateNodeClient(string nodeToken, string? delegation = null)
    {
        var client = CreateBearerClient(nodeToken);
        if (delegation is not null)
        {
            client.DefaultRequestHeaders.Add(AexHeaders.Delegation, delegation);
        }

        return client;
    }

    public HubDbContext CreateDbContext() =>
        Services.GetRequiredService<IDbContextFactory<HubDbContext>>().CreateDbContext();

    /// <summary>SignalR connection to /hubs/nodes through the in-memory test server (long polling).</summary>
    public HubConnection CreateHubConnection(string? nodeToken) =>
        new HubConnectionBuilder()
            .WithUrl(new Uri(Server.BaseAddress, AexProtocol.NodesHubPath), o =>
            {
                o.HttpMessageHandlerFactory = _ => Server.CreateHandler();
                o.Transports = HttpTransportType.LongPolling;
                if (nodeToken is not null)
                {
                    o.AccessTokenProvider = () => Task.FromResult<string?>(nodeToken);
                }
            })
            .AddJsonProtocol(o => o.PayloadSerializerOptions.PropertyNamingPolicy = AexProtocol.Json.PropertyNamingPolicy)
            .Build();

    /// <summary>Seed the demo workspace: agents A/B, nodes A/B each hosting one agent, work item DEMO-142.</summary>
    public async Task<DemoSeed> SeedDemoAsync()
    {
        using var admin = CreateAdminClient();
        await PostOk(admin, HubRoutes.AdminWorkspaces, new UpsertWorkspaceRequest(WorkspaceSlug, "Demo"));
        foreach (var (agent, owner) in new[] { (AgentA, "dev-a"), (AgentB, "dev-b") })
        {
            await PostOk(admin, HubRoutes.AdminAgents, new UpsertAgentRequest(WorkspaceSlug, agent, owner, "claude-code", ["developer"], ["messaging"]));
        }

        await PostOk(admin, HubRoutes.AdminWorkItems, new UpsertWorkItemRequest(WorkspaceSlug, "DEMO-142", "Similarity score contract"));
        var tokenA = await EnrollAsync(admin, NodeA, "dev-a", AgentA);
        var tokenB = await EnrollAsync(admin, NodeB, "dev-b", AgentB);
        return new DemoSeed(tokenA, tokenB);
    }

    public static async Task<string> EnrollAsync(HttpClient admin, string nodeId, string owner, params string[] agents)
    {
        var response = await admin.PostAsJsonAsync(HubRoutes.AdminEnrollNode,
            new EnrollNodeRequest(nodeId, owner, null, agents.Select(a => new AgentRef(WorkspaceSlug, a)).ToList()), AexProtocol.Json);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<EnrollNodeResponse>(AexProtocol.Json))!.NodeToken;
    }

    public async Task<StartSessionResponse> StartSessionAsync(string nodeToken, string nodeId, string agentId)
    {
        using var node = CreateNodeClient(nodeToken);
        var response = await node.PostAsJsonAsync(HubRoutes.Format(HubRoutes.NodeSessions, ("nodeId", nodeId)),
            new StartSessionRequest(WorkspaceSlug, agentId), AexProtocol.Json);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<StartSessionResponse>(AexProtocol.Json))!;
    }

    private static async Task PostOk<T>(HttpClient client, string route, T body)
    {
        var response = await client.PostAsJsonAsync(route, body, AexProtocol.Json);
        response.EnsureSuccessStatusCode();
    }
}

public sealed record DemoSeed(string NodeTokenA, string NodeTokenB);

/// <summary>Base for test classes that need a fresh database and Hub.</summary>
public abstract class HubTestBase(PostgresFixture postgres) : IAsyncLifetime
{
    protected HubFactory Hub { get; private set; } = null!;

    protected virtual void ConfigureServices(IServiceCollection services)
    {
    }

    /// <summary>Extra Hub configuration keys (e.g. <c>Workspaces:{slug}:Jira:Mode</c>).</summary>
    protected virtual IReadOnlyDictionary<string, string?> Settings => new Dictionary<string, string?>();

    public virtual async ValueTask InitializeAsync()
    {
        var cs = await postgres.CreateDatabaseAsync("aex_it");
        Hub = new HubFactory(cs, ConfigureServices, Settings);
        _ = Hub.Server; // start host, apply migrations
    }

    public virtual async ValueTask DisposeAsync() => await Hub.DisposeAsync();

    protected static async Task<string?> ProblemCodeAsync(HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>(AexProtocol.Json);
        return problem?.GetValueOrDefault("code")?.ToString();
    }
}
