using System.Net;
using System.Net.Http.Json;
using AgentExchange.Contracts;

namespace AgentExchange.IntegrationTests.Infrastructure;

/// <summary>
/// A browser-like chat-room client: its own cookie container (WebApplicationFactory clients keep cookies), JSON
/// posts, and helpers for the PROTOCOL §9 routes.
/// </summary>
public sealed class HumanClient(HttpClient http, string workspace = HubFactory.WorkspaceSlug) : IDisposable
{
    public HttpClient Http => http;

    public string Workspace => workspace;

    public string Route(string template, params (string Name, object Value)[] values) =>
        HubRoutes.Format(template, [("workspace", workspace), .. values]);

    public Task<HttpResponseMessage> LoginRawAsync(string token) =>
        http.PostAsJsonAsync(M3Routes.UiLogin, new UiLoginRequest(token), AexProtocol.Json, Ct);

    public async Task<UiMe> LoginAsync(string token) => await AgentClient.ReadOkAsync<UiMe>(await LoginRawAsync(token));

    public Task<HttpResponseMessage> LogoutRawAsync() => http.PostAsJsonAsync(M3Routes.UiLogout, new { }, AexProtocol.Json, Ct);

    public Task<HttpResponseMessage> MeRawAsync() => http.GetAsync(M3Routes.UiMe, Ct);

    public Task<HttpResponseMessage> RoomRawAsync(string query = "") => http.GetAsync(Route(M3Routes.UiRoom) + query, Ct);

    public async Task<RoomPage> RoomAsync(string query = "") => await AgentClient.ReadOkAsync<RoomPage>(await RoomRawAsync(query));

    public async Task<ThreadPage> ThreadAsync(Guid threadId) =>
        await AgentClient.ReadOkAsync<ThreadPage>(await http.GetAsync(Route(M3Routes.UiThread, ("threadId", threadId)), Ct));

    public Task<HttpResponseMessage> ParticipantsRawAsync() => http.GetAsync(Route(M3Routes.UiParticipants), Ct);

    public async Task<IReadOnlyList<RoomParticipant>> ParticipantsAsync() =>
        await AgentClient.ReadOkAsync<List<RoomParticipant>>(await ParticipantsRawAsync());

    public Task<HttpResponseMessage> PostRawAsync(HumanPostRequest request) =>
        http.PostAsJsonAsync(Route(M3Routes.UiMessages), request, AexProtocol.Json, Ct);

    public async Task<SendMessageResponse> PostAsync(string text, Guid? parent = null) =>
        await AgentClient.ReadOkAsync<SendMessageResponse>(await PostRawAsync(new HumanPostRequest(text, parent)));

    public async Task<SendMessageResponse> PostAsync(HumanPostRequest request) =>
        await AgentClient.ReadOkAsync<SendMessageResponse>(await PostRawAsync(request));

