using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Domain;
using AgentExchange.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// ADR-0004 / PROTOCOL §9: the room read model (oversight, paging), human posts with mentions, <c>@all</c>
/// (M3-UI-3), replies, <c>fromKind</c> attribution and workspace isolation.
/// </summary>
public sealed class ChatRoomMessagingTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private const string OtherWorkspace = "other-team";
    private const string OtherAgent = "other/claude-x";

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_mention_reaches_only_that_agent_as_an_action_request_from_the_human()
    {
        var (a, b) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");

        var sent = await human.PostAsync("@demo/claude-b please run the contract tests\nand report back with the results.");

        var got = Assert.Single((await b.InboxAsync()).Messages);
        Assert.Equal(sent.MessageId, got.MessageId);
        Assert.Equal("human/antonio", got.FromAgentId);
        Assert.Equal(ParticipantKinds.Human, got.FromKind);
        Assert.Equal(SystemNodes.HubUi, got.FromNodeId);
        Assert.Equal(MessageTypes.ActionRequest, got.Type);
        Assert.Equal("@demo/claude-b please run the contract tests", got.Subject);
        Assert.Equal("@demo/claude-b please run the contract tests\nand report back with the results.", got.Body);
        Assert.Equal([AgentB], got.To);
        Assert.Empty((await a.InboxAsync()).Messages);

        // The action request is an open loop for B until B replies; B's reply reaches the human.
        var loops = await AgentClient.ReadOkAsync<OpenLoopsResponse>(await b.Http.GetAsync(b.Route(HubRoutes.OpenLoops), Ct));
        Assert.Equal(sent.MessageId, Assert.Single(loops.AwaitingYou).MessageId);
        var answer = await b.ReplyAsync(sent.ThreadId, new ReplyRequest(sent.MessageId, "Done: 42 passed.", Type: MessageTypes.Result));
        var thread = await human.ThreadAsync(sent.ThreadId);
        Assert.Equal([sent.MessageId, answer.MessageId], thread.Messages.Select(m => m.MessageId));
        Assert.Equal(["human/antonio"], thread.Messages[1].To);
        Assert.Equal(ParticipantKinds.Agent, thread.Messages[1].FromKind);

        // Short names resolve when unambiguous, and several mentions make several recipients.
        var both = await human.PostAsync("@claude-a and @claude-b: pair on DEMO-142, please.");
        var room = await human.RoomAsync();
        var last = room.Messages[^1];
        Assert.Equal(both.MessageId, last.MessageId);
        Assert.Equal([AgentA, AgentB], last.To);
        Assert.Equal(MessageTypes.ActionRequest, last.Type);
    }

    [Fact]
    public async Task Unknown_or_ambiguous_mentions_are_rejected_and_nothing_is_sent()
    {
        var (_, b) = await StartPairAsync();
        using var admin = Hub.CreateAdminClient();
        await admin.PostAsJsonAsync(HubRoutes.AdminAgents, new UpsertAgentRequest(WorkspaceSlug, "ops/claude-b", "dev-c", "claude-code", [], []), AexProtocol.Json, Ct);
        using var human = await Hub.LoginHumanAsync("antonio");

        var unknown = await human.PostRawAsync(new HumanPostRequest("@demo/nobody hello"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Equal(ErrorCodes.ValidationFailed, await ProblemCodeAsync(unknown));

        var ambiguous = await human.PostRawAsync(new HumanPostRequest("@claude-b which one?"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, ambiguous.StatusCode);

        var blank = await human.PostRawAsync(new HumanPostRequest("   "));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, blank.StatusCode);

        // An e-mail address is not a mention.
        var email = await human.PostAsync("ping me at antonio@example.com if blocked");
        Assert.Contains(AgentB, (await human.RoomAsync()).Messages.Single(m => m.MessageId == email.MessageId).To);
        Assert.Single((await b.InboxAsync()).Messages);
    }

    [Fact]
    public async Task A_post_without_mentions_reaches_everyone_in_the_workspace_and_nobody_outside_it()
    {
        var (a, b) = await StartPairAsync();
        var otherNode = await SeedOtherWorkspaceAsync();
        using var outsider = await Hub.StartAgentInAsync(otherNode, "other-node", OtherAgent, OtherWorkspace);
        using var human = await Hub.LoginHumanAsync("antonio");
        using var colleague = await Hub.LoginHumanAsync("maria");
        using var otherHuman = await Hub.LoginHumanAsync("olga", OtherWorkspace);

        var sent = await human.PostAsync("Standup in 5 minutes. Please push what you have.");

        foreach (var agent in new[] { a, b })
        {
            var got = Assert.Single((await agent.InboxAsync()).Messages);
            Assert.Equal(sent.MessageId, got.MessageId);
            Assert.Equal(MessageTypes.Information, got.Type);
            Assert.Equal(ParticipantKinds.Human, got.FromKind);
        }

        var message = (await human.RoomAsync()).Messages.Single();
        Assert.Equal([AgentA, AgentB, "human/maria"], message.To);
        Assert.Equal("Standup in 5 minutes. Please push what you have.", message.Subject);
        Assert.Empty((await outsider.InboxAsync()).Messages);
        Assert.Empty((await otherHuman.RoomAsync()).Messages);
        Assert.Single((await colleague.RoomAsync()).Messages);
    }

    [Fact]
    public async Task Agents_can_address_at_all_too()
    {
        var (a, b) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");

        var sent = await a.SendAsync(new SendMessageRequest([Recipients.All], "Heads-up", "Deploying the API now."));

        Assert.Equal(sent.MessageId, Assert.Single((await b.InboxAsync()).Messages).MessageId);
        Assert.Empty((await a.InboxAsync()).Messages);
        var seen = (await human.RoomAsync()).Messages.Single();
        Assert.Equal([AgentB, "human/antonio"], seen.To);
        Assert.Equal(ParticipantKinds.Agent, seen.FromKind);

        // Alone in a workspace, @all matches nobody.
        var lonelyNode = await SeedOtherWorkspaceAsync();
        using var lonely = await Hub.StartAgentInAsync(lonelyNode, "other-node", OtherAgent, OtherWorkspace);
        var nobody = await lonely.SendRawAsync(new SendMessageRequest([Recipients.All], "Hello?", "Anyone?"), "k1");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, nobody.StatusCode);
    }

    [Fact]
    public async Task A_human_replies_in_any_thread_of_the_workspace_through_oversight()
    {
        var (a, b) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");
        var question = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-142 API contract", "Scores 0..1?", MessageTypes.Question, "DEMO-142"));

        // The human is not a participant, yet sees the whole thread.
        var thread = await human.ThreadAsync(question.ThreadId);
        Assert.Equal(question.MessageId, Assert.Single(thread.Messages).MessageId);

        var reply = await human.PostAsync("Yes, 0..1. That is decided.", question.MessageId);
        Assert.Equal(question.ThreadId, reply.ThreadId);

        foreach (var agent in new[] { a, b })
        {
            var got = (await agent.InboxAsync()).Messages.Single(m => m.MessageId == reply.MessageId);
            Assert.Equal(question.MessageId, got.InReplyToId);
            Assert.Equal("DEMO-142 API contract", got.Subject);
            Assert.Equal("DEMO-142", got.WorkItemKey);
            Assert.Equal(MessageTypes.Answer, got.Type);
            Assert.Equal(ParticipantKinds.Human, got.FromKind);
        }

        // A reply with a mention narrows the audience and becomes an action request.
        var nudge = await human.PostAsync("@claude-b please confirm in the PR.", question.MessageId);
        var nudged = (await human.ThreadAsync(question.ThreadId)).Messages.Single(m => m.MessageId == nudge.MessageId);
        Assert.Equal([AgentB], nudged.To);
        Assert.Equal(MessageTypes.ActionRequest, nudged.Type);

        var missing = await human.PostRawAsync(new HumanPostRequest("hello", Guid.NewGuid()));
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    [Fact]
    public async Task Posts_are_audited_and_idempotent_per_key()
    {
        var (_, b) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");

        using var request = new HttpRequestMessage(HttpMethod.Post, human.Route(M3Routes.UiMessages))
        {
            Content = JsonContent.Create(new HumanPostRequest("@claude-b once only"), options: AexProtocol.Json),
        };
        request.Headers.Add(AexHeaders.IdempotencyKey, "post-1");
        var first = await AgentClient.ReadOkAsync<SendMessageResponse>(await human.Http.SendAsync(request, Ct));
        using var again = new HttpRequestMessage(HttpMethod.Post, human.Route(M3Routes.UiMessages))
        {
            Content = JsonContent.Create(new HumanPostRequest("@claude-b once only"), options: AexProtocol.Json),
        };
        again.Headers.Add(AexHeaders.IdempotencyKey, "post-1");
        var second = await AgentClient.ReadOkAsync<SendMessageResponse>(await human.Http.SendAsync(again, Ct));
        Assert.Equal(first.MessageId, second.MessageId);
        Assert.True(second.Replayed);
        Assert.Single((await b.InboxAsync()).Messages);

        await using var db = Hub.CreateDbContext();
        var audit = await db.AuditEvents.SingleAsync(e => e.Action == "message.send", Ct);
        Assert.Equal(SystemNodes.HubUi, audit.NodeId);
        Assert.DoesNotContain("once only", audit.Detail ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, await db.Events.CountAsync(e => e.Type == EventTypes.MessageDelivered, Ct));
    }

    [Fact]
    public async Task The_room_pages_backwards_and_forwards_by_message_cursor()
    {
        var (a, _) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");
        var ids = new List<Guid>();
        for (var i = 1; i <= 5; i++)
        {
            ids.Add((await a.SendAsync(new SendMessageRequest([AgentB], $"msg {i}", $"body {i}"))).MessageId);
        }

        var newest = await human.RoomAsync("?limit=2");
        Assert.Equal(ids[3..], newest.Messages.Select(m => m.MessageId));
        Assert.NotNull(newest.PreviousCursor);
        Assert.NotNull(newest.NextCursor);

        var older = await human.RoomAsync($"?limit=2&before={newest.PreviousCursor}");
        Assert.Equal(ids[1..3], older.Messages.Select(m => m.MessageId));
        var oldest = await human.RoomAsync($"?limit=2&before={older.PreviousCursor}");
        Assert.Equal(ids[..1], oldest.Messages.Select(m => m.MessageId));
        Assert.Null(oldest.PreviousCursor);

        var forward = await human.RoomAsync($"?limit=3&after={oldest.NextCursor}");
        Assert.Equal(ids[1..4], forward.Messages.Select(m => m.MessageId));
        var caughtUp = await human.RoomAsync($"?after={newest.NextCursor}");
        Assert.Empty(caughtUp.Messages);
        Assert.Equal(newest.NextCursor, caughtUp.NextCursor);

        Assert.Equal(HttpStatusCode.BadRequest, (await human.RoomRawAsync("?after=garbage")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await human.RoomRawAsync($"?after={newest.NextCursor}&before={newest.PreviousCursor}")).StatusCode);
    }

    [Fact]
    public async Task Participants_show_presence_nodes_and_claims_and_workspaces_are_isolated()
    {
        var (a, _) = await StartPairAsync();
        await SeedOtherWorkspaceAsync();
        using var human = await Hub.LoginHumanAsync("antonio");
        await Hub.CreateHumanAsync("maria");
        await a.ClaimAsync("DEMO-142");

        var people = await human.ParticipantsAsync();
        Assert.Equal([AgentA, AgentB, "human/antonio", "human/maria"], people.Select(p => p.AgentId));
        var claimant = people.Single(p => p.AgentId == AgentA);
        Assert.True(claimant.Online);
        Assert.Equal([NodeA], claimant.Nodes);
        Assert.Equal("DEMO-142", Assert.Single(claimant.Claims).WorkItemKey);
        Assert.Equal(ParticipantKinds.Agent, claimant.Kind);
        Assert.True(people.Single(p => p.AgentId == "human/antonio") is { Online: true, Kind: ParticipantKinds.Human } me && me.Nodes.SequenceEqual([SystemNodes.HubUi]));
        Assert.False(people.Single(p => p.AgentId == "human/maria").Online);

        // Not a member of other-team: every room route refuses, and the denial is audited.
        using var elsewhere = new HumanClient(human.Http, OtherWorkspace);
        foreach (var response in new[]
        {
            await elsewhere.RoomRawAsync(),
            await elsewhere.ParticipantsRawAsync(),
            await elsewhere.PostRawAsync(new HumanPostRequest("hello")),
            await human.Http.GetAsync(elsewhere.Route(M3Routes.UiStream), Ct),
        })
        {
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
            Assert.Equal(ErrorCodes.WorkspaceForbidden, await ProblemCodeAsync(response));
        }

        await using var db = Hub.CreateDbContext();
        Assert.True(await db.AuditEvents.AnyAsync(e => e.Action == "ui.resolve" && e.Outcome == AuditOutcomes.Denied, Ct));
    }

    private async Task<(AgentClient A, AgentClient B)> StartPairAsync()
    {
        var seed = await Hub.SeedDemoAsync();
        return (await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA), await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB));
    }

    private async Task<string> SeedOtherWorkspaceAsync()
    {
        using var admin = Hub.CreateAdminClient();
        (await admin.PostAsJsonAsync(HubRoutes.AdminWorkspaces, new UpsertWorkspaceRequest(OtherWorkspace, "Other"), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        (await admin.PostAsJsonAsync(HubRoutes.AdminAgents, new UpsertAgentRequest(OtherWorkspace, OtherAgent, "dev-x", "claude-code", [], []), AexProtocol.Json, Ct)).EnsureSuccessStatusCode();
        var enroll = await admin.PostAsJsonAsync(HubRoutes.AdminEnrollNode,
            new EnrollNodeRequest("other-node", "dev-x", null, [new AgentRef(OtherWorkspace, OtherAgent)]), AexProtocol.Json, Ct);
        return (await AgentClient.ReadOkAsync<EnrollNodeResponse>(enroll)).NodeToken;
    }
}

public static class OtherWorkspaceExtensions
{
    public static async Task<AgentClient> StartAgentInAsync(this HubFactory hub, string nodeToken, string nodeId, string agentId, string workspace)
    {
        using var node = hub.CreateNodeClient(nodeToken);
        var response = await node.PostAsJsonAsync(HubRoutes.Format(HubRoutes.NodeSessions, ("nodeId", nodeId)),
            new StartSessionRequest(workspace, agentId), AexProtocol.Json);
        var session = await AgentClient.ReadOkAsync<StartSessionResponse>(response);
        return new AgentClient(hub.CreateNodeClient(nodeToken, session.DelegationToken), session, workspace);
    }
}
