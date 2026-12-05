using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.IntegrationTests.Infrastructure;
using static AgentExchange.IntegrationTests.Infrastructure.HubFactory;

namespace AgentExchange.IntegrationTests;

/// <summary>
/// M3-UI-1: the chat-room Server-Sent Events stream is fed by the durable event table, delivers a new message
/// within 2 s, carries references only, and resumes strictly after <c>Last-Event-ID</c> without gaps or duplicates.
/// </summary>
public sealed class ChatRoomStreamTests(PostgresFixture postgres) : HubTestBase(postgres)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_new_message_arrives_on_the_stream_within_two_seconds_as_a_reference()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var human = await Hub.LoginHumanAsync("antonio");
        await using var stream = await SseReader.OpenAsync(human, null);
        Assert.Equal("text/event-stream", stream.Response.Content.Headers.ContentType?.MediaType);

        var clock = Stopwatch.StartNew();
        var sent = await a.SendAsync(new SendMessageRequest([AgentB], "Secret subject", "Secret body", MessageTypes.Question, "DEMO-142"));
        var evt = await stream.NextAsync(TimeSpan.FromSeconds(2));
        clock.Stop();

        Assert.Equal(RoomEventKinds.Message, evt.Event);
        var data = JsonSerializer.Deserialize<RoomEvent>(evt.Data, AexProtocol.Json)!;
        Assert.Equal(evt.Id, data.Seq);
        Assert.Equal(EventTypes.MessageDelivered, data.Type);
        Assert.Equal(sent.MessageId, data.RefId);
        Assert.Equal(AgentB, data.AgentId);
        Assert.Equal("DEMO-142", data.WorkItemKey);
        Assert.DoesNotContain("Secret", evt.Data, StringComparison.Ordinal);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(2), $"took {clock.Elapsed}");

        // Receipts and claims arrive as their own kinds.
        using var b = await Hub.StartAgentAsync(seed.NodeTokenB, NodeB, AgentB);
        await b.AckAsync(sent.MessageId);
        Assert.Equal(RoomEventKinds.Receipt, (await stream.NextAsync(TimeSpan.FromSeconds(2))).Event);
        await a.ClaimAsync("DEMO-142");
        Assert.Equal(RoomEventKinds.Claim, (await stream.NextAsync(TimeSpan.FromSeconds(2))).Event);
    }

    [Fact]
    public async Task The_stream_resumes_strictly_after_last_event_id_without_gaps_or_duplicates()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var human = await Hub.LoginHumanAsync("antonio");

        long lastSeen;
        await using (var first = await SseReader.OpenAsync(human, null))
        {
            await a.SendAsync(new SendMessageRequest([AgentB], "one", "1"));
            lastSeen = (await first.NextAsync(TimeSpan.FromSeconds(2))).Id;
        }

        // While disconnected: three more messages (one of them to @all: two delivery events).
        var expected = new List<Guid>();
        expected.Add((await a.SendAsync(new SendMessageRequest([AgentB], "two", "2"))).MessageId);
        expected.Add((await a.SendAsync(new SendMessageRequest([AgentB], "three", "3"))).MessageId);
        var all = (await a.SendAsync(new SendMessageRequest([Recipients.All], "four", "4"))).MessageId;
        expected.Add(all);
        expected.Add(all);

        await using var resumed = await SseReader.OpenAsync(human, lastSeen);
        var events = new List<(long Id, RoomEvent Data)>();
        for (var i = 0; i < expected.Count; i++)
        {
            var evt = await resumed.NextAsync(TimeSpan.FromSeconds(2));
            events.Add((evt.Id, JsonSerializer.Deserialize<RoomEvent>(evt.Data, AexProtocol.Json)!));
        }

        Assert.Equal(expected, events.Select(e => e.Data.RefId!.Value));
        Assert.All(events, e => Assert.True(e.Id > lastSeen));
        Assert.Equal(events.Select(e => e.Id).Order(), events.Select(e => e.Id));
        Assert.Equal(events.Count, events.Select(e => e.Id).Distinct().Count());
        await resumed.ExpectSilenceAsync(TimeSpan.FromMilliseconds(1500));

        // Without Last-Event-ID the stream starts at the current frontier: nothing old is replayed.
        await using var fresh = await SseReader.OpenAsync(human, null);
        await fresh.ExpectSilenceAsync(TimeSpan.FromMilliseconds(1500));
    }

    [Fact]
    public async Task The_stream_is_workspace_scoped_and_requires_the_cookie()
    {
        var seed = await Hub.SeedDemoAsync();
        using var a = await Hub.StartAgentAsync(seed.NodeTokenA, NodeA, AgentA);
        using var human = await Hub.LoginHumanAsync("antonio");

        using var anonymous = Hub.CreateClient();
        var refused = await anonymous.GetAsync(human.Route(M3Routes.UiStream), HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        var malformed = await human.Http.GetAsync(human.Route(M3Routes.UiStream) + "?lastEventId=abc", HttpCompletionOption.ResponseHeadersRead, Ct);
        Assert.Equal(HttpStatusCode.BadRequest, malformed.StatusCode);

        // Events of another workspace never appear.
        using var admin = Hub.CreateAdminClient();
        await admin.PostAsJsonAsyncOk(HubRoutes.AdminWorkspaces, new UpsertWorkspaceRequest("other-team", "Other"));
        await admin.PostAsJsonAsyncOk(HubRoutes.AdminAgents, new UpsertAgentRequest("other-team", "other/x", "dev-x", "claude-code", [], []));
        await admin.PostAsJsonAsyncOk(HubRoutes.AdminAgents, new UpsertAgentRequest("other-team", "other/y", "dev-y", "claude-code", [], []));
        var enroll = await AgentClient.ReadOkAsync<EnrollNodeResponse>(await admin.PostAsJsonAsync(HubRoutes.AdminEnrollNode,
            new EnrollNodeRequest("other-node", "dev-x", null, [new AgentRef("other-team", "other/x")]), AexProtocol.Json, Ct));
        using var x = await Hub.StartAgentInAsync(enroll.NodeToken, "other-node", "other/x", "other-team");

        await using var stream = await SseReader.OpenAsync(human, null);
        await x.SendAsync(new SendMessageRequest(["other/y"], "elsewhere", "not for you"));
        var mine = await a.SendAsync(new SendMessageRequest([AgentB], "here", "for the room"));
        var evt = await stream.NextAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(mine.MessageId, JsonSerializer.Deserialize<RoomEvent>(evt.Data, AexProtocol.Json)!.RefId);
    }

    /// <summary>Minimal SSE client over the in-memory test server.</summary>
    private sealed class SseReader : IAsyncDisposable
    {
        private readonly StreamReader _reader;
        private Task<SseEvent>? _pending;

        private SseReader(HttpResponseMessage response, Stream body)
        {
            Response = response;
            _reader = new StreamReader(body);
        }

        public HttpResponseMessage Response { get; }

        public static async Task<SseReader> OpenAsync(HumanClient human, long? lastEventId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, human.Route(M3Routes.UiStream));
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (lastEventId is { } id)
            {
                request.Headers.Add("Last-Event-ID", id.ToString(CultureInfo.InvariantCulture));
            }

            var response = await human.Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, Ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var reader = new SseReader(response, await response.Content.ReadAsStreamAsync(Ct));
            return reader;
        }

        /// <summary>The next event with an id (comments and keep-alives are skipped).</summary>
        public async Task<SseEvent> NextAsync(TimeSpan timeout)
        {
            _pending ??= ReadEventAsync();
            var winner = await Task.WhenAny(_pending, Task.Delay(timeout, Ct));
            if (winner != _pending)
            {
                throw new TimeoutException($"No SSE event within {timeout}.");
            }

            var evt = await _pending;
            _pending = null;
            return evt;
        }

        public async Task ExpectSilenceAsync(TimeSpan window)
        {
            _pending ??= ReadEventAsync();
            var winner = await Task.WhenAny(_pending, Task.Delay(window, Ct));
            Assert.True(winner != _pending, winner == _pending ? $"unexpected event {(await _pending).Id}" : null);
        }

        public ValueTask DisposeAsync()
        {
            Response.Dispose();
            _reader.Dispose();
            return ValueTask.CompletedTask;
        }

        private async Task<SseEvent> ReadEventAsync()
        {
            long? id = null;
            string? name = null;
            var data = new List<string>();
            while (true)
            {
                var line = await _reader.ReadLineAsync(Ct) ?? throw new EndOfStreamException("SSE stream closed.");
                if (line.Length == 0)
                {
                    if (id is { } done)
                    {
                        return new SseEvent(done, name ?? "message", string.Join('\n', data));
                    }

                    name = null;
                    data.Clear();
                    continue;
                }

                if (line.StartsWith(':'))
                {
                    continue;
                }

                var colon = line.IndexOf(':', StringComparison.Ordinal);
                var field = colon < 0 ? line : line[..colon];
                var value = colon < 0 ? string.Empty : line[(colon + 1)..].TrimStart(' ');
                switch (field)
                {
                    case "id":
                        id = long.Parse(value, CultureInfo.InvariantCulture);
                        break;
                    case "event":
                        name = value;
                        break;
                    case "data":
                        data.Add(value);
                        break;
                }
            }
        }
    }

    private sealed record SseEvent(long Id, string Event, string Data);
}

internal static class AdminHttpExtensions
{
    public static async Task PostAsJsonAsyncOk<T>(this HttpClient admin, string route, T body)
    {
        var response = await admin.PostAsJsonAsync(route, body, AexProtocol.Json, TestContext.Current.CancellationToken);
        response.EnsureSuccessStatusCode();
    }
}
