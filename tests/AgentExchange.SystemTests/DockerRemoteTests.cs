using System.Diagnostics;
using AgentExchange.Contracts;
using AgentExchange.SystemTests.Harness;

namespace AgentExchange.SystemTests;

/// <summary>
/// Scripted M3-REM-1 and M3-OPS-1 (opt-in: <c>AEX_DOCKER_REMOTE=1</c>, or scripts/remote-docker-proof.ps1|.sh).
/// Node B runs in a container on an internal Docker network, is initialised from a single-use code, and reaches the
/// containerised Hub only over HTTPS; Node A runs natively. The M1 checks (message, reply, read, ack, claim race)
/// pass between them; then the Hub process is crashed, Compose restarts it, and both Nodes recover on their own.
/// What this does and does not prove: docs/REMOTE.md, "Proof without a second PC".
/// </summary>
public sealed class DockerRemoteTests(E2eReport report)
{
    private const string AgentA = LocalCluster.AgentA;
    private const string AgentB = LocalCluster.AgentB;

    [Fact]
    public async Task Remote_node_in_a_container_enrolls_by_code_talks_over_https_and_survives_a_hub_crash()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("AEX_DOCKER_REMOTE") == "1",
            "Opt-in: set AEX_DOCKER_REMOTE=1 (needs Docker); see scripts/remote-docker-proof.ps1|.sh.");

        await using var stack = await DockerRemoteTopology.StartAsync();

        // Enrollment by code only: A natively, B inside its container. Nothing is copied into the container.
        await stack.StartNodeAAsync(await stack.IssueCodeAsync(DockerRemoteTopology.NodeA, AgentA, stack.HubUrl));
        var codeB = await stack.IssueCodeAsync(DockerRemoteTopology.NodeB, AgentB, DockerRemoteTopology.HubHttpsInside);
        var plain = await stack.InitNodeBAsync("http://hub:7000", codeB);
        report.Check("M3-REM-1 node B refuses plain HTTP to a non-loopback Hub", plain.ExitCode == 2 && plain.Output.Contains("plain HTTP", StringComparison.Ordinal), plain.Output);
        var init = await stack.InitNodeBAsync(DockerRemoteTopology.HubHttpsInside, codeB);
        report.Check("M3-REM-1 node B initialised from a single-use code over HTTPS", init.ExitCode == 0, init.Output);
        await stack.StartNodeBAsync();
        var statusB = (await stack.StatusBAsync())!;
        report.Check("M3-REM-1 node B online over HTTPS + SignalR",
            statusB is { State: NodeStates.Online, SignalRConnected: true } && statusB.HubUrl.StartsWith("https://hub:", StringComparison.Ordinal),
            $"{statusB.State} {statusB.HubUrl}");
        report.Check("M3-REM-1 node B's network reaches the Hub's HTTPS port", await stack.BCanReachAsync("hub", 7443));
        report.Check("M3-REM-1 node B cannot reach the database", !await stack.BCanReachAsync("db", 5432));
        report.Check("M3-REM-1 node B cannot reach node A or the host",
            !await stack.BCanReachAsync("host.docker.internal", stack.A.Port) && !await stack.BCanReachAsync("host.docker.internal", stack.HttpPort));

        var simA = await stack.StartSimAAsync(await stack.GrantAAsync(AgentA), "sim-a-docker");
        var simB = await stack.StartSimBAsync(await stack.GrantBAsync(AgentB), "sim-b-docker");
        try
        {
            var whoB = await simB.ToolAsync(McpToolNames.AgentWhoami);
            report.Check("M3-REM-1 the containerised agent runs on node B", whoB.S("nodeId") == DockerRemoteTopology.NodeB && whoB.S("agentId") == AgentB, whoB.R.ToJsonString());

            await RoundTripAsync(simA, simB, AgentB, "docker-remote", withClaim: true);

            // M3-OPS-1: crash the Hub process; Compose restarts the container; both Nodes recover unaided.
            var restartsBefore = await stack.HubRestartCountAsync();
            var clock = Stopwatch.StartNew();
            await stack.CrashHubAsync();
            await stack.A.WaitStateAsync(NodeStates.Degraded, TimeSpan.FromSeconds(60));
            report.Check("M3-OPS-1 node A notices the Hub is gone", true);
            await stack.WaitHubReadyAsync(TimeSpan.FromSeconds(120));
            var restartsAfter = await stack.HubRestartCountAsync();
            report.Check("M3-OPS-1 Compose restarted the crashed Hub (restart: unless-stopped)", restartsAfter == restartsBefore + 1,
                $"RestartCount {restartsBefore} -> {restartsAfter}");
            await stack.A.WaitOnlineAsync(TimeSpan.FromSeconds(90));
            await stack.WaitBOnlineAsync(TimeSpan.FromSeconds(90));
            report.Timing("hub crash to both nodes online (compose restart)", clock.Elapsed);
            report.Check("M3-OPS-1 both nodes back online without intervention", true, $"{clock.Elapsed.TotalSeconds:F1}s");

            await RoundTripAsync(simB, simA, AgentA, "after-hub-restart", withClaim: false);
        }
        finally
        {
            await simA.DisposeAsync();
            await simB.DisposeAsync();
        }

        report.Evidence("docker-remote", new
        {
            compose = stack.ComposeFile,
            nodeA = new { stack.A.NodeId, hubUrl = stack.HubUrl },
            nodeB = new { nodeId = DockerRemoteTopology.NodeB, hubUrl = DockerRemoteTopology.HubHttpsInside, network = "remote (internal)" },
            runDir = stack.RunDir,
        });
    }

    /// <summary>The M1 protocol checks between two agents: question, reply in thread, read, ack and (optionally) a claim race.</summary>
    private async Task RoundTripAsync(SimulatedAgent asker, SimulatedAgent answerer, string answererAgent, string tag, bool withClaim)
    {
        var subject = $"DEMO-142 {tag}";
        var sent = await asker.ToolAsync(McpToolNames.MessageSend, new
        {
            to = new[] { answererAgent },
            subject,
            body = $"Question from {asker.Name}: normalised scores 0..1?",
            type = MessageTypes.Question,
            work_item = LocalCluster.WorkItem,
        });
        var threadId = sent.S("threadId");
        var questionId = sent.S("messageId");

        var got = await answerer.WaitInboxAsync(new { subject });
        report.Check($"AC-16 [{tag}] question delivered with sender and work item",
            SimResponse.Get(got.R, "match.messageId")?.GetValue<string>() == questionId
            && SimResponse.Get(got.R, "match.workItemKey")?.GetValue<string>() == LocalCluster.WorkItem, got.R.ToJsonString());

        var reply = await answerer.ToolAsync(McpToolNames.MessageReply, new { thread_id = threadId, parent_message_id = questionId, body = $"Agreed ({tag})" });
        var read = await answerer.ToolAsync(McpToolNames.MessageMarkRead, new { message_id = questionId });
        var ack = await answerer.ToolAsync(McpToolNames.MessageAck, new { message_id = questionId });
        report.Check($"AC-16 [{tag}] reply, read and ack accepted", reply.Ok && read.Ok && ack.Ok,
            $"{reply.Error?.ToJsonString()} {read.Error?.ToJsonString()} {ack.Error?.ToJsonString()}");

        var answer = await asker.WaitInboxAsync(new { thread_id = threadId, body_contains = $"Agreed ({tag})" });
        var answerId = SimResponse.Get(answer.R, "match.messageId")!.GetValue<string>();
        var ackAnswer = await asker.ToolAsync(McpToolNames.MessageAck, new { message_id = answerId });
        report.Check($"AC-16 [{tag}] reply arrives in the same thread and is acknowledged", ackAnswer.Ok, ackAnswer.Error?.ToJsonString());

        if (!withClaim)
        {
            return;
        }

        var claim = await answerer.ToolAsync(McpToolNames.WorkClaim, new { work_item = LocalCluster.WorkItem, ttl_seconds = 120 });
        var conflict = await asker.ToolAsync(McpToolNames.WorkClaim, new { work_item = LocalCluster.WorkItem, ttl_seconds = 120 });
        report.Check($"AC-16 [{tag}] claim held across machines, the other side gets claim_conflict",
            claim.Ok && !conflict.Ok && conflict.ErrorCode == ErrorCodes.ClaimConflict, conflict.Error?.ToJsonString());
        var release = await answerer.ToolAsync(McpToolNames.WorkRelease, new
        {
            claim_id = claim.S("claimId"),
            fencing_token = SimResponse.Get(claim.R, "fencingToken")!.GetValue<long>(),
        });
        report.Check($"AC-16 [{tag}] claim released", release.Ok, release.Error?.ToJsonString());
    }
}
