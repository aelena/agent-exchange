using System.Text.Json.Nodes;
using AgentExchange.Contracts;
using AgentExchange.McpBridge;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;

// stdout is the MCP channel: nothing in this process may write to it except the stdio transport.
// Exit codes: 0 normal shutdown, 1 grant exchange failed, 2 invalid arguments or grant file.

if (args.Contains("--help") || args.Contains("-h"))
{
    await Console.Error.WriteLineAsync(BridgeOptions.Usage);
    return 0;
}

BridgeOptions options;
string grant;
try
{
    options = BridgeOptions.Parse(args, Environment.GetEnvironmentVariable);
    grant = (await File.ReadAllTextAsync(options.GrantFile)).Trim();
    if (grant.Length == 0)
    {
        throw new ArgumentException($"Grant file '{options.GrantFile}' is empty.");
    }
}
catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
{
    await Console.Error.WriteLineAsync($"aex-mcp: {ex.Message}");
    await Console.Error.WriteLineAsync("Run 'aex-mcp --help' for usage.");
    return 2;
}

using var node = new NodeClient(options.NodeUrl, grant, options.RuntimeRef);
string instructions;
try
{
    var session = await node.ExchangeGrantAsync(CancellationToken.None);
    await Console.Error.WriteLineAsync(
        $"aex-mcp: session {session.SessionId} started for {session.AgentId} in {session.Workspace} on node {session.NodeId}");

    // Start-of-session snapshot for the server instructions: who am I, who else is here, what is waiting, and which
    // Jira project and scratchpad the workspace uses.
    // Read-only, in parallel, and capped at 3 s: MCP clients give the server only a few seconds to answer their first
    // handshake request, so a slow Hub may shorten the digest but must never delay the handshake. A failure just
    // leaves that part out.
    using var snapshot = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    async Task<JsonNode?> TryGet(string path)
    {
        try
        {
            var result = await node.CallAsync(HttpMethod.Get, path, null, null, snapshot.Token, AexHeaders.SessionSnapshotPurpose);
            return result.Ok ? result.Body : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or BridgeException)
        {
            return null;
        }
    }

    var whoami = TryGet(LocalRoutes.WhoAmI);
    var agents = TryGet(LocalRoutes.Agents);
    var inbox = TryGet(LocalRoutes.Inbox + "?unread=true&limit=20");
    var loops = TryGet(LocalRoutes.OpenLoops);
    var workspace = TryGet(M3Routes.LocalWorkspaceInfo);
    await Task.WhenAll(whoami, agents, inbox, loops, workspace);
    instructions = ServerText.BuildInstructions(session, whoami.Result, agents.Result, inbox.Result, loops.Result, workspace.Result);
}
catch (BridgeException ex)
{
    await Console.Error.WriteLineAsync(
        $"aex-mcp: could not start a session with the Node at {options.NodeUrl}: {ex.Error.Code} ({ex.Error.Status}) {ex.Error.Message}");
    return 1;
}

var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
{
    Args = [],
    ContentRootPath = AppContext.BaseDirectory,
});
builder.Logging.ClearProviders();
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Warning);
builder.Logging.AddFilter("ModelContextProtocol", LogLevel.Warning);

builder.Services.AddSingleton(options);
builder.Services.AddSingleton(node);
builder.Services.AddHostedService<SessionLifecycle>();
builder.Services
    .AddMcpServer(o =>
    {
        o.ServerInfo = new() { Name = "aex-mcp", Version = typeof(BridgeOptions).Assembly.GetName().Version?.ToString(3) ?? "0.0.0" };
        o.ServerInstructions = instructions;
    })
    .WithStdioServerTransport()
    .WithTools<AexTools>()
    .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, ct) =>
    {
        try
        {
            return ServerText.EnsureJsonError(await next(context, ct));
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not McpProtocolException)
        {
            return ServerText.FromException(ex);
        }
    }));

await builder.Build().RunAsync();
return 0;
