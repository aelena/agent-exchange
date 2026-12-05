using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Context;
using AgentExchange.Hub.Domain;
using AgentExchange.Node.Cli;

namespace AgentExchange.UnitTests;

/// <summary>M4b.2 (ADR-0008): supervision levels, the review state, scratchpad edits and the keep-working nudge.</summary>
public sealed class SupervisionTests
{
    private static readonly IReadOnlyDictionary<Guid, string> NoClaims = new Dictionary<Guid, string>();

    // ---------------------------------------------------------------------------------------------------------
    // Levels
    // ---------------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("supervised", "supervised")]
    [InlineData(" Autonomous ", "autonomous")]
    [InlineData("auto", "autonomous")]
    [InlineData("ask first", "supervised")]
    [InlineData("whatever", null)]
    [InlineData(null, null)]
    public void Levels_parse_leniently(string? text, string? expected) => Assert.Equal(expected, SupervisionLevels.Parse(text));

    [Theory]
    [InlineData("autonomous", null, null, "autonomous")]
    [InlineData("autonomous", "supervised", null, "supervised")]   // an aex-supervised story stays supervised overnight
    [InlineData("autonomous", null, "supervised", "supervised")]
    [InlineData("supervised", "autonomous", "autonomous", "supervised")] // a label can never loosen a supervised room
    [InlineData("autonomous", "autonomous", null, "autonomous")]
    public void The_stricter_level_wins(string workspace, string? jira, string? pad, string expected) =>
        Assert.Equal(expected, SupervisionLevels.Strictest(workspace, jira, pad));

