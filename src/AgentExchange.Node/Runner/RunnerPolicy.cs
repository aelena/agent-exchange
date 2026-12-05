using System.Globalization;
using System.Text.Json;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runner;

/// <summary>The limits of one run, as given on the command line (ADR-0009 point 4).</summary>
public sealed record RunLimits(DateTimeOffset? Until, int? MaxTurns, int MaxTurnsPerHour, int CrashLimit = RunnerPolicy.DefaultCrashLimit, decimal? MaxBudgetUsd = null);

/// <summary>What the runner knows after a turn or a wake-up, for <see cref="RunnerPolicy.StopCheck"/>.</summary>
public sealed record RunSnapshot(
    DateTimeOffset Now,
    int TurnsUsed,
    int FailuresInARow,
    bool EpicComplete,
    bool StopRequested,
    TurnOutcome? LastTurn,
    decimal CostUsd = 0);

/// <summary>Why to stop, with detail for the report.</summary>
public sealed record StopDecision(string Reason, string? Detail = null);

/// <summary>
/// The runner's decisions (ADR-0009 point 3, M4c plan §2 in docs/history/MILESTONE_PLANS.md) as pure functions: when to stop, when the next turn may start,
/// whether something new is waiting, which prompt to send, and the settings that confine a run.
/// </summary>
public static class RunnerPolicy
{
    public const int DefaultCrashLimit = 3;

    /// <summary>Stop checks, in the plan's order: epic complete, window ended, turn limit, Stop, crash loop, usage limit.</summary>
    public static StopDecision? StopCheck(RunSnapshot run, RunLimits limits)
    {
        if (run.EpicComplete)
        {
            return new(RunStopReasons.EpicComplete);
        }

        if (limits.Until is { } until && run.Now >= until)
        {
            return new(RunStopReasons.WindowEnded, $"window ended at {until.ToUniversalTime():yyyy-MM-dd HH:mm} UTC");
        }

        if (limits.MaxTurns is { } max && run.TurnsUsed >= max)
        {
            return new(RunStopReasons.TurnLimit, $"{run.TurnsUsed} of {max} turns used");
        }

        if (run.StopRequested)
        {
            return new(RunStopReasons.StopRequested);
        }

        if (run.FailuresInARow >= limits.CrashLimit)
        {
            return new(RunStopReasons.CrashLoop, $"{run.FailuresInARow} failed turns in a row" + (run.LastTurn?.Error is { } error ? $"; last: {error}" : string.Empty));
        }

        if (run.LastTurn is { UsageLimitReached: true } limited)
        {
            return new(RunStopReasons.UsageLimit, limited.ResetsAt is { } reset ? $"resets at {reset.ToUniversalTime():yyyy-MM-dd HH:mm} UTC" : null);
        }

        if (run.LastTurn is { BudgetReached: true })
        {
            return new(RunStopReasons.BudgetLimit, run.LastTurn.Error);
        }

        if (limits.MaxBudgetUsd is { } budget && run.CostUsd >= budget)
        {
            return new(RunStopReasons.BudgetLimit, $"${run.CostUsd:0.00} of ${budget:0.00} spent");
        }

        return null;
    }

    /// <summary>When the next turn may start under the per-hour cap: now, or an hour after the oldest turn in the window.</summary>
    public static DateTimeOffset NextTurnAllowedAt(IReadOnlyList<DateTimeOffset> turnStarts, int maxTurnsPerHour, DateTimeOffset now)
    {
        var lastHour = turnStarts.Where(t => t > now.AddHours(-1)).Order().ToList();
        return lastHour.Count < maxTurnsPerHour ? now : lastHour[lastHour.Count - maxTurnsPerHour].AddHours(1);
    }

    /// <summary>
    /// What is waiting for the agent that it had not been shown when its last turn started: unread mail, questions
    /// waiting for its reply, ready work, an item it still holds. Things it already saw and left don't wake it again.
    /// </summary>
    public static IReadOnlyList<string> NewWork(PendingSummary pending, ISet<string> seen) =>
        Waiting(pending).Where(w => !seen.Contains(w.Id)).Select(w => w.Text).ToList();

    /// <summary>Everything waiting, with a stable id per thing (message id, ready:key, holding:key).</summary>
    public static IReadOnlyList<(string Id, string Text)> Waiting(PendingSummary pending)
    {
        var items = new List<(string Id, string Text)>();
        foreach (var m in pending.AwaitingYou)
        {
            items.Add(("msg:" + m.MessageId, $"{m.FromAgentId} waits for your reply: \"{m.Subject}\""));
        }

        foreach (var m in pending.UnreadItems.Where(u => pending.AwaitingYou.All(a => a.MessageId != u.MessageId)))
        {
            items.Add(("msg:" + m.MessageId, $"unread from {m.FromAgentId}: \"{m.Subject}\""));
        }

        if (pending.Work is { } work)
        {
            if (work.Holding is { } holding)
            {
                items.Add(("holding:" + holding, $"you still hold {holding}"));
            }

            foreach (var ready in work.Ready)
            {
                items.Add(("ready:" + ready.Key, $"{ready.Key} ({ready.Title}) is ready for you"));
            }
        }

        return items;
    }

