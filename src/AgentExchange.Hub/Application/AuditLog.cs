using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Audit trail. <see cref="Create"/> builds a row to commit inside the caller's transaction (allowed actions);
/// <see cref="WriteAsync"/> commits independently so denials are recorded even when the request fails.
/// </summary>
public sealed class AuditLog(IDbContextFactory<HubDbContext> factory, TimeProvider clock, IHttpContextAccessor http, ILogger<AuditLog> logger)
{
    public AuditEvent Create(
        string action,
        string outcome,
        string? nodeId = null,
        Guid? sessionId = null,
        Guid? agentId = null,
        Guid? workspaceId = null,
        string? detail = null) => new()
        {
            Id = Guid.CreateVersion7(),
            At = clock.GetUtcNow(),
            Action = action,
            Outcome = outcome,
            NodeId = nodeId,
            SessionId = sessionId,
            AgentId = agentId,
            WorkspaceId = workspaceId,
            Detail = detail is { Length: > 2000 } ? detail[..2000] : detail,
            CorrelationId = http.HttpContext?.TraceIdentifier,
        };

    public async Task WriteAsync(
        string action,
        string outcome,
        string? nodeId = null,
        Guid? sessionId = null,
        Guid? agentId = null,
        Guid? workspaceId = null,
        string? detail = null,
        CancellationToken ct = default)
    {
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            db.AuditEvents.Add(Create(action, outcome, nodeId, sessionId, agentId, workspaceId, detail));
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or Npgsql.NpgsqlException or OperationCanceledException)
        {
            // Audit must never turn a denial into a 500; log and continue.
            logger.LogWarning(ex, "Failed to persist audit event {Action} ({Outcome}) for node {NodeId}", action, outcome, nodeId);
        }

        if (outcome == AuditOutcomes.Denied)
        {
            logger.LogWarning("Denied {Action} for node {NodeId} session {SessionId}: {Detail}", action, nodeId, sessionId, detail);
        }
    }
}