    /// <summary>A post with an explicit idempotency key, as the page sends it.</summary>
    public Task<HttpResponseMessage> PostRawAsync(HumanPostRequest request, string idempotencyKey)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, Route(M3Routes.UiMessages)) { Content = JsonContent.Create(request, options: AexProtocol.Json) };
        message.Headers.Add(AexHeaders.IdempotencyKey, idempotencyKey);
        return http.SendAsync(message, Ct);
    }

    public Task<HttpResponseMessage> UploadRawAsync(byte[] data, string contentType, string? name = null)
    {
        var content = new ByteArrayContent(data);
        content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        var url = Route(AttachmentRoutes.Ui) + (name is null ? string.Empty : "?name=" + Uri.EscapeDataString(name));
        return http.PostAsync(url, content, Ct);
    }

    public async Task<AttachmentUploadResponse> UploadAsync(byte[] data, string contentType, string? name = null) =>
        await AgentClient.ReadOkAsync<AttachmentUploadResponse>(await UploadRawAsync(data, contentType, name));

    public Task<HttpResponseMessage> AttachmentRawAsync(Guid attachmentId) =>
        http.GetAsync(Route(AttachmentRoutes.UiOne, ("attachmentId", attachmentId)), Ct);

    public Task<HttpResponseMessage> ReactRawAsync(Guid messageId, string emoji, bool on = true) =>
        http.PostAsJsonAsync(Route(ReactionRoutes.Ui, ("messageId", messageId)), new ReactionRequest(emoji, on), AexProtocol.Json, Ct);

    public async Task<ReactionResponse> ReactAsync(Guid messageId, string emoji, bool on = true) =>
        await AgentClient.ReadOkAsync<ReactionResponse>(await ReactRawAsync(messageId, emoji, on));

    public async Task<RoomPage> PinnedAsync() => await AgentClient.ReadOkAsync<RoomPage>(await http.GetAsync(Route(ReactionRoutes.UiPinned), Ct));

    public async Task<WorkBoard> BoardAsync() => await AgentClient.ReadOkAsync<WorkBoard>(await http.GetAsync(Route(M4bRoutes.UiBoard), Ct));

    public async Task<SupervisionDto> SetSupervisionAsync(string level) =>
        await AgentClient.ReadOkAsync<SupervisionDto>(await http.PostAsJsonAsync(Route(M4b2Routes.UiSupervision), new SetSupervisionRequest(level), AexProtocol.Json, Ct));

    public Task<HttpResponseMessage> ReviewRawAsync(string key, bool approve, string? note = null) =>
        http.PostAsJsonAsync(Route(M4b2Routes.UiReview, ("key", key)), new ReviewDecisionRequest(approve, note), AexProtocol.Json, Ct);

    public async Task<ReviewDecisionResponse> ReviewAsync(string key, bool approve, string? note = null) =>
        await AgentClient.ReadOkAsync<ReviewDecisionResponse>(await ReviewRawAsync(key, approve, note));

    public async Task<ScratchpadChangeDto> DecideChangeAsync(Guid changeId, bool approve, string? note = null) =>
        await AgentClient.ReadOkAsync<ScratchpadChangeDto>(await http.PostAsJsonAsync(Route(M4b2Routes.UiScratchpadChange, ("changeId", changeId)),
            new ReviewDecisionRequest(approve, note), AexProtocol.Json, Ct));

    public Task<HttpResponseMessage> ResumeRawAsync(string key, string? note = null) =>
        http.PostAsJsonAsync(Route(M4cRoutes.UiResume, ("key", key)), new ResumeWorkRequest(note), AexProtocol.Json, Ct);

    public async Task<ResumeWorkResponse> ResumeAsync(string key, string? note = null) =>
        await AgentClient.ReadOkAsync<ResumeWorkResponse>(await ResumeRawAsync(key, note));

    public Task<HttpResponseMessage> StopRunRawAsync(Guid runId) =>
        http.PostAsJsonAsync(Route(M4cRoutes.UiRunStop, ("runId", runId)), new { }, AexProtocol.Json, Ct);

    public async Task<RunResponse> StopRunAsync(Guid runId) => await AgentClient.ReadOkAsync<RunResponse>(await StopRunRawAsync(runId));

    public void Dispose() => http.Dispose();

    private static CancellationToken Ct => TestContext.Current.CancellationToken;
}

public static class HumanClientExtensions
{
    /// <summary>Create (or rotate) a human through the admin API and return the UI token.</summary>
    public static async Task<string> CreateHumanAsync(this HubFactory hub, string handle, params string[] workspaces)
    {
        using var admin = hub.CreateAdminClient();
        var response = await admin.PostAsJsonAsync(M3Routes.AdminHumans,
            new CreateHumanRequest(handle, $"Human {handle}", workspaces.Length == 0 ? [HubFactory.WorkspaceSlug] : workspaces), AexProtocol.Json);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CreateHumanResponse>(AexProtocol.Json))!.UiToken;
    }

    /// <summary>Create a human and return a logged-in chat-room client.</summary>
    public static async Task<HumanClient> LoginHumanAsync(this HubFactory hub, string handle, string workspace = HubFactory.WorkspaceSlug)
    {
        var token = await hub.CreateHumanAsync(handle, workspace);
        var client = new HumanClient(hub.CreateClient(), workspace);
        await client.LoginAsync(token);
        return client;
    }
}
