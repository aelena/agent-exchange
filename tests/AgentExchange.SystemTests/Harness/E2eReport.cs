using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using AgentExchange.Contracts;

[assembly: AssemblyFixture(typeof(AgentExchange.SystemTests.Harness.E2eReport))]

namespace AgentExchange.SystemTests.Harness;

/// <summary>
/// Machine-readable evidence for the run (spec §8.3 step 12): every assertion with pass/fail, the IDs,
/// processes and ports involved, and timings. Written to <c>.local/results/e2e.json</c> when the run ends,
/// plus a readable summary on stdout. CI gates on the test exit code; this file is the evidence.
/// </summary>
public sealed class E2eReport : IAsyncLifetime
{
    private readonly ConcurrentQueue<CheckResult> _checks = new();
    private readonly ConcurrentDictionary<string, object?> _evidence = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, double> _timingsMs = new(StringComparer.Ordinal);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DateTimeOffset _startedAt = DateTimeOffset.UtcNow;

    public string ReportPath { get; } = Path.Combine(Paths.RepoRoot, ".local", "results", "e2e.json");

    /// <summary>Record an assertion under a stable name (e.g. "AC-07 offline message delivered once"), then assert it.</summary>
    public void Check(string name, bool passed, string? detail = null)
    {
        _checks.Enqueue(new CheckResult(name, passed, detail, _clock.Elapsed.TotalSeconds));
        Assert.True(passed, $"{name}{(detail is null ? string.Empty : ": " + detail)}");
    }

    public void Evidence(string key, object? value) => _evidence[key] = value;

    public void Timing(string key, TimeSpan elapsed) => _timingsMs[key] = Math.Round(elapsed.TotalMilliseconds, 1);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        var checks = _checks.ToList();
        var report = new
        {
            suite = "AgentExchange one-machine two-node system tests",
            startedAt = _startedAt,
            durationSeconds = Math.Round(_clock.Elapsed.TotalSeconds, 1),
            passed = checks.Count > 0 && checks.All(c => c.Passed),
            totals = new { checks = checks.Count, failed = checks.Count(c => !c.Passed) },
            machine = new { os = System.Runtime.InteropServices.RuntimeInformation.OSDescription, dotnet = Environment.Version.ToString(), Environment.ProcessorCount },
            checks,
            evidence = _evidence.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
            timingsMs = _timingsMs.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
        };

        Directory.CreateDirectory(Path.GetDirectoryName(ReportPath)!);
        var options = AexProtocol.CreateJsonOptions();
        options.WriteIndented = true;
        await File.WriteAllTextAsync(ReportPath, JsonSerializer.Serialize(report, options));

        Console.WriteLine();
        Console.WriteLine($"E2E report: {ReportPath}");
        foreach (var check in checks)
        {
            Console.WriteLine($"  [{(check.Passed ? "PASS" : "FAIL")}] {check.Name}{(check.Detail is null ? string.Empty : " — " + check.Detail)}");
        }
    }

    public sealed record CheckResult(string Name, bool Passed, string? Detail, double AtSeconds);
}
