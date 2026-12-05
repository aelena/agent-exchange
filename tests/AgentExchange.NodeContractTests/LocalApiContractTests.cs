using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Node.LocalApi;
using AgentExchange.Node.Runtime;
using AgentExchange.NodeContractTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;

namespace AgentExchange.NodeContractTests;

/// <summary>PROTOCOL §6 against a real Node and a stub Hub.</summary>
public sealed class LocalApiContractTests : IAsyncLifetime
{
    private StubHub _hub = null!;
    private TestNode _node = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _hub = await StubHub.StartAsync(Ct);
        _hub.HostedAgents.AddRange([new AgentRef(TestNode.Workspace, TestNode.AgentA), new AgentRef(TestNode.Workspace, TestNode.AgentB)]);
        _hub.Agents.AddRange(
        [
            new AgentDto(TestNode.Workspace, TestNode.AgentA, "alice", "claude", ["backend"], ["dotnet", "sql"], "Claude A", true),
            new AgentDto(TestNode.Workspace, TestNode.AgentB, "bob", "claude", ["frontend"], ["react"], "Claude B", false),
        ]);
        _node = await TestNode.StartAsync(_hub, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        await _hub.DisposeAsync();
    }

    [Fact]
    public async Task Same_grant_exchanged_twice_yields_two_fresh_sessions()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);

        var first = await _node.StartSessionAsync(grant, Ct);
        var second = await _node.StartSessionAsync(grant, Ct);

        Assert.NotEqual(first.SessionId, second.SessionId);
        Assert.NotEqual(first.LocalToken, second.LocalToken);
        Assert.StartsWith(AexProtocol.LocalTokenPrefix, first.LocalToken, StringComparison.Ordinal);
        Assert.Equal(TestNode.AgentA, first.AgentId);
        Assert.Equal(TestNode.Workspace, first.Workspace);
        Assert.Equal("node-t", first.NodeId);

        var starts = _hub.RequestsTo("/sessions").Where(r => r.Path.EndsWith("/sessions", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, starts.Count);
        Assert.All(starts, r => Assert.Contains("\"agentId\":\"demo/claude-a\"", r.Body, StringComparison.Ordinal));

        // The grant never leaves the machine and no local token ever reaches the Hub.
        Assert.All(_hub.Requests, r =>
        {
            Assert.DoesNotContain(AexProtocol.GrantPrefix, r.Body + r.Authorization + r.Delegation + r.Query, StringComparison.Ordinal);
            Assert.DoesNotContain(AexProtocol.LocalTokenPrefix, r.Body + r.Authorization + r.Delegation + r.Query, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task Unknown_or_revoked_grant_is_rejected()
    {
        using (var unknown = await _node.PostSessionAsync("aexg_not-a-real-grant", Ct))
        {
            await AssertProblemAsync(unknown, HttpStatusCode.Unauthorized, ErrorCodes.GrantInvalid);
        }

        var created = _node.Grants.Create(TestNode.Workspace, TestNode.AgentA, null);
        await _node.StartSessionAsync(created.Grant, Ct);
        Assert.True(_node.Grants.Revoke(created.GrantId));
        Assert.False(File.Exists(created.GrantFile));

        using var revoked = await _node.PostSessionAsync(created.Grant, Ct);
        await AssertProblemAsync(revoked, HttpStatusCode.Unauthorized, ErrorCodes.GrantInvalid);

        using var garbage = await _node.Client.PostAsync(LocalRoutes.Sessions, new StringContent("not json", Encoding.UTF8, "application/json"), Ct);
        await AssertProblemAsync(garbage, HttpStatusCode.Unauthorized, ErrorCodes.GrantInvalid);
    }

    [Fact]
    public async Task Hub_refusal_at_session_start_is_relayed()
    {
        var grant = _node.CreateGrant("demo/not-hosted");

        using var response = await _node.PostSessionAsync(grant, Ct);

        await AssertProblemAsync(response, HttpStatusCode.Forbidden, ErrorCodes.AgentNotHosted);
    }

    [Fact]
    public async Task Each_local_token_forwards_only_its_own_delegation_with_the_node_token()
    {
        var a = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        var b = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentB), Ct);
        var a2 = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);

        foreach (var session in new[] { a, b, a2, b, a })
        {
            using var response = await _node.SendAsync(HttpMethod.Get, LocalRoutes.WorkItems, session.LocalToken, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var echo = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(session.SessionId.ToString(), echo.GetProperty("sessionId").GetString());
            Assert.Equal(session.AgentId, echo.GetProperty("agentId").GetString());
            Assert.Equal(TestNode.Workspace, echo.GetProperty("workspace").GetString());

            var forwarded = _hub.RequestsTo("/work-items")[^1];
            Assert.Equal(_hub.Sessions[session.SessionId].Delegation, forwarded.Delegation);
        }

        Assert.All(_hub.Requests, r => Assert.Equal("Bearer " + StubHub.NodeToken, r.Authorization));
    }

    [Fact]
    public async Task Every_agent_route_maps_to_its_hub_route()
    {
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        var thread = Guid.NewGuid();
        var message = Guid.NewGuid();
        var claim = Guid.NewGuid();
        (HttpMethod Method, string Local, string ExpectedRest, string? Key)[] cases =
        [
            (HttpMethod.Post, LocalRoutes.Messages, "messages", "k1"),
            (HttpMethod.Get, LocalRoutes.Inbox + "?unread=true&limit=5", "inbox", null),
            (HttpMethod.Get, Fill(LocalRoutes.Thread, "threadId", thread) + "?limit=50", $"threads/{thread}/messages", null),
            (HttpMethod.Post, Fill(LocalRoutes.ThreadReplies, "threadId", thread), $"threads/{thread}/replies", "k2"),
            (HttpMethod.Post, Fill(LocalRoutes.MessageRead, "messageId", message), $"messages/{message}/read", null),
            (HttpMethod.Post, Fill(LocalRoutes.MessageAck, "messageId", message), $"messages/{message}/ack", null),
            (HttpMethod.Get, LocalRoutes.OpenLoops, "open-loops", null),
            (HttpMethod.Get, LocalRoutes.WorkItems, "work-items", null),
            (HttpMethod.Get, Fill(LocalRoutes.WorkItem, "key", "DEMO-142"), "work-items/DEMO-142", null),
            (HttpMethod.Post, Fill(LocalRoutes.WorkItemClaims, "key", "DEMO-142"), "work-items/DEMO-142/claims", "k3"),
            (HttpMethod.Post, Fill(LocalRoutes.ClaimRenew, "claimId", claim), $"claims/{claim}/renew", null),
            (HttpMethod.Post, Fill(LocalRoutes.ClaimRelease, "claimId", claim), $"claims/{claim}/release", null),
            (HttpMethod.Get, M3Routes.LocalWorkspaceInfo, "info", null),
            (HttpMethod.Get, M3Routes.LocalScratchpad, "scratchpad", null),
        ];

        foreach (var (method, local, rest, key) in cases)
        {
            using var response = await _node.SendAsync(method, local, s.LocalToken, Ct, idempotencyKey: key);
            Assert.True(response.StatusCode == HttpStatusCode.OK, $"{method} {local} → {(int)response.StatusCode}");
            var echo = await response.Content.ReadFromJsonAsync<JsonElement>(Ct);
            Assert.Equal(method.Method, echo.GetProperty("method").GetString());
            Assert.Equal(rest, echo.GetProperty("rest").GetString());
        }

        var inbox = _hub.RequestsTo("/inbox").Single();
        Assert.Equal("?unread=true&limit=5", inbox.Query);
        Assert.Equal("{}", _hub.RequestsTo("/claims").First(r => r.Path.EndsWith("/claims", StringComparison.Ordinal)).Body);
    }

    [Fact]
    public async Task Missing_or_wrong_local_token_is_401()
    {
        await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        string?[] bad = [null, "aexl_wrong", "garbage", _node.State.GetOrCreateAdminToken()];

        foreach (var token in bad)
        {
            foreach (var route in new[] { LocalRoutes.WhoAmI, LocalRoutes.Agents, LocalRoutes.Inbox })
            {
                using var response = await _node.SendAsync(HttpMethod.Get, route, token, Ct);
                await AssertProblemAsync(response, HttpStatusCode.Unauthorized, ErrorCodes.LocalTokenInvalid);
            }

            using var heartbeat = await _node.SendAsync(HttpMethod.Post, LocalRoutes.SessionHeartbeat, token, Ct);
            await AssertProblemAsync(heartbeat, HttpStatusCode.Unauthorized, ErrorCodes.LocalTokenInvalid);
        }

        Assert.Empty(_hub.RequestsTo("/workspaces/"));
    }

    [Fact]
    public async Task Requests_with_an_origin_header_are_rejected()
    {
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        using var request = TestNode.Request(HttpMethod.Get, LocalRoutes.Agents, s.LocalToken);
        request.Headers.Add("Origin", "http://evil.example");

        using var response = await _node.Client.SendAsync(request, Ct);

        await AssertProblemAsync(response, HttpStatusCode.Forbidden, ErrorCodes.OriginRejected);
        Assert.Empty(_hub.RequestsTo("/workspaces/"));
    }

    [Fact]
    public async Task Hub_problem_is_relayed_byte_for_byte()
    {
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        var canned = StubHub.ProblemJson(409, ErrorCodes.ClaimConflict, "DEMO-142 is claimed by demo/claude-b until 12:00Z");
        _hub.Override = r => r.Path.EndsWith("/claims", StringComparison.Ordinal) ? canned : null;

        using var response = await _node.SendAsync(HttpMethod.Post, Fill(LocalRoutes.WorkItemClaims, "key", "DEMO-142"), s.LocalToken, Ct,
            body: new ClaimRequest(), idempotencyKey: "claim-1");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(canned.Body, await response.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task Non_json_hub_error_becomes_a_stable_problem()
    {
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        _hub.Override = r => r.Path.Contains("/workspaces/", StringComparison.Ordinal)
            ? new CannedResponse(502, "text/html", Encoding.UTF8.GetBytes("<html>bad gateway</html>"))
            : null;

        using var response = await _node.SendAsync(HttpMethod.Get, LocalRoutes.WorkItems, s.LocalToken, Ct);

        await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, ErrorCodes.HubUnavailable);
    }

    [Fact]
    public async Task Hub_outage_is_503_hub_unavailable_never_success()
    {
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        var grant = _node.CreateGrant(TestNode.AgentA);
        await _hub.StopAsync();

        (HttpMethod Method, string Route, string? Key)[] calls =
        [
            (HttpMethod.Get, LocalRoutes.Agents, null),
            (HttpMethod.Get, LocalRoutes.Inbox, null),
            (HttpMethod.Post, LocalRoutes.Messages, "send-1"),
            (HttpMethod.Post, Fill(LocalRoutes.WorkItemClaims, "key", "DEMO-142"), "claim-1"),
            (HttpMethod.Post, LocalRoutes.SessionHeartbeat, null),
        ];
        foreach (var (method, route, key) in calls)
        {
            using var response = await _node.SendAsync(method, route, s.LocalToken, Ct, idempotencyKey: key);
            await AssertProblemAsync(response, HttpStatusCode.ServiceUnavailable, ErrorCodes.HubUnavailable);
        }

        using var start = await _node.PostSessionAsync(grant, Ct);
        await AssertProblemAsync(start, HttpStatusCode.ServiceUnavailable, ErrorCodes.HubUnavailable);

        // whoami still answers from local state, reporting the Hub as unreachable.
        using var whoami = await _node.SendAsync(HttpMethod.Get, LocalRoutes.WhoAmI, s.LocalToken, Ct);
        var me = (await whoami.Content.ReadFromJsonAsync<WhoAmIResponse>(AexProtocol.Json, Ct))!;
        Assert.False(me.HubConnected);
        Assert.Empty(me.Roles);
    }

    [Fact]
    public async Task Idempotency_key_is_passed_through_and_required_for_commands()
    {
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        var send = new SendMessageRequest([TestNode.AgentB], "subject", "body");
        var thread = Guid.NewGuid();
        string[] commands = [LocalRoutes.Messages, Fill(LocalRoutes.ThreadReplies, "threadId", thread), Fill(LocalRoutes.WorkItemClaims, "key", "DEMO-1")];

        foreach (var route in commands)
        {
            var before = _hub.Requests.Count;
            using var missing = await _node.SendAsync(HttpMethod.Post, route, s.LocalToken, Ct, body: send);
            await AssertProblemAsync(missing, HttpStatusCode.BadRequest, ErrorCodes.IdempotencyKeyRequired);
            Assert.Equal(before, _hub.Requests.Count);

            var key = "key-" + Guid.NewGuid().ToString("N");
            using var ok = await _node.SendAsync(HttpMethod.Post, route, s.LocalToken, Ct, body: send, idempotencyKey: key);
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
            Assert.Equal(key, _hub.Requests.Last().IdempotencyKey);
        }

        var forwardedSend = _hub.RequestsTo("/messages").First(r => r.IdempotencyKey is not null);
        Assert.Equal(JsonSerializer.Serialize(send, AexProtocol.Json), forwardedSend.Body);
    }

    [Fact]
    public async Task Fetching_the_inbox_clears_pending_hints_for_that_agent_only()
    {
        var a = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        var b = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentB), Ct);
        _hub.Events.Enqueue(new EventRecordDto(1, TestNode.Workspace, EventTypes.MessageDelivered, TestNode.AgentA, null, Guid.NewGuid(), DateTimeOffset.UtcNow));
        _hub.Events.Enqueue(new EventRecordDto(2, TestNode.Workspace, EventTypes.MessageDelivered, TestNode.AgentB, null, Guid.NewGuid(), DateTimeOffset.UtcNow));
        await _node.Services.GetRequiredService<CatchUpService>().RunOnceAsync(Ct);

        Assert.Equal(1, (await WhoAmIAsync(a)).PendingInboxHints);
        Assert.Equal(1, (await WhoAmIAsync(b)).PendingInboxHints);

        using var inbox = await _node.SendAsync(HttpMethod.Get, LocalRoutes.Inbox + "?unread=true", a.LocalToken, Ct);
        Assert.Equal(HttpStatusCode.OK, inbox.StatusCode);

        Assert.Equal(0, (await WhoAmIAsync(a)).PendingInboxHints);
        Assert.Equal(1, (await WhoAmIAsync(b)).PendingInboxHints);

        // A failed fetch does not clear anything.
        _hub.Override = r => r.Path.EndsWith("/inbox", StringComparison.Ordinal) ? StubHub.ProblemJson(500, "boom", "x") : null;
        using var failed = await _node.SendAsync(HttpMethod.Get, LocalRoutes.Inbox, b.LocalToken, Ct);
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        Assert.Equal(1, (await WhoAmIAsync(b)).PendingInboxHints);
    }

    [Fact]
    public async Task Whoami_is_composed_from_session_node_state_and_hub_roles()
    {
        await _node.WaitOnlineAsync(Ct);
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);

        var me = await WhoAmIAsync(s);

        Assert.Equal("node-t", me.NodeId);
        Assert.Equal(TestNode.Workspace, me.Workspace);
        Assert.Equal(TestNode.AgentA, me.AgentId);
        Assert.Equal(s.SessionId, me.SessionId);
        Assert.Equal(["backend"], me.Roles);
        Assert.Equal(["dotnet", "sql"], me.Capabilities);
        Assert.Equal(NodeStates.Online, me.NodeState);
        Assert.True(me.HubConnected);
        Assert.Equal(_hub.Url, me.HubUrl);
        Assert.Equal(0, me.EventCursor);
        Assert.Equal(0, me.PendingInboxHints);
    }

    [Fact]
    public async Task Heartbeat_is_relayed_and_end_forgets_the_token()
    {
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);

        using (var heartbeat = await _node.SendAsync(HttpMethod.Post, LocalRoutes.SessionHeartbeat, s.LocalToken, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, heartbeat.StatusCode);
            var lease = await heartbeat.Content.ReadFromJsonAsync<LeaseResponse>(AexProtocol.Json, Ct);
            Assert.True(lease!.LeaseUntil > DateTimeOffset.UtcNow);
            Assert.Single(_hub.RequestsTo($"/sessions/{s.SessionId}/heartbeat"));
        }

        using (var end = await _node.SendAsync(HttpMethod.Post, LocalRoutes.SessionEnd, s.LocalToken, Ct))
        {
            Assert.Equal(HttpStatusCode.NoContent, end.StatusCode);
        }

        Assert.True(_hub.Sessions[s.SessionId].Ended);
        using var after = await _node.SendAsync(HttpMethod.Get, LocalRoutes.Agents, s.LocalToken, Ct);
        await AssertProblemAsync(after, HttpStatusCode.Unauthorized, ErrorCodes.LocalTokenInvalid);
    }

    [Fact]
    public async Task Status_lists_local_sessions_for_the_admin_only()
    {
        var s = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);

        using (var anonymous = await _node.SendAsync(HttpMethod.Get, LocalRoutes.Status, s.LocalToken, Ct))
        {
            await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, ErrorCodes.Unauthenticated);
        }

        var status = await StatusAsync();
        var info = Assert.Single(status.Sessions);
        Assert.Equal(s.SessionId, info.SessionId);
        Assert.Equal(TestNode.AgentA, info.AgentId);
        Assert.Equal(Environment.ProcessId, info.ProcessId);
    }

    [Fact]
    public async Task Admin_grant_route_creates_usable_grants()
    {
        using (var anonymous = await _node.SendAsync(HttpMethod.Post, LocalRoutes.Grants, null, Ct, body: new CreateGrantRequest(TestNode.Workspace, TestNode.AgentA)))
        {
            await AssertProblemAsync(anonymous, HttpStatusCode.Unauthorized, ErrorCodes.Unauthenticated);
        }

        var admin = _node.State.GetOrCreateAdminToken();
        using var response = await _node.SendAsync(HttpMethod.Post, LocalRoutes.Grants, admin, Ct, body: new CreateGrantRequest(TestNode.Workspace, TestNode.AgentB, "via api"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<CreateGrantResponse>(AexProtocol.Json, Ct))!;
        Assert.Equal(created.Grant, (await File.ReadAllTextAsync(created.GrantFile, Ct)).Trim());

        var session = await _node.StartSessionAsync(created.Grant, Ct);
        Assert.Equal(TestNode.AgentB, session.AgentId);

        using var bad = await _node.SendAsync(HttpMethod.Post, LocalRoutes.Grants, admin, Ct, body: new { workspace = "" });
        await AssertProblemAsync(bad, HttpStatusCode.BadRequest, ErrorCodes.ValidationFailed);
    }

    [Fact]
    public async Task Node_restart_invalidates_old_local_tokens()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);
        var before = await _node.StartSessionAsync(grant, Ct);

        await _node.RestartAsync(Ct);

        using var stale = await _node.SendAsync(HttpMethod.Get, LocalRoutes.Agents, before.LocalToken, Ct);
        await AssertProblemAsync(stale, HttpStatusCode.Unauthorized, ErrorCodes.LocalTokenInvalid);

        // The persisted grant still works and yields a new session of the same agent.
        var after = await _node.StartSessionAsync(grant, Ct);
        Assert.NotEqual(before.SessionId, after.SessionId);
        Assert.Equal(before.AgentId, after.AgentId);
    }

    private async Task<WhoAmIResponse> WhoAmIAsync(LocalSessionResponse session)
    {
        using var response = await _node.SendAsync(HttpMethod.Get, LocalRoutes.WhoAmI, session.LocalToken, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<WhoAmIResponse>(AexProtocol.Json, Ct))!;
    }

    private async Task<LocalNodeStatus> StatusAsync()
    {
        using var response = await _node.SendAsync(HttpMethod.Get, LocalRoutes.Status, _node.State.GetOrCreateAdminToken(), Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<LocalNodeStatus>(AexProtocol.Json, Ct))!;
    }

    internal static string Fill(string template, string name, object value) => HubRoutes.Format(template, (name, value));

    internal static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.True(response.StatusCode == status, $"expected {(int)status} {code}, got {(int)response.StatusCode}: {body}");
        using var doc = JsonDocument.Parse(body);
        Assert.Equal(code, doc.RootElement.GetProperty("code").GetString());
    }
}

