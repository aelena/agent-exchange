namespace AgentExchange.Contracts;

/// <summary>
/// Token consumption per agent (the usage tracker). A Node reports what its agents' coding clients used, read from the
/// client's own records (Claude Code transcripts); the Hub adds it up per agent, day (UTC) and model and estimates the
/// cost at API list prices. With subscription logins nothing is billed per token: the cost is a yardstick, not a bill.
/// </summary>
public sealed record UsageReport(string Client, IReadOnlyList<UsageLine> Lines);

/// <summary>Tokens one model used since the previous report. <see cref="Responses"/> counts model responses.</summary>
public sealed record UsageLine(
    string Model,
    long InputTokens,
    long OutputTokens,
    long CacheReadTokens,
    long CacheWriteTokens,
    int Responses,
    DateOnly? Day = null);

public sealed record UsageReportResponse(int Lines);

public sealed record UsageTotals(long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens, int Responses, decimal? CostUsd)
{
    public long TotalTokens => InputTokens + OutputTokens + CacheReadTokens + CacheWriteTokens;
}

public sealed record ModelUsage(string Model, string Client, UsageTotals Totals, bool Priced);

public sealed record AgentUsage(string AgentId, UsageTotals Today, UsageTotals Period, IReadOnlyList<ModelUsage> Models);

public sealed record UsageDay(DateOnly Day, UsageTotals Totals);

/// <summary>
/// The tracker for one workspace over <see cref="Days"/> days ending today (UTC). <see cref="CostUsd"/> values are
/// estimates at API list prices; models without a configured price count tokens but no cost (<see cref="ModelUsage.Priced"/>).
/// </summary>
public sealed record UsageSummary(
    string Workspace,
    int Days,
    DateOnly From,
    DateOnly To,
    UsageTotals Total,
    IReadOnlyList<AgentUsage> Agents,
    IReadOnlyList<UsageDay> Daily,
    string Note);

public static class UsageRoutes
{
    /// <summary>POST <see cref="UsageReport"/> (the session's agent) / GET <see cref="UsageSummary"/> (<c>?days=</c>, 1-90, default 7).</summary>
    public const string Usage = HubRoutes.Api + "/workspaces/{workspace}/usage";

    /// <summary>GET <see cref="UsageSummary"/> for the chat room.</summary>
    public const string UiUsage = HubRoutes.Api + "/ui/workspaces/{workspace}/usage";

    /// <summary>Node local route for hooks, authenticated with the launch grant (<c>X-AEX-Grant</c>), like <c>/agent/pending</c>.</summary>
    public const string LocalUsage = LocalRoutes.Prefix + "/agent/usage";

    public const int MaxLines = 50;

    public const int MaxModelChars = 120;
}

/// <summary>Coding clients a report can come from.</summary>
public static class UsageClients
{
    public const string ClaudeCode = "claude-code";
    public const string Codex = "codex";
    public const string Grok = "grok";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal) { ClaudeCode, Codex, Grok };
}
