using AgentExchange.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AgentExchange.McpBridge;

/// <summary>Keeps the local session alive (heartbeat) and ends it when the bridge shuts down (best effort).</summary>
internal sealed class SessionLifecycle(NodeClient node, BridgeOptions options, ILogger<SessionLifecycle> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.HeartbeatInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                var result = await node.CallAsync(HttpMethod.Post, LocalRoutes.SessionHeartbeat, null, null, stoppingToken);
                if (result.Ok)
                {
                    logger.LogDebug("Session heartbeat ok");
                }
                else
                {
                    logger.LogWarning("Session heartbeat failed: {Code} ({Status}) {Message}", result.Error!.Code, result.Error.Status, result.Error.Message);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            var result = await node.EndAsync(timeout.Token);
            if (result.Ok)
            {
                logger.LogInformation("Session ended");
            }
            else
            {
                logger.LogWarning("Ending the session failed: {Code} {Message}; the Node expires it after 120 s without heartbeat", result.Error!.Code, result.Error.Message);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Ending the session timed out; the Node expires it after 120 s without heartbeat");
        }
    }
}
