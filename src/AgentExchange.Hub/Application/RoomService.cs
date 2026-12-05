using System.Text.RegularExpressions;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>A human's post after mention parsing: what was sent and to whom.</summary>
public sealed record HumanPostResult(SendMessageResponse Response, IReadOnlyList<string> To, string Type, string Subject, bool IsReply);

/// <summary>
/// The chat room (ADR-0004): the oversight read model of a workspace (every message, every thread) and a
/// human's posts, which go through <see cref="MessagingService"/> like any agent's message.
/// </summary>
public sealed partial class RoomService(HubDbContext db, MessagingService messaging, AttachmentService attachments, TimeProvider clock)
{
    public const int DefaultRoomPageSize = 50;
    public const int MaxSubjectLength = 80;

    /// <summary>
    /// A page of the workspace log, oldest first within the page. No cursor: the newest <paramref name="limit"/>
    /// messages. <paramref name="before"/>: the newest messages older than that cursor (scroll back).
    /// <paramref name="after"/>: the oldest messages newer than that cursor (catch up). <c>nextCursor</c> is
    /// the cursor to pass as <c>after</c> to get what comes next (the last message's, or <paramref name="after"/>
    /// echoed when nothing is newer); <c>previousCursor</c> is the cursor for <c>before</c>, null when nothing is older.
    /// </summary>
    public async Task<RoomPage> RoomAsync(SessionContext ctx, string? before, string? after, int? limit, CancellationToken ct)
    {
        if (before is not null && after is not null)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Pass either 'before' or 'after', not both.");
        }

        var size = CommandValidation.PageSize(limit, DefaultRoomPageSize);
        var query = db.Messages.AsNoTracking().Where(m => m.WorkspaceId == ctx.WorkspaceId);
        List<(Guid Id, long Ordinal)> rows;
        if (after is not null)
        {
            var from = MessageCursor.ParseAfter(after);
            rows = (await query.Where(m => m.Ordinal > from).OrderBy(m => m.Ordinal).Take(size)
                .Select(m => new { m.Id, m.Ordinal }).ToListAsync(ct)).Select(r => (r.Id, r.Ordinal)).ToList();
        }
        else
        {
            var to = before is null ? long.MaxValue : ParseBefore(before);
            rows = (await query.Where(m => m.Ordinal < to).OrderByDescending(m => m.Ordinal).Take(size)
                .Select(m => new { m.Id, m.Ordinal }).ToListAsync(ct)).Select(r => (r.Id, r.Ordinal)).Reverse().ToList();
        }

        if (rows.Count == 0)
        {
            return new RoomPage([], after, null);
        }

