using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using AgentExchange.Contracts;
using AgentExchange.Node.LocalApi;
using AgentExchange.Node.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace AgentExchange.NodeContractTests.Infrastructure;

/// <summary>A real Node (<see cref="NodeHost.Build"/>) on a free loopback port with a temp state dir.</summary>
public sealed class TestNode : IAsyncDisposable
{
    public const string Workspace = "ws-test";
    public const string AgentA = "demo/claude-a";
    public const string AgentB = "demo/claude-b";

    private WebApplication? _app;
    private readonly bool _ownsStateDir;

    private TestNode(NodeConfig config, bool ownsStateDir)
    {
        Config = config;
        _ownsStateDir = ownsStateDir;
        State = new NodeStateStore(config.StateDir);
        Grants = new GrantStore(State);
        Client = new HttpClient { BaseAddress = new Uri(config.ListenUrl), Timeout = TimeSpan.FromSeconds(30) };
    }

    public NodeConfig Config { get; }

    public NodeStateStore State { get; }

    /// <summary>A separate store instance, as the CLI would use (cross-process semantics).</summary>
    public GrantStore Grants { get; }

    public HttpClient Client { get; }

    public IServiceProvider Services => _app!.Services;

    public static string NewStateDir() => Path.Combine(Path.GetTempPath(), "aex-node-ct-" + Guid.NewGuid().ToString("N"));

    public static NodeConfig NewConfig(StubHub hub, string? stateDir = null, int? port = null) => new()
    {
        NodeId = "node-t",
        HubUrl = hub.Url,
        ListenUrl = $"http://127.0.0.1:{port ?? FreePort()}",
        StateDir = stateDir ?? NewStateDir(),
        DefaultWorkspace = Workspace,
    };

    public static async Task<TestNode> StartAsync(StubHub hub, CancellationToken ct, NodeConfig? config = null, NodeHostOptions? options = null)
    {
        config ??= NewConfig(hub);
        var node = new TestNode(config, ownsStateDir: true);
        node.State.WriteNodeToken(StubHub.NodeToken);
        await node.StartAppAsync(options, ct);
        return node;
    }

    /// <summary>Stops the process-equivalent (keeping the state dir) and starts a fresh one on the same port.</summary>
    public async Task RestartAsync(CancellationToken ct, NodeHostOptions? options = null)
    {
        await StopAppAsync();
        await StartAppAsync(options, ct);
    }

    public string CreateGrant(string agentId, string workspace = Workspace) => Grants.Create(workspace, agentId, "test").Grant;

    public async Task<HttpResponseMessage> PostSessionAsync(string grant, CancellationToken ct) =>
        await Client.PostAsJsonAsync(LocalRoutes.Sessions, new LocalSessionRequest(grant, "test", Environment.ProcessId), AexProtocol.Json, ct);

    public async Task<LocalSessionResponse> StartSessionAsync(string grant, CancellationToken ct)
    {
        using var response = await PostSessionAsync(grant, ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<LocalSessionResponse>(AexProtocol.Json, ct))!;
    }

    public static HttpRequestMessage Request(HttpMethod method, string path, string? localToken, object? body = null, string? idempotencyKey = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (localToken is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", localToken);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.Add(AexHeaders.IdempotencyKey, idempotencyKey);
        }

        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: AexProtocol.Json);
        }

        return request;
    }

    public async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, string? localToken, CancellationToken ct, object? body = null, string? idempotencyKey = null)
    {
        using var request = Request(method, path, localToken, body, idempotencyKey);
        return await Client.SendAsync(request, ct);
    }

    public async Task WaitOnlineAsync(CancellationToken ct)
    {
        var status = Services.GetRequiredService<NodeStatusTracker>();
        await Eventually.TrueAsync(() => status.State == NodeStates.Online, ct);
    }

    public async ValueTask DisposeAsync()
    {
        await StopAppAsync();
        Client.Dispose();
        if (_ownsStateDir)
        {
            try
            {
                Directory.Delete(Config.StateDir, recursive: true);
            }
            catch (IOException)
            {
                // Best effort.
            }
        }
    }

    private async Task StartAppAsync(NodeHostOptions? options, CancellationToken ct)
    {
        _app = NodeHost.Build(Config, null, options);
        await _app.StartAsync(ct);
    }

    private async Task StopAppAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
            _app = null;
        }
    }

    public static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }
}

public static class Eventually
{
    public static async Task TrueAsync(Func<bool> condition, CancellationToken ct, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                Assert.Fail("Condition not met in time.");
            }

            await Task.Delay(25, ct);
        }
    }
}
