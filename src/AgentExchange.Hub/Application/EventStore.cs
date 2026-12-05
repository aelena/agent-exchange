using AgentExchange.Contracts;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Gap-free durable event feed (ADR-0003). Appends must run inside the caller's transaction; the advisory
/// lock taken by <see cref="LockForAppendAsync"/> is held until that transaction ends, so sequence numbers
/// become visible in order and a reader's frontier never jumps over a later-committing lower seq.
/// </summary>
public sealed class EventStore(TimeProvider clock, EventSignal signal)
{
    /// <summary>Arbitrary constant key for <c>pg_advisory_xact_lock</c>; "AEXEVENT" in ASCII.</summary>
    public const long AppendLockKey = 0x4145_5845_5645_4E54;

    /// <summary>
    /// Serialise event appends. Call once per transaction, before any <see cref="AppendAsync"/>, and before
    /// taking other row locks that concurrent appenders may also take (lock ordering avoids deadlocks).
    /// </summary>
    public static async Task LockForAppendAsync(HubDbContext db, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Event appends require an explicit transaction.");
        }

        await db.Database.ExecuteSqlRawAsync("SELECT pg_advisory_xact_lock({0})", [AppendLockKey], ct);
    }

    public async Task<EventRecord> AppendAsync(
        HubDbContext db,
        Guid workspaceId,
        string type,
        Guid? targetAgentId = null,
        string? workItemKey = null,
        Guid? refId = null,
        CancellationToken ct = default)
    {
        var seq = await db.Database
            .SqlQueryRaw<long>($"SELECT nextval('{HubDbContext.EventSequence}') AS \"Value\"")
            .SingleAsync(ct);

        var record = new EventRecord
        {
            Seq = seq,
            WorkspaceId = workspaceId,
            Type = type,
            TargetAgentId = targetAgentId,
            WorkItemKey = workItemKey,
            RefId = refId,
            CreatedAt = clock.GetUtcNow(),
        };
        db.Events.Add(record);
        return record;
    }

    /// <summary>Wake the hint dispatcher after the caller's transaction committed.</summary>
    public void NotifyCommitted() => signal.Signal();

    /// <summary>Highest committed seq visible to the current snapshot (0 when empty).</summary>
    public static async Task<long> GetFrontierAsync(HubDbContext db, CancellationToken ct) =>
        await db.Events.MaxAsync(e => (long?)e.Seq, ct) ?? 0;

    /// <summary>
    /// One ordered page of events visible to <paramref name="nodeId"/> strictly after <paramref name="after"/>.
    /// Runs in a single repeatable-read snapshot so the frontier and the page agree.
    /// </summary>
    public static async Task<EventPage> ReadPageAsync(HubDbContext db, string nodeId, long after, int limit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);

        // The audience of a node is small (its enrolled agents); load it once.
        var hosted = await db.NodeEnrollments.AsNoTracking()
            .Where(e => e.NodeId == nodeId)
            .Select(e => new { e.RuntimeAgentId, e.RuntimeAgent!.AgentId, e.RuntimeAgent.WorkspaceId })
            .ToListAsync(ct);
        var agentIds = hosted.Select(h => h.RuntimeAgentId).ToList();
        var workspaceIds = hosted.Select(h => h.WorkspaceId).Distinct().ToList();
        var agentNames = hosted.ToDictionary(h => h.RuntimeAgentId, h => h.AgentId);
        var workspaceSlugs = await db.Workspaces.AsNoTracking()
            .Where(w => workspaceIds.Contains(w.Id))
            .ToDictionaryAsync(w => w.Id, w => w.Slug, ct);

        // Scan window: the next `limit` events of any audience, so the cursor advances past events meant
        // for other nodes without an unbounded scan. Every event in the window is committed and, by the
        // append lock, no lower seq can still become visible.
        var window = await db.Events.AsNoTracking()
            .Where(e => e.Seq > after)
            .OrderBy(e => e.Seq)
            .Take(limit)
            .ToListAsync(ct);
        await tx.CommitAsync(ct);

        if (window.Count == 0)
        {
            return new EventPage([], after, HasMore: false);
        }

        var visible = window
            .Where(e => e.TargetAgentId is { } target
                ? agentIds.Contains(target)
                : workspaceIds.Contains(e.WorkspaceId))
            .Select(e => new EventRecordDto(
                e.Seq,
                workspaceSlugs[e.WorkspaceId],
                e.Type,
                e.TargetAgentId is { } t ? agentNames[t] : null,
                e.WorkItemKey,
                e.RefId,
                e.CreatedAt))
            .ToList();

        return new EventPage(visible, window[^1].Seq, HasMore: window.Count == limit);
    }
}

/// <summary>
/// Coalescing wake-up signal from the write path to the hint dispatcher (<see cref="WaitAsync"/>, a single
/// consumer), plus a broadcast (<see cref="Changed"/>) that any number of readers such as the chat-room SSE
/// streams can await without stealing the dispatcher's wake-up.
/// </summary>
public sealed class EventSignal : IDisposable
{
    private readonly SemaphoreSlim _semaphore = new(0, 1);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Completes at the next <see cref="Signal"/>. Capture it <b>before</b> reading, then await it.</summary>
    public Task Changed => Volatile.Read(ref _changed).Task;

    public void Signal()
    {
        Interlocked.Exchange(ref _changed, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        try
        {
            if (_semaphore.CurrentCount == 0)
            {
                _semaphore.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // Already signalled; coalesce.
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _semaphore.WaitAsync(timeout, ct);

    public void Dispose() => _semaphore.Dispose();
}
