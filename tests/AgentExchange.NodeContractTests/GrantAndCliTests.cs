using System.CommandLine;
using System.Net;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Node.Cli;
using AgentExchange.Node.Runtime;
using AgentExchange.NodeContractTests.Infrastructure;

namespace AgentExchange.NodeContractTests;

/// <summary>Grants created by the CLI (with or without a running Node) and the generated Claude MCP config.</summary>
public sealed class GrantAndCliTests : IAsyncDisposable
{
    private readonly string _work = Path.Combine(Path.GetTempPath(), "aex-cli-ct-" + Guid.NewGuid().ToString("N"));

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Grant_created_while_node_is_down_works_once_it_runs_and_later_grants_need_no_restart()
    {
        await using var hub = await StubHub.StartAsync(Ct);
        hub.HostedAgents.Add(new AgentRef(TestNode.Workspace, TestNode.AgentA));
        hub.HostedAgents.Add(new AgentRef(TestNode.Workspace, TestNode.AgentB));
        var config = TestNode.NewConfig(hub, Path.Combine(_work, "state"));
        var configPath = WriteConfig(config);

        // Node not running: the CLI writes straight into the state dir.
        Assert.Equal(ExitCodes.Ok, await RunCliAsync("session", "grant", "--config", configPath, "--agent", TestNode.AgentA, "--label", "offline"));
        var offline = new GrantStore(new NodeStateStore(config.StateDir)).List().Single();
        var grantFile = Directory.GetFiles(Path.Combine(config.StateDir, "grants"), "*.grant").Single();
        Assert.Contains(offline.GrantId, grantFile, StringComparison.Ordinal);
        Assert.StartsWith("demo_claude-a-", Path.GetFileName(grantFile), StringComparison.Ordinal);

        await using var node = await TestNode.StartAsync(hub, Ct, config);
        var first = await node.StartSessionAsync((await File.ReadAllTextAsync(grantFile, Ct)).Trim(), Ct);
        Assert.Equal(TestNode.AgentA, first.AgentId);

        // While the Node runs: a new CLI grant is accepted, a CLI revoke takes effect, no restart.
        Assert.Equal(ExitCodes.Ok, await RunCliAsync("session", "grant", "--config", configPath, "--agent", TestNode.AgentB));
        var online = new GrantStore(new NodeStateStore(config.StateDir)).List().Single(g => g.AgentId == TestNode.AgentB);
        var onlineFile = Directory.GetFiles(Path.Combine(config.StateDir, "grants"), $"*{online.GrantId}.grant").Single();
        var onlineSecret = (await File.ReadAllTextAsync(onlineFile, Ct)).Trim();
        Assert.Equal(TestNode.AgentB, (await node.StartSessionAsync(onlineSecret, Ct)).AgentId);

        Assert.Equal(ExitCodes.Ok, await RunCliAsync("session", "revoke", "--config", configPath, "--grant", online.GrantId));
        using var revoked = await node.PostSessionAsync(onlineSecret, Ct);
        await LocalApiContractTests.AssertProblemAsync(revoked, HttpStatusCode.Unauthorized, ErrorCodes.GrantInvalid);
        Assert.Equal(ExitCodes.Failed, await RunCliAsync("session", "revoke", "--config", configPath, "--grant", "nope"));
        Assert.Equal(ExitCodes.Ok, await RunCliAsync("session", "list", "--config", configPath, "--json"));
    }

