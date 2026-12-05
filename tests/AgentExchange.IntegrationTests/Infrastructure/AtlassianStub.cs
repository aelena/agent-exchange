using System.Collections.Concurrent;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AgentExchange.IntegrationTests.Infrastructure;

public sealed record StubRequest(string Method, string Path, string Query, string? Authorization, string Body);

/// <summary>
/// In-process stand-in for the Jira Cloud and Confluence Cloud REST APIs on Kestrel 127.0.0.1:0. Each route is a
/// handler the test sets; every request is recorded (method, path, query, Authorization header, body).
/// </summary>
public sealed class AtlassianStub : IAsyncDisposable
{
    private readonly ConcurrentQueue<StubRequest> _requests = new();
    private readonly ConcurrentDictionary<string, Func<StubRequest, int, IResult>> _routes = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _hits = new(StringComparer.Ordinal);
    private readonly WebApplication _app;
    private bool _stopped;

    private AtlassianStub(WebApplication app) => _app = app;

    public Uri Url { get; private set; } = null!;

    public string BaseUrl => Url.ToString().TrimEnd('/');

    public IReadOnlyList<StubRequest> Requests => [.. _requests];

    public static async Task<AtlassianStub> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var stub = new AtlassianStub(app);
        app.Run(stub.HandleAsync);
        await app.StartAsync();
        stub.Url = new Uri(app.Services.GetRequiredService<IServer>().Features.GetRequiredFeature<IServerAddressesFeature>().Addresses.First());
        return stub;
    }

    /// <summary>Handler for <c>METHOD path</c>; it receives the request and the 1-based hit count for that route.</summary>
    public void On(string method, string path, Func<StubRequest, int, IResult> handler) => _routes[method + " " + path] = handler;

    public static IResult Json(string json, int status = 200) => Results.Content(json, "application/json", statusCode: status);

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

    private async Task HandleAsync(HttpContext http)
    {
        using var reader = new StreamReader(http.Request.Body);
        var body = await reader.ReadToEndAsync();
        var request = new StubRequest(http.Request.Method, http.Request.Path.Value ?? string.Empty, http.Request.QueryString.Value ?? string.Empty,
            http.Request.Headers.Authorization.ToString() is { Length: > 0 } auth ? auth : null, body);
        _requests.Enqueue(request);
        var key = request.Method + " " + request.Path;
        var hit = _hits.AddOrUpdate(key, 1, (_, n) => n + 1);
        var result = _routes.TryGetValue(key, out var handler)
            ? handler(request, hit)
            : Results.Json(new { errorMessages = new[] { "no stub route " + key } }, statusCode: 404);
        await result.ExecuteAsync(http);
    }
}
