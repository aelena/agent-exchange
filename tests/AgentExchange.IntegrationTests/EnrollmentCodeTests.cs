using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Domain;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Time.Testing;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>PROTOCOL §11: single-use, expiring enrollment codes for Nodes on other machines (M3 track F).</summary>
public sealed class EnrollmentCodeTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private const string RemoteNode = "remote-node-b";

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    protected override void ConfigureServices(IServiceCollection services)
    {
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(_clock);
    }

    [Fact]
    public async Task A_code_redeems_once_for_a_working_node_token_and_the_hub_stores_only_its_hash()
    {
        await Hub.SeedDemoAsync();
        var issued = await IssueAsync(RemoteNode, AgentB);
        Assert.StartsWith(EnrollmentCodeFormat.Prefix, issued.Code, StringComparison.Ordinal);
        Assert.Equal(_clock.GetUtcNow().AddHours(24), issued.ExpiresAt);

        var redeemed = await RedeemOkAsync(RemoteNode, issued.Code);
        Assert.Equal(RemoteNode, redeemed.NodeId);
        Assert.StartsWith(AexProtocol.NodeTokenPrefix + RemoteNode + ".", redeemed.NodeToken, StringComparison.Ordinal);
        Assert.Equal([new AgentRef(WorkspaceSlug, AgentB)], redeemed.AllowedAgents);

        // The token works: the node can start a session for its allowed agent.
        var session = await Hub.StartSessionAsync(redeemed.NodeToken, RemoteNode, AgentB);
        Assert.Equal(AgentB, session.AgentId);

        // Second use of the same code is refused.
        var again = await RedeemAsync(RemoteNode, issued.Code);
        await AssertInvalidAsync(again);

        await using var db = Hub.CreateDbContext();
        var stored = await db.EnrollmentCodes.SingleAsync(c => c.NodeId == RemoteNode, Ct);
        Assert.NotNull(stored.RedeemedAt);
        Assert.DoesNotContain(issued.Code, stored.CodeHash, StringComparison.Ordinal);
        Assert.Equal(64, stored.CodeHash.Length);
    }

    [Fact]
    public async Task An_expired_code_is_refused()
    {
        await Hub.SeedDemoAsync();
        var issued = await IssueAsync(RemoteNode, AgentB, ttlHours: 2);

        _clock.Advance(TimeSpan.FromHours(2) + TimeSpan.FromSeconds(1));

        await AssertInvalidAsync(await RedeemAsync(RemoteNode, issued.Code));
    }

    [Fact]
    public async Task A_code_is_bound_to_its_node()
    {
        await Hub.SeedDemoAsync();
        var issued = await IssueAsync(RemoteNode, AgentB);

        await AssertInvalidAsync(await RedeemAsync(NodeA, issued.Code));

        // The failed attempt did not burn the code for the right node.
        await RedeemOkAsync(RemoteNode, issued.Code);
    }

    [Fact]
    public async Task A_new_code_invalidates_earlier_unredeemed_codes_and_redeeming_rotates_the_old_token()
    {
        var seed = await Hub.SeedDemoAsync();

        // Existing node B (already has a token): issuing codes does not touch the current credential...
        var first = await IssueAsync(NodeB, AgentB);
        var second = await IssueAsync(NodeB, AgentB);
        using (var stillValid = Hub.CreateNodeClient(seed.NodeTokenB))
        {
            var status = await stillValid.GetAsync(HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", NodeB)), Ct);
            Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        }

        await AssertInvalidAsync(await RedeemAsync(NodeB, first.Code));
        var redeemed = await RedeemOkAsync(NodeB, second.Code);

        // ...but redeeming rotates it: the old token stops working, the new one works.
        using var oldClient = Hub.CreateNodeClient(seed.NodeTokenB);
        var denied = await oldClient.GetAsync(HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", NodeB)), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var newClient = Hub.CreateNodeClient(redeemed.NodeToken);
        var ok = await newClient.GetAsync(HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", NodeB)), Ct);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task Issuing_updates_the_allowed_agents_like_enrollment_and_validates_input()
    {
        await Hub.SeedDemoAsync();
        await IssueAsync(RemoteNode, AgentA, AgentB);
        await using (var db = Hub.CreateDbContext())
        {
            var node = await db.Nodes.Include(n => n.Enrollments).SingleAsync(n => n.Id == RemoteNode, Ct);
            Assert.Equal(2, node.Enrollments.Count);
            Assert.Equal("remote laptop", node.DeviceAlias);
        }

        using var admin = Hub.CreateAdminClient();
        var tooLong = await admin.PostAsJsonAsync(M3Routes.AdminEnrollmentCodes,
            new CreateEnrollmentCodeRequest(RemoteNode, "dev-b", null, [new AgentRef(WorkspaceSlug, AgentB)], EnrollmentCodeFormat.MaxTtlHours + 1), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        var unknownAgent = await admin.PostAsJsonAsync(M3Routes.AdminEnrollmentCodes,
            new CreateEnrollmentCodeRequest(RemoteNode, "dev-b", null, [new AgentRef(WorkspaceSlug, "demo/nobody")]), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknownAgent.StatusCode);

        var systemNode = await admin.PostAsJsonAsync(M3Routes.AdminEnrollmentCodes,
            new CreateEnrollmentCodeRequest(SystemNodes.HubUi, "dev-b", null, [new AgentRef(WorkspaceSlug, AgentB)]), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, systemNode.StatusCode);

        using var anonymous = Hub.CreateClient();
        var noAdmin = await anonymous.PostAsJsonAsync(M3Routes.AdminEnrollmentCodes,
            new CreateEnrollmentCodeRequest(RemoteNode, "dev-b", null, [new AgentRef(WorkspaceSlug, AgentB)]), AexProtocol.Json, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, noAdmin.StatusCode);
    }

    [Fact]
    public async Task Malformed_and_unknown_codes_get_the_same_answer_and_every_attempt_is_audited()
    {
        await Hub.SeedDemoAsync();
        var issued = await IssueAsync(RemoteNode, AgentB);

        await AssertInvalidAsync(await RedeemAsync(RemoteNode, "not-a-code"));
        await AssertInvalidAsync(await RedeemAsync(RemoteNode, EnrollmentCodeFormat.Prefix + "unknown"));
        await AssertInvalidAsync(await RedeemAsync("", ""));
        await RedeemOkAsync(RemoteNode, issued.Code);

        await using var db = Hub.CreateDbContext();
        var audits = await db.AuditEvents.Where(e => e.Action == EnrollmentCodeService.RedeemAction).ToListAsync(Ct);
        Assert.Equal(3, audits.Count(a => a.Outcome == AuditOutcomes.Denied));
        Assert.Single(audits, a => a.Outcome == AuditOutcomes.Allowed && a.NodeId == RemoteNode);
        Assert.Single(await db.AuditEvents.Where(e => e.Action == EnrollmentCodeService.IssueAction).ToListAsync(Ct));
        Assert.All(audits, a => Assert.DoesNotContain(issued.Code, a.Detail ?? string.Empty, StringComparison.Ordinal));
    }

    private async Task<EnrollmentCodeResponse> IssueAsync(string nodeId, params string[] agents) => await IssueAsync(nodeId, agents, 24);

    private async Task<EnrollmentCodeResponse> IssueAsync(string nodeId, string agent, int ttlHours) => await IssueAsync(nodeId, [agent], ttlHours);

    private async Task<EnrollmentCodeResponse> IssueAsync(string nodeId, string[] agents, int ttlHours)
    {
        using var admin = Hub.CreateAdminClient();
        var response = await admin.PostAsJsonAsync(M3Routes.AdminEnrollmentCodes,
            new CreateEnrollmentCodeRequest(nodeId, "dev-b", "remote laptop", agents.Select(a => new AgentRef(WorkspaceSlug, a)).ToList(), ttlHours),
            AexProtocol.Json, Ct);
        return await AgentClient.ReadOkAsync<EnrollmentCodeResponse>(response);
    }

    private async Task<HttpResponseMessage> RedeemAsync(string nodeId, string code)
    {
        using var anonymous = Hub.CreateClient();
        return await anonymous.PostAsJsonAsync(M3Routes.NodeRedeem, new RedeemEnrollmentRequest(nodeId, code), AexProtocol.Json, Ct);
    }

    private async Task<EnrollNodeResponse> RedeemOkAsync(string nodeId, string code) =>
        await AgentClient.ReadOkAsync<EnrollNodeResponse>(await RedeemAsync(nodeId, code));

    private static async Task AssertInvalidAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>(AexProtocol.Json, Ct);
        Assert.Equal(M3ErrorCodes.EnrollmentCodeInvalid, problem?.GetValueOrDefault("code")?.ToString());
        Assert.Equal(EnrollmentCodeService.InvalidDetail, problem?.GetValueOrDefault("detail")?.ToString());
    }
}

/// <summary>The anonymous redeem route is rate-limited per client IP.</summary>
public sealed class EnrollmentRedeemRateLimitTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    protected override void ConfigureServices(IServiceCollection services) =>
        services.PostConfigure<HubOptions>(o => o.RedeemRequestsPerMinutePerIp = 3);

    [Fact]
    public async Task Redeem_attempts_beyond_the_per_ip_limit_get_429()
    {
        using var anonymous = Hub.CreateClient();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 5; i++)
        {
            var response = await anonymous.PostAsJsonAsync(M3Routes.NodeRedeem,
                new RedeemEnrollmentRequest("guess-node", EnrollmentCodeFormat.Prefix + i), AexProtocol.Json, TestContext.Current.CancellationToken);
            statuses.Add(response.StatusCode);
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], statuses);
    }
}
