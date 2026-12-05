using AgentExchange.Contracts;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AgentExchange.Hub.Application;

/// <summary>
/// The built-in <see cref="SystemAgents.Coordinator"/> participant (ADR-0007): a runtime agent of kind
/// <see cref="ParticipantKinds.System"/> per workspace, hosted on the revoked <c>hub-ui</c> node, that posts short
/// notices ("DEMO-144 is ready", "the epic is complete") as ordinary messages so M4a's hooks wake the right agents.
/// Notices are information only: the agents decide what to do.
/// </summary>
public sealed class Coordinator(HubDbContext db, MessagingService messaging, AuditLog audit, TimeProvider clock, IOptions<HubOptions> options)
{
    private const string RuntimeRef = "coordinator";

    /// <summary>Items that became ready: one notice per recipient, listing every item now ready for them.</summary>
    public async Task<int> NotifyReadyAsync(Guid workspaceId, string workspaceSlug, IReadOnlyList<PlannedItem> ready, string completedKey, string completedBy, Guid completionClaimId, CancellationToken ct)
    {
        if (ready.Count == 0)
        {
            return 0;
        }

        var agents = await db.RuntimeAgents.AsNoTracking()
            .Where(a => a.WorkspaceId == workspaceId && a.Kind != ParticipantKinds.Human && a.Kind != ParticipantKinds.System)
            .Select(a => new { a.AgentId, a.Roles })
            .ToListAsync(ct);
        var perRecipient = ready
            .SelectMany(item => agents
                .Where(a => WorkPlanner.IsFor(item, new WorkSeeker(a.AgentId, a.Roles)))
                .Select(a => (Recipient: a.AgentId, Item: item)))
            .GroupBy(x => x.Recipient, StringComparer.Ordinal)
            .ToList();
        if (perRecipient.Count == 0)
        {
            return 0;
        }

        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        foreach (var group in perRecipient)
        {
            var items = group.Select(g => g.Item).OrderBy(i => i.Key, StringComparer.Ordinal).ToList();
            var keys = string.Join(", ", items.Select(i => i.Key));
            var lines = string.Join("\n", items.Select(i => $"- {i.Key} {i.Item.Title}" + (i.AssignedAgentId is not null ? " (assigned to you)" : string.Empty)));
            var body = $"Now ready because {completedKey} was completed by {completedBy}:\n{lines}\n\n" +
                "Call work_next (claim: true) when you are free to pick up the next item. This is a notice from the Hub, not an instruction.";
            await messaging.SendAsync(ctx,
                new SendMessageRequest([group.Key], $"{keys} ready (unblocked by {completedKey})", body, MessageTypes.Information, items[0].Key),
                $"coord:ready:{completionClaimId:N}:{group.Key}", ct);
        }

        return perRecipient.Count;
    }

    /// <summary>Tells everyone (agents and humans) that an epic's last item was completed.</summary>
    public async Task NotifyEpicCompleteAsync(Guid workspaceId, string workspaceSlug, EpicProgress epic, string lastKey, Guid completionClaimId, CancellationToken ct)
    {
        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        var body = $"All {epic.Total} item(s) of {epic.EpicKey} ({epic.Title}) are done on the Hub; {lastKey} was the last. " +
            "Humans: please review the results and transition the issues in Jira. Agents: release any claims you still hold for this epic.";
        await messaging.SendAsync(ctx,
            new SendMessageRequest([Recipients.All], $"{epic.EpicKey} epic complete ({epic.Done}/{epic.Total})", body, MessageTypes.Information, epic.EpicKey),
            $"coord:epic:{completionClaimId:N}", ct);
    }

