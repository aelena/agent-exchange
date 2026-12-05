using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.Contracts;

namespace AgentExchange.SystemTests.Harness;

/// <summary>
/// The scripted M3-REM-1 topology (deploy/remote-proof/compose.yaml): PostgreSQL and the Hub in containers under
/// Compose (restart policy, health check, HTTPS with a per-run self-signed certificate), Node A natively on this
/// machine (loopback HTTP to the published port), and Node B in its own container on an internal network whose
/// only route is <c>https://hub:7443</c>. Both Nodes are enrolled with single-use codes; no token file is copied.
/// </summary>
public sealed class DockerRemoteTopology : IAsyncDisposable
{
    public const string Project = "aex-remote-proof";
    public const string NodeA = "proof-node-a";
    public const string NodeB = "proof-node-b";
    public const string HubHttpsInside = "https://hub:7443";
    public const string BConfig = "/home/app/node-b.settings.json";
    public const string BState = "/home/app/node-b";
    public const string BListen = "http://127.0.0.1:7102";

    private readonly List<ManagedProcess> _processes = [];

    private DockerRemoteTopology(string runDir)
    {
        RunDir = runDir;
    }

    public string RunDir { get; }

    public string ComposeFile { get; } = Path.Combine(Paths.RepoRoot, "deploy", "remote-proof", "compose.yaml");

    public string CertDir => Path.Combine(RunDir, "certs");

