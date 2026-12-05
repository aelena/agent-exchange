using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using ModelContextProtocol.Client;

namespace AgentExchange.BridgeTests.Infrastructure;

/// <summary>Locates and launches the real built <c>aex-mcp</c> / <c>aex-sim</c> executables.</summary>
public static class Executables
{
    public static string BridgeDll { get; } = Locate("BridgeDll");

    public static string SimulatorDll { get; } = Locate("SimulatorDll");

    private static string Locate(string key)
    {
        var path = typeof(Executables).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == key).Value!;
        path = Path.GetFullPath(path);
        return File.Exists(path) ? path : throw new FileNotFoundException($"Build output not found: {path}");
    }

    /// <summary>A temp directory holding a grant file; deleted on dispose.</summary>
    public sealed class GrantDir : IDisposable
    {
        public GrantDir(string grant = "aexg_test-grant-secret")
        {
            Root = Path.Combine(Path.GetTempPath(), "aex-bridge-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Root);
            GrantFile = Path.Combine(Root, "agent.grant");
            File.WriteAllText(GrantFile, grant + Environment.NewLine);
        }

        public string Root { get; }

        public string GrantFile { get; }

        public string Write(string name, string content)
        {
            var path = Path.Combine(Root, name);
            File.WriteAllText(path, content);
            return path;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Root, recursive: true);
            }
            catch (IOException)
            {
            }
        }
    }

    public sealed class BridgeClient(McpClient client, ConcurrentQueue<string> stderr) : IAsyncDisposable
    {
        public McpClient Client { get; } = client;

        public IReadOnlyList<string> Stderr => [.. stderr];

        public ValueTask DisposeAsync() => Client.DisposeAsync();
    }

    public static async Task<BridgeClient> StartBridgeAsync(StubNode node, GrantDir grant, params string[] extraArgs)
    {
        var stderr = new ConcurrentQueue<string>();
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "aex-mcp",
            Command = "dotnet",
            Arguments = [BridgeDll, "--node-url", node.Url.ToString(), "--grant-file", grant.GrantFile, .. extraArgs],
            StandardErrorLines = stderr.Enqueue,
        });
        var client = await McpClient.CreateAsync(
            transport,
            new McpClientOptions { DiscoverProbeTimeout = TimeSpan.FromSeconds(30) },
            cancellationToken: TestContext.Current.CancellationToken);
        return new BridgeClient(client, stderr);
    }

    public sealed record ProcessResult(int ExitCode, string Stdout, string Stderr)
    {
        public IReadOnlyList<string> StdoutLines => Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>Runs <c>dotnet &lt;dll&gt; args</c> to completion, optionally feeding stdin, and captures output.</summary>
    public static async Task<ProcessResult> RunAsync(string dll, IEnumerable<string> args, string? stdin = null, TimeSpan? timeout = null)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(dll);
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        if (stdin is not null)
        {
            await process.StandardInput.WriteAsync(stdin);
        }

        process.StandardInput.Close();
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(90));
        try
        {
            await process.WaitForExitAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{Path.GetFileName(dll)} did not exit. stderr: {await stderr}");
        }

        return new ProcessResult(process.ExitCode, await stdout, await stderr);
    }
}
