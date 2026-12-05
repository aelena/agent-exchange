using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.Contracts;

namespace AgentExchange.McpBridge;

/// <summary>A failure surfaced to the agent as an MCP tool error: <c>{ "code", "status", "message" }</c>.</summary>
internal sealed record BridgeError(string Code, int Status, string Message)
{
    public string ToJson() => new JsonObject
    {
        ["code"] = Code,
        ["status"] = Status,
        ["message"] = Message,
    }.ToJsonString();
}

/// <summary>Outcome of one call to the Node local API: either a JSON body or a <see cref="BridgeError"/>.</summary>
internal sealed record NodeResult(JsonNode? Body, BridgeError? Error)
{
    public bool Ok => Error is null;
}

internal sealed class BridgeException(BridgeError error) : Exception(error.Message)
{
    public BridgeError Error { get; } = error;
}

/// <summary>
/// Thin HTTP client for the Node local API (PROTOCOL §6). Holds the grant (read once from the grant file) and the
/// current local session token, both only in memory. When the Node restarted (<c>401 local_token_invalid</c>) the
/// grant is exchanged again once and the call retried with the same idempotency key.
/// </summary>
internal sealed class NodeClient : IDisposable
{
    private readonly HttpClient _http;
    private readonly string _grant;
    private readonly string? _runtimeRef;
    private readonly SemaphoreSlim _exchangeLock = new(1, 1);
    private volatile LocalSessionResponse? _session;

    public NodeClient(Uri nodeUrl, string grant, string? runtimeRef, HttpMessageHandler? handler = null)
    {
        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.BaseAddress = nodeUrl;
        _http.Timeout = TimeSpan.FromSeconds(30);
        _grant = grant;
        _runtimeRef = runtimeRef;
    }

    public Uri NodeUrl => _http.BaseAddress!;

    public LocalSessionResponse? Session => _session;

    /// <summary>Presents the launch grant and stores the fresh session's local token (PROTOCOL §6.1).</summary>
    public async Task<LocalSessionResponse> ExchangeGrantAsync(CancellationToken ct)
    {
        var request = new LocalSessionRequest(_grant, _runtimeRef, Environment.ProcessId);
        var result = await SendOnceAsync(HttpMethod.Post, LocalRoutes.Sessions, request, idempotencyKey: null, token: null, ct);
        if (!result.Ok)
        {
            throw new BridgeException(result.Error!);
        }

        var session = result.Body.Deserialize<LocalSessionResponse>(AexProtocol.Json)
            ?? throw new BridgeException(new BridgeError("invalid_response", 502, "The Node returned an empty session response."));
        _session = session;
        return session;
    }

    /// <summary>Calls an agent route with the local session token.</summary>
    public async Task<NodeResult> CallAsync(HttpMethod method, string path, object? body, string? idempotencyKey, CancellationToken ct, string? purpose = null)
    {
        var session = _session ?? throw new InvalidOperationException("No local session; exchange the grant first.");
        var result = await SendOnceAsync(method, path, body, idempotencyKey, session.LocalToken, ct, purpose);
        if (result.Error is { Code: ErrorCodes.LocalTokenInvalid } && await TryReExchangeAsync(session, ct))
        {
            result = await SendOnceAsync(method, path, body, idempotencyKey, _session!.LocalToken, ct, purpose);
        }

        return result;
    }

    /// <summary>Ends the session (best effort); afterwards the token is forgotten.</summary>
    public async Task<NodeResult> EndAsync(CancellationToken ct)
    {
        var session = _session;
        if (session is null)
        {
            return new NodeResult(null, null);
        }

        var result = await SendOnceAsync(HttpMethod.Post, LocalRoutes.SessionEnd, null, null, session.LocalToken, ct);
        _session = null;
        return result;
    }

    private async Task<bool> TryReExchangeAsync(LocalSessionResponse stale, CancellationToken ct)
    {
        await _exchangeLock.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(_session, stale))
            {
                return _session is not null; // another call already re-exchanged
            }

            await ExchangeGrantAsync(ct);
            return true;
        }
        catch (BridgeException)
        {
            return false;
        }
        finally
        {
            _exchangeLock.Release();
        }
    }

    private async Task<NodeResult> SendOnceAsync(HttpMethod method, string path, object? body, string? idempotencyKey, string? token, CancellationToken ct, string? purpose = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (purpose is not null)
        {
            request.Headers.TryAddWithoutValidation(AexHeaders.Purpose, purpose);
        }

        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        if (idempotencyKey is not null)
        {
            request.Headers.TryAddWithoutValidation(AexHeaders.IdempotencyKey, idempotencyKey);
        }

        if (body is not null)
        {
            var json = JsonSerializer.Serialize(body, body.GetType(), AexProtocol.Json);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        try
        {
            using var response = await _http.SendAsync(request, ct);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
            {
                return new NodeResult(ParseJson(text), null);
            }

            return new NodeResult(null, ToError(response.StatusCode, text));
        }
        catch (HttpRequestException ex)
        {
            return new NodeResult(null, Unreachable(ex.Message));
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return new NodeResult(null, Unreachable("the request timed out"));
        }
    }

    private BridgeError Unreachable(string detail) =>
        new(BridgeErrorCodes.NodeUnavailable, (int)HttpStatusCode.ServiceUnavailable,
            $"The local AgentExchange Node at {NodeUrl} is not reachable ({detail}). Nothing was sent; retry later or ask your human to check the Node.");

    private static JsonNode? ParseJson(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return JsonValue.Create(text);
        }
    }

    /// <summary>Maps an RFC 9457 problem (or any non-2xx body) to the stable tool error shape.</summary>
    internal static BridgeError ToError(HttpStatusCode status, string text)
    {
        string? code = null, message = null;
        if (ParseJson(text) is JsonObject problem)
        {
            code = AsString(problem["code"]);
            message = AsString(problem["detail"]) ?? AsString(problem["title"]);
        }

        var numeric = (int)status;
        code ??= status switch
        {
            HttpStatusCode.Unauthorized => ErrorCodes.Unauthenticated,
            HttpStatusCode.NotFound => ErrorCodes.NotFound,
            HttpStatusCode.TooManyRequests => ErrorCodes.RateLimited,
            _ => $"http_{numeric}",
        };
        message ??= string.IsNullOrWhiteSpace(text) ? $"The Node answered HTTP {numeric}." : text.Trim();
        return new BridgeError(code, numeric, message);
    }

    private static string? AsString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    public void Dispose()
    {
        _http.Dispose();
        _exchangeLock.Dispose();
    }
}

/// <summary>Error codes produced by the bridge itself (in addition to the Hub/Node codes passed through).</summary>
internal static class BridgeErrorCodes
{
    /// <summary>The Node local API could not be reached (connection refused, timeout). Distinct from
    /// <c>hub_unavailable</c>, which the Node returns when it is up but cannot reach the Hub.</summary>
    public const string NodeUnavailable = ErrorCodes.NodeUnavailable;

    /// <summary>Tool arguments failed local validation; nothing was sent.</summary>
    public const string InvalidArguments = ErrorCodes.ValidationFailed;
}
