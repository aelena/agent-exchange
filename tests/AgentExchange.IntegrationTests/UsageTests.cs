using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>The token usage tracker: agents report, the Hub adds up per agent, day and model, and estimates the cost.</summary>
public sealed class UsageTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static UsageReport Report(params UsageLine[] lines) => new(UsageClients.ClaudeCode, lines);

    [Fact]
    public async Task Reports_add_up_per_agent_and_model_and_the_summary_estimates_cost()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        var route = a.Route(UsageRoutes.Usage);

        // Twice the same 1M/1M on Opus 5.5 ($4 + $20 each), once a model without a price.
        var opus = new UsageLine("claude-opus-5-5", 1_000_000, 1_000_000, 0, 0, 3);
        Assert.Equal(2, (await AgentClient.ReadOkAsync<UsageReportResponse>(await a.Http.PostAsJsonAsync(route, Report(opus, new UsageLine("grok-code-fast-1", 10, 10, 0, 0, 1)), AexProtocol.Json, Ct))).Lines);
        await AgentClient.ReadOkAsync<UsageReportResponse>(await a.Http.PostAsJsonAsync(route, Report(opus), AexProtocol.Json, Ct));
        await AgentClient.ReadOkAsync<UsageReportResponse>(await b.Http.PostAsJsonAsync(b.Route(UsageRoutes.Usage),
            Report(new UsageLine("claude-haiku-5-5", 1_000_000, 0, 0, 0, 1)), AexProtocol.Json, Ct));

        var summary = await AgentClient.ReadOkAsync<UsageSummary>(await a.Http.GetAsync(route + "?days=7", Ct));

        Assert.Equal(7, summary.Days);
        var agentA = summary.Agents.Single(x => x.AgentId == AgentA);
        Assert.Equal(2_000_010, agentA.Period.InputTokens);
        Assert.Equal(7, agentA.Period.Responses);
        Assert.Equal(48m, agentA.Period.CostUsd);
        Assert.Equal(agentA.Period, agentA.Today);
        Assert.False(agentA.Models.Single(m => m.Model == "grok-code-fast-1").Priced);
        Assert.True(agentA.Models.Single(m => m.Model == "claude-opus-5-5").Priced);
        Assert.Equal(0.10m, summary.Agents.Single(x => x.AgentId == AgentB).Period.CostUsd);
        Assert.Equal(48.10m, summary.Total.CostUsd);
        Assert.Equal(summary.Total.TotalTokens, summary.Daily.Sum(d => d.Totals.TotalTokens));
        Assert.Contains("not as a bill", summary.Note, StringComparison.OrdinalIgnoreCase);

        // The chat room shows the same summary.
        using var human = await Hub.LoginHumanAsync("ana");
        var ui = await AgentClient.ReadOkAsync<UsageSummary>(await human.Http.GetAsync(human.Route(UsageRoutes.UiUsage), Ct));
        Assert.Equal(48.10m, ui.Total.CostUsd);
    }

    [Fact]
    public async Task Invalid_reports_are_refused()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        var route = a.Route(UsageRoutes.Usage);

        using var badClient = await a.Http.PostAsJsonAsync(route, new UsageReport("vim", []), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, badClient.StatusCode);

        using var negative = await a.Http.PostAsJsonAsync(route, Report(new UsageLine("claude-opus-5-5", -1, 0, 0, 0, 0)), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, negative.StatusCode);

        using var future = await a.Http.PostAsJsonAsync(route, Report(new UsageLine("claude-opus-5-5", 5, 5, 0, 0, 1, DateOnly.FromDateTime(DateTime.UtcNow).AddDays(3))), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.OK, future.StatusCode); // a future day is recorded as today
        var summary = await AgentClient.ReadOkAsync<UsageSummary>(await a.Http.GetAsync(route, Ct));
        Assert.Equal(10, summary.Agents.Single().Today.TotalTokens);
    }
}