/// <summary>Idle sweep with a fake clock.</summary>
public sealed class LocalSessionIdleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Idle_sessions_are_dropped_and_their_hub_sessions_ended()
    {
        await using var hub = await StubHub.StartAsync(Ct);
        hub.HostedAgents.Add(new AgentRef(TestNode.Workspace, TestNode.AgentA));
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var options = new NodeHostOptions
        {
            Clock = clock,
            Sessions = new LocalSessionOptions { IdleTimeout = TimeSpan.FromSeconds(120), SweepInterval = TimeSpan.FromSeconds(10) },
        };
        await using var node = await TestNode.StartAsync(hub, Ct, options: options);
        var idle = await node.StartSessionAsync(node.CreateGrant(TestNode.AgentA), Ct);
        var busy = await node.StartSessionAsync(node.CreateGrant(TestNode.AgentA), Ct);
        var sessions = node.Services.GetRequiredService<LocalSessionManager>();

        // 100 s later only 'busy' heartbeats; another 30 s later 'idle' has been silent for 130 s.
        clock.Advance(TimeSpan.FromSeconds(100));
        using (var hb = await node.SendAsync(HttpMethod.Post, LocalRoutes.SessionHeartbeat, busy.LocalToken, Ct))
        {
            Assert.Equal(HttpStatusCode.OK, hb.StatusCode);
        }

        Assert.Equal(2, sessions.Count);

        // Step the fake clock (the sweeper re-arms asynchronously) until a sweep has dropped 'idle'; stay well
        // before 'busy' would itself pass 120 s of silence.
        for (var step = 0; sessions.Count != 1 && step < 80; step++)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(25, Ct);
        }

        Assert.Equal(1, sessions.Count);

        using var dropped = await node.SendAsync(HttpMethod.Get, LocalRoutes.Agents, idle.LocalToken, Ct);
        await LocalApiContractTests.AssertProblemAsync(dropped, HttpStatusCode.Unauthorized, ErrorCodes.LocalTokenInvalid);
        await Eventually.TrueAsync(() => hub.Sessions[idle.SessionId].Ended, Ct);
        Assert.False(hub.Sessions[busy.SessionId].Ended);

        using var alive = await node.SendAsync(HttpMethod.Post, LocalRoutes.SessionHeartbeat, busy.LocalToken, Ct);
        Assert.Equal(HttpStatusCode.OK, alive.StatusCode);
    }
}
