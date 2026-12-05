using System.CommandLine;
using System.Text;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.Cli;

/// <summary>
/// MCP configuration for coding agents other than Claude Code (docs/ADR/0010-other-coding-clients.md). OpenAI Codex (CLI,
/// IDE extension and the ChatGPT desktop app's Codex) and xAI Grok Build both load local stdio MCP servers from a
/// project-level TOML file and read AGENTS.md, so they use <c>aex-mcp</c> as it is. Hooks (wake on mail, usage) are
/// not ported yet: these agents call <c>message_catch_up</c> themselves.
/// </summary>
public static class OtherClients
{
    public sealed record ClientInfo(string Name, string Display, string ConfigDir, string Binary, string Note);

    public static readonly ClientInfo Codex = new("codex", "OpenAI Codex", ".codex", "codex",
        "Codex reads a project's .codex/config.toml only for trusted folders: accept the trust prompt on the first run.");

    public static readonly ClientInfo Grok = new("grok", "xAI Grok Build", ".grok", "grok",
        "Grok Build reads a project's .grok/config.toml once the folder is trusted.");

    public const string BeginMarker = "# >>> agent-exchange (written by 'aex configure'; re-run it instead of editing)";
    public const string EndMarker = "# <<< agent-exchange";

    public static Command Command(ClientInfo client)
    {
        var config = CommonOptions.Config();
        var agent = SessionCommands.Agent();
        var workspace = SessionCommands.Workspace();
        var label = SessionCommands.Label();
        var folder = new Option<DirectoryInfo>("--folder") { Description = "Project folder the agent works in (default: the current folder)." };
        var bridge = new Option<FileInfo>("--bridge") { Description = "Path to aex-mcp(.exe|.dll). Default: as for 'configure claude'." };
        var cmd = new Command(client.Name, $"Create a grant and write {client.ConfigDir}/config.toml for {client.Display} in a project folder (no secrets in it).")
        {
            config, agent, workspace, label, folder, bridge,
        };
        cmd.SetAction(parse => SessionCommands.Guard(() =>
        {
            var cfg = NodeConfig.Load(parse.GetValue(config)!.FullName);
            var launcher = ConfigureCommands.ResolveBridge(parse.GetValue(bridge)?.FullName, AppContext.BaseDirectory, Environment.CurrentDirectory);
            if (launcher is null)
            {
                Console.Error.WriteLine("aex-mcp not found: build it (dotnet build src/AgentExchange.McpBridge) or pass --bridge <path to aex-mcp.dll|exe>.");
                return ExitCodes.InvalidConfig;
            }

            var grant = SessionCommands.CreateGrant(cfg, parse.GetValue(agent)!, parse.GetValue(workspace), parse.GetValue(label) ?? client.Name);
            if (grant is null)
            {
                return ExitCodes.InvalidConfig;
            }

            var dir = (parse.GetValue(folder)?.FullName ?? Environment.CurrentDirectory).TrimEnd(Path.DirectorySeparatorChar);
            var path = Path.Combine(dir, client.ConfigDir, "config.toml");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var existing = File.Exists(path) ? File.ReadAllText(path) : string.Empty;
            File.WriteAllText(path, Merge(existing, BuildToml(launcher.Value, cfg.ListenUrl, grant.GrantFile)));

            Console.WriteLine($"grant      {grant.GrantId} ({grant.Workspace}:{grant.AgentId})");
            Console.WriteLine($"grant file {grant.GrantFile}");
            Console.WriteLine($"config     {path}");
            Console.WriteLine();
            Console.WriteLine($"Start {client.Display} in {dir} (the Node must be running), then give it this first prompt:");
            Console.WriteLine($"  {ConfigureCommands.StartPrompt}");
            Console.WriteLine(client.Note);
            Console.WriteLine("Hooks are not ported to this client yet: it is not woken by new mail and its tokens are not tracked.");
            Console.WriteLine("The agent should call message_catch_up when it starts a task and before it finishes (AGENTS.md says so).");
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    /// <summary>The <c>[mcp_servers.agent-exchange]</c> table, shared by Codex and Grok Build.</summary>
    public static string BuildToml((string Command, IReadOnlyList<string> Args) launcher, string nodeUrl, string grantFile)
    {
        var args = launcher.Args.Concat(["--node-url", nodeUrl, "--grant-file", Path.GetFullPath(grantFile)]).Select(TomlString);
        var text = new StringBuilder()
            .AppendLine(BeginMarker)
            .AppendLine($"[mcp_servers.{ConfigureCommands.ServerName}]")
            .AppendLine($"command = {TomlString(launcher.Command)}")
            .AppendLine($"args = [{string.Join(", ", args)}]")
            .AppendLine("startup_timeout_sec = 30")
            .AppendLine(EndMarker);
        return text.ToString();
    }

    /// <summary>Replace our marked block in an existing file, or append it; everything else in the file is kept.</summary>
    public static string Merge(string existing, string block)
    {
        var start = existing.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = start < 0 ? -1 : existing.IndexOf(EndMarker, start, StringComparison.Ordinal);
        if (start >= 0 && end > start)
        {
            var after = existing.IndexOf('\n', end);
            var tail = after < 0 ? string.Empty : existing[(after + 1)..];
            return existing[..start] + block + tail;
        }

        var head = existing.Length == 0 || existing.EndsWith('\n') ? existing : existing + Environment.NewLine;
        return head + (head.Length > 0 ? Environment.NewLine : string.Empty) + block;
    }

    /// <summary>A TOML basic string: backslashes and quotes escaped, control characters as \uXXXX.</summary>
    public static string TomlString(string value)
    {
        var text = new StringBuilder("\"");
        foreach (var c in value)
        {
            text.Append(c switch
            {
                '\\' => "\\\\",
                '"' => "\\\"",
                _ when char.IsControl(c) => $"\\u{(int)c:X4}",
                _ => c.ToString(),
            });
        }

        return text.Append('"').ToString();
    }
}
