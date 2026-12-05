using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.ContextSourcesTests;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// M4b (ADR-0007): the plan merged from fake Jira and the fake scratchpad (the repo's examples), work_next,
/// work_complete, coordinator notices, epic completion and the decision log.
/// </summary>
public sealed class WorkModelTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private const string Epic = "DEMO-140";
    private readonly string _dir = Directory.CreateTempSubdirectory("aex-plan-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override IReadOnlyDictionary<string, string?> Settings
    {
        get
        {
            var issues = Path.Combine(_dir, "issues.json");
            var pad = Path.Combine(_dir, "scratchpad.md");
            // These tests cover M4b's flow, where completion is final: drop DEMO-144's aex-supervised label too.
            File.WriteAllText(issues, File.ReadAllText(Path.Combine(RepoRoot(), "examples", "fake-jira", "issues.json"))
                .Replace(", \"aex-supervised\"", "", StringComparison.Ordinal));
            File.Copy(Path.Combine(RepoRoot(), "examples", "fake-confluence", "scratchpad.md"), pad, overwrite: true);
            return new Dictionary<string, string?>
            {
                [$"Workspaces:{WorkspaceSlug}:Jira:Mode"] = "fake",
                [$"Workspaces:{WorkspaceSlug}:Jira:BaseUrl"] = "https://example.atlassian.net",
                [$"Workspaces:{WorkspaceSlug}:Jira:ProjectKeys:0"] = "DEMO",
                [$"Workspaces:{WorkspaceSlug}:Jira:FixturePath"] = issues,
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:Mode"] = "fake",
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:FixturePath"] = pad,

                // These tests cover M4b's flow, where completion is final; supervision is SupervisionModelTests.
                [$"Workspaces:{WorkspaceSlug}:Supervision"] = "autonomous",
            };
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Plan_merges_jira_links_and_labels_with_the_scratchpad_work_plan()
    {
        var (a, _) = await StartTeamAsync();
        using var _a = a;

        var items = await PlannedAsync(a);
        var contract = items["DEMO-142"].Plan!;
        Assert.Equal(WorkStates.Ready, contract.State); // DEMO-141 is done in Jira
        Assert.Equal(Epic, contract.EpicKey);
        Assert.Equal(["DEMO-141"], contract.DependsOn);
        Assert.Equal(["backend"], contract.Roles);
        Assert.Equal(AgentB, contract.AssignedAgentId);
        Assert.Equal(["jira", "scratchpad"], contract.PlanSources);
        Assert.Equal(StatusCategories.InProgress, contract.StatusCategory);

        Assert.Equal(WorkStates.Done, items["DEMO-141"].Plan!.State);
        Assert.Equal(WorkStates.Epic, items[Epic].Plan!.State);
        Assert.Equal(["DEMO-142"], items["DEMO-143"].Plan!.BlockedBy);
        Assert.Equal(["DEMO-143", "DEMO-144"], items["DEMO-145"].Plan!.BlockedBy);

        // Defined only by the scratchpad: title, epic and dependency from the table.
        var notes = items["DEMO-146"];
        Assert.Equal("scratchpad", notes.Source);
        Assert.Equal("Demo notes for the epic review", notes.Title);
        Assert.Equal((Epic, WorkStates.Blocked), (notes.Plan!.EpicKey, notes.Plan.State));

        var epic = await a.EpicAsync(Epic);
        Assert.Equal((6, 1, 1, 4, false), (epic.Progress.Total, epic.Progress.Done, epic.Progress.Ready, epic.Progress.Blocked, epic.Progress.Complete));
        Assert.Equal(["DEMO-141", "DEMO-142", "DEMO-143", "DEMO-144", "DEMO-145", "DEMO-146"], epic.Items.Select(i => i.Key));
        Assert.Empty(epic.Progress.Cycles);

        Assert.Equal(["DEMO-142"], (await a.WorkItemsAsync("?state=ready")).Select(i => i.Key));
        var info = await InfoAsync(a);
        Assert.Equal(6, info.Scratchpad.ItemCount);
        Assert.Null(info.Scratchpad.Problems);
    }

    [Fact]
    public async Task Work_next_respects_assignment_and_explains_what_is_waiting()
    {
        var (a, b) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;

        // DEMO-142 is ready but assigned to claude-b; claude-a's items are all blocked.
        var forA = await a.NextAsync(Epic);
        Assert.Null(forA.Item);
        Assert.Contains(forA.Waiting, w => w.Key == "DEMO-143" && w.Reason.Contains("blocked by DEMO-142", StringComparison.Ordinal));
        Assert.Contains("Nothing is ready for you", forA.Summary, StringComparison.Ordinal);

        var forB = await b.NextAsync(Epic, claim: true);
        Assert.Equal("DEMO-142", forB.Item!.Key);
        Assert.NotNull(forB.Claim);
        Assert.Equal(WorkStates.InProgress, forB.Item.Plan!.State);

        // Asking again points back at the held item instead of handing out more.
        var again = await b.NextAsync(Epic, claim: true);
        Assert.Equal("DEMO-142", again.Item!.Key);
        Assert.Equal(forB.Claim!.ClaimId, again.Claim!.ClaimId);
        Assert.Contains("already hold", again.Summary, StringComparison.Ordinal);

        Assert.Contains((await a.NextAsync(Epic)).Waiting, w => w.Key == "DEMO-143" && w.Reason.Contains("in progress, demo/claude-b", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Concurrent_claiming_work_next_calls_never_hand_out_the_same_item()
    {
        var (a, b) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var admin = Hub.CreateAdminClient();
        foreach (var key in new[] { "OPS-1", "OPS-2" })
        {
            (await admin.PostAsJsonAsync(HubRoutes.AdminWorkItems, new UpsertWorkItemRequest(WorkspaceSlug, key, "Open to anyone " + key), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        }

        // claude-a and a third agent have no ready epic item; internal items have no roles or assignment, so both
        // agents rank OPS-1 first and race for it.
        await Hub.EnrollAgentsAsync(NodeA, "dev-a", AgentA, "demo/claude-c");
        using var c = await Hub.StartAgentAsync(_seed!.NodeTokenA, NodeA, "demo/claude-c");
        var results = await Task.WhenAll(
            a.NextRawAsync(new WorkNextRequest(Claim: true), "race-a"),
            c.NextRawAsync(new WorkNextRequest(Claim: true), "race-c"));
        var picks = await Task.WhenAll(results.Select(AgentClient.ReadOkAsync<WorkNextResponse>));

        var keys = picks.Select(p => p.Item?.Key).ToList();
        Assert.All(picks, p => Assert.NotNull(p.Claim));
        Assert.Equal(["OPS-1", "OPS-2"], keys.Order());
    }

    [Fact]
    public async Task Work_complete_is_fenced_records_the_result_releases_the_claim_and_notifies_who_was_unblocked()
    {
        var (a, b) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        var claim = (await b.NextAsync(Epic, claim: true)).Claim!;

        var stale = await b.CompleteRawAsync("DEMO-142", new WorkCompleteRequest(claim.ClaimId, claim.FencingToken + 1, "done"));
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var notMine = await a.CompleteRawAsync("DEMO-142", new WorkCompleteRequest(claim.ClaimId, claim.FencingToken, "done"));
        Assert.Equal(HttpStatusCode.Forbidden, notMine.StatusCode);

        // A claim of another scope on the same item is A's own, but it is not the work claim: it completes and parks nothing.
        var side = await a.ClaimAsync("DEMO-142", new ClaimRequest("review-notes", 300));
        var bySideClaim = await a.CompleteRawAsync("DEMO-142", new WorkCompleteRequest(side.ClaimId, side.FencingToken, "done"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, bySideClaim.StatusCode);
        var parkBySideClaim = await a.ParkRawAsync("DEMO-142", new WorkParkRequest(side.ClaimId, side.FencingToken, "needs a human"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, parkBySideClaim.StatusCode);
        Assert.Equal(WorkStates.InProgress, (await PlannedAsync(b))["DEMO-142"].Plan!.State);
        Assert.Equal(HttpStatusCode.OK, (await a.ReleaseRawAsync(side.ClaimId, new FencedRequest(side.FencingToken))).StatusCode);

        var done = await b.CompleteAsync(claim, "Score contract implemented; contract tests green.", "commit abc1234", "tests: 42 passed");
        Assert.False(done.Replayed);
        Assert.Equal(["DEMO-143", "DEMO-144"], done.Unblocked);
        Assert.Equal(WorkStates.Done, done.Item.Plan!.State);
        Assert.Equal(AgentB, done.Item.Plan.CompletedBy);
        Assert.Empty(done.Item.ActiveClaims);
        Assert.Equal((2, 6), (done.Epic!.Done, done.Epic.Total));

        // The coordinator tells claude-a about its assigned item and claude-b about the backend one.
        var noticeA = await PollAsync(() => a.InboxAsync(), page => page.Messages.Any(m => m.FromAgentId == SystemAgents.Coordinator));
        var forA = noticeA.Messages.Single(m => m.FromAgentId == SystemAgents.Coordinator);
        Assert.Equal(ParticipantKinds.System, forA.FromKind);
        Assert.Equal("DEMO-143 ready (unblocked by DEMO-142)", forA.Subject);
        var forB = (await b.InboxAsync()).Messages.Single(m => m.FromAgentId == SystemAgents.Coordinator);
        Assert.StartsWith("DEMO-144 ready", forB.Subject, StringComparison.Ordinal);

        // The result message carries the evidence.
        var result = await PollAsync(() => b.ThreadAsync(done.ThreadId), t => t.Messages.Count > 0);
        Assert.Equal(MessageTypes.Result, result.Messages[0].Type);
        Assert.Contains("commit abc1234", result.Messages[0].Body, StringComparison.Ordinal);

        // A retry replays: same message, no second round of notices.
        var retry = await b.CompleteAsync(claim, "Score contract implemented; contract tests green.", "commit abc1234", "tests: 42 passed");
        Assert.True(retry.Replayed);
        Assert.Equal(done.ResultMessageId, retry.ResultMessageId);
        Assert.Single((await a.InboxAsync()).Messages, m => m.FromAgentId == SystemAgents.Coordinator);

        Assert.Equal("DEMO-143", (await a.NextAsync(Epic)).Item!.Key);
    }

    [Fact]
    public async Task Working_the_whole_epic_in_dependency_order_ends_with_an_epic_complete_notice_to_everyone()
    {
        var (a, b) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        var order = new List<string>();

        for (var round = 0; round < 10; round++)
        {
            var progressed = false;
            foreach (var agent in new[] { b, a })
            {
                var next = await agent.NextAsync(Epic, claim: true);
                if (next.Claim is { } claim)
                {
                    order.Add(claim.WorkItemKey);
                    await agent.CompleteAsync(claim);
                    progressed = true;
                }
            }

            if (!progressed)
            {
                break;
            }
        }

        // Every remaining item exactly once, never before its dependencies.
        Assert.Equal(5, order.Count);
        Assert.Equal(order.Count, order.Distinct().Count());
        Assert.True(order.IndexOf("DEMO-142") < order.IndexOf("DEMO-143") && order.IndexOf("DEMO-142") < order.IndexOf("DEMO-144"));
        Assert.True(order.IndexOf("DEMO-145") > order.IndexOf("DEMO-143") && order.IndexOf("DEMO-145") > order.IndexOf("DEMO-144"));
        Assert.Equal("DEMO-146", order[^1]);

        var epic = await a.EpicAsync(Epic);
        Assert.True(epic.Progress.Complete);
        Assert.Equal(WorkStates.Epic, (await PlannedAsync(a))[Epic].Plan!.State);
        foreach (var agent in new[] { a, b })
        {
            var inbox = await PollAsync(() => agent.InboxAsync("?limit=100"), p => p.Messages.Any(m => m.Subject.StartsWith("DEMO-140 epic complete", StringComparison.Ordinal)));
            Assert.Single(inbox.Messages, m => m.Subject.StartsWith("DEMO-140 epic complete", StringComparison.Ordinal));
        }

        var finished = await a.NextAsync(Epic);
        Assert.Null(finished.Item);
        Assert.Contains("is complete", finished.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Decision_messages_go_into_the_decision_log_and_the_items_context()
    {
        var (a, b) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        var proposal = await b.SendAsync(new SendMessageRequest([AgentA], "DEMO-142 score range", "0..1, two decimals?", MessageTypes.Proposal, "DEMO-142"));
        await a.ReplyAsync(proposal.ThreadId, new ReplyRequest(proposal.MessageId, "Agreed, with full pages.", Type: MessageTypes.Answer));
        var decision = await b.ReplyAsync(proposal.ThreadId, new ReplyRequest(proposal.MessageId, "Decision: score 0..1, 2 decimals; pages always full.", Type: MessageTypes.Decision));

        var log = await a.DecisionsAsync();
        var entry = Assert.Single(log.Decisions);
        Assert.Equal((decision.MessageId, "DEMO-142", AgentB), (entry.MessageId, entry.WorkItemKey, entry.DecidedBy));
        Assert.Equal([AgentA], entry.With);
        Assert.Equal("DEMO-142 score range", entry.Subject);
        Assert.Contains("pages always full", entry.Text, StringComparison.Ordinal);

        Assert.Empty((await a.DecisionsAsync("?workItem=DEMO-143")).Decisions);
        Assert.Equal(entry.DecisionId, Assert.Single((await a.WorkContextAsync("DEMO-142")).Decisions!).DecisionId);
    }

    [Fact]
    public async Task Chat_room_board_shows_epics_with_items_and_decisions_and_the_coordinator_never_gets_at_all_posts()
    {
        var (a, b) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        var claim = (await b.NextAsync(Epic, claim: true)).Claim!;
        await b.CompleteAsync(claim); // brings hub/coordinator into the workspace
        var proposal = await b.SendAsync(new SendMessageRequest([AgentA], "DEMO-144 threshold", "0.35?", MessageTypes.Proposal, "DEMO-144"));
        await a.ReplyAsync(proposal.ThreadId, new ReplyRequest(proposal.MessageId, "Agreed: 0.35, configurable.", Type: MessageTypes.Decision));

        using var human = await Hub.LoginHumanAsync("antonio");
        var board = await AgentClient.ReadOkAsync<WorkBoard>(await human.Http.GetAsync(human.Route(M4bRoutes.UiBoard), Ct));

        var epic = Assert.Single(board.Epics);
        Assert.Equal((Epic, 2, 6), (epic.Progress.EpicKey, epic.Progress.Done, epic.Progress.Total));
        Assert.Equal("DEMO-141", epic.Items[0].Key);
        Assert.Equal(WorkStates.Ready, epic.Items.Single(i => i.Key == "DEMO-143").Plan!.State);
        Assert.Equal("DEMO-144 threshold", Assert.Single(board.Decisions).Subject);

        var everyone = await human.PostAsync("Morning all, how is DEMO-140 going?");
        var recipients = (await human.ThreadAsync(everyone.ThreadId)).Messages.Single().To;
        Assert.DoesNotContain(SystemAgents.Coordinator, recipients);
        Assert.Contains(AgentA, recipients);
    }

    /// <summary>Demo seed plus roles (A frontend, B backend), with the plan synced from both sources.</summary>
    private DemoSeed? _seed;

    private async Task<(AgentClient A, AgentClient B)> StartTeamAsync()
    {
        var seed = _seed = await Hub.SeedDemoAsync();
        using var admin = Hub.CreateAdminClient();
        foreach (var (agent, owner, role) in new[] { (AgentA, "dev-a", "frontend"), (AgentB, "dev-b", "backend") })
        {
            (await admin.PostAsJsonAsync(HubRoutes.AdminAgents,
                new UpsertAgentRequest(WorkspaceSlug, agent, owner, "claude-code", ["developer", role], ["messaging"]), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        }

        var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        await PollAsync(() => PlannedAsync(a), items => items.Count == 7 && items["DEMO-142"].Plan?.PlanSources.Count == 2, seconds: 30);
        return (a, b);
    }

    private static async Task<Dictionary<string, WorkItemDto>> PlannedAsync(AgentClient agent) =>
        (await agent.WorkItemsAsync()).ToDictionary(i => i.Key, StringComparer.Ordinal);
}
