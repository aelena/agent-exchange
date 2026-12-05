using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>M2.5: message types (answer, proposal), reply defaults, and open-loop tracking.</summary>
public sealed class ConversationSemanticsTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(MessageTypes.Answer)]
    [InlineData(MessageTypes.Proposal)]
    public async Task New_types_are_accepted(string type)
    {
        var (a, _) = await StartPairAsync();

        var sent = await a.SendAsync(new SendMessageRequest([AgentB], "subject", "body", type));
        var thread = await a.ThreadAsync(sent.ThreadId);

        Assert.Equal(type, thread.Messages.Single().Type);
    }

    [Fact]
    public async Task Unknown_types_list_the_allowed_values()
    {
        var (a, _) = await StartPairAsync();

        var response = await a.SendRawAsync(new SendMessageRequest([AgentB], "subject", "body", "reply"), "k-unknown-type");

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>(AexProtocol.Json, Ct);
        Assert.Contains("answer", problem!["detail"]!.ToString(), StringComparison.Ordinal);
        Assert.Contains("proposal", problem["detail"]!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(MessageTypes.Question, MessageTypes.Answer)]
    [InlineData(MessageTypes.Proposal, MessageTypes.Answer)]
    [InlineData(MessageTypes.ActionRequest, MessageTypes.Information)]
    [InlineData(MessageTypes.Information, MessageTypes.Information)]
    public async Task Reply_type_defaults_from_the_parent(string parentType, string expectedReplyType)
    {
        var (a, b) = await StartPairAsync();
        var parent = await a.SendAsync(new SendMessageRequest([AgentB], "subject", "body", parentType));

        await b.ReplyAsync(parent.ThreadId, new ReplyRequest(parent.MessageId, "reply"));
        var reply = (await a.ThreadAsync(parent.ThreadId)).Messages[^1];

        Assert.Equal(expectedReplyType, reply.Type);
    }

    [Fact]
    public async Task Explicit_reply_type_wins_over_the_default()
    {
        var (a, b) = await StartPairAsync();
        var parent = await a.SendAsync(new SendMessageRequest([AgentB], "subject", "body", MessageTypes.Question));

        await b.ReplyAsync(parent.ThreadId, new ReplyRequest(parent.MessageId, "counter-proposal", Type: MessageTypes.Proposal));

        Assert.Equal(MessageTypes.Proposal, (await a.ThreadAsync(parent.ThreadId)).Messages[^1].Type);
    }

    [Fact]
    public async Task Open_loops_track_unanswered_questions_in_both_directions_until_a_reply()
    {
        var (a, b) = await StartPairAsync();
        var question = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-142 scoring", "How are scores normalised?", MessageTypes.Question, "DEMO-142"));
        await a.SendAsync(new SendMessageRequest([AgentB], "FYI", "no reply needed", MessageTypes.Information));

        var loopsA = await OpenLoopsAsync(a);
        var loopsB = await OpenLoopsAsync(b);

        var waiting = Assert.Single(loopsA.AwaitingOthers);
        Assert.Equal(question.MessageId, waiting.MessageId);
        Assert.Equal("DEMO-142 scoring", waiting.Subject);
        Assert.Equal([AgentB], waiting.To);
        Assert.Equal("DEMO-142", waiting.WorkItemKey);
        Assert.Empty(loopsA.AwaitingYou);
        Assert.Equal(question.MessageId, Assert.Single(loopsB.AwaitingYou).MessageId);
        Assert.Empty(loopsB.AwaitingOthers);

        // Reading and acking do not close a loop; replying does.
        await b.MarkReadAsync(question.MessageId);
        await b.AckAsync(question.MessageId);
        Assert.Single((await OpenLoopsAsync(b)).AwaitingYou);

        await b.ReplyAsync(question.ThreadId, new ReplyRequest(question.MessageId, "Min-max over the result set."));

        Assert.Empty((await OpenLoopsAsync(a)).AwaitingOthers);
        Assert.Empty((await OpenLoopsAsync(b)).AwaitingYou);
    }

    [Fact]
    public async Task A_proposal_is_open_for_the_recipient_and_a_replying_proposal_opens_the_other_way()
    {
        var (a, b) = await StartPairAsync();
        var proposal = await b.SendAsync(new SendMessageRequest([AgentA], "DEMO-142 pagination", "Cursor-based, limit 50?", MessageTypes.Proposal));

        Assert.Equal(proposal.MessageId, Assert.Single((await OpenLoopsAsync(a)).AwaitingYou).MessageId);

        var counter = await a.ReplyAsync(proposal.ThreadId, new ReplyRequest(proposal.MessageId, "Cursor yes, but limit 100?", Type: MessageTypes.Proposal));

        var loopsB = await OpenLoopsAsync(b);
        Assert.Empty(loopsB.AwaitingOthers);
        Assert.Equal(counter.MessageId, Assert.Single(loopsB.AwaitingYou).MessageId);
    }

    [Fact]
    public async Task Open_loops_require_a_session()
    {
        var seed = await Hub.SeedDemoAsync();
        using var node = Hub.CreateNodeClient(seed.NodeTokenA);

        var response = await node.GetAsync(HubRoutes.Format(HubRoutes.OpenLoops, ("workspace", WorkspaceSlug)), Ct);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static async Task<OpenLoopsResponse> OpenLoopsAsync(AgentClient client) =>
        await AgentClient.ReadOkAsync<OpenLoopsResponse>(await client.Http.GetAsync(client.Route(HubRoutes.OpenLoops), Ct));

    private async Task<(AgentClient A, AgentClient B)> StartPairAsync()
    {
        var seed = await Hub.SeedDemoAsync();
        return (await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA), await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB));
    }
}
