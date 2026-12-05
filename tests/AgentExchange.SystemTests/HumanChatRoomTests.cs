using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AgentExchange.Contracts;
using AgentExchange.SystemTests.Harness;

namespace AgentExchange.SystemTests;

/// <summary>
/// M3-UI-1/M3-UI-2 with real processes: an operator creates a human with <c>aex admin human add</c>; the human
/// logs in to the chat room over real HTTP and posts <c>@demo/claude-b …</c>; a simulated agent on Node B
/// receives it through its own Node and bridge as an <c>action_request</c> from <c>human/&lt;handle&gt;</c>
/// (<c>fromKind: human</c>), and its reply shows up on the human's live stream and in the room.
/// </summary>
public sealed class HumanChatRoomTests(E2eReport report)
{
    private const string Handle = "antonio";
    private const string HumanAgent = SystemNodes.HumanAgentPrefix + Handle;
    private const string Text = "@demo/claude-b please run the DEMO-142 contract tests and report back";

    [Fact]
    public async Task A_human_mention_reaches_the_agent_through_its_own_node_and_the_reply_reaches_the_room()
    {
        await using var cluster = await LocalCluster.StartAsync("chat-room");

        // Operator: create the human. The token is printed once.
        var (exit, output) = await cluster.RunAexAsync(
            ["admin", "human", "add", "--hub-url", cluster.HubUrl, "--handle", Handle, "--workspace", LocalCluster.Workspace, "--display-name", "Antonio"],
            new Dictionary<string, string> { ["AEX_ADMIN_TOKEN"] = cluster.AdminToken });
        var token = output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("ui token", StringComparison.Ordinal))?["ui token".Length..].Trim();
        report.Check("M3-UI-2 aex admin human add creates the human and prints a UI token once",
            exit == 0 && token?.StartsWith(UiAuth.TokenPrefix, StringComparison.Ordinal) == true
            && output.Contains($"{LocalCluster.Workspace}:{HumanAgent}", StringComparison.Ordinal)
            && output.Contains("shown only once", StringComparison.Ordinal), exit == 0 ? null : output);
        report.Check("M3-UI-2 the Hub stores only the UI token hash",
            await cluster.CountAsync($"select count(*) from human_tokens where \"TokenHash\" = '{token}'") == 0
            && await cluster.CountAsync("select count(*) from human_tokens") == 1);

