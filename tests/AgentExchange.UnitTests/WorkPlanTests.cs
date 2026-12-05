using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Context;
using AgentExchange.Hub.Domain;

namespace AgentExchange.UnitTests;

/// <summary>M4b (ADR-0007): plan detail from Jira and the scratchpad, state rules, work_next ordering, cycles.</summary>
public sealed class WorkPlanTests
{
    // ---------------------------------------------------------------------------------------------------------
    // Jira: parent, "is blocked by" links, role labels, status category
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Jira_mapper_reads_epic_blockers_roles_and_status_category()
    {
        using var doc = JsonDocument.Parse("""
            {
              "key": "DEMO-145",
              "fields": {
                "summary": "Empty states",
                "status": { "name": "To Do", "statusCategory": { "key": "new" } },
                "parent": { "key": "DEMO-140" },
                "labels": ["role-frontend", "ux", "Role-QA", "role-"],
                "issuelinks": [
                  { "type": { "name": "Blocks" }, "inwardIssue": { "key": "DEMO-143" } },
                  { "type": { "name": "Blocks" }, "outwardIssue": { "key": "DEMO-146" } },
                  { "type": { "name": "Relates" }, "inwardIssue": { "key": "DEMO-1" } },
                  { "type": { "name": "blocks" }, "inwardIssue": { "key": "DEMO-144" } }
                ]
              }
            }
            """);

        var issue = JiraIssueMapper.Map(doc.RootElement, new JiraSettings(), null)!;

        Assert.Equal("DEMO-140", issue.EpicKey);
        Assert.Equal(["DEMO-143", "DEMO-144"], issue.BlockedBy); // inward Blocks only: "DEMO-145 blocks DEMO-146" is not a blocker
        Assert.Equal(["frontend", "qa"], issue.Roles);
        Assert.Equal(StatusCategories.ToDo, issue.StatusCategory);
        Assert.Contains("parent", JiraIssueMapper.Fields(new JiraSettings()));
    }

    [Fact]
    public void Jira_role_labels_can_be_turned_off_and_unknown_status_categories_are_ignored()
    {
        using var doc = JsonDocument.Parse("""{ "key": "X-1", "fields": { "labels": ["role-backend"], "status": { "statusCategory": { "key": "weird" } } } }""");

        var issue = JiraIssueMapper.Map(doc.RootElement, new JiraSettings { RoleLabelPrefix = "" }, null)!;

        Assert.Empty(issue.Roles!);
        Assert.Null(issue.StatusCategory);
        Assert.Null(issue.EpicKey);
    }

    // ---------------------------------------------------------------------------------------------------------
    // Scratchpad work plan
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void Work_plan_table_is_read_by_header_name_with_extra_columns_and_any_order()
    {
        var plan = WorkPlanParser.Parse("""
            # Pad

            Intro.

            ### **Work plan**:

            Some words before the table.

            | Owner | Depends on | Agent | Key | Role | Title | Epic |
            | :--- | --- | --- | --- | --- | --- | --- |
            | Ben | | `demo/claude-b` | [DEMO-142](https://x/browse/DEMO-142) | Backend | Score contract | |
            | Ana | DEMO-142, DEMO-144 and **DEMO-150** | - | DEMO-145 | frontend / qa | Empty states | DEMO-140 |

            | Key | Title |
            | --- | --- |
            | DEMO-999 | second table is ignored |

            ## Decisions
            | Key |
            | --- |
            | DEMO-998 |
            """);

        Assert.True(plan.Found);
        Assert.Empty(plan.Problems);
        Assert.Equal(2, plan.Rows.Count);
        var first = plan.Rows[0];
        Assert.Equal(("DEMO-142", "Score contract", "demo/claude-b", 1), (first.Key, first.Title, first.AgentId, first.Rank));
        Assert.Equal(["backend"], first.Roles);
        Assert.Empty(first.DependsOn);
        var second = plan.Rows[1];
        Assert.Equal(["DEMO-142", "DEMO-144", "DEMO-150"], second.DependsOn);
        Assert.Equal(["frontend", "qa"], second.Roles);
        Assert.Null(second.AgentId);
        Assert.Equal(("DEMO-140", 2), (second.EpicKey, second.Rank));
    }

