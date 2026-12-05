using System.CommandLine;
using System.Globalization;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.Cli;

/// <summary>
/// <c>aex session grant|list|revoke</c>: launch grants, written straight into the Node's state dir so they
/// work whether or not the Node is running (the running Node re-reads <c>grants.json</c> on every use).
/// </summary>
public static class SessionCommands
{
    public static Command Create()
    {
        var session = new Command("session", "Manage launch grants that let MCP bridges open agent sessions on this Node.");
        session.Add(Grant());
        session.Add(List());
        session.Add(Revoke());
        return session;
    }

    public static Option<string> Agent() => new("--agent", "-a")
    {
        Description = "Runtime agent id the grant opens sessions for (e.g. demo/claude-a).",
        Required = true,
    };

    public static Option<string> Workspace() => new("--workspace", "-w")
    {
        Description = "Workspace slug (default: the config's 'defaultWorkspace').",
    };

    public static Option<string> Label() => new("--label") { Description = "Free-text note shown by 'aex session list'." };

    /// <summary>Creates a grant for the CLI verbs; null (after printing why) when the input is incomplete.</summary>
    public static CreateGrantResponse? CreateGrant(NodeConfig cfg, string agentId, string? workspace, string? label)
    {
        var ws = string.IsNullOrWhiteSpace(workspace) ? cfg.DefaultWorkspace : workspace;
        if (string.IsNullOrWhiteSpace(ws))
        {
            Console.Error.WriteLine($"No workspace: pass --workspace or set 'defaultWorkspace' in {cfg.ConfigPath}.");
            return null;
        }

        return new GrantStore(new NodeStateStore(cfg.StateDir)).Create(ws, agentId, label);
    }

    private static Command Grant()
    {
        var config = CommonOptions.Config();
        var agent = Agent();
        var workspace = Workspace();
        var label = Label();
        var showSecret = new Option<bool>("--show-secret") { Description = "Also print the grant secret (avoid: it lands in scrollback)." };
        var json = CommonOptions.Json();
        var cmd = new Command("grant", "Create a revocable launch grant; the secret goes to an owner-only file under the state dir.")
        {
            config, agent, workspace, label, showSecret, json,
        };
        cmd.SetAction(parse => Guard(() =>
        {
            var cfg = NodeConfig.Load(parse.GetValue(config)!.FullName);
            var grant = CreateGrant(cfg, parse.GetValue(agent)!, parse.GetValue(workspace), parse.GetValue(label));
            if (grant is null)
            {
                return ExitCodes.InvalidConfig;
            }

            var reveal = parse.GetValue(showSecret);
            if (parse.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(reveal ? grant : grant with { Grant = string.Empty }, AexProtocol.Json));
            }
            else
            {
                Console.WriteLine($"grant      {grant.GrantId}");
                Console.WriteLine($"agent      {grant.Workspace}:{grant.AgentId}");
                Console.WriteLine($"grant file {grant.GrantFile}");
                if (reveal)
                {
                    Console.WriteLine($"secret     {grant.Grant}");
                }
            }

            return ExitCodes.Ok;
        }));
        return cmd;
    }

    private static Command List()
    {
        var config = CommonOptions.Config();
        var json = CommonOptions.Json();
        var cmd = new Command("list", "List launch grants (ids and metadata only; secrets are never stored in the index).") { config, json };
        cmd.SetAction(parse => Guard(() =>
        {
            var cfg = NodeConfig.Load(parse.GetValue(config)!.FullName);
            var grants = new GrantStore(new NodeStateStore(cfg.StateDir)).List();
            if (parse.GetValue(json))
            {
                Console.WriteLine(JsonSerializer.Serialize(grants, AexProtocol.Json));
                return ExitCodes.Ok;
            }

            if (grants.Count == 0)
            {
                Console.WriteLine("no grants");
            }

            foreach (var g in grants)
            {
                Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                    $"{g.GrantId}  {(g.Revoked ? "revoked" : "active "),-7}  {g.Workspace}:{g.AgentId}  {g.CreatedAt:u}  {g.Label}"));
            }

            return ExitCodes.Ok;
        }));
        return cmd;
    }

    private static Command Revoke()
    {
        var config = CommonOptions.Config();
        var grantId = new Option<string>("--grant", "-g") { Description = "Grant id (from 'aex session list').", Required = true };
        var cmd = new Command("revoke", "Revoke a launch grant; new sessions are refused at once (live sessions keep running until they end).")
        {
            config, grantId,
        };
        cmd.SetAction(parse => Guard(() =>
        {
            var cfg = NodeConfig.Load(parse.GetValue(config)!.FullName);
            var id = parse.GetValue(grantId)!;
            if (!new GrantStore(new NodeStateStore(cfg.StateDir)).Revoke(id))
            {
                Console.Error.WriteLine($"No grant '{id}'.");
                return ExitCodes.Failed;
            }

            Console.WriteLine($"revoked    {id}");
            return ExitCodes.Ok;
        }));
        return cmd;
    }

    /// <summary>Configuration problems are operator errors: print them, no stack trace.</summary>
    public static int Guard(Func<int> action)
    {
        try
        {
            return action();
        }
        catch (ConfigException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return ExitCodes.InvalidConfig;
        }
    }
}
