using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.SystemTests.Harness;

namespace AgentExchange.SystemTests;

/// <summary>
/// M4c (ADR-0009) with real processes, no LLM: two <c>aex agent run</c> runners, each driving a fake <c>claude</c>
/// (<c>aex-sim -p</c>) through its own Node and bridge, work DEMO-140 unattended in their own worktrees. claude-b parks
/// DEMO-144 on the human; the run waits for free until the human answers in the chat room, then the same agent
/// finishes it, the epic completes, and both runners stop by themselves and leave reports. A second test stops a
/// waiting run from the chat room.
/// </summary>
public sealed class RunnerSystemTests(E2eReport report)
{
    private const string Epic = "DEMO-140";
    private const string Handle = "antonio";
    private const string Human = SystemNodes.HumanAgentPrefix + Handle;

    [Fact]
    public async Task Two_unattended_runners_finish_the_epic_and_a_parked_item_waits_for_the_human()
    {
        var (dir, cluster) = await StartAsync("runner-epic");
        await using var _ = cluster;
        using var browser = await LoginAsync(cluster);
        var repo = CreateRepo(dir);

        var runnerB = StartRunner(cluster, cluster.B, LocalCluster.AgentB, repo, park: "DEMO-144");
        var runnerA = StartRunner(cluster, cluster.A, LocalCluster.AgentA, repo);

        // claude-b does DEMO-142, then parks DEMO-144 on the human; claude-a does DEMO-143, and DEMO-145 waits behind DEMO-144.
        var board = await Poll.ResultAsync(async () =>
        {
            var b = await BoardAsync(browser);
            return State(b, "DEMO-144") == WorkStates.Waiting && State(b, "DEMO-143") == WorkStates.Done ? b : null;
        }, TimeSpan.FromSeconds(120));
        var parked = Item(board, "DEMO-144").Plan!;
        report.Check("M4c work_park: DEMO-144 waits for the human, still claude-b's, claim released",
            parked.ParkedBy == LocalCluster.AgentB && parked.WaitingOn == Human && Item(board, "DEMO-144").ActiveClaims.Count == 0,
            $"{parked.State} {parked.ParkedBy} {parked.WaitingOn}");
        report.Check("M4c both runs show on the board while they wait",
            board.Runs is { Count: 2 } runs && runs.All(r => r.State is RunStates.Waiting or RunStates.Running && r.Branch!.StartsWith("aex/", StringComparison.Ordinal)),
            string.Join("; ", board.Runs?.Select(r => $"{r.AgentId} {r.State}") ?? []));

        // Nothing runs while nothing is ready: both runs stay waiting and use no turns.
        var turnsBefore = (await BoardAsync(browser)).Runs!.Sum(r => r.TurnsUsed);
        await Task.Delay(TimeSpan.FromSeconds(5));
        var idle = await BoardAsync(browser);
        report.Check("M4c no turn runs while the agents wait for the human",
            idle.Runs!.All(r => r.State == RunStates.Waiting) && idle.Runs!.Sum(r => r.TurnsUsed) == turnsBefore,
            string.Join("; ", idle.Runs!.Select(r => $"{r.AgentId} {r.State} {r.TurnsUsed}")));

        // The human answers in the park notice's thread: the same agent finishes it, and the rest of the epic follows.
        var notice = (await RoomAsync(browser)).Messages.Single(m => m.WorkItemKey == "DEMO-144" && m.Subject.StartsWith("DEMO-144 waiting for", StringComparison.Ordinal));
        (await browser.PostAsJsonAsync(Ui(M3Routes.UiMessages), new HumanPostRequest("Copy approved: 'No similar products found.'", notice.MessageId), AexProtocol.Json))
            .EnsureSuccessStatusCode();

        var exited = await runnerA.WaitForExitAsync(TimeSpan.FromSeconds(180)) & await runnerB.WaitForExitAsync(TimeSpan.FromSeconds(60));
        var final = await BoardAsync(browser);
        report.Check("M4c the epic completes unattended after the human's answer",
            final.Epics.Single(e => e.Progress.EpicKey == Epic).Progress.Complete && Item(final, "DEMO-144").Plan!.CompletedBy == LocalCluster.AgentB,
            $"{final.Epics.Single(e => e.Progress.EpicKey == Epic).Progress.Done}/{final.Epics.Single(e => e.Progress.EpicKey == Epic).Progress.Total}");
        report.Check("M4c both runners stop by themselves (exit 0) with reason epic_complete",
            exited && runnerA.ExitCode == 0 && runnerB.ExitCode == 0 && final.Runs!.All(r => r.State == RunStates.Stopped && r.StopReason == RunStopReasons.EpicComplete),
            $"exit {runnerA.ExitCode}/{runnerB.ExitCode}; " + string.Join("; ", final.Runs?.Select(r => $"{r.AgentId} {r.State} {r.StopReason}") ?? []) +
            "\n" + LocalCluster.Tail(runnerA.ReadLog()) + "\n" + LocalCluster.Tail(runnerB.ReadLog()));

        var room = await RoomAsync(browser);
        report.Check("M4c each run posts a report to the room",
            final.Runs!.All(r => room.Messages.Any(m => m.MessageId == r.ReportMessageId && m.Subject.StartsWith($"Run report: {r.AgentId}", StringComparison.Ordinal))),
            string.Join("; ", room.Messages.Where(m => m.Subject.StartsWith("Run report", StringComparison.Ordinal)).Select(m => m.Subject)));

        var branchB = final.Runs!.Single(r => r.AgentId == LocalCluster.AgentB).Branch!;
        var logB = Git(repo, "log", "--format=%s", branchB);
        report.Check("M4c claude-b's commits are on its own run branch, and the base branch is untouched",
            logB.Contains("DEMO-142", StringComparison.Ordinal) && logB.Contains("DEMO-144", StringComparison.Ordinal)
            && Git(repo, "log", "--format=%s", "main").Trim() == "initial",
            logB);
    }

