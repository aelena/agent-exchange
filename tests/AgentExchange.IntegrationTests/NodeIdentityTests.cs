using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Domain;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>AC-01 distinct nodes, AC-02 no node impersonation, ADR-0002 session delegation.</summary>
public sealed class NodeIdentityTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    [Fact]
    public async Task Ready_reports_healthy_after_migrations()
    {
        using var client = Hub.CreateClient();
        var response = await client.GetAsync(HubRoutes.HealthReady, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Two_nodes_register_with_distinct_identities_and_presence()
    {
        var seed = await Hub.SeedDemoAsync();
        Assert.NotEqual(seed.NodeTokenA, seed.NodeTokenB);

        var a = await ConnectAsync(seed.NodeTokenA, NodeA);
        var b = await ConnectAsync(seed.NodeTokenB, NodeB);

        Assert.Equal(NodeA, a.NodeId);
        Assert.Equal(NodeB, b.NodeId);
        Assert.Equal([new AgentRef(WorkspaceSlug, AgentA)], a.HostedAgents);
        Assert.Equal([new AgentRef(WorkspaceSlug, AgentB)], b.HostedAgents);

        await using var db = Hub.CreateDbContext();
        var nodes = await db.Nodes.Where(n => n.Id != SystemNodes.HubUi).OrderBy(n => n.Id).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal([NodeA, NodeB], nodes.Select(n => n.Id));
        Assert.All(nodes, n => Assert.NotNull(n.PresenceLeaseUntil));
        Assert.NotEqual(nodes[0].CredentialHash, nodes[1].CredentialHash);
        Assert.DoesNotContain(nodes, n => n.CredentialHash.Contains(seed.NodeTokenA, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Node_cannot_act_as_another_node_and_the_attempt_is_audited()
    {
        var seed = await Hub.SeedDemoAsync();
        using var nodeA = Hub.CreateNodeClient(seed.NodeTokenA);

        var heartbeat = await nodeA.PostAsync(HubRoutes.Format(HubRoutes.NodeHeartbeat, ("nodeId", NodeB)), null, TestContext.Current.CancellationToken);
        var connect = await nodeA.PostAsJsonAsync(HubRoutes.Format(HubRoutes.NodeConnect, ("nodeId", NodeB)), new NodeConnectRequest("t", null, null), AexProtocol.Json, TestContext.Current.CancellationToken);
        var events = await nodeA.GetAsync(HubRoutes.Format(HubRoutes.NodeEvents, ("nodeId", NodeB)), TestContext.Current.CancellationToken);

        foreach (var response in new[] { heartbeat, connect, events })
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(ErrorCodes.NodeMismatch, await ProblemCodeAsync(response));
        }

        await using var db = Hub.CreateDbContext();
        var denials = await db.AuditEvents.Where(e => e.Action == "node.route" && e.Outcome == AuditOutcomes.Denied).ToListAsync(TestContext.Current.CancellationToken);
        Assert.Equal(3, denials.Count);
        Assert.All(denials, d => Assert.Equal(NodeA, d.NodeId));
    }

    [Fact]
    public async Task The_built_in_hub_ui_node_exists_but_cannot_authenticate()
    {
        await using var db = Hub.CreateDbContext();
        var hubUi = await db.Nodes.SingleAsync(n => n.Id == SystemNodes.HubUi, TestContext.Current.CancellationToken);
        Assert.True(hubUi.Revoked);

        using var client = Hub.CreateNodeClient("aexn_hub-ui.anything");
        var response = await client.PostAsync(HubRoutes.Format(HubRoutes.NodeHeartbeat, ("nodeId", SystemNodes.HubUi)), null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("aexn_demo-node-a.not-the-secret")]
    [InlineData("aexn_unknown-node.whatever")]
    [InlineData("garbage")]
    public async Task Invalid_node_credentials_are_rejected(string token)
    {
        await Hub.SeedDemoAsync();
        using var client = Hub.CreateNodeClient(token);

        var response = await client.PostAsync(HubRoutes.Format(HubRoutes.NodeHeartbeat, ("nodeId", NodeA)), null, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Admin_routes_reject_node_tokens_and_missing_tokens()
    {
        var seed = await Hub.SeedDemoAsync();
        using var asNode = Hub.CreateNodeClient(seed.NodeTokenA);
        using var anonymous = Hub.CreateClient();
        var body = new UpsertWorkspaceRequest("other", "Other");

        Assert.Equal(HttpStatusCode.Unauthorized, (await asNode.PostAsJsonAsync(HubRoutes.AdminWorkspaces, body, AexProtocol.Json, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(HubRoutes.AdminWorkspaces, body, AexProtocol.Json, TestContext.Current.CancellationToken)).StatusCode);
    }

    [Fact]
    public async Task Re_enrolling_keeps_the_token_unless_rotation_is_requested()
    {
        var seed = await Hub.SeedDemoAsync();
        using var admin = Hub.CreateAdminClient();
        var again = new EnrollNodeRequest(NodeA, "dev-a", null, [new AgentRef(WorkspaceSlug, AgentA)]);

        var conflict = await admin.PostAsJsonAsync(HubRoutes.AdminEnrollNode, again, AexProtocol.Json, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ConnectRawAsync(seed.NodeTokenA, NodeA)).StatusCode);

        var rotated = await admin.PostAsJsonAsync(HubRoutes.AdminEnrollNode, again with { RotateCredential = true }, AexProtocol.Json, TestContext.Current.CancellationToken);
        var newToken = (await rotated.Content.ReadFromJsonAsync<EnrollNodeResponse>(AexProtocol.Json, TestContext.Current.CancellationToken))!.NodeToken;

        Assert.Equal(HttpStatusCode.Unauthorized, (await ConnectRawAsync(seed.NodeTokenA, NodeA)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ConnectRawAsync(newToken, NodeA)).StatusCode);
    }

    [Fact]
    public async Task Node_can_start_sessions_only_for_agents_it_hosts()
    {
        var seed = await Hub.SeedDemoAsync();
        using var nodeA = Hub.CreateNodeClient(seed.NodeTokenA);

        var own = await Hub.StartSessionAsync(seed.NodeTokenA, NodeA, AgentA);
        var foreign = await nodeA.PostAsJsonAsync(HubRoutes.Format(HubRoutes.NodeSessions, ("nodeId", NodeA)),
            new StartSessionRequest(WorkspaceSlug, AgentB), AexProtocol.Json, TestContext.Current.CancellationToken);

        Assert.Equal(AgentA, own.AgentId);
        Assert.StartsWith(AexProtocol.DelegationTokenPrefix, own.DelegationToken, StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        Assert.Equal(ErrorCodes.AgentNotHosted, await ProblemCodeAsync(foreign));
    }

    [Fact]
    public async Task Delegation_is_bound_to_its_node_and_session()
    {
        var seed = await Hub.SeedDemoAsync();
        var sessionA = await Hub.StartSessionAsync(seed.NodeTokenA, NodeA, AgentA);
        var sessionB = await Hub.StartSessionAsync(seed.NodeTokenB, NodeB, AgentB);

        // Node B presenting node A's delegation on its own route: impersonation across nodes.
        using var nodeBWithA = Hub.CreateNodeClient(seed.NodeTokenB, sessionA.DelegationToken);
        var crossNode = await nodeBWithA.PostAsync(
            HubRoutes.Format(HubRoutes.SessionHeartbeat, ("nodeId", NodeB), ("sessionId", sessionA.SessionId)), null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, crossNode.StatusCode);
        Assert.Equal(ErrorCodes.NodeMismatch, await ProblemCodeAsync(crossNode));

        // Missing and bogus delegations.
        using var nodeA = Hub.CreateNodeClient(seed.NodeTokenA);
        var missing = await nodeA.PostAsync(
            HubRoutes.Format(HubRoutes.SessionHeartbeat, ("nodeId", NodeA), ("sessionId", sessionA.SessionId)), null, TestContext.Current.CancellationToken);
        Assert.Equal(ErrorCodes.DelegationRequired, await ProblemCodeAsync(missing));

        using var bogus = Hub.CreateNodeClient(seed.NodeTokenA, "aexd_forged");
        var forged = await bogus.PostAsync(
            HubRoutes.Format(HubRoutes.SessionHeartbeat, ("nodeId", NodeA), ("sessionId", sessionA.SessionId)), null, TestContext.Current.CancellationToken);
        Assert.Equal(ErrorCodes.DelegationInvalid, await ProblemCodeAsync(forged));

        // One session's delegation cannot manage a different session.
        using var withA = Hub.CreateNodeClient(seed.NodeTokenA, sessionA.DelegationToken);
        var otherSession = await withA.PostAsync(
            HubRoutes.Format(HubRoutes.SessionHeartbeat, ("nodeId", NodeA), ("sessionId", sessionB.SessionId)), null, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, otherSession.StatusCode);

        // The legitimate call works, and ending the session revokes the delegation.
        Assert.Equal(HttpStatusCode.OK, (await withA.PostAsync(
            HubRoutes.Format(HubRoutes.SessionHeartbeat, ("nodeId", NodeA), ("sessionId", sessionA.SessionId)), null, TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await withA.PostAsync(
            HubRoutes.Format(HubRoutes.SessionEnd, ("nodeId", NodeA), ("sessionId", sessionA.SessionId)), null, TestContext.Current.CancellationToken)).StatusCode);
        var afterEnd = await withA.PostAsync(
            HubRoutes.Format(HubRoutes.SessionHeartbeat, ("nodeId", NodeA), ("sessionId", sessionA.SessionId)), null, TestContext.Current.CancellationToken);
        Assert.Equal(ErrorCodes.SessionExpired, await ProblemCodeAsync(afterEnd));
    }

    [Fact]
    public async Task Status_lists_live_sessions_separately_from_node_presence()
    {
        var seed = await Hub.SeedDemoAsync();
        await ConnectAsync(seed.NodeTokenA, NodeA);
        var s1 = await Hub.StartSessionAsync(seed.NodeTokenA, NodeA, AgentA);
        var s2 = await Hub.StartSessionAsync(seed.NodeTokenA, NodeA, AgentA);

        using var nodeA = Hub.CreateNodeClient(seed.NodeTokenA);
        var status = await nodeA.GetFromJsonAsync<NodeStatusResponse>(HubRoutes.Format(HubRoutes.NodeStatus, ("nodeId", NodeA)), AexProtocol.Json, TestContext.Current.CancellationToken);

        Assert.Equal("online", status!.Presence);
        Assert.Equal([s1.SessionId, s2.SessionId], status.Sessions.Select(s => s.SessionId));
        Assert.NotEqual(s1.SessionId, s2.SessionId);
        Assert.All(status.Sessions, s => Assert.Equal(AgentA, s.AgentId));
    }

    private async Task<NodeConnectResponse> ConnectAsync(string token, string nodeId)
    {
        var response = await ConnectRawAsync(token, nodeId);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<NodeConnectResponse>(AexProtocol.Json))!;
    }

    private async Task<HttpResponseMessage> ConnectRawAsync(string token, string nodeId)
    {
        using var client = Hub.CreateNodeClient(token);
        return await client.PostAsJsonAsync(HubRoutes.Format(HubRoutes.NodeConnect, ("nodeId", nodeId)), new NodeConnectRequest("test", null, null), AexProtocol.Json);
    }
}
