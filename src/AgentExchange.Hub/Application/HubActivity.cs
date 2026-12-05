using AgentExchange.Contracts;
using AgentExchange.Terminal;

namespace AgentExchange.Hub.Application;

/// <summary>
/// One readable log line per thing an agent or node actually did, under the
/// <see cref="AexConsoleFormatter.ActivityCategory"/> category so it stands out from framework noise.
/// Never logs message bodies or secrets (spec §16); subjects are truncated.
/// </summary>
public sealed class HubActivity(ILoggerFactory loggers)
{
    private readonly ILogger _log = loggers.CreateLogger(AexConsoleFormatter.ActivityCategory);

    public void NodeConnected(string nodeId) =>
        _log.LogInformation("{Icon} node {Node} {State}", "⚡", Ansi.BoldGreen(nodeId), Ansi.Green("connected"));

    public void NodeDisconnected(string nodeId, string reason) =>
        _log.LogInformation("{Icon} node {Node} {State} ({Reason})", "⚡", Ansi.Yellow(nodeId), Ansi.Yellow("disconnected"), reason);

    public void SessionStarted(string nodeId, string agentId, Guid sessionId) =>
        _log.LogInformation("{Icon} session {Session} opened for {Agent} on {Node}", "▶", Ansi.ShortId(sessionId), Agent(agentId), nodeId);

    public void SessionEnded(SessionContext ctx) =>
        _log.LogInformation("{Icon} session {Session} of {Agent} ended", "■", Ansi.ShortId(ctx.SessionId), Agent(ctx.AgentId));

    public void MessageSent(SessionContext ctx, SendMessageRequest request, SendMessageResponse response) =>
        _log.LogInformation("{Icon} {From} → {To}  {Subject} {Type}{WorkItem}  msg {Message} thread {Thread}{Replayed}",
            "✉", Agent(ctx.AgentId), string.Join(", ", request.To.Select(Agent)), Ansi.Bold(Quote(request.Subject)),
            Ansi.Magenta(request.Type), WorkItem(request.WorkItemKey), Ansi.ShortId(response.MessageId), Ansi.ShortId(response.ThreadId), Replayed(response.Replayed));

    public void Replied(SessionContext ctx, Guid threadId, ReplyRequest request, SendMessageResponse response) =>
        _log.LogInformation("{Icon} {From} replied in thread {Thread} to msg {Parent}  msg {Message}{Replayed}",
            "↩", Agent(ctx.AgentId), Ansi.ShortId(threadId), Ansi.ShortId(request.ParentMessageId), Ansi.ShortId(response.MessageId), Replayed(response.Replayed));

    public void InboxFetched(SessionContext ctx, bool unread, bool unacked, InboxPage page, string? purpose = null)
    {
        // Reads the agent did not make itself: a Claude Code hook peeking (ADR-0006) or the bridge's start-of-session snapshot.
        if (purpose is AexHeaders.HookPeekPurpose or AexHeaders.SessionSnapshotPurpose)
        {
            _log.LogInformation("{Icon} {What} for {Agent}: {Count}",
                purpose == AexHeaders.HookPeekPurpose ? "🔔" : "📸",
                Ansi.Dim(purpose == AexHeaders.HookPeekPurpose ? "hook peeked at inbox" : "start-of-session snapshot"), Agent(ctx.AgentId),
                page.Messages.Count == 0 ? Ansi.Dim("nothing new") : Ansi.BoldYellow($"{page.Messages.Count} unread"));
            return;
        }

        _log.LogInformation("{Icon} {Agent} checked inbox{Filter}: {Count}",
            "📥", Agent(ctx.AgentId), unread ? " (unread)" : unacked ? " (unacked)" : string.Empty,
            page.Messages.Count == 0 ? Ansi.Dim("nothing new") : Ansi.BoldYellow($"{page.Messages.Count} message(s)"));
    }

    public void CaughtUp(SessionContext ctx, CatchUpResponse result) =>
        _log.LogInformation("{Icon} {Agent} caught up: {New}, {Threads} thread(s) active, {Receipts} receipt(s) on its messages, {Loops} waiting for it",
            "🔄", Agent(ctx.AgentId),
            result.NewMessages.Count + result.MoreNewMessages == 0 ? Ansi.Dim("nothing new") : Ansi.BoldYellow($"{result.NewMessages.Count + result.MoreNewMessages} new message(s)"),
            result.Threads.Count, result.ReceiptsOnYourMessages.Count, result.OpenLoops.AwaitingYou.Count);

