using AgentExchange.Contracts;
using AgentExchange.SystemTests.Harness;

namespace AgentExchange.SystemTests;

/// <summary>
/// M3-CTX-1/2 with real processes: a Hub configured with the fake Jira fixture and a fake scratchpad file, a
/// simulated agent reading them through its own Node and bridge, and <c>aex admin reload</c> after an edit
/// reaching the agent as a new version and the Nodes as a hint.
/// </summary>
public sealed class ContextSourcesSystemTests(E2eReport report)
{
    [Fact]
    public async Task Fake_jira_and_scratchpad_reach_an_agent_and_a_reload_publishes_an_edit()
    {
        var dir = Directory.CreateTempSubdirectory("aex-ctx-e2e-").FullName;
        var issues = Path.Combine(dir, "issues.json");
        var pad = Path.Combine(dir, "scratchpad.md");
        File.Copy(Path.Combine(Paths.RepoRoot, "examples", "fake-jira", "issues.json"), issues);
        File.Copy(Path.Combine(Paths.RepoRoot, "examples", "fake-confluence", "scratchpad.md"), pad);
        var ws = "Workspaces__" + LocalCluster.Workspace + "__";
        await using var cluster = await LocalCluster.StartAsync("context", new Dictionary<string, string>
        {
            [ws + "Jira__Mode"] = "fake",
            [ws + "Jira__BaseUrl"] = "https://example.atlassian.net",
            [ws + "Jira__ProjectKeys__0"] = "DEMO",
            [ws + "Jira__FixturePath"] = issues,
            [ws + "Scratchpad__Mode"] = "fake",
            [ws + "Scratchpad__FixturePath"] = pad,
        });
        var grant = await cluster.CreateGrantAsync(cluster.A, LocalCluster.AgentA);
        var sim = await SimulatedAgent.StartAsync(cluster, cluster.A, grant, "sim-context-a");
        try
        {
            // M3-CTX-1: the story arrives as a work item with acceptance criteria and freshness.
            SimResponse context = null!;
            await Poll.UntilAsync(async () =>
            {
                context = await sim.ToolAsync(McpToolNames.WorkGetContext, new { work_item = LocalCluster.WorkItem });
                return context.Ok && SimResponse.Get(context.R, "source")?.GetValue<string>() == "jira";
            }, TimeSpan.FromSeconds(60), () => "DEMO-142 never synced from Jira: " + context?.R.ToJsonString());
            report.Check("M3-CTX-1 Jira story is a work item with acceptance criteria",
                SimResponse.Get(context.R, "item.acceptanceCriteria")!.AsArray().Count == 4 && context.S("item.status") == "In Progress",
                context.R.ToJsonString());
            report.Check("M3-CTX-1 work_get_context carries freshness and the untrusted notice",
                context.S("freshness.status") == SourceStatuses.Ok && SimResponse.Get(context.R, "freshness.fetchedAt") is not null
                && context.S("notice").Contains("untrusted", StringComparison.Ordinal));

            // M3-CTX-2: scratchpad, then an edit + `aex admin reload` gives a new version and hints the Nodes.
            var first = await sim.ToolAsync(McpToolNames.WorkspaceScratchpad);
            var info = await sim.ToolAsync(McpToolNames.WorkspaceInfo);
            report.Check("M3-CTX-2 workspace_scratchpad returns the page",
                first.S("markdown").Contains("## Open questions", StringComparison.Ordinal) && first.S("source.status") == SourceStatuses.Ok,
                first.S("source.version"));
            report.Check("M3-CTX-2 workspace_info names Jira project and scratchpad",
                info.S("jira.projectKeys.0") == "DEMO" && info.S("scratchpad.title").StartsWith("DEMO epic scratchpad", StringComparison.Ordinal));

            var hintsBefore = (await cluster.B.TryStatusAsync())!.HintsReceived;
            await File.AppendAllTextAsync(pad, "\n- 2026-10-26: scores are normalised to 0..1 (agreed by Ana and Ben).\n");
            var (code, output) = await cluster.RunAexAsync(
                ["admin", "reload", "--workspace", LocalCluster.Workspace, "--hub-url", cluster.HubUrl],
                new Dictionary<string, string> { ["AEX_ADMIN_TOKEN"] = cluster.AdminToken });
            report.Check("M3-CTX-2 aex admin reload succeeds", code == 0 && output.Contains("scratchpad", StringComparison.Ordinal), output);

            var second = await sim.ToolAsync(McpToolNames.WorkspaceScratchpad);
            report.Check("M3-CTX-2 reload publishes the edited page as a new version",
                second.S("source.version") != first.S("source.version")
                && second.S("markdown").Contains("scores are normalised to 0..1", StringComparison.Ordinal));

            await Poll.UntilAsync(async () => (await cluster.B.TryStatusAsync())!.HintsReceived > hintsBefore,
                TimeSpan.FromSeconds(15), () => "Node B received no hint after the reload");
            report.Check("M3-CTX-2 nodes get a hint after the reload", true);
        }
        finally
        {
            await sim.DisposeAsync();
            Directory.Delete(dir, recursive: true);
        }
    }
}
