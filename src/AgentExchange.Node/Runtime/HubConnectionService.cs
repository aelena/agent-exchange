using AgentExchange.Contracts;
using AgentExchange.Terminal;
using Microsoft.AspNetCore.SignalR.Client;

namespace AgentExchange.Node.Runtime;

/// <summary>
/// Owns this Node's outbound link to the Hub: REST registration, heartbeat, and the SignalR connection to
/// <c>/hubs/nodes</c>. Handles all three SignalR failure modes explicitly (spec §2.1): failure to start
/// (initial-connect loop), transient drops (<c>WithAutomaticReconnect</c>, unbounded), and terminal close
/// (Closed handler restarts the loop). Every (re)connect triggers a REST catch-up from the durable cursor.
/// </summary>
public sealed class HubConnectionService(
    NodeConfig config,
    HubClient hub,
    NodeStateStore state,
    NodeStatusTracker status,
    CatchUpService catchUp,
    ILogger<HubConnectionService> logger,
    ILoggerFactory loggers) : BackgroundService
{
    private readonly ILogger _activity = loggers.CreateLogger(AexConsoleFormatter.ActivityCategory);
    private readonly SemaphoreSlim _reconnectNeeded = new(0, 1);
    private HubConnection? _connection;
    private int _heartbeatSeconds = 30;

    public override void Dispose()
    {
        _reconnectNeeded.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _connection = BuildConnection();
        var heartbeat = HeartbeatLoopAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            await ConnectWithRetryAsync(stoppingToken);
            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            // Park until the connection is terminally closed, then rebuild it from scratch.
            try
            {
                await _reconnectNeeded.WaitAsync(stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }

        status.SetState(NodeStates.Stopped);
        try
        {
            await _connection.DisposeAsync();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Error disposing SignalR connection");
        }

        await heartbeat;
    }

    private HubConnection BuildConnection()
    {
        var connection = new HubConnectionBuilder()
            .WithUrl(new Uri(new Uri(config.HubUrl), AexProtocol.NodesHubPath), o =>
            {
                // WebSockets cannot carry headers from every client; the Hub accepts access_token on this path only.
                o.AccessTokenProvider = () => Task.FromResult<string?>(state.ReadNodeToken());
            })
            .WithAutomaticReconnect(new UnboundedRetryPolicy())
            .AddJsonProtocol(o => o.PayloadSerializerOptions.PropertyNamingPolicy = AexProtocol.Json.PropertyNamingPolicy)
            .Build();

        connection.ServerTimeout = TimeSpan.FromSeconds(30);
        connection.KeepAliveInterval = TimeSpan.FromSeconds(10);

        connection.On<InboxChangedHint>(nameof(INodeClient.InboxChanged), hint =>
        {
            status.RecordHint();
            _activity.LogInformation("{Icon} {Hint} for {AgentId} (event {Cursor}): waiting in the inbox until the agent checks it",
                "🔔", Ansi.BoldYellow("new mail"), Ansi.Cyan(hint.AgentId), hint.EventCursor);
            catchUp.Request("inbox hint");
        });
        connection.On<ClaimChangedHint>(nameof(INodeClient.ClaimChanged), hint =>
        {
            status.RecordHint();
            _activity.LogInformation("{Icon} claim changed on {WorkItem} (event {Cursor})", "🔒", Ansi.Bold(hint.WorkItemKey), hint.EventCursor);
            catchUp.Request("claim hint");
        });
        connection.On<NodeConfigChangedHint>(nameof(INodeClient.NodeConfigChanged), _ =>
        {
            status.RecordHint();
            catchUp.Request("config hint");
        });

        connection.Reconnecting += error =>
        {
            status.SetSignalR(false);
            status.SetState(NodeStates.Degraded);
            status.IncrementReconnects();
            logger.LogWarning("SignalR connection lost ({Reason}); reconnecting", error?.Message ?? "unknown");
            return Task.CompletedTask;
        };
        connection.Reconnected += async _ =>
        {
            logger.LogInformation("SignalR reconnected");
            try
            {
                await OnConnectedAsync(CancellationToken.None);
            }
            catch (Exception ex)
            {
                // Registration can fail while the Hub is still warming up; the heartbeat loop and the
                // catch-up below repair state without waiting for another disconnect.
                logger.LogWarning("Re-registration after reconnect failed: {Reason}", ex.Message);
                status.SetSignalR(true);
                catchUp.Request("reconnected (registration failed)");
            }
        };
        connection.Closed += error =>
        {
            status.SetSignalR(false);
            status.SetState(NodeStates.Degraded);
            logger.LogWarning("SignalR connection closed ({Reason}); restarting connect loop", error?.Message ?? "no error");
            try
            {
                _reconnectNeeded.Release();
            }
            catch (SemaphoreFullException)
            {
                // Already signalled.
            }

            return Task.CompletedTask;
        };

        return connection;
    }

    private async Task ConnectWithRetryAsync(CancellationToken ct)
    {
        var attempt = 0;
        while (!ct.IsCancellationRequested)
        {
            status.SetState(attempt == 0 ? NodeStates.Connecting : NodeStates.Degraded);
            try
            {
                if (_connection!.State == HubConnectionState.Disconnected)
                {
                    await _connection.StartAsync(ct);
                }

                await OnConnectedAsync(ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (HubException ex) when (!ex.IsUnavailable)
            {
                // Authentication/enrollment problems will not fix themselves by retrying fast.
                logger.LogError("Hub rejected node {NodeId}: {Code} {Detail}", config.NodeId, ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Connect attempt {Attempt} to {HubUrl} failed: {Reason}", attempt + 1, config.HubUrl, ex.Message);
            }

            attempt++;
            status.IncrementReconnects();
            var delay = Backoff.Delay(attempt);
            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task OnConnectedAsync(CancellationToken ct)
    {
        var registration = await hub.ConnectAsync(ct);
        _heartbeatSeconds = Math.Max(5, registration.HeartbeatSeconds);
        status.SetHostedAgents(registration.HostedAgents);
        status.SetSignalR(_connection!.State == HubConnectionState.Connected);
        status.SetState(NodeStates.Online);
        status.ResetReconnects();
        _activity.LogInformation(
            "{Icon} {NodeId} {Online} at {HubUrl}, hosting {Agents} (hub event {Frontier}, local cursor {Cursor})",
            "⚡", Ansi.Bold(config.NodeId), Ansi.BoldGreen("online"), config.HubUrl,
            string.Join(", ", registration.HostedAgents.Select(a => Ansi.Cyan(a.AgentId))), registration.EventFrontier, state.ReadCursor());
        catchUp.Request("connected");
    }

    private async Task HeartbeatLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(_heartbeatSeconds), ct);
                if (status.State is NodeStates.Online or NodeStates.Degraded)
                {
                    await hub.HeartbeatAsync(ct);
                    if (status.State == NodeStates.Degraded && status.SignalRConnected)
                    {
                        status.SetState(NodeStates.Online);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HubException ex)
            {
                logger.LogWarning("Heartbeat failed ({Code}): {Detail}", ex.Code, ex.Message);
            }
        }
    }

    /// <summary>SignalR's automatic reconnect, never giving up (the Closed handler is the backstop).</summary>
    private sealed class UnboundedRetryPolicy : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext) => Backoff.Delay((int)Math.Min(retryContext.PreviousRetryCount + 1, 30));
    }
}

/// <summary>Bounded exponential backoff with full jitter: 0.5 s doubling up to 30 s.</summary>
public static class Backoff
{
    public static TimeSpan Delay(int attempt, Random? random = null)
    {
        var capMs = Math.Min(30_000, 500 * Math.Pow(2, Math.Clamp(attempt - 1, 0, 16)));
        var jittered = (random ?? Random.Shared).NextDouble() * capMs;
        return TimeSpan.FromMilliseconds(Math.Max(100, jittered));
    }
}
