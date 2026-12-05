using System.Text.RegularExpressions;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>Operator actions: idempotent upserts for seeding and explicit node enrollment.</summary>
public sealed partial class AdminService(HubDbContext db, AuditLog audit, TimeProvider clock)
{
    public async Task<Workspace> UpsertWorkspaceAsync(UpsertWorkspaceRequest request, CancellationToken ct)
    {
        RequireSlug(request.Slug, "workspace slug");
        var ws = await db.Workspaces.SingleOrDefaultAsync(w => w.Slug == request.Slug, ct);
        if (ws is null)
        {
            ws = new Workspace { Id = Guid.CreateVersion7(), Slug = request.Slug, DisplayName = request.DisplayName, CreatedAt = clock.GetUtcNow() };
            db.Workspaces.Add(ws);
        }
        else
        {
            ws.DisplayName = request.DisplayName;
        }

        await db.SaveChangesAsync(ct);
        return ws;
    }

    public async Task<RuntimeAgent> UpsertAgentAsync(UpsertAgentRequest request, CancellationToken ct)
    {
        RequireAgentId(request.AgentId);
        var ws = await RequireWorkspaceAsync(request.Workspace, ct);
        var owner = await EnsurePrincipalAsync(request.Owner, ct);
        var agent = await db.RuntimeAgents.SingleOrDefaultAsync(a => a.WorkspaceId == ws.Id && a.AgentId == request.AgentId, ct);
        if (agent is null)
        {
            agent = new RuntimeAgent
            {
                Id = Guid.CreateVersion7(),
                WorkspaceId = ws.Id,
                AgentId = request.AgentId,
                Kind = request.Kind,
                CreatedAt = clock.GetUtcNow(),
            };
            db.RuntimeAgents.Add(agent);
        }

        agent.OwnerPrincipalId = owner.Id;
        agent.Kind = request.Kind;
        agent.Roles = [.. request.Roles];
        agent.Capabilities = [.. request.Capabilities];
        agent.DisplayName = request.DisplayName;
        await db.SaveChangesAsync(ct);
        return agent;
    }

    public Task<WorkItem> UpsertWorkItemAsync(UpsertWorkItemRequest request, CancellationToken ct) =>
        UpsertWorkItemAsync(request, retryOnConflict: true, ct);

