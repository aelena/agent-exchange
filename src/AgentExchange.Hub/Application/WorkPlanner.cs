using AgentExchange.Contracts;
using AgentExchange.Hub.Domain;

namespace AgentExchange.Hub.Application;

/// <summary>A work item with its effective plan and computed state (ADR-0007).</summary>
public sealed record PlannedItem(
    WorkItem Item,
    string State,
    string? EpicKey,
    IReadOnlyList<string> DependsOn,
    IReadOnlyList<string> BlockedBy,
    IReadOnlyList<string> Roles,
    string? AssignedAgentId,
    int? Rank,
    string? ClaimedBy,
    string Supervision = SupervisionLevels.Supervised)
{
    public string Key => Item.Key;

    public bool IsDone => State == WorkStates.Done;

    public WorkPlanDto ToDto() => new(
        State,
        EpicKey,
        DependsOn,
        BlockedBy,
        Roles,
        AssignedAgentId,
        Rank,
        Item.StatusCategory,
        WorkPlanner.Sources(Item),
        Item.CompletedAt,
        Item.CompletedByAgentId,
        Item.CompletionMessageId,
        Supervision,
        Item.CompletedAt is null ? Item.ReviewRequestedAt : null,
        Item.CompletedAt is null ? Item.ReviewRequestedBy : null,
        Item.ReviewedBy,
        Item.ReviewNote,
        Item.ParkedAt,
        Item.ParkedBy,
        Item.WaitingOn,
        Item.WaitingReason);
}

/// <summary>Who is asking for work: their runtime agent id and roles.</summary>
public sealed record WorkSeeker(string AgentId, IReadOnlyList<string> Roles);

/// <summary>
/// Pure plan evaluation (ADR-0007, M4b plan §3 in docs/history/MILESTONE_PLANS.md): merges the per-source plan detail of each item, computes states,
/// epic progress and dependency cycles, and orders candidates for <c>work_next</c>. No I/O, deterministic.
/// </summary>
public static class WorkPlanner
{
    /// <summary>Statuses treated as done when Jira gave no status category (older fixtures, other trackers).</summary>
    private static readonly HashSet<string> DoneStatusNames = new(StringComparer.OrdinalIgnoreCase) { "Done", "Closed", "Resolved", "Complete", "Completed" };

