using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Domain;
using AgentExchange.Hub.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace AgentExchange.Hub.Application;

/// <summary>
/// Emoji reactions (<see cref="Reactions"/>). Humans react to any message of the workspace with any reaction; agents only
/// with <c>thumbs_up</c>, and only on messages addressed to them. A <c>thumbs_up</c> by a recipient also acks the message.
/// </summary>
public sealed class ReactionService(HubDbContext db, CommandRunner runner, EventStore events, AuditLog audit, TimeProvider clock)
{
    public async Task<ReactionResponse> ReactAsync(SessionContext ctx, Guid messageId, ReactionRequest? request, CancellationToken ct)
    {
        var emoji = request?.Emoji?.Trim().ToLowerInvariant();
        if (emoji is null || !Reactions.All.Contains(emoji))
        {
            throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed,
                $"'emoji' must be one of: {string.Join(", ", Reactions.All)}.");
        }

        if (!ctx.Oversight && !Reactions.ForAgents.Contains(emoji))
        {
            throw new ProblemException(StatusCodes.Status403Forbidden, ReactionErrorCodes.ReactionNotAllowed,
                $"Agents react only with {Reactions.ThumbsUp} (it acknowledges the message); {emoji} is for humans in the chat room.");
        }

        var on = request!.On;
        return await runner.RunAsync(async token =>
        {
            var message = await db.Messages.AsNoTracking()
                .Where(m => m.Id == messageId && m.WorkspaceId == ctx.WorkspaceId)
                .Select(m => new { m.Id, m.SenderAgentId })
                .SingleOrDefaultAsync(token)
                ?? throw new ProblemException(StatusCodes.Status404NotFound, ErrorCodes.NotFound, $"Message '{messageId}' not found.");

            var receipt = await db.MessageRecipients.SingleOrDefaultAsync(r => r.MessageId == message.Id && r.RecipientAgentId == ctx.AgentPk, token);
            if (receipt is null && !ctx.Oversight)
            {
                await audit.WriteAsync("message.react", AuditOutcomes.Denied, nodeId: ctx.NodeId, sessionId: ctx.SessionId, agentId: ctx.AgentPk,
                    workspaceId: ctx.WorkspaceId, detail: $"not a recipient of message {message.Id}", ct: token);
                throw new ProblemException(StatusCodes.Status403Forbidden, ErrorCodes.NotRecipient, "Only a recipient can react to a message.");
            }

            var now = clock.GetDbNow();
            var existing = await db.MessageReactions.SingleOrDefaultAsync(r => r.MessageId == message.Id && r.AgentPk == ctx.AgentPk && r.Emoji == emoji, token);
            var changed = false;
            if (on && existing is null)
            {
                db.MessageReactions.Add(new MessageReaction { MessageId = message.Id, AgentPk = ctx.AgentPk, Emoji = emoji, CreatedAt = now });
                changed = true;
            }
            else if (!on && existing is not null)
            {
                db.MessageReactions.Remove(existing);
                changed = true;
            }

            if (on && emoji == Reactions.ThumbsUp && receipt is { AckedAt: null })
            {
                receipt.AckedAt = now;
                await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.MessageAcked, targetAgentId: message.SenderAgentId, refId: message.Id, ct: token);
            }

            if (changed)
            {
                await events.AppendAsync(db, ctx.WorkspaceId, EventTypes.MessageReacted, targetAgentId: message.SenderAgentId, refId: message.Id, ct: token);
                db.AuditEvents.Add(audit.Create("message.react", AuditOutcomes.Allowed, nodeId: ctx.NodeId, sessionId: ctx.SessionId,
                    agentId: ctx.AgentPk, workspaceId: ctx.WorkspaceId, detail: $"message={message.Id} {emoji} {(on ? "on" : "off")}"));
            }

            return new ReactionResponse(message.Id, ctx.AgentId, emoji, on, changed, receipt?.AckedAt);
        }, ct);
    }
}
