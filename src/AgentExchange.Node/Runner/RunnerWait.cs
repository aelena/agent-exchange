using System.Net;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runner;

/// <summary>The runner's timed waits (the per-hour cap, the back-off after a failed turn), apart from the HTTP client so they can be tested.</summary>
public static class RunnerWait
{
    /// <summary>A Node or Hub that is restarting or briefly unreachable: worth waiting out, never a reason to end a run.</summary>
    public static bool IsTransient(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException
        || ex is RunnerApiException { Status: HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway or HttpStatusCode.GatewayTimeout };

    /// <summary>
    /// Waits until <paramref name="at"/> whatever arrives, keeping the local session alive, but not past a Stop. Returns
    /// true when a human pressed Stop. An outage of the Node or the Hub does not end the wait: the time still passes, and
    /// the caller's own checks deal with an outage that outlasts it.
    /// </summary>
    public static async Task<bool> UntilAsync(
        Func<int, long?, CancellationToken, Task<PendingSummary>> pending,
        Func<CancellationToken, Task> heartbeat,
        DateTimeOffset at,
        Func<bool> stopped,
        TimeSpan slice,
        TimeSpan outageWait,
        Action<string>? log,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(pending);
        ArgumentNullException.ThrowIfNull(heartbeat);
        ArgumentNullException.ThrowIfNull(stopped);

        // Without a mail version the first call returns at once and only reads it; the same after an outage, because a
        // restarted Node counts from the start again.
        long? since = null;
        var down = false;
        while (!stopped() && DateTimeOffset.UtcNow < at)
        {
            var left = at - DateTimeOffset.UtcNow;
            try
            {
                var seconds = (int)Math.Max(1, Math.Min(slice.TotalSeconds, left.TotalSeconds));
                var summary = await pending(since is null ? 0 : seconds, since, ct);
                await heartbeat(ct);
                if (down)
                {
                    log?.Invoke("Node and Hub are back");
                    down = false;
                }

                if (summary.StopRequested)
                {
                    return true;
                }

                since = summary.MailVersion;
            }
            catch (Exception ex) when (IsTransient(ex) && !ct.IsCancellationRequested)
            {
                if (!down)
                {
                    var text = ex.Message.Length > 160 ? ex.Message[..160] + "…" : ex.Message;
                    log?.Invoke($"Node or Hub unavailable ({text}); still waiting until {at.ToLocalTime():HH:mm:ss}");
                    down = true;
                }

                since = null;
                var until = DateTimeOffset.UtcNow + outageWait;
                until = until < at ? until : at;
                while (!stopped() && DateTimeOffset.UtcNow < until)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(Math.Min(1000, Math.Max(1, (until - DateTimeOffset.UtcNow).TotalMilliseconds))), ct);
                }
            }
        }

        return false;
    }
}