    [Fact]
    public void Jira_labels_and_the_scratchpad_column_set_an_items_level()
    {
        using var both = JsonDocument.Parse("""{ "labels": ["aex-autonomous", "AEX-Supervised", "role-backend"] }""");
        using var auto = JsonDocument.Parse("""{ "labels": ["aex-autonomous"] }""");
        using var none = JsonDocument.Parse("""{ "labels": ["ux"] }""");
        Assert.Equal(SupervisionLevels.Supervised, JiraIssueMapper.Supervision(both.RootElement));
        Assert.Equal(SupervisionLevels.Autonomous, JiraIssueMapper.Supervision(auto.RootElement));
        Assert.Null(JiraIssueMapper.Supervision(none.RootElement));

        var plan = WorkPlanParser.Parse("""
            ## Work plan
            | Key | Supervision |
            | --- | --- |
            | A-1 | supervised |
            | A-2 | |
            | A-3 | sometimes |
            """);
        Assert.Equal([SupervisionLevels.Supervised, null, null], plan.Rows.Select(r => r.Supervision));
        Assert.Contains(plan.Problems, p => p.Contains("A-3", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------------------------------------------------
    // Review state
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_item_in_review_is_not_done_and_keeps_its_dependents_blocked()
    {
        var a = Item("A-1");
        a.ReviewRequestedAt = DateTimeOffset.UtcNow;
        a.ReviewRequestedBy = "demo/claude-b";
        var b = Item("A-2", deps: ["A-1"]);

        var plan = WorkPlanner.Evaluate([a, b], NoClaims, SupervisionLevels.Autonomous);

        Assert.Equal(WorkStates.Review, plan["A-1"].State);
        Assert.Equal(WorkStates.Blocked, plan["A-2"].State);
        Assert.Contains("in review", WorkPlanner.Reason(plan["A-2"], plan), StringComparison.Ordinal);
        Assert.Equal("demo/claude-b", plan["A-1"].ToDto().ReviewRequestedBy);
    }

    [Fact]
    public void A_parked_item_is_waiting_offered_to_nobody_and_keeps_its_dependents_blocked()
    {
        var a = Item("A-1");
        a.ParkedAt = DateTimeOffset.UtcNow;
        a.ParkedBy = a.ReturnedTo = "demo/claude-b";
        a.WaitingOn = "human/ana";
        a.WaitingReason = "copy approval";
        var b = Item("A-2", deps: ["A-1"]);
        var seeker = new WorkSeeker("demo/claude-b", []);

        var plan = WorkPlanner.Evaluate([a, b], NoClaims, SupervisionLevels.Autonomous);

        Assert.Equal((WorkStates.Waiting, WorkStates.Blocked), (plan["A-1"].State, plan["A-2"].State));
        Assert.Empty(WorkPlanner.Candidates(plan, seeker, null));
        Assert.StartsWith("waiting for human/ana: copy approval", WorkPlanner.Reason(plan["A-1"], plan), StringComparison.Ordinal);
        Assert.Contains("A-1 (waiting for human/ana)", WorkPlanner.Reason(plan["A-2"], plan), StringComparison.Ordinal);
        Assert.Contains(WorkPlanner.Waiting(plan, seeker, null), w => w.Key == "A-1" && w.State == WorkStates.Waiting);
        Assert.Equal(("demo/claude-b", "human/ana"), (plan["A-1"].ToDto().ParkedBy, plan["A-1"].ToDto().WaitingOn));

        // Resumed: ready again, and only for the agent that parked it.
        a.ParkedAt = null;
        plan = WorkPlanner.Evaluate([a, b], NoClaims, SupervisionLevels.Autonomous);
        Assert.Equal(["A-1"], WorkPlanner.Candidates(plan, seeker, null).Select(p => p.Key));
        Assert.Empty(WorkPlanner.Candidates(plan, new WorkSeeker("demo/claude-a", []), null));
    }

    [Fact]
    public void A_returned_item_is_assigned_back_to_the_agent_that_completed_it()
    {
        var a = Item("A-1", agent: "demo/claude-a");
        a.ReturnedTo = "demo/claude-b";

        var plan = WorkPlanner.Evaluate([a], NoClaims, SupervisionLevels.Supervised);

        Assert.Equal("demo/claude-b", plan["A-1"].AssignedAgentId);
        Assert.Single(WorkPlanner.Candidates(plan, new WorkSeeker("demo/claude-b", []), null));
        Assert.Empty(WorkPlanner.Candidates(plan, new WorkSeeker("demo/claude-a", []), null));
    }

    [Fact]
    public void Effective_level_is_on_every_planned_item()
    {
        var labelled = Item("A-1");
        labelled.JiraSupervision = SupervisionLevels.Supervised;
        var plain = Item("A-2");

        var plan = WorkPlanner.Evaluate([labelled, plain], NoClaims, SupervisionLevels.Autonomous);

        Assert.Equal(SupervisionLevels.Supervised, plan["A-1"].Supervision);
        Assert.Equal(SupervisionLevels.Autonomous, plan["A-2"].ToDto().Supervision);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Scratchpad edits (Markdown): insert only, tick one matching question, never rewrite human text
    // ---------------------------------------------------------------------------------------------------------

    private const string Page = """
        # Scratchpad

        ## Decisions

        - 2026-10-21: embeddings are 512-d.
        - 2026-10-24: cursor pagination.

        ## Open questions

        - [ ] DEMO-142: is the score normalised to 0..1, or 0..100?
        - [ ] DEMO-143: what does the empty state say?

        ## Conventions

        - Keys in subjects.
        """;

    [Fact]
    public void Add_decision_appends_after_the_last_decision_and_changes_nothing_else()
    {
        var edited = ScratchpadEdits.ApplyMarkdown(Page, new ScratchpadEdit(ScratchpadOps.AddDecision, "2026-10-27: score is 0..1 (DEMO-142)"));

        var before = Page.Split('\n');
        var after = edited.Split('\n');
        Assert.Equal(before.Length + 1, after.Length);
        var inserted = Array.IndexOf(after, "- 2026-10-27: score is 0..1 (DEMO-142)");
        Assert.Equal(Array.IndexOf(before, "- 2026-10-24: cursor pagination.") + 1, inserted);
        Assert.Equal(before, after.Where((_, i) => i != inserted));
    }

    [Fact]
    public void Add_note_creates_the_agent_notes_section_at_the_end_when_missing()
    {
        var edited = ScratchpadEdits.ApplyMarkdown(Page, new ScratchpadEdit(ScratchpadOps.AddNote, "2026-10-27 demo/claude-a: grid done"));

        Assert.StartsWith(Page.TrimEnd(), edited, StringComparison.Ordinal);
        Assert.EndsWith("## Agent notes\n\n- 2026-10-27 demo/claude-a: grid done\n", edited, StringComparison.Ordinal);
    }

    [Fact]
    public void Resolve_question_ticks_exactly_the_matching_open_question()
    {
        var edited = ScratchpadEdits.ApplyMarkdown(Page, new ScratchpadEdit(ScratchpadOps.ResolveQuestion, "0..1 (resolved by demo/claude-b)",
            "- [ ] DEMO-142:  is the score normalised to 0..1, or 0..100?"));

        Assert.Contains("- [x] DEMO-142: is the score normalised to 0..1, or 0..100? → 0..1 (resolved by demo/claude-b)", edited, StringComparison.Ordinal);
        Assert.Contains("- [ ] DEMO-143: what does the empty state say?", edited, StringComparison.Ordinal);
        Assert.Equal(Page.Split('\n').Length, edited.Split('\n').Length);
    }

    [Fact]
    public void Resolve_question_conflicts_when_a_human_edited_or_ticked_it()
    {
        var reworded = Page.Replace("is the score normalised", "is the score scaled", StringComparison.Ordinal);
        var ticked = Page.Replace("- [ ] DEMO-142", "- [x] DEMO-142", StringComparison.Ordinal);
        var edit = new ScratchpadEdit(ScratchpadOps.ResolveQuestion, "x", "DEMO-142: is the score normalised to 0..1, or 0..100?");

        var gone = Assert.Throws<ScratchpadWriteException>(() => ScratchpadEdits.ApplyMarkdown(reworded, edit));
        var done = Assert.Throws<ScratchpadWriteException>(() => ScratchpadEdits.ApplyMarkdown(ticked, edit));

        Assert.Equal(M4b2ErrorCodes.ScratchpadConflict, gone.Code);
        Assert.Contains("already ticked", done.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Agent_text_is_one_clean_line_without_markers_of_its_own()
    {
        Assert.Equal("score is 0..1 ## not a heading", ScratchpadEdits.CleanLine("- [x] score is 0..1\n## not a heading"));
        Assert.Equal(new string('a', 500), ScratchpadEdits.CleanLine(new string('a', 600)));
    }

    [Fact]
    public void Lines_name_who_recorded_them_and_the_decision()
    {
        var change = new ScratchpadChange
        {
            Op = ScratchpadOps.AddDecision, Text = "score is 0..1", WorkItemKey = "DEMO-142", RequestedBy = "demo/claude-b",
            DecisionMessageId = Guid.Parse("01a17c35-a0b3-7509-ab93-a4bc01d0c028"), Supervision = SupervisionLevels.Supervised,
            Status = ScratchpadChangeStatuses.Pending, DecidedBy = "human/antonio",
        };

        var edit = ScratchpadChangeService.Edit(change, new DateTimeOffset(2026, 10, 27, 9, 0, 0, TimeSpan.Zero));

        Assert.Equal("2026-10-27: score is 0..1 (DEMO-142; recorded by demo/claude-b, decision 01a17c35, approved by human/antonio)", edit.Line);

        // Agents often start with today's date themselves (the 2026-10-27 run): it isn't doubled.
        change.Text = "2026-10-27: score is 0..1";
        Assert.Equal(edit.Line, ScratchpadChangeService.Edit(change, new DateTimeOffset(2026, 10, 27, 9, 0, 0, TimeSpan.Zero)).Line);
    }

    [Theory]
    [InlineData("2026-10-27: agreed", "agreed")]
    [InlineData("2026-10-27 — agreed", "agreed")]
    [InlineData("2026-10-21: agreed earlier", "2026-10-21: agreed earlier")] // an earlier date is the agent's content
    [InlineData("2026-10-27", "2026-10-27")]
    [InlineData("agreed on 2026-10-27", "agreed on 2026-10-27")]
    public void Only_a_leading_copy_of_todays_date_is_dropped(string text, string expected) =>
        Assert.Equal(expected, ScratchpadChangeService.WithoutDate(text, "2026-10-27"));

    // ---------------------------------------------------------------------------------------------------------
    // Scratchpad edits (Confluence storage)
    // ---------------------------------------------------------------------------------------------------------

    private const string Storage =
        "<h1>Scratchpad</h1><h2>Decisions</h2><ul><li>2026-10-21: 512-d<ul><li>nested</li></ul></li></ul>" +
        "<h2>Open questions</h2><ac:task-list><ac:task><ac:task-id>1</ac:task-id><ac:task-status>incomplete</ac:task-status>" +
        "<ac:task-body><p>DEMO-142: score <strong>range</strong>?</p></ac:task-body></ac:task></ac:task-list><h2>Conventions</h2><p>keys</p>";

    [Fact]
    public void Storage_add_decision_goes_into_the_sections_list_and_is_escaped()
    {
        var edited = ScratchpadEdits.ApplyStorage(Storage, new ScratchpadEdit(ScratchpadOps.AddDecision, "a < b & c"));

        Assert.Contains("<li>nested</li></ul></li><li>a &lt; b &amp; c</li></ul><h2>Open questions</h2>", edited, StringComparison.Ordinal);
        Assert.Equal(Storage.Length + "<li>a &lt; b &amp; c</li>".Length, edited.Length);
    }

    [Fact]
    public void Storage_resolve_question_completes_the_matching_task_as_agents_see_it()
    {
        var edited = ScratchpadEdits.ApplyStorage(Storage, new ScratchpadEdit(ScratchpadOps.ResolveQuestion, "0..1", "DEMO-142: score **range**?"));

        Assert.Contains("<ac:task-status>complete</ac:task-status>", edited, StringComparison.Ordinal);
        Assert.Contains("<p>DEMO-142: score <strong>range</strong>? → 0..1</p>", edited, StringComparison.Ordinal);
        Assert.Throws<ScratchpadWriteException>(() => ScratchpadEdits.ApplyStorage(edited, new ScratchpadEdit(ScratchpadOps.ResolveQuestion, "0..1", "DEMO-142: score **range**?")));
    }

    [Fact]
    public void Storage_add_note_appends_a_section_when_missing()
    {
        var edited = ScratchpadEdits.ApplyStorage(Storage, new ScratchpadEdit(ScratchpadOps.AddNote, "note"));
        Assert.EndsWith("<h2>Agent notes</h2><ul><li>note</li></ul>", edited, StringComparison.Ordinal);
        Assert.StartsWith(Storage, edited, StringComparison.Ordinal);
    }

    [Fact]
    public async Task The_fake_writes_only_to_its_working_copy_and_is_read_only_without_one()
    {
        var dir = Directory.CreateTempSubdirectory("aex-fake-pad-").FullName;
        try
        {
            var fixture = Path.Combine(dir, "fixture.md");
            var copy = Path.Combine(dir, "state", "pad.md");
            await File.WriteAllTextAsync(fixture, Page, TestContext.Current.CancellationToken);
            var edit = new ScratchpadEdit(ScratchpadOps.AddNote, "hello");

            var readOnly = await Assert.ThrowsAsync<ScratchpadWriteException>(() => new FakeScratchpadSource(fixture, new ScratchpadSettings()).ApplyAsync(edit, "demo/claude-a", TestContext.Current.CancellationToken));
            Assert.Equal(M4b2ErrorCodes.ScratchpadReadOnly, readOnly.Code);

            var source = new FakeScratchpadSource(fixture, new ScratchpadSettings(), copy);
            var version = await source.ApplyAsync(edit, "demo/claude-a", TestContext.Current.CancellationToken);
            var page = await source.FetchAsync(TestContext.Current.CancellationToken);

            Assert.Equal(Page, await File.ReadAllTextAsync(fixture, TestContext.Current.CancellationToken));
            Assert.Contains("- hello", page.Markdown, StringComparison.Ordinal);
            Assert.Equal(version, page.Version);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ---------------------------------------------------------------------------------------------------------
    // Keep-working nudge (Stop hook)
    // ---------------------------------------------------------------------------------------------------------

    private static PendingSummary WithWork(string? holding, params string[] ready) =>
        new("ws", "demo/claude-b", true, true, 0, [], [], 1, false, DateTimeOffset.UtcNow,
            new WorkDigest("ws", "demo/claude-b", SupervisionLevels.Autonomous, holding,
                ready.Select(k => new ReadyWork(k, "Title of " + k, "DEMO-140", SupervisionLevels.Autonomous)).ToList(), ["DEMO-140"]));

    [Fact]
    public void Stop_hook_nudges_once_per_ready_item_while_the_agent_holds_nothing()
    {
        var state = new HookState();

        var first = HookText.StopDecision(WithWork(null, "DEMO-144"), state, 5);
        var again = HookText.StopDecision(WithWork(null, "DEMO-144"), state, 5);
        var newItem = HookText.StopDecision(WithWork(null, "DEMO-144", "DEMO-146"), state, 5);

        Assert.NotNull(first);
        Assert.StartsWith("INFO, not an error.", first, StringComparison.Ordinal);
        Assert.Contains("DEMO-144", first, StringComparison.Ordinal);
        Assert.Contains("work_next", first, StringComparison.Ordinal);
        Assert.Contains("autonomous", first, StringComparison.Ordinal);
        Assert.Null(again);
        Assert.Contains("DEMO-146", newItem, StringComparison.Ordinal);
        Assert.DoesNotContain("DEMO-144 ", newItem, StringComparison.Ordinal);
    }

    [Fact]
    public void No_nudge_while_the_agent_holds_an_item_or_without_an_epic()
    {
        Assert.Null(HookText.StopDecision(WithWork("DEMO-143", "DEMO-144"), new HookState(), 5));
        Assert.Null(HookText.StopDecision(new("ws", "a", true, true, 0, [], [], 1, false, DateTimeOffset.UtcNow), new HookState(), 5));
    }

    private static WorkItem Item(string key, string[]? deps = null, string? agent = null) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            Key = key,
            Title = "Title of " + key,
            JiraDependsOn = deps ?? [],
            PadAgentId = agent,
            InScratchpadPlan = agent is not null,
        };
}
