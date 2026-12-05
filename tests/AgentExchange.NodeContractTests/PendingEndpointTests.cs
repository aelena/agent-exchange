using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;
using AgentExchange.NodeContractTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace AgentExchange.NodeContractTests;

/// <summary>M4a: the grant-authenticated "what is pending" endpoint behind the Claude Code hooks (ADR-0006).</summary>
public sealed class PendingEndpointTests : IAsyncLifetime
{
    private static readonly Guid MessageId = Guid.CreateVersion7();
    private static readonly Guid ThreadId = Guid.CreateVersion7();
    private StubHub _hub = null!;
    private TestNode _node = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        _hub = await StubHub.StartAsync(Ct);
        _hub.HostedAgents.Add(new AgentRef(TestNode.Workspace, TestNode.AgentA));
        _hub.Override = request =>
        {
            if (request.Path.EndsWith("/inbox", StringComparison.Ordinal))
            {
                return Canned(new InboxPage(
                [
                    new MessageDto(MessageId, ThreadId, TestNode.Workspace, "@claude-a status of DEMO-142?", "body", MessageTypes.ActionRequest,
                        "human/antonio", Guid.NewGuid(), SystemNodes.HubUi, [TestNode.AgentA], "DEMO-142", null, DateTimeOffset.UtcNow,
                        [new ReceiptDto(TestNode.AgentA, null, null)], ParticipantKinds.Human),
                ], null));
            }

            return request.Path.EndsWith("/open-loops", StringComparison.Ordinal)
                ? Canned(new OpenLoopsResponse([new OpenLoop(Guid.NewGuid(), Guid.NewGuid(), "DEMO-142 pagination", MessageTypes.Question,
                    "demo/claude-b", [TestNode.AgentA], "DEMO-142", DateTimeOffset.UtcNow)], []))
                : null;
        };
        _node = await TestNode.StartAsync(_hub, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        await _hub.DisposeAsync();
    }

    [Fact]
    public async Task Requires_a_valid_grant()
    {
        foreach (var grant in new string?[] { null, "aexg_forged" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, M4Routes.LocalPending);
            if (grant is not null)
            {
                request.Headers.Add(M4Routes.GrantHeader, grant);
            }

            using var response = await _node.Client.SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        }
    }

