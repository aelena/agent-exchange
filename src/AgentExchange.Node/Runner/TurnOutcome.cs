using System.Text.Json;

namespace AgentExchange.Node.Runner;

/// <summary>
/// What one <c>claude -p --output-format stream-json</c> turn reported (ADR-0009, verified by the M4c spike): whether
/// the session started, the final <c>result</c> line, and the subscription's <c>rate_limit_event</c>.
/// </summary>
public sealed record TurnOutcome(
    int ExitCode,
    bool SessionStarted,
    bool HasResult,
    bool IsError,
    string? Subtype,
    decimal CostUsd,
    string? RateLimitStatus,
    DateTimeOffset? ResetsAt,
    string? Error,
    bool Killed = false)
{
    /// <summary>A turn that didn't finish properly: killed, no result line, or an error result other than a spending cap.</summary>
    public bool Failed => Killed || !HasResult || (IsError && !BudgetReached) || (ExitCode != 0 && !BudgetReached);

    /// <summary>The subscription refused the request (<c>rate_limit_event</c> status <c>rejected</c>).</summary>
    public bool UsageLimitReached => RateLimitStatus == "rejected";

    /// <summary><c>--max-budget-usd</c> was reached.</summary>
    public bool BudgetReached => Subtype == "error_max_budget_usd";
}

/// <summary>Reads stream-json lines one at a time; never throws on a line it doesn't understand.</summary>
public sealed class TurnStreamParser
{
    private bool _sessionStarted;
    private bool _hasResult;
    private bool _isError;
    private string? _subtype;
    private decimal _cost;
    private string? _rateStatus;
    private DateTimeOffset? _resetsAt;
    private string? _error;

    /// <summary>The Claude session id the stream reported (the first one seen).</summary>
    public string? SessionId { get; private set; }

    public void Read(string line)
    {
        if (string.IsNullOrWhiteSpace(line) || line[0] != '{')
        {
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (SessionId is null && root.TryGetProperty("session_id", out var sid) && sid.ValueKind == JsonValueKind.String)
            {
                SessionId = sid.GetString();
            }

            switch (Text(root, "type"))
            {
                case "system" when Text(root, "subtype") == "init":
                    _sessionStarted = true;
                    break;
                case "assistant" or "user":
                    _sessionStarted = true;
                    break;
                case "rate_limit_event" when root.TryGetProperty("rate_limit_info", out var info) && info.ValueKind == JsonValueKind.Object:
                    _rateStatus = Text(info, "status") ?? _rateStatus;
                    if (info.TryGetProperty("resetsAt", out var resets) && resets.ValueKind == JsonValueKind.Number && resets.TryGetInt64(out var seconds))
                    {
                        _resetsAt = DateTimeOffset.FromUnixTimeSeconds(seconds);
                    }

                    break;
                case "result":
                    _hasResult = true;
                    _subtype = Text(root, "subtype");
                    _isError = root.TryGetProperty("is_error", out var isError) && isError.ValueKind == JsonValueKind.True;
                    if (root.TryGetProperty("total_cost_usd", out var cost) && cost.ValueKind == JsonValueKind.Number)
                    {
                        _cost = cost.GetDecimal();
                    }

                    if (_isError)
                    {
                        _error = root.TryGetProperty("errors", out var errors) && errors.ValueKind == JsonValueKind.Array && errors.GetArrayLength() > 0
                            ? errors[0].ToString()
                            : Text(root, "result") ?? _subtype;
                    }

                    break;
            }
        }
        catch (JsonException)
        {
            // Not JSON after all (a stray log line): ignore it.
        }
    }

    public TurnOutcome Finish(int exitCode, bool killed = false, string? stderrTail = null) =>
        new(exitCode, _sessionStarted, _hasResult, _isError, _subtype, _cost, _rateStatus, _resetsAt,
            _error ?? (killed ? "killed" : !_hasResult ? Shorten(stderrTail) ?? $"no result line (exit code {exitCode})" : null), killed);

    private static string? Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static string? Shorten(string? text)
    {
        var trimmed = text?.Trim();
        return string.IsNullOrEmpty(trimmed) ? null : trimmed.Length <= 300 ? trimmed : trimmed[^300..];
    }
}
