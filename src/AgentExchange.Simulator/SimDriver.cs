using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.Contracts;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AgentExchange.Simulator;

/// <summary>
/// Executes one JSON-lines command (PROTOCOL §8) against the bridge and returns the single response line:
/// <c>{"id","ok":true,"result"}</c> or <c>{"id","ok":false,"error":{"code","status","message"}}</c>.
/// </summary>
internal sealed class SimDriver(McpClient client)
{
    public const string BadCommand = "bad_command";
    public const string Timeout = "timeout";
    public const string ProtocolError = "protocol_error";
    public const string BridgeUnavailable = "bridge_unavailable";

    /// <summary>Set by the <c>exit</c> command.</summary>
    public bool ExitRequested { get; private set; }

    public async Task<JsonObject> ExecuteAsync(JsonObject command, CancellationToken ct)
    {
        var id = command["id"]?.DeepClone();
        var args = command["args"] as JsonObject ?? [];
        Outcome outcome;
        if (command["args"] is not null and not JsonObject)
        {
            outcome = Outcome.Fail(BadCommand, 400, "'args' must be a JSON object.");
        }
        else if (Str(command["tool"]) is { } tool)
        {
            outcome = await CallToolAsync(tool, args, ct);
        }
        else
        {
            outcome = Str(command["cmd"]) switch
            {
                "wait_inbox" => await WaitInboxAsync(args, ct),
                "list_tools" => await ListToolsAsync(ct),
                "exit" => Exit(),
                null => Outcome.Fail(BadCommand, 400, "A command needs either \"tool\" or \"cmd\"."),
                var other => Outcome.Fail(BadCommand, 400, $"Unknown cmd '{other}' (expected wait_inbox, list_tools or exit)."),
            };
        }

        return outcome.ToLine(id);
    }

    public static JsonObject BadLine(string message) => Outcome.Fail(BadCommand, 400, message).ToLine(null);

    private Outcome Exit()
    {
        ExitRequested = true;
        return Outcome.Success(new JsonObject());
    }

    private async Task<Outcome> CallToolAsync(string tool, JsonObject args, CancellationToken ct)
    {
        var arguments = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in args)
        {
            arguments[name] = value is null ? null : JsonSerializer.SerializeToElement(value);
        }

        CallToolResult result;
        try
        {
            result = await client.CallToolAsync(tool, arguments, cancellationToken: ct);
        }
        catch (McpProtocolException ex)
        {
            return Outcome.Fail(ProtocolError, (int)ex.ErrorCode, ex.Message);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or McpException)
        {
            return Outcome.Fail(BridgeUnavailable, 503, $"The bridge is not available: {ex.Message}");
        }

        var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(b => b.Text));
        var parsed = TryParse(text);
        if (result.IsError == true)
        {
            if (parsed is JsonObject error && Str(error["code"]) is { } code)
            {
                var status = error["status"] is JsonValue s && s.TryGetValue<int>(out var n) ? n : 0;
                return Outcome.Fail(code, status, Str(error["message"]) ?? text);
            }

            return Outcome.Fail("tool_error", 0, text);
        }

        return Outcome.Success(parsed ?? JsonValue.Create(text));
    }

    /// <summary>Polls <c>message_inbox</c> until a message matches every given criterion, or times out.</summary>
    private async Task<Outcome> WaitInboxAsync(JsonObject args, CancellationToken ct)
    {
        var subject = Str(args["subject"]);
        var from = Str(args["from"]);
        var bodyContains = Str(args["body_contains"]);
        var threadId = Str(args["thread_id"]);
        var timeout = TimeSpan.FromSeconds(Num(args["timeout_seconds"]) ?? 20);
        var poll = TimeSpan.FromMilliseconds(Num(args["poll_ms"]) ?? 500);
        var unreadOnly = args["unread_only"] is JsonValue u && u.TryGetValue<bool>(out var b) ? b : true;

        var clock = Stopwatch.StartNew();
        var polls = 0;
        while (true)
        {
            polls++;
            string? cursor = null;
            for (var page = 0; page < 100; page++)
            {
                var inboxArgs = new JsonObject { ["unread_only"] = unreadOnly, ["limit"] = 100 };
                if (cursor is not null)
                {
                    inboxArgs["after"] = cursor;
                }

                var outcome = await CallToolAsync(McpToolNames.MessageInbox, inboxArgs, ct);
                if (!outcome.Ok)
                {
                    return outcome;
                }

                if (outcome.Result is not JsonObject inbox || inbox["messages"] is not JsonArray messages)
                {
                    return Outcome.Fail("invalid_response", 502, "message_inbox did not return an InboxPage.");
                }

                var match = messages.OfType<JsonObject>().FirstOrDefault(m =>
                    (subject is null || Str(m["subject"]) == subject)
                    && (from is null || Str(m["fromAgentId"]) == from)
                    && (threadId is null || string.Equals(Str(m["threadId"]), threadId, StringComparison.OrdinalIgnoreCase))
                    && (bodyContains is null || (Str(m["body"]) ?? string.Empty).Contains(bodyContains, StringComparison.Ordinal)));
                if (match is not null)
                {
                    inbox["match"] = match.DeepClone();
                    return Outcome.Success(inbox);
                }

                cursor = Str(inbox["nextCursor"]);
                if (cursor is null || messages.Count == 0)
                {
                    break;
                }
            }

            if (clock.Elapsed + poll > timeout)
            {
                var criteria = string.Join(", ", new[] { ("subject", subject), ("from", from), ("body_contains", bodyContains), ("thread_id", threadId) }
                    .Where(c => c.Item2 is not null).Select(c => $"{c.Item1}={c.Item2}"));
                return Outcome.Fail(Timeout, 408,
                    $"No inbox message matched [{criteria}] within {timeout.TotalSeconds.ToString(CultureInfo.InvariantCulture)} s ({polls} polls).");
            }

            await Task.Delay(poll, ct);
        }
    }

    private async Task<Outcome> ListToolsAsync(CancellationToken ct)
    {
        try
        {
            var tools = await client.ListToolsAsync(cancellationToken: ct);
            var list = new JsonArray();
            foreach (var tool in tools.OrderBy(t => t.Name, StringComparer.Ordinal))
            {
                list.Add(new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description,
                    ["inputSchema"] = JsonNode.Parse(tool.JsonSchema.GetRawText()),
                });
            }

            return Outcome.Success(new JsonObject { ["tools"] = list });
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException or McpException)
        {
            return Outcome.Fail(BridgeUnavailable, 503, $"The bridge is not available: {ex.Message}");
        }
    }

    private static JsonNode? TryParse(string text)
    {
        try
        {
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static string? Str(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static double? Num(JsonNode? node) => node is JsonValue v && v.TryGetValue<double>(out var d) ? d : null;

    internal sealed record Outcome(bool Ok, JsonNode? Result, string? Code, int Status, string? Message)
    {
        public static Outcome Success(JsonNode? result) => new(true, result, null, 0, null);

        public static Outcome Fail(string code, int status, string message) => new(false, null, code, status, message);

        public JsonObject ToLine(JsonNode? id) => Ok
            ? new JsonObject { ["id"] = id, ["ok"] = true, ["result"] = Result }
            : new JsonObject
            {
                ["id"] = id,
                ["ok"] = false,
                ["error"] = new JsonObject { ["code"] = Code, ["status"] = Status, ["message"] = Message },
            };
    }
}