    [Fact]
    public async Task Grant_index_holds_hashes_only()
    {
        var store = new GrantStore(new NodeStateStore(Path.Combine(_work, "state")));

        var created = store.Create("ws", "demo/claude-a", "x");

        var index = await File.ReadAllTextAsync(Path.Combine(_work, "state", "grants.json"), Ct);
        Assert.DoesNotContain(created.Grant, index, StringComparison.Ordinal);
        Assert.DoesNotContain(AexProtocol.GrantPrefix, index, StringComparison.Ordinal);
        Assert.Contains(GrantStore.Hash(created.Grant), index, StringComparison.Ordinal);
        Assert.Equal(created.Grant, (await File.ReadAllTextAsync(created.GrantFile, Ct)).Trim());
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(created.GrantFile));
        }
    }

    [Fact]
    public async Task Configure_claude_writes_an_mcp_config_without_secrets()
    {
        var config = new NodeConfig
        {
            NodeId = "node-t",
            HubUrl = "http://127.0.0.1:1",
            ListenUrl = $"http://127.0.0.1:{TestNode.FreePort()}",
            StateDir = Path.Combine(_work, "state"),
            DefaultWorkspace = TestNode.Workspace,
        };
        var configPath = WriteConfig(config);
        new NodeStateStore(config.StateDir).WriteNodeToken(StubHub.NodeToken);
        var bridge = Path.Combine(_work, "bin", "aex-mcp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(bridge)!);
        await File.WriteAllTextAsync(bridge, "fake", Ct);
        var output = Path.Combine(_work, "out", "claude-a.mcp.json");

        Assert.Equal(ExitCodes.Ok, await RunCliAsync("configure", "claude", "--config", configPath, "--agent", TestNode.AgentA, "--out", output, "--bridge", bridge));

        var text = await File.ReadAllTextAsync(output, Ct);
        Assert.DoesNotContain(AexProtocol.GrantPrefix, text, StringComparison.Ordinal);
        Assert.DoesNotContain(AexProtocol.NodeTokenPrefix, text, StringComparison.Ordinal);
        Assert.DoesNotContain(AexProtocol.LocalTokenPrefix, text, StringComparison.Ordinal);
        Assert.DoesNotContain("aexa_", text, StringComparison.Ordinal);

        using var doc = JsonDocument.Parse(text);
        var server = doc.RootElement.GetProperty("mcpServers").GetProperty(ConfigureCommands.ServerName);
        Assert.Equal("dotnet", server.GetProperty("command").GetString());
        var args = server.GetProperty("args").EnumerateArray().Select(a => a.GetString()!).ToList();
        Assert.Equal([Path.GetFullPath(bridge), "--node-url", config.ListenUrl, "--grant-file"], args.Take(4));
        var grantFile = args[4];
        Assert.True(Path.IsPathFullyQualified(grantFile));
        Assert.StartsWith(AexProtocol.GrantPrefix, await File.ReadAllTextAsync(grantFile, Ct), StringComparison.Ordinal);
        Assert.NotNull(new GrantStore(new NodeStateStore(config.StateDir)).Validate((await File.ReadAllTextAsync(grantFile, Ct)).Trim()));
    }

    [Fact]
    public async Task Configure_claude_fails_clearly_without_a_bridge_and_creates_no_grant()
    {
        var config = new NodeConfig
        {
            NodeId = "node-t",
            HubUrl = "http://127.0.0.1:1",
            ListenUrl = "http://127.0.0.1:1",
            StateDir = Path.Combine(_work, "state"),
            DefaultWorkspace = TestNode.Workspace,
        };
        var configPath = WriteConfig(config);
        var output = Path.Combine(_work, "x.mcp.json");

        var exit = await RunCliAsync("configure", "claude", "--config", configPath, "--agent", TestNode.AgentA, "--out", output,
            "--bridge", Path.Combine(_work, "missing", "aex-mcp.dll"));

        Assert.Equal(ExitCodes.InvalidConfig, exit);
        Assert.False(File.Exists(output));
        Assert.Empty(new GrantStore(new NodeStateStore(config.StateDir)).List());
    }

    [Fact]
    public void Bridge_resolution_prefers_explicit_then_sibling_then_published_then_repo_build()
    {
        var aexDir = Path.Combine(_work, "aexbin");
        var repo = Path.Combine(_work, "repo");
        Directory.CreateDirectory(aexDir);

        Assert.Null(ConfigureCommands.ResolveBridge(null, aexDir, repo));

        var repoDll = Path.Combine(repo, "src", "AgentExchange.McpBridge", "bin", "Debug", "net10.0", "aex-mcp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(repoDll)!);
        File.WriteAllText(repoDll, "x");
        Assert.Equal(("dotnet", repoDll), Flatten(ConfigureCommands.ResolveBridge(null, aexDir, repo)));

        var publishedUnderRepo = Path.Combine(repo, ".local", "bin", "aex-mcp", "aex-mcp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(publishedUnderRepo)!);
        File.WriteAllText(publishedUnderRepo, "x");
        Assert.Equal(("dotnet", publishedUnderRepo), Flatten(ConfigureCommands.ResolveBridge(null, aexDir, repo)));

        var publishedSibling = Path.Combine(_work, "aex-mcp", "aex-mcp.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(publishedSibling)!);
        File.WriteAllText(publishedSibling, "x");
        Assert.Equal(("dotnet", publishedSibling), Flatten(ConfigureCommands.ResolveBridge(null, aexDir, repo)));

        var siblingDll = Path.Combine(aexDir, "aex-mcp.dll");
        File.WriteAllText(siblingDll, "x");
        Assert.Equal(("dotnet", siblingDll), Flatten(ConfigureCommands.ResolveBridge(null, aexDir, repo)));

        var siblingExe = Path.Combine(aexDir, OperatingSystem.IsWindows() ? "aex-mcp.exe" : "aex-mcp");
        File.WriteAllText(siblingExe, "x");
        var exe = ConfigureCommands.ResolveBridge(null, aexDir, repo)!.Value;
        Assert.Equal(siblingExe, exe.Command);
        Assert.Empty(exe.Args);

        Assert.Null(ConfigureCommands.ResolveBridge(Path.Combine(_work, "nope.dll"), aexDir, repo));
    }

    [Fact]
    public void Concurrent_grant_writers_never_lose_a_grant()
    {
        var stateDir = Path.Combine(_work, "state");
        Parallel.For(0, 24, i => new GrantStore(new NodeStateStore(stateDir)).Create("ws", $"demo/agent-{i % 3}", null));

        var grants = new GrantStore(new NodeStateStore(stateDir)).List();
        Assert.Equal(24, grants.Count);
        Assert.Equal(24, grants.Select(g => g.GrantId).Distinct().Count());
    }

    [Theory]
    [InlineData("demo/claude-a", "demo_claude-a")]
    [InlineData("../../etc", "_.._etc")]
    [InlineData("a b:c", "a_b_c")]
    public void Grant_file_names_are_sanitized(string agentId, string expected) =>
        Assert.Equal(expected, GrantStore.SanitizeForFileName(agentId));

    public ValueTask DisposeAsync()
    {
        try
        {
            if (Directory.Exists(_work))
            {
                Directory.Delete(_work, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best effort.
        }

        return ValueTask.CompletedTask;
    }

    private static (string, string) Flatten((string Command, IReadOnlyList<string> Args)? launcher) =>
        (launcher!.Value.Command, launcher.Value.Args.Single());

    private string WriteConfig(NodeConfig config)
    {
        Directory.CreateDirectory(_work);
        var path = Path.Combine(_work, "node.json");
        File.WriteAllText(path, JsonSerializer.Serialize(config, AexProtocol.Json));
        return path;
    }

    private static Task<int> RunCliAsync(params string[] args)
    {
        var root = new RootCommand { SessionCommands.Create(), ConfigureCommands.Create() };
        return root.Parse(args).InvokeAsync(cancellationToken: Ct);
    }
}
