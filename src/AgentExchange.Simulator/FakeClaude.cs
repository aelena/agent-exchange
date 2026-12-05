using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentExchange.Contracts;
using ModelContextProtocol.Client;

namespace AgentExchange.Simulator;

/// <summary>
/// <c>aex-sim -p &lt;prompt&gt; …</c>: a deterministic stand-in for <c>claude -p --output-format stream-json</c>, so the
/// unattended runner (<c>aex agent run</c>, ADR-0009) can be tested without an LLM. It starts the bridge named in
/// <c>--mcp-config</c>, reads and acks its mail, then loops <c>work_next(claim) → commit → work_complete</c> on the epic
/// named in the prompt, parking the items listed in <c>AEX_FAKE_PARK</c> once each (on <c>AEX_FAKE_PARK_ON</c>). It
/// prints stream-json lines like the real CLI: <c>system/init</c>, a <c>rate_limit_event</c>, and a <c>result</c>.
/// </summary>
public static partial class FakeClaude
{
    private const int MaxItemsPerTurn = 10;

    public static bool Handles(string[] args) => args.Length > 1 && args[0] is "-p" or "--print";

    public static async Task<int> RunAsync(string[] args)
    {
        var prompt = args[1];
        string? session = null, mcpConfig = null;
        for (var i = 2; i < args.Length - 1; i++)
        {
            switch (args[i])
            {
                case "--session-id" or "--resume": session = args[i + 1]; break;
                case "--mcp-config": mcpConfig = args[i + 1]; break;
            }
        }

        await using var output = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        async Task EmitAsync(object line) => await output.WriteLineAsync(JsonSerializer.Serialize(line));

        session ??= Guid.NewGuid().ToString();
        if (mcpConfig is null || !File.Exists(mcpConfig))
        {
            await Console.Error.WriteLineAsync("fake claude: --mcp-config is required");
            return 1;
        }

        await EmitAsync(new { type = "system", subtype = "init", session_id = session });
        var server = JsonNode.Parse(await File.ReadAllTextAsync(mcpConfig))!["mcpServers"]!["agent-exchange"]!;
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "aex-mcp",
            Command = server["command"]!.GetValue<string>(),
            Arguments = server["args"]!.AsArray().Select(a => a!.GetValue<string>()).ToList(),
            StandardErrorLines = line => Console.Error.WriteLine($"[aex-mcp] {line}"),
        });
        await using var client = await McpClient.CreateAsync(transport, new McpClientOptions
        {
            ClientInfo = new() { Name = "fake-claude", Version = "1.0.0" },
            DiscoverProbeTimeout = TimeSpan.FromSeconds(30),
        });
        var driver = new SimDriver(client);
        async Task<JsonObject> ToolAsync(string tool, object toolArgs)
        {
            var response = await driver.ExecuteAsync(new JsonObject { ["id"] = "fake", ["tool"] = tool, ["args"] = JsonSerializer.SerializeToNode(toolArgs) }, CancellationToken.None);
            await EmitAsync(new { type = "assistant", session_id = session, message = new { content = new[] { new { type = "tool_use", name = tool } } } });
            return response;
        }

        // Mail: read and ack what is waiting, as an agent that handled it would.
        var inbox = await ToolAsync(McpToolNames.MessageInbox, new { unread_only = true, limit = 50 });
        foreach (var message in inbox["result"]?["messages"]?.AsArray() ?? [])
        {
            var id = message!["messageId"]!.GetValue<string>();
            await ToolAsync(McpToolNames.MessageMarkRead, new { message_id = id });
            await ToolAsync(McpToolNames.MessageAck, new { message_id = id });
        }

        var epic = EpicPattern().Match(prompt) is { Success: true } m ? m.Groups[1].Value : null;
        var park = (Environment.GetEnvironmentVariable("AEX_FAKE_PARK") ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var parkedFile = Path.Combine(Path.GetTempPath(), "aex-fake-claude", session + ".parked");
        var parked = File.Exists(parkedFile) ? File.ReadAllLines(parkedFile).ToHashSet(StringComparer.Ordinal) : [];
        var done = new List<string>();
        for (var i = 0; i < MaxItemsPerTurn && epic is not null; i++)
        {
            var next = await ToolAsync(McpToolNames.WorkNext, new { epic, claim = true });
            if (next["ok"]?.GetValue<bool>() != true || next["result"]?["item"] is not JsonObject item || next["result"]?["claim"] is not JsonObject claim)
            {
                break;
            }

            var key = item["key"]!.GetValue<string>();
            var claimId = claim["claimId"]!.GetValue<string>();
            var fencing = claim["fencingToken"]!.GetValue<long>();
            if (park.Contains(key) && parked.Add(key))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(parkedFile)!);
                await File.WriteAllLinesAsync(parkedFile, parked);
                await ToolAsync(McpToolNames.WorkPark, new
                {
                    work_item = key, claim_id = claimId, fencing_token = fencing, reason = "needs a human's approval of the copy",
                    waiting_on = Environment.GetEnvironmentVariable("AEX_FAKE_PARK_ON"),
                });
                continue;
            }

            var commit = Commit(key);
            await ToolAsync(McpToolNames.WorkComplete, new
            {
                work_item = key, claim_id = claimId, fencing_token = fencing, summary = $"{key} done by the fake claude.",
                evidence = commit is null ? Array.Empty<string>() : [$"commit {commit}"],
            });
            done.Add(key);
        }

        await EmitAsync(new { type = "rate_limit_event", session_id = session, rate_limit_info = new { status = "allowed", resetsAt = DateTimeOffset.UtcNow.AddHours(5).ToUnixTimeSeconds() } });
        await EmitAsync(new
        {
            type = "result", subtype = "success", is_error = false, session_id = session, total_cost_usd = 0.001m,
            result = done.Count > 0 ? "Completed " + string.Join(", ", done) : "Nothing ready for me.",
        });
        return 0;
    }

    /// <summary>Writes a file for the item and commits it on the current branch; null when this isn't a git working copy.</summary>
    private static string? Commit(string key)
    {
        try
        {
            File.WriteAllText(Path.Combine(Environment.CurrentDirectory, key + ".txt"), $"{key}\n");
            Git("add", key + ".txt");
            Git("-c", "user.name=fake-claude", "-c", "user.email=fake-claude@example.invalid", "commit", "-q", "-m", key);
            return Git("rev-parse", "--short", "HEAD").Trim();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static string Git(params string[] args)
    {
        var start = new ProcessStartInfo("git") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        using var git = Process.Start(start)!;
        var output = git.StandardOutput.ReadToEnd();
        git.StandardError.ReadToEnd();
        git.WaitForExit();
        return git.ExitCode == 0 ? output : throw new InvalidOperationException($"git {args[0]} failed");
    }

    [GeneratedRegex(@"\b(?:epic|shift on|turn on) ([A-Z][A-Z0-9]+-\d+)")]
    private static partial Regex EpicPattern();
}
