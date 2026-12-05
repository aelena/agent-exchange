using System.Diagnostics;
using System.Globalization;

namespace AgentExchange.Node.Runner;

/// <summary>One headless turn's settings (ADR-0009, M4c plan §2 in docs/history/MILESTONE_PLANS.md).</summary>
public sealed record TurnRequest(
    string Prompt,
    Guid SessionId,
    bool Resume,
    string McpConfigPath,
    string SettingsPath,
    string PermissionMode,
    decimal? MaxBudgetUsd = null,
    string? Model = null);

/// <summary>
/// Runs Claude Code headless, one turn at a time: <c>claude -p --output-format stream-json</c>, the first turn with
/// <c>--session-id</c> and later ones with <c>--resume</c> (the spike showed both together are refused).
/// </summary>
public static class ClaudeLauncher
{
    public const string ClaudeEnvironmentVariable = "AEX_CLAUDE";

    public static IReadOnlyList<string> Arguments(TurnRequest turn)
    {
        var args = new List<string> { "-p", turn.Prompt };
        args.AddRange(turn.Resume ? ["--resume", turn.SessionId.ToString()] : ["--session-id", turn.SessionId.ToString()]);
        args.AddRange(["--output-format", "stream-json", "--verbose"]);
        args.AddRange(["--mcp-config", turn.McpConfigPath, "--strict-mcp-config"]);
        // The run's own hooks and deny list; the user's personal hooks stay out (verified by the spike).
        args.AddRange(["--settings", turn.SettingsPath, "--setting-sources", "project,local"]);
        args.AddRange(["--permission-mode", turn.PermissionMode]);
        if (turn.MaxBudgetUsd is { } budget)
        {
            args.AddRange(["--max-budget-usd", budget.ToString("0.####", CultureInfo.InvariantCulture)]);
        }

        if (turn.Model is { } model)
        {
            args.AddRange(["--model", model]);
        }

        return args;
    }

    /// <summary>
    /// The Claude Code executable: <paramref name="explicitPath"/>, else <c>AEX_CLAUDE</c>, else <c>claude</c> on PATH.
    /// On Windows the npm install puts a <c>claude.cmd</c>/<c>claude.ps1</c> shim on PATH; a process can't start those
    /// directly, so the native <c>claude.exe</c> next to the shim's package is used instead.
    /// </summary>
    public static string? Resolve(string? explicitPath, string? environmentValue = null, string? pathVariable = null)
    {
        foreach (var candidate in new[] { explicitPath, environmentValue ?? Environment.GetEnvironmentVariable(ClaudeEnvironmentVariable) })
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return File.Exists(candidate) ? Path.GetFullPath(candidate) : null;
            }
        }

        var dirs = (pathVariable ?? Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (var dir in dirs)
        {
            if (OperatingSystem.IsWindows())
            {
                var exe = Path.Combine(dir, "claude.exe");
                if (File.Exists(exe))
                {
                    return exe;
                }

                var native = Path.Combine(dir, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
                if ((File.Exists(Path.Combine(dir, "claude.cmd")) || File.Exists(Path.Combine(dir, "claude.ps1"))) && File.Exists(native))
                {
                    return native;
                }
            }
            else if (File.Exists(Path.Combine(dir, "claude")))
            {
                return Path.Combine(dir, "claude");
            }
        }

        return null;
    }

    /// <summary>
    /// Runs one turn in <paramref name="workingDirectory"/>, appending its stream-json to <paramref name="streamFile"/>.
    /// <paramref name="stopAfter"/> is polled while the turn runs: once it returns a grace period, the turn gets that long
    /// to finish before its whole process tree is killed (Windows included; verified by the spike).
    /// </summary>
    public static async Task<TurnOutcome> RunTurnAsync(
        string executable,
        IReadOnlyList<string> arguments,
        string workingDirectory,
        string streamFile,
        TimeSpan maxDuration,
        Func<CancellationToken, Task<TimeSpan?>> stopAfter,
        Action<string>? onLine,
        CancellationToken ct)
    {
        // A .dll (a fake claude for tests, or a framework-dependent build) runs through dotnet.
        var viaDotnet = executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(viaDotnet ? "dotnet" : executable)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        if (viaDotnet)
        {
            start.ArgumentList.Add(executable);
        }

        foreach (var arg in arguments)
        {
            start.ArgumentList.Add(arg);
        }

        var parser = new TurnStreamParser();
        var stderr = new System.Text.StringBuilder();
        using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start {executable}.");
        // No piped prompt: without this, -p waits 3 s for stdin and warns (spike).
        process.StandardInput.Close();

        await using var stream = new StreamWriter(streamFile, append: true);
        var reading = Task.Run(async () =>
        {
            while (await process.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
            {
                await stream.WriteLineAsync(line);
                parser.Read(line);
                onLine?.Invoke(line);
            }
        }, CancellationToken.None);
        var errors = Task.Run(async () =>
        {
            while (await process.StandardError.ReadLineAsync(CancellationToken.None) is { } line)
            {
                lock (stderr)
                {
                    stderr.AppendLine(line);
                    if (stderr.Length > 8000)
                    {
                        stderr.Remove(0, stderr.Length - 4000);
                    }
                }
            }
        }, CancellationToken.None);

        var killed = false;
        var deadline = DateTimeOffset.UtcNow + maxDuration;
        DateTimeOffset? stopDeadline = null;
        while (!process.HasExited)
        {
            using var tick = CancellationTokenSource.CreateLinkedTokenSource(ct);
            tick.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                await process.WaitForExitAsync(tick.Token);
                break;
            }
            catch (OperationCanceledException)
            {
                // Poll below.
            }

            var now = DateTimeOffset.UtcNow;
            if (stopDeadline is null && (ct.IsCancellationRequested ? TimeSpan.Zero : await SafeStopAfterAsync(stopAfter)) is { } grace)
            {
                stopDeadline = now + grace;
            }

            if (now >= deadline || now >= stopDeadline)
            {
                process.Kill(entireProcessTree: true);
                killed = true;
                await process.WaitForExitAsync(CancellationToken.None);
                break;
            }
        }

        await Task.WhenAll(reading, errors);
        string tail;
        lock (stderr)
        {
            tail = stderr.ToString();
        }

        return parser.Finish(process.ExitCode, killed, tail);
    }

    private static async Task<TimeSpan?> SafeStopAfterAsync(Func<CancellationToken, Task<TimeSpan?>> stopAfter)
    {
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            return await stopAfter(timeout.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or RunnerApiException)
        {
            return null;
        }
    }
}