    private static readonly Dictionary<string, int> PriorityOrder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Highest"] = 0, ["Blocker"] = 0, ["Critical"] = 0,
        ["High"] = 1, ["Major"] = 1,
        ["Medium"] = 2,
        ["Low"] = 3, ["Minor"] = 3,
        ["Lowest"] = 4, ["Trivial"] = 4,
    };

    /// <param name="items">Every work item of the workspace (dependencies may point anywhere in it).</param>
    /// <param name="claimedBy">Holder (agent id) of the active <c>work</c> claim, by work item id.</param>
    /// <param name="workspaceLevel">The workspace's supervision level (ADR-0008); each item's effective level is the strictest of it and the item's own.</param>
    public static IReadOnlyDictionary<string, PlannedItem> Evaluate(
        IReadOnlyCollection<WorkItem> items, IReadOnlyDictionary<Guid, string> claimedBy, string workspaceLevel = SupervisionLevels.Supervised)
    {
        var byKey = items.GroupBy(i => i.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var epicKeys = items.Select(EpicOf).OfType<string>().ToHashSet(StringComparer.Ordinal);
        var children = items.Where(i => EpicOf(i) is not null).ToLookup(i => EpicOf(i)!, StringComparer.Ordinal);

        bool IsEpic(WorkItem i) => string.Equals(i.ExternalType, "Epic", StringComparison.OrdinalIgnoreCase) || epicKeys.Contains(i.Key);

        // Done-ness: an epic is done when its source says so or every child is done; anything else by its own facts.
        var doneMemo = new Dictionary<string, bool>(StringComparer.Ordinal);
        bool Done(string key, int depth = 0)
        {
            if (doneMemo.TryGetValue(key, out var known))
            {
                return known;
            }

            if (!byKey.TryGetValue(key, out var item) || depth > 20)
            {
                return false;
            }

            var done = OwnDone(item) || (IsEpic(item) && children[key].Any() && children[key].All(c => Done(c.Key, depth + 1)));
            doneMemo[key] = done;
            return done;
        }

        var result = new Dictionary<string, PlannedItem>(StringComparer.Ordinal);
        foreach (var item in byKey.Values)
        {
            var depends = item.JiraDependsOn.Concat(item.PadDependsOn).Where(d => d != item.Key).Distinct(StringComparer.Ordinal).ToList();
            var roles = item.PadRoles.Length > 0 ? item.PadRoles : item.JiraRoles;
            var blockedBy = depends.Where(d => !Done(d)).ToList();
            var claimed = claimedBy.TryGetValue(item.Id, out var holder) ? holder : null;
            var state = IsEpic(item) ? WorkStates.Epic
                : Done(item.Key) ? WorkStates.Done
                : item.ReviewRequestedAt is not null ? WorkStates.Review
                : item.ParkedAt is not null ? WorkStates.Waiting
                : claimed is not null ? WorkStates.InProgress
                : blockedBy.Count > 0 ? WorkStates.Blocked
                : WorkStates.Ready;
            result[item.Key] = new PlannedItem(item, state, EpicOf(item), depends, blockedBy, roles, item.ReturnedTo ?? item.PadAgentId, RankOf(item), claimed,
                SupervisionOf(item, workspaceLevel));
        }

        return result;
    }

    /// <summary>The strictest of the workspace's level and the item's own (Jira label, scratchpad column).</summary>
    public static string SupervisionOf(WorkItem item, string workspaceLevel) =>
        SupervisionLevels.Strictest(workspaceLevel, item.JiraSupervision, item.PadSupervision);

    /// <summary>Epic of an item: Jira's parent first, then the scratchpad's Epic column.</summary>
    public static string? EpicOf(WorkItem item) => item.JiraEpicKey ?? item.PadEpicKey;

    /// <summary>Scratchpad row order first (1…), then Jira search order (offset so it sorts after), else none.</summary>
    public static int? RankOf(WorkItem item) =>
        item.InScratchpadPlan && item.PadRank is { } pad ? pad
        : item.JiraRank is { } jira ? 10_000 + jira
        : null;

    public static IReadOnlyList<string> Sources(WorkItem item)
    {
        var sources = new List<string>();
        if (item.Source == WorkItemSources.Jira)
        {
            sources.Add(WorkItemSources.Jira);
        }

        if (item.InScratchpadPlan)
        {
            sources.Add(WorkItemSources.Scratchpad);
        }

        if (sources.Count == 0)
        {
            sources.Add(item.Source);
        }

        return sources;
    }

    public static int PriorityRank(string? priority) => priority is not null && PriorityOrder.TryGetValue(priority, out var rank) ? rank : 2;

    /// <summary>
    /// Whether <paramref name="item"/> is for <paramref name="seeker"/>: assigned to them, or unassigned with no roles or
    /// a role in common.
    /// </summary>
    public static bool IsFor(PlannedItem item, WorkSeeker seeker) =>
        item.AssignedAgentId is { } assigned
            ? string.Equals(assigned, seeker.AgentId, StringComparison.Ordinal)
            : item.Roles.Count == 0 || item.Roles.Intersect(seeker.Roles, StringComparer.OrdinalIgnoreCase).Any();

    /// <summary>Ready items for the seeker, best first: assigned to them, priority, rank, key.</summary>
    public static IReadOnlyList<PlannedItem> Candidates(IReadOnlyDictionary<string, PlannedItem> plan, WorkSeeker seeker, string? epic) =>
        plan.Values
            .Where(p => p.State == WorkStates.Ready && InEpic(p, epic) && IsFor(p, seeker))
            .OrderBy(p => p.AssignedAgentId is null ? 1 : 0)
            .ThenBy(p => PriorityRank(p.Item.ExternalPriority))
            .ThenBy(p => p.Rank ?? int.MaxValue)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .ToList();

    /// <summary>Items for the seeker that are not ready, with the reason (at most <paramref name="max"/>).</summary>
    public static IReadOnlyList<WorkWaiting> Waiting(IReadOnlyDictionary<string, PlannedItem> plan, WorkSeeker seeker, string? epic, int max = 10) =>
        plan.Values
            .Where(p => p.State is WorkStates.Blocked or WorkStates.InProgress or WorkStates.Review or WorkStates.Waiting && InEpic(p, epic) && IsFor(p, seeker))
            .OrderBy(p => PriorityRank(p.Item.ExternalPriority))
            .ThenBy(p => p.Rank ?? int.MaxValue)
            .ThenBy(p => p.Key, StringComparer.Ordinal)
            .Take(max)
            .Select(p => new WorkWaiting(p.Key, p.Item.Title, p.State, Reason(p, plan, seeker)))
            .ToList();

    public static string Reason(PlannedItem item, IReadOnlyDictionary<string, PlannedItem> plan, WorkSeeker? seeker = null)
    {
        if (item.State == WorkStates.InProgress)
        {
            return seeker is not null && item.ClaimedBy == seeker.AgentId ? "you hold the claim" : $"claimed by {item.ClaimedBy}";
        }

        if (item.State == WorkStates.Review)
        {
            return $"in review: completed by {item.Item.ReviewRequestedBy}, waiting for a human to approve it in the chat room";
        }

        if (item.State == WorkStates.Waiting)
        {
            return $"waiting for {item.Item.WaitingOn ?? "a human"}: {item.Item.WaitingReason} (parked by {item.Item.ParkedBy}; a human's reply or Resume makes it ready for them again)";
        }

        if (item.State != WorkStates.Blocked)
        {
            return item.State;
        }

        return "blocked by " + string.Join(", ", item.BlockedBy.Select(b => plan.TryGetValue(b, out var dep)
            ? dep.State == WorkStates.InProgress ? $"{b} (in progress, {dep.ClaimedBy})"
                : dep.State == WorkStates.Review ? $"{b} (in review, waiting for a human)"
                : dep.State == WorkStates.Waiting ? $"{b} (waiting for {dep.Item.WaitingOn ?? "a human"})"
                : $"{b} ({dep.State})"
            : $"{b} (unknown item)"));
    }

    public static EpicProgress Progress(IReadOnlyDictionary<string, PlannedItem> plan, string epicKey)
    {
        var children = plan.Values.Where(p => p.EpicKey == epicKey && p.State != WorkStates.Epic).ToList();
        var title = plan.TryGetValue(epicKey, out var epic) ? epic.Item.Title : epicKey;
        var done = children.Count(c => c.State == WorkStates.Done);
        return new EpicProgress(
            epicKey,
            title,
            children.Count,
            done,
            children.Count(c => c.State == WorkStates.InProgress),
            children.Count(c => c.State == WorkStates.Blocked),
            children.Count(c => c.State == WorkStates.Ready),
            children.Count > 0 && done == children.Count,
            Cycles(children.ToDictionary(c => c.Key, c => c.DependsOn, StringComparer.Ordinal)),
            children.Count(c => c.State == WorkStates.Review),
            children.Count(c => c.State == WorkStates.Waiting));
    }

    /// <summary>Dependency cycles as "A → B → A", one per strongly connected component of size &gt; 1 (or a self-loop).</summary>
    public static IReadOnlyList<string> Cycles(IReadOnlyDictionary<string, IReadOnlyList<string>> graph)
    {
        var index = 0;
        var indices = new Dictionary<string, int>(StringComparer.Ordinal);
        var low = new Dictionary<string, int>(StringComparer.Ordinal);
        var stack = new Stack<string>();
        var onStack = new HashSet<string>(StringComparer.Ordinal);
        var cycles = new List<string>();

        void Connect(string v)
        {
            indices[v] = low[v] = index++;
            stack.Push(v);
            onStack.Add(v);
            foreach (var w in graph[v].Where(graph.ContainsKey))
            {
                if (!indices.TryGetValue(w, out var seen))
                {
                    Connect(w);
                    low[v] = Math.Min(low[v], low[w]);
                }
                else if (onStack.Contains(w))
                {
                    low[v] = Math.Min(low[v], seen);
                }
            }

            if (low[v] == indices[v])
            {
                var component = new List<string>();
                string w;
                do
                {
                    w = stack.Pop();
                    onStack.Remove(w);
                    component.Add(w);
                }
                while (w != v);

                if (component.Count > 1 || graph[v].Contains(v))
                {
                    component.Sort(StringComparer.Ordinal);
                    cycles.Add(string.Join(" → ", component.Append(component[0])));
                }
            }
        }

        foreach (var v in graph.Keys.Order(StringComparer.Ordinal))
        {
            if (!indices.ContainsKey(v))
            {
                Connect(v);
            }
        }

        return cycles;
    }

    private static bool InEpic(PlannedItem item, string? epic) => epic is null || item.EpicKey == epic;

    private static bool OwnDone(WorkItem item) =>
        item.CompletedAt is not null
        || item.StatusCategory == StatusCategories.Done
        || (item.StatusCategory is null && item.ExternalStatus is { } status && DoneStatusNames.Contains(status));
}
