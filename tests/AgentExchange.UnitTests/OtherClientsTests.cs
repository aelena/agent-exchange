using AgentExchange.Node.Cli;

namespace AgentExchange.UnitTests;

public sealed class OtherClientsTests
{
    private static readonly (string, IReadOnlyList<string>) Launcher = ("dotnet", [@"C:\My Projects\aex-mcp.dll"]);

    [Fact]
    public void Toml_block_names_the_server_and_escapes_windows_paths()
    {
        var grant = Path.Combine(Path.GetTempPath(), "grants", "a.grant"); // absolute on every OS (CI runs on Linux)
        var toml = OtherClients.BuildToml(Launcher, "http://127.0.0.1:7131", grant);

        Assert.Contains("[mcp_servers.agent-exchange]", toml, StringComparison.Ordinal);
        Assert.Contains("command = \"dotnet\"", toml, StringComparison.Ordinal);
        Assert.Contains(@"""C:\\My Projects\\aex-mcp.dll"", ""--node-url"", ""http://127.0.0.1:7131"", ""--grant-file"", " + OtherClients.TomlString(grant),
            toml, StringComparison.Ordinal);
        Assert.StartsWith(OtherClients.BeginMarker, toml, StringComparison.Ordinal);
        Assert.EndsWith(OtherClients.EndMarker + Environment.NewLine, toml, StringComparison.Ordinal);
    }

    [Fact]
    public void Merge_appends_once_and_then_replaces_only_our_block()
    {
        const string user = "model = \"gpt-5-codex\"\n\n[mcp_servers.other]\ncommand = \"x\"\n";
        var first = OtherClients.Merge(user, OtherClients.BuildToml(Launcher, "http://127.0.0.1:7131", "a.grant"));
        var second = OtherClients.Merge(first, OtherClients.BuildToml(Launcher, "http://127.0.0.1:7999", "b.grant"));

        Assert.StartsWith(user, second, StringComparison.Ordinal);
        Assert.Contains("[mcp_servers.other]", second, StringComparison.Ordinal);
        Assert.Single(second.Split(OtherClients.BeginMarker)[1..]);
        Assert.Contains("7999", second, StringComparison.Ordinal);
        Assert.DoesNotContain("7131", second, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("plain", "\"plain\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("tab\there", "\"tab\\u0009here\"")]
    public void Toml_strings_are_escaped(string value, string expected) => Assert.Equal(expected, OtherClients.TomlString(value));
}
