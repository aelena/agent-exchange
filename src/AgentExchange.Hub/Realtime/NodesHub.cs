using System.Collections.Concurrent;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Application;
using AgentExchange.Hub.Domain;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace AgentExchange.Hub.Realtime;

/// <summary>
/// <c>/hubs/nodes</c>: each Node holds one outbound connection authenticated with its own token. The Hub
/// alone assigns the connection to the group <c>node:{nodeId}</c>; there is no client-callable method to join
/// any group, so a node can only ever receive its own hints.
/// </summary>
[Authorize(AuthenticationSchemes = AuthSchemes.Node, Policy = AuthSchemes.NodePolicy)]
public sealed class NodesHub(NodeConnectionTracker tracker, AuditLog audit, HubActivity activity) : Hub<INodeClient>
{
    public static string GroupFor(string nodeId) => "node:" + nodeId;

    public override async Task OnConnectedAsync()
    {
        var nodeId = Context.User!.GetNodeId()!;
        await Groups.AddToGroupAsync(Context.ConnectionId, GroupFor(nodeId));
        tracker.Add(nodeId, Context.ConnectionId);
        activity.NodeConnected(nodeId);
        await audit.WriteAsync("node.signalr_connect", AuditOutcomes.Allowed, nodeId: nodeId);
        await base.OnConnectedAsync();
    }

    public override async Task OnDisconnectedAsync(Exception? exception)
    {
        var nodeId = Context.User!.GetNodeId()!;
        tracker.Remove(nodeId, Context.ConnectionId);
        activity.NodeDisconnected(nodeId, exception?.Message ?? "closed");
        await base.OnDisconnectedAsync(exception);
    }

    /// <summary>Round-trip probe used by Node diagnostics; returns the authenticated node id.</summary>
    public string Ping() => Context.User!.GetNodeId()!;
}

/// <summary>In-memory view of live SignalR connections per node (diagnostics only, never authoritative).</summary>
public sealed class NodeConnectionTracker
{
    private readonly ConcurrentDictionary<string, ConcurrentDictionary<string, byte>> _connections = new(StringComparer.Ordinal);

    public void Add(string nodeId, string connectionId) =>
        _connections.GetOrAdd(nodeId, _ => new ConcurrentDictionary<string, byte>(StringComparer.Ordinal))[connectionId] = 0;

    public void Remove(string nodeId, string connectionId)
    {
        if (_connections.TryGetValue(nodeId, out var set))
        {
            set.TryRemove(connectionId, out _);
        }
    }

    public bool IsConnected(string nodeId) => _connections.TryGetValue(nodeId, out var set) && !set.IsEmpty;

    public IReadOnlyCollection<string> ConnectedNodes() =>
        _connections.Where(kv => !kv.Value.IsEmpty).Select(kv => kv.Key).ToList();
}
