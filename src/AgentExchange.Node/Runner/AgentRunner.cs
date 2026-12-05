using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Node.Cli;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.Runner;

/// <summary>What <c>aex agent run</c> was asked to do.</summary>
public sealed record RunOptions(
    NodeConfig Config,
    string AgentId,
    string? Workspace,
    string Epic,
    string Repo,
    string? Base,
    bool Worktree,
    RunLimits Limits,
    string PermissionMode,
    string? Model,
    string Claude,
    (string Command, IReadOnlyList<string> Args) Bridge,
    string StartedBy,
    TimeSpan StopGrace,
    TimeSpan MaxTurnDuration,
    string? WorktreeRoot = null);

/// <summary>
/// <c>aex agent run</c> (ADR-0009): one agent on an unattended shift. Registers the run through this Node, runs Claude
/// headless one turn at a time in the run's own worktree and branch, waits for free between turns, stops when a limit
/// is reached or a human presses Stop, and leaves a report. The Hub never starts a run; only this PC does.
/// </summary>
public sealed class AgentRunner(RunOptions options, TextWriter log)
{
    /// <summary>Longest single pending wait; the local session is kept alive between them.</summary>
    private static readonly TimeSpan WaitSlice = TimeSpan.FromSeconds(50);

    private readonly Guid _runId = Guid.CreateVersion7();
    private readonly Guid _sessionId = Guid.NewGuid();
    private volatile bool _localStop;
    private bool _hubStop;

    /// <summary>Ctrl+C (once): finish the current turn, then stop and report.</summary>
    public void RequestStop() => _localStop = true;

