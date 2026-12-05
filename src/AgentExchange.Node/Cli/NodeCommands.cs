using System.CommandLine;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Node.LocalApi;
using AgentExchange.Node.Runtime;
using AgentExchange.Terminal;

namespace AgentExchange.Node.Cli;

public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failed = 1;
    public const int InvalidConfig = 2;
    public const int PortInUse = 3;
    public const int NotRunning = 4;
}

public static class CommonOptions
{
    public static Option<FileInfo> Config() => new("--config", "-c")
    {
        Description = "Node settings file (e.g. examples/local-dual-node/node-a.settings.example.json).",
        Required = true,
    };

    public static Option<bool> Json() => new("--json") { Description = "Machine-readable JSON output." };
}

public static class NodeCommands
{
    public static Command Create()
    {
        var node = new Command("node", "Run or inspect this machine's Node.");
        node.Add(Run());
        node.Add(Status());
        node.Add(EnrollCommands.NodeInit());
        return node;
    }

    private static Command Run()
    {
        var config = CommonOptions.Config();
        var cmd = new Command("run", "Run the Node: outbound Hub connection + loopback local API.") { config };
        cmd.SetAction(async (parse, ct) =>
        {
            NodeConfig cfg;
            try
            {
                cfg = NodeConfig.Load(parse.GetValue(config)!.FullName);
                new NodeStateStore(cfg.StateDir).ReadNodeToken();
            }
            catch (ConfigException ex)
            {
                await Console.Error.WriteLineAsync(ex.Message);
                return ExitCodes.InvalidConfig;
            }

            if (!PortIsFree(cfg.ListenUrl))
            {
                await Console.Error.WriteLineAsync(
                    $"Cannot listen on {cfg.ListenUrl}: the port is already in use. Another Node (or process) owns it; " +
                    $"stop it or choose another 'listenUrl' in {cfg.ConfigPath}.");
                return ExitCodes.PortInUse;
            }

            var app = NodeHost.Build(cfg);
            var state = app.Services.GetRequiredService<NodeStateStore>();
            try
            {
                await app.StartAsync(ct);
            }
            catch (IOException ex) when (ex.InnerException is Microsoft.AspNetCore.Connections.AddressInUseException)
            {
                // Lost a race with another process between the pre-check and the bind.
                await Console.Error.WriteLineAsync($"Cannot listen on {cfg.ListenUrl}: the port was taken while starting.");
                return ExitCodes.PortInUse;
            }

            NodeStateStore.WriteAtomic(state.PidPath, Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Console.WriteLine($"aex node '{cfg.NodeId}' pid {Environment.ProcessId} listening on {cfg.ListenUrl}, hub {cfg.HubUrl}, state {state.Root}");
            try
            {
                await app.WaitForShutdownAsync(ct);
            }
            finally
            {
                TryDelete(state.PidPath);
            }

            return ExitCodes.Ok;
        });
        return cmd;
    }

    private static Command Status()
    {
        var configs = new Option<FileInfo[]>("--config", "-c")
        {
            Description = "Node settings file(s); pass several to see several Nodes at once.",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var json = CommonOptions.Json();
        var watch = new Option<int?>("--watch", "-w")
        {
            Description = "Refresh every N seconds (default 2) until Ctrl+C.",
            Arity = ArgumentArity.ZeroOrOne,
        };
        var cmd = new Command("status", "Show local Node status: Hub link, sessions, and mail waiting for each agent.") { configs, json, watch };
        cmd.SetAction(async (parse, ct) =>
        {
            List<NodeConfig> cfgs;
            try
            {
                cfgs = parse.GetValue(configs)!.Select(f => NodeConfig.Load(f.FullName)).ToList();
            }
            catch (ConfigException ex)
            {
                await Console.Error.WriteLineAsync(ex.Message);
                return ExitCodes.InvalidConfig;
            }

            // `--watch` with no value means 2 s.
            var watching = parse.GetResult(watch) is { Implicit: false };
            var interval = TimeSpan.FromSeconds(Math.Max(1, parse.GetValue(watch) ?? 2));
            while (true)
            {
                var statuses = new List<(NodeConfig Config, NodeStateStore State, LocalNodeStatus? Status)>();
                foreach (var cfg in cfgs)
                {
                    var state = new NodeStateStore(cfg.StateDir);
                    statuses.Add((cfg, state, await LocalClient.TryGetStatusAsync(cfg, state, ct)));
                }

                if (parse.GetValue(json))
                {
                    var payload = statuses.Select(s => (object?)s.Status ?? new { nodeId = s.Config.NodeId, state = "not_running", listenUrl = s.Config.ListenUrl, enrolled = s.State.HasNodeToken, eventCursor = s.State.ReadCursor() }).ToList();
                    Console.WriteLine(JsonSerializer.Serialize(payload.Count == 1 ? payload[0] : payload, AexProtocol.Json));
                }
                else
                {
                    var screen = new System.Text.StringBuilder();
                    if (watching)
                    {
                        screen.Append(Ansi.Enabled ? "[H[2J" : string.Empty)
                            .AppendLine(Ansi.Dim($"aex node status · every {interval.TotalSeconds:0}s · {DateTime.Now:HH:mm:ss} · Ctrl+C to stop"))
                            .AppendLine();
                    }

                    foreach (var (cfg, state, status) in statuses)
                    {
                        StatusView.Render(screen, cfg, state, status);
                        screen.AppendLine();
                    }

                    Console.Write(screen.ToString());
                }

                if (!watching)
                {
                    return statuses.All(s => s.Status?.State == NodeStates.Online) ? ExitCodes.Ok
                        : statuses.Any(s => s.Status is null) ? ExitCodes.NotRunning : ExitCodes.Failed;
                }

                try
                {
                    await Task.Delay(interval, ct);
                }
                catch (OperationCanceledException)
                {
                    return ExitCodes.Ok;
                }
            }
        });
        return cmd;
    }

    private static bool PortIsFree(string listenUrl)
    {
        var uri = new Uri(listenUrl);
        try
        {
            var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Parse(uri.Host.Trim('[', ']')), uri.Port);
            probe.Start();
            probe.Stop();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort.
        }
    }
}

/// <summary>Operator access to a running Node's loopback API with its local admin token.</summary>
public static class LocalClient
{
    public static HttpClient Create(NodeConfig cfg, string? bearer)
    {
        var http = new HttpClient { BaseAddress = new Uri(cfg.ListenUrl), Timeout = TimeSpan.FromSeconds(10) };
        if (bearer is not null)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }

        return http;
    }

    public static async Task<LocalNodeStatus?> TryGetStatusAsync(NodeConfig cfg, NodeStateStore state, CancellationToken ct)
    {
        var admin = state.TryReadAdminToken();
        if (admin is null)
        {
            return null;
        }

        using var http = Create(cfg, admin);
        try
        {
            return await http.GetFromJsonAsync<LocalNodeStatus>(LocalRoutes.Status, AexProtocol.Json, ct);
        }
        catch (HttpRequestException)
        {
            return null;
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }
}
