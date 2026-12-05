namespace AgentExchange.Contracts;

/// <summary>
/// Emoji reactions on messages (user request 2026-10-30). <c>thumbs_up</c> acknowledges a message, from humans and
/// agents alike: on a message addressed to the reactor it also sets the ack receipt. <c>heart</c>, <c>pin</c>,
/// <c>smile</c> and <c>frown</c> are for humans in the chat room only; agents can't add them and never see them.
/// </summary>
public static class Reactions
{
    public const string ThumbsUp = "thumbs_up";
    public const string Heart = "heart";
    public const string Pin = "pin";
    public const string Smile = "smile";
    public const string Frown = "frown";

    public static readonly IReadOnlyList<string> All = [ThumbsUp, Heart, Pin, Smile, Frown];

    /// <summary>The only reaction agents may add or see.</summary>
    public static readonly IReadOnlyList<string> ForAgents = [ThumbsUp];
}

/// <summary><c>On = false</c> takes the caller's reaction back (the ack it set stays).</summary>
public sealed record ReactionRequest(string? Emoji, bool On = true);

public sealed record ReactionDto(string Emoji, string AgentId, DateTimeOffset At);

/// <summary><c>On</c>: whether the caller's reaction is now present. <c>AckedAt</c>: the caller's ack receipt, null when not a recipient.</summary>
public sealed record ReactionResponse(Guid MessageId, string AgentId, string Emoji, bool On, bool Changed, DateTimeOffset? AckedAt);

public static class ReactionRoutes
{
    public const string Hub = HubRoutes.Api + "/workspaces/{workspace}/messages/{messageId}/reactions";

    public const string Ui = HubRoutes.Api + "/ui/workspaces/{workspace}/messages/{messageId}/reactions";

    /// <summary>The chat room's pinned view: every message with a pin, oldest first (<see cref="RoomPage"/>, no cursors).</summary>
    public const string UiPinned = HubRoutes.Api + "/ui/workspaces/{workspace}/pinned";

    public const string Local = LocalRoutes.Prefix + "/messages/{messageId}/reactions";
}

public static class ReactionErrorCodes
{
    /// <summary>An agent tried a humans-only reaction (403).</summary>
    public const string ReactionNotAllowed = "reaction_not_allowed";
}
