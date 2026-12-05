using System.Net;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// message_catch_up: one call shows what is new for an agent across all its threads, including new threads and
/// receipts on its own messages. Found in the M2.5 run: an agent trusted its stale start-of-session snapshot
/// instead of checking, and missed two replies.
/// </summary>
public sealed class CatchUpTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Without_a_cursor_it_covers_everything_since_the_session_started()
    {
        var (a, b) = await StartPairAsync();
        var question = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-142 API contract", "0..1 scores?", MessageTypes.Question, "DEMO-142"));
        await b.ReplyAsync(question.ThreadId, new ReplyRequest(question.MessageId, "Proposal: min-max per query", Type: MessageTypes.Proposal));
        var pagination = await b.SendAsync(new SendMessageRequest([AgentA], "DEMO-142 pagination", "Cursor or offset?", MessageTypes.Question, "DEMO-142"));
        await b.MarkReadAsync(question.MessageId);
        await b.AckAsync(question.MessageId);

        var update = await CatchUpAsync(a);

        Assert.Equal(2, update.NewMessages.Count);
        Assert.All(update.NewMessages, m => Assert.Equal(AgentB, m.FromAgentId));
        Assert.Equal(["DEMO-142 API contract", "DEMO-142 pagination"], update.Threads.Select(t => t.Subject).ToArray());
        Assert.True(update.Threads.Single(t => t.ThreadId == pagination.ThreadId).StartedInWindow);
        Assert.Equal(2, update.UnreadCount);
        Assert.Equal(["read", "acked"], update.ReceiptsOnYourMessages.Select(r => r.Kind).ToArray());
        Assert.All(update.ReceiptsOnYourMessages, r => Assert.Equal(AgentB, r.AgentId));
        Assert.Equal(2, update.OpenLoops.AwaitingYou.Count); // B's proposal and B's question
        Assert.Empty(update.OpenLoops.AwaitingOthers);       // A's question was answered
    }

    [Fact]
    public async Task The_cursor_returns_only_what_arrived_afterwards_and_ignores_own_messages()
    {
        var (a, b) = await StartPairAsync();
        var first = await b.SendAsync(new SendMessageRequest([AgentA], "first", "1", MessageTypes.Information));
        var before = await CatchUpAsync(a);
        Assert.Single(before.NewMessages);

        await a.SendAsync(new SendMessageRequest([AgentB], "mine", "own messages are not news", MessageTypes.Information));
        var second = await b.SendAsync(new SendMessageRequest([AgentA], "second", "2", MessageTypes.Information));

        var after = await CatchUpAsync(a, before.Cursor);
        var again = await CatchUpAsync(a, after.Cursor);

        Assert.Equal([second.MessageId], after.NewMessages.Select(m => m.MessageId).ToArray());
        Assert.DoesNotContain(after.NewMessages, m => m.MessageId == first.MessageId);
        Assert.Empty(again.NewMessages);
        Assert.Empty(again.Threads);
    }

    [Fact]
    public async Task Catching_up_does_not_mark_anything_read()
    {
        var (a, b) = await StartPairAsync();
        var sent = await b.SendAsync(new SendMessageRequest([AgentA], "s", "b", MessageTypes.Question));

        await CatchUpAsync(a);
        var thread = await a.ThreadAsync(sent.ThreadId);

        Assert.All(thread.Messages.Single().Receipts, r => Assert.Null(r.ReadAt));
    }

    [Fact]
    public async Task A_malformed_cursor_explains_what_to_pass()
    {
        var (a, _) = await StartPairAsync();

        var response = await a.Http.GetAsync(a.Route(CatchUpRoutes.Hub) + "?since=garbage", Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains("message_catch_up", await response.Content.ReadAsStringAsync(Ct), StringComparison.Ordinal);
    }

    private static async Task<CatchUpResponse> CatchUpAsync(AgentClient client, string? since = null) =>
        await AgentClient.ReadOkAsync<CatchUpResponse>(await client.Http.GetAsync(
            client.Route(CatchUpRoutes.Hub) + (since is null ? string.Empty : "?since=" + Uri.EscapeDataString(since)), Ct));

    private async Task<(AgentClient A, AgentClient B)> StartPairAsync()
    {
        var seed = await Hub.SeedDemoAsync();
        return (await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA), await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB));
    }
}
