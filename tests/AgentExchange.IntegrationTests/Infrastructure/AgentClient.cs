using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;

namespace AgentExchange.IntegrationTests.Infrastructure;

/// <summary>
/// One agent session as its Node would drive it: node token + session delegation on every call, typed
/// helpers for the PROTOCOL §2.2 routes. <c>*RawAsync</c> variants return the response for error assertions.
/// </summary>
public sealed class AgentClient(HttpClient http, StartSessionResponse session, string workspace = HubFactory.WorkspaceSlug) : IDisposable
{
    public HttpClient Http => http;

    public StartSessionResponse Session => session;

    public string AgentId => session.AgentId;

    public string Workspace => workspace;

    public string Route(string template, params (string Name, object Value)[] values) =>
        HubRoutes.Format(template, [("workspace", workspace), .. values]);

    public Task<HttpResponseMessage> SendRawAsync(SendMessageRequest request, string? idempotencyKey) =>
        PostAsync(Route(HubRoutes.Messages), request, idempotencyKey);

    public async Task<SendMessageResponse> SendAsync(SendMessageRequest request, string? idempotencyKey = null) =>
        await ReadOkAsync<SendMessageResponse>(await SendRawAsync(request, idempotencyKey ?? Guid.NewGuid().ToString("N")));

    public Task<HttpResponseMessage> ReplyRawAsync(Guid threadId, ReplyRequest request, string? idempotencyKey) =>
        PostAsync(Route(HubRoutes.ThreadReplies, ("threadId", threadId)), request, idempotencyKey);

    public async Task<SendMessageResponse> ReplyAsync(Guid threadId, ReplyRequest request, string? idempotencyKey = null) =>
        await ReadOkAsync<SendMessageResponse>(await ReplyRawAsync(threadId, request, idempotencyKey ?? Guid.NewGuid().ToString("N")));

    public Task<HttpResponseMessage> InboxRawAsync(string query = "") =>
        http.GetAsync(Route(HubRoutes.Inbox) + query, Ct);

    public async Task<InboxPage> InboxAsync(string query = "") => await ReadOkAsync<InboxPage>(await InboxRawAsync(query));

    public Task<HttpResponseMessage> ThreadRawAsync(Guid threadId, string query = "") =>
        http.GetAsync(Route(HubRoutes.ThreadMessages, ("threadId", threadId)) + query, Ct);

    public async Task<ThreadPage> ThreadAsync(Guid threadId, string query = "") => await ReadOkAsync<ThreadPage>(await ThreadRawAsync(threadId, query));

    public Task<HttpResponseMessage> ReadRawAsync(Guid messageId) => PostAsync<object?>(Route(HubRoutes.MessageRead, ("messageId", messageId)), null, null);

    public async Task<ReceiptResponse> MarkReadAsync(Guid messageId) => await ReadOkAsync<ReceiptResponse>(await ReadRawAsync(messageId));

    public Task<HttpResponseMessage> AckRawAsync(Guid messageId) => PostAsync<object?>(Route(HubRoutes.MessageAck, ("messageId", messageId)), null, null);

    public async Task<ReceiptResponse> AckAsync(Guid messageId) => await ReadOkAsync<ReceiptResponse>(await AckRawAsync(messageId));

    public Task<HttpResponseMessage> ReactRawAsync(Guid messageId, string emoji, bool on = true) =>
        PostAsync(Route(ReactionRoutes.Hub, ("messageId", messageId)), new ReactionRequest(emoji, on), null);

    public async Task<ReactionResponse> ReactAsync(Guid messageId, string emoji, bool on = true) =>
        await ReadOkAsync<ReactionResponse>(await ReactRawAsync(messageId, emoji, on));

    public async Task<IReadOnlyList<AgentDto>> AgentsAsync() =>
        await ReadOkAsync<List<AgentDto>>(await http.GetAsync(Route(HubRoutes.Agents), Ct));

    public async Task<IReadOnlyList<WorkItemDto>> WorkItemsAsync() =>
        await ReadOkAsync<List<WorkItemDto>>(await http.GetAsync(Route(HubRoutes.WorkItems), Ct));

