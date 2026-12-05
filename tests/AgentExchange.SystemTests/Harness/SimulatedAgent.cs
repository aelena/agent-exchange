using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentExchange.SystemTests.Harness;

/// <summary>
/// A deterministic fake coding agent: one <c>aex-sim</c> OS process which launches its own <c>aex-mcp</c>
/// bridge over stdio and talks to its own Node — exactly the path a real Claude Code session takes.
/// Commands go in as JSON lines (docs/PROTOCOL.md §8); one JSON line comes back per command.
/// </summary>
public sealed class SimulatedAgent : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _nextId;

    private SimulatedAgent(string name, Process process, StreamWriter log)
    {
        Name = name;
        _process = process;
        _log = log;
    }

    public string Name { get; }

    public int ProcessId => _process.Id;

    public static Task<SimulatedAgent> StartAsync(LocalCluster cluster, NodeHandle node, string grantFile, string name) =>
        StartAsync(cluster.RunDir, cluster.RepoRoot, "dotnet",
            [Paths.Dll("AgentExchange.Simulator", "aex-sim"), "--bridge", Paths.Dll("AgentExchange.McpBridge", "aex-mcp"),
             "--node-url", node.ListenUrl, "--grant-file", grantFile],
            name);

    /// <summary>Start a simulator from any command line, e.g. <c>docker compose exec -T node-b dotnet aex-sim.dll …</c>.</summary>
    public static Task<SimulatedAgent> StartAsync(string runDir, string workingDirectory, string fileName, IReadOnlyList<string> arguments, string name)
    {
        var info = new ProcessStartInfo(fileName)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in arguments)
        {
            info.ArgumentList.Add(argument);
        }

        Directory.CreateDirectory(Path.Combine(runDir, "logs"));
        var logPath = Path.Combine(runDir, "logs", $"{name}.log");
        var log = new StreamWriter(new FileStream(logPath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) { AutoFlush = true };
        var process = Process.Start(info)!;
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
            {
                lock (log)
                {
                    log.WriteLine("[err] " + e.Data);
                }
            }
        };
        process.BeginErrorReadLine();
        return Task.FromResult(new SimulatedAgent(name, process, log));
    }

    /// <summary>Call an MCP tool through the bridge. Returns the result, or the error when <c>ok</c> is false.</summary>
    public Task<SimResponse> ToolAsync(string tool, object? args = null, TimeSpan? timeout = null) =>
        SendAsync(new JsonObject { ["tool"] = tool, ["args"] = ToNode(args) }, timeout);

    /// <summary>Poll the inbox through the bridge until a message matches (PROTOCOL §8 <c>wait_inbox</c>).</summary>
    public Task<SimResponse> WaitInboxAsync(object args, TimeSpan? timeout = null) =>
        SendAsync(new JsonObject { ["cmd"] = "wait_inbox", ["args"] = ToNode(args) }, timeout ?? TimeSpan.FromSeconds(60));

    public Task<SimResponse> ListToolsAsync() => SendAsync(new JsonObject { ["cmd"] = "list_tools" });

    private async Task<SimResponse> SendAsync(JsonObject command, TimeSpan? timeout = null)
    {
        await _gate.WaitAsync();
        try
        {
            var id = (++_nextId).ToString(System.Globalization.CultureInfo.InvariantCulture);
            command["id"] = id;
            var line = command.ToJsonString();
            Log("> " + line);
            await _process.StandardInput.WriteLineAsync(line);
            await _process.StandardInput.FlushAsync();

            using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(45));
            while (true)
            {
                var response = await _process.StandardOutput.ReadLineAsync(cts.Token)
                    ?? throw new InvalidOperationException($"{Name}: simulator exited (code {(_process.HasExited ? _process.ExitCode : -1)}).");
                Log("< " + response);
                JsonNode? parsed;
                try
                {
                    parsed = JsonNode.Parse(response);
                }
                catch (JsonException)
                {
                    continue; // tolerate non-protocol noise; it is logged above
                }

                if (parsed?["id"]?.GetValue<string>() == id)
                {
                    return new SimResponse(parsed["ok"]?.GetValue<bool>() == true, parsed["result"], parsed["error"]);
                }
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Simulates the coding assistant being closed abruptly (its bridge dies with it).</summary>
    public async Task KillAsync()
    {
        if (!_process.HasExited)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_process.HasExited)
        {
            try
            {
                await _process.StandardInput.WriteLineAsync("{\"id\":\"exit\",\"cmd\":\"exit\"}");
                await _process.StandardInput.FlushAsync();
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await _process.WaitForExitAsync(cts.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or InvalidOperationException)
            {
                // fall through to kill
            }
        }

        await KillAsync();
        _process.Dispose();
        _gate.Dispose();
        lock (_log)
        {
            _log.Dispose();
        }
    }

    private void Log(string line)
    {
        lock (_log)
        {
            _log.WriteLine(line);
        }
    }

    private static JsonNode? ToNode(object? value) =>
        value is null ? new JsonObject() : JsonSerializer.SerializeToNode(value);
}

public sealed record SimResponse(bool Ok, JsonNode? Result, JsonNode? Error)
{
    public string? ErrorCode => Error?["code"]?.GetValue<string>();

    public JsonNode R => Ok ? Result! : throw new InvalidOperationException("Tool call failed: " + Error?.ToJsonString());

    public string S(string path) => Get(R, path)?.GetValue<string>() ?? throw new InvalidOperationException($"'{path}' missing in {R.ToJsonString()}");

    public static JsonNode? Get(JsonNode? node, string path)
    {
        foreach (var part in path.Split('.'))
        {
            node = int.TryParse(part, out var index) ? node?[index] : node?[part];
        }

        return node;
    }
}
