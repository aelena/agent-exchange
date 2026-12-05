using System.Text.Json.Nodes;
using AgentExchange.BridgeTests.Infrastructure;
using AgentExchange.Contracts;
using static AgentExchange.BridgeTests.Infrastructure.Executables;

namespace AgentExchange.BridgeTests;

public sealed class SimulatorTests : IAsyncLifetime
{
    private readonly GrantDir _grant = new();
    private StubNode _node = null!;

    public async ValueTask InitializeAsync()
    {
        _node = await StubNode.StartAsync();
        var now = DateTimeOffset.UtcNow;
        _node.InboxMessages =
        [
            new MessageDto(Guid.NewGuid(), Guid.NewGuid(), StubNode.Workspace, "Unrelated", "noise", MessageTypes.Information,
                "demo/claude-c", Guid.NewGuid(), "demo-node-c", [StubNode.AgentId], null, null, now, []),
            new MessageDto(Guid.NewGuid(), Guid.NewGuid(), StubNode.Workspace, "DEMO-142 API contract", "Are scores normalized 0..1?",
                MessageTypes.Question, "demo/claude-b", Guid.NewGuid(), "demo-node-b", [StubNode.AgentId], "DEMO-142", null, now, []),
        ];
        _node.On("POST", "/local/v1/work-items/DEMO-142/claims", _ => StubNode.Problem(409, ErrorCodes.ClaimConflict, "DEMO-142 is held by demo/claude-b."));
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        _grant.Dispose();
    }

    private string[] SimArgs(params string[] extra) =>
        ["--bridge", BridgeDll, "--node-url", _node.Url.ToString(), "--grant-file", _grant.GrantFile, .. extra];

    private static JsonObject[] Parse(ProcessResult result) => result.StdoutLines.Select(l => JsonNode.Parse(l)!.AsObject()).ToArray();

    [Fact]
    public async Task Script_with_matching_wait_inbox_and_expected_errors_succeeds_with_one_line_per_command()
    {
        var script = _grant.Write("ok.jsonl", """
            {"id":"1","tool":"agent_whoami"}
            {"id":"2","tool":"message_send","args":{"to":["demo/claude-b"],"subject":"DEMO-142 API contract","body":"…","type":"question","work_item":"DEMO-142","client_message_id":"q-1"}}

            {"id":"3","cmd":"wait_inbox","args":{"subject":"DEMO-142 API contract","from":"demo/claude-b","body_contains":"normalized","timeout_seconds":10}}
            {"id":"4","tool":"work_claim","args":{"work_item":"DEMO-142"},"expect_error":"claim_conflict"}
            {"id":"5","cmd":"wait_inbox","args":{"subject":"never sent","timeout_seconds":1,"poll_ms":200},"expect_error":"timeout"}
            {"id":"6","cmd":"list_tools"}
            {"id":"7","cmd":"exit"}
            {"id":"8","tool":"agent_whoami"}
            """);

        var result = await RunAsync(SimulatorDll, SimArgs("--script", script));

        Assert.True(result.ExitCode == 0, result.Stderr);
        var lines = Parse(result);
        Assert.Equal(new[] { "1", "2", "3", "4", "5", "6", "7" }, lines.Select(l => l["id"]!.GetValue<string>()).ToArray());

        Assert.Equal(StubNode.AgentId, lines[0]["result"]!["agentId"]!.GetValue<string>());
        Assert.True(lines[1]["ok"]!.GetValue<bool>());
        Assert.NotNull(lines[1]["result"]!["messageId"]);
        Assert.Equal("q-1", _node.RequestsTo("POST", LocalRoutes.Messages).Single().Header(AexHeaders.IdempotencyKey));

        var match = lines[2]["result"]!["match"]!;
        Assert.Equal("DEMO-142 API contract", match["subject"]!.GetValue<string>());
        Assert.Equal("demo/claude-b", match["fromAgentId"]!.GetValue<string>());
        Assert.NotNull(lines[2]["result"]!["notice"]);

        Assert.False(lines[3]["ok"]!.GetValue<bool>());
        Assert.Equal("claim_conflict", lines[3]["error"]!["code"]!.GetValue<string>());
        Assert.Equal(409, lines[3]["error"]!["status"]!.GetValue<int>());
        Assert.Equal("timeout", lines[4]["error"]!["code"]!.GetValue<string>());
        Assert.Equal(23, lines[5]["result"]!["tools"]!.AsArray().Count);
        Assert.True(lines[6]["ok"]!.GetValue<bool>());

        // Fetching the inbox never marks read/ack, and the bridge ended its session on exit.
        Assert.DoesNotContain(_node.Requests, r => r.Path.EndsWith("/read", StringComparison.Ordinal) || r.Path.EndsWith("/ack", StringComparison.Ordinal));
        await _node.WaitForAsync("POST", LocalRoutes.SessionEnd, TimeSpan.FromSeconds(15));
    }

