using System.Globalization;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// "What is new for me?" across every thread the caller's runtime agent takes part in (see
/// <see cref="CatchUpResponse"/>). Messages are windowed by message ordinal, which is gap-free like the event feed
/// (assigned under the append lock), so nothing committed later can slip behind the cursor. Receipts on the
/// caller's own messages are windowed by time. Read-only; never marks anything read.
/// </summary>
public sealed class CatchUpService(HubDbContext db, MessagingService messaging, SupervisionService supervision, TimeProvider clock)
{
    public const int MaxMessages = 20;

    public async Task<CatchUpResponse> CatchUpAsync(SessionContext ctx, string? since, CancellationToken ct)
    {
        var asOf = clock.GetUtcNow();
        var (fromOrdinal, sinceTime) = since is null
            ? await SessionStartAsync(ctx, ct)
            : Parse(since);

        var myThreads = db.ThreadParticipants.Where(p => p.RuntimeAgentId == ctx.AgentPk).Select(p => p.ThreadId);
        var newQuery = db.Messages.AsNoTracking()
            .Where(m => m.WorkspaceId == ctx.WorkspaceId && m.Ordinal > fromOrdinal && m.SenderAgentId != ctx.AgentPk && myThreads.Contains(m.ThreadId));

        var all = await newQuery
            .OrderBy(m => m.Ordinal)
            .Select(m => new { m.Id, m.Ordinal, m.ThreadId, m.SenderAgentId, m.CreatedAt })
            .ToListAsync(ct);

        // The cursor covers everything up to the newest message visible now, including the caller's own.
        var maxOrdinal = await db.Messages.Where(m => m.WorkspaceId == ctx.WorkspaceId).MaxAsync(m => (long?)m.Ordinal, ct) ?? fromOrdinal;

        var newest = all.Count > MaxMessages ? all.Skip(all.Count - MaxMessages).ToList() : all;
        var messages = await messaging.LoadMessagesAsync(ctx, newest.Select(m => m.Id).ToList(), ct);

        var threadIds = all.Select(m => m.ThreadId).Distinct().ToList();
        var threads = await db.Threads.AsNoTracking().Where(t => threadIds.Contains(t.Id))
            .ToDictionaryAsync(t => t.Id, t => new { t.Subject, t.WorkItemKey, t.CreatedAt }, ct);
        var senderIds = all.Select(m => m.SenderAgentId).Distinct().ToList();
        var names = await db.RuntimeAgents.AsNoTracking().Where(a => senderIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.AgentId, ct);
        var activity = all.GroupBy(m => m.ThreadId)
            .Select(g =>
            {
                var last = g.MaxBy(m => m.Ordinal)!;
                var thread = threads[g.Key];
                return new ThreadActivity(g.Key, thread.Subject, thread.WorkItemKey, g.Count(), last.CreatedAt, names[last.SenderAgentId], thread.CreatedAt > sinceTime);
            })
            .OrderBy(t => t.LastMessageAt)
            .ToList();

        var receipts = await ReceiptsAsync(ctx, sinceTime, ct);

        var unread = await db.MessageRecipients.CountAsync(r => r.RecipientAgentId == ctx.AgentPk && r.ReadAt == null, ct);
        var loops = await messaging.OpenLoopsAsync(ctx, ct);

        return new CatchUpResponse(
            Format(maxOrdinal, asOf),
            sinceTime,
            asOf,
            unread,
            messages,
            all.Count - newest.Count,
            activity,
            receipts,
            loops,
            await supervision.LevelAsync(ctx.WorkspaceId, ctx.WorkspaceSlug, ct));
    }

