using AgentExchange.Node.Runtime;

namespace AgentExchange.UnitTests;

public sealed class NodeConfigTests
{
    private static NodeConfig Valid() => new()
    {
        NodeId = "demo-node-a",
        HubUrl = "http://127.0.0.1:7000",
        ListenUrl = "http://127.0.0.1:7101",
        StateDir = ".local/node-a",
    };

    [Fact]
    public void Loopback_demo_config_is_valid() => Valid().Validate();

    [Theory]
    [InlineData("http://0.0.0.0:7101")]
    [InlineData("http://192.168.1.10:7101")]
    [InlineData("http://localhost:7101")]
    [InlineData("https://127.0.0.1:7101")]
    public void Local_api_must_bind_a_loopback_ip_over_http(string listenUrl) =>
        Assert.Throws<ConfigException>(() => (Valid() with { ListenUrl = listenUrl }).Validate());

    [Fact]
    public void Ipv6_loopback_is_accepted() => (Valid() with { ListenUrl = "http://[::1]:7101" }).Validate();

    [Fact]
    public void Plain_http_to_remote_hub_requires_explicit_overlay_opt_in()
    {
        var remote = Valid() with { HubUrl = "http://100.64.0.7:7000" };

        Assert.Throws<ConfigException>(remote.Validate);
        (remote with { AllowInsecureHttp = true }).Validate();
        (Valid() with { HubUrl = "https://hub.example.net" }).Validate();
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("-leading")]
    [InlineData("a/b")]
    public void Node_ids_are_restricted(string nodeId) =>
        Assert.Throws<ConfigException>(() => (Valid() with { NodeId = nodeId }).Validate());
}

public sealed class BackoffTests
{
    [Theory]
    [InlineData(1, 500)]
    [InlineData(2, 1000)]
    [InlineData(4, 4000)]
    [InlineData(10, 30000)]
    [InlineData(1000, 30000)]
    public void Delay_is_jittered_below_the_exponential_cap(int attempt, int capMs)
    {
        var random = new Random(42);
        for (var i = 0; i < 100; i++)
        {
            var delay = Backoff.Delay(attempt, random);
            Assert.InRange(delay.TotalMilliseconds, 100, capMs);
        }
    }
}

public sealed class NodeStateStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "aex-state-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Cursor_defaults_to_zero_and_round_trips()
    {
        var store = new NodeStateStore(_dir);

        Assert.Equal(0, store.ReadCursor());
        store.WriteCursor("node-x", 42);
        Assert.Equal(42, new NodeStateStore(_dir).ReadCursor());
        Assert.Empty(Directory.GetFiles(_dir, "*.tmp-*"));
    }

    [Fact]
    public void Admin_token_is_stable_once_created()
    {
        var store = new NodeStateStore(_dir);

        var first = store.GetOrCreateAdminToken();
        Assert.StartsWith("aexa_", first, StringComparison.Ordinal);
        Assert.Equal(first, store.GetOrCreateAdminToken());
    }

    [Fact]
    public void Missing_node_token_explains_how_to_enroll()
    {
        var ex = Assert.Throws<ConfigException>(() => new NodeStateStore(_dir).ReadNodeToken());
        Assert.Contains("aex admin seed", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Secrets_are_owner_only_on_unix()
    {
        var store = new NodeStateStore(_dir);
        store.WriteNodeToken("aexn_x.y");

        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.NodeTokenPath));
        }

        Assert.Equal("aexn_x.y", store.ReadNodeToken());
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
        {
            Directory.Delete(_dir, recursive: true);
        }
    }
}
