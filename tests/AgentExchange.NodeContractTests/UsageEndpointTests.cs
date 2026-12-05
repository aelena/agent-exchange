using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.NodeContractTests.Infrastructure;

namespace AgentExchange.NodeContractTests;

/// <summary>The usage tracker's grant-authenticated Node route: hooks report tokens, the Node forwards them as the agent.</summary>
public sealed class UsageEndpointTests : IAsyncLifetime
{
    private StubHub _hub = null!;
    private TestNode _node = null!;

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly UsageReport Report = new(UsageClients.ClaudeCode, [new UsageLine("claude-opus-5-5", 100, 20, 5000, 300, 2)]);

    public async ValueTask InitializeAsync()
    {
        _hub = await StubHub.StartAsync(Ct);
        _hub.HostedAgents.Add(new AgentRef(TestNode.Workspace, TestNode.AgentA));
        _hub.Override = request => request.Method == "POST" && request.Path.EndsWith("/usage", StringComparison.Ordinal)
            ? new CannedResponse(200, "application/json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new UsageReportResponse(1), AexProtocol.Json)))
            : null;
        _node = await TestNode.StartAsync(_hub, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _node.DisposeAsync();
        await _hub.DisposeAsync();
    }

    private async Task<HttpResponseMessage> PostAsync(string? grant)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, UsageRoutes.LocalUsage) { Content = JsonContent.Create(Report, options: AexProtocol.Json) };
        if (grant is not null)
        {
            request.Headers.Add(M4Routes.GrantHeader, grant);
        }

        return await _node.Client.SendAsync(request, Ct);
    }

    [Fact]
    public async Task Requires_a_valid_grant()
    {
        using var none = await PostAsync(null);
        using var forged = await PostAsync("aexg_forged");

        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, forged.StatusCode);
        Assert.Empty(_hub.RequestsTo("/usage"));
    }

    [Fact]
    public async Task Without_a_running_bridge_it_refuses_so_the_hook_keeps_the_tokens()
    {
        using var response = await PostAsync(_node.CreateGrant(TestNode.AgentA));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Empty(_hub.RequestsTo("/usage"));
    }

    [Fact]
    public async Task Forwards_the_report_to_the_hub_as_the_agents_live_session()
    {
        var grant = _node.CreateGrant(TestNode.AgentA);
        await _node.StartSessionAsync(grant, Ct);

        using var response = await PostAsync(grant);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<UsageReportResponse>(AexProtocol.Json, Ct))!.Lines);
        var forwarded = Assert.Single(_hub.RequestsTo("/usage"));
        Assert.NotNull(forwarded.Delegation);
        Assert.Contains("claude-opus-5-5", forwarded.Body, StringComparison.Ordinal);
        Assert.Contains("\"cacheReadTokens\":5000", forwarded.Body, StringComparison.Ordinal);
    }
}
