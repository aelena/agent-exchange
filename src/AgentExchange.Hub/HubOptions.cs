namespace AgentExchange.Hub;

public sealed class HubOptions
{
    public const string Section = "Hub";

    /// <summary>Operator token for admin routes. Prefer the <c>AEX_ADMIN_TOKEN</c> environment variable.</summary>
    public string? AdminToken { get; set; }

    public bool ApplyMigrationsOnStartup { get; set; } = true;

    public int NodeHeartbeatSeconds { get; set; } = 30;

    /// <summary>Node presence lease granted per heartbeat/connect.</summary>
    public int NodePresenceLeaseSeconds { get; set; } = 90;

    /// <summary>Session presence lease; bridges heartbeat well inside it.</summary>
    public int SessionLeaseSeconds { get; set; } = 120;

    /// <summary>Hard delegation expiry after the last heartbeat.</summary>
    public int SessionMaxIdleHours { get; set; } = 12;

    public int EventPageMaxSize { get; set; } = 500;

    /// <summary>Requests per minute per authenticated node (fixed window); also per logged-in human on the UI API.</summary>
    public int NodeRequestsPerMinute { get; set; } = 1200;

    /// <summary>Chat-room login attempts per minute per client IP (fixed window), successful or not.</summary>
    public int UiLoginAttemptsPerMinute { get; set; } = 10;

    /// <summary>
    /// Directory for the ASP.NET Data Protection key ring that protects UI cookies. Unset: the framework default
    /// (per-user profile; ephemeral in containers, so humans log in again after a restart).
    /// </summary>
    public string? UiKeysDirectory { get; set; }
    /// <summary>Enrollment-code redemptions per minute per client IP (fixed window); anonymous route.</summary>
    public int RedeemRequestsPerMinutePerIp { get; set; } = 10;

    /// <summary>
    /// Wrong admin tokens per minute per client IP (fixed window). Once reached, every admin request from that address
    /// gets <c>429</c> until the window ends, the right token included.
    /// </summary>
    public int AdminFailedAttemptsPerMinutePerIp { get; set; } = 10;

    /// <summary>Honour <c>X-Forwarded-For</c>/<c>-Proto</c> from a trusted reverse proxy (off by default).</summary>
    public ForwardedHeadersSettings ForwardedHeaders { get; set; } = new();
}

public sealed class ForwardedHeadersSettings
{
    public bool Enabled { get; set; }

    /// <summary>Proxy IP addresses to trust in addition to loopback, e.g. <c>10.0.0.5</c>.</summary>
    public IList<string> KnownProxies { get; } = [];

    /// <summary>Proxy networks to trust in CIDR notation, e.g. <c>172.16.0.0/12</c> for a Docker network.</summary>
    public IList<string> KnownNetworks { get; } = [];
}
