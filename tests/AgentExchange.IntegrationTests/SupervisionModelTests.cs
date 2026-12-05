using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.ContextSourcesTests;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// M4b.2 (ADR-0008): the supervision level (settings, chat-room switch, per-story labels), review of completions,
/// scratchpad changes through the Hub (applied or approved, never over a human's edit) and the work digest.
/// </summary>
public sealed class SupervisionModelTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private const string Epic = "DEMO-140";
    private const string ScoreQuestion = "DEMO-142: is the score normalised to 0..1, or 0..100? Frontend prefers 0..1 and formats it.";
    private readonly string _dir = Directory.CreateTempSubdirectory("aex-supervision-").FullName;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private string Fixture => Path.Combine(_dir, "scratchpad.md");

    private string WorkingCopy => Path.Combine(_dir, "working", "scratchpad.md");

    protected override IReadOnlyDictionary<string, string?> Settings
    {
        get
        {
            // DEMO-144 carries the aex-supervised label in the Jira fixture.
            var issues = Path.Combine(RepoRoot(), "examples", "fake-jira", "issues.json");
            File.Copy(Path.Combine(RepoRoot(), "examples", "fake-confluence", "scratchpad.md"), Fixture, overwrite: true);
            return new Dictionary<string, string?>
            {
                [$"Workspaces:{WorkspaceSlug}:Jira:Mode"] = "fake",
                [$"Workspaces:{WorkspaceSlug}:Jira:BaseUrl"] = "https://example.atlassian.net",
                [$"Workspaces:{WorkspaceSlug}:Jira:ProjectKeys:0"] = "DEMO",
                [$"Workspaces:{WorkspaceSlug}:Jira:FixturePath"] = issues,
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:Mode"] = "fake",
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:FixturePath"] = Fixture,
                [$"Workspaces:{WorkspaceSlug}:Scratchpad:WorkingCopyPath"] = WorkingCopy,
            };
        }
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        Directory.Delete(_dir, recursive: true);
    }

    [Fact]
    public async Task Supervised_completion_waits_in_review_until_a_human_approves_it()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;
        Assert.Equal(SupervisionLevels.Supervised, (await human.BoardAsync()).Supervision!.Level); // the default
        await a.NextAsync(Epic); // claude-a joins the epic

        var claim = (await b.NextAsync(Epic, claim: true)).Claim!;
        var done = await b.CompleteAsync(claim, "Contract agreed and documented.", "docs/api/search-similar.md");

        Assert.True(done.InReview);
        Assert.Empty(done.Unblocked);
        Assert.Equal(WorkStates.Review, done.Item.Plan!.State);
        Assert.Equal(AgentB, done.Item.Plan.ReviewRequestedBy);
        Assert.Empty(done.Item.ActiveClaims);
        Assert.Equal(1, done.Epic!.Review);
        Assert.Contains((await a.NextAsync(Epic)).Waiting, w => w.Key == "DEMO-143" && w.Reason.Contains("in review", StringComparison.Ordinal));
        Assert.Empty((await a.DigestAsync()).Ready);

        // The humans hear about it, as an action request from the coordinator.
        var room = await PollAsync(() => human.RoomAsync(), r => r.Messages.Any(m => m.FromAgentId == SystemAgents.Coordinator));
        Assert.Contains(room.Messages, m => m.Subject == $"DEMO-142 waiting for your review ({AgentB})" && m.Type == MessageTypes.ActionRequest);

        var approved = await human.ReviewAsync("DEMO-142", approve: true, note: "Looks right.");
        Assert.Equal(WorkStates.Done, approved.Item.Plan!.State);
        Assert.Equal(AgentB, approved.Item.Plan.CompletedBy);
        Assert.Equal("human/antonio", approved.Item.Plan.ReviewedBy);
        Assert.Equal(["DEMO-143", "DEMO-144"], approved.Unblocked);

        // Now the work moves: claude-a is told DEMO-143 is ready, and its digest shows it; claude-b hears the verdict.
        var inboxA = await PollAsync(() => a.InboxAsync(), p => p.Messages.Any(m => m.Subject.StartsWith("DEMO-143 ready", StringComparison.Ordinal)));
        Assert.NotNull(inboxA);
        Assert.Equal(["DEMO-143"], (await a.DigestAsync()).Ready.Select(r => r.Key));
        Assert.Contains((await b.InboxAsync()).Messages, m => m.Subject == "DEMO-142 approved by human/antonio" && m.Body.Contains("Looks right.", StringComparison.Ordinal));

        var again = await human.ReviewRawAsync("DEMO-142", approve: true);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task A_rejected_item_goes_back_to_the_agent_that_completed_it_with_the_note()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;
        await b.CompleteAsync((await b.NextAsync(Epic, claim: true)).Claim!);

        var returned = await human.ReviewAsync("DEMO-142", approve: false, note: "Add the error codes to the contract.");

        Assert.Equal(WorkStates.Ready, returned.Item.Plan!.State);
        Assert.Equal(AgentB, returned.Item.Plan.AssignedAgentId);
        Assert.Equal("Add the error codes to the contract.", returned.Item.Plan.ReviewNote);
        var notice = (await PollAsync(() => b.InboxAsync(), p => p.Messages.Any(m => m.Subject.Contains("returned to you", StringComparison.Ordinal))))
            .Messages.Single(m => m.Subject.Contains("returned to you", StringComparison.Ordinal));
        Assert.Contains("Add the error codes", notice.Body, StringComparison.Ordinal);

        // Same agent picks it up again and completes it; the second review approves it.
        var reclaim = (await b.NextAsync(Epic, claim: true)).Claim!;
        Assert.Equal("DEMO-142", reclaim.WorkItemKey);
        Assert.True((await b.CompleteAsync(reclaim, "Error codes added.")).InReview);
        Assert.Equal(WorkStates.Done, (await human.ReviewAsync("DEMO-142", approve: true)).Item.Plan!.State);
    }

    [Fact]
    public async Task Switching_to_autonomous_is_announced_and_makes_completion_final_except_for_supervised_stories()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;

        var level = await human.SetSupervisionAsync(SupervisionLevels.Autonomous);
        Assert.Equal(("human/antonio", SupervisionLevels.Autonomous), (level.ChangedBy, level.Level));
        var notice = await PollAsync(() => a.InboxAsync(), p => p.Messages.Any(m => m.Subject.StartsWith("Supervision is now autonomous", StringComparison.Ordinal)));
        Assert.Contains("decide open questions yourselves", notice.Messages.First(m => m.FromAgentId == SystemAgents.Coordinator).Body, StringComparison.Ordinal);
        Assert.Equal(SupervisionLevels.Autonomous, (await b.CatchUpAsync()).Supervision);

        // Setting the same level again changes nothing and sends no second notice.
        await human.SetSupervisionAsync("autonomous");
        Assert.Single((await a.InboxAsync()).Messages, m => m.Subject.StartsWith("Supervision is now", StringComparison.Ordinal));

        var next = await b.NextAsync(Epic, claim: true);
        Assert.Equal(SupervisionLevels.Autonomous, next.Supervision);
        var done = await b.CompleteAsync(next.Claim!);
        Assert.False(done.InReview);
        Assert.Equal(WorkStates.Done, done.Item.Plan!.State);

        // DEMO-144 is labelled aex-supervised in Jira: the stricter level wins.
        var labelled = await b.NextAsync(Epic, claim: true);
        Assert.Equal(("DEMO-144", SupervisionLevels.Supervised, SupervisionLevels.Supervised),
            (labelled.Item!.Key, labelled.Item.Plan!.Supervision, labelled.Supervision));
        Assert.True((await b.CompleteAsync(labelled.Claim!)).InReview);
    }

    [Fact]
    public async Task Switching_level_lists_what_still_waits_for_a_human_and_decides_none_of_it()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;

        Assert.True((await b.CompleteAsync((await b.NextAsync(Epic, claim: true)).Claim!)).InReview);
        await b.ScratchpadUpdateAsync(new ScratchpadUpdateRequest(ScratchpadOps.AddDecision, "score is 0..1", "DEMO-142"));
        await human.SetSupervisionAsync(SupervisionLevels.Autonomous);

        var room = await PollAsync(() => human.RoomAsync(), r => r.Messages.Any(m => m.Subject.StartsWith("Supervision is now autonomous", StringComparison.Ordinal)));
        Assert.Contains("Still waiting for a human from before the change (switching doesn't decide them): DEMO-142 review; 1 scratchpad change.",
            room.Messages.First(m => m.Subject.StartsWith("Supervision is now", StringComparison.Ordinal)).Body, StringComparison.Ordinal);
        var board = await human.BoardAsync();
        Assert.Single(board.PendingChanges!);
        Assert.Contains(board.Epics.SelectMany(e => e.Items), i => i.Key == "DEMO-142" && i.Plan!.State == WorkStates.Review);
    }

    [Fact]
    public async Task Autonomous_scratchpad_updates_are_applied_to_the_working_copy_and_never_to_the_fixture()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;
        await human.SetSupervisionAsync(SupervisionLevels.Autonomous);
        var fixture = await File.ReadAllTextAsync(Fixture, Ct);

        var decision = await b.ScratchpadUpdateAsync(new ScratchpadUpdateRequest(ScratchpadOps.AddDecision, "score is a float in 0..1, cut server-side", "DEMO-142"), "pad-1");
        Assert.Equal(ScratchpadChangeStatuses.Applied, decision.Change.Status);
        var resolved = await b.ScratchpadUpdateAsync(new ScratchpadUpdateRequest(ScratchpadOps.ResolveQuestion, "0..1, formatted by the frontend", "DEMO-142", ScoreQuestion));
        Assert.Equal(ScratchpadChangeStatuses.Applied, resolved.Change.Status);

        var page = await File.ReadAllTextAsync(WorkingCopy, Ct);
        Assert.Contains("score is a float in 0..1, cut server-side (DEMO-142; recorded by demo/claude-b)", page, StringComparison.Ordinal);
        Assert.Contains("- [x] " + ScoreQuestion + " → 0..1, formatted by the frontend", page, StringComparison.Ordinal);
        Assert.Contains("- [ ] DEMO-142: do we return results below a minimum score", page, StringComparison.Ordinal);
        Assert.Equal(fixture, await File.ReadAllTextAsync(Fixture, Ct));

        // Agents see the new page straight away, and the work plan on it still parses.
        var pad = await AgentClient.ReadOkAsync<ScratchpadDto>(await a.Http.GetAsync(a.Route(M3Routes.Scratchpad), Ct));
        Assert.Contains("recorded by demo/claude-b", pad.Markdown, StringComparison.Ordinal);
        Assert.Equal(6, pad.Source.ItemCount);

        // A retry with the same key replays; a question that isn't on the page conflicts and nothing is written.
        Assert.True((await b.ScratchpadUpdateAsync(new ScratchpadUpdateRequest(ScratchpadOps.AddDecision, "score is a float in 0..1, cut server-side", "DEMO-142"), "pad-1")).Replayed);
        var conflict = await b.ScratchpadUpdateRawAsync(new ScratchpadUpdateRequest(ScratchpadOps.ResolveQuestion, "x", null, "DEMO-142: is the score in percent?"));
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Contains(M4b2ErrorCodes.ScratchpadConflict, await conflict.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
        Assert.Equal(page, await File.ReadAllTextAsync(WorkingCopy, Ct));
    }

    [Fact]
    public async Task Supervised_scratchpad_updates_wait_for_approval_and_never_overwrite_a_human_edit()
    {
        var (a, b, human) = await StartTeamAsync();
        using var _a = a;
        using var _b = b;
        using var _h = human;

        var asked = await b.ScratchpadUpdateAsync(new ScratchpadUpdateRequest(ScratchpadOps.AddDecision, "threshold default 0.5", "DEMO-144"));
        var other = await a.ScratchpadUpdateAsync(new ScratchpadUpdateRequest(ScratchpadOps.AddNote, "grid uses 24 per page"));
        Assert.Equal(ScratchpadChangeStatuses.Pending, asked.Change.Status);
        Assert.Contains("waiting for a human", asked.Summary, StringComparison.Ordinal);
        Assert.False(File.Exists(WorkingCopy));
        Assert.Equal([asked.Change.ChangeId, other.Change.ChangeId], (await human.BoardAsync()).PendingChanges!.Select(c => c.ChangeId));
        var notices = await PollAsync(() => human.RoomAsync(), r => r.Messages.Count(m => m.Subject.StartsWith("Scratchpad change waiting", StringComparison.Ordinal)) == 2);
        // Each pending change knows its notice, so the chat room can put approve/reject on that message too.
        Assert.Equal(
            notices.Messages.Where(m => m.Subject.StartsWith("Scratchpad change waiting", StringComparison.Ordinal)).Select(m => (Guid?)m.MessageId).Order(),
            (await human.BoardAsync()).PendingChanges!.Select(c => c.NoticeMessageId).Order());

        // A human edits the page in the meantime.
        Directory.CreateDirectory(Path.GetDirectoryName(WorkingCopy)!);
        // The fixture's line endings depend on the checkout (CRLF on Windows with autocrlf).
        var edited = (await File.ReadAllTextAsync(Fixture, Ct)).ReplaceLineEndings("\n")
            .Replace("## Decisions\n", "## Decisions\n\n- 2026-10-26: written by a human.\n", StringComparison.Ordinal);
        Assert.Contains("written by a human", edited, StringComparison.Ordinal);
        await File.WriteAllTextAsync(WorkingCopy, edited, Ct);

        var applied = await human.DecideChangeAsync(asked.Change.ChangeId, approve: true);
        var rejected = await human.DecideChangeAsync(other.Change.ChangeId, approve: false, note: "Put that in the README instead.");

        Assert.Equal((ScratchpadChangeStatuses.Applied, "human/antonio"), (applied.Status, applied.DecidedBy));
        Assert.Equal(ScratchpadChangeStatuses.Rejected, rejected.Status);
        var page = await File.ReadAllTextAsync(WorkingCopy, Ct);
        Assert.Contains("- 2026-10-26: written by a human.", page, StringComparison.Ordinal);
        Assert.Contains("threshold default 0.5 (DEMO-144; recorded by demo/claude-b, approved by human/antonio)", page, StringComparison.Ordinal);
        Assert.DoesNotContain("grid uses 24 per page", page, StringComparison.Ordinal);
        Assert.Empty((await human.BoardAsync()).PendingChanges!);

        var verdicts = await PollAsync(() => a.InboxAsync(), p => p.Messages.Any(m => m.Subject.StartsWith("Scratchpad change rejected", StringComparison.Ordinal)));
        Assert.Contains("README", verdicts.Messages.First(m => m.Subject.StartsWith("Scratchpad change rejected", StringComparison.Ordinal)).Body, StringComparison.Ordinal);
        Assert.Contains((await b.InboxAsync()).Messages, m => m.Subject.StartsWith("Scratchpad change applied", StringComparison.Ordinal));
    }

    private DemoSeed? _seed;

    private async Task<(AgentClient A, AgentClient B, HumanClient Human)> StartTeamAsync()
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
        var human = await Hub.LoginHumanAsync("antonio");
        await PollAsync(async () => await a.WorkItemsAsync(), items => items.Count == 7 && items.Single(i => i.Key == "DEMO-142").Plan?.PlanSources.Count == 2, seconds: 30);
        return (a, b, human);
    }
}