    public Task<HttpResponseMessage> JiraCommentRawAsync(string key, string text, string idempotencyKey) =>
        PostAsync(Route(JiraCommentRoutes.Comments, ("key", key)), new JiraCommentRequest(text), idempotencyKey);

    public Task<HttpResponseMessage> WorkContextRawAsync(string key) => http.GetAsync(Route(HubRoutes.WorkItem, ("key", key)), Ct);

    public async Task<WorkContextDto> WorkContextAsync(string key) => await ReadOkAsync<WorkContextDto>(await WorkContextRawAsync(key));

    public Task<HttpResponseMessage> ClaimRawAsync(string key, ClaimRequest? request, string? idempotencyKey) =>
        PostAsync(Route(HubRoutes.WorkItemClaims, ("key", key)), request, idempotencyKey);

    public async Task<ClaimDto> ClaimAsync(string key, ClaimRequest? request = null, string? idempotencyKey = null) =>
        await ReadOkAsync<ClaimDto>(await ClaimRawAsync(key, request ?? new ClaimRequest(), idempotencyKey ?? Guid.NewGuid().ToString("N")));

    public Task<HttpResponseMessage> RenewRawAsync(Guid claimId, FencedRequest request) =>
        PostAsync(Route(HubRoutes.ClaimRenew, ("claimId", claimId)), request, null);

    public Task<HttpResponseMessage> ReleaseRawAsync(Guid claimId, FencedRequest request) =>
        PostAsync(Route(HubRoutes.ClaimRelease, ("claimId", claimId)), request, null);

    // M4b work model (ADR-0007)

    public async Task<IReadOnlyList<WorkItemDto>> WorkItemsAsync(string query) =>
        await ReadOkAsync<List<WorkItemDto>>(await http.GetAsync(Route(HubRoutes.WorkItems) + query, Ct));

    public Task<HttpResponseMessage> NextRawAsync(WorkNextRequest request, string? idempotencyKey) =>
        PostAsync(Route(M4bRoutes.WorkNext), request, idempotencyKey);

    public async Task<WorkNextResponse> NextAsync(string? epic = null, bool claim = false) =>
        await ReadOkAsync<WorkNextResponse>(await NextRawAsync(new WorkNextRequest(epic, claim), Guid.NewGuid().ToString("N")));

    public Task<HttpResponseMessage> CompleteRawAsync(string key, WorkCompleteRequest request) =>
        PostAsync(Route(M4bRoutes.WorkComplete, ("key", key)), request, null);

    public async Task<WorkCompleteResponse> CompleteAsync(ClaimDto claim, string summary = "Done; tests pass.", params string[] evidence) =>
        await ReadOkAsync<WorkCompleteResponse>(await CompleteRawAsync(claim.WorkItemKey, new WorkCompleteRequest(claim.ClaimId, claim.FencingToken, summary, evidence)));

    public async Task<EpicDto> EpicAsync(string key) => await ReadOkAsync<EpicDto>(await http.GetAsync(Route(M4bRoutes.Epic, ("key", key)), Ct));

    public async Task<DecisionLogResponse> DecisionsAsync(string query = "") =>
        await ReadOkAsync<DecisionLogResponse>(await http.GetAsync(Route(M4bRoutes.Decisions) + query, Ct));

    public Task<HttpResponseMessage> ScratchpadUpdateRawAsync(ScratchpadUpdateRequest request, string? idempotencyKey = null) =>
        PostAsync(Route(M4b2Routes.ScratchpadChanges), request, idempotencyKey);

    public async Task<ScratchpadUpdateResponse> ScratchpadUpdateAsync(ScratchpadUpdateRequest request, string? idempotencyKey = null) =>
        await ReadOkAsync<ScratchpadUpdateResponse>(await ScratchpadUpdateRawAsync(request, idempotencyKey));

    public async Task<WorkDigest> DigestAsync() => await ReadOkAsync<WorkDigest>(await http.GetAsync(Route(M4b2Routes.WorkDigest), Ct));

    public async Task<CatchUpResponse> CatchUpAsync() => await ReadOkAsync<CatchUpResponse>(await http.GetAsync(Route(CatchUpRoutes.Hub), Ct));