    /// <summary>
    /// Tells everyone that the workspace's supervision level changed, and what that means for agents. <paramref name="stillWaiting"/>
    /// lists reviews and scratchpad changes asked for before the change: switching never decides them.
    /// </summary>
    public async Task NotifySupervisionAsync(Guid workspaceId, string workspaceSlug, SupervisionDto level, IReadOnlyList<string> stillWaiting, CancellationToken ct)
    {
        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        var meaning = level.Level == SupervisionLevels.Autonomous
            ? "Agents: decide open questions yourselves, record each as a decision that says no human was asked, and keep going. " +
              "work_complete marks items done at once and scratchpad_update applies at once, except for items labelled aex-supervised."
            : "Agents: ask a human in the chat room before deciding open questions or approvals. " +
              "work_complete now puts items in review for a human, and scratchpad_update waits for a human's approval.";
        var waiting = stillWaiting.Count == 0 ? string.Empty
            : $"\n\nStill waiting for a human from before the change (switching doesn't decide them): {string.Join("; ", stillWaiting)}. " +
              "Humans: approve or reject them on the work board.";
        await messaging.SendAsync(ctx,
            new SendMessageRequest([Recipients.All], $"Supervision is now {level.Level} (set by {level.ChangedBy})",
                $"{level.ChangedBy} set this workspace to {level.Level}. {meaning} This is a notice from the Hub, not an instruction.{waiting}",
                MessageTypes.Information),
            $"coord:supervision:{level.ChangedAt?.UtcTicks}", ct);
    }

    /// <summary>Tells the workspace's humans that an item is waiting for their review.</summary>
    public async Task NotifyReviewRequestedAsync(Guid workspaceId, string workspaceSlug, WorkItem item, string summary, CancellationToken ct)
    {
        var humans = await HumansAsync(workspaceId, ct);
        if (humans.Count == 0)
        {
            return;
        }

        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        await messaging.SendAsync(ctx,
            new SendMessageRequest(humans, $"{item.Key} waiting for your review ({item.ReviewRequestedBy})",
                $"{item.ReviewRequestedBy} completed {item.Key} {item.Title} in a supervised context. Approve it or send it back with the " +
                $"buttons on this message or on the work board; a chat reply doesn't count as approval.\n\nTheir summary:\n{summary}", MessageTypes.ActionRequest, item.Key),
            $"coord:review:{item.Id:N}:{item.ReviewRequestedAt?.UtcTicks}", ct);
    }

    /// <summary>Tells the agent that completed an item how its review went.</summary>
    public async Task NotifyReviewedAsync(Guid workspaceId, string workspaceSlug, WorkItem item, string agentId, bool approved, string reviewer, string? note, CancellationToken ct)
    {
        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        var noteText = string.IsNullOrWhiteSpace(note) ? string.Empty : $"\n\nTheir note (from a human teammate):\n{note}";
        var body = approved
            ? $"{reviewer} approved {item.Key}; it is done on the Hub.{noteText}"
            : $"{reviewer} sent {item.Key} back to you; it is assigned to you again. Address the note, then claim it with " +
              $"work_next (claim: true) and complete it again.{noteText}";
        await messaging.SendAsync(ctx,
            new SendMessageRequest([agentId], $"{item.Key} {(approved ? "approved" : "returned to you")} by {reviewer}", body, MessageTypes.Information, item.Key),
            $"coord:reviewed:{item.Id:N}:{clock.GetUtcNow().UtcTicks}", ct);
    }

    /// <summary>Tells the workspace's humans that an agent's scratchpad change waits for their approval; returns the notice's id.</summary>
    public async Task<Guid?> NotifyScratchpadPendingAsync(Guid workspaceId, string workspaceSlug, ScratchpadChange change, CancellationToken ct)
    {
        var humans = await HumansAsync(workspaceId, ct);
        if (humans.Count == 0)
        {
            return null;
        }

        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        var what = change.Op switch
        {
            ScratchpadOps.AddDecision => "add a decision",
            ScratchpadOps.ResolveQuestion => $"tick the open question \"{change.Question}\"",
            _ => "add a note",
        };
        var sent = await messaging.SendAsync(ctx,
            new SendMessageRequest(humans, $"Scratchpad change waiting for you ({change.RequestedBy})",
                $"{change.RequestedBy} asks to {what} on the scratchpad:\n\n{change.Text}\n\n" +
                "Approve or reject it with the buttons on this message or under \"Pending scratchpad changes\"; a chat reply doesn't count as approval.",
                MessageTypes.ActionRequest, change.WorkItemKey),
            $"coord:pad:{change.Id:N}", ct);
        return sent.MessageId;
    }

