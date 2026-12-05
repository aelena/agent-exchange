using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Single-use, expiring enrollment codes for Nodes on other machines (docs/PROTOCOL.md §11). The operator issues a
/// code (the node and its allowed agents are created or updated exactly as by enrollment); the other machine
/// redeems it once for a freshly rotated node token. Only SHA-256 hashes of codes are stored, and no token file
/// ever travels between machines.
/// </summary>
public sealed class EnrollmentCodeService(HubDbContext db, AdminService admin, AuditLog audit, TimeProvider clock, IHttpContextAccessor http)
{
    public const string IssueAction = "node.enrollment_code";
    public const string RedeemAction = "node.redeem";

    /// <summary>The one message for every redeem failure: no oracle about which check failed.</summary>
    public const string InvalidDetail = "The enrollment code is invalid, expired, already used, or not for this node. Ask the operator for a new code.";

    public async Task<EnrollmentCodeResponse> IssueAsync(CreateEnrollmentCodeRequest request, CancellationToken ct)
    {
        if (request.TtlHours is < 1 or > EnrollmentCodeFormat.MaxTtlHours)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"ttlHours must be between 1 and {EnrollmentCodeFormat.MaxTtlHours} (7 days).");
        }

        if (string.Equals(request.NodeId, SystemNodes.HubUi, StringComparison.OrdinalIgnoreCase))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"'{SystemNodes.HubUi}' is a built-in system node and cannot be enrolled.");
        }

        if (request.AllowedAgents is not { Count: > 0 })
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                "At least one allowed agent is required.");
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Create or update the node and its allowed agents exactly like enrollment. A brand-new node gets a random
        // credential that is discarded here; the real token is minted when the code is redeemed.
        await admin.EnrollNodeAsync(new EnrollNodeRequest(request.NodeId, request.Owner, request.DeviceAlias, request.AllowedAgents), ct);

        var now = clock.GetUtcNow();

        // A new code supersedes every earlier unredeemed code for this node.
        var superseded = await db.EnrollmentCodes
            .Where(c => c.NodeId == request.NodeId && c.RedeemedAt == null && c.ExpiresAt > now)
            .ToListAsync(ct);
        foreach (var old in superseded)
        {
            old.ExpiresAt = now;
        }

        var code = EnrollmentCodeFormat.Prefix + Tokens.NewSecret();
        var entity = new EnrollmentCode
        {
            Id = Guid.CreateVersion7(),
            NodeId = request.NodeId,
            CodeHash = Tokens.Hash(code),
            CreatedAt = now,
            ExpiresAt = now.AddHours(request.TtlHours),
        };
        db.EnrollmentCodes.Add(entity);
        db.AuditEvents.Add(audit.Create(IssueAction, AuditOutcomes.Allowed, nodeId: request.NodeId,
            detail: $"expiresAt={entity.ExpiresAt:O}; superseded={superseded.Count}; agents={string.Join(',', request.AllowedAgents.Select(a => a.AgentId))}"));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        return new EnrollmentCodeResponse(request.NodeId, code, entity.ExpiresAt, request.AllowedAgents.ToList());
    }

    /// <summary>
    /// Redeem a code once: rotates the node credential and returns the new token. Every failure (unknown, expired,
    /// used, superseded, other node, malformed) is the same 401 <see cref="M3ErrorCodes.EnrollmentCodeInvalid"/>.
    /// </summary>
    public async Task<EnrollNodeResponse> RedeemAsync(RedeemEnrollmentRequest? request, CancellationToken ct)
    {
        var nodeId = request?.NodeId is { Length: > 0 and <= 100 } n ? n : null;
        var code = request?.Code is { Length: > 0 and <= EnrollmentCodeFormat.MaxLength } c ? c.Trim() : null;
        if (nodeId is null || code is null || !code.StartsWith(EnrollmentCodeFormat.Prefix, StringComparison.Ordinal))
        {
            return await DenyAsync(nodeId, "malformed request", ct);
        }

        // Looked up by hash: the code itself is never compared or stored in clear.
        var hash = Tokens.Hash(code);
        var entity = await db.EnrollmentCodes.SingleOrDefaultAsync(e => e.CodeHash == hash, ct);
        var now = clock.GetUtcNow();
        var nodeMatches = entity is not null && Tokens.FixedTimeEquals(entity.NodeId, nodeId);
        var reason = entity is null ? "unknown code"
            : !nodeMatches ? $"code issued for another node ({entity.NodeId})"
            : entity.RedeemedAt is not null ? "already redeemed"
            : entity.ExpiresAt <= now ? "expired or superseded"
            : null;
        if (reason is not null)
        {
            return await DenyAsync(nodeId, reason, ct);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Claim the code atomically so two concurrent redeems cannot both succeed.
        var claimed = await db.EnrollmentCodes
            .Where(e => e.Id == entity!.Id && e.RedeemedAt == null && e.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(e => e.RedeemedAt, now), ct);
        var node = claimed == 1
            ? await db.Nodes.Include(x => x.Enrollments).ThenInclude(e => e.RuntimeAgent).ThenInclude(a => a!.Workspace)
                .SingleOrDefaultAsync(x => x.Id == nodeId, ct)
            : null;
        if (node is null)
        {
            await tx.RollbackAsync(ct);
            return await DenyAsync(nodeId, claimed == 1 ? "node no longer exists" : "already redeemed (concurrent)", ct);
        }

        var token = Tokens.NewNodeToken(node.Id, out _);
        node.CredentialHash = Tokens.Hash(token);
        node.CredentialVersion++;
        node.Revoked = false;
        db.AuditEvents.Add(audit.Create(RedeemAction, AuditOutcomes.Allowed, nodeId: node.Id,
            detail: $"credentialVersion={node.CredentialVersion}; remote={RemoteAddress()}"));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        var allowed = node.Enrollments
            .Where(e => e.RuntimeAgent?.Workspace is not null)
            .Select(e => new AgentRef(e.RuntimeAgent!.Workspace!.Slug, e.RuntimeAgent.AgentId))
            .OrderBy(a => a.Workspace, StringComparer.Ordinal).ThenBy(a => a.AgentId, StringComparer.Ordinal)
            .ToList();
        return new EnrollNodeResponse(node.Id, token, allowed);
    }

    private async Task<EnrollNodeResponse> DenyAsync(string? nodeId, string reason, CancellationToken ct)
    {
        await audit.WriteAsync(RedeemAction, AuditOutcomes.Denied, nodeId: nodeId, detail: $"{reason}; remote={RemoteAddress()}", ct: ct);
        throw new ProblemException(StatusCodes.Status401Unauthorized, M3ErrorCodes.EnrollmentCodeInvalid, InvalidDetail);
    }

    private string RemoteAddress() =>
        http.HttpContext?.Connection.RemoteIpAddress?.ToString() ?? "unknown";
}
