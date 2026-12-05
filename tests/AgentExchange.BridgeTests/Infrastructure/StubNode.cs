using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using AgentExchange.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentExchange.BridgeTests.Infrastructure;

public sealed record RecordedRequest(string Method, string Path, string Query, IReadOnlyDictionary<string, string> Headers, string Body)
{
    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// In-process fake of the Node local API (PROTOCOL §6) on Kestrel 127.0.0.1:0. Records every request, answers the
/// routes the bridge calls with canned DTOs, and lets a test override any route or stop the server.
/// </summary>
public sealed partial class StubNode : IAsyncDisposable
{
    public const string Workspace = "demo-engineering";
    public const string AgentId = "demo/claude-a";
    public const string NodeId = "demo-node-a";

    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private readonly ConcurrentDictionary<string, Func<RecordedRequest, IResult>> _overrides = new(StringComparer.Ordinal);
    private readonly WebApplication _app;
    private int _exchanges;
    private volatile string? _validToken;
    private bool _stopped;

    private StubNode(WebApplication app) => _app = app;

    public Uri Url { get; private set; } = null!;

    public Guid SessionId { get; } = Guid.CreateVersion7();

    public string? CurrentToken => _validToken;

    /// <summary>Requests made by tool calls (the bridge's read-only start-of-session snapshot is excluded).</summary>
    public IReadOnlyList<RecordedRequest> Requests => [.. _requests.Where(r => r.Header(AexHeaders.Purpose) != AexHeaders.SessionSnapshotPurpose)];

    /// <summary>The read-only calls the bridge made at startup to build its server instructions.</summary>
    public IReadOnlyList<RecordedRequest> SnapshotRequests => [.. _requests.Where(r => r.Header(AexHeaders.Purpose) == AexHeaders.SessionSnapshotPurpose)];

    /// <summary>Returned by <c>GET /local/v1/open-loops</c>.</summary>
    public OpenLoopsResponse OpenLoops { get; set; } = new([], []);

    /// <summary>Messages returned by <c>GET /local/v1/inbox</c>.</summary>
    public IReadOnlyList<MessageDto> InboxMessages { get; set; } = [];

    /// <summary>Returned by <c>GET /local/v1/workspace</c>.</summary>
    public WorkspaceInfoDto WorkspaceInfo { get; set; } = new(Workspace, "Demo Engineering",
        new SourceInfo(SourceKinds.Jira, "fake", SourceStatuses.Ok, "Jira DEMO", "https://example.atlassian.net", null, DateTimeOffset.UtcNow.AddMinutes(-3), null, ["DEMO"], 4),
        new SourceInfo(SourceKinds.Scratchpad, "fake", SourceStatuses.Ok, "DEMO epic scratchpad", null, "1a2b3c", DateTimeOffset.UtcNow.AddMinutes(-2), null));

    public static async Task<StubNode> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var stub = new StubNode(app);
        app.Run(stub.HandleAsync);
        await app.StartAsync();
        var address = app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First();
        stub.Url = new Uri(address);
        return stub;
    }

    public void On(string method, string path, Func<RecordedRequest, IResult> handler) => _overrides[method + " " + path] = handler;

    /// <summary>Simulates a Node restart: every local token issued so far becomes invalid.</summary>
    public void InvalidateTokens() => _validToken = null;

    public IReadOnlyList<RecordedRequest> RequestsTo(string method, string path) =>
        Requests.Where(r => r.Method == method && r.Path == path).ToList();

