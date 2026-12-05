using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.ContextSourcesTests;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// M4c (ADR-0009): an agent parks an item on a human (claim released, item <c>waiting</c>, still its own), a human's
/// reply or Resume makes it ready for the same agent again; unattended runs are registered, reported, stopped from the
/// chat room, and leave a report.
/// </summary>
public sealed class ParkAndRunTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private const string Epic = "DEMO-140";
    private readonly string _dir = Directory.CreateTempSubdirectory("aex-park-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override IReadOnlyDictionary<string, string?> Settings
    {
        get
        {
            var fixture = Path.Combine(_dir, "scratchpad.md");
            File.Copy(Path.Combine(RepoRoot(), "examples", "fake-confluence", "scratchpad.md"), fixture, overwrite: true);
            return new Dictionary<string, string?>
            {
                [$"Workspaces:{WorkspaceSlug}:Jira:Mode"] = "fake",
                [$"Workspaces:{WorkspaceSlug}:Jira:BaseUrl"] = "https://example.atlassian.net",
                [$"Workspaces:{WorkspaceSlug}:Jira:ProjectKeys:0"] = "DEMO",
                [$"Workspaces:{WorkspaceSlug}:Jira:FixturePath"] = Path.Combine(RepoRoot(), "examples", "fake-jira", "issues.json"),
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:Mode"] = "fake",
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:FixturePath"] = fixture,
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:WorkingCopyPath"] = Path.Combine(_dir, "working", "scratchpad.md"),
            };
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task A_parked_item_waits_for_a_human_and_their_reply_makes_it_ready_for_the_same_agent()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;
        var claim = (await b.NextAsync(Epic, claim: true)).Claim!;

        var parked = await b.ParkAsync(claim, "Which score range does the frontend want, 0..1 or 0..100?", "human/antonio");

        Assert.Equal(WorkStates.Waiting, parked.Item.Plan!.State);
        Assert.Equal((AgentB, "human/antonio", AgentB), (parked.Item.Plan.ParkedBy, parked.Item.Plan.WaitingOn, parked.Item.Plan.AssignedAgentId));
        Assert.Empty(parked.Item.ActiveClaims);
        Assert.Equal(1, parked.Epic!.Waiting);
        Assert.False(parked.Replayed);
        Assert.True((await b.ParkAsync(claim, "Which score range does the frontend want, 0..1 or 0..100?", "human/antonio")).Replayed);

        // Nobody can take it meanwhile, not even its own agent; its dependents stay blocked.
        Assert.Equal(HttpStatusCode.Conflict, (await a.ClaimRawAsync("DEMO-142", new ClaimRequest(), Guid.NewGuid().ToString("N"))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await b.ClaimRawAsync("DEMO-142", new ClaimRequest(), Guid.NewGuid().ToString("N"))).StatusCode);
        var next = await b.NextAsync(Epic);
        Assert.Null(next.Item);
        Assert.Contains(next.Waiting, w => w.Key == "DEMO-142" && w.State == WorkStates.Waiting && w.Reason.StartsWith("waiting for human/antonio", StringComparison.Ordinal));
        Assert.Contains((await a.NextAsync(Epic)).Waiting, w => w.Key == "DEMO-143" && w.Reason.Contains("DEMO-142 (waiting for human/antonio)", StringComparison.Ordinal));

        // The human is asked; the agent isn't a recipient (it would owe the request a reply).
        var room = await PollAsync(() => human.RoomAsync(), r => r.Messages.Any(m => m.MessageId == parked.NoticeMessageId));
        var notice = room.Messages.Single(m => m.MessageId == parked.NoticeMessageId);
        Assert.Equal(("DEMO-142 waiting for human/antonio: Which score range does the frontend want, 0..1 or 0..100?", MessageTypes.ActionRequest),
            (notice.Subject, notice.Type));
        Assert.DoesNotContain((await b.InboxAsync()).Messages, m => m.MessageId == parked.NoticeMessageId);
        Assert.Empty((await b.CatchUpAsync()).OpenLoops.AwaitingYou);
        Assert.Contains((await b.ThreadAsync(parked.ThreadId)).Messages, m => m.MessageId == parked.NoticeMessageId); // it may read it

        // An agent's message in the item's thread doesn't resume it.
        await b.SendAsync(new SendMessageRequest(["human/antonio"], "DEMO-142 still blocked", "Still blocked on this, thanks.", MessageTypes.Information, "DEMO-142"));
        Assert.Equal(WorkStates.Waiting, (await b.EpicAsync(Epic)).Items.Single(i => i.Key == "DEMO-142").Plan!.State);

        // A human's reply does: ready again for claude-b only, and the coordinator passes the answer on.
        await human.PostAsync("0..1, the frontend formats it.", parked.NoticeMessageId);
        var item = (await b.EpicAsync(Epic)).Items.Single(i => i.Key == "DEMO-142");
        Assert.Equal((WorkStates.Ready, AgentB), (item.Plan!.State, item.Plan.AssignedAgentId));
        Assert.Contains((await b.InboxAsync()).Messages, m => m.Subject == "DEMO-142 ready for you again (human/antonio answered)"
            && m.Body.Contains("0..1, the frontend formats it.", StringComparison.Ordinal));
        Assert.Null((await a.NextAsync(Epic)).Item);
        Assert.Equal("DEMO-142", (await b.NextAsync(Epic, claim: true)).Claim!.WorkItemKey);
    }

    [Fact]
    public async Task Resume_on_the_board_makes_a_parked_item_ready_with_the_humans_note()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;
        var parked = await b.ParkAsync((await b.NextAsync(Epic, claim: true)).Claim!, "Needs the copy approved by marketing.");
        Assert.Null(parked.Item.Plan!.WaitingOn);
        var board = await human.BoardAsync();
        Assert.Equal(WorkStates.Waiting, board.Epics.Single(e => e.Progress.EpicKey == Epic).Items.Single(i => i.Key == "DEMO-142").Plan!.State);

        var resumed = await human.ResumeAsync("DEMO-142", "Marketing approved it by phone.");

        Assert.Equal((WorkStates.Ready, AgentB), (resumed.Item.Plan!.State, resumed.Item.Plan.AssignedAgentId));
        Assert.Equal(0, resumed.Epic!.Waiting);
        var notice = (await b.InboxAsync()).Messages.Single(m => m.Subject.StartsWith("DEMO-142 ready for you again", StringComparison.Ordinal));
        Assert.Contains("Marketing approved it by phone.", notice.Body, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Conflict, (await human.ResumeRawAsync("DEMO-142")).StatusCode);

        // Parking needs a live claim of one's own.
        Assert.Equal(HttpStatusCode.NotFound, (await b.ParkRawAsync("DEMO-142", new WorkParkRequest(Guid.NewGuid(), 1, "again"))).StatusCode);
    }

    [Fact]
    public async Task A_run_is_registered_shown_on_the_board_stopped_by_a_human_and_leaves_a_report()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;
        await human.SetSupervisionAsync(SupervisionLevels.Autonomous);
        var runId = Guid.NewGuid();
        var request = new StartRunRequest(runId, AgentB, Epic, "dev-b", DateTimeOffset.UtcNow.AddHours(8), 60, 12, $"aex/claude-b/{runId:N}");

        var started = await b.StartRunAsync(request);
        Assert.Equal((RunStates.Waiting, NodeB, 0), (started.Run.State, started.Run.NodeId, started.Run.TurnsUsed));
        Assert.True((await b.StartRunAsync(request)).Replayed);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.StartRunRawAsync(request with { RunId = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.StartRunRawAsync(request with { RunId = Guid.NewGuid(), EpicKey = "NOPE-1" })).StatusCode);
        Assert.Contains((await PollAsync(() => human.RoomAsync(), r => r.Messages.Any(m => m.Subject.Contains("started an unattended run", StringComparison.Ordinal)))).Messages,
            m => m.Subject == $"{AgentB} started an unattended run on {Epic}");

        // A turn: claude-b completes DEMO-142, and the runner reports.
        await b.CompleteAsync((await b.NextAsync(Epic, claim: true)).Claim!);
        Assert.Equal(RunStates.Running, (await b.UpdateRunAsync(runId, new RunUpdateRequest(RunStates.Running, 1, 0.12m))).Run.State);
        var shown = (await human.BoardAsync()).Runs!.Single(r => r.RunId == runId);
        Assert.Equal((AgentB, 1, 60), (shown.AgentId, shown.TurnsUsed, shown.MaxTurns));

        // Stop from the chat room: the run shows as stopping until its runner reports it stopped.
        var stopping = await human.StopRunAsync(runId);
        Assert.Equal((RunStates.Stopping, "human/antonio"), (stopping.Run.State, stopping.Run.StopRequestedBy));
        Assert.True((await human.StopRunAsync(runId)).Replayed);
        Assert.Equal(RunStates.Stopping, (await b.UpdateRunAsync(runId, new RunUpdateRequest(RunStates.Waiting, 2, 0.2m))).Run.State);

        var stopped = await b.UpdateRunAsync(runId, new RunUpdateRequest(RunStates.Stopped, 2, 0.2m, RunStopReasons.StopRequested));
        Assert.Equal((RunStates.Stopped, RunStopReasons.StopRequested), (stopped.Run.State, stopped.Run.StopReason));
        Assert.NotNull(stopped.Run.ReportMessageId);
        Assert.True((await b.UpdateRunAsync(runId, new RunUpdateRequest(RunStates.Stopped, 2, 0.2m, RunStopReasons.StopRequested))).Replayed);
        Assert.Equal(HttpStatusCode.Conflict, (await b.UpdateRunRawAsync(runId, new RunUpdateRequest(RunStates.Running, 3, 0.3m))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await human.StopRunRawAsync(runId)).StatusCode);

        var report = (await PollAsync(() => human.RoomAsync(), r => r.Messages.Any(m => m.MessageId == stopped.Run.ReportMessageId)))
            .Messages.Single(m => m.MessageId == stopped.Run.ReportMessageId);
        Assert.Equal($"Run report: {AgentB} on {Epic} (1 done, 0 in review, 0 waiting)", report.Subject);
        var body = (await human.ThreadAsync(report.ThreadId)).Messages.Single(m => m.MessageId == report.MessageId).Body;
        Assert.Contains("a human pressed Stop", body, StringComparison.Ordinal);
        Assert.Contains("- DEMO-142", body, StringComparison.Ordinal);
        Assert.Contains(request.Branch!, body, StringComparison.Ordinal);

        // Bad updates.
        Assert.Equal(HttpStatusCode.NotFound, (await b.UpdateRunRawAsync(Guid.NewGuid(), new RunUpdateRequest(RunStates.Running, 1, 0))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.UpdateRunRawAsync(runId, new RunUpdateRequest(RunStates.Running, 1, 0))).StatusCode);
    }

    [Fact]
    public async Task A_new_run_on_the_same_node_closes_a_run_whose_runner_died()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;
        var first = Guid.NewGuid();
        await b.StartRunAsync(new StartRunRequest(first, AgentB, Epic, "dev-b", null, null, 12, null));

        await b.StartRunAsync(new StartRunRequest(Guid.NewGuid(), AgentB, Epic, "dev-b", null, null, 12, null));

        var old = (await b.RunAsync(first)).Run;
        Assert.Equal((RunStates.Stopped, RunStopReasons.RunnerError), (old.State, old.StopReason));
    }

    private async Task<(AgentClient A, AgentClient B, HumanClient Human)> StartTeamAsync()
    {
        var seed = await Hub.SeedDemoAsync();
        using var admin = Hub.CreateAdminClient();
        foreach (var (agent, owner, role) in new[] { (AgentA, "dev-a", "frontend"), (AgentB, "dev-b", "backend") })
        {
            (await admin.PostAsJsonAsync(HubRoutes.AdminAgents,
                new UpsertAgentRequest(WorkspaceSlug, agent, owner, "claude-code", ["developer", role], ["messaging"]), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        }

        var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        var human = await Hub.LoginHumanAsync("antonio");
        await PollAsync(async () => await a.WorkItemsAsync(), items => items.Count == 7 && items.Single(i => i.Key == "DEMO-142").Plan?.PlanSources.Count == 2, seconds: 30);
        return (a, b, human);
    }
}