    [Fact]
    public async Task Stop_in_the_chat_room_ends_a_waiting_run_and_it_reports_why()
    {
        var (dir, cluster) = await StartAsync("runner-stop");
        await using var _ = cluster;
        using var browser = await LoginAsync(cluster);
        var repo = CreateRepo(dir);

        // claude-b parks its first item, so it has nothing left and waits.
        var runner = StartRunner(cluster, cluster.B, LocalCluster.AgentB, repo, park: "DEMO-142");
        var run = await Poll.ResultAsync(async () =>
        {
            var b = await BoardAsync(browser);
            return State(b, "DEMO-142") == WorkStates.Waiting && b.Runs?.SingleOrDefault() is { State: RunStates.Waiting } r ? r : null;
        }, TimeSpan.FromSeconds(120));

        var clock = Stopwatch.StartNew();
        (await browser.PostAsJsonAsync(Ui(M4cRoutes.UiRunStop, ("runId", run.RunId)), new { }, AexProtocol.Json)).EnsureSuccessStatusCode();
        var exited = await runner.WaitForExitAsync(TimeSpan.FromSeconds(60));
        var stopped = (await BoardAsync(browser)).Runs!.Single();

        report.Check("M4c Stop in the chat room ends a waiting run within seconds",
            exited && runner.ExitCode == 0 && clock.Elapsed < TimeSpan.FromSeconds(30), $"{clock.Elapsed.TotalSeconds:0.0}s exit {runner.ExitCode}\n{LocalCluster.Tail(runner.ReadLog())}");
        report.Check("M4c the run records why it stopped and who pressed Stop",
            stopped is { State: RunStates.Stopped, StopReason: RunStopReasons.StopRequested, StopRequestedBy: Human },
            $"{stopped.State} {stopped.StopReason} {stopped.StopRequestedBy}");
        var report1 = (await RoomAsync(browser)).Messages.Single(m => m.MessageId == stopped.ReportMessageId);
        report.Check("M4c the report lists the item still waiting on a human",
            report1.Subject == $"Run report: {LocalCluster.AgentB} on {Epic} (0 done, 0 in review, 1 waiting)", report1.Subject);
    }

    private static async Task<(string Dir, LocalCluster Cluster)> StartAsync(string label)
    {
        var dir = Directory.CreateTempSubdirectory($"aex-{label}-").FullName;
        var issues = Path.Combine(dir, "issues.json");
        var pad = Path.Combine(dir, "scratchpad.md");
        // Autonomous overnight run: DEMO-144 loses its aex-supervised label (review is covered elsewhere).
        File.WriteAllText(issues, File.ReadAllText(Path.Combine(Paths.RepoRoot, "examples", "fake-jira", "issues.json"))
            .Replace(", \"aex-supervised\"", "", StringComparison.Ordinal));
        File.Copy(Path.Combine(Paths.RepoRoot, "examples", "fake-confluence", "scratchpad.md"), pad);
        var ws = "Workspaces__" + LocalCluster.Workspace + "__";
        var cluster = await LocalCluster.StartAsync(label, new Dictionary<string, string>
        {
            [ws + "Jira__Mode"] = "fake",
            [ws + "Jira__BaseUrl"] = "https://example.atlassian.net",
            [ws + "Jira__ProjectKeys__0"] = "DEMO",
            [ws + "Jira__FixturePath"] = issues,
            [ws + "Scratchpad__Mode"] = "fake",
            [ws + "Scratchpad__FixturePath"] = pad,
            [ws + "Scratchpad__WorkingCopyPath"] = Path.Combine(dir, "working.md"),
            [ws + "Supervision"] = "autonomous",
        });
        return (dir, cluster);
    }

