using System.Collections.Concurrent;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runtime;

/// <summary>Thread-safe live state of this Node for diagnostics (spec §4 lifecycle).</summary>
public sealed class NodeStatusTracker(TimeProvider clock)
{
    private readonly ConcurrentDictionary<string, int> _pendingInboxHints = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, MailSignal> _mail = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Guid> _stops = new(StringComparer.Ordinal);
    private int _reconnectAttempts;
    private long _hintsReceived;
    private long _eventsApplied;

    public string State { get; private set; } = NodeStates.Enrolled;

    public bool SignalRConnected { get; private set; }

    public long EventCursor { get; private set; }

    public DateTimeOffset? LastCatchUpAt { get; private set; }

    public DateTimeOffset? LastHubContactAt { get; private set; }

    public IReadOnlyList<AgentRef> HostedAgents { get; private set; } = [];

    public int ReconnectAttempts => Volatile.Read(ref _reconnectAttempts);

    public long HintsReceived => Interlocked.Read(ref _hintsReceived);

    public long EventsApplied => Interlocked.Read(ref _eventsApplied);

    public void SetState(string state) => State = state;

    public void SetSignalR(bool connected) => SignalRConnected = connected;

    public void SetHostedAgents(IReadOnlyList<AgentRef> agents) => HostedAgents = agents;

    public void IncrementReconnects() => Interlocked.Increment(ref _reconnectAttempts);

    public void ResetReconnects() => Volatile.Write(ref _reconnectAttempts, 0);

    public void RecordHint() => Interlocked.Increment(ref _hintsReceived);

    public void MarkHubContact() => LastHubContactAt = clock.GetUtcNow();

    public void MarkHubUnreachable()
    {
        if (State == NodeStates.Online)
        {
            State = NodeStates.Degraded;
        }
    }

    public void SetCursor(long cursor, int applied)
    {
        EventCursor = cursor;
        LastCatchUpAt = clock.GetUtcNow();
        Interlocked.Add(ref _eventsApplied, applied);
    }

    /// <summary>"Inbox may have changed" marker per agent; not a message count and never a read receipt.</summary>
    public void MarkInboxChanged(string workspace, string agentId)
    {
        _pendingInboxHints.AddOrUpdate(Key(workspace, agentId), 1, (_, n) => n + 1);
        var mail = _mail.GetOrAdd(Key(workspace, agentId), _ => new MailSignal());
        mail.Bump();
    }

    /// <summary>Monotonic count of "new mail" notifications for the agent since this Node started (never reset).</summary>
    public long MailVersion(string workspace, string agentId) =>
        _mail.TryGetValue(Key(workspace, agentId), out var mail) ? mail.Version : 0;

    /// <summary>
    /// Waits until <see cref="MailVersion"/> exceeds <paramref name="since"/> or the timeout elapses. Returns true when
    /// new mail was signalled. Woken by the Node's SignalR hint → catch-up path, so it reacts within ~a second.
    /// </summary>
    public async Task<bool> WaitForMailAsync(string workspace, string agentId, long since, TimeSpan timeout, CancellationToken ct)
    {
        var mail = _mail.GetOrAdd(Key(workspace, agentId), _ => new MailSignal());
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(timeout);
        while (mail.Version <= since)
        {
            try
            {
                await mail.NextAsync(since).WaitAsync(timer.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return mail.Version > since;
            }
        }

        return true;
    }

    /// <summary>
    /// A human pressed Stop on the agent's unattended run (ADR-0009): remembered until the run reports it stopped, and it
    /// wakes a waiting <c>pending</c> request so the runner hears of it within about a second.
    /// </summary>
    public void RequestStop(string workspace, string agentId, Guid runId)
    {
        _stops[Key(workspace, agentId)] = runId;
        _mail.GetOrAdd(Key(workspace, agentId), _ => new MailSignal()).Bump();
    }

    /// <summary>The run whose Stop was requested, if any.</summary>
    public Guid? StopRequested(string workspace, string agentId) =>
        _stops.TryGetValue(Key(workspace, agentId), out var runId) ? runId : null;

    /// <summary>The run stopped: forget its Stop (a later run of the same agent starts clean).</summary>
    public void ClearStop(string workspace, string agentId, Guid runId) =>
        _stops.TryRemove(new KeyValuePair<string, Guid>(Key(workspace, agentId), runId));

    public int PendingInboxHints(string workspace, string agentId) =>
        _pendingInboxHints.TryGetValue(Key(workspace, agentId), out var n) ? n : 0;

    /// <summary>Cleared when the agent actually fetched its inbox.</summary>
    public void ClearInboxHints(string workspace, string agentId) => _pendingInboxHints.TryRemove(Key(workspace, agentId), out _);

    private static string Key(string workspace, string agentId) => workspace + "\u0001" + agentId;

    /// <summary>Version counter plus a completion source that is replaced on every bump (wakes all waiters).</summary>
    private sealed class MailSignal
    {
        private readonly Lock _lock = new();
        private TaskCompletionSource _next = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _version;

        public long Version => Interlocked.Read(ref _version);

        public void Bump()
        {
            TaskCompletionSource fired;
            lock (_lock)
            {
                Interlocked.Increment(ref _version);
                fired = _next;
                _next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            }

            fired.TrySetResult();
        }

        public Task NextAsync(long since)
        {
            lock (_lock)
            {
                return Version > since ? Task.CompletedTask : _next.Task;
            }
        }
    }
}
