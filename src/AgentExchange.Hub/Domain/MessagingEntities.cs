namespace AgentExchange.Hub.Domain;

/// <summary>A conversation in a workspace. Subject and work item are fixed by its first message.</summary>
public sealed class MessageThread
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    public required string Subject { get; set; }

    public string? WorkItemKey { get; set; }

    public Guid CreatedByAgentId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastMessageAt { get; set; }

    public int MessageCount { get; set; }
}

/// <summary>
/// Runtime agents that sent or received any message in a thread; the thread's access list
/// (PROTOCOL §2.2: participants only).
/// </summary>
public sealed class ThreadParticipant
{
    public Guid ThreadId { get; set; }

    public Guid RuntimeAgentId { get; set; }

    public DateTimeOffset JoinedAt { get; set; }
}

/// <summary>
/// An immutable message. <see cref="Ordinal"/> comes from <c>message_ordinal_seq</c> and is drawn only while
/// the event append lock is held, so ordinal order equals commit order and inbox/thread cursors over it
/// never skip a message that commits later (same argument as ADR-0003 for events).
/// </summary>
public sealed class Message
{
    public Guid Id { get; set; }

    public long Ordinal { get; set; }

    public Guid WorkspaceId { get; set; }

    public Guid ThreadId { get; set; }

    public required string Body { get; set; }

    public required string Type { get; set; }

    /// <summary>Sender runtime agent, from the resolved session delegation — never from the request body.</summary>
    public Guid SenderAgentId { get; set; }

    public Guid SenderSessionId { get; set; }

    public required string SenderNodeId { get; set; }

    public string? WorkItemKey { get; set; }

    public Guid? InReplyToId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public List<MessageRecipient> Recipients { get; set; } = [];
}

/// <summary>
/// Delivery of a message to one runtime agent's inbox. Read and ack are independent receipts: neither implies
/// the other, and neither is a claim.
/// </summary>
public sealed class MessageRecipient
{
    public Guid MessageId { get; set; }

    public Guid RecipientAgentId { get; set; }

    /// <summary>Copy of the message ordinal so the inbox is one index range scan per agent.</summary>
    public long Ordinal { get; set; }

    public DateTimeOffset? ReadAt { get; set; }

    public DateTimeOffset? AckedAt { get; set; }
}

/// <summary>One participant's emoji reaction on a message (<see cref="AgentExchange.Contracts.Reactions"/>).</summary>
public sealed class MessageReaction
{
    public Guid MessageId { get; set; }

    public Guid AgentPk { get; set; }

    public string Emoji { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>
/// An image on a chat-room message (<see cref="AgentExchange.Contracts.Attachments"/>). Uploaded before the post with
/// <see cref="MessageId"/> null; the post links it in the message's own transaction.
/// </summary>
public sealed class MessageAttachment
{
    public Guid Id { get; set; }

    public Guid WorkspaceId { get; set; }

    /// <summary>The human's runtime agent that uploaded it; only they can attach it or see it before it is sent.</summary>
    public Guid UploaderAgentPk { get; set; }

    public Guid? MessageId { get; set; }

    /// <summary>From the magic bytes, one of <see cref="AgentExchange.Contracts.Attachments.ContentTypes"/>.</summary>
    public string ContentType { get; set; } = string.Empty;

    public int Size { get; set; }

    public string? FileName { get; set; }

    public byte[] Data { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }
}