    [Fact]
    public void Work_plan_problems_are_reported_not_dropped_silently()
    {
        var plan = WorkPlanParser.Parse("""
            ## Work plan
            | Key | Agent | Depends on |
            | --- | --- | --- |
            | no key here | demo/claude-a | |
            | DEMO-1 | Claude A | DEMO-1 |
            | DEMO-1 | demo/claude-b | |
            """);

        Assert.Single(plan.Rows);
        Assert.Null(plan.Rows[0].AgentId);       // "Claude A" is not an agent id
        Assert.Empty(plan.Rows[0].DependsOn);    // a self-dependency is dropped
        Assert.Equal(3, plan.Problems.Count);
        Assert.Contains(plan.Problems, p => p.StartsWith("Row without a work-item key", StringComparison.Ordinal));
        Assert.Contains(plan.Problems, p => p.Contains("is not an agent id", StringComparison.Ordinal));
        Assert.Contains(plan.Problems, p => p.Contains("more than once", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("# Pad\n\nNo plan here.", false, 0)]
    [InlineData("## Work plan\n\nTBD", true, 1)]
    [InlineData("## Work plan\n| Title | Role |\n| --- | --- |\n| a | b |", true, 1)]
    public void Missing_section_table_or_key_column(string markdown, bool found, int problems)
    {
        var plan = WorkPlanParser.Parse(markdown);

        Assert.Equal(found, plan.Found);
        Assert.Equal(problems, plan.Problems.Count);
        Assert.Empty(plan.Rows);
    }

    [Fact]
    public void Example_scratchpad_and_jira_fixture_describe_the_demo_epic()
    {
        var pad = WorkPlanParser.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "examples", "fake-confluence", "scratchpad.md")));

