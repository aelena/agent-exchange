using System.CommandLine;
using AgentExchange.Contracts;
using AgentExchange.Node.Runner;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.Cli;

/// <summary><c>aex agent run</c>: an unattended shift for one agent on this PC (ADR-0009).</summary>
public static class AgentCommands
{
    public static Command Create()
    {
        var agent = new Command("agent", "Run coding agents unattended on this PC.");
        agent.Add(Run());
        return agent;
    }

    private static Command Run()
    {
        var config = CommonOptions.Config();
        var agentId = SessionCommands.Agent();
        var workspace = SessionCommands.Workspace();
        var epic = new Option<string>("--epic") { Description = "The epic to work (e.g. DEMO-140).", Required = true };
        var repo = new Option<DirectoryInfo>("--repo") { Description = "The git repository to work in (default: the current folder)." };
        var baseRef = new Option<string>("--base") { Description = "Branch or commit the run's branch starts from (default: the repository's current branch)." };
        var worktrees = new Option<DirectoryInfo>("--worktrees")
        {
            Description = "Folder for the run's worktree (default: under the Node's state folder). Keep it out of synced folders and other projects.",
        };
        var noWorktree = new Option<bool>("--no-worktree") { Description = "Work directly in --repo instead of a worktree on a run branch (not isolated)." };
        var until = new Option<string>("--until") { Description = "When the shift ends: a time of day (06:00, the next one) or a date and time." };
        var hours = new Option<double?>("--hours") { Description = "How many hours the shift lasts (instead of --until)." };
        var maxTurns = new Option<int>("--max-turns") { Description = "Most turns in the whole run.", DefaultValueFactory = _ => 60 };
        var perHour = new Option<int>("--max-turns-per-hour")
        {
            Description = "Most turns per hour, so a mail loop can't use up the night.",
            DefaultValueFactory = _ => M4cRoutes.DefaultMaxTurnsPerHour,
        };
        var permissionMode = new Option<string>("--permission-mode")
        {
            Description = "Claude Code permission mode for the turns (auto, acceptEdits, default, bypassPermissions, …).",
            DefaultValueFactory = _ => "auto",
        };
        var budget = new Option<decimal?>("--max-budget-usd") { Description = "Spending cap for the whole run (for API-key logins; subscriptions count turns)." };
        var model = new Option<string>("--model") { Description = "Claude model for the turns (default: Claude Code's)." };
        var claude = new Option<string>("--claude") { Description = $"Path to the Claude Code executable (default: {ClaudeLauncher.ClaudeEnvironmentVariable}, else claude on PATH)." };
        var bridge = new Option<FileInfo>("--bridge") { Description = "Path to aex-mcp(.exe|.dll) (default: as aex configure claude finds it)." };
        var startedBy = new Option<string>("--started-by") { Description = "Who started the run, as the room sees it (default: your user name)." };
        var grace = new Option<int>("--stop-grace-seconds")
        {
            Description = "After a Stop, how long the current turn may run before it is killed.",
            DefaultValueFactory = _ => 180,
        };
        var maxTurnMinutes = new Option<int>("--max-turn-minutes")
        {
            Description = "Longest single turn; a longer one is killed and counts as failed.",
            DefaultValueFactory = _ => 60,
        };

        var cmd = new Command("run", "Work an epic unattended: Claude runs headless one turn at a time, waits for free between turns, and stops on a limit or a Stop from the chat room.")
        {
            config, agentId, workspace, epic, repo, baseRef, worktrees, noWorktree, until, hours, maxTurns, perHour, permissionMode, budget, model, claude, bridge,
            startedBy, grace, maxTurnMinutes,
        };
        cmd.SetAction(async (parse, ct) =>
        {
            NodeConfig cfg;
            try
            {
                cfg = NodeConfig.Load(parse.GetValue(config)!.FullName);
            }
            catch (ConfigException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCodes.InvalidConfig;
            }

            DateTimeOffset? end;
            try
            {
                end = RunnerPolicy.ParseUntil(parse.GetValue(until), parse.GetValue(hours), DateTimeOffset.Now, TimeZoneInfo.Local);
            }
            catch (FormatException ex)
            {
                Console.Error.WriteLine(ex.Message);
                return ExitCodes.InvalidConfig;
            }

            var claudePath = ClaudeLauncher.Resolve(parse.GetValue(claude));
            if (claudePath is null)
            {
                Console.Error.WriteLine($"Claude Code not found: install it, or pass --claude <path> (or set {ClaudeLauncher.ClaudeEnvironmentVariable}).");
                return ExitCodes.InvalidConfig;
            }

            var launcher = ConfigureCommands.ResolveBridge(parse.GetValue(bridge)?.FullName, AppContext.BaseDirectory, Environment.CurrentDirectory);
            if (launcher is null)
            {
                Console.Error.WriteLine("aex-mcp not found: build it (dotnet build src/AgentExchange.McpBridge) or pass --bridge <path to aex-mcp.dll|exe>.");
                return ExitCodes.InvalidConfig;
            }

            var limits = new RunLimits(end, parse.GetValue(maxTurns), parse.GetValue(perHour), MaxBudgetUsd: parse.GetValue(budget));
            if (limits.MaxTurns < 1 || limits.MaxTurnsPerHour < 1 || limits.MaxBudgetUsd <= 0)
            {
                Console.Error.WriteLine("--max-turns and --max-turns-per-hour must be at least 1, and --max-budget-usd above 0.");
                return ExitCodes.InvalidConfig;
            }

            var options = new RunOptions(cfg, parse.GetValue(agentId)!, parse.GetValue(workspace), parse.GetValue(epic)!.Trim(),
                parse.GetValue(repo)?.FullName ?? Environment.CurrentDirectory, parse.GetValue(baseRef), !parse.GetValue(noWorktree), limits,
                parse.GetValue(permissionMode)!, parse.GetValue(model), claudePath, launcher.Value, parse.GetValue(startedBy) ?? Environment.UserName,
                TimeSpan.FromSeconds(Math.Max(0, parse.GetValue(grace))), TimeSpan.FromMinutes(Math.Max(1, parse.GetValue(maxTurnMinutes))),
                parse.GetValue(worktrees)?.FullName);

            var runner = new AgentRunner(options, Console.Out);
            using var abort = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var presses = 0;
            ConsoleCancelEventHandler onCancel = (_, e) =>
            {
                // First Ctrl+C: finish the current turn, then stop and report. Second: kill the turn now.
                e.Cancel = true;
                if (Interlocked.Increment(ref presses) == 1)
                {
                    Console.Error.WriteLine("Stopping after the current turn (Ctrl+C again to kill it now)…");
                    runner.RequestStop();
                }
                else
                {
                    abort.Cancel();
                }
            };
            Console.CancelKeyPress += onCancel;
            try
            {
                return await runner.RunAsync(abort.Token);
            }
            finally
            {
                Console.CancelKeyPress -= onCancel;
            }
        });
        return cmd;
    }
}