    [Fact]
    public async Task Without_a_running_bridge_it_says_so_and_reads_nothing()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);

        var summary = await PendingAsync(grant);

        Assert.False(summary.SessionAvailable);
        Assert.Empty(summary.UnreadItems);
        Assert.Empty(_hub.RequestsTo("/inbox"));
    }

    [Fact]
    public async Task Reads_unread_and_open_loops_on_behalf_of_the_agents_live_session()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);
        await _node.StartSessionAsync(grant, Ct);

        var summary = await PendingAsync(grant);

        Assert.True(summary.SessionAvailable && summary.HubReachable);
        Assert.Equal(TestNode.AgentA, summary.AgentId);
        var item = Assert.Single(summary.UnreadItems);
        Assert.Equal((MessageId, "human/antonio", ParticipantKinds.Human), (item.MessageId, item.FromAgentId, item.FromKind));
        Assert.Equal("demo/claude-b", Assert.Single(summary.AwaitingYou).FromAgentId);
        Assert.Equal("?unread=true&limit=10", _hub.RequestsTo("/inbox").Single().Query);
        Assert.NotNull(_hub.RequestsTo("/inbox").Single().Delegation);
        Assert.Equal(AexHeaders.HookPeekPurpose, _hub.RequestsTo("/inbox").Single().Purpose); // the Hub logs it as a peek, not the agent looking
    }

    [Fact]
    public async Task Wait_returns_as_soon_as_new_mail_is_signalled()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);
        await _node.StartSessionAsync(grant, Ct);
        var before = await PendingAsync(grant);

        var clock = Stopwatch.StartNew();
        var waiting = PendingAsync(grant, wait: 60, since: before.MailVersion);
        await Task.Delay(300, Ct);
        _node.Services.GetRequiredService<NodeStatusTracker>().MarkInboxChanged(TestNode.Workspace, TestNode.AgentA);
        var woken = await waiting;

        Assert.True(woken.Woken);
        Assert.True(woken.MailVersion > before.MailVersion);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(10), $"took {clock.Elapsed}");
    }

    [Fact]
    public async Task Wait_times_out_quietly_when_nothing_arrives()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);
        await _node.StartSessionAsync(grant, Ct);
        var before = await PendingAsync(grant);

        var summary = await PendingAsync(grant, wait: 1, since: before.MailVersion);

        Assert.False(summary.Woken);
        Assert.Equal(before.MailVersion, summary.MailVersion);
    }

    [Fact]
    public async Task Mail_for_another_agent_does_not_wake_the_wait()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);
        await _node.StartSessionAsync(grant, Ct);
        var before = await PendingAsync(grant);

        var waiting = PendingAsync(grant, wait: 2, since: before.MailVersion);
        _node.Services.GetRequiredService<NodeStatusTracker>().MarkInboxChanged(TestNode.Workspace, TestNode.AgentB);

        Assert.False((await waiting).Woken);
    }

    [Fact]
    public async Task A_stop_for_the_agents_run_wakes_the_wait_and_shows_until_the_run_stops()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);
        await _node.StartSessionAsync(grant, Ct);
        var before = await PendingAsync(grant);
        Assert.False(before.StopRequested);
        var runId = Guid.NewGuid();

        var waiting = PendingAsync(grant, wait: 60, since: before.MailVersion);
        await Task.Delay(300, Ct);
        _hub.Events.Enqueue(new EventRecordDto(1, TestNode.Workspace, EventTypes.RunStopRequested, TestNode.AgentA, null, runId, DateTimeOffset.UtcNow));
        await _node.Services.GetRequiredService<CatchUpService>().RunOnceAsync(Ct);
        var woken = await waiting;

        Assert.True(woken.Woken);
        Assert.True(woken.StopRequested);

        _hub.Events.Enqueue(new EventRecordDto(2, TestNode.Workspace, EventTypes.RunStopped, TestNode.AgentA, null, runId, DateTimeOffset.UtcNow));
        await _node.Services.GetRequiredService<CatchUpService>().RunOnceAsync(Ct);
        Assert.False((await PendingAsync(grant)).StopRequested);
    }

    [Fact]
    public async Task Park_and_run_routes_relay_to_the_hub_with_the_sessions_delegation()
    {
        var session = await _node.StartSessionAsync(_node.CreateGrant(TestNode.AgentA), Ct);
        var runId = Guid.NewGuid();
        async Task<HttpStatusCode> PostAsync(string route, object body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(body, options: AexProtocol.Json) };
            request.Headers.Authorization = new("Bearer", session.LocalToken);
            using var response = await _node.Client.SendAsync(request, Ct);
            return response.StatusCode;
        }

        await PostAsync(M4cRoutes.LocalWorkPark.Replace("{key}", "DEMO-142", StringComparison.Ordinal), new WorkParkRequest(Guid.NewGuid(), 3, "needs copy approval"));
        await PostAsync(M4cRoutes.LocalRuns, new StartRunRequest(runId, TestNode.AgentA, "DEMO-140", "dev-a", null, null, 12, null));
        await PostAsync(M4cRoutes.LocalRun.Replace("{runId}", runId.ToString(), StringComparison.Ordinal), new RunUpdateRequest(RunStates.Running, 1, 0.1m));

        var delegation = _hub.Sessions.Values.Single(s => s.SessionId == session.SessionId).Delegation;
        Assert.Contains(_hub.Requests, r => r.Method == "POST" && r.Path == $"/api/v1/workspaces/{TestNode.Workspace}/work-items/DEMO-142/park" && r.Delegation == delegation);
        Assert.Contains(_hub.Requests, r => r.Method == "POST" && r.Path == $"/api/v1/workspaces/{TestNode.Workspace}/runs" && r.Body.Contains(runId.ToString(), StringComparison.Ordinal));
        Assert.Contains(_hub.Requests, r => r.Method == "POST" && r.Path == $"/api/v1/workspaces/{TestNode.Workspace}/runs/{runId}");
    }

    private async Task<PendingSummary> PendingAsync(string grant, int? wait = null, long? since = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            M4Routes.LocalPending + (wait is null ? string.Empty : $"?wait={wait}&since={since}"));
        request.Headers.Add(M4Routes.GrantHeader, grant);
        using var response = await _node.Client.SendAsync(request, Ct);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<PendingSummary>(AexProtocol.Json, Ct))!;
    }

    private static CannedResponse Canned<T>(T body) =>
        new(200, "application/json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(body, AexProtocol.Json)));
}
