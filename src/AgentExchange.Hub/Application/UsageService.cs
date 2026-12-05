using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Application;

/// <summary>Per agent, day (UTC), model and client: the tokens its coding client reported.</summary>
public sealed class TokenUsage
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid AgentPk { get; set; }

    public required string AgentId { get; set; }

    public DateOnly Day { get; set; }

    public required string Model { get; set; }

    public required string Client { get; set; }

    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long CacheReadTokens { get; set; }

    public long CacheWriteTokens { get; set; }

    public int Responses { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>
/// API list prices per million tokens, matched by model-id prefix (the longest matching prefix wins). Configure under
/// <c>Usage:Prices</c>; the defaults are Anthropic's first-party prices as of 2026-10. Cache writes default to 1.25x
/// input (5-minute TTL) and cache reads to 0.1x input where a model has no explicit price.
/// </summary>
public sealed class UsageOptions
{
    public List<ModelPrice> Prices { get; set; } = [];

    public static IReadOnlyList<ModelPrice> Defaults { get; } =
    [
        new() { Prefix = "claude-fable-5-1", Input = 10m, Output = 50m, CacheRead = 0.25m },
        new() { Prefix = "claude-mythos-5-1", Input = 10m, Output = 50m, CacheRead = 0.25m },
        new() { Prefix = "claude-fable-5", Input = 10m, Output = 50m, CacheRead = 1m },
        new() { Prefix = "claude-mythos-5", Input = 10m, Output = 50m, CacheRead = 1m },
        new() { Prefix = "claude-opus-5-5", Input = 4m, Output = 20m, CacheRead = 0.20m },
        new() { Prefix = "claude-opus-5", Input = 5m, Output = 25m },
        new() { Prefix = "claude-opus-4", Input = 5m, Output = 25m },
        new() { Prefix = "claude-sonnet-5-5", Input = 2m, Output = 10m, CacheRead = 0.20m },
        new() { Prefix = "claude-sonnet-5", Input = 2m, Output = 10m },
        new() { Prefix = "claude-sonnet-4", Input = 3m, Output = 15m },
        new() { Prefix = "claude-haiku-5-5", Input = 0.10m, Output = 0.50m },
        new() { Prefix = "claude-haiku-4", Input = 1m, Output = 5m },
    ];

    public ModelPrice? Find(string model)
    {
        var table = Prices.Count > 0 ? Prices.Concat(Defaults) : Defaults;
        return table
            .Where(p => !string.IsNullOrWhiteSpace(p.Prefix) && model.StartsWith(p.Prefix, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(p => p.Prefix.Length)
            .ThenBy(p => Prices.Contains(p) ? 0 : 1)
            .FirstOrDefault();
    }
}

public sealed class ModelPrice
{
    public string Prefix { get; set; } = string.Empty;

    /// <summary>USD per million input tokens.</summary>
    public decimal Input { get; set; }

    public decimal Output { get; set; }

    /// <summary>Default 0.1x input.</summary>
    public decimal? CacheRead { get; set; }

    /// <summary>Default 1.25x input (5-minute cache writes).</summary>
    public decimal? CacheWrite { get; set; }

    public decimal Cost(long input, long output, long cacheRead, long cacheWrite) =>
        (input * Input + output * Output + cacheRead * (CacheRead ?? Input * 0.1m) + cacheWrite * (CacheWrite ?? Input * 1.25m)) / 1_000_000m;
}

public sealed class UsageService(HubDbContext db, IOptionsMonitor<UsageOptions> options, TimeProvider clock, AuditLog audit)
{
    public const string Note = "Estimated at API list prices from the tokens each agent's coding client recorded. Subscription logins are not billed per token: use it to compare, not as a bill.";

    public async Task<UsageReportResponse> RecordAsync(SessionContext ctx, UsageReport? report, CancellationToken ct)
    {
        if (report is null || !UsageClients.All.Contains(report.Client ?? string.Empty))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"client must be one of: {string.Join(", ", UsageClients.All)}.");
        }

        var lines = report.Lines ?? [];
        if (lines.Count > UsageRoutes.MaxLines)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, $"At most {UsageRoutes.MaxLines} lines per report.");
        }

        var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var now = clock.GetUtcNow();
        var recorded = 0;
        foreach (var line in lines)
        {
            var model = (line.Model ?? string.Empty).Trim();
            if (model.Length is 0 or > UsageRoutes.MaxModelChars || line.InputTokens < 0 || line.OutputTokens < 0
                || line.CacheReadTokens < 0 || line.CacheWriteTokens < 0 || line.Responses < 0)
            {
                throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                    $"Each line needs a model (1-{UsageRoutes.MaxModelChars} characters) and non-negative counts.");
            }

            if (line.InputTokens + line.OutputTokens + line.CacheReadTokens + line.CacheWriteTokens == 0)
            {
                continue;
            }

            // A report may carry yesterday's tokens (a session spanning midnight); never a future day, at most a week back.
            var day = line.Day is { } d && d <= today && d >= today.AddDays(-7) ? d : today;

            // One atomic upsert per line: concurrent hooks of the same agent add up instead of overwriting each other.
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO token_usage ("Id", "WorkspaceId", "AgentPk", "AgentId", "Day", "Model", "Client",
                    "InputTokens", "OutputTokens", "CacheReadTokens", "CacheWriteTokens", "Responses", "UpdatedAt")
                VALUES ({Guid.CreateVersion7()}, {ctx.WorkspaceId}, {ctx.AgentPk}, {ctx.AgentId}, {day}, {model}, {report.Client},
                    {line.InputTokens}, {line.OutputTokens}, {line.CacheReadTokens}, {line.CacheWriteTokens}, {line.Responses}, {now})
                ON CONFLICT ("WorkspaceId", "AgentPk", "Day", "Model", "Client") DO UPDATE SET
                    "InputTokens" = token_usage."InputTokens" + EXCLUDED."InputTokens",
                    "OutputTokens" = token_usage."OutputTokens" + EXCLUDED."OutputTokens",
                    "CacheReadTokens" = token_usage."CacheReadTokens" + EXCLUDED."CacheReadTokens",
                    "CacheWriteTokens" = token_usage."CacheWriteTokens" + EXCLUDED."CacheWriteTokens",
                    "Responses" = token_usage."Responses" + EXCLUDED."Responses",
                    "UpdatedAt" = EXCLUDED."UpdatedAt"
                """, ct);
            recorded++;
        }

        if (recorded > 0)
        {
            await audit.WriteAsync("usage.report", AuditOutcomes.Allowed, ctx.NodeId, ctx.SessionId, ctx.AgentPk, ctx.WorkspaceId,
                $"{report.Client}: {recorded} line(s)", ct);
        }

        return new UsageReportResponse(recorded);
    }

    public async Task<UsageSummary> SummaryAsync(Guid workspaceId, string workspaceSlug, int? days, CancellationToken ct)
    {
        var span = Math.Clamp(days ?? 7, 1, 90);
        var to = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var from = to.AddDays(-(span - 1));
        var rows = await db.TokenUsage.AsNoTracking()
            .Where(u => u.WorkspaceId == workspaceId && u.Day >= from && u.Day <= to)
            .ToListAsync(ct);
        var prices = options.CurrentValue;

        UsageTotals Sum(IEnumerable<TokenUsage> set)
        {
            var list = set.ToList();
            decimal? cost = 0m;
            foreach (var r in list)
            {
                var price = prices.Find(r.Model);
                cost = price is null ? cost : cost + price.Cost(r.InputTokens, r.OutputTokens, r.CacheReadTokens, r.CacheWriteTokens);
            }

            return new UsageTotals(list.Sum(r => r.InputTokens), list.Sum(r => r.OutputTokens), list.Sum(r => r.CacheReadTokens),
                list.Sum(r => r.CacheWriteTokens), list.Sum(r => r.Responses), list.Count == 0 ? 0m : decimal.Round(cost ?? 0m, 4));
        }

        var agents = rows.GroupBy(r => r.AgentId, StringComparer.Ordinal)
            .Select(g => new AgentUsage(
                g.Key,
                Sum(g.Where(r => r.Day == to)),
                Sum(g),
                g.GroupBy(r => (r.Model, r.Client))
                    .Select(m => new ModelUsage(m.Key.Model, m.Key.Client, Sum(m), prices.Find(m.Key.Model) is not null))
                    .OrderByDescending(m => m.Totals.TotalTokens)
                    .ToList()))
            .OrderByDescending(a => a.Period.CostUsd ?? 0m)
            .ThenByDescending(a => a.Period.TotalTokens)
            .ToList();
        var daily = Enumerable.Range(0, span).Select(i => from.AddDays(i))
            .Select(day => new UsageDay(day, Sum(rows.Where(r => r.Day == day))))
            .ToList();
        return new UsageSummary(workspaceSlug, span, from, to, Sum(rows), agents, daily, Note);
    }
}
