using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentExchange.NodeContractTests.Infrastructure;

/// <summary>What the stub Hub saw, per request.</summary>
public sealed record RecordedRequest(
    string Method,
    string Path,
    string Query,
    string? Authorization,
    string? Delegation,
    string? IdempotencyKey,
    string Body,
    string? Purpose = null);

/// <summary>A canned answer that bypasses the stub's normal behaviour.</summary>
public sealed record CannedResponse(int Status, string ContentType, byte[] Body);

public sealed record StubSession(Guid SessionId, string Workspace, string AgentId, string Delegation)
{
    public bool Ended { get; set; }
}

/// <summary>
/// In-process stand-in for the Hub on a free loopback port: implements the node, session and workspace
/// routes the Node calls, a minimal <c>/hubs/nodes</c> SignalR hub, records every request, and can be told
/// to answer with canned problems or be stopped to simulate an outage.
/// </summary>
public sealed class StubHub : IAsyncDisposable
{
    public const string NodeToken = "aexn_node-t.stub-secret";

    private WebApplication? _app;

    public string Url { get; private set; } = string.Empty;

    public ConcurrentQueue<RecordedRequest> Requests { get; } = new();

    public ConcurrentDictionary<Guid, StubSession> Sessions { get; } = new();

    public List<AgentRef> HostedAgents { get; } = [];

    public List<AgentDto> Agents { get; } = [];

    public ConcurrentQueue<EventRecordDto> Events { get; } = new();

    /// <summary>Return non-null to answer a request with a canned response.</summary>
    public Func<RecordedRequest, CannedResponse?>? Override { get; set; }

    public IReadOnlyList<RecordedRequest> RequestsTo(string pathFragment) =>
        [.. Requests.Where(r => r.Path.Contains(pathFragment, StringComparison.Ordinal))];

    public static async Task<StubHub> StartAsync(CancellationToken ct)
    {
        var hub = new StubHub();
        await hub.StartCoreAsync(ct);
        return hub;
    }

