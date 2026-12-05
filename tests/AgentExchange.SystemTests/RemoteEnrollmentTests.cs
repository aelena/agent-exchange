using System.Text.RegularExpressions;
using AgentExchange.Contracts;
using AgentExchange.SystemTests.Harness;

namespace AgentExchange.SystemTests;

/// <summary>
/// M3 track F with the real CLI: the operator issues a code (<c>aex admin enroll</c>), a third Node is set up from it
/// alone (<c>aex node init</c>: no token file copied), and an agent on it exchanges messages with an agent on node A.
/// </summary>
public sealed partial class RemoteEnrollmentTests(E2eReport report)
{
    private const string NodeC = "demo-node-c";

    [Fact]
    public async Task A_node_initialised_from_an_enrollment_code_joins_and_exchanges_messages()
    {
        await using var cluster = await LocalCluster.StartAsync("enroll-code");
        var admin = new Dictionary<string, string> { ["AEX_ADMIN_TOKEN"] = cluster.AdminToken };

        var (issueExit, issueOutput) = await cluster.RunAexAsync(
            ["admin", "enroll", "--hub-url", cluster.HubUrl, "--node-id", NodeC, "--owner", "dev-c",
             "--agent", $"{LocalCluster.Workspace}/{LocalCluster.AgentB}", "--device-alias", "remote laptop", "--ttl-hours", "1"], admin);
        var code = CodePattern().Match(issueOutput).Value;
        report.Check("M3-REM-1 aex admin enroll prints a single-use code and the init command",
            issueExit == 0 && code.Length > 40 && issueOutput.Contains($"aex node init --hub-url {cluster.HubUrl} --node-id {NodeC} --code {code}", StringComparison.Ordinal),
            issueExit == 0 ? null : issueOutput);

        var port = LocalCluster.FreePort();
        var stateDir = Path.Combine(cluster.RunDir, "node-c");
        var configPath = Path.Combine(cluster.RunDir, "node-c.settings.json");
        string[] init =
        [
            "node", "init", "--hub-url", cluster.HubUrl, "--node-id", NodeC, "--code", code,
            "--listen", $"http://127.0.0.1:{port}", "--state", stateDir, "--config", configPath, "--workspace", LocalCluster.Workspace,
        ];
        var (initExit, initOutput) = await cluster.RunAexAsync(init);
        var settings = File.Exists(configPath) ? await File.ReadAllTextAsync(configPath) : string.Empty;
        report.Check("M3-REM-1 aex node init redeems the code and writes config + token",
            initExit == 0 && File.Exists(Path.Combine(stateDir, "node.token")) && settings.Contains(NodeC, StringComparison.Ordinal),
            initOutput);
        report.Check("M3-REM-1 the written settings hold no secret",
            !settings.Contains(AexProtocol.NodeTokenPrefix, StringComparison.Ordinal) && !settings.Contains(code, StringComparison.Ordinal));

        var (refuseExit, refuseOutput) = await cluster.RunAexAsync(init);
        report.Check("M3-REM-1 init refuses to overwrite an enrolled node without --force", refuseExit == 2, refuseOutput);
        var (reuseExit, reuseOutput) = await cluster.RunAexAsync([.. init, "--force"]);
        report.Check("M3-REM-1 a used code is refused", reuseExit == 1 && reuseOutput.Contains("rejected the code", StringComparison.Ordinal), reuseOutput);

        var nodeC = NodeHandle.ForExisting(cluster.RunDir, NodeC, "node-c", port, configPath, stateDir);
        nodeC.Process = cluster.Track(nodeC.CreateProcess());
        nodeC.Process.Start();
        await nodeC.WaitOnlineAsync();

        var simA = await SimulatedAgent.StartAsync(cluster, cluster.A, await cluster.CreateGrantAsync(cluster.A, LocalCluster.AgentA), "sim-a-enroll");
        var simC = await SimulatedAgent.StartAsync(cluster, nodeC, await cluster.CreateGrantAsync(nodeC, LocalCluster.AgentB), "sim-c-enroll");
        try
        {
            var who = await simC.ToolAsync(McpToolNames.AgentWhoami);
            report.Check("M3-REM-1 the agent on the code-enrolled node runs on that node", who.S("nodeId") == NodeC, who.R.ToJsonString());

            var sent = await simA.ToolAsync(McpToolNames.MessageSend, new
            {
                to = new[] { LocalCluster.AgentB }, subject = "enroll-code round trip", body = "ping from node A", type = MessageTypes.Question,
            });
            var inbox = await simC.WaitInboxAsync(new { subject = "enroll-code round trip" });
            var reply = await simC.ToolAsync(McpToolNames.MessageReply, new
            {
                thread_id = sent.S("threadId"), parent_message_id = sent.S("messageId"), body = "pong from node C",
            });
            var back = await simA.WaitInboxAsync(new { thread_id = sent.S("threadId"), body_contains = "pong from node C" });
            report.Check("M3-REM-1 message and reply between node A and the code-enrolled node",
                inbox.Ok && reply.Ok && back.Ok && SimResponse.Get(back.R, "match.fromNodeId")?.GetValue<string>() == NodeC, back.R.ToJsonString());
        }
        finally
        {
            await simA.DisposeAsync();
            await simC.DisposeAsync();
        }
    }

    [GeneratedRegex("aexe_[A-Za-z0-9_-]+")]
    private static partial Regex CodePattern();
}
