using AgentExchange.Contracts;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Built-in identities created at startup (idempotent): the <c>system</c> service principal and the
/// <see cref="SystemNodes.HubUi"/> node that hosts human participants' sessions (ADR-0004). The node is revoked and
/// its credential hash matches no token, so no real Node can ever authenticate as it.
/// </summary>
public static class SystemSeed
{
    public const string SystemPrincipal = "system";

    public static async Task EnsureAsync(HubDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var system = await db.Principals.SingleOrDefaultAsync(p => p.Handle == SystemPrincipal, ct);
        if (system is null)
        {
            system = new Principal { Id = Guid.CreateVersion7(), Handle = SystemPrincipal, Kind = PrincipalKinds.Service, CreatedAt = now };
            db.Principals.Add(system);
        }

        if (!await db.Nodes.AnyAsync(n => n.Id == SystemNodes.HubUi, ct))
        {
            db.Nodes.Add(new Node
            {
                Id = SystemNodes.HubUi,
                OwnerPrincipalId = system.Id,
                DeviceAlias = "Hub chat-room UI (system)",
                CredentialHash = Tokens.Hash(Tokens.NewSecret()),
                Revoked = true,
                RegisteredAt = now,
            });
        }

        await db.SaveChangesAsync(ct);
    }
}
