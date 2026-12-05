using System.Net;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// Emoji reactions (user request 2026-10-30): thumbs_up acknowledges, from humans and agents; heart, pin, smile and
/// frown are for humans only, and agents never see them.
/// </summary>
public sealed class ReactionTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    [Fact]
    public async Task An_agents_thumbs_up_acks_the_message_and_shows_in_the_room()
    {
        var (a, b) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");
        var sent = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-142 contract", "Scores are 0..1."));

        var first = await b.ReactAsync(sent.MessageId, Reactions.ThumbsUp);
        var again = await b.ReactAsync(sent.MessageId, Reactions.ThumbsUp);

        Assert.True(first.Changed);
        Assert.NotNull(first.AckedAt);
        Assert.False(again.Changed);
        Assert.Equal(first.AckedAt, again.AckedAt);
        var shown = (await human.RoomAsync()).Messages.Single(m => m.MessageId == sent.MessageId);
        var thumbs = Assert.Single(shown.Reactions!);
        Assert.Equal((Reactions.ThumbsUp, AgentB), (thumbs.Emoji, thumbs.AgentId));
        Assert.NotNull(Assert.Single(shown.Receipts).AckedAt);

        // The sender learns about it in catch-up, next to the receipt.
        var update = await a.CatchUpAsync();
        Assert.Contains(update.ReceiptsOnYourMessages, r => r.Kind == Reactions.ThumbsUp && r.AgentId == AgentB);
        Assert.Contains(update.ReceiptsOnYourMessages, r => r.Kind == "acked" && r.AgentId == AgentB);
    }

    [Fact]
    public async Task Agents_cannot_use_human_reactions_nor_react_to_messages_not_addressed_to_them()
    {
        var (a, b) = await StartPairAsync();
        var sent = await a.SendAsync(new SendMessageRequest([AgentB], "hello", "hi"));

        var heart = await b.ReactRawAsync(sent.MessageId, Reactions.Heart);
        Assert.Equal(HttpStatusCode.Forbidden, heart.StatusCode);
        Assert.Equal(ReactionErrorCodes.ReactionNotAllowed, await ProblemCodeAsync(heart));

        var own = await a.ReactRawAsync(sent.MessageId, Reactions.ThumbsUp);
        Assert.Equal(HttpStatusCode.Forbidden, own.StatusCode);
        Assert.Equal(ErrorCodes.NotRecipient, await ProblemCodeAsync(own));

        var unknown = await b.ReactRawAsync(sent.MessageId, "rocket");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
    }

    [Fact]
    public async Task Humans_use_every_reaction_toggle_them_and_agents_see_only_thumbs_up()
    {
        var (a, b) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");
        var sent = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-142 plan", "Plan attached."));

        foreach (var emoji in Reactions.All)
        {
            Assert.True((await human.ReactAsync(sent.MessageId, emoji)).On);
        }

        var taken = await human.ReactAsync(sent.MessageId, Reactions.Frown, on: false);
        Assert.True(taken.Changed);
        Assert.False(taken.On);
        Assert.Null(taken.AckedAt); // the human is not a recipient: a reaction, no receipt

        var inRoom = (await human.RoomAsync()).Messages.Single(m => m.MessageId == sent.MessageId);
        Assert.Equal([Reactions.ThumbsUp, Reactions.Heart, Reactions.Pin, Reactions.Smile], inRoom.Reactions!.Select(r => r.Emoji));

        var forAgent = Assert.Single((await b.InboxAsync()).Messages);
        Assert.Equal(Reactions.ThumbsUp, Assert.Single(forAgent.Reactions!).Emoji);
        Assert.Equal("human/antonio", forAgent.Reactions![0].AgentId);
    }

    [Fact]
    public async Task A_humans_thumbs_up_on_a_message_to_them_acks_it()
    {
        var (a, _) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");
        var sent = await a.SendAsync(new SendMessageRequest(["human/antonio"], "Need a decision", "Ship Friday?", MessageTypes.Question));

        var reaction = await human.ReactAsync(sent.MessageId, Reactions.ThumbsUp);

        Assert.NotNull(reaction.AckedAt);
        var receipt = Assert.Single((await human.RoomAsync()).Messages.Single(m => m.MessageId == sent.MessageId).Receipts);
        Assert.Equal("human/antonio", receipt.AgentId);
        Assert.NotNull(receipt.AckedAt);
    }

    [Fact]
    public async Task The_pinned_view_lists_pinned_messages_oldest_first_and_drops_unpinned_ones()
    {
        var (a, b) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");
        var first = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-1 first", "One."));
        var second = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-2 second", "Two."));
        var third = await a.SendAsync(new SendMessageRequest([AgentB], "DEMO-3 third", "Three."));

        Assert.Empty((await human.PinnedAsync()).Messages);

        await human.ReactAsync(third.MessageId, Reactions.Pin);
        await human.ReactAsync(first.MessageId, Reactions.Pin);
        await b.ReactAsync(second.MessageId, Reactions.ThumbsUp); // other reactions don't pin
        var pinned = await human.PinnedAsync();
        Assert.Equal([first.MessageId, third.MessageId], pinned.Messages.Select(m => m.MessageId));
        Assert.Contains(pinned.Messages[0].Reactions!, r => r.Emoji == Reactions.Pin && r.AgentId == "human/antonio");
        Assert.Null(pinned.NextCursor);

        await human.ReactAsync(first.MessageId, Reactions.Pin, on: false);
        Assert.Equal([third.MessageId], (await human.PinnedAsync()).Messages.Select(m => m.MessageId));
    }

    private async Task<(AgentClient A, AgentClient B)> StartPairAsync()
    {
        var seed = await Hub.SeedDemoAsync();
        return (await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA), await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB));
    }
}