    private async Task<List<ReceiptUpdate>> ReceiptsAsync(SessionContext ctx, DateTimeOffset sinceTime, CancellationToken ct)
    {
        var rows = await db.MessageRecipients.AsNoTracking()
            .Where(r => (r.ReadAt > sinceTime || r.AckedAt > sinceTime)
                && db.Messages.Any(m => m.Id == r.MessageId && m.SenderAgentId == ctx.AgentPk))
            .Select(r => new
            {
                r.MessageId,
                r.RecipientAgentId,
                r.ReadAt,
                r.AckedAt,
                ThreadId = db.Messages.Where(m => m.Id == r.MessageId).Select(m => m.ThreadId).First(),
            })
            .ToListAsync(ct);
        // A thumbs_up on your message (a human's included) arrives with the receipts; other reactions are for humans only.
        var thumbs = await db.MessageReactions.AsNoTracking()
            .Where(r => r.Emoji == Reactions.ThumbsUp && r.CreatedAt > sinceTime
                && db.Messages.Any(m => m.Id == r.MessageId && m.SenderAgentId == ctx.AgentPk))
            .Select(r => new
            {
                r.MessageId,
                r.AgentPk,
                r.CreatedAt,
                ThreadId = db.Messages.Where(m => m.Id == r.MessageId).Select(m => m.ThreadId).First(),
            })
            .ToListAsync(ct);
        if (rows.Count == 0 && thumbs.Count == 0)
        {
            return [];
        }

        var threadIds = rows.Select(r => r.ThreadId).Concat(thumbs.Select(t => t.ThreadId)).Distinct().ToList();
        var subjects = await db.Threads.AsNoTracking().Where(t => threadIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Subject, ct);
        var agentIds = rows.Select(r => r.RecipientAgentId).Concat(thumbs.Select(t => t.AgentPk)).Distinct().ToList();
        var names = await db.RuntimeAgents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.AgentId, ct);

        var updates = new List<ReceiptUpdate>();
        foreach (var r in rows)
        {
            if (r.ReadAt is { } read && read > sinceTime)
            {
                updates.Add(new ReceiptUpdate(r.MessageId, r.ThreadId, subjects[r.ThreadId], names[r.RecipientAgentId], "read", read));
            }

            if (r.AckedAt is { } acked && acked > sinceTime)
            {
                updates.Add(new ReceiptUpdate(r.MessageId, r.ThreadId, subjects[r.ThreadId], names[r.RecipientAgentId], "acked", acked));
            }
        }

        updates.AddRange(thumbs.Select(t => new ReceiptUpdate(t.MessageId, t.ThreadId, subjects[t.ThreadId], names[t.AgentPk], Reactions.ThumbsUp, t.CreatedAt)));
        return updates.OrderBy(u => u.At).ToList();
    }

    /// <summary>Default window: from the start of the calling session.</summary>
    private async Task<(long Ordinal, DateTimeOffset Time)> SessionStartAsync(SessionContext ctx, CancellationToken ct)
    {
        var started = await db.AgentSessions.Where(s => s.Id == ctx.SessionId).Select(s => s.StartedAt).SingleAsync(ct);
        var ordinal = await db.Messages.Where(m => m.WorkspaceId == ctx.WorkspaceId && m.CreatedAt < started).MaxAsync(m => (long?)m.Ordinal, ct) ?? 0;
        return (ordinal, started);
    }

    private static string Format(long ordinal, DateTimeOffset time) =>
        $"o{ordinal.ToString(CultureInfo.InvariantCulture)}.t{time.UtcTicks.ToString(CultureInfo.InvariantCulture)}";

    private static (long Ordinal, DateTimeOffset Time) Parse(string cursor)
    {
        var parts = cursor.Split('.');
        if (parts.Length == 2 && parts[0].StartsWith('o') && parts[1].StartsWith('t')
            && long.TryParse(parts[0][1..], NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal)
            && long.TryParse(parts[1][1..], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
            && ticks >= DateTimeOffset.MinValue.UtcTicks && ticks <= DateTimeOffset.MaxValue.UtcTicks)
        {
            return (ordinal, new DateTimeOffset(ticks, TimeSpan.Zero));
        }

        throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
            "Malformed 'since' cursor: pass the cursor returned by the previous message_catch_up call, or omit it to start from the beginning of your session.");
    }
}