    public async Task<RecordedRequest> WaitForAsync(string method, string path, TimeSpan timeout, int count = 1)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var matches = RequestsTo(method, path);
            if (matches.Count >= count)
            {
                return matches[count - 1];
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"No {method} {path} (x{count}) within {timeout}. Seen: {string.Join(", ", Requests.Select(r => r.Method + " " + r.Path))}");
    }

    public async Task StopAsync()
    {
        if (!_stopped)
        {
            _stopped = true;
            await _app.StopAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        await _app.DisposeAsync();
    }

    public static IResult Problem(int status, string code, string detail) =>
        Results.Problem(statusCode: status, title: code, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });

    private async Task HandleAsync(HttpContext http)
    {
        using var reader = new StreamReader(http.Request.Body);
        var body = await reader.ReadToEndAsync();
        var headers = http.Request.Headers.ToDictionary(h => h.Key, h => h.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        var request = new RecordedRequest(http.Request.Method, http.Request.Path.Value ?? "", http.Request.QueryString.Value ?? "", headers, body);
        _requests.Enqueue(request);

        var result = _overrides.TryGetValue(request.Method + " " + request.Path, out var handler) ? handler(request) : Default(request);
        await result.ExecuteAsync(http);
    }

    private IResult Default(RecordedRequest r)
    {
        if (r.Method == "POST" && r.Path == LocalRoutes.Sessions)
        {
            var n = Interlocked.Increment(ref _exchanges);
            _validToken = $"aexl_stub-{n}";
            return Json(new LocalSessionResponse(_validToken, SessionId, Workspace, AgentId, NodeId, DateTimeOffset.UtcNow.AddSeconds(120)));
        }

        if (r.Header("Authorization") != $"Bearer {_validToken}" || _validToken is null)
        {
            return Problem(401, ErrorCodes.LocalTokenInvalid, "Unknown local token; exchange the grant again.");
        }

        var now = DateTimeOffset.UtcNow;
        var path = r.Path;
        return (r.Method, path) switch
        {
            ("POST", LocalRoutes.SessionHeartbeat) => Json(new LeaseResponse(now.AddSeconds(120))),
            ("POST", LocalRoutes.SessionEnd) => Results.NoContent(),
            ("GET", LocalRoutes.WhoAmI) => Json(new WhoAmIResponse(NodeId, Workspace, AgentId, SessionId, ["backend"], ["code"], NodeStates.Online, true, "http://127.0.0.1:7000", 42, 0)),
            ("GET", LocalRoutes.Agents) => Json(new[] { new AgentDto(Workspace, AgentId, "alice", "claude-code", ["backend"], ["code"], null, true) }),
            ("POST", LocalRoutes.Messages) => Json(new SendMessageResponse(Guid.CreateVersion7(), Guid.CreateVersion7(), now, false)),
            ("GET", LocalRoutes.Inbox) => Json(new InboxPage(InboxMessages, null)),
            ("GET", LocalRoutes.WorkItems) => Json(new[] { WorkItem() }),
            ("GET", LocalRoutes.OpenLoops) => Json(OpenLoops),
            ("POST", M4bRoutes.LocalWorkNext) => Json(new WorkNextResponse(WorkItem(), Claim(Guid.CreateVersion7(), "DEMO-142", "active"), ["DEMO-144"], [], "Claimed DEMO-142.")),
            ("GET", M4bRoutes.LocalDecisions) => Json(new DecisionLogResponse([])),
            ("POST", M4b2Routes.LocalScratchpadChanges) => Json(new ScratchpadUpdateResponse(
                new ScratchpadChangeDto(Guid.CreateVersion7(), "demo-engineering", ScratchpadOps.ResolveQuestion, "0..1", "DEMO-142", "DEMO-142: score range?", null,
                    "demo/claude-a", SupervisionLevels.Autonomous, ScratchpadChangeStatuses.Applied, DateTimeOffset.UtcNow), "Applied.")),
            _ when path.StartsWith("/local/v1/epics/", StringComparison.Ordinal) => Json(new EpicDto(new EpicProgress("DEMO-140", "Epic", 1, 0, 0, 0, 1, false, []), [WorkItem()])),
            _ when path.StartsWith("/local/v1/work-items/", StringComparison.Ordinal) && path.EndsWith("/complete", StringComparison.Ordinal) =>
                Json(new WorkCompleteResponse(WorkItem(), Guid.CreateVersion7(), Guid.CreateVersion7(), ["DEMO-143"], null)),
            ("GET", CatchUpRoutes.Local) => Json(new CatchUpResponse("o1.t1", now.AddMinutes(-5), now, InboxMessages.Count, InboxMessages, 0, [], [], OpenLoops)),
            ("GET", M3Routes.LocalWorkspaceInfo) => Json(WorkspaceInfo),
            ("GET", M3Routes.LocalScratchpad) => Json(new ScratchpadDto(WorkspaceInfo.Scratchpad, "# DEMO epic scratchpad\n\n- decision one", false)),
            _ when ThreadRegex().Match(path) is { Success: true } m => Json(new ThreadPage(Guid.Parse(m.Groups[1].Value), "DEMO-142 API contract", "DEMO-142", InboxMessages, null)),
            _ when RepliesRegex().IsMatch(path) => Json(new SendMessageResponse(Guid.CreateVersion7(), Guid.CreateVersion7(), now, false)),
            _ when ReceiptRegex().Match(path) is { Success: true } m => Json(new ReceiptResponse(Guid.Parse(m.Groups[1].Value), AgentId,
                m.Groups[2].Value == "read" ? now : null, m.Groups[2].Value == "ack" ? now : null)),
            _ when ReactionRegex().Match(path) is { Success: true } m => Json(new ReactionResponse(Guid.Parse(m.Groups[1].Value), AgentId, Reactions.ThumbsUp, true, true, now)),
            _ when ClaimsRegex().Match(path) is { Success: true } m => Json(Claim(Guid.CreateVersion7(), Uri.UnescapeDataString(m.Groups[1].Value), "active")),
            _ when ClaimActionRegex().Match(path) is { Success: true } m => Json(Claim(Guid.Parse(m.Groups[1].Value), "DEMO-142", m.Groups[2].Value == "release" ? "released" : "active")),
            _ when WorkItemRegex().Match(path) is { Success: true } m => Json(new WorkContextDto(WorkItem() with { Key = Uri.UnescapeDataString(m.Groups[1].Value) }, [], "internal", now)),
            _ => Problem(404, ErrorCodes.NotFound, $"No stub route for {r.Method} {path}."),
        };
    }

    private static WorkItemDto WorkItem() => new(Workspace, "DEMO-142", "Score API", null, ["scores normalized"], null, []);

    private ClaimDto Claim(Guid id, string key, string state) =>
        new(id, Workspace, key, "work", AgentId, SessionId, 7, state, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(15));

    private static IResult Json<T>(T value) => Results.Json(value, AexProtocol.Json);

    [GeneratedRegex("^/local/v1/threads/([0-9a-fA-F-]{36})$")]
    private static partial Regex ThreadRegex();

    [GeneratedRegex("^/local/v1/threads/([0-9a-fA-F-]{36})/replies$")]
    private static partial Regex RepliesRegex();

    [GeneratedRegex("^/local/v1/messages/([0-9a-fA-F-]{36})/(read|ack)$")]
    private static partial Regex ReceiptRegex();

    [GeneratedRegex("^/local/v1/messages/([0-9a-fA-F-]{36})/reactions$")]
    private static partial Regex ReactionRegex();

    [GeneratedRegex("^/local/v1/work-items/([^/]+)/claims$")]
    private static partial Regex ClaimsRegex();

    [GeneratedRegex("^/local/v1/claims/([0-9a-fA-F-]{36})/(renew|release)$")]
    private static partial Regex ClaimActionRegex();

    [GeneratedRegex("^/local/v1/work-items/([^/]+)$")]
    private static partial Regex WorkItemRegex();
}
