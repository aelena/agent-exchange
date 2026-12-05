using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runner;

/// <summary>A local API answer the runner can't use: a problem from the Hub or the Node, relayed as-is.</summary>
public sealed class RunnerApiException(HttpStatusCode status, string body)
    : Exception($"{(int)status}: {(body.Length > 400 ? body[..400] : body)}")
{
    public HttpStatusCode Status { get; } = status;
}

/// <summary>
/// The runner's view of its Node (PROTOCOL §6): a local session of its own (so its run record and the agent's mail can
/// be read between turns, when no Claude and no bridge is running), and the grant-authenticated <c>pending</c> wait.
/// </summary>
public sealed class RunnerNodeClient(Uri nodeUrl, string grant) : IDisposable
{
    private readonly HttpClient _http = new() { BaseAddress = nodeUrl, Timeout = TimeSpan.FromSeconds(M4Routes.MaxWaitSeconds + 30) };
    private LocalSessionResponse? _session;

    public LocalSessionResponse Session => _session ?? throw new InvalidOperationException("No local session yet.");

    public async Task<LocalSessionResponse> StartSessionAsync(CancellationToken ct)
    {
        using var response = await _http.PostAsJsonAsync(LocalRoutes.Sessions,
            new LocalSessionRequest(grant, "aex-agent-run", Environment.ProcessId), AexProtocol.Json, ct);
        _session = await ReadAsync<LocalSessionResponse>(response, ct);
        return _session;
    }

    /// <summary>Keeps the local session alive; starts a new one if the Node forgot it (restarted, or idle too long).</summary>
    public async Task HeartbeatAsync(CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, LocalRoutes.SessionHeartbeat, null, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            await StartSessionAsync(ct);
            return;
        }

        await ReadAsync<object>(response, ct, allowEmpty: true);
    }

    public async Task EndSessionAsync(CancellationToken ct)
    {
        if (_session is not null)
        {
            using var _ = await SendAsync(HttpMethod.Post, LocalRoutes.SessionEnd, null, ct);
            _session = null;
        }
    }

    public Task<RunResponse> StartRunAsync(StartRunRequest request, CancellationToken ct) =>
        CallAsync<RunResponse>(HttpMethod.Post, M4cRoutes.LocalRuns, request, ct);

    public Task<RunResponse> UpdateRunAsync(Guid runId, RunUpdateRequest request, CancellationToken ct) =>
        CallAsync<RunResponse>(HttpMethod.Post, M4cRoutes.LocalRun.Replace("{runId}", runId.ToString(), StringComparison.Ordinal), request, ct);

    public Task<RunResponse> GetRunAsync(Guid runId, CancellationToken ct) =>
        CallAsync<RunResponse>(HttpMethod.Get, M4cRoutes.LocalRun.Replace("{runId}", runId.ToString(), StringComparison.Ordinal), null, ct);

    public Task<EpicDto> EpicAsync(string key, CancellationToken ct) =>
        CallAsync<EpicDto>(HttpMethod.Get, M4bRoutes.LocalEpic.Replace("{key}", Uri.EscapeDataString(key), StringComparison.Ordinal), null, ct);

    /// <summary>What is waiting for the agent; with <paramref name="waitSeconds"/>, blocks until new mail or a Stop after <paramref name="since"/>.</summary>
    public async Task<PendingSummary> PendingAsync(int waitSeconds, long? since, CancellationToken ct)
    {
        var query = waitSeconds > 0 && since is { } v ? $"?wait={waitSeconds}&since={v}" : string.Empty;
        using var request = new HttpRequestMessage(HttpMethod.Get, M4Routes.LocalPending + query);
        request.Headers.Add(M4Routes.GrantHeader, grant);
        using var response = await _http.SendAsync(request, ct);
        return await ReadAsync<PendingSummary>(response, ct);
    }

    public void Dispose() => _http.Dispose();

    private async Task<T> CallAsync<T>(HttpMethod method, string route, object? body, CancellationToken ct)
    {
        using var response = await SendAsync(method, route, body, ct);
        if (response.StatusCode == HttpStatusCode.Unauthorized)
        {
            // The Node restarted or dropped the idle session: open a new one and try once more.
            await StartSessionAsync(ct);
            using var retry = await SendAsync(method, route, body, ct);
            return await ReadAsync<T>(retry, ct);
        }

        return await ReadAsync<T>(response, ct);
    }

    private Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, object? body, CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, route)
        {
            Content = body is null ? (method == HttpMethod.Post ? JsonContent.Create(new { }, options: AexProtocol.Json) : null) : JsonContent.Create(body, body.GetType(), options: AexProtocol.Json),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Session.LocalToken);
        return _http.SendAsync(request, ct);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct, bool allowEmpty = false)
    {
        if (!response.IsSuccessStatusCode)
        {
            throw new RunnerApiException(response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }

        if (allowEmpty && response.Content.Headers.ContentLength is 0 or null)
        {
            return default!;
        }

        return (await response.Content.ReadFromJsonAsync<T>(AexProtocol.Json, ct))!;
    }
}
