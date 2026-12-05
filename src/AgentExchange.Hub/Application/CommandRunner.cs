using System.Text.Json;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Runs one command in one explicit transaction (PROTOCOL §2.2 "Transactions", ADR-0003): begin → take the
/// event append lock <b>first</b> (before any row lock, so lock ordering is uniform and deadlock-free) →
/// the command body adds domain, audit, event and idempotency rows → save → commit → wake the dispatcher.
/// Nothing is returned before the commit succeeds.
/// </summary>
public sealed class CommandRunner(HubDbContext db, EventStore events)
{
    public async Task<T> RunAsync<T>(Func<CancellationToken, Task<T>> body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await using var tx = await db.Database.BeginTransactionAsync(ct);
                await EventStore.LockForAppendAsync(db, ct);
                var result = await body(ct);
                await db.SaveChangesAsync(ct);
                await tx.CommitAsync(ct);
                events.NotifyCommitted();
                return result;
            }
            catch (DbUpdateException ex) when (attempt == 0 && IsUniqueViolation(ex, HubDbContext.IdempotencyPrimaryKey))
            {
                // A concurrent duplicate recorded the same key first. The append lock makes this unreachable in
                // practice; if it ever happens, run once more so the body replays the stored response.
                db.ChangeTracker.Clear();
            }
        }
    }

    public static bool IsUniqueViolation(DbUpdateException ex, string constraint) =>
        ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation } pg
        && string.Equals(pg.ConstraintName, constraint, StringComparison.Ordinal);
}

/// <summary>
/// Idempotency records scoped to (runtime agent, operation, key) (PROTOCOL §1). Call inside
/// <see cref="CommandRunner.RunAsync{T}"/> so lookup and record are serialised by the append lock.
/// </summary>
public sealed class IdempotencyStore(HubDbContext db, TimeProvider clock)
{
    public const string SendOperation = "message.send";
    public const string ReplyOperation = "message.reply";
    public const string ClaimOperation = "claim.acquire";

    /// <summary>
    /// The stored response for this key, or null if the key is new.
    /// Throws <c>409 idempotency_conflict</c> when the key was used with a different payload.
    /// </summary>
    public async Task<T?> FindAsync<T>(Guid agentPk, string operation, string key, string requestHash, CancellationToken ct)
        where T : class
    {
        var record = await db.IdempotencyRecords.AsNoTracking()
            .SingleOrDefaultAsync(r => r.RuntimeAgentId == agentPk && r.Operation == operation && r.Key == key, ct);
        if (record is null)
        {
            return null;
        }

        if (!string.Equals(record.RequestHash, requestHash, StringComparison.Ordinal))
        {
            throw new ProblemException(StatusCodes.Status409Conflict, ErrorCodes.IdempotencyConflict,
                $"{AexHeaders.IdempotencyKey} '{key}' was already used for a different {operation} request.");
        }

        return JsonSerializer.Deserialize<T>(record.ResponseJson, AexProtocol.Json);
    }

    public void Record<T>(Guid agentPk, string operation, string key, string requestHash, T response) =>
        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            RuntimeAgentId = agentPk,
            Operation = operation,
            Key = key,
            RequestHash = requestHash,
            ResponseJson = JsonSerializer.Serialize(response, AexProtocol.Json),
            CreatedAt = clock.GetUtcNow(),
        });
}

public static class ClockExtensions
{
    /// <summary>Current UTC time truncated to PostgreSQL's microsecond precision, so responses equal stored values.</summary>
    public static DateTimeOffset GetDbNow(this TimeProvider clock)
    {
        var now = clock.GetUtcNow();
        return now.AddTicks(-(now.Ticks % 10));
    }
}