    public void ThreadRead(SessionContext ctx, Guid threadId, ThreadPage page) =>
        _log.LogInformation("{Icon} {Agent} opened thread {Thread} {Subject} ({Count} messages)",
            "🧵", Agent(ctx.AgentId), Ansi.ShortId(threadId), Quote(page.Subject), page.Messages.Count);

    public void Receipt(SessionContext ctx, string kind, ReceiptResponse receipt) =>
        _log.LogInformation("{Icon} {Agent} {Kind} msg {Message}",
            kind == "acked" ? "✔" : "👁", Agent(ctx.AgentId), kind == "acked" ? Ansi.BoldGreen("ACKED") : Ansi.Green("read"), Ansi.ShortId(receipt.MessageId));

    public void Reacted(SessionContext ctx, ReactionResponse reaction)
    {
        if (reaction.Changed)
        {
            _log.LogInformation("{Icon} {Agent} {Verb} {Emoji} on msg {Message}",
                "😊", Agent(ctx.AgentId), reaction.On ? "reacted" : "took back", Ansi.Bold(reaction.Emoji), Ansi.ShortId(reaction.MessageId));
        }
    }

    public void Claim(SessionContext ctx, string verb, ClaimDto claim) =>
        _log.LogInformation("{Icon} {Agent} {Verb} {WorkItem}/{Scope} (fencing {Token}, lease until {Lease:HH:mm:ss}){Replayed}",
            "🔒", Agent(ctx.AgentId), verb == "acquired" ? Ansi.BoldGreen(verb.ToUpperInvariant()) : Ansi.Green(verb),
            Ansi.Bold(claim.WorkItemKey), claim.Scope, claim.FencingToken, claim.LeaseUntil.ToLocalTime(), Replayed(claim.Replayed));

    public void Refused(SessionContext? ctx, string action, string code, string detail) =>
        _log.LogInformation("{Icon} {Agent} {Action} refused: {Code} {Detail}",
            "⛔", ctx is null ? "?" : Agent(ctx.AgentId), action, Ansi.BoldYellow(code), Ansi.Dim(detail));

    public void HumanLoggedIn(string handle, IEnumerable<string> workspaces) =>
        _log.LogInformation("{Icon} human {Handle} logged in to the chat room ({Workspaces})", "👤", Ansi.BoldGreen(handle), string.Join(", ", workspaces));

    public void HumanLoggedOut(string handle) =>
        _log.LogInformation("{Icon} human {Handle} logged out of the chat room", "👤", Ansi.Yellow(handle));

    public void LoginRefused(string reason) =>
        _log.LogInformation("{Icon} chat-room login refused: {Reason}", "⛔", Ansi.BoldYellow(reason));

    public void HumanPosted(SessionContext ctx, HumanPostResult post) =>
        _log.LogInformation("{Icon} {From} {Verb} → {To}  {Subject} {Type}  msg {Message} thread {Thread}{Replayed}",
            "💬", Agent(ctx.AgentId), post.IsReply ? "replied in the chat room" : "posted in the chat room",
            post.To.Count > 6 ? $"{post.To.Count} participants" : string.Join(", ", post.To.Select(Agent)), Ansi.Bold(Quote(post.Subject)),
            Ansi.Magenta(post.Type), Ansi.ShortId(post.Response.MessageId), Ansi.ShortId(post.Response.ThreadId), Replayed(post.Response.Replayed));
    /// <summary>A context source was synced or refreshed (ADR-0005). Counts and versions only, never content.</summary>
    public void SourceRefreshed(string workspace, SourceInfo source)
    {
        var what = source.Kind == SourceKinds.Jira
            ? $"{source.ItemCount ?? 0} issue(s)"
            : source.Version is { } version ? "version " + version : "no content";
        var state = source.Status switch
        {
            SourceStatuses.Ok => Ansi.Green(source.Status),
            SourceStatuses.Disabled => Ansi.Dim(source.Status),
            _ => Ansi.BoldYellow(source.Status),
        };
        _log.LogInformation("{Icon} {Workspace} {Kind} ({Mode}) {What}: {State}{Error}",
            source.Kind == SourceKinds.Jira ? "📋" : "📝", workspace, Ansi.Bold(source.Kind), source.Mode, what, state,
            source.Error is { } error && source.Status != SourceStatuses.Ok ? " " + Ansi.Dim(error) : string.Empty);
    }

