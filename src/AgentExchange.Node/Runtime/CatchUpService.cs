using AgentExchange.Contracts;

namespace AgentExchange.Node.Runtime;

/// <summary>
/// Replays the Hub's durable event feed strictly after the persisted cursor (ADR-0003). Requests are
/// coalesced: one catch-up runs at a time and at most one more is queued, however many hints arrive.
/// Processing is idempotent, and the cursor is persisted only after a page was applied.
/// </summary>
public sealed class CatchUpService(
    HubClient hub,
    NodeStateStore state,
    NodeStatusTracker status,
    NodeConfig config,
    ILogger<CatchUpService> logger) : BackgroundService
{
    private const int PageSize = 200;
    private readonly SemaphoreSlim _requested = new(0, 1);

    /// <summary>Raised after each applied event (used by tests and the local inbox-hint view).</summary>
    public event Action<EventRecordDto>? EventApplied;

    public void Request(string reason)
    {
        logger.LogDebug("Catch-up requested: {Reason}", reason);
        try
        {
            if (_requested.CurrentCount == 0)
            {
                _requested.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Already queued.
        }
    }

    public override void Dispose()
    {
        _requested.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        status.SetCursor(state.ReadCursor(), 0);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await _requested.WaitAsync(stoppingToken);
                await RunOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (HubException ex)
            {
                logger.LogWarning("Catch-up failed ({Code}): {Detail}; will retry on next connect/hint", ex.Code, ex.Message);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Catch-up failed unexpectedly");
            }
        }
    }

    public async Task RunOnceAsync(CancellationToken ct)
    {
        var cursor = state.ReadCursor();
        var applied = 0;
        while (true)
        {
            var page = await hub.EventsAsync(cursor, PageSize, ct);
            foreach (var evt in page.Events)
            {
                Apply(evt);
            }

            if (page.NextCursor > cursor)
            {
                // Checkpoint only after the whole page was applied.
                state.WriteCursor(config.NodeId, page.NextCursor);
                cursor = page.NextCursor;
            }

            applied += page.Events.Count;
            status.SetCursor(cursor, page.Events.Count);
            if (!page.HasMore)
            {
                break;
            }
        }

        if (applied > 0)
        {
            logger.LogInformation("Caught up to event cursor {Cursor} ({Applied} events applied)", cursor, applied);
        }
    }

    private void Apply(EventRecordDto evt)
    {
        // The Node keeps no mailbox: an event only marks that an agent's inbox may have changed.
        if (evt.AgentId is not null && evt.Type == EventTypes.MessageDelivered)
        {
            status.MarkInboxChanged(evt.Workspace, evt.AgentId);
        }

        // Unattended runs (ADR-0009): a human's Stop reaches the runner through pending.
        if (evt.AgentId is not null && evt.RefId is { } runId)
        {
            if (evt.Type == EventTypes.RunStopRequested)
            {
                status.RequestStop(evt.Workspace, evt.AgentId, runId);
                logger.LogInformation("Stop requested for run {RunId} of {AgentId}", runId, evt.AgentId);
            }
            else if (evt.Type == EventTypes.RunStopped)
            {
                status.ClearStop(evt.Workspace, evt.AgentId, runId);
            }
        }

        logger.LogDebug("Applied event {Seq} {Type} agent={AgentId} workItem={WorkItem}", evt.Seq, evt.Type, evt.AgentId, evt.WorkItemKey);
        EventApplied?.Invoke(evt);
    }
}
