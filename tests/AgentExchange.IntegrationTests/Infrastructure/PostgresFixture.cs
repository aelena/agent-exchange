using Npgsql;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(AgentExchange.IntegrationTests.Infrastructure.PostgresFixture))]

namespace AgentExchange.IntegrationTests.Infrastructure;

/// <summary>
/// One PostgreSQL server per test run: a Testcontainers instance, or an existing server named by
/// <c>AEX_TEST_PG</c> (a connection string with rights to create databases). Each test class gets its own
/// fresh database so tests never share state.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _container;

    public string ServerConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        var external = Environment.GetEnvironmentVariable("AEX_TEST_PG");
        if (!string.IsNullOrWhiteSpace(external))
        {
            ServerConnectionString = external;
            return;
        }

        _container = new PostgreSqlBuilder("postgres:17-alpine")
            .WithDatabase("postgres")
            // Each test class has its own database (and so its own client pool) and classes run in parallel;
            // the claim/idempotency race tests hold dozens of connections at once.
            .WithCommand("-c", "max_connections=500")
            .Build();
        await _container.StartAsync();
        ServerConnectionString = _container.GetConnectionString();
    }

    /// <summary>Create an empty database and return its connection string.</summary>
    public async Task<string> CreateDatabaseAsync(string prefix)
    {
        var name = $"{prefix}_{Guid.NewGuid():N}"[..Math.Min(prefix.Length + 33, 63)].ToLowerInvariant();
        await using (var conn = new NpgsqlConnection(ServerConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(ServerConnectionString) { Database = name, Pooling = true }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
