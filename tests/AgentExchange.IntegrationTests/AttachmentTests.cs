using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>Images on chat-room messages (user request 2026-11-05): upload, attach on post, serve to humans only.</summary>
public sealed class AttachmentTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    /// <summary>A real 1×1 PNG.</summary>
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private static readonly byte[] Gif = "GIF89a\x01\x00\x01\x00\x00\x00\x00;"u8.ToArray();

    [Fact]
    public async Task A_human_attaches_an_image_humans_see_it_and_agents_see_only_its_metadata()
    {
        var (_, b) = await StartPairAsync();
        using var human = await Hub.LoginHumanAsync("antonio");

        var up = await human.UploadAsync(Png, "image/png", @"C:\shots\login bug.png");
        Assert.Equal(("image/png", Png.Length, "login bug.png"), (up.ContentType, up.Size, up.FileName));
        var sent = await human.PostAsync(new HumanPostRequest("the login page today", null, [up.AttachmentId]));

        var shown = (await human.RoomAsync()).Messages.Single(m => m.MessageId == sent.MessageId);
        var att = Assert.Single(shown.Attachments!);
        Assert.Equal(up.AttachmentId, att.AttachmentId);

        var image = await human.AttachmentRawAsync(up.AttachmentId);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Png, await image.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken));
        Assert.Equal("nosniff", image.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", image.Headers.GetValues("Content-Security-Policy").Single());

        // Another human of the workspace sees it too; a browser without a login does not.
        using var other = await Hub.LoginHumanAsync("alex");
        Assert.Equal(HttpStatusCode.OK, (await other.AttachmentRawAsync(up.AttachmentId)).StatusCode);
        using var anonymous = new HumanClient(Hub.CreateClient());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.AttachmentRawAsync(up.AttachmentId)).StatusCode);

        // A post without mentions goes to @all: the agent gets the message with the metadata.
        var forAgent = (await b.InboxAsync()).Messages.Single(m => m.MessageId == sent.MessageId);
        Assert.Equal(up.AttachmentId, Assert.Single(forAgent.Attachments!).AttachmentId);
    }

    [Fact]
    public async Task Images_alone_make_a_post_and_a_replayed_post_does_not_attach_twice()
    {
        await Hub.SeedDemoAsync();
        using var human = await Hub.LoginHumanAsync("antonio");
        var one = await human.UploadAsync(Png, "image/png");
        var two = await human.UploadAsync(Gif, "image/gif");
        var request = new HumanPostRequest("", null, [one.AttachmentId, two.AttachmentId]);

        var first = await AgentClient.ReadOkAsync<SendMessageResponse>(await human.PostRawAsync(request, "ui-replay-1"));
        var again = await AgentClient.ReadOkAsync<SendMessageResponse>(await human.PostRawAsync(request, "ui-replay-1"));

        Assert.True(again.Replayed);
        Assert.Equal(first.MessageId, again.MessageId);
        var shown = (await human.RoomAsync()).Messages.Single(m => m.MessageId == first.MessageId);
        Assert.Equal("(2 images)", shown.Body);
        Assert.Equal([one.AttachmentId, two.AttachmentId], shown.Attachments!.Select(a => a.AttachmentId));
        Assert.Equal("image/gif", shown.Attachments![1].ContentType);

        // Already on a message: a new post can't take it.
        var reuse = await human.PostRawAsync(new HumanPostRequest("again", null, [one.AttachmentId]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reuse.StatusCode);
        Assert.Equal(AttachmentErrorCodes.AttachmentNotUsable, await ProblemCodeAsync(reuse));
    }

    [Fact]
    public async Task Uploads_must_be_real_images_within_the_limits()
    {
        await Hub.SeedDemoAsync();
        using var human = await Hub.LoginHumanAsync("antonio");

        var notImage = await human.UploadRawAsync("<svg onload=alert(1)>"u8.ToArray(), "image/png");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, notImage.StatusCode);
        Assert.Equal(AttachmentErrorCodes.UnsupportedImage, await ProblemCodeAsync(notImage));

        var json = await human.UploadRawAsync(Png, "application/json");
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, json.StatusCode);
        Assert.Equal(M3ErrorCodes.UnsupportedMediaType, await ProblemCodeAsync(json));

        var big = new byte[Attachments.MaxBytes + 1];
        Png.CopyTo(big, 0);
        var tooLarge = await human.UploadRawAsync(big, "image/png");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        Assert.Equal(AttachmentErrorCodes.AttachmentTooLarge, await ProblemCodeAsync(tooLarge));

        var ids = new List<Guid>();
        for (var i = 0; i < Attachments.MaxPerMessage + 1; i++)
        {
            ids.Add((await human.UploadAsync(Png, "image/png")).AttachmentId);
        }

        var tooMany = await human.PostRawAsync(new HumanPostRequest("five", null, ids));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tooMany.StatusCode);
        Assert.Equal(AttachmentErrorCodes.TooManyAttachments, await ProblemCodeAsync(tooMany));
    }

    [Fact]
    public async Task An_unsent_upload_is_private_to_its_uploader_and_a_failed_link_sends_nothing()
    {
        await Hub.SeedDemoAsync();
        using var mine = await Hub.LoginHumanAsync("antonio");
        using var theirs = await Hub.LoginHumanAsync("alex");
        var up = await mine.UploadAsync(Png, "image/png");

        Assert.Equal(HttpStatusCode.OK, (await mine.AttachmentRawAsync(up.AttachmentId)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await theirs.AttachmentRawAsync(up.AttachmentId)).StatusCode);

        var before = (await theirs.RoomAsync()).Messages.Count;
        var stolen = await theirs.PostRawAsync(new HumanPostRequest("look at this", null, [up.AttachmentId]));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, stolen.StatusCode);
        Assert.Equal(AttachmentErrorCodes.AttachmentNotUsable, await ProblemCodeAsync(stolen));
        Assert.Equal(before, (await theirs.RoomAsync()).Messages.Count); // the message rolled back with the link

        // Still the uploader's to send, as a reply this time.
        var root = await mine.PostAsync("thread");
        var reply = await mine.PostAsync(new HumanPostRequest("here", root.MessageId, [up.AttachmentId]));
        var thread = await mine.ThreadAsync(root.ThreadId);
        Assert.Single(thread.Messages.Single(m => m.MessageId == reply.MessageId).Attachments!);
    }

    private async Task<(AgentClient A, AgentClient B)> StartPairAsync()
    {
        var seed = await Hub.SeedDemoAsync();
        return (await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA), await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB));
    }
}
