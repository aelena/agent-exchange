using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Durable messaging (PROTOCOL §2.2): send, reply, inbox, thread, read and ack. The actor is always the
/// resolved <see cref="SessionContext"/>; request bodies never name the sender. Fetching never changes receipts.
/// </summary>
public sealed class MessagingService(
    HubDbContext db,
    CommandRunner runner,
    IdempotencyStore idempotency,
    EventStore events,
    AuditLog audit,
    TimeProvider clock)
{
    public const int DefaultInboxPageSize = 20;
    public const int DefaultThreadPageSize = 50;

    /// <summary>Longest decision text kept in the decision log; the full message stays in its thread.</summary>
    public const int MaxDecisionChars = 4000;

    public async Task<SendMessageResponse> SendAsync(SessionContext ctx, SendMessageRequest? request, string? idempotencyKey, CancellationToken ct,
        Func<Guid, CancellationToken, Task>? onAppended = null)
    {
        var key = CommandValidation.RequireIdempotencyKey(idempotencyKey);
        if (request is null)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body is required.");
        }

        var type = CommandValidation.ValidateType(request.Type);
        var body = CommandValidation.ValidateBody(request.Body);
        var to = CommandValidation.NormalizeRecipients(request.To);
        var subject = request.ThreadId is null ? CommandValidation.ValidateSubject(request.Subject) : null;
        var hash = RequestHash.Compute(IdempotencyStore.SendOperation, new { workspace = ctx.WorkspaceSlug, request });

        return await runner.RunAsync(async token =>
        {
            var replay = await idempotency.FindAsync<SendMessageResponse>(ctx.AgentPk, IdempotencyStore.SendOperation, key, hash, token);
            if (replay is not null)
            {
                return replay with { Replayed = true };
            }

            var recipients = await ResolveRecipientsAsync(ctx, to, token);
            var workItemKey = request.WorkItemKey;
            if (workItemKey is not null && !await db.WorkItems.AnyAsync(w => w.WorkspaceId == ctx.WorkspaceId && w.Key == workItemKey, token))
            {
                throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed, $"Unknown work item '{workItemKey}'.");
            }

            var now = clock.GetDbNow();
            MessageThread thread;
            if (request.ThreadId is { } threadId)
            {
                thread = await db.Threads.SingleOrDefaultAsync(t => t.Id == threadId && t.WorkspaceId == ctx.WorkspaceId, token)
                    ?? throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed, $"Unknown thread '{threadId}'.");
                await RequireParticipantAsync(ctx, thread.Id, "message.send", token);
                workItemKey ??= thread.WorkItemKey;
            }
            else
            {
                thread = new MessageThread
                {
                    Id = Guid.CreateVersion7(),
                    WorkspaceId = ctx.WorkspaceId,
                    Subject = subject!,
                    WorkItemKey = workItemKey,
                    CreatedByAgentId = ctx.AgentPk,
                    CreatedAt = now,
                    LastMessageAt = now,
                };
                db.Threads.Add(thread);
            }

            var message = await AppendMessageAsync(ctx, thread, body, type, workItemKey, null, recipients, now, token);
            db.AuditEvents.Add(audit.Create("message.send", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId,
                detail: $"message={message.Id} thread={thread.Id} recipients={recipients.Count}"));

            if (onAppended is not null)
            {
                // Same transaction as the message: a failure here rolls the message back; a replay never gets here.
                await onAppended(message.Id, token);
            }

            var response = new SendMessageResponse(message.Id, thread.Id, message.CreatedAt, Replayed: false);
            idempotency.Record(ctx.AgentPk, IdempotencyStore.SendOperation, key, hash, response);
            return response;
        }, ct);
    }

    public async Task<SendMessageResponse> ReplyAsync(SessionContext ctx, Guid threadId, ReplyRequest? request, string? idempotencyKey, CancellationToken ct,
        Func<Guid, CancellationToken, Task>? onAppended = null)
    {
        var key = CommandValidation.RequireIdempotencyKey(idempotencyKey);
        if (request is null)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Request body is required.");
        }

        var explicitType = request.Type is null ? null : CommandValidation.ValidateType(request.Type);
        var body = CommandValidation.ValidateBody(request.Body);
        var explicitTo = request.To is null ? null : CommandValidation.NormalizeRecipients(request.To);
        var hash = RequestHash.Compute(IdempotencyStore.ReplyOperation, new { workspace = ctx.WorkspaceSlug, threadId, request });

        return await runner.RunAsync(async token =>
        {
            var replay = await idempotency.FindAsync<SendMessageResponse>(ctx.AgentPk, IdempotencyStore.ReplyOperation, key, hash, token);
            if (replay is not null)
            {
                return replay with { Replayed = true };
            }

            var thread = await db.Threads.SingleOrDefaultAsync(t => t.Id == threadId && t.WorkspaceId == ctx.WorkspaceId, token)
                ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Thread '{threadId}' not found.");
            await RequireParticipantAsync(ctx, thread.Id, "message.reply", token);

            var parent = await db.Messages.AsNoTracking().Include(m => m.Recipients)
                .SingleOrDefaultAsync(m => m.Id == request.ParentMessageId && m.ThreadId == thread.Id, token)
                ?? throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                    $"Parent message '{request.ParentMessageId}' is not in thread '{threadId}'.");

            IReadOnlyList<Guid> recipients;
            if (explicitTo is not null)
            {
                recipients = await ResolveRecipientsAsync(ctx, explicitTo, token);
            }
            else
            {
                // Default audience: the parent's sender and its other recipients, minus the replier.
                recipients = new[] { parent.SenderAgentId }
                    .Concat(parent.Recipients.OrderBy(r => r.RecipientAgentId).Select(r => r.RecipientAgentId))
                    .Where(id => id != ctx.AgentPk)
                    .Distinct()
                    .ToList();
                if (recipients.Count == 0)
                {
                    throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                        "The reply has no default recipients; pass 'to'.");
                }
            }

            // A reply to a question or proposal is an answer unless the replier says otherwise.
            var type = explicitType ?? (parent.Type is MessageTypes.Question or MessageTypes.Proposal ? MessageTypes.Answer : MessageTypes.Information);
            var now = clock.GetDbNow();
            var message = await AppendMessageAsync(ctx, thread, body, type, parent.WorkItemKey, parent.Id, recipients, now, token);
            db.AuditEvents.Add(audit.Create("message.reply", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId,
                detail: $"message={message.Id} thread={thread.Id} parent={parent.Id} recipients={recipients.Count}"));

            if (onAppended is not null)
            {
                // Same transaction as the message: a failure here rolls the message back; a replay never gets here.
                await onAppended(message.Id, token);
            }

            var response = new SendMessageResponse(message.Id, thread.Id, message.CreatedAt, Replayed: false);
            idempotency.Record(ctx.AgentPk, IdempotencyStore.ReplyOperation, key, hash, response);
            return response;
        }, ct);
    }

    /// <summary>
    /// Unanswered questions, proposals and action requests involving the caller's runtime agent (oldest first, at
    /// most 50 each way). A loop closes when a recipient replies to that message. Read-only.
    /// </summary>
    public async Task<OpenLoopsResponse> OpenLoopsAsync(SessionContext ctx, CancellationToken ct)
    {
        const int max = 50;
        var expecting = MessageTypes.ExpectingReply.ToList();
        var me = ctx.AgentPk;

        var awaitingMe = await db.Messages.AsNoTracking()
            .Where(m => m.WorkspaceId == ctx.WorkspaceId && expecting.Contains(m.Type) && m.SenderAgentId != me
                && m.Recipients.Any(r => r.RecipientAgentId == me)
                && !db.Messages.Any(x => x.InReplyToId == m.Id && x.SenderAgentId == me))
            .OrderBy(m => m.Ordinal).Take(max).Select(m => m.Id).ToListAsync(ct);

        var awaitingThem = await db.Messages.AsNoTracking()
            .Where(m => m.WorkspaceId == ctx.WorkspaceId && expecting.Contains(m.Type) && m.SenderAgentId == me
                && !db.Messages.Any(x => x.InReplyToId == m.Id && x.SenderAgentId != me))
            .OrderBy(m => m.Ordinal).Take(max).Select(m => m.Id).ToListAsync(ct);

        var ids = awaitingMe.Concat(awaitingThem).ToList();
        var rows = await db.Messages.AsNoTracking()
            .Where(m => ids.Contains(m.Id))
            .Select(m => new
            {
                m.Id, m.ThreadId, m.Type, m.SenderAgentId, m.WorkItemKey, m.CreatedAt, m.Ordinal,
                Subject = db.Threads.Where(t => t.Id == m.ThreadId).Select(t => t.Subject).First(),
                To = m.Recipients.Select(r => r.RecipientAgentId).ToList(),
            })
            .ToListAsync(ct);
        var agentIds = rows.SelectMany(r => r.To.Append(r.SenderAgentId)).Distinct().ToList();
        var names = await db.RuntimeAgents.AsNoTracking().Where(a => agentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.AgentId, ct);

        List<OpenLoop> Map(IEnumerable<Guid> which) => rows
            .Where(r => which.Contains(r.Id))
            .OrderBy(r => r.Ordinal)
            .Select(r => new OpenLoop(r.Id, r.ThreadId, r.Subject, r.Type, names[r.SenderAgentId],
                r.To.Select(id => names[id]).Order(StringComparer.Ordinal).ToList(), r.WorkItemKey, r.CreatedAt))
            .ToList();

        return new OpenLoopsResponse(Map(awaitingMe), Map(awaitingThem));
    }

    /// <summary>Messages addressed to the session's runtime agent, oldest first. Read-only.</summary>
    public async Task<InboxPage> InboxAsync(SessionContext ctx, bool unread, bool unacked, string? after, int? limit, CancellationToken ct)
    {
        var from = MessageCursor.ParseAfter(after);
        var size = CommandValidation.PageSize(limit, DefaultInboxPageSize);

        var query = db.MessageRecipients.AsNoTracking().Where(r => r.RecipientAgentId == ctx.AgentPk && r.Ordinal > from);
        if (unread)
        {
            query = query.Where(r => r.ReadAt == null);
        }

        if (unacked)
        {
            query = query.Where(r => r.AckedAt == null);
        }

        var page = await query.OrderBy(r => r.Ordinal).Take(size + 1)
            .Select(r => new { r.MessageId, r.Ordinal })
            .ToListAsync(ct);
        var hasMore = page.Count > size;
        var shown = page.Take(size).ToList();

        var messages = await LoadMessagesAsync(ctx, shown.Select(p => p.MessageId).ToList(), ct);
        return new InboxPage(messages, hasMore ? MessageCursor.Encode(shown[^1].Ordinal) : null);
    }

    /// <summary>A thread's messages, oldest first, for participants only. Read-only.</summary>
    public async Task<ThreadPage> ThreadAsync(SessionContext ctx, Guid threadId, string? after, int? limit, CancellationToken ct)
    {
        var from = MessageCursor.ParseAfter(after);
        var size = CommandValidation.PageSize(limit, DefaultThreadPageSize);

        var thread = await db.Threads.AsNoTracking().SingleOrDefaultAsync(t => t.Id == threadId && t.WorkspaceId == ctx.WorkspaceId, ct)
            ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Thread '{threadId}' not found.");
        await RequireParticipantAsync(ctx, thread.Id, "thread.read", ct);

        var page = await db.Messages.AsNoTracking()
            .Where(m => m.ThreadId == thread.Id && m.Ordinal > from)
            .OrderBy(m => m.Ordinal)
            .Take(size + 1)
            .Select(m => new { m.Id, m.Ordinal })
            .ToListAsync(ct);
        var hasMore = page.Count > size;
        var shown = page.Take(size).ToList();

        var messages = await LoadMessagesAsync(ctx, shown.Select(p => p.Id).ToList(), ct);
        return new ThreadPage(thread.Id, thread.Subject, thread.WorkItemKey, messages, hasMore ? MessageCursor.Encode(shown[^1].Ordinal) : null);
    }

    /// <summary>Set the read receipt (first timestamp kept). Does not ack.</summary>
    public Task<ReceiptResponse> MarkReadAsync(SessionContext ctx, Guid messageId, CancellationToken ct) =>
        ReceiptAsync(ctx, messageId, ack: false, ct);

    /// <summary>Set the ack receipt (first timestamp kept). Does not imply read and is not a claim.</summary>
    public Task<ReceiptResponse> AckAsync(SessionContext ctx, Guid messageId, CancellationToken ct) =>
        ReceiptAsync(ctx, messageId, ack: true, ct);

    private async Task<ReceiptResponse> ReceiptAsync(SessionContext ctx, Guid messageId, bool ack, CancellationToken ct)
    {
        var action = ack ? "message.ack" : "message.read";
        return await runner.RunAsync(async token =>
        {
            var message = await db.Messages.AsNoTracking()
                .Where(m => m.Id == messageId && m.WorkspaceId == ctx.WorkspaceId)
                .Select(m => new { m.Id, m.SenderAgentId })
                .SingleOrDefaultAsync(token)
                ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Message '{messageId}' not found.");

            var receipt = await db.MessageRecipients.SingleOrDefaultAsync(r => r.MessageId == message.Id && r.RecipientAgentId == ctx.AgentPk, token);
            if (receipt is null)
            {
                await audit.WriteAsync(action, AuditOutcomes.Denied, nodeId: ctx.NodeId, sessionId: ctx.SessionId, agentId: ctx.AgentPk,
                    workspaceId: ctx.WorkspaceId, detail: $"not a recipient of message {message.Id}", ct: token);
                throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.NotRecipient, "Only a recipient can mark a message read or acked.");
            }

            var now = clock.GetDbNow();
            var changed = false;
            if (ack && receipt.AckedAt is null)
            {
                receipt.AckedAt = now;
                changed = true;
            }
            else if (!ack && receipt.ReadAt is null)
            {
                receipt.ReadAt = now;
                changed = true;
            }

            if (changed)
            {
                await events.AppendAsync(db, ctx.WorkspaceId, ack ? EventTypes.MessageAcked : EventTypes.MessageRead,
                    targetAgentId: message.SenderAgentId, refId: message.Id, ct: token);
                db.AuditEvents.Add(audit.Create(action, AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                    agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"message={message.Id}"));
            }

            return new ReceiptResponse(message.Id, ctx.AgentId, receipt.ReadAt, receipt.AckedAt);
        }, ct);
    }

    /// <summary>
    /// Insert the message, its recipients and missing participants, update the thread, and append one
    /// <c>message.delivered</c> event per recipient. Must run under the append lock (ordinal + events).
    /// </summary>
    private async Task<Message> AppendMessageAsync(
        SessionContext ctx,
        MessageThread thread,
        string body,
        string type,
        string? workItemKey,
        Guid? inReplyToId,
        IReadOnlyList<Guid> recipients,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var ordinal = await db.Database
            .SqlQueryRaw<long>($"SELECT nextval('{HubDbContext.MessageOrdinalSequence}') AS \"Value\"")
            .SingleAsync(ct);

        var message = new Message
        {
            Id = Guid.CreateVersion7(),
            Ordinal = ordinal,
            WorkspaceId = ctx.WorkspaceId,
            ThreadId = thread.Id,
            Body = body,
            Type = type,
            SenderAgentId = ctx.AgentPk,
            SenderSessionId = ctx.SessionId,
            SenderNodeId = ctx.NodeId,
            WorkItemKey = workItemKey,
            InReplyToId = inReplyToId,
            CreatedAt = now,
            Recipients = recipients.Select(r => new MessageRecipient { RecipientAgentId = r, Ordinal = ordinal }).ToList(),
        };
        db.Messages.Add(message);

        thread.LastMessageAt = now;
        thread.MessageCount++;

        var existing = await db.ThreadParticipants.Where(p => p.ThreadId == thread.Id).Select(p => p.RuntimeAgentId).ToListAsync(ct);
        foreach (var agent in recipients.Prepend(ctx.AgentPk).Distinct().Where(a => !existing.Contains(a)))
        {
            db.ThreadParticipants.Add(new ThreadParticipant { ThreadId = thread.Id, RuntimeAgentId = agent, JoinedAt = now });
        }

        foreach (var recipient in recipients)
        {
            await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.MessageDelivered,
                targetAgentId: recipient, workItemKey: workItemKey, refId: message.Id, ct: ct);
        }

        if (type == MessageTypes.Decision)
        {
            await RecordDecisionAsync(ctx, thread, message, recipients, existing, now, ct);
        }

        return message;
    }

    /// <summary>
    /// Every <c>decision</c> message goes into the decision log (ADR-0007), in the same transaction, with the other
    /// participants of the thread (humans included) as <see cref="Decision.With"/>.
    /// </summary>
    private async Task RecordDecisionAsync(
        SessionContext ctx, MessageThread thread, Message message, IReadOnlyList<Guid> recipients, List<Guid> participants, DateTimeOffset now, CancellationToken ct)
    {
        var others = participants.Concat(recipients).Where(a => a != ctx.AgentPk).Distinct().ToList();
        var with = await db.RuntimeAgents.AsNoTracking()
            .Where(a => others.Contains(a.Id) && a.Kind != ParticipantKinds.System)
            .OrderBy(a => a.AgentId)
            .Select(a => a.AgentId)
            .ToListAsync(ct);
        var decision = new Decision
        {
            Id = Guid.CreateVersion7(),
            WorkspaceId = ctx.WorkspaceId,
            WorkItemKey = message.WorkItemKey ?? thread.WorkItemKey,
            ThreadId = thread.Id,
            MessageId = message.Id,
            Subject = thread.Subject.Length <= 500 ? thread.Subject : thread.Subject[..500],
            Text = message.Body.Length <= MaxDecisionChars ? message.Body : message.Body[..(MaxDecisionChars - 1)] + "…",
            DecidedByAgentId = ctx.AgentId,
            With = [.. with],
            CreatedAt = now,
        };
        db.Decisions.Add(decision);
        await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.DecisionRecorded, workItemKey: decision.WorkItemKey, refId: decision.Id, ct: ct);
    }

    /// <summary>
    /// Map runtime agent ids to primary keys in the caller's workspace; unknown ids → 422.
    /// <see cref="Recipients.All"/> expands to every runtime agent in the workspace except the sender (humans
    /// included); explicit ids next to it are merged. An expansion that leaves nobody → 422.
    /// </summary>
    private async Task<IReadOnlyList<Guid>> ResolveRecipientsAsync(SessionContext ctx, IReadOnlyList<string> agentIds, CancellationToken ct)
    {
        var explicitIds = agentIds.Where(id => !string.Equals(id, Recipients.All, StringComparison.OrdinalIgnoreCase)).ToList();
        var known = await db.RuntimeAgents.AsNoTracking()
            .Where(a => a.WorkspaceId == ctx.WorkspaceId && explicitIds.Contains(a.AgentId))
            .ToDictionaryAsync(a => a.AgentId, a => a.Id, StringComparer.Ordinal, ct);
        var unknown = explicitIds.Where(id => !known.ContainsKey(id)).ToList();
        if (unknown.Count > 0)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                $"Unknown recipient(s) in workspace '{ctx.WorkspaceSlug}': {string.Join(", ", unknown)}.");
        }

        if (explicitIds.Count == agentIds.Count)
        {
            return explicitIds.Select(id => known[id]).ToList();
        }

        var everyone = await db.RuntimeAgents.AsNoTracking()
            .Where(a => a.WorkspaceId == ctx.WorkspaceId && a.Id != ctx.AgentPk && a.Kind != ParticipantKinds.System)
            .OrderBy(a => a.AgentId)
            .Select(a => a.Id)
            .ToListAsync(ct);
        var result = explicitIds.Select(id => known[id]).Concat(everyone).Distinct().ToList();
        if (result.Count == 0)
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                $"'{Recipients.All}' matched nobody: the sender is the only agent in workspace '{ctx.WorkspaceSlug}'.");
        }

        return result;
    }

    private async Task RequireParticipantAsync(SessionContext ctx, Guid threadId, string action, CancellationToken ct)
    {
        // Humans have oversight of their workspace (ADR-0004): they may read and post in any of its threads.
        if (ctx.Oversight)
        {
            return;
        }

        if (!await db.ThreadParticipants.AnyAsync(p => p.ThreadId == threadId && p.RuntimeAgentId == ctx.AgentPk, ct))
        {
            await audit.WriteAsync(action, AuditOutcomes.Denied, nodeId: ctx.NodeId, sessionId: ctx.SessionId, agentId: ctx.AgentPk,
                workspaceId: ctx.WorkspaceId, detail: $"not a participant of thread {threadId}", ct: ct);
            throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.NotParticipant, "Only thread participants can access this thread.");
        }
    }

    /// <summary>
    /// Build DTOs (with all receipts) for the given message ids, preserving their order. <c>fromKind</c> is
    /// <c>human</c> when the sender's runtime agent is a human participant.
    /// </summary>
    public async Task<IReadOnlyList<MessageDto>> LoadMessagesAsync(SessionContext ctx, List<Guid> ids, CancellationToken ct)
    {
        if (ids.Count == 0)
        {
            return [];
        }

        var messages = await db.Messages.AsNoTracking().Include(m => m.Recipients)
            .Where(m => ids.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, ct);
        var threadIds = messages.Values.Select(m => m.ThreadId).Distinct().ToList();
        var subjects = await db.Threads.AsNoTracking().Where(t => threadIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Subject, ct);
        // Agents see only thumbs_up; heart, pin, smile and frown are for humans (ctx.Oversight).
        var reactions = await db.MessageReactions.AsNoTracking()
            .Where(r => ids.Contains(r.MessageId) && (ctx.Oversight || r.Emoji == Reactions.ThumbsUp))
            .OrderBy(r => r.CreatedAt)
            .ToListAsync(ct);
        var reactionsOf = reactions.ToLookup(r => r.MessageId);
        var attachments = await db.MessageAttachments.AsNoTracking()
            .Where(a => a.MessageId != null && ids.Contains(a.MessageId.Value))
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new { MessageId = a.MessageId!.Value, a.Id, a.ContentType, a.Size, a.FileName })
            .ToListAsync(ct);
        var attachmentsOf = attachments.ToLookup(a => a.MessageId, a => new AttachmentDto(a.Id, a.ContentType, a.Size, a.FileName));
        var agentPks = messages.Values.SelectMany(m => m.Recipients.Select(r => r.RecipientAgentId).Append(m.SenderAgentId))
            .Concat(reactions.Select(r => r.AgentPk)).Distinct().ToList();
        var agents = await db.RuntimeAgents.AsNoTracking().Where(a => agentPks.Contains(a.Id))
            .Select(a => new { a.Id, a.AgentId, a.Kind })
            .ToDictionaryAsync(a => a.Id, ct);
        var names = agents.ToDictionary(a => a.Key, a => a.Value.AgentId);

        return ids.Select(id =>
        {
            var m = messages[id];
            var receipts = m.Recipients
                .Select(r => new ReceiptDto(names[r.RecipientAgentId], r.ReadAt, r.AckedAt))
                .OrderBy(r => r.AgentId, StringComparer.Ordinal)
                .ToList();
            return new MessageDto(
                m.Id,
                m.ThreadId,
                ctx.WorkspaceSlug,
                subjects[m.ThreadId],
                m.Body,
                m.Type,
                names[m.SenderAgentId],
                m.SenderSessionId,
                m.SenderNodeId,
                receipts.Select(r => r.AgentId).ToList(),
                m.WorkItemKey,
                m.InReplyToId,
                m.CreatedAt,
                receipts,
                agents[m.SenderAgentId].Kind is ParticipantKinds.Human or ParticipantKinds.System ? agents[m.SenderAgentId].Kind : ParticipantKinds.Agent,
                reactionsOf[m.Id].Select(r => new ReactionDto(r.Emoji, names[r.AgentPk], r.CreatedAt)).ToList(),
                attachmentsOf.Contains(m.Id) ? attachmentsOf[m.Id].ToList() : null);
        }).ToList();
    }
}
