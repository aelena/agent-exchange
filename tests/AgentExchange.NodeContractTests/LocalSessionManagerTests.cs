using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;
using Microsoft.Extensions.Time.Testing;

namespace AgentExchange.NodeContractTests;

public sealed class LocalSessionManagerTests
{
    private static StartSessionResponse Hub(string agent) =>
        new(Guid.CreateVersion7(), "ws", agent, "node-t", "aexd_" + Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow);

    [Fact]
    public void Tokens_resolve_only_to_their_own_session()
    {
        var manager = new LocalSessionManager(new FakeTimeProvider(), new LocalSessionOptions());
        var (tokenA, a) = manager.Add(Hub("a"), "g1", 1, null);
        var (tokenB, b) = manager.Add(Hub("b"), "g1", 2, null);

        Assert.StartsWith(AexProtocol.LocalTokenPrefix, tokenA, StringComparison.Ordinal);
        Assert.Same(a, manager.Authenticate(tokenA));
        Assert.Same(b, manager.Authenticate(tokenB));
        Assert.NotEqual(a.Delegation, b.Delegation);
        Assert.Null(manager.Authenticate(null));
        Assert.Null(manager.Authenticate(tokenA + "x"));
        Assert.Null(manager.Authenticate(tokenA.Replace(AexProtocol.LocalTokenPrefix, "aexg_", StringComparison.Ordinal)));

        Assert.Same(a, manager.Remove(tokenA));
        Assert.Null(manager.Authenticate(tokenA));
        Assert.Same(b, manager.Authenticate(tokenB));
    }

    [Fact]
    public void Activity_keeps_a_session_alive_and_silence_drops_it()
    {
        var clock = new FakeTimeProvider();
        var manager = new LocalSessionManager(clock, new LocalSessionOptions { IdleTimeout = TimeSpan.FromSeconds(120) });
        var (quiet, _) = manager.Add(Hub("a"), "g", null, null);
        var (chatty, _) = manager.Add(Hub("b"), "g", null, null);

        clock.Advance(TimeSpan.FromSeconds(119));
        manager.Authenticate(chatty);
        Assert.Empty(manager.RemoveIdle());

        clock.Advance(TimeSpan.FromSeconds(2));
        var dropped = Assert.Single(manager.RemoveIdle());
        Assert.Equal("a", dropped.AgentId);
        Assert.Null(manager.Authenticate(quiet));
        Assert.NotNull(manager.Authenticate(chatty));
        Assert.Single(manager.Snapshot());
    }
}