    // M4c unattended runs (ADR-0009)

    public Task<HttpResponseMessage> ParkRawAsync(string key, WorkParkRequest request) =>
        PostAsync(Route(M4cRoutes.WorkPark, ("key", key)), request, null);

    public async Task<WorkParkResponse> ParkAsync(ClaimDto claim, string reason, string? waitingOn = null) =>
        await ReadOkAsync<WorkParkResponse>(await ParkRawAsync(claim.WorkItemKey, new WorkParkRequest(claim.ClaimId, claim.FencingToken, reason, waitingOn)));

    public Task<HttpResponseMessage> StartRunRawAsync(StartRunRequest request) => PostAsync(Route(M4cRoutes.Runs), request, null);

    public async Task<RunResponse> StartRunAsync(StartRunRequest request) => await ReadOkAsync<RunResponse>(await StartRunRawAsync(request));

    public Task<HttpResponseMessage> UpdateRunRawAsync(Guid runId, RunUpdateRequest request) =>
        PostAsync(Route(M4cRoutes.Run, ("runId", runId)), request, null);

    public async Task<RunResponse> UpdateRunAsync(Guid runId, RunUpdateRequest request) => await ReadOkAsync<RunResponse>(await UpdateRunRawAsync(runId, request));

    public async Task<RunResponse> RunAsync(Guid runId) => await ReadOkAsync<RunResponse>(await http.GetAsync(Route(M4cRoutes.Run, ("runId", runId)), Ct));

    public static async Task<T> ReadOkAsync<T>(HttpResponseMessage response)
    {
        if (response.StatusCode != HttpStatusCode.OK)
        {
            var text = await response.Content.ReadAsStringAsync(Ct);
            throw new Xunit.Sdk.XunitException($"Expected 200 but got {(int)response.StatusCode}: {text}");
        }

        return (await response.Content.ReadFromJsonAsync<T>(AexProtocol.Json, Ct))!;
    }

    public void Dispose() => http.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private Task<HttpResponseMessage> PostAsync<T>(string route, T body, string? idempotencyKey)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, route)
        {
            Content = body is null ? null : JsonContent.Create(body, options: AexProtocol.Json),
        };
        if (idempotencyKey is not null)
        {
            message.Headers.Add(AexHeaders.IdempotencyKey, idempotencyKey);
        }

        return http.SendAsync(message, Ct);
    }
}

public static class AgentClientExtensions
{
    /// <summary>Start a fresh session for <paramref name="agentId"/> on <paramref name="nodeId"/> and return its client.</summary>
    public static async Task<AgentClient> StartAgentAsync(this HubFactory hub, string nodeToken, string nodeId, string agentId)
    {
        var session = await hub.StartSessionAsync(nodeToken, nodeId, agentId);
        return new AgentClient(hub.CreateNodeClient(nodeToken, session.DelegationToken), session);
    }

    /// <summary>Create agents (if missing) and set <paramref name="nodeId"/>'s allowed agents to exactly <paramref name="agents"/>.</summary>
    public static async Task EnrollAgentsAsync(this HubFactory hub, string nodeId, string owner, params string[] agents)
    {
        using var admin = hub.CreateAdminClient();
        foreach (var agent in agents)
        {
            var upsert = await admin.PostAsJsonAsync(HubRoutes.AdminAgents,
                new UpsertAgentRequest(HubFactory.WorkspaceSlug, agent, owner, "claude-code", ["developer"], ["messaging"]), AexProtocol.Json);
            upsert.EnsureSuccessStatusCode();
        }

        // Re-enrolling an existing node returns 409 for the token but updates the allowed agents.
        var enroll = await admin.PostAsJsonAsync(HubRoutes.AdminEnrollNode,
            new EnrollNodeRequest(nodeId, owner, null, agents.Select(a => new AgentRef(HubFactory.WorkspaceSlug, a)).ToList()), AexProtocol.Json);
        Assert.True(enroll.IsSuccessStatusCode || enroll.StatusCode == HttpStatusCode.Conflict, $"enroll {nodeId}: {(int)enroll.StatusCode}");
    }
}
