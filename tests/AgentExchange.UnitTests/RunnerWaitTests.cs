using System.Net;
using AgentExchange.Contracts;
using AgentExchange.Node.Runner;

namespace AgentExchange.UnitTests;

/// <summary>M4c: the runner's timed waits (per-hour cap, back-off after a failed turn) survive a Node or Hub blip.</summary>
public sealed class RunnerWaitTests
{
    private static readonly TimeSpan Slice = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan OutageWait = TimeSpan.FromMilliseconds(20);

    private static PendingSummary Summary(long version = 7, bool stop = false) =>
        new("demo-engineering", "aex/claude-a", true, true, 0, [], [], version, false, DateTimeOffset.UtcNow, null, stop);

    private static Task Heartbeat(CancellationToken ct) => Task.CompletedTask;

    [Fact]
    public async Task A_blip_during_the_wait_does_not_end_it()
    {
        var calls = 0;
        var log = new List<string>();

        // The wait is far longer than the test: only the Stop on the sixth call ends it, so the outage was ridden out.
        Task<PendingSummary> Pending(int wait, long? since, CancellationToken ct) => ++calls switch
        {
            1 => throw new HttpRequestException("connection refused"),
            2 => throw new RunnerApiException(HttpStatusCode.ServiceUnavailable, "hub_unavailable"),
            3 => throw new TaskCanceledException("the request timed out"),
            6 => Task.FromResult(Summary(stop: true)),
            _ => Task.FromResult(Summary()),
        };

        var stopped = await RunnerWait.UntilAsync(Pending, Heartbeat, DateTimeOffset.UtcNow.AddMinutes(5), () => false, Slice, OutageWait, log.Add,
            TestContext.Current.CancellationToken);

        Assert.True(stopped);
        Assert.Equal(6, calls);
        Assert.Equal(2, log.Count); // one line when it went down, one when it came back: not one per retry
        Assert.Contains("unavailable", log[0], StringComparison.Ordinal);
        Assert.Contains("back", log[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_failing_heartbeat_is_waited_out_too()
    {
        var beats = 0;
        Task Beat(CancellationToken ct) => ++beats == 1 ? throw new HttpRequestException("connection reset") : Task.CompletedTask;

        var stopped = await RunnerWait.UntilAsync((_, _, _) => Task.FromResult(Summary(stop: beats >= 2)), Beat, DateTimeOffset.UtcNow.AddMinutes(5),
            () => false, Slice, OutageWait, null, TestContext.Current.CancellationToken);

        Assert.True(stopped);
        Assert.Equal(3, beats);
    }

    [Fact]
    public async Task The_wait_ends_at_its_time_when_nothing_happens()
    {
        var at = DateTimeOffset.UtcNow.AddMilliseconds(150);

        var stopped = await RunnerWait.UntilAsync(async (_, _, ct) =>
        {
            await Task.Delay(5, ct);
            return Summary();
        }, Heartbeat, at, () => false, Slice, OutageWait, null, TestContext.Current.CancellationToken);

        Assert.False(stopped);
        Assert.True(DateTimeOffset.UtcNow >= at);
    }

    [Fact]
    public async Task The_mail_version_is_read_again_after_an_outage()
    {
        var asked = new List<(int Wait, long? Since)>();

        Task<PendingSummary> Pending(int wait, long? since, CancellationToken ct)
        {
            asked.Add((wait, since));
            return asked.Count switch
            {
                3 => throw new HttpRequestException("connection refused"),
                >= 5 => Task.FromResult(Summary(stop: true)),
                _ => Task.FromResult(Summary()),
            };
        }

        var stopped = await RunnerWait.UntilAsync(Pending, Heartbeat, DateTimeOffset.UtcNow.AddSeconds(30), () => false, Slice, OutageWait, null,
            TestContext.Current.CancellationToken);

        Assert.True(stopped); // a Stop from the chat room still ends the wait, also after an outage
        Assert.Equal((0, null), asked[0]);
        Assert.Equal((1, 7L), asked[1]);
        Assert.Equal((0, null), asked[3]); // a restarted Node counts from the start: don't wait on the old version
        Assert.Equal((1, 7L), asked[4]);
    }

    [Fact]
    public async Task A_local_stop_ends_the_wait_even_while_the_hub_is_down()
    {
        var calls = 0;
        Task<PendingSummary> Pending(int wait, long? since, CancellationToken ct)
        {
            calls++;
            throw new HttpRequestException("connection refused");
        }

        var started = DateTimeOffset.UtcNow;
        var stopped = await RunnerWait.UntilAsync(Pending, Heartbeat, started.AddSeconds(30), () => calls >= 2, Slice, OutageWait, null,
            TestContext.Current.CancellationToken);

        Assert.False(stopped); // false = no Stop from the Hub; the caller knows about its own
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Errors_that_are_not_an_outage_still_surface()
    {
        await Assert.ThrowsAsync<RunnerApiException>(() => RunnerWait.UntilAsync(
            (_, _, _) => throw new RunnerApiException(HttpStatusCode.Forbidden, "forbidden"), Heartbeat, DateTimeOffset.UtcNow.AddSeconds(30),
            () => false, Slice, OutageWait, null, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task Cancelling_ends_the_wait_instead_of_looking_like_an_outage()
    {
        using var cts = new CancellationTokenSource();

        Task<PendingSummary> Pending(int wait, long? since, CancellationToken ct)
        {
            cts.Cancel();
            throw new TaskCanceledException();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunnerWait.UntilAsync(
            Pending, Heartbeat, DateTimeOffset.UtcNow.AddSeconds(30), () => false, Slice, OutageWait, null, cts.Token));
    }
}
