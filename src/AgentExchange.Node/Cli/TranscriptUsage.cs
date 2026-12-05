using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Cli;

/// <summary>
/// Where a session's transcript was last read up to, so each report carries only new tokens. Claude Code writes one
/// line per content block of a response, each repeating the response's usage, so responses are de-duplicated by
/// message id; the ids of the latest responses are kept across reads because a response can span two reads.
/// </summary>
public sealed class UsageCursor
{
    public long Offset { get; set; }

    public List<string> RecentIds { get; set; } = [];

    public const int MaxRecentIds = 200;

    public static string PathFor(string sessionId)
    {
        var safe = new string(sessionId.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '_').ToArray());
        return Path.Combine(Path.GetTempPath(), "aex-hooks", safe + ".usage.json");
    }

    public static UsageCursor Load(string sessionId)
    {
        try
        {
            var path = PathFor(sessionId);
            return File.Exists(path) ? JsonSerializer.Deserialize<UsageCursor>(File.ReadAllText(path), AexProtocol.Json) ?? new() : new();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new();
        }
    }

    public void Save(string sessionId)
    {
        try
        {
            var path = PathFor(sessionId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, AexProtocol.Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best effort: worst case the next report repeats some tokens.
        }
    }
}

/// <summary>Reads token usage out of a Claude Code transcript (JSONL). Pure apart from reading the file; unit-tested.</summary>
public static class TranscriptUsage
{
    /// <summary>
    /// Usage per model and UTC day in the complete lines after <paramref name="cursor"/>, and the cursor to save once
    /// the report has been accepted. A transcript shorter than the saved offset was replaced: it is read from the start.
    /// </summary>
    public static (IReadOnlyList<UsageLine> Lines, UsageCursor Next) Read(string transcriptPath, UsageCursor cursor)
    {
        using var stream = new FileStream(transcriptPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var replaced = cursor.Offset > stream.Length;
        var start = replaced ? 0 : cursor.Offset;
        var order = replaced ? [] : new List<string>(cursor.RecentIds);
        var seen = new HashSet<string>(order, StringComparer.Ordinal);
        stream.Seek(start, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
        var text = reader.ReadToEnd();

        // Only complete lines: the client may be writing the next one right now.
        var end = text.LastIndexOf('\n');
        var complete = end < 0 ? string.Empty : text[..(end + 1)];
        var totals = new Dictionary<(string Model, DateOnly? Day), long[]>();
        foreach (var raw in complete.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || !line.Contains("\"usage\"", StringComparison.Ordinal))
            {
                continue;
            }

            JsonObject? entry;
            try
            {
                entry = JsonNode.Parse(line) as JsonObject;
            }
            catch (JsonException)
            {
                continue;
            }

            if (entry?["message"] is not JsonObject message || message["usage"] is not JsonObject usage)
            {
                continue;
            }

            var model = message["model"]?.GetValue<string>();
            var id = message["id"]?.GetValue<string>() ?? entry["requestId"]?.GetValue<string>();
            if (string.IsNullOrEmpty(model) || model.StartsWith('<') || string.IsNullOrEmpty(id) || !seen.Add(id))
            {
                continue; // synthetic messages, or another content block of a response already counted
            }

            order.Add(id);
            DateOnly? day = DateTimeOffset.TryParse(entry["timestamp"]?.GetValue<string>(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var at) ? DateOnly.FromDateTime(at.UtcDateTime) : null;
            if (!totals.TryGetValue((model, day), out var sums))
            {
                totals[(model, day)] = sums = new long[5];
            }

            sums[0] += Number(usage, "input_tokens");
            sums[1] += Number(usage, "output_tokens");
            sums[2] += Number(usage, "cache_read_input_tokens");
            sums[3] += Number(usage, "cache_creation_input_tokens");
            sums[4]++;
        }

        var next = new UsageCursor
        {
            Offset = start + Encoding.UTF8.GetByteCount(complete),
            RecentIds = order.Skip(Math.Max(0, order.Count - UsageCursor.MaxRecentIds)).ToList(),
        };
        var lines = totals.Select(t => new UsageLine(t.Key.Model, t.Value[0], t.Value[1], t.Value[2], t.Value[3], (int)t.Value[4], t.Key.Day)).ToList();
        return (lines, next);
    }

    private static long Number(JsonObject usage, string name) =>
        usage[name] is JsonValue v && v.TryGetValue<long>(out var n) && n > 0 ? n : 0;
}
