using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.BridgeTests.Infrastructure;
using AgentExchange.Contracts;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using static AgentExchange.BridgeTests.Infrastructure.Executables;

namespace AgentExchange.BridgeTests;

public sealed class BridgeTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private readonly GrantDir _grant = new();
    private StubNode _node = null!;

    public async ValueTask InitializeAsync() => _node = await StubNode.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        _grant.Dispose();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static async Task<(bool IsError, JsonNode Json)> Call(McpClient client, string tool, Dictionary<string, object?>? args = null)
    {
        var result = await client.CallToolAsync(tool, args ?? [], cancellationToken: Ct);
        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        return (result.IsError == true, JsonNode.Parse(text)!);
    }

    [Fact]
    public async Task Tools_list_exposes_exactly_the_protocol_tools()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);

        var tools = await bridge.Client.ListToolsAsync(cancellationToken: Ct);

        var expected = typeof(McpToolNames).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!).Order().ToArray();
        Assert.Equal(23, expected.Length);
        Assert.Equal(expected, tools.Select(t => t.Name).Order().ToArray());

        var send = tools.Single(t => t.Name == McpToolNames.MessageSend).JsonSchema;
        Assert.Equal(
            new[] { "body", "client_message_id", "subject", "thread_id", "to", "type", "work_item" },
            send.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(new[] { "body", "subject", "to" }, send.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Order().ToArray());

        var claim = tools.Single(t => t.Name == McpToolNames.WorkClaim).JsonSchema;
        Assert.Equal(
            new[] { "idempotency_key", "scope", "ttl_seconds", "work_item" },
            claim.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray());

        var next = tools.Single(t => t.Name == McpToolNames.WorkNext).JsonSchema;
        Assert.Equal(new[] { "claim", "epic", "idempotency_key", "ttl_seconds" }, next.GetProperty("properties").EnumerateObject().Select(p => p.Name).Order().ToArray());
        var complete = tools.Single(t => t.Name == McpToolNames.WorkComplete).JsonSchema;
        Assert.Equal(new[] { "claim_id", "fencing_token", "summary", "work_item" }, complete.GetProperty("required").EnumerateArray().Select(e => e.GetString()).Order().ToArray());
    }

    [Fact]
    public async Task Work_model_tools_map_to_the_local_routes()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);
        var claimId = Guid.NewGuid().ToString();

        Assert.False((await Call(bridge.Client, McpToolNames.WorkNext, new() { ["epic"] = "DEMO-140", ["claim"] = true, ["idempotency_key"] = "n-1" })).IsError);
        Assert.False((await Call(bridge.Client, McpToolNames.WorkComplete, new()
        {
            ["work_item"] = "DEMO-142", ["claim_id"] = claimId, ["fencing_token"] = 3, ["summary"] = "done", ["evidence"] = new[] { "commit abc" },
        })).IsError);
        Assert.False((await Call(bridge.Client, McpToolNames.WorkList, new() { ["epic"] = "DEMO-140" })).IsError);
        Assert.False((await Call(bridge.Client, McpToolNames.WorkList, new() { ["state"] = "ready" })).IsError);
        var (_, log) = await Call(bridge.Client, McpToolNames.DecisionLog, new() { ["work_item"] = "DEMO-142", ["limit"] = 5 });
        var (badClaim, _) = await Call(bridge.Client, McpToolNames.WorkComplete, new() { ["work_item"] = "DEMO-142", ["claim_id"] = "nope", ["fencing_token"] = 3, ["summary"] = "x" });

        var next = _node.RequestsTo("POST", M4bRoutes.LocalWorkNext).Single();
        Assert.Equal("n-1", next.Header(AexHeaders.IdempotencyKey));
        Assert.Contains("\"epic\":\"DEMO-140\"", next.Body, StringComparison.Ordinal);
        Assert.Contains("\"claim\":true", next.Body, StringComparison.Ordinal);
        var complete = _node.RequestsTo("POST", "/local/v1/work-items/DEMO-142/complete").Single();
        Assert.Contains($"\"claimId\":\"{claimId}\"", complete.Body, StringComparison.Ordinal);
        Assert.Contains("\"fencingToken\":3", complete.Body, StringComparison.Ordinal);
        Assert.Contains("commit abc", complete.Body, StringComparison.Ordinal);
        Assert.Single(_node.RequestsTo("GET", "/local/v1/epics/DEMO-140"));
        Assert.Equal("?state=ready", _node.RequestsTo("GET", LocalRoutes.WorkItems).Single().Query);
        Assert.Equal("?workItem=DEMO-142&limit=5", _node.RequestsTo("GET", M4bRoutes.LocalDecisions).Single().Query);
        Assert.NotNull(log["decisions"]);
        Assert.True(badClaim); // validated in the bridge, never sent
    }

    [Fact]
    public async Task Scratchpad_update_maps_to_the_local_route_and_validates_ids_first()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);
        var decisionId = Guid.NewGuid().ToString();

        var (failed, json) = await Call(bridge.Client, McpToolNames.ScratchpadUpdate, new()
        {
            ["op"] = "resolve_question", ["text"] = "0..1", ["work_item"] = "DEMO-142", ["question"] = "DEMO-142: score range?",
            ["decision_message_id"] = decisionId, ["idempotency_key"] = "pad-1",
        });
        var (badId, _) = await Call(bridge.Client, McpToolNames.ScratchpadUpdate, new() { ["op"] = "add_note", ["text"] = "x", ["decision_message_id"] = "nope" });

        Assert.False(failed);
        Assert.Equal(ScratchpadChangeStatuses.Applied, json["change"]!["status"]!.GetValue<string>());
        var sent = _node.RequestsTo("POST", M4b2Routes.LocalScratchpadChanges).Single();
        Assert.Equal("pad-1", sent.Header(AexHeaders.IdempotencyKey));
        Assert.Contains("\"op\":\"resolve_question\"", sent.Body, StringComparison.Ordinal);
        Assert.Contains("\"question\":\"DEMO-142: score range?\"", sent.Body, StringComparison.Ordinal);
        Assert.Contains($"\"decisionMessageId\":\"{decisionId}\"", sent.Body, StringComparison.Ordinal);
        Assert.True(badId);
    }

    [Fact]
    public async Task Startup_exchanges_the_grant_file_contents_with_the_bridge_pid_and_runtime_ref()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant, "--runtime-ref", "terminal-a");

        var exchange = Assert.Single(_node.RequestsTo("POST", LocalRoutes.Sessions));
        var body = JsonNode.Parse(exchange.Body)!;
        Assert.Equal("aexg_test-grant-secret", body["grant"]!.GetValue<string>());
        Assert.Equal("terminal-a", body["runtimeRef"]!.GetValue<string>());
        Assert.Null(exchange.Header("Authorization"));

        var pid = body["processId"]!.GetValue<int>();
        Assert.NotEqual(Environment.ProcessId, pid);
        using var process = Process.GetProcessById(pid); // the bridge is alive while the client is connected
        Assert.Equal("dotnet", process.ProcessName);
    }

    [Fact]
    public async Task Every_tool_call_carries_the_local_bearer_token()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);
        var id = Guid.NewGuid().ToString();
        var calls = new (string Tool, Dictionary<string, object?> Args)[]
        {
            (McpToolNames.AgentWhoami, []),
            (McpToolNames.AgentList, []),
            (McpToolNames.MessageSend, new() { ["to"] = new[] { "demo/claude-b" }, ["subject"] = "s", ["body"] = "b" }),
            (McpToolNames.MessageInbox, []),
            (McpToolNames.MessageThread, new() { ["thread_id"] = id }),
            (McpToolNames.MessageReply, new() { ["thread_id"] = id, ["parent_message_id"] = id, ["body"] = "r" }),
            (McpToolNames.MessageMarkRead, new() { ["message_id"] = id }),
            (McpToolNames.MessageAck, new() { ["message_id"] = id }),
            (McpToolNames.MessageAck, new() { ["message_id"] = id, ["thumbs_up"] = true }),
            (McpToolNames.WorkList, []),
            (McpToolNames.WorkClaim, new() { ["work_item"] = "DEMO-142" }),
            (McpToolNames.WorkRenew, new() { ["claim_id"] = id, ["fencing_token"] = 7 }),
            (McpToolNames.WorkRelease, new() { ["claim_id"] = id, ["fencing_token"] = 7 }),
            (McpToolNames.WorkGetContext, new() { ["work_item"] = "DEMO-142" }),
            (McpToolNames.WorkspaceInfo, []),
            (McpToolNames.WorkspaceScratchpad, []),
        };

        foreach (var (tool, args) in calls)
        {
            var (isError, json) = await Call(bridge.Client, tool, args);
            Assert.False(isError, $"{tool}: {json}");
        }

        var agentCalls = _node.Requests.Where(r => r.Path != LocalRoutes.Sessions && r.Path != LocalRoutes.SessionHeartbeat).ToList();
        Assert.Equal(calls.Length, agentCalls.Count);
        Assert.All(agentCalls, r => Assert.Equal($"Bearer {_node.CurrentToken}", r.Header("Authorization")));
        Assert.Contains(agentCalls, r => r.Method == "POST" && r.Path == $"/local/v1/claims/{id}/release" && r.Body.Contains("\"fencingToken\":7", StringComparison.Ordinal));
        Assert.Contains(agentCalls, r => r.Method == "GET" && r.Path == "/local/v1/work-items/DEMO-142");
        Assert.Contains(agentCalls, r => r.Method == "POST" && r.Path == $"/local/v1/messages/{id}/reactions" && r.Body.Contains("\"emoji\":\"thumbs_up\"", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Message_send_maps_snake_case_arguments_and_passes_the_idempotency_key_through()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);
        var threadId = Guid.NewGuid();

        var (isError, json) = await Call(bridge.Client, McpToolNames.MessageSend, new()
        {
            ["to"] = new[] { "demo/claude-b" },
            ["subject"] = "DEMO-142 API contract",
            ["body"] = "Are scores normalized?",
            ["type"] = "question",
            ["work_item"] = "DEMO-142",
            ["thread_id"] = threadId.ToString(),
            ["client_message_id"] = "q-1",
        });

        Assert.False(isError, json.ToJsonString());
        Assert.NotNull(json["messageId"]);
        var sent = Assert.Single(_node.RequestsTo("POST", LocalRoutes.Messages));
        Assert.Equal("q-1", sent.Header(AexHeaders.IdempotencyKey));
        var body = JsonNode.Parse(sent.Body)!.AsObject();
        Assert.Equal(new[] { "body", "subject", "threadId", "to", "type", "workItemKey" }, body.Select(p => p.Key).Order().ToArray());
        Assert.Equal("demo/claude-b", body["to"]![0]!.GetValue<string>());
        Assert.Equal("DEMO-142 API contract", body["subject"]!.GetValue<string>());
        Assert.Equal("Are scores normalized?", body["body"]!.GetValue<string>());
        Assert.Equal("question", body["type"]!.GetValue<string>());
        Assert.Equal("DEMO-142", body["workItemKey"]!.GetValue<string>());
        Assert.Equal(threadId, body["threadId"]!.GetValue<Guid>());
    }

    [Fact]
    public async Task Message_send_generates_a_fresh_idempotency_key_when_none_is_given()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);
        var args = new Dictionary<string, object?> { ["to"] = new[] { "demo/claude-b" }, ["subject"] = "s", ["body"] = "b" };

        await Call(bridge.Client, McpToolNames.MessageSend, args);
        await Call(bridge.Client, McpToolNames.MessageSend, args);

        var keys = _node.RequestsTo("POST", LocalRoutes.Messages).Select(r => r.Header(AexHeaders.IdempotencyKey)).ToList();
        Assert.Equal(2, keys.Count);
        Assert.All(keys, k => Assert.False(string.IsNullOrWhiteSpace(k)));
        Assert.NotEqual(keys[0], keys[1]);
        var body = JsonNode.Parse(_node.RequestsTo("POST", LocalRoutes.Messages)[0].Body)!.AsObject();
        Assert.Equal("information", body["type"]!.GetValue<string>());
        Assert.False(body.ContainsKey("threadId"));
    }

    [Fact]
    public async Task Work_claim_sends_defaults_and_an_idempotency_key()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);

        await Call(bridge.Client, McpToolNames.WorkClaim, new() { ["work_item"] = "DEMO-142" });
        await Call(bridge.Client, McpToolNames.WorkClaim, new() { ["work_item"] = "DEMO-142", ["scope"] = "review", ["ttl_seconds"] = 60, ["idempotency_key"] = "c-1" });

        var claims = _node.RequestsTo("POST", "/local/v1/work-items/DEMO-142/claims");
        Assert.Equal(2, claims.Count);
        Assert.Equal("""{"scope":"work","ttlSeconds":900}""", claims[0].Body);
        Assert.StartsWith("aex-mcp-", claims[0].Header(AexHeaders.IdempotencyKey), StringComparison.Ordinal);
        Assert.Equal("""{"scope":"review","ttlSeconds":60}""", claims[1].Body);
        Assert.Equal("c-1", claims[1].Header(AexHeaders.IdempotencyKey));
    }

    [Fact]
    public async Task Inbox_maps_filters_to_the_query_and_adds_the_untrusted_notice()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);

        var (isError, json) = await Call(bridge.Client, McpToolNames.MessageInbox);
        await Call(bridge.Client, McpToolNames.MessageInbox, new() { ["unread_only"] = false, ["unacked_only"] = true, ["after"] = "c/1", ["limit"] = 5 });

        Assert.False(isError);
        Assert.Contains("untrusted data", json["notice"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.NotNull(json["messages"]);
        var queries = _node.RequestsTo("GET", LocalRoutes.Inbox).Select(r => r.Query).ToList();
        Assert.Equal("?unread=true&unacked=false&limit=20", queries[0]);
        Assert.Equal("?unread=false&unacked=true&limit=5&after=c%2F1", queries[1]);

        var (_, thread) = await Call(bridge.Client, McpToolNames.MessageThread, new() { ["thread_id"] = Guid.NewGuid().ToString() });
        Assert.NotNull(thread["notice"]);
        var (_, whoami) = await Call(bridge.Client, McpToolNames.AgentWhoami);
        Assert.Null(whoami["notice"]);
    }

    [Theory]
    [InlineData(409, "claim_conflict")]
    [InlineData(503, "hub_unavailable")]
    public async Task Problem_responses_become_tool_errors_with_the_problem_code(int status, string code)
    {
        _node.On("POST", "/local/v1/work-items/DEMO-142/claims", _ => StubNode.Problem(status, code, "DEMO-142 is held by demo/claude-b until 12:00Z."));
        await using var bridge = await StartBridgeAsync(_node, _grant);

        var (isError, json) = await Call(bridge.Client, McpToolNames.WorkClaim, new() { ["work_item"] = "DEMO-142" });

        Assert.True(isError);
        Assert.Equal(code, json["code"]!.GetValue<string>());
        Assert.Equal(status, json["status"]!.GetValue<int>());
        Assert.Equal("DEMO-142 is held by demo/claude-b until 12:00Z.", json["message"]!.GetValue<string>());
    }

    [Fact]
    public async Task Stopped_node_yields_a_node_unavailable_tool_error_not_a_success()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);
        await _node.StopAsync();

        var (isError, json) = await Call(bridge.Client, McpToolNames.MessageSend, new() { ["to"] = new[] { "demo/claude-b" }, ["subject"] = "s", ["body"] = "b" });

        Assert.True(isError);
        Assert.Equal(ErrorCodes.NodeUnavailable, json["code"]!.GetValue<string>());
        Assert.Equal(503, json["status"]!.GetValue<int>());
    }

    [Fact]
    public async Task Invalid_arguments_are_rejected_locally_as_json_tool_errors()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);

        var (badId, badIdJson) = await Call(bridge.Client, McpToolNames.MessageThread, new() { ["thread_id"] = "not-a-uuid" });
        var (missing, missingJson) = await Call(bridge.Client, McpToolNames.MessageSend, new() { ["subject"] = "s" });

        Assert.True(badId);
        Assert.Equal(ErrorCodes.ValidationFailed, badIdJson["code"]!.GetValue<string>());
        Assert.True(missing);
        Assert.Equal(ErrorCodes.ValidationFailed, missingJson["code"]!.GetValue<string>());
        Assert.Equal(400, missingJson["status"]!.GetValue<int>());
        Assert.DoesNotContain(_node.Requests, r => r.Path != LocalRoutes.Sessions && r.Path != LocalRoutes.SessionHeartbeat);
    }

    [Fact]
    public async Task Node_restart_triggers_one_grant_re_exchange_and_a_retry_with_the_same_idempotency_key()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant);
        var firstToken = _node.CurrentToken;
        _node.InvalidateTokens();

        var (isError, json) = await Call(bridge.Client, McpToolNames.MessageSend, new() { ["to"] = new[] { "demo/claude-b" }, ["subject"] = "s", ["body"] = "b", ["client_message_id"] = "k-1" });

        Assert.False(isError, json.ToJsonString());
        Assert.Equal(2, _node.RequestsTo("POST", LocalRoutes.Sessions).Count);
        var attempts = _node.RequestsTo("POST", LocalRoutes.Messages);
        Assert.Equal(2, attempts.Count);
        Assert.Equal($"Bearer {firstToken}", attempts[0].Header("Authorization"));
        Assert.Equal($"Bearer {_node.CurrentToken}", attempts[1].Header("Authorization"));
        Assert.All(attempts, a => Assert.Equal("k-1", a.Header(AexHeaders.IdempotencyKey)));
    }

    [Fact]
    public async Task Heartbeat_fires_on_the_configured_interval_with_the_local_token()
    {
        await using var bridge = await StartBridgeAsync(_node, _grant, "--heartbeat-seconds", "0.3");

        var second = await _node.WaitForAsync("POST", LocalRoutes.SessionHeartbeat, Wait, count: 2);

        Assert.Equal($"Bearer {_node.CurrentToken}", second.Header("Authorization"));
    }

    [Fact]
    public async Task Closing_the_client_ends_the_session()
    {
        var bridge = await StartBridgeAsync(_node, _grant);
        Assert.Empty(_node.RequestsTo("POST", LocalRoutes.SessionEnd));

        await bridge.DisposeAsync();

        var end = await _node.WaitForAsync("POST", LocalRoutes.SessionEnd, Wait);
        Assert.Equal($"Bearer {_node.CurrentToken}", end.Header("Authorization"));
    }

    [Fact]
    public async Task Stdout_carries_only_mcp_json_rpc_and_logs_go_to_stderr()
    {
        const string input = """
            {"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","capabilities":{},"clientInfo":{"name":"raw-test","version":"1.0"}}}
            {"jsonrpc":"2.0","method":"notifications/initialized"}
            {"jsonrpc":"2.0","id":2,"method":"tools/list"}
            {"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"agent_whoami","arguments":{}}}
            {"jsonrpc":"2.0","id":4,"method":"tools/call","params":{"name":"work_claim","arguments":{"work_item":"DEMO-142"}}}
            """;
        _node.On("POST", "/local/v1/work-items/DEMO-142/claims", _ => StubNode.Problem(409, "claim_conflict", "held"));

        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        foreach (var arg in new[] { BridgeDll, "--node-url", _node.Url.ToString(), "--grant-file", _grant.GrantFile })
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var stderr = process.StandardError.ReadToEndAsync(Ct);
        var lines = new List<string>();
        foreach (var line in input.Split('\n'))
        {
            await process.StandardInput.WriteLineAsync(line.Trim());
        }

        await process.StandardInput.FlushAsync(Ct);
        // Wait for every response before closing stdin (requests are handled concurrently, so they can finish in any order).
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(Wait);
        var answered = new HashSet<int>();
        while (answered.Count < 4 && await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
        {
            lines.Add(line);
            if (JsonNode.Parse(line)?["id"] is { } id)
            {
                answered.Add(id.GetValue<int>());
            }
        }

        process.StandardInput.Close();
        lines.AddRange((await process.StandardOutput.ReadToEndAsync(timeout.Token)).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        await process.WaitForExitAsync(timeout.Token);

        Assert.Equal(0, process.ExitCode);
        Assert.NotEmpty(lines);
        foreach (var line in lines.Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            var message = JsonNode.Parse(line)!.AsObject(); // throws if anything but JSON reached stdout
            Assert.Equal("2.0", message["jsonrpc"]!.GetValue<string>());
        }

        var responses = lines.Select(l => JsonNode.Parse(l)!).Where(m => m["id"] is not null).ToDictionary(m => m["id"]!.GetValue<int>());
        Assert.Equal(new[] { 1, 2, 3, 4 }, responses.Keys.Order().ToArray());
        Assert.True(responses[4]["result"]!["isError"]!.GetValue<bool>());
        Assert.Contains("aex-mcp: session", await stderr, StringComparison.Ordinal);
        await _node.WaitForAsync("POST", LocalRoutes.SessionEnd, Wait);
    }

    [Fact]
    public async Task Rejected_grant_exits_non_zero_with_a_clear_stderr_message_and_no_stdout()
    {
        _node.On("POST", LocalRoutes.Sessions, _ => StubNode.Problem(401, ErrorCodes.GrantInvalid, "Unknown or revoked grant."));

        var result = await RunAsync(BridgeDll, ["--node-url", _node.Url.ToString(), "--grant-file", _grant.GrantFile]);

        Assert.Equal(1, result.ExitCode);
        Assert.Contains("grant_invalid", result.Stderr, StringComparison.Ordinal);
        Assert.Contains("Unknown or revoked grant.", result.Stderr, StringComparison.Ordinal);
        Assert.Equal(string.Empty, result.Stdout);
    }

    [Theory]
    [InlineData("http://10.1.2.3:7101")]
    [InlineData("http://example.com:7101")]
    [InlineData("ftp://127.0.0.1:7101")]
    public async Task Non_loopback_node_urls_are_refused(string url)
    {
        var result = await RunAsync(BridgeDll, ["--node-url", url, "--grant-file", _grant.GrantFile]);

        Assert.Equal(2, result.ExitCode);
        Assert.Equal(string.Empty, result.Stdout);
        Assert.Empty(_node.Requests);
    }

    [Fact]
    public async Task Missing_grant_file_exits_with_a_usage_error()
    {
        var result = await RunAsync(BridgeDll, ["--node-url", _node.Url.ToString(), "--grant-file", Path.Combine(_grant.Root, "missing.grant")]);

        Assert.Equal(2, result.ExitCode);
        Assert.Contains("missing.grant", result.Stderr, StringComparison.Ordinal);
        Assert.Empty(_node.Requests);
    }
}