        var grantB = await cluster.CreateGrantAsync(cluster.B, LocalCluster.AgentB);
        var simB = await SimulatedAgent.StartAsync(cluster, cluster.B, grantB, "sim-agent-b");
        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer() };
        using var browser = new HttpClient(handler) { BaseAddress = new Uri(cluster.HubUrl), Timeout = TimeSpan.FromSeconds(30) };
        try
        {
            var page = await browser.GetAsync(M3Routes.UiPage);
            report.Check("M3-UI-1 the Hub serves the chat-room page at /ui",
                page.StatusCode == HttpStatusCode.OK && page.Content.Headers.ContentType?.MediaType == "text/html"
                && page.Headers.Contains("Content-Security-Policy"));

            var login = await browser.PostAsJsonAsync(M3Routes.UiLogin, new UiLoginRequest(token!), AexProtocol.Json);
            var cookie = login.Headers.TryGetValues("Set-Cookie", out var cookies) ? cookies.Single() : string.Empty;
            report.Check("M3-UI-1 login exchanges the token for an HttpOnly SameSite=Strict cookie",
                login.StatusCode == HttpStatusCode.OK
                && cookie.Contains("httponly", StringComparison.OrdinalIgnoreCase)
                && cookie.Contains("samesite=strict", StringComparison.OrdinalIgnoreCase), $"{(int)login.StatusCode} {cookie.Split(';')[0].Split('=')[0]}");

            using var stream = await SseStream.OpenAsync(browser, HubRoutes.Format(M3Routes.UiStream, ("workspace", LocalCluster.Workspace)));

            // The human posts with a mention, over real HTTP.
            var clock = Stopwatch.StartNew();
            var post = await browser.PostAsJsonAsync(HubRoutes.Format(M3Routes.UiMessages, ("workspace", LocalCluster.Workspace)),
                new HumanPostRequest(Text), AexProtocol.Json);
            var sent = await post.Content.ReadFromJsonAsync<SendMessageResponse>(AexProtocol.Json);
            report.Check("M3-UI-2 the human's post is accepted", post.StatusCode == HttpStatusCode.OK && sent is not null, $"{(int)post.StatusCode}");

            // Agent B, on its own Node and bridge, receives it.
            var inbox = await simB.WaitInboxAsync(new { from = HumanAgent, timeout_seconds = 30 });
            report.Timing("human post -> agent B inbox fetch", clock.Elapsed);
            var got = inbox.R["match"];
            report.Check("M3-UI-2 agent B receives the human's mention as an action_request from human/<handle>",
                got?["messageId"]?.GetValue<string>() == sent!.MessageId.ToString()
                && got["type"]?.GetValue<string>() == MessageTypes.ActionRequest
                && got["fromAgentId"]?.GetValue<string>() == HumanAgent
                && got["body"]?.GetValue<string>() == Text, got?.ToJsonString());
            report.Check("M3-UI-2 the message carries fromKind human and hub-ui as its node",
                got?["fromKind"]?.GetValue<string>() == ParticipantKinds.Human && got["fromNodeId"]?.GetValue<string>() == SystemNodes.HubUi,
                got?.ToJsonString());
            report.Check("M3-UI-2 only the mentioned agent is a recipient",
                got?["to"]?.AsArray().Select(t => t!.GetValue<string>()).SequenceEqual([LocalCluster.AgentB]) == true);

            var delivered = await stream.NextEventAsync(TimeSpan.FromSeconds(2));
            report.Check("M3-UI-1 the human's own stream reports the delivery within 2 s, as a reference only",
                delivered is { Event: RoomEventKinds.Message } && delivered.Data.Contains(sent.MessageId.ToString(), StringComparison.Ordinal)
                && !delivered.Data.Contains("contract tests", StringComparison.Ordinal), delivered?.Data);

            // B replies; the reply reaches the human's room live.
            var reply = await simB.ToolAsync(McpToolNames.MessageReply, new
            {
                thread_id = sent.ThreadId.ToString(),
                parent_message_id = sent.MessageId.ToString(),
                body = "Ran them: 42 passed, 0 failed.",
                type = MessageTypes.Result,
            });
            var replyId = reply.S("messageId");
            var replyEvent = await stream.NextEventAsync(TimeSpan.FromSeconds(5));
            var room = await browser.GetFromJsonAsync<RoomPage>(HubRoutes.Format(M3Routes.UiRoom, ("workspace", LocalCluster.Workspace)), AexProtocol.Json);
            var inRoom = room?.Messages.SingleOrDefault(m => m.MessageId.ToString() == replyId);
            report.Check("M3-UI-1 the agent's reply appears on the stream and in the room, addressed to the human",
                replyEvent?.Data.Contains(replyId, StringComparison.Ordinal) == true
                && inRoom is { FromAgentId: LocalCluster.AgentB, FromKind: ParticipantKinds.Agent }
                && inRoom.To.SequenceEqual([HumanAgent]) && inRoom.InReplyToId == sent.MessageId, inRoom?.Type);

            report.Evidence("chat-room", new
            {
                hub = cluster.HubUrl,
                human = HumanAgent,
                post = sent.MessageId,
                reply = replyId,
                agentB = new { cluster.B.NodeId, cluster.B.ListenUrl },
            });
        }
        finally
        {
            await simB.DisposeAsync();
        }
    }

    private sealed record SseEvent(string Event, string Data);

    /// <summary>A tiny Server-Sent Events reader over a real HTTP connection.</summary>
    private sealed class SseStream : IDisposable
    {
        private readonly HttpResponseMessage _response;
        private readonly StreamReader _reader;

        private SseStream(HttpResponseMessage response, StreamReader reader)
        {
            _response = response;
            _reader = reader;
        }

        public static async Task<SseStream> OpenAsync(HttpClient http, string route)
        {
            var response = await http.GetAsync(route, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            return new SseStream(response, new StreamReader(await response.Content.ReadAsStreamAsync()));
        }

        public async Task<SseEvent?> NextEventAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            string? name = null;
            string? data = null;
            var hasId = false;
            try
            {
                while (true)
                {
                    var line = await _reader.ReadLineAsync(cts.Token);
                    if (line is null)
                    {
                        return null;
                    }

                    if (line.Length == 0)
                    {
                        if (hasId && data is not null)
                        {
                            return new SseEvent(name ?? "message", data);
                        }

                        (name, data, hasId) = (null, null, false);
                    }
                    else if (line.StartsWith("id:", StringComparison.Ordinal))
                    {
                        hasId = true;
                    }
                    else if (line.StartsWith("event:", StringComparison.Ordinal))
                    {
                        name = line["event:".Length..].Trim();
                    }
                    else if (line.StartsWith("data:", StringComparison.Ordinal))
                    {
                        data = line["data:".Length..].Trim();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }

        public void Dispose()
        {
            _reader.Dispose();
            _response.Dispose();
        }
    }
}
