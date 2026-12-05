using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runtime;

/// <summary>
/// Authenticated REST client from this Node to the Hub. Every request carries the node token; agent
/// actions additionally carry the session delegation (ADR-0002). Failures surface as
/// <see cref="HubException"/> — never as fabricated success.
/// </summary>
public sealed class HubClient(HttpClient http, NodeConfig config, NodeStateStore state, NodeStatusTracker status)
{
    private string? _token;

    public string NodeId => config.NodeId;

    public Task<NodeConnectResponse> ConnectAsync(CancellationToken ct) =>
        SendAsync<NodeConnectResponse>(HttpMethod.Post, Route(HubRoutes.NodeConnect),
            new NodeConnectRequest(typeof(HubClient).Assembly.GetName().Version?.ToString() ?? "0.0.0",
                System.Runtime.InteropServices.RuntimeInformation.OSDescription, config.DeviceAlias), ct: ct);

    public Task<LeaseResponse> HeartbeatAsync(CancellationToken ct) =>
        SendAsync<LeaseResponse>(HttpMethod.Post, Route(HubRoutes.NodeHeartbeat), ct: ct);

    public Task<NodeStatusResponse> StatusAsync(CancellationToken ct) =>
        SendAsync<NodeStatusResponse>(HttpMethod.Get, Route(HubRoutes.NodeStatus), ct: ct);

    public Task<EventPage> EventsAsync(long after, int limit, CancellationToken ct) =>
        SendAsync<EventPage>(HttpMethod.Get, Route(HubRoutes.NodeEvents) + $"?after={after}&limit={limit}", ct: ct);

    public Task<StartSessionResponse> StartSessionAsync(StartSessionRequest request, CancellationToken ct) =>
        SendAsync<StartSessionResponse>(HttpMethod.Post, Route(HubRoutes.NodeSessions), request, ct: ct);

    public Task<LeaseResponse> SessionHeartbeatAsync(Guid sessionId, string delegation, CancellationToken ct) =>
        SendAsync<LeaseResponse>(HttpMethod.Post,
            HubRoutes.Format(HubRoutes.SessionHeartbeat, ("nodeId", NodeId), ("sessionId", sessionId)), delegation: delegation, ct: ct);

    public async Task EndSessionAsync(Guid sessionId, string delegation, CancellationToken ct) =>
        await SendRawAsync(HttpMethod.Post,
            HubRoutes.Format(HubRoutes.SessionEnd, ("nodeId", NodeId), ("sessionId", sessionId)), null, delegation, null, null, ct);

    public async Task<T> SendAsync<T>(
        HttpMethod method,
        string pathAndQuery,
        object? body = null,
        string? delegation = null,
        string? idempotencyKey = null,
        string? purpose = null,
        CancellationToken ct = default)
    {
        using var response = await SendRawAsync(method, pathAndQuery, body, delegation, idempotencyKey, purpose, ct);
        return (await response.Content.ReadFromJsonAsync<T>(AexProtocol.Json, ct))!;
    }

    /// <summary>Sends and returns a successful response; throws <see cref="HubException"/> otherwise.</summary>
    public async Task<HttpResponseMessage> SendRawAsync(
        HttpMethod method,
        string pathAndQuery,
        object? body,
        string? delegation,
        string? idempotencyKey,
        string? purpose,
        CancellationToken ct)
    {
        using var request = CreateRequest(method, pathAndQuery, delegation, idempotencyKey, null, purpose);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body, body.GetType(), options: AexProtocol.Json);
        }

        var response = await TransportAsync(request, ct);
        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            throw await HubException.FromResponseAsync(response, ct);
        }
    }

    /// <summary>
    /// Forwards an agent request verbatim (body bytes as given) and returns whatever the Hub answered,
    /// success or problem. Only transport failures throw (<see cref="HubException.Unavailable"/>).
    /// </summary>
    public async Task<HttpResponseMessage> ForwardAsync(
        HttpMethod method,
        string pathAndQuery,
        HttpContent? content,
        string delegation,
        string? idempotencyKey,
        string? correlationId,
        string? purpose,
        CancellationToken ct)
    {
        using var request = CreateRequest(method, pathAndQuery, delegation, idempotencyKey, correlationId, purpose);
        request.Content = content;
        return await TransportAsync(request, ct);
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string pathAndQuery, string? delegation, string? idempotencyKey, string? correlationId, string? purpose)
    {
        var request = new HttpRequestMessage(method, pathAndQuery);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _token ??= state.ReadNodeToken());
        if (delegation is not null)
        {
            request.Headers.Add(AexHeaders.Delegation, delegation);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation(AexHeaders.IdempotencyKey, idempotencyKey);
        }

        if (correlationId is not null)
        {
            request.Headers.TryAddWithoutValidation(AexHeaders.CorrelationId, correlationId);
        }

        if (purpose is not null)
        {
            request.Headers.TryAddWithoutValidation(AexHeaders.Purpose, purpose);
        }

        return request;
    }

    private async Task<HttpResponseMessage> TransportAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(request, ct);
        }
        catch (HttpRequestException ex)
        {
            status.MarkHubUnreachable();
            throw HubException.Unavailable($"Hub unreachable at {http.BaseAddress}: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            status.MarkHubUnreachable();
            throw HubException.Unavailable($"Hub request timed out ({http.BaseAddress}).");
        }

        status.MarkHubContact();
        return response;
    }

    private string Route(string template) => HubRoutes.Format(template, ("nodeId", NodeId));
}

/// <summary>A Hub refusal (problem details) or unavailability, preserving status and stable code.</summary>
public sealed class HubException(int status, string code, string detail, string? rawProblem = null) : Exception(detail)
{
    public int Status { get; } = status;

    public string Code { get; } = code;

    /// <summary>The Hub's problem JSON, forwarded verbatim to local callers when present.</summary>
    public string? RawProblem { get; } = rawProblem;

    public bool IsUnavailable => Status is (int)HttpStatusCode.ServiceUnavailable or (int)HttpStatusCode.BadGateway;

    public static HubException Unavailable(string detail) =>
        new((int)HttpStatusCode.ServiceUnavailable, ErrorCodes.HubUnavailable, detail);

    public static async Task<HubException> FromResponseAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var raw = await response.Content.ReadAsStringAsync(ct);
        var code = ErrorCodes.HubUnavailable;
        var detail = $"Hub returned {(int)response.StatusCode} {response.ReasonPhrase}";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            if (doc.RootElement.TryGetProperty("code", out var c))
            {
                code = c.GetString() ?? code;
            }

            if (doc.RootElement.TryGetProperty("detail", out var d))
            {
                detail = d.GetString() ?? detail;
            }
        }
        catch (JsonException)
        {
            raw = string.Empty;
        }

        if ((int)response.StatusCode < 500 && code == ErrorCodes.HubUnavailable)
        {
            code = response.StatusCode == HttpStatusCode.Unauthorized ? ErrorCodes.Unauthenticated : ErrorCodes.ValidationFailed;
        }

        return new HubException((int)response.StatusCode, code, detail, string.IsNullOrEmpty(raw) ? null : raw);
    }
}
