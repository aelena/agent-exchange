using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.Simulator;
using ModelContextProtocol.Client;

// aex-sim: deterministic, LLM-free driver for one aex-mcp bridge (PROTOCOL §8).
// Exit codes: 0 ok, 1 script failure, 2 usage error, 3 bridge failed to start.

const string Usage = """
    aex-sim — drive an aex-mcp bridge with JSON lines (PROTOCOL §8).

    Usage: aex-sim --bridge <aex-mcp(.exe|.dll)> --node-url <url> --grant-file <path> [--script <file.jsonl>]
                   [--runtime-ref <text>] [--bridge-arg <arg>]...

    Reads one JSON command per line (stdin, or --script) and writes one JSON result per line to stdout:
      {"id":"1","tool":"message_send","args":{...}}
      {"id":"2","cmd":"wait_inbox","args":{"subject":"…","from":"…","body_contains":"…","timeout_seconds":20}}
      {"id":"3","cmd":"list_tools"}
      {"id":"4","cmd":"exit"}
    In --script mode a failed command stops the run with exit code 1 unless it carries "expect_error":"<code>".
    Blank lines are ignored. Bridge stderr is forwarded to stderr.
    """;

// Started as `aex-sim -p <prompt> …`, it stands in for `claude -p` under the unattended runner (ADR-0009).
if (FakeClaude.Handles(args))
{
    return await FakeClaude.RunAsync(args);
}

string? bridge = null, nodeUrl = null, grantFile = null, script = null, runtimeRef = null;
var bridgeArgs = new List<string>();
try
{
    for (var i = 0; i < args.Length; i++)
    {
        var name = args[i];
        if (name is "--help" or "-h")
        {
            await Console.Error.WriteLineAsync(Usage);
            return 0;
        }

        var value = i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {name}.");
        switch (name)
        {
            case "--bridge": bridge = value; break;
            case "--node-url": nodeUrl = value; break;
            case "--grant-file": grantFile = value; break;
            case "--script": script = value; break;
            case "--runtime-ref": runtimeRef = value; break;
            case "--bridge-arg": bridgeArgs.Add(value); break;
            default: throw new ArgumentException($"Unknown argument '{name}'.");
        }
    }

    nodeUrl ??= Environment.GetEnvironmentVariable("AEX_NODE_URL");
    grantFile ??= Environment.GetEnvironmentVariable("AEX_GRANT_FILE");
    if (bridge is null || nodeUrl is null || grantFile is null)
    {
        throw new ArgumentException("--bridge, --node-url and --grant-file are required.");
    }

    if (!File.Exists(bridge))
    {
        throw new ArgumentException($"Bridge '{bridge}' not found.");
    }

    if (script is not null && !File.Exists(script))
    {
        throw new ArgumentException($"Script '{script}' not found.");
    }
}
catch (ArgumentException ex)
{
    await Console.Error.WriteLineAsync($"aex-sim: {ex.Message}");
    await Console.Error.WriteLineAsync(Usage);
    return 2;
}

var bridgePath = Path.GetFullPath(bridge);
var arguments = new List<string> { "--node-url", nodeUrl, "--grant-file", Path.GetFullPath(grantFile) };
if (runtimeRef is not null)
{
    arguments.AddRange(["--runtime-ref", runtimeRef]);
}

arguments.AddRange(bridgeArgs);
var isDll = bridgePath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);
var transport = new StdioClientTransport(new StdioClientTransportOptions
{
    Name = "aex-mcp",
    Command = isDll ? "dotnet" : bridgePath,
    Arguments = isDll ? [bridgePath, .. arguments] : arguments,
    StandardErrorLines = line => Console.Error.WriteLine($"[aex-mcp] {line}"),
});

McpClient client;
try
{
    using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(60));
    client = await McpClient.CreateAsync(transport, new McpClientOptions
    {
        ClientInfo = new() { Name = "aex-sim", Version = typeof(SimDriver).Assembly.GetName().Version?.ToString(3) ?? "0.0.0" },

        // aex-mcp supports the server/discover handshake, so wait for it rather than falling back to initialize after
        // the SDK's 5 s default: a late discover answer after the fallback breaks the handshake.
        DiscoverProbeTimeout = TimeSpan.FromSeconds(30),
    }, cancellationToken: startup.Token);
}
catch (Exception ex)
{
    await Console.Error.WriteLineAsync($"aex-sim: the bridge failed to start: {ex.Message}");
    return 3;
}

await using (client)
{
    var driver = new SimDriver(client);
    using var input = script is null
        ? new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false))
        : new StreamReader(script, new UTF8Encoding(false));
    await using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

    var lineNumber = 0;
    while (await input.ReadLineAsync() is { } line)
    {
        lineNumber++;
        if (string.IsNullOrWhiteSpace(line))
        {
            continue;
        }

        JsonObject? command = null;
        string? parseError = null;
        try
        {
            command = JsonNode.Parse(line) as JsonObject;
            parseError = command is null ? "A command must be a JSON object." : null;
        }
        catch (JsonException ex)
        {
            parseError = $"Invalid JSON: {ex.Message}";
        }

        var response = command is null ? SimDriver.BadLine(parseError!) : await driver.ExecuteAsync(command, CancellationToken.None);
        await output.WriteLineAsync(response.ToJsonString());

        if (script is not null)
        {
            var ok = response["ok"]!.GetValue<bool>();
            var expected = command is null ? null : SimDriver.Str(command["expect_error"]);
            var code = ok ? null : SimDriver.Str(response["error"]!["code"]);
            if (expected is null && !ok)
            {
                await Console.Error.WriteLineAsync($"aex-sim: script failed at line {lineNumber}: {code}");
                return 1;
            }

            if (expected is not null && expected != code)
            {
                await Console.Error.WriteLineAsync(
                    $"aex-sim: script failed at line {lineNumber}: expected error '{expected}' but got {(ok ? "success" : $"'{code}'")}");
                return 1;
            }
        }

        if (driver.ExitRequested)
        {
            break;
        }
    }
}

return 0;