        Assert.Empty(pad.Problems);
        Assert.Equal(["DEMO-141", "DEMO-142", "DEMO-143", "DEMO-144", "DEMO-145", "DEMO-146"], pad.Rows.Select(r => r.Key));
        Assert.Equal("demo/claude-a", pad.Rows.Single(r => r.Key == "DEMO-143").AgentId);
        Assert.Equal("DEMO-140", pad.Rows.Single(r => r.Key == "DEMO-146").EpicKey);
    }

    // ---------------------------------------------------------------------------------------------------------
    // State rules and work_next ordering
    // ---------------------------------------------------------------------------------------------------------

    [Fact]
    public void States_follow_completion_claims_and_dependencies()
    {
        var items = new[]
        {
            Item("E-1", type: "Epic"),
            Item("S-1", epic: "E-1", category: StatusCategories.Done),
            Item("S-2", epic: "E-1", deps: ["S-1"]),
            Item("S-3", epic: "E-1", deps: ["S-2"]),
            Item("S-4", epic: "E-1", deps: ["NOPE-1"]),
            Item("S-5", epic: "E-1", status: "Closed"),               // no category: status name decides
            Item("S-6", epic: "E-1", completed: true, category: StatusCategories.InProgress), // Hub done, Jira behind
            Item("S-7", epic: "E-1"),
        };
        var claimed = new Dictionary<Guid, string> { [items[7].Id] = "demo/claude-a" };

        var plan = WorkPlanner.Evaluate(items, claimed);

        Assert.Equal(WorkStates.Epic, plan["E-1"].State);
        Assert.Equal(WorkStates.Done, plan["S-1"].State);
        Assert.Equal(WorkStates.Ready, plan["S-2"].State);
        Assert.Equal((WorkStates.Blocked, "S-2"), (plan["S-3"].State, plan["S-3"].BlockedBy.Single()));
        Assert.Equal(WorkStates.Blocked, plan["S-4"].State);
        Assert.Equal("blocked by NOPE-1 (unknown item)", WorkPlanner.Reason(plan["S-4"], plan));
        Assert.Equal(WorkStates.Done, plan["S-5"].State);
        Assert.Equal(WorkStates.Done, plan["S-6"].State);
        Assert.Equal((WorkStates.InProgress, "demo/claude-a"), (plan["S-7"].State, plan["S-7"].ClaimedBy));

        var progress = WorkPlanner.Progress(plan, "E-1");
        Assert.Equal((7, 3, 1, 2, 1, false), (progress.Total, progress.Done, progress.InProgress, progress.Blocked, progress.Ready, progress.Complete));
    }

    [Fact]
    public void Dependency_on_an_epic_waits_for_all_its_children_and_merged_dependencies_are_a_union()
    {
        var items = new[]
        {
            Item("E-1", type: "Epic"),
            Item("S-1", epic: "E-1", category: StatusCategories.Done),
            Item("S-2", epic: "E-1"),
            Item("T-1", deps: ["E-1"], padDeps: ["S-1", "E-1"]),
        };

        var plan = WorkPlanner.Evaluate(items, new Dictionary<Guid, string>());

        Assert.Equal(["E-1", "S-1"], plan["T-1"].DependsOn);
        Assert.Equal(["E-1"], plan["T-1"].BlockedBy);
        items[2].CompletedAt = DateTimeOffset.UtcNow;
        Assert.Equal(WorkStates.Ready, WorkPlanner.Evaluate(items, new Dictionary<Guid, string>())["T-1"].State);
    }

    [Fact]
    public void Scratchpad_roles_and_assignment_override_jira_labels()
    {
        var item = Item("S-1", padRoles: ["qa"], jiraRoles: ["backend"], agent: "demo/claude-c");

        var planned = WorkPlanner.Evaluate([item], new Dictionary<Guid, string>())["S-1"];

        Assert.Equal(["qa"], planned.Roles);
        Assert.Equal("demo/claude-c", planned.AssignedAgentId);
        Assert.False(WorkPlanner.IsFor(planned, new WorkSeeker("demo/claude-a", ["qa"])));  // assigned elsewhere
        Assert.True(WorkPlanner.IsFor(planned, new WorkSeeker("demo/claude-c", [])));       // assignment beats roles
        Assert.Equal(["jira", "scratchpad"], planned.ToDto().PlanSources);
    }

    [Fact]
    public void Candidates_are_ordered_assigned_first_then_priority_rank_and_key()
    {
        var items = new[]
        {
            Item("A-9", priority: "Highest", jiraRoles: ["frontend"]),         // wrong role
            Item("A-5", priority: "Low", padRank: 1),
            Item("A-4", priority: "High", padRank: 5),
            Item("A-3", priority: "High", padRank: 2),
            Item("A-2", priority: "Lowest", agent: "demo/claude-b"),            // assigned to the seeker: first
            Item("A-1", priority: "High", jiraRank: 1),                         // Jira order sorts after table rows
            Item("A-0", priority: "High"),                                      // no rank: last among High
            Item("A-8", priority: "Highest", agent: "demo/claude-a"),           // assigned to someone else
        };
        var plan = WorkPlanner.Evaluate(items, new Dictionary<Guid, string>());

        var order = WorkPlanner.Candidates(plan, new WorkSeeker("demo/claude-b", ["developer", "backend"]), null).Select(c => c.Key);

        Assert.Equal(["A-2", "A-3", "A-4", "A-1", "A-0", "A-5"], order);
    }

    [Fact]
    public void Cycles_are_reported_and_leave_their_members_blocked()
    {
        var items = new[]
        {
            Item("E-1", type: "Epic"),
            Item("C-1", epic: "E-1", deps: ["C-2"]),
            Item("C-2", epic: "E-1", padDeps: ["C-3"]),
            Item("C-3", epic: "E-1", deps: ["C-1"]),
            Item("C-4", epic: "E-1", deps: ["C-1"]),
        };

        var plan = WorkPlanner.Evaluate(items, new Dictionary<Guid, string>());
        var progress = WorkPlanner.Progress(plan, "E-1");

        Assert.Equal(["C-1 → C-2 → C-3 → C-1"], progress.Cycles);
        Assert.All(new[] { "C-1", "C-2", "C-3", "C-4" }, k => Assert.Equal(WorkStates.Blocked, plan[k].State));
        Assert.Equal(4, progress.Blocked);
    }

    private static WorkItem Item(
        string key,
        string? type = null,
        string? epic = null,
        string[]? deps = null,
        string[]? padDeps = null,
        string? category = null,
        string? status = null,
        bool completed = false,
        string? priority = null,
        string[]? jiraRoles = null,
        string[]? padRoles = null,
        string? agent = null,
        int? padRank = null,
        int? jiraRank = null) =>
        new()
        {
            Id = Guid.CreateVersion7(),
            Key = key,
            Title = "Title of " + key,
            Source = jiraRoles is not null || deps is not null || category is not null ? WorkItemSources.Jira : WorkItemSources.Internal,
            ExternalType = type,
            JiraEpicKey = epic,
            JiraDependsOn = deps ?? [],
            PadDependsOn = padDeps ?? [],
            StatusCategory = category,
            ExternalStatus = status,
            CompletedAt = completed ? DateTimeOffset.UtcNow : null,
            ExternalPriority = priority,
            JiraRoles = jiraRoles ?? [],
            PadRoles = padRoles ?? [],
            PadAgentId = agent,
            InScratchpadPlan = padDeps is not null || padRoles is not null || agent is not null || padRank is not null,
            PadRank = padRank,
            JiraRank = jiraRank,
        };

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "AgentExchange.slnx")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