    private static async Task<HttpClient> LoginAsync(LocalCluster cluster)
    {
        var (exit, output) = await cluster.RunAexAsync(
            ["admin", "human", "add", "--hub-url", cluster.HubUrl, "--handle", Handle, "--workspace", LocalCluster.Workspace, "--display-name", "Antonio"],
            new Dictionary<string, string> { ["AEX_ADMIN_TOKEN"] = cluster.AdminToken });
        var token = output.Split('\n').Select(l => l.Trim()).First(l => l.StartsWith("ui token", StringComparison.Ordinal))["ui token".Length..].Trim();
        Assert.Equal(0, exit);
        var browser = new HttpClient(new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() })
        {
            BaseAddress = new Uri(cluster.HubUrl),
            Timeout = TimeSpan.FromSeconds(30),
        };
        (await browser.PostAsJsonAsync(M3Routes.UiLogin, new UiLoginRequest(token), AexProtocol.Json)).EnsureSuccessStatusCode();
        return browser;
    }

    private static ManagedProcess StartRunner(LocalCluster cluster, NodeHandle node, string agent, string repo, string? park = null)
    {
        var env = new Dictionary<string, string> { ["AEX_FAKE_PARK_ON"] = Human };
        if (park is not null)
        {
            env["AEX_FAKE_PARK"] = park;
        }

        var runner = cluster.Track(new ManagedProcess($"runner-{node.Name}", "dotnet",
        [
            Paths.Dll("AgentExchange.Node", "aex"), "agent", "run", "--config", node.ConfigPath, "--agent", agent, "--epic", Epic,
            "--repo", repo, "--hours", "1", "--max-turns", "20", "--max-turns-per-hour", "30", "--stop-grace-seconds", "5",
            "--claude", Paths.Dll("AgentExchange.Simulator", "aex-sim"), "--bridge", Paths.Dll("AgentExchange.McpBridge", "aex-mcp"),
            "--started-by", "system-test",
        ], Path.Combine(cluster.RunDir, $"runner-{node.Name}.log"), env));
        runner.Start();
        return runner;
    }

    private static string CreateRepo(string dir)
    {
        var repo = Path.Combine(dir, "repo");
        Directory.CreateDirectory(repo);
        Git(repo, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(repo, "README.md"), "demo\n");
        Git(repo, "add", "README.md");
        Git(repo, "-c", "user.name=test", "-c", "user.email=test@example.invalid", "commit", "-q", "-m", "initial");
        return repo;
    }

    private static string Git(string repo, params string[] args)
    {
        var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, WorkingDirectory = repo };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var git = Process.Start(start)!;
        var output = git.StandardOutput.ReadToEnd();
        var error = git.StandardError.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0 ? output : throw new InvalidOperationException($"git {string.Join(' ', args)}: {error}");
    }

    private static string Ui(string route, params (string Name, object Value)[] values) =>
        HubRoutes.Format(route, [("workspace", LocalCluster.Workspace), .. values.Select(v => (v.Name, v.Value.ToString()!))]);

    private static async Task<WorkBoard> BoardAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<WorkBoard>(Ui(M4bRoutes.UiBoard), AexProtocol.Json))!;

    private static async Task<RoomPage> RoomAsync(HttpClient browser) =>
        (await browser.GetFromJsonAsync<RoomPage>(Ui(M3Routes.UiRoom) + "?limit=200", AexProtocol.Json))!;

    private static WorkItemDto Item(WorkBoard board, string key) => board.Epics.SelectMany(e => e.Items).Single(i => i.Key == key);

    private static string? State(WorkBoard board, string key) => board.Epics.SelectMany(e => e.Items).SingleOrDefault(i => i.Key == key)?.Plan?.State;
}
