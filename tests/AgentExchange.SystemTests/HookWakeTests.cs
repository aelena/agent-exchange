using System.Diagnostics;
using System.Text.Json.Nodes;
using AgentExchange.Contracts;
using AgentExchange.SystemTests.Harness;

namespace AgentExchange.SystemTests;

/// <summary>
/// M4a (ADR-0006) with real processes, no LLM: the Claude Code hook commands against a real Hub and Nodes.
/// A waiting <c>aex hook wait</c> (asyncRewake) wakes with exit code 2 when mail arrives; <c>aex hook stop</c> keeps a
/// busy agent working only for items it has not been shown; <c>aex hook prompt</c> adds a live note.
/// </summary>
public sealed class HookWakeTests(E2eReport report)
{
    [Fact]
    public async Task Hooks_wake_an_idle_agent_and_keep_a_busy_one_working_without_repeating_themselves()
    {
        await using var cluster = await LocalCluster.StartAsync("hooks");
        var grantA = await cluster.CreateGrantAsync(cluster.A, LocalCluster.AgentA);
        var grantB = await cluster.CreateGrantAsync(cluster.B, LocalCluster.AgentB);
        await using var simA = await SimulatedAgent.StartAsync(cluster, cluster.A, grantA, "hooks-sim-a");
        await using var simB = await SimulatedAgent.StartAsync(cluster, cluster.B, grantB, "hooks-sim-b"); // B's "Claude" is running but idle
        await simB.ToolAsync(McpToolNames.AgentWhoami);
        var session = "systest-" + Guid.NewGuid().ToString("N");

        // Idle B: the background waiter is listening when A sends.
        var waiter = StartHook(cluster, "wait", grantB, cluster.B, session, "--wait-minutes", "2");
        await Task.Delay(1500);
        var sent = Stopwatch.StartNew();
        var question = await simA.ToolAsync(McpToolNames.MessageSend, new
        {
            to = new[] { LocalCluster.AgentB },
            subject = "DEMO-142 wake test",
            body = "Are you there?",
            type = MessageTypes.Question,
            work_item = LocalCluster.WorkItem,
        });
        var woke = await waiter.WaitAsync(TimeSpan.FromSeconds(30));
        report.Timing("send -> idle agent's hook wakes", sent.Elapsed);
        report.Check("M4a idle agent's waiter wakes with exit code 2 (asyncRewake)", woke.ExitCode == 2, $"exit {woke.ExitCode}");
        report.Check("M4a wake message names the new message",
            woke.Stderr.Contains("DEMO-142 wake test", StringComparison.Ordinal) && woke.Stderr.Contains(question.S("messageId"), StringComparison.Ordinal),
            woke.Stderr);

        // The same item is not raised again by the Stop hook of that session.
        var again = await StartHook(cluster, "stop", grantB, cluster.B, session).WaitAsync(TimeSpan.FromSeconds(30));
        report.Check("M4a Stop hook stays quiet about items already shown", again.ExitCode == 0 && again.Stdout.Trim().Length == 0, again.Stdout);

        // A new message arrives while B is busy: the Stop hook keeps it working, naming the new item.
        await simA.ToolAsync(McpToolNames.MessageSend, new
        {
            to = new[] { LocalCluster.AgentB },
            subject = "DEMO-142 follow-up",
            body = "One more thing",
            type = MessageTypes.ActionRequest,
        });
        await Poll.UntilAsync(async () => (await cluster.B.TryStatusAsync())?.EventCursor > 0, TimeSpan.FromSeconds(10), () => "no catch-up");
        var blockStdout = await Poll.ResultAsync<string>(async () =>
        {
            var run = await StartHook(cluster, "stop", grantB, cluster.B, session).WaitAsync(TimeSpan.FromSeconds(30));
            return run.Stdout.Contains("DEMO-142 follow-up", StringComparison.Ordinal) ? run.Stdout : null;
        }, TimeSpan.FromSeconds(15));
        var decision = JsonNode.Parse(blockStdout)!;
        report.Check("M4a Stop hook blocks with a reason for a new item", decision["decision"]?.GetValue<string>() == "block", blockStdout);

        // Prompt hook: live note for the model.
        var prompt = await StartHook(cluster, "prompt", grantB, cluster.B, session).WaitAsync(TimeSpan.FromSeconds(30));
        var context = JsonNode.Parse(prompt.Stdout)?["hookSpecificOutput"]?["additionalContext"]?.GetValue<string>() ?? string.Empty;
        report.Check("M4a prompt hook adds a live 'what is waiting' note", context.Contains("unread message(s)", StringComparison.Ordinal), context);

        // Failure safety: Node unreachable ⇒ the hook does nothing (never traps Claude).
        await cluster.B.Process.KillAsync();
        var down = await StartHook(cluster, "stop", grantB, cluster.B, session).WaitAsync(TimeSpan.FromSeconds(30));
        report.Check("M4a hooks do nothing when the Node is down", down.ExitCode == 0 && down.Stdout.Trim().Length == 0, $"exit {down.ExitCode} {down.Stdout}");
    }

    private static HookRun StartHook(LocalCluster cluster, string verb, string grantFile, NodeHandle node, string sessionId, params string[] extra)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = cluster.RepoRoot,
        };
        foreach (var arg in new[] { Paths.Dll("AgentExchange.Node", "aex"), "hook", verb, "--node-url", node.ListenUrl, "--grant-file", grantFile }.Concat(extra))
        {
            info.ArgumentList.Add(arg);
        }

        var process = Process.Start(info)!;
        process.StandardInput.Write(new JsonObject { ["session_id"] = sessionId, ["hook_event_name"] = verb, ["stop_hook_active"] = false }.ToJsonString());
        process.StandardInput.Close();
        return new HookRun(process);
    }

    private sealed class HookRun(Process process)
    {
        private readonly Task<string> _stdout = process.StandardOutput.ReadToEndAsync();
        private readonly Task<string> _stderr = process.StandardError.ReadToEndAsync();

        public async Task<(int ExitCode, string Stdout, string Stderr)> WaitAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            try
            {
                await process.WaitForExitAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                throw new TimeoutException("hook process did not exit in time");
            }

            var result = (process.ExitCode, await _stdout, await _stderr);
            process.Dispose();
            return result;
        }
    }
}
