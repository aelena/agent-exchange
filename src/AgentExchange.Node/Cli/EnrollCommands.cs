using System.CommandLine;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Authentication;
using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;

namespace AgentExchange.Node.Cli;

/// <summary>
/// Remote enrollment (docs/PROTOCOL.md §11): <c>aex admin enroll</c> issues a single-use code on the operator's side;
/// <c>aex node init</c> redeems it on the other machine and writes that Node's config and token. No token file
/// travels between machines.
/// </summary>
public static class EnrollCommands
{
    public const string CodeEnvironmentVariable = "AEX_ENROLLMENT_CODE";

    private static readonly JsonSerializerOptions IndentedJson = new(AexProtocol.Json) { WriteIndented = true };

    /// <summary><c>aex admin enroll</c>.</summary>
    public static Command AdminEnroll()
    {
        var hubUrl = new Option<string>("--hub-url") { Description = "Hub base URL used by this command.", DefaultValueFactory = _ => "http://127.0.0.1:7000" };
        var publicUrl = new Option<string>("--public-url")
        {
            Description = "Hub URL as the other machine reaches it, printed in the 'aex node init' command (default: --hub-url).",
        };
        var nodeId = new Option<string>("--node-id") { Description = "Id of the Node on the other machine, e.g. laptop-maria.", Required = true };
        var owner = new Option<string>("--owner") { Description = "Owner handle (the colleague), e.g. maria.", Required = true };
        var agents = new Option<string[]>("--agent", "-a")
        {
            Description = "Allowed agent as <workspace>/<agent id>, e.g. demo-engineering/demo/claude-b (repeatable). " +
                          "With --workspace, the agent id alone is enough.",
            Required = true,
            AllowMultipleArgumentsPerToken = true,
        };
        var workspace = new Option<string>("--workspace", "-w") { Description = "Workspace for --agent values given without one." };
        var alias = new Option<string>("--device-alias") { Description = "Human-friendly machine name shown in status." };
        var ttl = new Option<int>("--ttl-hours")
        {
            Description = $"Code lifetime in hours (1-{EnrollmentCodeFormat.MaxTtlHours}).",
            DefaultValueFactory = _ => EnrollmentCodeFormat.DefaultTtlHours,
        };

        var cmd = new Command("enroll", "Issue a single-use enrollment code for a Node on another machine (prints it once).")
        {
            hubUrl, publicUrl, nodeId, owner, agents, workspace, alias, ttl,
        };
        cmd.SetAction(async (parse, ct) =>
        {
            var token = Environment.GetEnvironmentVariable("AEX_ADMIN_TOKEN");
            if (string.IsNullOrWhiteSpace(token))
            {
                await Console.Error.WriteLineAsync("AEX_ADMIN_TOKEN is not set (the demo scripts keep it in .local/hub/admin.token).");
                return ExitCodes.InvalidConfig;
            }

            var refs = new List<AgentRef>();
            foreach (var value in parse.GetValue(agents) ?? [])
            {
                var parsed = ParseAgent(value, parse.GetValue(workspace));
                if (parsed is null)
                {
                    await Console.Error.WriteLineAsync(
                        $"--agent '{value}': expected <workspace>/<owner>/<name> (e.g. demo-engineering/demo/claude-b), or pass --workspace.");
                    return ExitCodes.InvalidConfig;
                }

                refs.Add(parsed);
            }

            var request = new CreateEnrollmentCodeRequest(parse.GetValue(nodeId)!, parse.GetValue(owner)!, parse.GetValue(alias), refs, parse.GetValue(ttl));
            var hub = parse.GetValue(hubUrl)!;
            EnrollmentCodeResponse issued;
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri(hub), Timeout = TimeSpan.FromSeconds(30) };
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                using var response = await http.PostAsJsonAsync(M3Routes.AdminEnrollmentCodes, request, AexProtocol.Json, ct);
                if (!response.IsSuccessStatusCode)
                {
                    var error = await HubException.FromResponseAsync(response, ct);
                    await Console.Error.WriteLineAsync($"Hub refused ({error.Status} {error.Code}): {error.Message}");
                    return ExitCodes.Failed;
                }

                issued = (await response.Content.ReadFromJsonAsync<EnrollmentCodeResponse>(AexProtocol.Json, ct))!;
            }
            catch (HttpRequestException ex)
            {
                await Console.Error.WriteLineAsync($"Cannot reach the Hub at {hub}: {ex.Message}");
                return ExitCodes.Failed;
            }

            var target = parse.GetValue(publicUrl) ?? hub;
            var ws = issued.AllowedAgents.Select(a => a.Workspace).Distinct(StringComparer.Ordinal).ToList();
            Console.WriteLine($"node       {issued.NodeId} (owner {request.Owner})");
            Console.WriteLine($"agents     {string.Join(", ", issued.AllowedAgents.Select(a => $"{a.Workspace}:{a.AgentId}"))}");
            Console.WriteLine($"expires    {issued.ExpiresAt.ToLocalTime():yyyy-MM-dd HH:mm zzz} (single use; a new code replaces this one)");
            Console.WriteLine();
            Console.WriteLine($"code       {issued.Code}");
            Console.WriteLine();
            Console.WriteLine("WARNING: this code is shown once and is a secret until it is used: anyone holding it can become this node.");
            Console.WriteLine("Send it over a private channel (not a shared chat), and only to the person who runs the other machine.");
            Console.WriteLine();
            Console.WriteLine("On the other machine (from a clone of the repository):");
            Console.WriteLine($"  aex node init --hub-url {target} --node-id {issued.NodeId} --code {issued.Code}" +
                              (ws.Count == 1 ? $" --workspace {ws[0]}" : string.Empty));
            Console.WriteLine("  (or: scripts/demo-remote.ps1 -Action Init / scripts/demo-remote.sh init)");
            return ExitCodes.Ok;
        });
        return cmd;
    }

    /// <summary><c>aex node init</c>.</summary>
    public static Command NodeInit()
    {
        var hubUrl = new Option<string>("--hub-url") { Description = "Hub URL as this machine reaches it, e.g. https://aex.example.com.", Required = true };
        var nodeId = new Option<string>("--node-id") { Description = "Node id the code was issued for.", Required = true };
        var code = new Option<string>("--code")
        {
            Description = $"Enrollment code (aexe_…). Default: the {CodeEnvironmentVariable} environment variable (keeps it out of shell history).",
        };
        var listen = new Option<string>("--listen") { Description = "Loopback URL of this Node's local API.", DefaultValueFactory = _ => "http://127.0.0.1:7101" };
        var stateDir = new Option<string>("--state") { Description = "Private state directory (default ~/.aex/<node-id>)." };
        var configOut = new Option<string>("--config", "-c") { Description = "Node settings file to write (default ~/.aex/<node-id>.settings.json)." };
        var workspace = new Option<string>("--workspace", "-w") { Description = "Default workspace for CLI commands (defaultWorkspace)." };
        var alias = new Option<string>("--device-alias") { Description = "Human-friendly machine name (default: this computer's name)." };
        var insecure = new Option<bool>("--allow-insecure-http")
        {
            Description = "Allow plain http:// to a non-loopback Hub. Only on an encrypted private overlay (e.g. Tailscale).",
        };
        var force = new Option<bool>("--force") { Description = "Replace an existing enrolled state or settings file." };

        var cmd = new Command("init", "Enroll this machine's Node with a one-time code: writes its settings and node token, prints how to start.")
        {
            hubUrl, nodeId, code, listen, stateDir, configOut, workspace, alias, insecure, force,
        };
        cmd.SetAction(async (parse, ct) =>
        {
            var id = parse.GetValue(nodeId)!;
            var home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".aex");
            var config = new NodeConfig
            {
                NodeId = id,
                HubUrl = parse.GetValue(hubUrl)!.TrimEnd('/'),
                ListenUrl = parse.GetValue(listen)!,
                StateDir = Path.GetFullPath(parse.GetValue(stateDir) ?? Path.Combine(home, id)),
                DeviceAlias = parse.GetValue(alias) ?? Environment.MachineName,
                AllowInsecureHttp = parse.GetValue(insecure),
                DefaultWorkspace = parse.GetValue(workspace),
                ConfigPath = Path.GetFullPath(parse.GetValue(configOut) ?? Path.Combine(home, id + ".settings.json")),
            };
            try
            {
                config.Validate();
            }
            catch (ConfigException ex)
            {
                await Console.Error.WriteLineAsync(ex.Message);
                return ExitCodes.InvalidConfig;
            }

            var secret = (parse.GetValue(code) ?? Environment.GetEnvironmentVariable(CodeEnvironmentVariable))?.Trim();
            if (string.IsNullOrEmpty(secret) || !secret.StartsWith(EnrollmentCodeFormat.Prefix, StringComparison.Ordinal))
            {
                await Console.Error.WriteLineAsync(
                    $"An enrollment code starting with '{EnrollmentCodeFormat.Prefix}' is required (--code or {CodeEnvironmentVariable}). Ask the Hub operator: aex admin enroll.");
                return ExitCodes.InvalidConfig;
            }

            var tokenPath = Path.Combine(config.StateDir, "node.token");
            if (!parse.GetValue(force) && (File.Exists(tokenPath) || File.Exists(config.ConfigPath)))
            {
                await Console.Error.WriteLineAsync(
                    $"Refusing to overwrite an existing Node: {(File.Exists(tokenPath) ? tokenPath : config.ConfigPath)} exists. " +
                    "Pass --force to replace it (the old token stops working once the new code is redeemed), or choose another --state/--config.");
                return ExitCodes.InvalidConfig;
            }

            if (RunningPid(Path.Combine(config.StateDir, "node.pid")) is { } pid)
            {
                await Console.Error.WriteLineAsync($"A Node is running on this state directory (pid {pid}). Stop it first, then re-run.");
                return ExitCodes.InvalidConfig;
            }

            EnrollNodeResponse enrolled;
            try
            {
                enrolled = await RedeemAsync(config.HubUrl, id, secret, ct);
            }
            catch (HubException ex)
            {
                await Console.Error.WriteLineAsync(ex.Code == M3ErrorCodes.EnrollmentCodeInvalid
                    ? $"The Hub rejected the code: {ex.Message}"
                    : $"Enrollment failed ({ex.Status} {ex.Code}): {ex.Message}");
                return ExitCodes.Failed;
            }
            catch (HttpRequestException ex)
            {
                await Console.Error.WriteLineAsync(DescribeConnectionFailure(config.HubUrl, ex));
                return ExitCodes.Failed;
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                await Console.Error.WriteLineAsync($"The Hub at {config.HubUrl} did not answer within 30 s. Check the URL and the firewall.");
                return ExitCodes.Failed;
            }

            if (config.DefaultWorkspace is null && enrolled.AllowedAgents.Select(a => a.Workspace).Distinct(StringComparer.Ordinal).ToList() is [var only])
            {
                config = config with { DefaultWorkspace = only };
            }

            var state = new NodeStateStore(config.StateDir);
            ForgetOtherNodeCursor(state, id);
            state.WriteNodeToken(enrolled.NodeToken);
            Directory.CreateDirectory(Path.GetDirectoryName(config.ConfigPath)!);
            NodeStateStore.WriteAtomic(config.ConfigPath, Serialize(config));

            Console.WriteLine($"node       {enrolled.NodeId} enrolled with {config.HubUrl}");
            Console.WriteLine($"agents     {string.Join(", ", enrolled.AllowedAgents.Select(a => $"{a.Workspace}:{a.AgentId}"))}");
            Console.WriteLine($"config     {config.ConfigPath}");
            Console.WriteLine($"token      {state.NodeTokenPath} (owner-only; never copy it to another machine)");
            Console.WriteLine();
            Console.WriteLine("Start the Node (keep it running):");
            Console.WriteLine($"  aex node run --config \"{config.ConfigPath}\"");
            Console.WriteLine("Then connect Claude Code for one of the agents above:");
            Console.WriteLine($"  aex configure claude --config \"{config.ConfigPath}\" --agent {(enrolled.AllowedAgents.Count > 0 ? enrolled.AllowedAgents[0].AgentId : "<agent>")} --out <path>.mcp.json");
            return ExitCodes.Ok;
        });
        return cmd;
    }

    /// <summary>Accepts <c>ws/owner/name</c>, or <c>owner/name</c> with a default workspace.</summary>
    public static AgentRef? ParseAgent(string value, string? defaultWorkspace)
    {
        var parts = value.Split('/');
        return parts.Length switch
        {
            3 when parts.All(p => p.Length > 0) => new AgentRef(parts[0], parts[1] + "/" + parts[2]),
            2 when parts.All(p => p.Length > 0) && !string.IsNullOrWhiteSpace(defaultWorkspace) => new AgentRef(defaultWorkspace, value),
            _ => null,
        };
    }

    public static async Task<EnrollNodeResponse> RedeemAsync(string hubUrl, string nodeId, string code, CancellationToken ct)
    {
        using var http = new HttpClient { BaseAddress = new Uri(hubUrl), Timeout = TimeSpan.FromSeconds(30) };
        using var response = await http.PostAsJsonAsync(M3Routes.NodeRedeem, new RedeemEnrollmentRequest(nodeId, code), AexProtocol.Json, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            throw new HubException(429, ErrorCodes.RateLimited, "Too many attempts from this address; wait a minute and retry.");
        }

        if (!response.IsSuccessStatusCode)
        {
            throw await HubException.FromResponseAsync(response, ct);
        }

        var enrolled = (await response.Content.ReadFromJsonAsync<EnrollNodeResponse>(AexProtocol.Json, ct))!;
        return enrolled.NodeId == nodeId
            ? enrolled
            : throw new HubException(502, ErrorCodes.HubUnavailable, $"The Hub answered for node '{enrolled.NodeId}' instead of '{nodeId}'.");
    }

    private static string DescribeConnectionFailure(string hubUrl, HttpRequestException ex)
    {
        var tls = ex.InnerException is AuthenticationException || ex.HttpRequestError == HttpRequestError.SecureConnectionError;
        return tls
            ? $"TLS to {hubUrl} failed: {ex.InnerException?.Message ?? ex.Message}. The Hub's certificate is not trusted by this machine " +
              "(self-signed or wrong host name). Use a publicly trusted certificate (Caddy, Tailscale serve) or import the Hub's certificate; see docs/REMOTE.md."
            : $"Cannot reach the Hub at {hubUrl}: {ex.Message}. Check the URL, DNS, VPN/overlay and firewall (docs/REMOTE.md, troubleshooting).";
    }

    private static int? RunningPid(string pidFile)
    {
        if (!File.Exists(pidFile) || !int.TryParse(File.ReadAllText(pidFile).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var pid))
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            return process.HasExited ? null : pid;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>A cursor from a different node's feed would skip or replay the wrong events; drop it.</summary>
    private static void ForgetOtherNodeCursor(NodeStateStore state, string nodeId)
    {
        if (!File.Exists(state.CursorPath))
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(state.CursorPath));
            if (doc.RootElement.TryGetProperty("nodeId", out var owner) && owner.GetString() == nodeId)
            {
                return;
            }
        }
        catch (JsonException)
        {
            // Unreadable: drop it.
        }

        File.Delete(state.CursorPath);
    }

    private static string Serialize(NodeConfig config)
    {
        var settings = new Dictionary<string, object?>
        {
            ["nodeId"] = config.NodeId,
            ["hubUrl"] = config.HubUrl,
            ["listenUrl"] = config.ListenUrl,
            ["stateDir"] = config.StateDir,
            ["deviceAlias"] = config.DeviceAlias,
            ["defaultWorkspace"] = config.DefaultWorkspace,
        };
        if (config.AllowInsecureHttp)
        {
            settings["allowInsecureHttp"] = true;
        }

        return JsonSerializer.Serialize(settings.Where(kv => kv.Value is not null).ToDictionary(), IndentedJson);
    }
}