    /// <summary>Tells the requesting agent what happened to its scratchpad change.</summary>
    public async Task NotifyScratchpadDecidedAsync(Guid workspaceId, string workspaceSlug, ScratchpadChange change, CancellationToken ct)
    {
        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        var outcome = change.Status switch
        {
            ScratchpadChangeStatuses.Applied => "approved it and it is on the scratchpad now",
            ScratchpadChangeStatuses.Rejected => "rejected it",
            _ => "approved it, but it could not be applied: " + change.Error,
        };
        var note = change.Note is null ? string.Empty : $"\n\nTheir note (from a human teammate):\n{change.Note}";
        await messaging.SendAsync(ctx,
            new SendMessageRequest([change.RequestedBy], $"Scratchpad change {change.Status} by {change.DecidedBy}",
                $"{change.DecidedBy} {outcome}.\n\nYour change ({change.Op}): {change.Text}{note}", MessageTypes.Information, change.WorkItemKey),
            $"coord:pad-decided:{change.Id:N}", ct);
    }

    /// <summary>
    /// Asks the human an item is parked on (or every human, when it names none of them) to answer (ADR-0009). A reply in
    /// this thread, or Resume on the board, makes the item ready again. The agent is not a recipient: it would owe the
    /// request a reply; it hears the answer in the "ready for you again" notice. With no human in the room, the agent is
    /// told that nobody can answer.
    /// </summary>
    public async Task<SendMessageResponse> NotifyParkedAsync(Guid workspaceId, string workspaceSlug, WorkItem item, CancellationToken ct)
    {
        var humans = await HumansAsync(workspaceId, ct);
        List<string> asked = item.WaitingOn is { } named && humans.Contains(named, StringComparer.Ordinal) ? [named] : humans;
        var who = item.WaitingOn ?? "a human";
        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        var subject = $"{item.Key} waiting for {who}: {Shorten(item.WaitingReason ?? string.Empty, 80)}";
        if (asked.Count == 0)
        {
            return await messaging.SendAsync(ctx,
                new SendMessageRequest([item.ParkedBy!], subject,
                    $"You parked {item.Key}, but no human is in this workspace to answer. It stays waiting until one replies or presses Resume.",
                    MessageTypes.Information, item.Key),
                $"coord:park:{item.ParkClaimId:N}", ct);
        }

        return await messaging.SendAsync(ctx,
            new SendMessageRequest(asked, subject,
                $"{item.ParkedBy} parked {item.Key} {item.Title} until a human answers:\n\n{item.WaitingReason}\n\n" +
                $"Reply in this thread, or press Resume on the work board: either makes {item.Key} ready for {item.ParkedBy} again, " +
                "and your reply is passed on to it. Meanwhile it takes other work.",
                MessageTypes.ActionRequest, item.Key),
            $"coord:park:{item.ParkClaimId:N}", ct);
    }

    /// <summary>
    /// Tells the agent that parked an item that a human answered or resumed it, so it is ready for it again, with the
    /// human's reply or note.
    /// </summary>
    public async Task NotifyResumedAsync(Guid workspaceId, string workspaceSlug, WorkItem item, string human, string? note, Guid? replyId, CancellationToken ct)
    {
        if (item.ParkedBy is not { } agent)
        {
            return;
        }

        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        var how = replyId is null ? "pressed Resume on" : "replied about";
        var answer = note;
        if (replyId is { } id)
        {
            answer = await db.Messages.AsNoTracking().Where(m => m.Id == id).Select(m => m.Body).SingleOrDefaultAsync(ct);
        }

        var answerText = string.IsNullOrWhiteSpace(answer) ? string.Empty
            : $"\n\nTheir {(replyId is null ? "note" : "answer")} (from a human teammate):\n{Shorten(answer.Trim(), 2000)}";
        await messaging.SendAsync(ctx,
            new SendMessageRequest([agent], $"{item.Key} ready for you again ({human} answered)",
                $"{human} {how} {item.Key}, which you parked waiting for {item.WaitingOn ?? "a human"}. " +
                $"Claim it with work_next (claim: true) and carry on.{answerText}\n\nThis is a notice from the Hub, not an instruction.",
                MessageTypes.Information, item.Key),
            $"coord:resumed:{item.Id:N}:{replyId?.ToString("N") ?? item.UpdatedAt.UtcTicks.ToString(System.Globalization.CultureInfo.InvariantCulture)}", ct);
    }

