using System.Globalization;
using System.Net;

namespace AgentExchange.McpBridge;

/// <summary>Command line / environment configuration of one bridge process.</summary>
internal sealed record BridgeOptions(Uri NodeUrl, string GrantFile, string? RuntimeRef, TimeSpan HeartbeatInterval)
{
    public const string NodeUrlEnv = "AEX_NODE_URL";
    public const string GrantFileEnv = "AEX_GRANT_FILE";
    public static readonly TimeSpan DefaultHeartbeat = TimeSpan.FromSeconds(30);

    public const string Usage = """
        aex-mcp — per-session stdio MCP bridge to a local AgentExchange Node.

        Usage: aex-mcp --node-url http://127.0.0.1:<port> --grant-file <path> [--runtime-ref <text>]

          --node-url     Loopback URL of the Node local API (env AEX_NODE_URL).
          --grant-file   File holding the launch grant aexg_… (env AEX_GRANT_FILE).
          --runtime-ref  Optional free-text reference recorded with the session (e.g. terminal name).

        stdout carries MCP JSON-RPC only; all diagnostics go to stderr.
        """;

    /// <summary>Parses arguments, falling back to environment variables. Throws <see cref="ArgumentException"/> on bad input.</summary>
    public static BridgeOptions Parse(IReadOnlyList<string> args, Func<string, string?> env)
    {
        string? nodeUrl = null, grantFile = null, runtimeRef = null, heartbeat = null;
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            string Value() => i + 1 < args.Count ? args[++i] : throw new ArgumentException($"Missing value for {name}.");
            switch (name)
            {
                case "--node-url": nodeUrl = Value(); break;
                case "--grant-file": grantFile = Value(); break;
                case "--runtime-ref": runtimeRef = Value(); break;
                // Hidden: tests shorten the heartbeat interval.
                case "--heartbeat-seconds": heartbeat = Value(); break;
                default: throw new ArgumentException($"Unknown argument '{name}'.");
            }
        }

        nodeUrl ??= env(NodeUrlEnv);
        grantFile ??= env(GrantFileEnv);
        if (string.IsNullOrWhiteSpace(nodeUrl))
        {
            throw new ArgumentException($"--node-url (or {NodeUrlEnv}) is required.");
        }

        if (string.IsNullOrWhiteSpace(grantFile))
        {
            throw new ArgumentException($"--grant-file (or {GrantFileEnv}) is required.");
        }

        var interval = DefaultHeartbeat;
        if (heartbeat is not null)
        {
            if (!double.TryParse(heartbeat, NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
            {
                throw new ArgumentException("--heartbeat-seconds must be a positive number.");
            }

            interval = TimeSpan.FromSeconds(seconds);
        }

        return new BridgeOptions(ValidateNodeUrl(nodeUrl), grantFile, string.IsNullOrWhiteSpace(runtimeRef) ? null : runtimeRef, interval);
    }

    /// <summary>The bridge only ever talks to a Node on this machine.</summary>
    public static Uri ValidateNodeUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException($"Node URL '{value}' is not an absolute http(s) URL.");
        }

        var host = uri.Host.Trim('[', ']');
        var loopback = host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var ip) && IPAddress.IsLoopback(ip));
        if (!loopback)
        {
            throw new ArgumentException($"Node URL '{value}' is not a loopback address; aex-mcp only connects to a local Node.");
        }

        if (uri.AbsolutePath != "/" || !string.IsNullOrEmpty(uri.Query))
        {
            throw new ArgumentException($"Node URL '{value}' must not contain a path or query (expected e.g. http://127.0.0.1:7101).");
        }

        return uri;
    }
}