    public async Task<int> RunAsync(CancellationToken ct)
    {
        var grant = SessionCommands.CreateGrant(options.Config, options.AgentId, options.Workspace, $"run {_runId.ToString("N")[..8]}");
        if (grant is null)
        {
            return ExitCodes.InvalidConfig;
        }

        var runDir = Path.Combine(options.Config.StateDirFullPath, "runs", _runId.ToString("N"));
        Directory.CreateDirectory(runDir);
        await using var runLog = new StreamWriter(Path.Combine(runDir, "run.log"), append: true) { AutoFlush = true };
        void Log(string text)
        {
            var line = $"{DateTimeOffset.Now:HH:mm:ss} {text}";
            log.WriteLine(line);
            runLog.WriteLine(line);
        }

        string? branch = null;
        string workDir;
        try
        {
            (workDir, branch) = options.Worktree ? CreateWorktree(runDir) : (Path.GetFullPath(options.Repo), null);
        }
        catch (InvalidOperationException ex)
        {
            Log($"cannot prepare the working copy: {ex.Message}");
            new GrantStore(new NodeStateStore(options.Config.StateDir)).Revoke(grant.GrantId);
            return ExitCodes.Failed;
        }

        var mcpConfig = Path.Combine(runDir, "run.mcp.json");
        var settings = Path.Combine(runDir, "run.settings.json");
        NodeStateStore.WriteSecret(mcpConfig, ConfigureCommands.BuildMcpConfig(options.Bridge, options.Config.ListenUrl, grant.GrantFile));
        NodeStateStore.WriteSecret(settings, RunnerPolicy.RunSettings(
            ConfigureCommands.BuildHooksSettings(ConfigureCommands.AexLauncher(), options.Config.ListenUrl, grant.GrantFile, waitMinutes: 0, maxAuto: 5)));

        using var node = new RunnerNodeClient(new Uri(options.Config.ListenUrl), grant.Grant);
        var turns = 0;
        var cost = 0m;
        StopDecision? stop = null;
        try
        {
            var start = new StartRunRequest(_runId, grant.AgentId, options.Epic, options.StartedBy,
                options.Limits.Until, options.Limits.MaxTurns, options.Limits.MaxTurnsPerHour, branch, options.Limits.MaxBudgetUsd);
            var registered = await TransientAsync(async () =>
            {
                await node.StartSessionAsync(ct);
                return await node.StartRunAsync(start, ct);
            }, Log, ct);
            Log($"run {_runId} of {grant.AgentId} on {options.Epic} registered ({registered.Run.State})");
            Log($"working copy {workDir}" + (branch is null ? " (no worktree: not isolated)" : $" on branch {branch}"));
            Log($"turn logs in {runDir}");

            var failures = 0;
            var turnStarts = new List<DateTimeOffset>();
            TurnOutcome? last = null;
            var sessionStarted = false;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string? prompt = RunnerPolicy.ShiftPrompt(grant.AgentId, options.Epic, options.Limits.Until);

            var outages = 0;
            while (true)
            {
                EpicDto epic;
                PendingSummary pending;
                try
                {
                    epic = await node.EpicAsync(options.Epic, ct);
                    pending = await node.PendingAsync(0, null, ct);
                    outages = 0;
                }
                catch (Exception ex) when (IsTransient(ex) && ++outages <= MaxOutages)
                {
                    Log($"Node or Hub unavailable ({Short(ex)}); retrying in {OutageWait.TotalSeconds:0} s ({outages}/{MaxOutages})");
                    await DelayAsync(OutageWait, ct);
                    continue;
                }

                stop = RunnerPolicy.StopCheck(
                    new RunSnapshot(DateTimeOffset.UtcNow, turns, failures, epic.Progress.Complete, _localStop || _hubStop, last, cost), options.Limits);
                if (stop is not null)
                {
                    break;
                }

                _hubStop |= pending.StopRequested;
                if (prompt is null)
                {
                    var fresh = RunnerPolicy.NewWork(pending, seen);
                    if (fresh.Count == 0)
                    {
                        await ReportAsync(node, RunStates.Waiting, turns, cost, ct);
                        try
                        {
                            await WaitAsync(node, pending.MailVersion, options.Limits.Until, Log, ct);
                        }
                        catch (Exception ex) when (IsTransient(ex))
                        {
                            // The loop's own checks wait out the outage.
                        }

                        continue;
                    }

                    prompt = RunnerPolicy.ResumePrompt(options.Epic, fresh);
                    Log($"woken: {string.Join("; ", fresh)}");
                }

                var allowedAt = RunnerPolicy.NextTurnAllowedAt(turnStarts, options.Limits.MaxTurnsPerHour, DateTimeOffset.UtcNow);
                if (allowedAt > DateTimeOffset.UtcNow)
                {
                    Log($"{options.Limits.MaxTurnsPerHour} turns in the last hour: next turn at {allowedAt.ToLocalTime():HH:mm}");
                    await ReportAsync(node, RunStates.Waiting, turns, cost, ct);
                    await WaitUntilAsync(node, allowedAt, ct);
                    continue;
                }

                seen = RunnerPolicy.Waiting(pending).Select(w => w.Id).ToHashSet(StringComparer.Ordinal);
                turns++;
                turnStarts.Add(DateTimeOffset.UtcNow);
                await ReportAsync(node, RunStates.Running, turns, cost, ct);
                Log($"turn {turns} starts");
                var turn = new TurnRequest(prompt, _sessionId, sessionStarted, mcpConfig, settings, options.PermissionMode,
                    options.Limits.MaxBudgetUsd is { } budget ? Math.Max(0.01m, budget - cost) : null, options.Model);
                last = await ClaudeLauncher.RunTurnAsync(options.Claude, ClaudeLauncher.Arguments(turn), workDir,
                    Path.Combine(runDir, $"turn-{turns:000}.jsonl"), options.MaxTurnDuration, StopAfterAsync(node), null, ct);
                sessionStarted |= last.SessionStarted;
                cost += last.CostUsd;
                failures = last.Failed ? failures + 1 : 0;
                Log($"turn {turns} ended: {(last.Failed ? "FAILED " + last.Error : "ok")}, ${last.CostUsd:0.0000}" +
                    (last.RateLimitStatus is { } rate ? $", usage {rate}" : string.Empty));
                prompt = last.Failed && !last.UsageLimitReached && !last.BudgetReached
                    ? $"Your last turn on {options.Epic} was interrupted ({last.Error}). Catch up and carry on where you left off."
                    : null;
                var after = await ReportAsync(node, RunStates.Waiting, turns, cost, ct);
                _hubStop |= after?.Run.StopRequestedAt is not null;
                if (last.Failed && failures < options.Limits.CrashLimit)
                {
                    await WaitUntilAsync(node, DateTimeOffset.UtcNow.AddSeconds(30 * failures), ct);
                }
            }
        }
        catch (Exception ex) when (ex is RunnerApiException or HttpRequestException or InvalidOperationException or IOException)
        {
            stop = new StopDecision(RunStopReasons.RunnerError, ex.Message.Length > 500 ? ex.Message[..500] : ex.Message);
            Log($"runner error: {ex.Message}");
            if (ex is RunnerApiException { Status: System.Net.HttpStatusCode.Unauthorized } && turns == 0)
            {
                Log($"The Node didn't accept the grant made in {options.Config.StateDirFullPath}. Is that the Node's state folder? " +
                    "A relative stateDir resolves against the current folder: run aex from the folder the Node runs from.");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            stop = new StopDecision(RunStopReasons.StopRequested, "aborted on the PC (Ctrl+C twice)");
        }

        stop ??= new StopDecision(RunStopReasons.RunnerError);
        if (stop.Reason == RunStopReasons.StopRequested && _localStop && !_hubStop && stop.Detail is null)
        {
            stop = stop with { Detail = "Ctrl+C on the PC" };
        }

        try
        {
            using var done = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var final = await node.UpdateRunAsync(_runId, new RunUpdateRequest(RunStates.Stopped, turns, cost, stop.Reason, stop.Detail), done.Token);
            Log($"run stopped: {Describe(stop)}; report posted to the chat room ({final.Run.ReportMessageId?.ToString() ?? "no humans in the room"})");
            await node.EndSessionAsync(done.Token);
        }
        catch (Exception ex) when (ex is RunnerApiException or HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            Log($"run stopped: {Describe(stop)}; the Hub could not be told ({ex.Message})");
        }

        new GrantStore(new NodeStateStore(options.Config.StateDir)).Revoke(grant.GrantId);
        Log($"{turns} turn(s), reported cost ${cost:0.00}" + (branch is null ? string.Empty : $"; commits on {branch} in {workDir}"));
        return stop.Reason is RunStopReasons.RunnerError or RunStopReasons.CrashLoop ? ExitCodes.Failed : ExitCodes.Ok;
    }

    /// <summary>How long the runner rides out a Node or Hub outage (a restart, a laptop waking up) before giving up.</summary>
    private const int MaxOutages = 20;

    private static readonly TimeSpan OutageWait = TimeSpan.FromSeconds(30);

    private static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException
        || ex is RunnerApiException { Status: System.Net.HttpStatusCode.ServiceUnavailable or System.Net.HttpStatusCode.BadGateway or System.Net.HttpStatusCode.GatewayTimeout };

    private static string Short(Exception ex) => ex.Message.Length > 160 ? ex.Message[..160] + "…" : ex.Message;

    private async Task<T> TransientAsync<T>(Func<Task<T>> call, Action<string> log, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (Exception ex) when (IsTransient(ex) && attempt < 5)
            {
                log($"Node or Hub unavailable ({Short(ex)}); retrying ({attempt}/4)");
                await DelayAsync(TimeSpan.FromSeconds(2 * attempt), ct);
            }
        }
    }