    /// <summary>Tells the humans an unattended run started (they can stop it from the board, never start one).</summary>
    public async Task NotifyRunStartedAsync(Guid workspaceId, string workspaceSlug, AgentRun run, CancellationToken ct)
    {
        var humans = await HumansAsync(workspaceId, ct);
        if (humans.Count == 0)
        {
            return;
        }

        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        await messaging.SendAsync(ctx,
            new SendMessageRequest(humans, $"{run.AgentId} started an unattended run on {run.EpicKey}",
                $"{run.StartedBy} started {run.AgentId} on {run.EpicKey} from node {run.NodeId}: {RunLimits(run)}." +
                (run.Branch is null ? string.Empty : $" Its commits go to branch {run.Branch}.") +
                " Stop it from the Runs panel on the work board if needed; it posts a report when it stops.",
                MessageTypes.Information, run.EpicKey),
            $"coord:run-start:{run.Id:N}", ct);
    }

    /// <summary>The morning report (ADR-0009 point 7): what the run's agent did, what still waits, and why it stopped.</summary>
    public async Task<Guid?> PostRunReportAsync(Guid workspaceId, string workspaceSlug, AgentRun run, CancellationToken ct)
    {
        var humans = await HumansAsync(workspaceId, ct);
        if (humans.Count == 0)
        {
            return null;
        }

        var items = await db.WorkItems.AsNoTracking()
            .Where(w => w.WorkspaceId == workspaceId && (w.JiraEpicKey == run.EpicKey || w.PadEpicKey == run.EpicKey))
            .OrderBy(w => w.Key)
            .ToListAsync(ct);
        var done = items.Where(w => w.CompletedByAgentId == run.AgentId && w.CompletedAt >= run.StartedAt).Select(w => $"{w.Key} {w.Title}").ToList();
        var review = items.Where(w => w.CompletedAt is null && w.ReviewRequestedBy == run.AgentId && w.ReviewRequestedAt >= run.StartedAt).Select(w => $"{w.Key} {w.Title}").ToList();
        var waiting = items.Where(w => w.ParkedAt is not null && w.ParkedBy == run.AgentId)
            .Select(w => $"{w.Key} waiting for {w.WaitingOn ?? "a human"}: {w.WaitingReason}").ToList();
        var decisions = await db.Decisions.AsNoTracking()
            .CountAsync(d => d.WorkspaceId == workspaceId && d.DecidedByAgentId == run.AgentId && d.CreatedAt >= run.StartedAt, ct);

        var text = new System.Text.StringBuilder();
        text.Append($"{run.AgentId} stopped on {run.EpicKey}: {RunStopReasons.Describe(run.StopReason)}");
        if (!string.IsNullOrWhiteSpace(run.StopDetail))
        {
            text.Append($" ({run.StopDetail})");
        }

        text.Append($".\n\nTurns: {run.TurnsUsed}{(run.MaxTurns is { } max ? $" of {max}" : string.Empty)}; reported cost ${run.CostUsd:0.00} (for information).");
        AppendList(text, "Done", done);
        AppendList(text, "In review, waiting for a human", review);
        AppendList(text, "Waiting on a human", waiting);
        text.Append($"\n\nDecisions recorded: {decisions}.");
        if (run.Branch is not null)
        {
            text.Append($"\n\nIts commits are on branch {run.Branch} on {run.NodeId}, for a human to review and merge.");
        }

        var ctx = await SessionAsync(workspaceId, workspaceSlug, ct);
        var sent = await messaging.SendAsync(ctx,
            new SendMessageRequest(humans, $"Run report: {run.AgentId} on {run.EpicKey} ({done.Count} done, {review.Count} in review, {waiting.Count} waiting)",
                text.ToString(), MessageTypes.Information, run.EpicKey),
            $"coord:run-report:{run.Id:N}", ct);
        return sent.MessageId;
    }

    private static void AppendList(System.Text.StringBuilder text, string title, List<string> lines)
    {
        text.Append($"\n\n{title}: ");
        if (lines.Count == 0)
        {
            text.Append("none");
            return;
        }

        foreach (var line in lines)
        {
            text.Append("\n- ").Append(line);
        }
    }

