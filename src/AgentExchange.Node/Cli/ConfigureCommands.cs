using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.Cli;

/// <summary>
/// <c>aex configure claude</c>: creates a launch grant and writes a Claude Code MCP config that starts
/// <c>aex-mcp</c> with the grant <em>file path</em> — the config itself never contains a secret.
/// </summary>
public static class ConfigureCommands
{
    public const string ServerName = "agent-exchange";

    /// <summary>Claude Code permission rule matching every tool of the AgentExchange MCP server.</summary>
    public const string AllowRule = "mcp__" + ServerName;

    public static Command Create()
    {
        var configure = new Command("configure", "Generate coding-agent configuration that points at this Node.");
        configure.Add(Claude());
        configure.Add(OtherClients.Command(OtherClients.Codex));
        configure.Add(OtherClients.Command(OtherClients.Grok));
        return configure;
    }

    private static Command Claude()
    {
        var config = CommonOptions.Config();
        var agent = SessionCommands.Agent();
        var workspace = SessionCommands.Workspace();
        var label = SessionCommands.Label();
        var output = new Option<FileInfo>("--out", "-o") { Description = "MCP config file to write (e.g. .local/claude-a.mcp.json).", Required = true };
        var bridge = new Option<FileInfo>("--bridge")
        {
            Description = "Path to aex-mcp(.exe|.dll). Default: next to aex, else .local/bin/aex-mcp/ (published by the demo scripts), else the repo's Debug build.",
        };
        var noStartPrompt = new Option<bool>("--no-start-prompt")
        {
            Description = "Print the launch command without the start-of-shift prompt.",
        };
        var noHooks = new Option<bool>("--no-hooks")
        {
            Description = "Do not write the AgentExchange hooks (live 'new mail' notes, keep-working on stop, wake when idle).",
        };
        var waitMinutes = new Option<int>("--wait-minutes")
        {
            Description = "How long an idle Claude keeps listening for new mail after each turn (0 = never wakes on its own).",
            DefaultValueFactory = _ => 10,
        };
        var maxAuto = new Option<int>("--max-auto")
        {
            Description = "Max automatic continuations of a busy Claude before it is allowed to stop anyway.",
            DefaultValueFactory = _ => 5,
        };
        var askTools = new Option<bool>("--ask-tools")
        {
            Description = "Keep Claude Code's permission prompt for each AgentExchange tool (by default the hooks settings pre-approve them).",
        };
        var cmd = new Command("claude", "Create a grant and write an MCP config (and hooks settings) for Claude Code (no secrets in the files).")
        {
            config, agent, workspace, label, output, bridge, noStartPrompt, noHooks, waitMinutes, maxAuto, askTools,
        };
        cmd.SetAction(parse => SessionCommands.Guard(() =>
        {
            var cfg = NodeConfig.Load(parse.GetValue(config)!.FullName);
            var launcher = ResolveBridge(parse.GetValue(bridge)?.FullName, AppContext.BaseDirectory, Environment.CurrentDirectory);
            if (launcher is null)
            {
                Console.Error.WriteLine(
                    "aex-mcp not found: build it (dotnet build src/AgentExchange.McpBridge) or pass --bridge <path to aex-mcp.dll|exe>.");
                return ExitCodes.InvalidConfig;
            }

            var agentId = parse.GetValue(agent)!;
            var grant = SessionCommands.CreateGrant(cfg, agentId, parse.GetValue(workspace), parse.GetValue(label) ?? "claude");
            if (grant is null)
            {
                return ExitCodes.InvalidConfig;
            }

            var outPath = parse.GetValue(output)!.FullName;
            Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);

            // Not secret (only a path to the grant file), but written owner-only like everything under .local/.
            NodeStateStore.WriteSecret(outPath, BuildMcpConfig(launcher.Value, cfg.ListenUrl, grant.GrantFile));

            string? settingsPath = null;
            if (!parse.GetValue(noHooks))
            {
                settingsPath = HooksSettingsPath(outPath);
                NodeStateStore.WriteSecret(settingsPath, BuildHooksSettings(AexLauncher(), cfg.ListenUrl, grant.GrantFile,
                    Math.Clamp(parse.GetValue(waitMinutes), 0, 240), Math.Clamp(parse.GetValue(maxAuto), 0, 50), !parse.GetValue(askTools)));
            }

            Console.WriteLine($"grant      {grant.GrantId} ({grant.Workspace}:{grant.AgentId})");
            Console.WriteLine($"grant file {grant.GrantFile}");
            Console.WriteLine($"mcp config {outPath}");
            if (settingsPath is not null)
            {
                Console.WriteLine($"hooks      {settingsPath}");
            }

            Console.WriteLine();
            Console.WriteLine("Start Claude Code in a separate terminal (the Node must be running):");
            Console.WriteLine($"  {LaunchCommand(outPath, !parse.GetValue(noStartPrompt), settingsPath)}");
            Console.WriteLine("(drop --strict-mcp-config to also keep your other MCP servers; the quoted prompt makes a (re)started agent");
            Console.WriteLine(" handle what is waiting for it straight away)");
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    /// <summary>
    /// First message of a (re)started agent's session. The bridge's server instructions already carry the identity and
    /// the start-of-session digest; this prompt makes the agent act on them without a human typing anything.
    /// </summary>
    public const string StartPrompt = "Start of shift: handle what is waiting for you on AgentExchange as your instructions describe, then tell me briefly what you did.";

    /// <summary>
    /// Claude Code 2.1.x: <c>--mcp-config</c> takes files; <c>--strict-mcp-config</c> ignores all other MCP configs; a
    /// positional argument is the first prompt of an interactive session.
    /// </summary>
    public static string LaunchCommand(string mcpConfigPath, bool withStartPrompt = true, string? settingsPath = null) =>
        $"claude --mcp-config \"{mcpConfigPath}\" --strict-mcp-config"
        + (settingsPath is null ? string.Empty : $" --settings \"{settingsPath}\"")
        + (withStartPrompt ? $" \"{StartPrompt}\"" : string.Empty);

    /// <summary><c>claude-a.mcp.json</c> → <c>claude-a.hooks.json</c> (same folder).</summary>
    public static string HooksSettingsPath(string mcpConfigPath)
    {
        var name = Path.GetFileName(mcpConfigPath);
        var stem = name.EndsWith(".mcp.json", StringComparison.OrdinalIgnoreCase) ? name[..^".mcp.json".Length] : Path.GetFileNameWithoutExtension(name);
        return Path.Combine(Path.GetDirectoryName(mcpConfigPath)!, stem + ".hooks.json");
    }

    /// <summary>How to run this same <c>aex</c>: the apphost exe, or <c>dotnet aex.dll</c> when started that way.</summary>
    public static (string Command, IReadOnlyList<string> Args) AexLauncher()
    {
        var process = Environment.ProcessPath ?? "dotnet";
        var host = Path.GetFileNameWithoutExtension(process);
        return host.Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? (process, [Path.Combine(AppContext.BaseDirectory, "aex.dll")])
            : (process, []);
    }

    /// <summary>
    /// Claude Code settings (loaded with <c>--settings</c>) wiring the AgentExchange hooks (ADR-0006), in exec form
    /// (<c>command</c> + <c>args</c>, no shell quoting):
    /// UserPromptSubmit → <c>aex hook prompt</c>; Stop → <c>aex hook stop</c> (keep working while new items wait) and
    /// <c>aex hook wait</c> (async + asyncRewake: wake an idle Claude when mail arrives). Contains paths only, no secrets.
    /// With <paramref name="allowTools"/>, it also pre-approves this server's tools (<c>mcp__agent-exchange</c>): none of
    /// them runs commands or touches files, and a permission prompt on a woken, unattended turn stalls the whole loop.
    /// </summary>
    public static string BuildHooksSettings((string Command, IReadOnlyList<string> Args) aex, string nodeUrl, string grantFile, int waitMinutes, int maxAuto, bool allowTools = true)
    {
        JsonObject Hook(string verb, int timeoutSeconds, bool asyncRewake, params string[] extra)
        {
            var args = new JsonArray();
            foreach (var arg in aex.Args.Concat(["hook", verb, "--node-url", nodeUrl, "--grant-file", Path.GetFullPath(grantFile)]).Concat(extra))
            {
                args.Add(arg);
            }

            var hook = new JsonObject { ["type"] = "command", ["command"] = aex.Command, ["args"] = args, ["timeout"] = timeoutSeconds };
            if (asyncRewake)
            {
                hook["async"] = true;
                hook["asyncRewake"] = true;
            }

            return hook;
        }

        var stopHooks = new JsonArray { Hook("stop", 30, false, "--max-auto", maxAuto.ToString(System.Globalization.CultureInfo.InvariantCulture)) };
        if (waitMinutes > 0)
        {
            stopHooks.Add(Hook("wait", (waitMinutes * 60) + 60, true, "--wait-minutes", waitMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        }

        var root = new JsonObject
        {
            ["hooks"] = new JsonObject
            {
                ["UserPromptSubmit"] = new JsonArray { new JsonObject { ["hooks"] = new JsonArray { Hook("prompt", 15, false) } } },
                ["Stop"] = new JsonArray { new JsonObject { ["hooks"] = stopHooks } },
            },
        };
        if (allowTools)
        {
            root["permissions"] = new JsonObject { ["allow"] = new JsonArray { AllowRule } };
        }

        return root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>
    /// How to start the bridge: an explicit path, else <c>aex-mcp(.exe|.dll)</c> beside the running <c>aex</c>, else the
    /// published layout of the demo scripts (<c>.local/bin/aex-mcp/</c> next to <c>.local/bin/aex/</c>, or under
    /// <paramref name="workingDirectory"/>), else the repo's Debug build. A .dll runs via <c>dotnet</c>.
    /// </summary>
    public static (string Command, IReadOnlyList<string> Args)? ResolveBridge(string? explicitPath, string aexDirectory, string workingDirectory)
    {
        string? path;
        if (explicitPath is not null)
        {
            path = File.Exists(explicitPath) ? Path.GetFullPath(explicitPath) : null;
        }
        else
        {
            string[] candidates =
            [
                Path.Combine(aexDirectory, OperatingSystem.IsWindows() ? "aex-mcp.exe" : "aex-mcp"),
                Path.Combine(aexDirectory, "aex-mcp.dll"),
                Path.Combine(aexDirectory, "..", "aex-mcp", "aex-mcp.dll"),
                Path.Combine(workingDirectory, ".local", "bin", "aex-mcp", "aex-mcp.dll"),
                Path.Combine(workingDirectory, "src", "AgentExchange.McpBridge", "bin", "Debug", "net10.0", "aex-mcp.dll"),
            ];
            path = candidates.FirstOrDefault(File.Exists);
        }

        if (path is null)
        {
            return null;
        }

        path = Path.GetFullPath(path);
        return path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? ("dotnet", [path]) : (path, []);
    }

    public static string BuildMcpConfig((string Command, IReadOnlyList<string> Args) launcher, string nodeUrl, string grantFile)
    {
        var args = new JsonArray();
        foreach (var arg in launcher.Args.Concat(["--node-url", nodeUrl, "--grant-file", Path.GetFullPath(grantFile)]))
        {
            args.Add(arg);
        }

        var root = new JsonObject
        {
            ["mcpServers"] = new JsonObject
            {
                [ServerName] = new JsonObject
                {
                    ["command"] = launcher.Command,
                    ["args"] = args,
                },
            },
        };
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine;
    }
}
