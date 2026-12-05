using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runtime;

/// <summary>Tunables for local sessions (injectable so tests can shrink or fake time).</summary>
public sealed class LocalSessionOptions
{
    /// <summary>A local session with no authenticated request for this long is dropped (PROTOCOL §6.1: 120 s).</summary>
    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(120);

    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>One bridge's session: the Hub delegation it may use and nothing else.</summary>
public sealed class LocalSession(
    Guid sessionId,
    string workspace,
    string agentId,
    string nodeId,
    string delegation,
    string grantId,
    DateTimeOffset startedAt,
    int? processId,
    string? runtimeRef)
{
    private long _lastSeenUtcTicks = startedAt.UtcTicks;

    public Guid SessionId { get; } = sessionId;

    public string Workspace { get; } = workspace;

    public string AgentId { get; } = agentId;

    public string NodeId { get; } = nodeId;

    /// <summary>Hub delegation for this session only; never leaves the Node except towards the Hub.</summary>
    public string Delegation { get; } = delegation;

    public string GrantId { get; } = grantId;

    public DateTimeOffset StartedAt { get; } = startedAt;

    public int? ProcessId { get; } = processId;

    public string? RuntimeRef { get; } = runtimeRef;

    public DateTimeOffset LastSeenAt => new(Interlocked.Read(ref _lastSeenUtcTicks), TimeSpan.Zero);

    public void Touch(DateTimeOffset now) => Interlocked.Exchange(ref _lastSeenUtcTicks, now.UtcTicks);

    public LocalSessionInfo ToInfo() => new(SessionId, Workspace, AgentId, StartedAt, LastSeenAt, ProcessId);
}

/// <summary>
/// In-memory map of local tokens (<c>aexl_…</c>, kept only as SHA-256 hashes) to sessions. Nothing is
/// persisted: when the Node restarts every local token is invalid (ADR-0002 §5).
/// </summary>
public sealed class LocalSessionManager(TimeProvider clock, LocalSessionOptions options)
{
    private readonly ConcurrentDictionary<string, LocalSession> _byTokenHash = new(StringComparer.Ordinal);

    public int Count => _byTokenHash.Count;

    /// <summary>Registers a Hub session and returns the new local token (shown to the bridge once).</summary>
    public (string Token, LocalSession Session) Add(StartSessionResponse hub, string grantId, int? processId, string? runtimeRef)
    {
        var token = AexProtocol.LocalTokenPrefix + NodeStateStore.NewSecret();
        var session = new LocalSession(hub.SessionId, hub.Workspace, hub.AgentId, hub.NodeId, hub.DelegationToken,
            grantId, clock.GetUtcNow(), processId, runtimeRef);
        _byTokenHash[Hash(token)] = session;
        return (token, session);
    }

    /// <summary>Resolves a token to its session and records activity; null when unknown, dropped or ended.</summary>
    public LocalSession? Authenticate(string? token)
    {
        if (string.IsNullOrEmpty(token) || !token.StartsWith(AexProtocol.LocalTokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        if (!_byTokenHash.TryGetValue(Hash(token), out var session))
        {
            return null;
        }

        session.Touch(clock.GetUtcNow());
        return session;
    }

    public LocalSession? Remove(string token) => _byTokenHash.TryRemove(Hash(token), out var session) ? session : null;

    /// <summary>Drops sessions idle for longer than <see cref="LocalSessionOptions.IdleTimeout"/>.</summary>
    public IReadOnlyList<LocalSession> RemoveIdle()
    {
        var cutoff = clock.GetUtcNow() - options.IdleTimeout;
        var removed = new List<LocalSession>();
        foreach (var (key, session) in _byTokenHash)
        {
            if (session.LastSeenAt < cutoff && _byTokenHash.TryRemove(new KeyValuePair<string, LocalSession>(key, session)))
            {
                removed.Add(session);
            }
        }

        return removed;
    }

    /// <summary>The most recently active live session of an agent (used by its hooks to read on its behalf).</summary>
    public LocalSession? LatestFor(string workspace, string agentId) =>
        _byTokenHash.Values
            .Where(s => s.Workspace == workspace && s.AgentId == agentId)
            .OrderByDescending(s => s.LastSeenAt)
            .FirstOrDefault();

    public IReadOnlyList<LocalSessionInfo> Snapshot() =>
        [.. _byTokenHash.Values.OrderBy(s => s.StartedAt).Select(s => s.ToInfo())];

    private static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

/// <summary>Periodically drops idle local sessions and ends their Hub sessions (best effort).</summary>
public sealed class LocalSessionSweeper(
    LocalSessionManager sessions,
    HubClient hub,
    LocalSessionOptions options,
    TimeProvider clock,
    ILogger<LocalSessionSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(options.SweepInterval, clock, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            foreach (var session in sessions.RemoveIdle())
            {
                logger.LogInformation("Dropped idle local session {SessionId} ({AgentId}) after {Timeout}",
                    session.SessionId, session.AgentId, options.IdleTimeout);
                try
                {
                    await hub.EndSessionAsync(session.SessionId, session.Delegation, stoppingToken);
                }
                catch (HubException ex)
                {
                    // The Hub lease expires on its own; this only makes presence accurate sooner.
                    logger.LogDebug("Ending idle Hub session {SessionId} failed ({Code})", session.SessionId, ex.Code);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }
}
