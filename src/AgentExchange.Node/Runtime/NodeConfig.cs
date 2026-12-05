using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runtime;

/// <summary>
/// Non-secret Node configuration (e.g. <c>examples/local-dual-node/node-a.settings.example.json</c>).
/// Secrets live in <see cref="StateDir"/>, never here. Relative paths resolve against the current directory.
/// </summary>
public sealed partial record NodeConfig
{
    public required string NodeId { get; init; }

    public required string HubUrl { get; init; }

    /// <summary>Loopback-only local API for MCP bridges and the operator CLI.</summary>
    public required string ListenUrl { get; init; }

    public required string StateDir { get; init; }

    public string? DeviceAlias { get; init; }

    /// <summary>
    /// Permit plain HTTP to a non-loopback Hub. Only for private overlays that encrypt the link themselves
    /// (e.g. Tailscale); never for the public internet.
    /// </summary>
    public bool AllowInsecureHttp { get; init; }

    /// <summary>Workspace used when a CLI command does not name one.</summary>
    public string? DefaultWorkspace { get; init; }

    public string ConfigPath { get; init; } = string.Empty;

    public string StateDirFullPath => Path.GetFullPath(StateDir);

    public static NodeConfig Load(string path)
    {
        if (!File.Exists(path))
        {
            throw new ConfigException($"Node config '{path}' not found.");
        }

        NodeConfig? config;
        try
        {
            config = JsonSerializer.Deserialize<NodeConfig>(File.ReadAllText(path), AexProtocol.Json);
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"Node config '{path}' is not valid JSON: {ex.Message}");
        }

        if (config is null)
        {
            throw new ConfigException($"Node config '{path}' is empty.");
        }

        config = config with { ConfigPath = Path.GetFullPath(path) };
        config.Validate();
        return config;
    }

    public void Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(NodeId) || !NodeIdPattern().IsMatch(NodeId))
        {
            errors.Add($"nodeId '{NodeId}' must use letters, digits, '.', '-', '_'.");
        }

        if (!Uri.TryCreate(HubUrl, UriKind.Absolute, out var hub) || (hub.Scheme != Uri.UriSchemeHttp && hub.Scheme != Uri.UriSchemeHttps))
        {
            errors.Add($"hubUrl '{HubUrl}' must be an absolute http(s) URL.");
        }
        else if (hub.Scheme == Uri.UriSchemeHttp && !IsLoopbackHost(hub.Host) && !AllowInsecureHttp)
        {
            errors.Add($"hubUrl '{HubUrl}' uses plain HTTP to a non-loopback host; use HTTPS, or set allowInsecureHttp=true only on an encrypted private overlay.");
        }

        if (!Uri.TryCreate(ListenUrl, UriKind.Absolute, out var listen) || listen.Scheme != Uri.UriSchemeHttp)
        {
            errors.Add($"listenUrl '{ListenUrl}' must be an absolute http URL.");
        }
        else if (!IPAddress.TryParse(listen.Host, out var ip) || !IPAddress.IsLoopback(ip))
        {
            errors.Add($"listenUrl '{ListenUrl}' must bind a loopback IP (127.0.0.1 or [::1]); the local API is never exposed to the network.");
        }

        if (string.IsNullOrWhiteSpace(StateDir))
        {
            errors.Add("stateDir is required.");
        }

        if (errors.Count > 0)
        {
            throw new ConfigException($"Invalid node config '{ConfigPath}':{Environment.NewLine}  - " + string.Join(Environment.NewLine + "  - ", errors));
        }
    }

    private static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,99}$")]
    private static partial Regex NodeIdPattern();
}

public sealed class ConfigException(string message) : Exception(message);