        var messages = await messaging.LoadMessagesAsync(ctx, rows.Select(r => r.Id).ToList(), ct);
        var ordinals = rows.Select(r => r.Ordinal).ToList();
        var first = ordinals[0];
        var hasOlder = await query.AnyAsync(m => m.Ordinal < first, ct);
        return new RoomPage(messages, MessageCursor.Encode(ordinals[^1]), hasOlder ? MessageCursor.Encode(first) : null);
    }

    /// <summary>The newest <see cref="MaxPinned"/> pinned messages of the workspace (anyone's pin), oldest first.</summary>
    public async Task<RoomPage> PinnedAsync(SessionContext ctx, CancellationToken ct)
    {
        var ids = (await db.Messages.AsNoTracking()
            .Where(m => m.WorkspaceId == ctx.WorkspaceId
                && db.MessageReactions.Any(r => r.MessageId == m.Id && r.Emoji == Reactions.Pin))
            .OrderByDescending(m => m.Ordinal).Take(MaxPinned)
            .Select(m => m.Id).ToListAsync(ct))
            .AsEnumerable().Reverse().ToList();
        return new RoomPage(await messaging.LoadMessagesAsync(ctx, ids, ct), null, null);
    }

    public const int MaxPinned = 200;

    /// <summary>A whole thread for a human (oversight: no participation required), oldest first.</summary>
    public async Task<ThreadPage> ThreadAsync(SessionContext ctx, Guid threadId, string? after, int? limit, CancellationToken ct) =>
        await messaging.ThreadAsync(ctx, threadId, after, limit, ct);

    /// <summary>Runtime agents and humans of the workspace with presence, enrolled nodes and active claims.</summary>
    public async Task<IReadOnlyList<RoomParticipant>> ParticipantsAsync(SessionContext ctx, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var agents = await db.RuntimeAgents.AsNoTracking()
            .Where(a => a.WorkspaceId == ctx.WorkspaceId)
            .OrderBy(a => a.AgentId)
            .Select(a => new
            {
                a.Id,
                a.AgentId,
                a.Kind,
                a.DisplayName,
                a.Roles,
                Online = db.AgentSessions.Any(s => s.RuntimeAgentId == a.Id
                    && (s.Status == SessionStatuses.Active || s.Status == SessionStatuses.Disconnected)
                    && s.EndedAt == null
                    && s.LeaseUntil > now
                    && s.ExpiresAt > now),
                Nodes = db.NodeEnrollments.Where(e => e.RuntimeAgentId == a.Id).OrderBy(e => e.NodeId).Select(e => e.NodeId).ToList(),
            })
            .ToListAsync(ct);

        var claims = (await db.Claims.AsNoTracking()
            .Where(c => c.WorkspaceId == ctx.WorkspaceId && c.State == ClaimStates.Active && c.LeaseUntil > now)
            .OrderBy(c => c.WorkItemKey).ThenBy(c => c.Scope)
            .ToListAsync(ct))
            .ToLookup(c => c.OwnerAgentId);

        return agents
            .Select(a => new RoomParticipant(
                a.AgentId,
                a.Kind is ParticipantKinds.Human or ParticipantKinds.System ? a.Kind : ParticipantKinds.Agent,
                a.DisplayName,
                a.Roles,
                a.Online,
                a.Nodes,
                claims[a.Id].Select(c => ClaimService.ToDto(ctx, c, a.AgentId)).ToList()))
            .ToList();
    }

    /// <summary>
    /// Post as the human. <c>@agent-id</c> (or an unambiguous <c>@name</c> after the '/') mentions become the
    /// recipients and make it an <c>action_request</c>; without mentions it goes to <c>@all</c> as
    /// <c>information</c>. With a parent it is a reply in the parent's thread (mentions → those recipients and
    /// <c>action_request</c>; otherwise the thread's default audience and type).
    /// </summary>
    public async Task<HumanPostResult> PostAsync(SessionContext ctx, HumanPostRequest? request, string? idempotencyKey, CancellationToken ct)
    {
        if (request is null)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body is required.");
        }

        var attachmentIds = AttachmentService.Normalize(request.AttachmentIds);
        var raw = request.Text?.Trim();
        if (string.IsNullOrEmpty(raw) && attachmentIds.Count > 0)
        {
            raw = attachmentIds.Count == 1 ? "(image)" : $"({attachmentIds.Count} images)";
        }

        var text = CommandValidation.ValidateBody(raw);
        var key = string.IsNullOrEmpty(idempotencyKey) ? "ui-" + Guid.NewGuid().ToString("N") : idempotencyKey;
        Func<Guid, CancellationToken, Task>? link = attachmentIds.Count == 0
            ? null
            : (messageId, token) => attachments.LinkAsync(ctx, attachmentIds, messageId, token);
        var mentions = await ResolveMentionsAsync(ctx, text, ct);
        var agentMentions = mentions.Where(m => m != Recipients.All).ToList();

        if (request.ParentMessageId is { } parentId)
        {
            var parent = await db.Messages.AsNoTracking()
                .Where(m => m.Id == parentId && m.WorkspaceId == ctx.WorkspaceId)
                .Select(m => new { m.ThreadId, Subject = db.Threads.Where(t => t.Id == m.ThreadId).Select(t => t.Subject).First() })
                .SingleOrDefaultAsync(ct)
                ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Message '{parentId}' not found.");
            var reply = new ReplyRequest(parentId, text,
                mentions.Count == 0 ? null : mentions,
                agentMentions.Count > 0 ? MessageTypes.ActionRequest : null);
            var replied = await messaging.ReplyAsync(ctx, parent.ThreadId, reply, key, ct, link);
            var dto = (await messaging.LoadMessagesAsync(ctx, [replied.MessageId], ct))[0];
            return new HumanPostResult(replied, dto.To, dto.Type, parent.Subject, IsReply: true);
        }

        var to = mentions.Count == 0 ? [Recipients.All] : mentions;
        var type = agentMentions.Count > 0 ? MessageTypes.ActionRequest : MessageTypes.Information;
        var subject = SubjectOf(text);
        var sent = await messaging.SendAsync(ctx, new SendMessageRequest(to, subject, text, type), key, ct, link);
        var sentDto = (await messaging.LoadMessagesAsync(ctx, [sent.MessageId], ct))[0];
        return new HumanPostResult(sent, sentDto.To, type, subject, IsReply: false);
    }

    /// <summary>First non-empty line, at most <see cref="MaxSubjectLength"/> characters (ellipsis when cut).</summary>
    public static string SubjectOf(string text)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? text.Trim();
        return line.Length <= MaxSubjectLength ? line : line[..(MaxSubjectLength - 1)].TrimEnd() + "…";
    }

    /// <summary>
    /// Mentions in order of appearance, resolved to runtime agent ids of the workspace (or <c>@all</c>). An exact id
    /// wins; otherwise the name after the '/' must match exactly one agent. Unknown or ambiguous → 422. The poster
    /// mentioning themselves is ignored.
    /// </summary>
    public async Task<IReadOnlyList<string>> ResolveMentionsAsync(SessionContext ctx, string text, CancellationToken ct)
    {
        var raw = MentionPattern().Matches(text).Select(m => m.Groups["id"].Value.TrimEnd('.', '-', '_')).Where(m => m.Length > 0).ToList();
        if (raw.Count == 0)
        {
            return [];
        }

        var ids = await db.RuntimeAgents.AsNoTracking().Where(a => a.WorkspaceId == ctx.WorkspaceId).Select(a => a.AgentId).ToListAsync(ct);
        var result = new List<string>();
        var problems = new List<string>();
        foreach (var mention in raw)
        {
            string? resolved;
            if (string.Equals(mention, "all", StringComparison.OrdinalIgnoreCase))
            {
                resolved = Recipients.All;
            }
            else if (ids.Contains(mention, StringComparer.Ordinal))
            {
                resolved = mention;
            }
            else if (!mention.Contains('/', StringComparison.Ordinal))
            {
                var matches = ids.Where(id => id.EndsWith("/" + mention, StringComparison.Ordinal)).ToList();
                resolved = matches.Count == 1 ? matches[0] : null;
                if (matches.Count > 1)
                {
                    problems.Add($"@{mention} is ambiguous ({string.Join(", ", matches)})");
                    continue;
                }
            }
            else
            {
                resolved = null;
            }

            if (resolved is null)
            {
                problems.Add($"@{mention} is not an agent in '{ctx.WorkspaceSlug}'");
            }
            else if (resolved != ctx.AgentId && !result.Contains(resolved, StringComparer.Ordinal))
            {
                result.Add(resolved);
            }
        }

        if (problems.Count > 0)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed, string.Join("; ", problems) + ".");
        }

        return result;
    }

    private static long ParseBefore(string before) =>
        MessageCursor.TryDecode(before, out var ordinal)
            ? ordinal
            : throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Malformed 'before' cursor.");

    /// <summary><c>@id</c> not preceded by a word character or '/' (so e-mail addresses are not mentions).</summary>
    [GeneratedRegex(@"(?<![\w/@])@(?<id>[A-Za-z0-9][A-Za-z0-9._-]*(?:/[A-Za-z0-9][A-Za-z0-9._-]*)?)", RegexOptions.CultureInvariant)]
    private static partial Regex MentionPattern();
}
