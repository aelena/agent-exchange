using System.Text.Json.Nodes;
using AgentExchange.Contracts;
using AgentExchange.SystemTests.Harness;

namespace AgentExchange.SystemTests;

/// <summary>
/// M4b (ADR-0007) with real processes, no LLM: a Hub with the example Jira fixture and scratchpad, and two simulated
/// agents (claude-a frontend, claude-b backend) that loop <c>work_next(claim) → work_complete</c> through their own
/// Nodes and bridges until the DEMO-140 epic is done. The coordinator's "ready" notices reach the right agent's inbox
/// via its Node, and the epic-complete notice reaches both.
/// </summary>
public sealed class EpicRunSystemTests(E2eReport report)
{
    private const string Epic = "DEMO-140";

    [Fact]
    public async Task Two_agents_work_an_epic_to_completion_in_dependency_order()
    {
        var dir = Directory.CreateTempSubdirectory("aex-epic-e2e-").FullName;
        var issues = Path.Combine(dir, "issues.json");
        var pad = Path.Combine(dir, "scratchpad.md");
        // No human approves here, so DEMO-144 loses its aex-supervised label (SupervisionModelTests covers it).
        File.WriteAllText(issues, File.ReadAllText(Path.Combine(Paths.RepoRoot, "examples", "fake-jira", "issues.json"))
            .Replace(", \"aex-supervised\"", "", StringComparison.Ordinal));
        File.Copy(Path.Combine(Paths.RepoRoot, "examples", "fake-confluence", "scratchpad.md"), pad);
        var ws = "Workspaces__" + LocalCluster.Workspace + "__";
        await using var cluster = await LocalCluster.StartAsync("epic", new Dictionary<string, string>
        {
            [ws + "Jira__Mode"] = "fake",
            [ws + "Jira__BaseUrl"] = "https://example.atlassian.net",
            [ws + "Jira__ProjectKeys__0"] = "DEMO",
            [ws + "Jira__FixturePath"] = issues,
            [ws + "Scratchpad__Mode"] = "fake",
            [ws + "Scratchpad__FixturePath"] = pad,
            [ws + "Scratchpad__WorkingCopyPath"] = Path.Combine(dir, "working.md"),

            // An overnight run (ADR-0008): completions are final, scratchpad changes apply at once.
            [ws + "Supervision"] = "autonomous",
        });
        var simA = await SimulatedAgent.StartAsync(cluster, cluster.A, await cluster.CreateGrantAsync(cluster.A, LocalCluster.AgentA), "sim-epic-a");
        var simB = await SimulatedAgent.StartAsync(cluster, cluster.B, await cluster.CreateGrantAsync(cluster.B, LocalCluster.AgentB), "sim-epic-b");
        try
        {
            SimResponse epic = null!;
            await Poll.UntilAsync(async () =>
            {
                epic = await simA.ToolAsync(McpToolNames.WorkList, new { epic = Epic });
                return epic.Ok && SimResponse.Get(epic.R, "progress.total")?.GetValue<int>() == 6;
            }, TimeSpan.FromSeconds(60), () => "the plan never synced: " + epic?.R.ToJsonString());
            report.Check("M4b plan from Jira + scratchpad: 6 items under DEMO-140, 1 done, DEMO-142 ready",
                SimResponse.Get(epic.R, "progress.done")?.GetValue<int>() == 1 && SimResponse.Get(epic.R, "progress.ready")?.GetValue<int>() == 1,
                epic.R["progress"]?.ToJsonString());

            var nothing = await simA.ToolAsync(McpToolNames.WorkNext, new { epic = Epic });
            report.Check("M4b work_next tells claude-a why nothing is ready (DEMO-143 blocked by DEMO-142)",
                SimResponse.Get(nothing.R, "item") is null && nothing.S("summary").Contains("DEMO-143 blocked by DEMO-142", StringComparison.Ordinal),
                nothing.S("summary"));

            // claude-b takes and finishes DEMO-142; claude-a must hear that DEMO-143 is ready, through Node A.
            var hintsBefore = (await cluster.A.TryStatusAsync())!.HintsReceived;
            var first = await simB.ToolAsync(McpToolNames.WorkNext, new { epic = Epic, claim = true });
            report.Check("M4b work_next claim:true gives claude-b its assigned DEMO-142", first.S("item.key") == "DEMO-142" && first.S("claim.claimId").Length > 0,
                first.S("summary"));
            var done = await CompleteAsync(simB, first);
            report.Check("M4b work_complete records DEMO-142 done and unblocks DEMO-143 and DEMO-144",
                done.S("item.plan.state") == WorkStates.Done && done.R["unblocked"]?.AsArray().Select(k => k!.GetValue<string>()).SequenceEqual(["DEMO-143", "DEMO-144"]) == true,
                done.R.ToJsonString());

            var padUpdate = await simB.ToolAsync(McpToolNames.ScratchpadUpdate, new
            {
                op = ScratchpadOps.ResolveQuestion,
                text = "0..1, formatted by the frontend",
                work_item = "DEMO-142",
                question = "DEMO-142: is the score normalised to 0..1, or 0..100? Frontend prefers 0..1 and formats it.",
            });
            var working = File.Exists(Path.Combine(dir, "working.md")) ? await File.ReadAllTextAsync(Path.Combine(dir, "working.md")) : string.Empty;
            report.Check("M4b.2 scratchpad_update ticks the DEMO-142 question on the working copy (autonomous), fixture untouched",
                padUpdate.S("change.status") == ScratchpadChangeStatuses.Applied && working.Contains("- [x] DEMO-142: is the score normalised", StringComparison.Ordinal)
                && !(await File.ReadAllTextAsync(pad)).Contains("[x] DEMO-142", StringComparison.Ordinal),
                padUpdate.R.ToJsonString());

            await Poll.UntilAsync(async () => (await cluster.A.TryStatusAsync())!.HintsReceived > hintsBefore, TimeSpan.FromSeconds(15), () => "no hint on Node A");
            var inboxA = await simA.ToolAsync(McpToolNames.MessageInbox);
            var notice = inboxA.R["messages"]!.AsArray().OfType<JsonObject>().FirstOrDefault(m => m["fromAgentId"]?.GetValue<string>() == SystemAgents.Coordinator);
            report.Check("M4b coordinator notice 'DEMO-143 ready' reaches claude-a through its Node (fromKind system)",
                notice?["subject"]?.GetValue<string>() == "DEMO-143 ready (unblocked by DEMO-142)" && notice["fromKind"]?.GetValue<string>() == ParticipantKinds.System,
                inboxA.R.ToJsonString());

            // Both agents loop until nothing more is handed out.
            var order = new List<string> { "DEMO-142" };
            for (var round = 0; round < 10; round++)
            {
                var progressed = false;
                foreach (var sim in new[] { simA, simB })
                {
                    var next = await sim.ToolAsync(McpToolNames.WorkNext, new { epic = Epic, claim = true });
                    if (next.Ok && SimResponse.Get(next.R, "claim") is JsonObject)
                    {
                        order.Add(next.S("item.key"));
                        await CompleteAsync(sim, next);
                        progressed = true;
                    }
                }

                if (!progressed)
                {
                    break;
                }
            }

            report.Check("M4b every item completed exactly once, after its dependencies",
                order.Count == 5 && order.Distinct().Count() == 5 && order[^1] == "DEMO-146"
                && order.IndexOf("DEMO-145") > Math.Max(order.IndexOf("DEMO-143"), order.IndexOf("DEMO-144")),
                string.Join(" → ", order));

            var final = await simB.ToolAsync(McpToolNames.WorkList, new { epic = Epic });
            report.Check("M4b epic progress reports DEMO-140 complete", SimResponse.Get(final.R, "progress.complete")?.GetValue<bool>() == true,
                final.R["progress"]?.ToJsonString());

            foreach (var (sim, name) in new[] { (simA, "claude-a"), (simB, "claude-b") })
            {
                SimResponse inbox = null!;
                await Poll.UntilAsync(async () =>
                {
                    inbox = await sim.ToolAsync(McpToolNames.MessageInbox, new { limit = 100 });
                    return inbox.R["messages"]!.AsArray().Any(m => m?["subject"]?.GetValue<string>().StartsWith("DEMO-140 epic complete", StringComparison.Ordinal) == true);
                }, TimeSpan.FromSeconds(15), () => $"{name} got no epic-complete notice");
                report.Check($"M4b {name} receives the epic-complete notice", true);
            }
        }
        finally
        {
            await simA.DisposeAsync();
            await simB.DisposeAsync();
            Directory.Delete(dir, recursive: true);
        }
    }

    private static async Task<SimResponse> CompleteAsync(SimulatedAgent sim, SimResponse next)
    {
        var result = await sim.ToolAsync(McpToolNames.WorkComplete, new
        {
            work_item = next.S("item.key"),
            claim_id = next.S("claim.claimId"),
            fencing_token = SimResponse.Get(next.R, "claim.fencingToken")!.GetValue<long>(),
            summary = "Implemented; acceptance criteria met.",
            evidence = new[] { "commit 0000000 (simulated)", "tests: all green (simulated)" },
        });
        if (!result.Ok)
        {
            throw new InvalidOperationException("work_complete failed: " + result.R.ToJsonString());
        }

        return result;
    }
}
