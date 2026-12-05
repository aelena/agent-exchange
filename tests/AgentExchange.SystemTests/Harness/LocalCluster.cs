using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using AgentExchange.Contracts;
using Npgsql;
using Testcontainers.PostgreSql;

namespace AgentExchange.SystemTests.Harness;

/// <summary>
/// The one-machine topology of spec §2.2, built from the real executables: PostgreSQL, one Hub process and
/// two independent Node processes with separate ids, credentials, ports and state directories. Nodes are
/// configured with the Hub URL only — never with each other's address.
/// </summary>
public sealed class LocalCluster : IAsyncDisposable
{
    public const string Workspace = "demo-engineering";
    public const string NodeA = "demo-node-a";
    public const string NodeB = "demo-node-b";
    public const string AgentA = "demo/claude-a";
    public const string AgentB = "demo/claude-b";
    public const string WorkItem = "DEMO-142";

    private readonly List<ManagedProcess> _processes = [];

    private readonly IReadOnlyDictionary<string, string> _hubEnvironment;

    private LocalCluster(string runDir, IReadOnlyDictionary<string, string>? hubEnvironment)
    {
        RunDir = runDir;
        _hubEnvironment = hubEnvironment ?? new Dictionary<string, string>();
    }

    public string RunDir { get; }

    public string RepoRoot { get; } = Paths.RepoRoot;

    public string ConnectionString { get; private set; } = string.Empty;