    public async Task StopAsync()
    {
        if (_app is not null)
        {
            await _app.StopAsync(CancellationToken.None);
            await _app.DisposeAsync();
            _app = null;
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    private async Task StartCoreAsync(CancellationToken ct)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(k => k.Listen(IPAddress.Loopback, 0));
        builder.Services.AddSignalR();
        var app = builder.Build();

        app.Use(async (http, next) =>
        {
            http.Request.EnableBuffering();
            string body;
            using (var reader = new StreamReader(http.Request.Body, Encoding.UTF8, leaveOpen: true))
            {
                body = await reader.ReadToEndAsync(http.RequestAborted);
            }

            http.Request.Body.Position = 0;
            var recorded = new RecordedRequest(
                http.Request.Method,
                http.Request.Path.Value ?? string.Empty,
                http.Request.QueryString.Value ?? string.Empty,
                Header(http, "Authorization"),
                Header(http, AexHeaders.Delegation),
                Header(http, AexHeaders.IdempotencyKey),
                body,
                Header(http, AexHeaders.Purpose));
            if (!recorded.Path.StartsWith(AexProtocol.NodesHubPath, StringComparison.Ordinal))
            {
                Requests.Enqueue(recorded);
            }

            if (Override?.Invoke(recorded) is { } canned)
            {
                http.Response.StatusCode = canned.Status;
                http.Response.ContentType = canned.ContentType;
                await http.Response.Body.WriteAsync(canned.Body, http.RequestAborted);
                return;
            }

            await next(http);
        });

        app.MapHub<StubNodesHub>(AexProtocol.NodesHubPath);

        app.MapPost(HubRoutes.NodeConnect, (string nodeId) => Json(new NodeConnectResponse(
            nodeId, "owner", HostedAgents, Events.IsEmpty ? 0 : Events.Max(e => e.Seq), DateTimeOffset.UtcNow, 30)));
        app.MapPost(HubRoutes.NodeHeartbeat, () => Json(new LeaseResponse(DateTimeOffset.UtcNow.AddSeconds(90))));
        app.MapGet(HubRoutes.NodeEvents, (long after) =>
        {
            var events = Events.Where(e => e.Seq > after).OrderBy(e => e.Seq).ToList();
            return Json(new EventPage(events, events.Count == 0 ? after : events[^1].Seq, false));
        });

        app.MapPost(HubRoutes.NodeSessions, async (string nodeId, HttpContext http) =>
        {
            var request = await http.Request.ReadFromJsonAsync<StartSessionRequest>(AexProtocol.Json, http.RequestAborted);
            if (request is null || !HostedAgents.Any(a => a.Workspace == request.Workspace && a.AgentId == request.AgentId))
            {
                return Problem(403, ErrorCodes.AgentNotHosted, "agent not hosted");
            }

            var session = new StubSession(Guid.CreateVersion7(), request.Workspace, request.AgentId, "aexd_" + Guid.NewGuid().ToString("N"));
            Sessions[session.SessionId] = session;
            return Json(new StartSessionResponse(session.SessionId, session.Workspace, session.AgentId, nodeId, session.Delegation,
                DateTimeOffset.UtcNow.AddSeconds(120)));
        });
        app.MapPost(HubRoutes.SessionHeartbeat, (Guid sessionId, HttpContext http) =>
            SessionFor(http) is { } s && s.SessionId == sessionId && !s.Ended
                ? Json(new LeaseResponse(DateTimeOffset.UtcNow.AddSeconds(120)))
                : Problem(401, ErrorCodes.DelegationInvalid, "bad delegation"));
        app.MapPost(HubRoutes.SessionEnd, (Guid sessionId, HttpContext http) =>
        {
            if (SessionFor(http) is not { } s || s.SessionId != sessionId)
            {
                return Problem(401, ErrorCodes.DelegationInvalid, "bad delegation");
            }

            s.Ended = true;
            return Results.NoContent();
        });

        app.MapGet(HubRoutes.Agents, (HttpContext http) =>
            SessionFor(http) is null ? Problem(401, ErrorCodes.DelegationInvalid, "bad delegation") : Json(Agents));

        // Every other workspace route echoes what it received, so tests can see what the Node forwarded.
        app.Map(HubRoutes.Api + "/workspaces/{workspace}/{**rest}", (string workspace, string rest, HttpContext http) =>
        {
            var session = SessionFor(http);
            if (session is null)
            {
                return Problem(401, ErrorCodes.DelegationInvalid, "bad delegation");
            }

            var echo = new JsonObject
            {
                ["method"] = http.Request.Method,
                ["workspace"] = workspace,
                ["rest"] = rest,
                ["query"] = http.Request.QueryString.Value,
                ["sessionId"] = session.SessionId.ToString(),
                ["agentId"] = session.AgentId,
                ["idempotencyKey"] = Header(http, AexHeaders.IdempotencyKey),
            };
            return Results.Text(echo.ToJsonString(), "application/json");
        });

        await app.StartAsync(ct);
        _app = app;
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        Url = address.Replace("[::]", "127.0.0.1", StringComparison.Ordinal);
    }

    private StubSession? SessionFor(HttpContext http)
    {
        if (Header(http, "Authorization") != "Bearer " + NodeToken)
        {
            return null;
        }

        var delegation = Header(http, AexHeaders.Delegation);
        return Sessions.Values.FirstOrDefault(s => s.Delegation == delegation && !s.Ended);
    }

    private static string? Header(HttpContext http, string name) =>
        http.Request.Headers.TryGetValue(name, out var v) ? v.ToString() : null;

    private static IResult Json<T>(T value) => Results.Json(value, AexProtocol.Json);

    public static IResult Problem(int status, string code, string detail) =>
        Results.Problem(statusCode: status, title: code, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });

    public static CannedResponse ProblemJson(int status, string code, string detail) =>
        new(status, "application/problem+json", Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            type = "https://agent-exchange.dev/problems/" + code,
            title = code,
            status,
            detail,
            code,
        })));
}

/// <summary>Accepts the Node's SignalR connection; the stub never sends hints (tests drive catch-up directly).</summary>
public sealed class StubNodesHub : Hub;