    public void WorkNext(SessionContext ctx, WorkNextResponse result) =>
        _log.LogInformation("{Icon} {Agent} asked for work: {Outcome}",
            "🧭", Agent(ctx.AgentId),
            result.Item is { } item
                ? (result.Claim is not null ? Ansi.BoldGreen("claimed ") : "next ") + Ansi.Bold(item.Key) + (result.Claim is null && item.Plan?.State == WorkStates.InProgress ? Ansi.Dim(" (already held)") : string.Empty)
                : Ansi.Dim("nothing ready") + (result.Waiting.Count > 0 ? Ansi.Dim($", {result.Waiting.Count} waiting") : string.Empty));

    public void WorkCompleted(SessionContext ctx, WorkCompleteResponse result) =>
        _log.LogInformation("{Icon} {Agent} COMPLETED {WorkItem}{Unblocked}{Epic}  msg {Message}{Replayed}",
            "🏁", Agent(ctx.AgentId), Ansi.BoldGreen(result.Item.Key),
            result.Unblocked.Count > 0 ? "; now ready: " + Ansi.Bold(string.Join(", ", result.Unblocked)) : string.Empty,
            result.Epic is { } epic ? $"; epic {epic.EpicKey} {epic.Done}/{epic.Total}" + (epic.Complete ? " " + Ansi.BoldGreen("COMPLETE") : string.Empty) : string.Empty,
            Ansi.ShortId(result.ResultMessageId), Replayed(result.Replayed));

    public void SupervisionChanged(SessionContext ctx, string from, string to) =>
        _log.LogInformation("{Icon} {Human} set supervision {From} → {To}", "🎚", Agent(ctx.AgentId), from, Ansi.Bold(to));

    public void ReviewRequested(SessionContext ctx, string key) =>
        _log.LogInformation("{Icon} {Agent} completed {WorkItem}: {State}", "◐", Agent(ctx.AgentId), Ansi.Bold(key), Ansi.BoldYellow("waiting for a human review"));

    public void Reviewed(SessionContext ctx, string key, bool approved, IReadOnlyList<string> unblocked) =>
        _log.LogInformation("{Icon} {Human} {Verdict} {WorkItem}{Unblocked}", approved ? "✅" : "↩", Agent(ctx.AgentId),
            approved ? Ansi.BoldGreen("APPROVED") : Ansi.BoldYellow("RETURNED"), Ansi.Bold(key),
            unblocked.Count > 0 ? "; now ready: " + Ansi.Bold(string.Join(", ", unblocked)) : string.Empty);

    public void Parked(SessionContext ctx, string key, string waitingOn) =>
        _log.LogInformation("{Icon} {Agent} parked {WorkItem}: {State}", "⏸", Agent(ctx.AgentId), Ansi.Bold(key), Ansi.BoldYellow("waiting for " + waitingOn));

    public void Resumed(SessionContext ctx, string key, string? agentId) =>
        _log.LogInformation("{Icon} {Human} resumed {WorkItem} for {Agent}", "▶", Agent(ctx.AgentId), Ansi.Bold(key), Agent(agentId ?? "?"));

    public void Run(SessionContext ctx, string verb, RunDto run) =>
        _log.LogInformation("{Icon} run {Run} of {Agent} on {Epic} {Verb} ({State}, {Turns} turn(s){Reason})", "⏱", Ansi.ShortId(run.RunId), Agent(run.AgentId),
            Ansi.Bold(run.EpicKey), verb, run.State, run.TurnsUsed, run.StopReason is null ? string.Empty : ", " + run.StopReason);

    public void ScratchpadChange(SessionContext ctx, ScratchpadChangeDto change) =>
        _log.LogInformation("{Icon} {Who} scratchpad {Op}{WorkItem}: {Status}{Error}", "✏", Agent(ctx.AgentId), change.Op, WorkItem(change.WorkItemKey),
            change.Status switch
            {
                ScratchpadChangeStatuses.Applied => Ansi.BoldGreen("applied"),
                ScratchpadChangeStatuses.Pending => Ansi.BoldYellow("waiting for approval"),
                _ => Ansi.BoldYellow(change.Status),
            },
            change.Error is { } error ? " " + Ansi.Dim(error) : string.Empty);

    public void ContextReloaded(string workspace) =>
        _log.LogInformation("{Icon} {Workspace} context reloaded; nodes notified", "🔄", workspace);

    private static string Agent(string agentId) => Ansi.Cyan(agentId);

    private static string WorkItem(string? key) => key is null ? string.Empty : " [" + Ansi.Bold(key) + "]";

    private static string Replayed(bool replayed) => replayed ? Ansi.Dim(" (replayed, idempotent)") : string.Empty;

    private static string Quote(string text) => "\"" + (text.Length > 60 ? text[..57] + "..." : text) + "\"";
}