    public string AdminToken { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    public int HubPort { get; private set; }

    public string HubUrl => $"http://127.0.0.1:{HubPort}";

    public ManagedProcess Hub { get; private set; } = null!;

    public NodeHandle A { get; private set; } = null!;

    public NodeHandle B { get; private set; } = null!;

    /// <param name="hubEnvironment">Extra Hub settings as environment variables (e.g. <c>Workspaces__…</c>).</param>
    public static async Task<LocalCluster> StartAsync(string label, IReadOnlyDictionary<string, string>? hubEnvironment = null)
    {
        var runDir = Path.Combine(Paths.RepoRoot, ".local", "e2e", $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{label}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(runDir);
        var stack = new LocalCluster(runDir, hubEnvironment);
        try
        {
            await stack.StartCoreAsync();
            return stack;
        }
        catch
        {
            await stack.DisposeAsync();
            throw;
        }
    }

    private async Task StartCoreAsync()
    {
        ConnectionString = await CreateDatabaseAsync();
        HubPort = FreePort();

        var hubEnvironment = new Dictionary<string, string>(_hubEnvironment)
        {
            ["ConnectionStrings__Hub"] = ConnectionString,
            ["AEX_ADMIN_TOKEN"] = AdminToken,
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["Hub__SessionLeaseSeconds"] = "120",
        };
        Hub = Track(new ManagedProcess("hub", "dotnet",
            [Paths.Dll("AgentExchange.Hub", "AgentExchange.Hub"), "--urls", HubUrl],
            Path.Combine(RunDir, "logs", "hub.log"),
            hubEnvironment));
        Hub.Start();
        await WaitHubReadyAsync();

        A = NodeHandle.Create(this, NodeA, "node-a", FreePort());
        B = NodeHandle.Create(this, NodeB, "node-b", FreePort());

        var seed = await RunAexAsync(
            ["admin", "seed", "--hub-url", HubUrl, "--fixture", Path.Combine(RepoRoot, "examples", "local-dual-node", "work-item-demo.json"),
             "--node-config", A.ConfigPath, B.ConfigPath],
            new Dictionary<string, string> { ["AEX_ADMIN_TOKEN"] = AdminToken });
        if (seed.ExitCode != 0)
        {
            throw new InvalidOperationException("Seed failed: " + seed.Output);
        }

        A.Process = Track(A.CreateProcess());
        B.Process = Track(B.CreateProcess());
        A.Process.Start();
        B.Process.Start();
        await A.WaitOnlineAsync();
        await B.WaitOnlineAsync();
    }

    public async Task WaitHubReadyAsync(TimeSpan? timeout = null)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        await Poll.UntilAsync(async () =>
        {
            try
            {
                return (await http.GetAsync(HubUrl + HubRoutes.HealthReady)).StatusCode == HttpStatusCode.OK;
            }
            catch (HttpRequestException)
            {
                return false;
            }
            catch (TaskCanceledException)
            {
                return false;
            }
        }, timeout ?? TimeSpan.FromSeconds(60), () => "Hub not ready. Log:\n" + Tail(Hub.ReadLog()));
    }

    /// <summary>Run the operator CLI (<c>aex</c>) to completion.</summary>
    public async Task<(int ExitCode, string Output)> RunAexAsync(IReadOnlyList<string> args, IReadOnlyDictionary<string, string>? env = null)
    {
        var info = new System.Diagnostics.ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = RepoRoot,
        };
        info.ArgumentList.Add(Paths.Dll("AgentExchange.Node", "aex"));
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        foreach (var (k, v) in env ?? new Dictionary<string, string>())
        {
            info.Environment[k] = v;
        }

        using var process = System.Diagnostics.Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await stdout + await stderr);
    }

    /// <summary>
    /// Mint a launch grant on a node with the operator CLI (<c>aex session grant</c>) and return the grant file —
    /// what <c>aex configure claude</c> would reference from an MCP config.
    /// </summary>
    public async Task<string> CreateGrantAsync(NodeHandle node, string agentId)
    {
        var grantsDir = Path.Combine(node.StateDir, "grants");
        var before = Directory.Exists(grantsDir) ? Directory.GetFiles(grantsDir, "*.grant").ToHashSet() : [];
        var (code, output) = await RunAexAsync(["session", "grant", "--config", node.ConfigPath, "--agent", agentId, "--label", "system-test"]);
        if (code != 0)
        {
            throw new InvalidOperationException($"aex session grant failed ({code}): {output}");
        }

        return Directory.GetFiles(grantsDir, "*.grant").Single(f => !before.Contains(f));
    }

    /// <summary>Node status as the Hub sees it (authenticated as that node).</summary>
    public async Task<NodeStatusResponse> HubViewOfAsync(NodeHandle node)
    {
        using var http = new HttpClient { BaseAddress = new Uri(HubUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", node.ReadNodeToken());
        return (await http.GetFromJsonAsync<NodeStatusResponse>(HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", node.NodeId)), AexProtocol.Json))!;
    }

    /// <summary>Read-only diagnostic query against the Hub's database (evidence for the report).</summary>
    public async Task<long> CountAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    public ManagedProcess Track(ManagedProcess process)
    {
        _processes.Add(process);
        return process;
    }

    public static string Tail(string text, int lines = 40) =>
        string.Join('\n', text.Split('\n').TakeLast(lines));

    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>One PostgreSQL server per test run (Testcontainers, or <c>AEX_TEST_PG</c>); a fresh database per stack.</summary>
    private static readonly Lazy<Task<string>> Server = new(async () =>
    {
        var external = Environment.GetEnvironmentVariable("AEX_TEST_PG");
        if (!string.IsNullOrWhiteSpace(external))
        {
            return external;
        }

        // Testcontainers' reaper removes the container when the test process exits.
        var container = new PostgreSqlBuilder("postgres:17-alpine").WithDatabase("postgres").Build();
        await container.StartAsync();
        return container.GetConnectionString();
    });

    private static async Task<string> CreateDatabaseAsync()
    {
        var server = await Server.Value;
        var name = "aex_e2e_" + Guid.NewGuid().ToString("N");
        await using (var conn = new NpgsqlConnection(server))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", conn);
            await cmd.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var process in Enumerable.Reverse(_processes))
        {
            await process.DisposeAsync();
        }
    }
}

/// <summary>One Node process plus its private config, state dir and loopback API.</summary>
public sealed class NodeHandle
{
    private string _runDir = null!;

    public required string NodeId { get; init; }

    public required string Name { get; init; }

    public required int Port { get; init; }

    public required string ConfigPath { get; init; }

    public required string StateDir { get; init; }

    public string ListenUrl => $"http://127.0.0.1:{Port}";

    public ManagedProcess Process { get; set; } = null!;

    public static NodeHandle Create(LocalCluster stack, string nodeId, string name, int port)
    {
        var stateDir = Path.Combine(stack.RunDir, name);
        var configPath = Path.Combine(stack.RunDir, $"{name}.settings.json");
        Directory.CreateDirectory(stateDir);
        File.WriteAllText(configPath, JsonSerializer.Serialize(new
        {
            nodeId,
            hubUrl = stack.HubUrl,
            listenUrl = $"http://127.0.0.1:{port}",
            stateDir,
            deviceAlias = $"system-test {name}",
            defaultWorkspace = LocalCluster.Workspace,
        }, AexProtocol.Json));
        return new NodeHandle { NodeId = nodeId, Name = name, Port = port, ConfigPath = configPath, StateDir = stateDir, _runDir = stack.RunDir };
    }

    /// <summary>A Node whose config and state were written by someone else (e.g. <c>aex node init</c>).</summary>
    public static NodeHandle ForExisting(string runDir, string nodeId, string name, int port, string configPath, string stateDir) =>
        new() { NodeId = nodeId, Name = name, Port = port, ConfigPath = configPath, StateDir = stateDir, _runDir = runDir };

    public ManagedProcess CreateProcess() => new(
        Name, "dotnet", [Paths.Dll("AgentExchange.Node", "aex"), "node", "run", "--config", ConfigPath],
        Path.Combine(_runDir, "logs", $"{Name}.log"));

    public string ReadNodeToken() => File.ReadAllText(Path.Combine(StateDir, "node.token")).Trim();

    public string ReadAdminToken() => File.ReadAllText(Path.Combine(StateDir, "admin.token")).Trim();

    public async Task<LocalNodeStatus?> TryStatusAsync()
    {
        try
        {
            using var http = new HttpClient { BaseAddress = new Uri(ListenUrl), Timeout = TimeSpan.FromSeconds(3) };
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ReadAdminToken());
            return await http.GetFromJsonAsync<LocalNodeStatus>(LocalRoutes.Status, AexProtocol.Json);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
        {
            return null;
        }
    }

    public Task WaitOnlineAsync(TimeSpan? timeout = null) => WaitStateAsync(NodeStates.Online, timeout);

    public async Task WaitStateAsync(string state, TimeSpan? timeout = null) =>
        await Poll.UntilAsync(async () => (await TryStatusAsync()) is { } s && s.State == state && (state != NodeStates.Online || s.SignalRConnected),
            timeout ?? TimeSpan.FromSeconds(60),
            () => $"{NodeId} did not reach '{state}'. Log:\n" + LocalCluster.Tail(Process.ReadLog()));
}

public static class Poll
{
    public static async Task UntilAsync(Func<Task<bool>> condition, TimeSpan timeout, Func<string> failure)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await condition())
            {
                return;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException(failure());
    }

    /// <summary>Polls until <paramref name="attempt"/> returns a value (non-null), or times out.</summary>
    public static async Task<T> ResultAsync<T>(Func<Task<T?>> attempt, TimeSpan timeout)
        where T : class
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (await attempt() is { } result)
            {
                return result;
            }

            await Task.Delay(500);
        }

        throw new TimeoutException($"No result within {timeout}.");
    }
}

/// <summary>Locates the repository and the built executables (same configuration as the test assembly).</summary>
public static class Paths
{
    public static string RepoRoot { get; } = FindRoot();

    public static string Configuration { get; } =
        AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ? "Release" : "Debug";

    public static string Dll(string project, string assembly)
    {
        var path = Path.Combine(RepoRoot, "src", project, "bin", Configuration, "net10.0", assembly + ".dll");
        return File.Exists(path) ? path : throw new FileNotFoundException($"Build output not found: {path}. Build the solution first.");
    }

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgentExchange.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("Repository root (AgentExchange.slnx) not found.");
    }
}
