using System.Text.Json.Serialization;
using AgentExchange.Contracts;

namespace AgentExchange.McpBridge;

/// <summary>
/// Message type as an enum so the MCP tool schema lists the allowed values (the model sees the options instead of
/// guessing). Wire names match <see cref="MessageTypes"/>.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<MessageKind>))]
internal enum MessageKind
{
    [JsonStringEnumMemberName(MessageTypes.Information)]
    Information,

    [JsonStringEnumMemberName(MessageTypes.Question)]
    Question,

    [JsonStringEnumMemberName(MessageTypes.Answer)]
    Answer,

    [JsonStringEnumMemberName(MessageTypes.Proposal)]
    Proposal,

    [JsonStringEnumMemberName(MessageTypes.Decision)]
    Decision,

    [JsonStringEnumMemberName(MessageTypes.ActionRequest)]
    ActionRequest,

    [JsonStringEnumMemberName(MessageTypes.Handoff)]
    Handoff,

    [JsonStringEnumMemberName(MessageTypes.Result)]
    Result,
}

internal static class MessageKindExtensions
{
    public static string ToWire(this MessageKind kind) => kind switch
    {
        MessageKind.Information => MessageTypes.Information,
        MessageKind.Question => MessageTypes.Question,
        MessageKind.Answer => MessageTypes.Answer,
        MessageKind.Proposal => MessageTypes.Proposal,
        MessageKind.Decision => MessageTypes.Decision,
        MessageKind.ActionRequest => MessageTypes.ActionRequest,
        MessageKind.Handoff => MessageTypes.Handoff,
        MessageKind.Result => MessageTypes.Result,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>"question = asks for an answer; …" for tool descriptions.</summary>
    public static string Glossary() =>
        string.Join("; ", MessageTypes.Meanings.Select(kv => $"{kv.Key} = {kv.Value}"));
}