    public string AdminToken { get; } = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private string CertPassword { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));

    public int HttpPort { get; } = LocalCluster.FreePort();

    public string HubUrl => $"http://127.0.0.1:{HttpPort}";

    public NodeHandle A { get; private set; } = null!;

    public bool Keep { get; } = Environment.GetEnvironmentVariable("AEX_DOCKER_REMOTE_KEEP") == "1";

    public static async Task<DockerRemoteTopology> StartAsync()
    {
        var runDir = Path.Combine(Paths.RepoRoot, ".local", "remote-proof", $"{DateTime.UtcNow:yyyyMMdd-HHmmss}");
        Directory.CreateDirectory(Path.Combine(runDir, "logs"));
        var stack = new DockerRemoteTopology(runDir);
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
        WriteSelfSignedCertificate();

        // A leftover run of the proof (never the demo's own project) is removed first.
        await ComposeAsync(["down", "-v", "--remove-orphans"], TimeSpan.FromMinutes(2));
        var up = await ComposeAsync(["up", "-d", "--build", "--wait"], TimeSpan.FromMinutes(15));
        Require(up, "docker compose up");

        // Workspace, agents and DEMO-142 from the demo fixture, without its nodes (they are enrolled by code here).
        var fixture = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(Paths.RepoRoot, "examples", "local-dual-node", "work-item-demo.json")))!;
        fixture["nodes"] = new JsonArray();
        var fixturePath = Path.Combine(RunDir, "fixture.json");
        await File.WriteAllTextAsync(fixturePath, fixture.ToJsonString());
        Require(await AexAsync(["admin", "seed", "--hub-url", HubUrl, "--fixture", fixturePath], admin: true), "aex admin seed");
    }

    /// <summary>Issue a code with the real CLI and return it.</summary>
    public async Task<string> IssueCodeAsync(string nodeId, string agentId, string publicUrl)
    {
        var result = await AexAsync(
            ["admin", "enroll", "--hub-url", HubUrl, "--public-url", publicUrl, "--node-id", nodeId, "--owner", nodeId + "-owner",
             "--agent", $"{LocalCluster.Workspace}/{agentId}"], admin: true);
        Require(result, "aex admin enroll");
        return System.Text.RegularExpressions.Regex.Match(result.Output, "aexe_[A-Za-z0-9_-]+").Value;
    }

    /// <summary>Node A: <c>aex node init</c> + <c>aex node run</c> natively on this machine.</summary>
    public async Task StartNodeAAsync(string code)
    {
        var port = LocalCluster.FreePort();
        var config = Path.Combine(RunDir, "node-a.settings.json");
        var state = Path.Combine(RunDir, "node-a");
        Require(await AexAsync(["node", "init", "--hub-url", HubUrl, "--node-id", NodeA, "--code", code,
            "--listen", $"http://127.0.0.1:{port}", "--state", state, "--config", config]), "aex node init (A)");
        A = NodeHandle.ForExisting(RunDir, NodeA, "node-a", port, config, state);
        A.Process = Track(A.CreateProcess());
        A.Process.Start();
        await A.WaitOnlineAsync();
    }

    public Task<(int ExitCode, string Output)> InitNodeBAsync(string hubUrl, string code) =>
        AexBAsync(["node", "init", "--hub-url", hubUrl, "--node-id", NodeB, "--code", code, "--listen", BListen,
            "--state", BState, "--config", BConfig]);

    /// <summary>Starts <c>aex node run</c> detached inside the node-b container (logs to /home/app/node-b.log).</summary>
    public async Task StartNodeBAsync()
    {
        Require(await ComposeAsync(["exec", "-d", "node-b", "sh", "-c", $"exec dotnet /opt/aex/aex/aex.dll node run --config {BConfig} >> /home/app/node-b.log 2>&1"]),
            "start node B");
        await WaitBOnlineAsync();
    }

    public async Task WaitBOnlineAsync(TimeSpan? timeout = null) =>
        await Poll.UntilAsync(async () => await StatusBAsync() is { State: NodeStates.Online, SignalRConnected: true },
            timeout ?? TimeSpan.FromSeconds(90), () => "node B (container) did not come online. Log:\n" + NodeBLog());

    public async Task<LocalNodeStatus?> StatusBAsync()
    {
        var (code, output) = await AexBAsync(["node", "status", "--config", BConfig, "--json"]);
        if (code is not (0 or 1))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<LocalNodeStatus>(output.Trim(), AexProtocol.Json) is { NodeId: not null } s ? s : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public async Task<string> GrantBAsync(string agentId)
    {
        var (code, output) = await AexBAsync(["session", "grant", "--config", BConfig, "--agent", agentId, "--label", "docker-proof", "--json"]);
        Require((code, output), "aex session grant (B)");
        return JsonNode.Parse(output)!["grantFile"]!.GetValue<string>();
    }

    public Task<SimulatedAgent> StartSimBAsync(string grantFile, string name) =>
        SimulatedAgent.StartAsync(RunDir, Paths.RepoRoot, "docker",
            [.. ComposeArgs(), "exec", "-T", "node-b", "dotnet", "/opt/aex/sim/aex-sim.dll", "--bridge", "/opt/aex/aex-mcp/aex-mcp.dll",
             "--node-url", BListen, "--grant-file", grantFile], name);

    public async Task<string> GrantAAsync(string agentId)
    {
        var grantsDir = Path.Combine(A.StateDir, "grants");
        var before = Directory.Exists(grantsDir) ? Directory.GetFiles(grantsDir, "*.grant").ToHashSet() : [];
        Require(await AexAsync(["session", "grant", "--config", A.ConfigPath, "--agent", agentId, "--label", "docker-proof"]), "aex session grant (A)");
        return Directory.GetFiles(grantsDir, "*.grant").Single(f => !before.Contains(f));
    }

    public Task<SimulatedAgent> StartSimAAsync(string grantFile, string name) =>
        SimulatedAgent.StartAsync(RunDir, Paths.RepoRoot, "dotnet",
            [Paths.Dll("AgentExchange.Simulator", "aex-sim"), "--bridge", Paths.Dll("AgentExchange.McpBridge", "aex-mcp"),
             "--node-url", A.ListenUrl, "--grant-file", grantFile], name);

    /// <summary>Can node-b open a TCP connection to <paramref name="host"/>:<paramref name="port"/>?</summary>
    public async Task<bool> BCanReachAsync(string host, int port)
    {
        var (code, _) = await ComposeAsync(["exec", "-T", "node-b", "bash", "-c", $"timeout 3 bash -c 'exec 3<>/dev/tcp/{host}/{port}'"]);
        return code == 0;
    }

    /// <summary>
    /// Crash the Hub: SIGKILL its dotnet process inside the container (the container runs an init, so dotnet is not
    /// PID 1). <c>docker kill</c>/<c>docker stop</c> would count as a manual stop, which restart policies ignore.
    /// </summary>
    public async Task CrashHubAsync() =>
        await ComposeAsync(["exec", "-T", "hub", "bash", "-c",
            "for p in /proc/[0-9]*; do if [ \"$(cat $p/comm 2>/dev/null)\" = dotnet ]; then kill -9 ${p#/proc/}; fi; done"]);

    public async Task<int> HubRestartCountAsync()
    {
        var (_, id) = await ComposeAsync(["ps", "-q", "hub"]);
        var (_, count) = await DockerAsync(["inspect", "-f", "{{.RestartCount}}", id.Trim()]);
        return int.TryParse(count.Trim(), out var n) ? n : -1;
    }

    public async Task WaitHubReadyAsync(TimeSpan timeout)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
        await Poll.UntilAsync(async () =>
        {
            try
            {
                return (await http.GetAsync(HubUrl + HubRoutes.HealthReady)).StatusCode == HttpStatusCode.OK;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                return false;
            }
        }, timeout, () => "Hub container not ready again. Logs:\n" + LocalCluster.Tail(ComposeAsync(["logs", "--tail", "60", "hub"]).GetAwaiter().GetResult().Output));
    }

    public string NodeBLog() =>
        LocalCluster.Tail(ComposeAsync(["exec", "-T", "node-b", "cat", "/home/app/node-b.log"]).GetAwaiter().GetResult().Output);

    public Task<(int ExitCode, string Output)> AexBAsync(IReadOnlyList<string> args) =>
        ComposeAsync(["exec", "-T", "node-b", "dotnet", "/opt/aex/aex/aex.dll", .. args]);

    public Task<(int ExitCode, string Output)> ComposeAsync(IReadOnlyList<string> args, TimeSpan? timeout = null) =>
        DockerAsync([.. ComposeArgs(), .. args], timeout);

    public async Task<(int ExitCode, string Output)> DockerAsync(IReadOnlyList<string> args, TimeSpan? timeout = null)
    {
        var result = await RunAsync("docker", args, ComposeEnvironment(), timeout ?? TimeSpan.FromMinutes(2));
        // Enrollment codes are single-use and spent by then, but they still never go into a log.
        var entry = $"$ docker {string.Join(' ', args)}\n[exit {result.ExitCode}]\n{result.Output}\n";
        await File.AppendAllTextAsync(Path.Combine(RunDir, "logs", "docker.log"),
            System.Text.RegularExpressions.Regex.Replace(entry, "aexe_[A-Za-z0-9_-]+", "aexe_<redacted>"));
        return result;
    }

    public Task<(int ExitCode, string Output)> AexAsync(IReadOnlyList<string> args, bool admin = false) =>
        RunAsync("dotnet", [Paths.Dll("AgentExchange.Node", "aex"), .. args],
            admin ? new Dictionary<string, string> { ["AEX_ADMIN_TOKEN"] = AdminToken } : [], TimeSpan.FromSeconds(60));

    public ManagedProcess Track(ManagedProcess process)
    {
        _processes.Add(process);
        return process;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var process in Enumerable.Reverse(_processes))
        {
            await process.DisposeAsync();
        }

        if (!Keep)
        {
            await ComposeAsync(["down", "-v", "--remove-orphans"], TimeSpan.FromMinutes(2));
        }
    }

    private string[] ComposeArgs() => ["compose", "-f", ComposeFile, "-p", Project];

    private Dictionary<string, string> ComposeEnvironment() => new()
    {
        ["AEX_ADMIN_TOKEN"] = AdminToken,
        ["AEX_PROOF_CERT_PASSWORD"] = CertPassword,
        ["AEX_PROOF_CERTS"] = CertDir,
        ["AEX_PROOF_HTTP_PORT"] = HttpPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    /// <summary>Per-run self-signed certificate for the names the Hub is reached by inside Docker.</summary>
    private void WriteSelfSignedCertificate()
    {
        Directory.CreateDirectory(CertDir);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=hub", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("hub");
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(2));
        File.WriteAllBytes(Path.Combine(CertDir, "hub.pfx"), cert.Export(X509ContentType.Pfx, CertPassword));
        File.WriteAllText(Path.Combine(CertDir, "hub.crt"), cert.ExportCertificatePem() + "\n");
    }

    private static void Require((int ExitCode, string Output) result, string what)
    {
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"{what} failed (exit {result.ExitCode}):\n{LocalCluster.Tail(result.Output, 60)}");
        }
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string fileName, IReadOnlyList<string> args, IReadOnlyDictionary<string, string> env, TimeSpan timeout)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Paths.RepoRoot,
        };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        foreach (var (k, v) in env)
        {
            info.Environment[k] = v;
        }

        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            return (-1, $"timed out after {timeout.TotalSeconds:0} s: {fileName} {string.Join(' ', args)}\n{await stdout}{await stderr}");
        }

        return (process.ExitCode, await stdout + await stderr);
    }
}
