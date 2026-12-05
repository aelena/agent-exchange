using AgentExchange.Contracts;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Infrastructure;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Realtime;

/// <summary>
/// Tails the durable event table (the outbox, ADR-0003) and pushes hints to the SignalR groups of the
/// nodes in each event's audience. At-least-once and best-effort: a lost hint is repaired by the node's
/// REST catch-up, so this service keeps only an in-memory position and starts at the current frontier.
/// </summary>
public sealed class EventDispatcher(
    IServiceScopeFactory scopes,
    IHubContext<NodesHub, INodeClient> hub,
    EventSignal signal,
    ILogger<EventDispatcher> logger) : BackgroundService
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private const int BatchSize = 200;

    public long Position { get; private set; } = -1;

    public long HintsSent { get; private set; }

    /// <summary>
    /// Fix the starting position before the server accepts requests (hosted services start before Kestrel),
    /// so no event committed after startup can fall between "frontier" and "first dispatch".
    /// </summary>
    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();
            Position = await EventStore.GetFrontierAsync(db, cancellationToken);
            logger.LogInformation("Event dispatcher starting at frontier {Position}", Position);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // DB not reachable yet: the loop initialises lazily; nodes catch up on connect regardless.
            logger.LogWarning("Event dispatcher could not read the frontier at startup: {Reason}", ex.Message);
        }

        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                // DB down or hub send failure: hints are advisory, keep going.
                logger.LogWarning(ex, "Event dispatch failed at position {Position}; retrying", Position);
            }

            try
            {
                await signal.WaitAsync(PollInterval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task DispatchOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<HubDbContext>();

        if (Position < 0)
        {
            Position = await EventStore.GetFrontierAsync(db, ct);
            logger.LogInformation("Event dispatcher starting at frontier {Position}", Position);
            return;
        }

        while (true)
        {
            var batch = await db.Events.AsNoTracking()
                .Where(e => e.Seq > Position)
                .OrderBy(e => e.Seq)
                .Take(BatchSize)
                .Select(e => new { e.Seq, e.Type, e.WorkspaceId, e.TargetAgentId, e.WorkItemKey })
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                return;
            }

            var workspaceIds = batch.Select(b => b.WorkspaceId).Distinct().ToList();
            var slugs = await db.Workspaces.AsNoTracking().Where(w => workspaceIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, w => w.Slug, ct);
            var audience = await db.NodeEnrollments.AsNoTracking()
                .Where(e => workspaceIds.Contains(e.RuntimeAgent!.WorkspaceId))
                .Select(e => new { e.NodeId, e.RuntimeAgentId, e.RuntimeAgent!.AgentId, e.RuntimeAgent.WorkspaceId })
                .ToListAsync(ct);

            foreach (var evt in batch)
            {
                if (evt.TargetAgentId is { } target)
                {
                    foreach (var host in audience.Where(a => a.RuntimeAgentId == target))
                    {
                        await hub.Clients.Group(NodesHub.GroupFor(host.NodeId))
                            .InboxChanged(new InboxChangedHint(slugs[evt.WorkspaceId], host.AgentId, evt.Seq));
                        HintsSent++;
                    }
                }
                else if (evt.Type == EventTypes.WorkspaceContextChanged)
                {
                    // Jira/scratchpad context changed (ADR-0005): every node in the workspace refetches.
                    foreach (var nodeId in audience.Where(a => a.WorkspaceId == evt.WorkspaceId).Select(a => a.NodeId).Distinct())
                    {
                        await hub.Clients.Group(NodesHub.GroupFor(nodeId)).NodeConfigChanged(new NodeConfigChangedHint(evt.Seq));
                        HintsSent++;
                    }
                }
                else if (evt.WorkItemKey is not null)
                {
                    foreach (var nodeId in audience.Where(a => a.WorkspaceId == evt.WorkspaceId).Select(a => a.NodeId).Distinct())
                    {
                        await hub.Clients.Group(NodesHub.GroupFor(nodeId))
                            .ClaimChanged(new ClaimChangedHint(slugs[evt.WorkspaceId], evt.WorkItemKey, evt.Seq));
                        HintsSent++;
                    }
                }

                Position = evt.Seq;
            }

            logger.LogDebug("Dispatched hints up to {Position}", Position);
        }
    }
}