    private async Task<WorkItem> UpsertWorkItemAsync(UpsertWorkItemRequest request, bool retryOnConflict, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Key) || request.Key.Length > 100)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Work item key is required (≤100 chars).");
        }

        var ws = await RequireWorkspaceAsync(request.Workspace, ct);
        var now = clock.GetUtcNow();
        var item = await db.WorkItems.SingleOrDefaultAsync(w => w.WorkspaceId == ws.Id && w.Key == request.Key, ct);
        if (item is null)
        {
            item = new WorkItem { Id = Guid.CreateVersion7(), WorkspaceId = ws.Id, Key = request.Key, Title = request.Title, CreatedAt = now };
            db.WorkItems.Add(item);
        }
        else if (item.Source == WorkItemSources.Jira)
        {
            // Synced from Jira (ADR-0005): Jira is the system of record, a seed must not overwrite it.
            return item;
        }

        item.Title = request.Title;
        item.Description = request.Description;
        item.AcceptanceCriteria = [.. request.AcceptanceCriteria ?? []];
        item.ExternalRef = request.ExternalRef;
        item.UpdatedAt = now;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException) when (retryOnConflict && db.Entry(item).State == EntityState.Added)
        {
            // Created concurrently (typically by the Jira sync right after the workspace appeared): upsert again.
            db.Entry(item).State = EntityState.Detached;
            return await UpsertWorkItemAsync(request, retryOnConflict: false, ct);
        }

        return item;
    }

    /// <summary>
    /// Enroll (or re-enroll) a node. A new token is issued for a new node or when rotation is requested;
    /// re-enrolling an existing node without rotation only updates its allowed agents and returns 409 for the token.
    /// </summary>
    public async Task<(EnrollNodeResponse? Response, bool AlreadyEnrolled)> EnrollNodeAsync(EnrollNodeRequest request, CancellationToken ct)
    {
        RequireSlug(request.NodeId, "node id");
        var owner = await EnsurePrincipalAsync(request.Owner, ct);
        var agents = new List<RuntimeAgent>();
        foreach (var reference in request.AllowedAgents)
        {
            var agent = await db.RuntimeAgents
                .SingleOrDefaultAsync(a => a.AgentId == reference.AgentId && a.Workspace!.Slug == reference.Workspace, ct)
                ?? throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                    $"Unknown agent '{reference.AgentId}' in workspace '{reference.Workspace}'.");
            agents.Add(agent);
        }

        var now = clock.GetUtcNow();
        var node = await db.Nodes.Include(n => n.Enrollments).SingleOrDefaultAsync(n => n.Id == request.NodeId, ct);
        string? token = null;
        var existed = node is not null;
        if (node is null)
        {
            token = Tokens.NewNodeToken(request.NodeId, out _);
            node = new Node { Id = request.NodeId, CredentialHash = Tokens.Hash(token), RegisteredAt = now };
            db.Nodes.Add(node);
        }
        else if (request.RotateCredential)
        {
            token = Tokens.NewNodeToken(request.NodeId, out _);
            node.CredentialHash = Tokens.Hash(token);
            node.CredentialVersion++;
            node.Revoked = false;
        }

        node.OwnerPrincipalId = owner.Id;
        node.DeviceAlias = request.DeviceAlias;

        // Replace the allowed-agent set exactly as requested.
        var wanted = agents.Select(a => a.Id).ToHashSet();
        node.Enrollments.RemoveAll(e => !wanted.Contains(e.RuntimeAgentId));
        foreach (var agent in agents.Where(a => node.Enrollments.All(e => e.RuntimeAgentId != a.Id)))
        {
            node.Enrollments.Add(new NodeEnrollment { NodeId = node.Id, RuntimeAgentId = agent.Id, GrantedAt = now });
        }

        db.AuditEvents.Add(audit.Create(existed ? (token is null ? "node.reenroll" : "node.rotate") : "node.enroll",
            AuditOutcomes.Allowed, nodeId: node.Id, detail: $"agents={string.Join(',', request.AllowedAgents.Select(a => a.AgentId))}"));
        await db.SaveChangesAsync(ct);

        var allowed = request.AllowedAgents.ToList();
        return token is null
            ? (null, true)
            : (new EnrollNodeResponse(node.Id, token, allowed), false);
    }

    private async Task<Principal> EnsurePrincipalAsync(string handle, CancellationToken ct)
    {
        RequireSlug(handle, "owner handle");
        var principal = await db.Principals.SingleOrDefaultAsync(p => p.Handle == handle, ct);
        if (principal is null)
        {
            principal = new Principal { Id = Guid.CreateVersion7(), Handle = handle, CreatedAt = clock.GetUtcNow() };
            db.Principals.Add(principal);
            await db.SaveChangesAsync(ct);
        }

        return principal;
    }

    private async Task<Workspace> RequireWorkspaceAsync(string slug, CancellationToken ct) =>
        await db.Workspaces.SingleOrDefaultAsync(w => w.Slug == slug, ct)
            ?? throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed, $"Unknown workspace '{slug}'.");

    private static void RequireSlug(string value, string what)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 100 || !SlugPattern().IsMatch(value))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"Invalid {what} '{value}': use letters, digits, '.', '-', '_' (≤100 chars).");
        }
    }

    private static void RequireAgentId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 150 || !AgentIdPattern().IsMatch(value))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"Invalid agent id '{value}': expected 'owner/name' using letters, digits, '.', '-', '_'.");
        }
    }

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex SlugPattern();

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]*/[A-Za-z0-9][A-Za-z0-9._-]*$")]
    private static partial Regex AgentIdPattern();
}
