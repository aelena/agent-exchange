using System.Net;
using System.Net.Http.Headers;
using AgentExchange.Contracts;
using AgentExchange.SystemTests.Harness;

namespace AgentExchange.SystemTests;

/// <summary>
/// M0 gate on one machine with real processes: Hub + two independently configured Nodes register with
/// distinct identities, survive a Node restart and a Hub restart, and cannot impersonate each other.
/// </summary>
public sealed class TopologyTests(E2eReport report)
{
    [Fact]
    public async Task Two_nodes_run_as_independent_processes_with_outbound_only_configuration()
    {
        await using var stack = await LocalCluster.StartAsync("topology");
        var a = (await stack.A.TryStatusAsync())!;
        var b = (await stack.B.TryStatusAsync())!;

        report.Check("AC-01 distinct node identities", a.NodeId == LocalCluster.NodeA && b.NodeId == LocalCluster.NodeB, $"{a.NodeId} / {b.NodeId}");
        report.Check("AC-01 distinct processes", a.ProcessId != b.ProcessId && a.ProcessId == stack.A.Process.ProcessId, $"pids {a.ProcessId} / {b.ProcessId}");
        report.Check("AC-01 distinct local API ports", a.ListenUrl != b.ListenUrl, $"{a.ListenUrl} / {b.ListenUrl}");
        report.Check("AC-01 distinct state roots", !string.Equals(a.StateDir, b.StateDir, StringComparison.OrdinalIgnoreCase), $"{a.StateDir} / {b.StateDir}");
        report.Check("AC-01 distinct credentials", stack.A.ReadNodeToken() != stack.B.ReadNodeToken());
        report.Check("AC-01 each node hosts only its own agent",
            a.HostedAgents.Single().AgentId == LocalCluster.AgentA && b.HostedAgents.Single().AgentId == LocalCluster.AgentB);

        var hubViewA = await stack.HubViewOfAsync(stack.A);
        var hubViewB = await stack.HubViewOfAsync(stack.B);
        report.Check("AC-01 hub sees both nodes online over SignalR",
            hubViewA is { Presence: "online", SignalRConnected: true } && hubViewB is { Presence: "online", SignalRConnected: true });

        var configA = await File.ReadAllTextAsync(stack.A.ConfigPath);
        var configB = await File.ReadAllTextAsync(stack.B.ConfigPath);
        report.Check("AC-03/AC-13 node configs reference only the hub, never the peer",
            !configA.Contains(stack.B.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            && !configA.Contains(LocalCluster.NodeB, StringComparison.Ordinal)
            && !configB.Contains(stack.A.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            && !configB.Contains(LocalCluster.NodeA, StringComparison.Ordinal));
        report.Check("AC-13 local APIs bind loopback only",
            a.ListenUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal) && b.ListenUrl.StartsWith("http://127.0.0.1:", StringComparison.Ordinal));

        report.Evidence("topology", new
        {
            hub = new { url = stack.HubUrl, pid = stack.Hub.ProcessId },
            nodeA = new { a.NodeId, a.ProcessId, a.ListenUrl, a.StateDir },
            nodeB = new { b.NodeId, b.ProcessId, b.ListenUrl, b.StateDir },
            database = new Npgsql.NpgsqlConnectionStringBuilder(stack.ConnectionString) { Password = null }.ConnectionString,
        });
    }

    [Fact]
    public async Task Node_restart_keeps_identity_and_does_not_affect_the_other_node()
    {
        await using var stack = await LocalCluster.StartAsync("node-restart");
        var before = (await stack.B.TryStatusAsync())!;

        await stack.B.Process.KillAsync();
        await Task.Delay(1000);
        var aWhileBDown = await stack.A.TryStatusAsync();
        report.Check("M0 node A unaffected while node B is down", aWhileBDown is { State: NodeStates.Online, SignalRConnected: true });

        stack.B.Process.Start();
        await stack.B.WaitOnlineAsync();
        var after = (await stack.B.TryStatusAsync())!;
        report.Check("M0 node B restarts with the same identity", after.NodeId == before.NodeId && after.ProcessId != before.ProcessId,
            $"pid {before.ProcessId} -> {after.ProcessId}");
        report.Check("M0 hub sees restarted node B online", (await stack.HubViewOfAsync(stack.B)).SignalRConnected);
    }

    [Fact]
    public async Task Both_nodes_recover_after_a_hub_restart()
    {
        await using var stack = await LocalCluster.StartAsync("hub-restart");

        await stack.Hub.KillAsync();
        await stack.A.WaitStateAsync(NodeStates.Degraded, TimeSpan.FromSeconds(30));
        await stack.B.WaitStateAsync(NodeStates.Degraded, TimeSpan.FromSeconds(30));
        report.Check("M0 nodes report degraded while the hub is down", true);

        var restart = System.Diagnostics.Stopwatch.StartNew();
        stack.Hub.Start();
        await stack.WaitHubReadyAsync();
        await stack.A.WaitOnlineAsync(TimeSpan.FromSeconds(60));
        await stack.B.WaitOnlineAsync(TimeSpan.FromSeconds(60));
        report.Timing("hub restart to both nodes online", restart.Elapsed);
        report.Check("M0 both nodes reconnect after hub restart", true, $"{restart.Elapsed.TotalSeconds:F1}s");
    }

    [Fact]
    public async Task A_node_credential_cannot_act_as_the_other_node()
    {
        await using var stack = await LocalCluster.StartAsync("impersonation");
        using var http = new HttpClient { BaseAddress = new Uri(stack.HubUrl) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", stack.A.ReadNodeToken());

        var asB = await http.PostAsync(HubRoutes.Format(HubRoutes.NodeHeartbeat, ("nodeId", LocalCluster.NodeB)), null);
        var sessionForB = await http.PostAsync(HubRoutes.Format(HubRoutes.NodeSessions, ("nodeId", LocalCluster.NodeA)),
            JsonContent(new StartSessionRequest(LocalCluster.Workspace, LocalCluster.AgentB)));

        report.Check("AC-02 node A cannot act as node B", asB.StatusCode == HttpStatusCode.Forbidden, $"{(int)asB.StatusCode}");
        report.Check("AC-02 node A cannot start a session for agent B", sessionForB.StatusCode == HttpStatusCode.Forbidden, $"{(int)sessionForB.StatusCode}");
        report.Check("AC-02 denials are audited",
            await stack.CountAsync("select count(*) from audit_events where \"Outcome\" = 'denied' and \"NodeId\" = 'demo-node-a'") >= 2);
    }

    private static StringContent JsonContent<T>(T value) =>
        new(System.Text.Json.JsonSerializer.Serialize(value, AexProtocol.Json), System.Text.Encoding.UTF8, "application/json");
}
