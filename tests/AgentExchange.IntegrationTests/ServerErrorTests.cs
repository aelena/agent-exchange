using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using Npgsql;

namespace AgentExchange.IntegrationTests;

/// <summary>A Hub whose database is gone answers with an actionable problem, not a bare 500.</summary>
public sealed class ServerErrorTests(PostgresFixture postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly Dictionary<string, string?> NoMigrations = new() { ["Hub:ApplyMigrationsOnStartup"] = "false" };

    [Fact]
    public async Task Missing_database_is_database_unavailable_with_correlation_id_and_retry_hint()
    {
        var existing = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync("aex_it"))
        {
            Database = "aex_missing_" + Guid.NewGuid().ToString("N")[..8],
        };
        await using var hub = new HubFactory(existing.ConnectionString, settings: NoMigrations);
        using var node = hub.CreateNodeClient(AgentExchange.Hub.Infrastructure.Tokens.NewNodeToken(HubFactory.NodeA, out _));

        using var response = await node.GetAsync(HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", HubFactory.NodeA)), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>(AexProtocol.Json, Ct);
        Assert.NotNull(problem);
        Assert.Equal(ErrorCodes.DatabaseUnavailable, problem["code"]?.ToString());
        Assert.Contains("3D000", problem["detail"]?.ToString(), StringComparison.Ordinal);
        Assert.Equal("True", problem["retryable"]?.ToString(), ignoreCase: true);
        Assert.Equal(response.Headers.GetValues(AexHeaders.CorrelationId).Single(), problem["correlationId"]?.ToString());
        Assert.DoesNotContain(existing.Password ?? "\u0000", problem["detail"]?.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unreachable_database_server_is_database_unavailable()
    {
        var closed = new NpgsqlConnectionStringBuilder(await postgres.CreateDatabaseAsync("aex_it")) { Host = "127.0.0.1", Port = 1, Timeout = 3 };
        await using var hub = new HubFactory(closed.ConnectionString, settings: NoMigrations);
        using var node = hub.CreateNodeClient(AgentExchange.Hub.Infrastructure.Tokens.NewNodeToken(HubFactory.NodeA, out _));

        using var response = await node.GetAsync(HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", HubFactory.NodeA)), Ct);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>(AexProtocol.Json, Ct);
        Assert.Equal(ErrorCodes.DatabaseUnavailable, problem?["code"]?.ToString());
        Assert.Contains("docker compose ps", problem?["detail"]?.ToString(), StringComparison.Ordinal);
    }
}