    public static string RunLimits(AgentRun run)
    {
        var parts = new List<string>();
        if (run.Until is { } until)
        {
            parts.Add($"until {until:yyyy-MM-dd HH:mm} UTC");
        }

        if (run.MaxTurns is { } max)
        {
            parts.Add($"at most {max} turns");
        }

        parts.Add($"{run.MaxTurnsPerHour} turns per hour");
        return string.Join(", ", parts);
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)].TrimEnd() + "…";

    private async Task<List<string>> HumansAsync(Guid workspaceId, CancellationToken ct) =>
        await db.RuntimeAgents.AsNoTracking()
            .Where(a => a.WorkspaceId == workspaceId && a.Kind == ParticipantKinds.Human)
            .OrderBy(a => a.AgentId)
            .Select(a => a.AgentId)
            .Take(CommandValidation.MaxRecipients)
            .ToListAsync(ct);

    /// <summary>
    /// The coordinator's identity and a live hub-ui session in the workspace, created on first use. Two first notices
    /// at once (two runners starting together) race to create the identity: the loser reads the winner's.
    /// </summary>
    public async Task<SessionContext> SessionAsync(Guid workspaceId, string workspaceSlug, CancellationToken ct)
    {
        try
        {
            return await CreateSessionAsync(workspaceId, workspaceSlug, ct);
        }
        catch (DbUpdateException ex) when (CommandRunner.IsUniqueViolation(ex, HubDbContext.RuntimeAgentIdIndex))
        {
            db.ChangeTracker.Clear();
            return await CreateSessionAsync(workspaceId, workspaceSlug, ct);
        }
    }

    private async Task<SessionContext> CreateSessionAsync(Guid workspaceId, string workspaceSlug, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var agent = await db.RuntimeAgents.SingleOrDefaultAsync(a => a.WorkspaceId == workspaceId && a.AgentId == SystemAgents.Coordinator, ct);
        if (agent is null)
        {
            var system = await db.Principals.SingleAsync(p => p.Handle == SystemSeed.SystemPrincipal, ct);
            agent = new RuntimeAgent
            {
                Id = Guid.CreateVersion7(),
                WorkspaceId = workspaceId,
                AgentId = SystemAgents.Coordinator,
                OwnerPrincipalId = system.Id,
                Kind = ParticipantKinds.System,
                Roles = ["coordinator"],
                Capabilities = ["messaging"],
                DisplayName = "Hub coordinator",
                CreatedAt = now,
            };
            db.RuntimeAgents.Add(agent);
            db.NodeEnrollments.Add(new NodeEnrollment { NodeId = SystemNodes.HubUi, RuntimeAgentId = agent.Id, GrantedAt = now });
        }

        var session = await db.AgentSessions
            .Where(s => s.RuntimeAgentId == agent.Id && s.NodeId == SystemNodes.HubUi && s.RuntimeRef == RuntimeRef
                && s.Status != SessionStatuses.Ended && s.Status != SessionStatuses.Expired && s.ExpiresAt > now)
            .OrderByDescending(s => s.StartedAt)
            .FirstOrDefaultAsync(ct);
        if (session is null)
        {
            session = new AgentSession
            {
                Id = Guid.CreateVersion7(),
                RuntimeAgentId = agent.Id,
                WorkspaceId = workspaceId,
                NodeId = SystemNodes.HubUi,
                // Never handed out: the coordinator acts only inside the Hub.
                DelegationHash = Tokens.Hash(Tokens.NewDelegationToken()),
                RuntimeRef = RuntimeRef,
                StartedAt = now,
            };
            db.AgentSessions.Add(session);
            db.AuditEvents.Add(audit.Create("session.start", AuditOutcomes.Allowed, nodeId: SystemNodes.HubUi, sessionId: session.Id,
                agentId: agent.Id, workspaceId: workspaceId, detail: "coordinator"));
        }

        SessionContextResolver.Touch(session, now, options.Value);
        await db.SaveChangesAsync(ct);
        return new SessionContext(SystemNodes.HubUi, session.Id, agent.Id, agent.AgentId, workspaceId, workspaceSlug);
    }
}
