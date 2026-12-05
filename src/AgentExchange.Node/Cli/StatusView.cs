using System.Globalization;
using System.Text;
using AgentExchange.Contracts;
using AgentExchange.Node.Runtime;
using AgentExchange.Terminal;

namespace AgentExchange.Node.Cli;

/// <summary>Human-readable, colored rendering of a Node's status, with what matters first.</summary>
public static class StatusView
{
    public static void Render(StringBuilder o, NodeConfig cfg, NodeStateStore state, LocalNodeStatus? s)
    {
        if (s is null)
        {
            o.Append(Ansi.Bold(cfg.NodeId)).Append("  ").Append(Ansi.Red("○ not running"))
             .AppendLine(Ansi.Dim($"   listen {cfg.ListenUrl} · enrolled {(state.HasNodeToken ? "yes" : "no")} · cursor {state.ReadCursor()}"));
            return;
        }

        o.Append(Ansi.Bold(s.NodeId)).Append("  ").Append(State(s.State))
         .Append(Ansi.Dim($"   pid {s.ProcessId}   hub ")).Append(s.HubUrl).Append("  ")
         .Append(s.SignalRConnected ? Ansi.Green("● signalr") : Ansi.Red("○ signalr"))
         .AppendLine(Ansi.Dim($"   last contact {Time(s.LastHubContactAt)}"));

        foreach (var agent in s.HostedAgents)
        {
            var sessions = s.Sessions.Count(x => x.AgentId == agent.AgentId && x.Workspace == agent.Workspace);
            var hints = s.PendingMail?.FirstOrDefault(p => p.AgentId == agent.AgentId && p.Workspace == agent.Workspace)?.Hints ?? 0;
            o.Append("  ").Append(Ansi.Cyan(agent.AgentId.PadRight(18)))
             .Append(sessions > 0 ? Ansi.Green($"● {sessions} session(s)") : Ansi.Dim("○ no session (agent not running)")).Append("   ")
             .AppendLine(hints > 0
                 ? Ansi.BoldYellow($"✉ new mail: {hints} notification(s) since the agent last checked its inbox")
                 : Ansi.Dim("inbox: nothing new since last check"));
        }

        foreach (var session in s.Sessions)
        {
            o.AppendLine(Ansi.Dim($"    session {Ansi.ShortId(session.SessionId)}  {session.AgentId}  since {Time(session.StartedAt)}  last seen {Time(session.LastSeenAt)}  bridge pid {session.ProcessId?.ToString(CultureInfo.InvariantCulture) ?? "?"}"));
        }

        o.AppendLine(Ansi.Dim($"  events applied up to {s.EventCursor} · hints received {s.HintsReceived} · reconnect attempts {s.ReconnectAttempts} · local api {s.ListenUrl}"));
    }

    private static string State(string state) => state switch
    {
        NodeStates.Online => Ansi.BoldGreen("● online"),
        NodeStates.Degraded => Ansi.BoldYellow("◐ degraded (hub unreachable, retrying)"),
        NodeStates.Connecting => Ansi.Yellow("◌ connecting"),
        _ => Ansi.Red("○ " + state),
    };

    private static string Time(DateTimeOffset? t) => t?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "never";
}