    /// <summary>The first turn's prompt: the shift instructions (ADR-0009 point 1).</summary>
    public static string ShiftPrompt(string agentId, string epic, DateTimeOffset? until) =>
        $"Unattended shift for {agentId} on epic {epic}" + (until is { } u ? $", until {u.ToUniversalTime():yyyy-MM-dd HH:mm} UTC" : string.Empty) + ". " +
        "Nobody is at the keyboard, so never wait inside a turn for an answer. " +
        "Catch up on AgentExchange (message_catch_up), then work the epic loop: work_next (claim: true), implement in this working copy, " +
        "run the tests, commit on the current branch, then work_complete with evidence, and repeat. " +
        "If you need a human's answer or approval to go on, ask in the item's thread, park the item with work_park, and take other ready work. " +
        "When nothing is ready for you, say so in one line and end your turn: you are woken when mail, a reply or work arrives. " +
        "Never push, and never change branches.";

    /// <summary>A later turn's prompt, naming what woke the agent.</summary>
    public static string ResumePrompt(string epic, IReadOnlyList<string> waiting) =>
        $"Your unattended shift on {epic} continues. Waiting for you now: {string.Join("; ", waiting.Take(5))}" +
        (waiting.Count > 5 ? $" (and {waiting.Count - 5} more)" : string.Empty) +
        ". Catch up, handle it, and keep working the epic loop. Park items that need a human (work_park). End your turn when nothing is ready for you.";

    /// <summary>
    /// Claude Code settings for a run: the AgentExchange hooks and tool approval (as attended) plus a deny list for
    /// what an unattended agent must never do. The worktree and its branch are the real isolation; the deny list
    /// stops the obvious ways out of it.
    /// </summary>
    public static string RunSettings(string hooksSettingsJson)
    {
        var root = System.Text.Json.Nodes.JsonNode.Parse(hooksSettingsJson)!.AsObject();
        var permissions = root["permissions"] as System.Text.Json.Nodes.JsonObject ?? [];
        var deny = new System.Text.Json.Nodes.JsonArray();
        foreach (var rule in DenyRules)
        {
            deny.Add(rule);
        }

        permissions["deny"] = deny;
        root["permissions"] = permissions;
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    public static readonly IReadOnlyList<string> DenyRules =
    [
        "Bash(git push:*)",
        "Bash(git reset --hard:*)",
        "Bash(git checkout:*)",
        "Bash(git switch:*)",
        "Bash(git branch -D:*)",
        "Bash(git worktree:*)",
        "Bash(git rebase:*)",
        "Bash(git clean:*)",
    ];

    /// <summary><c>aex/claude-b/0f3a9c21</c>: the agent's name after its workspace prefix, and the run id's first 8 hex digits.</summary>
    public static string BranchName(string agentId, Guid runId)
    {
        var name = agentId[(agentId.LastIndexOf('/') + 1)..];
        var safe = new string(name.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-').ToArray()).Trim('.', '-');
        return $"aex/{(safe.Length == 0 ? "agent" : safe)}/{runId.ToString("N")[..8]}";
    }

    /// <summary>
    /// <c>--until</c>: a local time of day (<c>06:00</c>, the next one to come) or a full date and time; with
    /// <c>--hours</c> instead, now plus that many hours. Null when neither is given.
    /// </summary>
    public static DateTimeOffset? ParseUntil(string? until, double? hours, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (hours is { } h)
        {
            return h > 0 ? now.AddHours(h) : throw new FormatException("--hours must be above 0.");
        }

        if (string.IsNullOrWhiteSpace(until))
        {
            return null;
        }

        if (TimeOnly.TryParseExact(until.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time))
        {
            var local = TimeZoneInfo.ConvertTime(now, zone);
            var candidate = new DateTimeOffset(local.Date + time.ToTimeSpan(), zone.GetUtcOffset(local.Date + time.ToTimeSpan()));
            return candidate > now ? candidate : candidate.AddDays(1);
        }

        if (DateTimeOffset.TryParse(until, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var at))
        {
            return at > now ? at : throw new FormatException($"--until {until} is in the past.");
        }

        throw new FormatException($"--until {until}: use a time of day (06:00) or a date and time (2026-10-29T06:00).");
    }
}