    [Fact]
    public async Task Script_stops_with_exit_code_1_on_the_first_unexpected_error()
    {
        var script = _grant.Write("fail.jsonl", """
            {"id":"1","tool":"agent_whoami"}
            {"id":"2","tool":"work_claim","args":{"work_item":"DEMO-142"}}
            {"id":"3","tool":"agent_whoami"}
            """);

        var result = await RunAsync(SimulatorDll, SimArgs("--script", script));

        Assert.Equal(1, result.ExitCode);
        var lines = Parse(result);
        Assert.Equal(2, lines.Length);
        Assert.Equal("claim_conflict", lines[1]["error"]!["code"]!.GetValue<string>());
        Assert.Contains("line 2", result.Stderr, StringComparison.Ordinal);
        Assert.Single(_node.RequestsTo("GET", LocalRoutes.WhoAmI));
    }

    [Theory]
    [InlineData("""{"id":"1","tool":"agent_whoami","expect_error":"claim_conflict"}""")]
    [InlineData("""{"id":"1","tool":"work_claim","args":{"work_item":"DEMO-142"},"expect_error":"stale_fencing_token"}""")]
    [InlineData("""{"id":"1","cmd":"wait_inbox","args":{"subject":"never sent","timeout_seconds":0.5,"poll_ms":100}}""")]
    [InlineData("""not json""")]
    public async Task Script_fails_when_an_expectation_does_not_match(string command)
    {
        var script = _grant.Write("mismatch.jsonl", command + "\n");

        var result = await RunAsync(SimulatorDll, SimArgs("--script", script));

        Assert.Equal(1, result.ExitCode);
        Assert.Single(result.StdoutLines);
    }

    [Fact]
    public async Task Interactive_mode_answers_every_line_and_keeps_going_after_errors()
    {
        const string input = """
            {"id":1,"cmd":"list_tools"}
            {broken
            {"id":"x","cmd":"dance"}
            {"id":"t","tool":"no_such_tool"}
            {"id":"c","tool":"work_claim","args":{"work_item":"DEMO-142"}}
            {"id":"w","tool":"agent_whoami"}
            """;

        var result = await RunAsync(SimulatorDll, SimArgs(), stdin: input);

        Assert.True(result.ExitCode == 0, result.Stderr);
        var lines = Parse(result);
        Assert.Equal(6, lines.Length);
        Assert.Equal(1, lines[0]["id"]!.GetValue<int>());
        Assert.Equal("bad_command", lines[1]["error"]!["code"]!.GetValue<string>());
        Assert.Null(lines[1]["id"]);
        Assert.Equal("bad_command", lines[2]["error"]!["code"]!.GetValue<string>());
        Assert.False(lines[3]["ok"]!.GetValue<bool>());
        Assert.Equal("claim_conflict", lines[4]["error"]!["code"]!.GetValue<string>());
        Assert.True(lines[5]["ok"]!.GetValue<bool>());
    }

    [Fact]
    public async Task Bridge_start_failure_exits_non_zero()
    {
        _node.On("POST", LocalRoutes.Sessions, _ => StubNode.Problem(401, ErrorCodes.GrantInvalid, "Unknown or revoked grant."));

        var result = await RunAsync(SimulatorDll, SimArgs(), stdin: """{"id":"1","tool":"agent_whoami"}""" + "\n");

        Assert.Equal(3, result.ExitCode);
        Assert.Empty(result.StdoutLines);
        Assert.Contains("grant_invalid", result.Stderr, StringComparison.Ordinal);
    }
}