    private async Task DelayAsync(TimeSpan wait, CancellationToken ct)
    {
        var until = DateTimeOffset.UtcNow + wait;
        while (!_localStop && DateTimeOffset.UtcNow < until)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, Math.Max(1, (until - DateTimeOffset.UtcNow).TotalMilliseconds))), ct);
        }
    }

    private static string Describe(StopDecision stop) =>
        RunStopReasons.Describe(stop.Reason) + (stop.Detail is null ? string.Empty : $" ({stop.Detail})");

    /// <summary>While a turn runs: a Stop (local or from the chat room) gives it <see cref="RunOptions.StopGrace"/> to finish.</summary>
    private Func<CancellationToken, Task<TimeSpan?>> StopAfterAsync(RunnerNodeClient node) => async ct =>
    {
        if (!_localStop && !_hubStop)
        {
            await node.HeartbeatAsync(ct);
            _hubStop = (await node.GetRunAsync(_runId, ct)).Run.StopRequestedAt is not null;
        }

        return _localStop || _hubStop ? options.StopGrace : null;
    };

    private async Task<RunResponse?> ReportAsync(RunnerNodeClient node, string state, int turns, decimal cost, CancellationToken ct)
    {
        try
        {
            return await node.UpdateRunAsync(_runId, new RunUpdateRequest(state, turns, cost), ct);
        }
        catch (Exception ex) when (ex is RunnerApiException or HttpRequestException)
        {
            return null;
        }
    }

    /// <summary>Waits at no cost until new mail or a Stop arrives, or the window ends; keeps the local session alive.</summary>
    private async Task WaitAsync(RunnerNodeClient node, long since, DateTimeOffset? until, Action<string> log, CancellationToken ct)
    {
        log("nothing new for this agent: waiting");
        while (!_localStop && !ct.IsCancellationRequested)
        {
            var left = until is { } end ? end - DateTimeOffset.UtcNow : WaitSlice;
            if (left <= TimeSpan.Zero)
            {
                return;
            }

            var seconds = (int)Math.Max(1, Math.Min(WaitSlice.TotalSeconds, left.TotalSeconds));
            var pending = await node.PendingAsync(seconds, since, ct);
            await node.HeartbeatAsync(ct);
            if (pending.StopRequested)
            {
                _hubStop = true;
                return;
            }

            if (pending.Woken)
            {
                return;
            }

            since = pending.MailVersion;
        }
    }

    /// <summary>Waits until <paramref name="at"/> whatever arrives (the per-hour cap, a back-off), but not past a Stop.</summary>
    private async Task WaitUntilAsync(RunnerNodeClient node, DateTimeOffset at, CancellationToken ct)
    {
        var since = (await node.PendingAsync(0, null, ct)).MailVersion;
        while (!_localStop && DateTimeOffset.UtcNow < at)
        {
            var slice = Math.Min(WaitSlice.TotalSeconds, Math.Max(1, (at - DateTimeOffset.UtcNow).TotalSeconds));
            var pending = await node.PendingAsync((int)slice, since, ct);
            await node.HeartbeatAsync(ct);
            if (pending.StopRequested)
            {
                _hubStop = true;
                return;
            }

            since = pending.MailVersion;
        }
    }

    /// <summary><c>git worktree add &lt;run&gt;/repo -b aex/&lt;agent&gt;/&lt;run&gt; &lt;base&gt;</c>; the human merges the branch later.</summary>
    private (string WorkDir, string Branch) CreateWorktree(string runDir)
    {
        var repo = Path.GetFullPath(options.Repo);
        if (Git(repo, "rev-parse", "--is-inside-work-tree").Output.Trim() != "true")
        {
            throw new InvalidOperationException($"{repo} is not a git repository (pass --no-worktree to run in it directly, without isolation).");
        }

        var baseRef = options.Base;
        if (string.IsNullOrWhiteSpace(baseRef))
        {
            baseRef = Git(repo, "rev-parse", "--abbrev-ref", "HEAD").Output.Trim();
            if (baseRef == "HEAD")
            {
                baseRef = Git(repo, "rev-parse", "HEAD").Output.Trim();
            }
        }

        var branch = RunnerPolicy.BranchName(options.AgentId, _runId);
        // Under the run's folder by default; --worktrees puts it elsewhere (outside a synced folder or another project).
        var workDir = options.WorktreeRoot is { } root
            ? Path.Combine(Path.GetFullPath(root), $"{branch.Split('/')[1]}-{_runId.ToString("N")[..8]}")
            : Path.Combine(runDir, "repo");
        var added = Git(repo, "worktree", "add", workDir, "-b", branch, baseRef);
        if (added.ExitCode != 0)
        {
            throw new InvalidOperationException($"git worktree add failed: {added.Error.Trim()}");
        }

        return (workDir, branch);
    }

    private static (int ExitCode, string Output, string Error) Git(string repo, params string[] args)
    {
        var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(repo);
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        try
        {
            using var git = Process.Start(start)!;
            var output = git.StandardOutput.ReadToEnd();
            var error = git.StandardError.ReadToEnd();
            git.WaitForExit();
            return (git.ExitCode, output, error);
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new InvalidOperationException("git is not installed or not on PATH: " + ex.Message);
        }
    }
}
