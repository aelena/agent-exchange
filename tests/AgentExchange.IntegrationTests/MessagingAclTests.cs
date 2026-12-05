using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Domain;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>AC-11 session ACL on the PROTOCOL §2.2 routes.</summary>
public sealed class MessagingAclTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private const string AgentC = "demo/claude-c";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Inbox_is_the_sessions_own_agents_and_another_nodes_delegation_is_refused()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        var toB = await a.SendAsync(new SendMessageRequest([AgentB], "for B", "x"));
        var toA = await b.SendAsync(new SendMessageRequest([AgentA], "for A", "y"));

        Assert.Equal([toB.MessageId], (await b.InboxAsync()).Messages.Select(m => m.MessageId));
        Assert.Equal([toA.MessageId], (await a.InboxAsync()).Messages.Select(m => m.MessageId));

        // Node B presenting A's delegation (hosted by node A) is an impersonation attempt.
        using var forged = new AgentClient(Hub.CreateNodeClient(seed.NodeTokenB, a.Session.DelegationToken), a.Session);
        var response = await forged.InboxRawAsync();
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal(ErrorCodes.NodeMismatch, await ProblemCodeAsync(response));

        // No delegation at all.
        using var bare = new AgentClient(Hub.CreateNodeClient(seed.NodeTokenB), b.Session);
        var none = await bare.InboxRawAsync();
        Assert.Equal(HttpStatusCode.Unauthorized, none.StatusCode);
        Assert.Equal(ErrorCodes.DelegationRequired, await ProblemCodeAsync(none));

        // No node token.
        using var anonymous = Hub.CreateClient();
        var anon = await anonymous.GetAsync(a.Route(HubRoutes.Inbox), Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
    }

    [Fact]
    public async Task Non_participants_and_non_recipients_are_refused()
    {
        var seed = await Hub.SeedDemoAsync();
        await Hub.EnrollAgentsAsync(NodeB, "dev-b", AgentB, AgentC);
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        using var c = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentC);
        var sent = await a.SendAsync(new SendMessageRequest([AgentB], "A to B", "private"));

        await ExpectAsync(await c.ThreadRawAsync(sent.ThreadId), HttpStatusCode.Forbidden, ErrorCodes.NotParticipant);
        await ExpectAsync(await c.ReplyRawAsync(sent.ThreadId, new ReplyRequest(sent.MessageId, "butting in"), "k1"), HttpStatusCode.Forbidden, ErrorCodes.NotParticipant);
        await ExpectAsync(await c.SendRawAsync(new SendMessageRequest([AgentA], "x", "y", ThreadId: sent.ThreadId), "k2"), HttpStatusCode.Forbidden, ErrorCodes.NotParticipant);
        await ExpectAsync(await c.ReadRawAsync(sent.MessageId), HttpStatusCode.Forbidden, ErrorCodes.NotRecipient);
        await ExpectAsync(await c.AckRawAsync(sent.MessageId), HttpStatusCode.Forbidden, ErrorCodes.NotRecipient);
        Assert.Empty((await c.InboxAsync()).Messages);

        // The sender participates in the thread but did not receive the message.
        await ExpectAsync(await a.AckRawAsync(sent.MessageId), HttpStatusCode.Forbidden, ErrorCodes.NotRecipient);
        await ExpectAsync(await a.ReadRawAsync(sent.MessageId), HttpStatusCode.Forbidden, ErrorCodes.NotRecipient);

        // Unknown ids are 404 (the reply route's parent is a body reference: 422).
        await ExpectAsync(await b.ThreadRawAsync(Guid.NewGuid()), HttpStatusCode.NotFound, ErrorCodes.NotFound);
        await ExpectAsync(await b.AckRawAsync(Guid.NewGuid()), HttpStatusCode.NotFound, ErrorCodes.NotFound);
        await ExpectAsync(await b.ReplyRawAsync(sent.ThreadId, new ReplyRequest(Guid.NewGuid(), "x"), "k3"), HttpStatusCode.UnprocessableEntity, ErrorCodes.ValidationFailed);

        // Once C is addressed in the thread, it becomes a participant.
        var reply = await b.ReplyAsync(sent.ThreadId, new ReplyRequest(sent.MessageId, "looping in C", [AgentA, AgentC]));
        Assert.Equal(2, (await c.ThreadAsync(sent.ThreadId)).Messages.Count);
        await c.AckAsync(reply.MessageId);

        await using var db = Hub.CreateDbContext();
        var denials = await db.AuditEvents.Where(e => e.Outcome == AuditOutcomes.Denied).Select(e => e.Action).ToListAsync(Ct);
        Assert.Contains("thread.read", denials);
        Assert.Contains("message.ack", denials);
        Assert.Empty(await db.MessageRecipients.Where(r => r.MessageId == sent.MessageId && r.AckedAt != null).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_session_cannot_use_another_workspaces_routes()
    {
        var seed = await Hub.SeedDemoAsync();
        using var admin = Hub.CreateAdminClient();
        (await admin.PostAsJsonAsync(HubRoutes.AdminWorkspaces, new UpsertWorkspaceRequest("other-ws", "Other"), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync(HubRoutes.AdminAgents, new UpsertAgentRequest("other-ws", "other/agent", "dev-x", "claude-code", [], []), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync(HubRoutes.AdminWorkItems, new UpsertWorkItemRequest("other-ws", "OTHER-1", "t"), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        using var foreign = new AgentClient(Hub.CreateNodeClient(seed.NodeTokenB, b.Session.DelegationToken), b.Session, "other-ws");

        var responses = new[]
        {
            await foreign.InboxRawAsync(),
            await foreign.Http.GetAsync(foreign.Route(HubRoutes.Agents), Ct),
            await foreign.Http.GetAsync(foreign.Route(HubRoutes.WorkItems), Ct),
            await foreign.WorkContextRawAsync("OTHER-1"),
            await foreign.SendRawAsync(new SendMessageRequest(["other/agent"], "s", "b"), "k"),
            await foreign.ClaimRawAsync("OTHER-1", new ClaimRequest(), "k"),
            await foreign.AckRawAsync(Guid.NewGuid()),
        };

        foreach (var response in responses)
        {
            await ExpectAsync(response, HttpStatusCode.Forbidden, ErrorCodes.WorkspaceForbidden);
        }

        await using var db = Hub.CreateDbContext();
        Assert.Equal(0, await db.Messages.CountAsync(Ct));
        Assert.Equal(0, await db.Claims.CountAsync(Ct));
    }

    private static async Task ExpectAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal(code, await ProblemCodeAsync(response));
    }
}
