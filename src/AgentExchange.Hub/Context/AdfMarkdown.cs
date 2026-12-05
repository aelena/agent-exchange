using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AgentExchange.Hub.Context;

/// <summary>
/// Atlassian Document Format (Jira Cloud rich text) → bounded Markdown. Covers paragraphs, headings, lists and
/// task lists, code blocks, quotes and panels, tables, links, mentions (as plain text), emoji, status lozenges
/// and dates. Unknown nodes contribute their text content; media becomes a placeholder. Nesting is capped so a
/// hostile document cannot recurse without bound.
/// </summary>
public static class AdfMarkdown
{
    public const int MaxDepth = 24;

    /// <summary>Whole document (or any block node) to Markdown, capped at <paramref name="maxChars"/>.</summary>
    public static string Convert(JsonElement document, int maxChars, out bool truncated) =>
        BoundedText.Cap(Join(RenderBlock(document, 0)), maxChars, out truncated);

    /// <summary>A sequence of block nodes (e.g. the remainder of a description) to Markdown.</summary>
    public static string Convert(IEnumerable<JsonElement> blocks, int maxChars, out bool truncated) =>
        BoundedText.Cap(Join(RenderBlocks(blocks, 0, tight: false)), maxChars, out truncated);

    /// <summary>One block flattened to a single line of text (list items, table cells, heading text).</summary>
    public static string PlainLine(JsonElement node) =>
        string.Join(' ', RenderBlock(node, 0).Select(l => l.Trim()).Where(l => l.Length > 0));

    public static string NodeType(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() ?? string.Empty
            : string.Empty;

    public static IEnumerable<JsonElement> Content(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array
            ? c.EnumerateArray()
            : [];

    public static string? Attr(JsonElement node, string name) =>
        node.ValueKind == JsonValueKind.Object
        && node.TryGetProperty("attrs", out var attrs) && attrs.ValueKind == JsonValueKind.Object
        && attrs.TryGetProperty(name, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString(),
                JsonValueKind.Number => value.GetRawText(),
                _ => null,
            }
            : null;

    private static string Join(List<string> lines) => string.Join('\n', TrimBlankEdges(lines));

    private static List<string> RenderBlocks(IEnumerable<JsonElement> blocks, int depth, bool tight)
    {
        var lines = new List<string>();
        foreach (var block in blocks)
        {
            var rendered = RenderBlock(block, depth);
            if (rendered.Count == 0)
            {
                continue;
            }

            if (!tight && lines.Count > 0)
            {
                lines.Add(string.Empty);
            }

            lines.AddRange(rendered);
        }

        return lines;
    }

    private static List<string> RenderBlock(JsonElement node, int depth)
    {
        if (depth > MaxDepth || node.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var next = depth + 1;
        switch (NodeType(node))
        {
            case "doc":
                return RenderBlocks(Content(node), next, tight: false);
            case "paragraph":
                return InlineLines(node, next);
            case "heading":
            {
                var level = int.TryParse(Attr(node, "level"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? Math.Clamp(l, 1, 6) : 2;
                var text = string.Join(' ', InlineLines(node, next).Select(s => s.Trim()));
                return text.Length == 0 ? [] : [new string('#', level) + " " + text];
            }

            case "bulletList":
                return Content(node).SelectMany(item => ListItem(item, "- ", next)).ToList();
            case "orderedList":
            {
                var n = int.TryParse(Attr(node, "order"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var start) ? start : 1;
                return Content(node).SelectMany(item => ListItem(item, (n++).ToString(CultureInfo.InvariantCulture) + ". ", next)).ToList();
            }

            case "taskList":
                return Content(node).SelectMany(item => NodeType(item) == "taskList"
                    ? Indent(RenderBlock(item, next), "  ")
                    : Prefix(InlineLines(item, next), Attr(item, "state") == "DONE" ? "- [x] " : "- [ ] ")).ToList();
            case "decisionList":
                return Content(node).SelectMany(item => Prefix(InlineLines(item, next), "- Decision: ")).ToList();
            case "codeBlock":
            {
                var code = new StringBuilder();
                foreach (var part in Content(node))
                {
                    code.Append(TextOf(part));
                }

                var lines = new List<string> { "```" + (Attr(node, "language") ?? string.Empty) };
                lines.AddRange(code.ToString().Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'));
                lines.Add("```");
                return lines;
            }

            case "blockquote":
                return Prefix(RenderBlocks(Content(node), next, tight: false), "> ", "> ");
            case "panel":
            {
                var body = RenderBlocks(Content(node), next, tight: false);
                var label = Attr(node, "panelType") is { Length: > 0 } kind ? $"**{char.ToUpperInvariant(kind[0])}{kind[1..]}:** " : string.Empty;
                return Prefix(body, "> " + label, "> ");
            }

            case "rule":
                return ["---"];
            case "table":
                return Table(node, next);
            case "mediaSingle":
            case "mediaGroup":
            case "media":
                return ["[attachment]"];
            case "expand":
            case "nestedExpand":
            {
                var lines = new List<string>();
                if (Attr(node, "title") is { Length: > 0 } title)
                {
                    lines.Add("**" + OneLine(title) + "**");
                }

                lines.AddRange(RenderBlocks(Content(node), next, tight: false));
                return lines;
            }

            case "blockCard":
            case "embedCard":
                return Attr(node, "url") is { } url && SafeHref(url) is { } href ? ["<" + href + ">"] : [];
            default:
                // Inline content at block level, or an unknown container: keep its text.
                return Content(node).Any(c => IsInline(NodeType(c)))
                    ? InlineLines(node, next)
                    : RenderBlocks(Content(node), next, tight: false);
        }
    }

    private static List<string> ListItem(JsonElement item, string marker, int depth)
    {
        var lines = NodeType(item) is "listItem" or "taskItem" or "decisionItem"
            ? RenderBlocks(Content(item), depth, tight: true)
            : RenderBlock(item, depth);
        return Prefix(lines, marker, new string(' ', marker.Length));
    }

    private static List<string> Table(JsonElement table, int depth)
    {
        var rows = Content(table)
            .Where(r => NodeType(r) == "tableRow")
            .Select(r => Content(r).Select(cell => PlainCell(cell, depth)).ToList())
            .Where(r => r.Count > 0)
            .ToList();
        if (rows.Count == 0)
        {
            return [];
        }

        var width = rows.Max(r => r.Count);
        var lines = new List<string>();
        for (var i = 0; i < rows.Count; i++)
        {
            var cells = rows[i].Concat(Enumerable.Repeat(string.Empty, width - rows[i].Count));
            lines.Add("| " + string.Join(" | ", cells) + " |");
            if (i == 0)
            {
                lines.Add("|" + string.Concat(Enumerable.Repeat(" --- |", width)));
            }
        }

        return lines;
    }

    private static string PlainCell(JsonElement cell, int depth) =>
        string.Join(' ', RenderBlocks(Content(cell), depth, tight: true).Select(l => l.Trim()).Where(l => l.Length > 0))
            .Replace("|", "\\|", StringComparison.Ordinal);

    // -----------------------------------------------------------------------------------------------------------
    // Inline content
    // -----------------------------------------------------------------------------------------------------------

    private static bool IsInline(string type) =>
        type is "text" or "hardBreak" or "mention" or "emoji" or "inlineCard" or "status" or "date" or "mediaInline" or "placeholder";

    private static List<string> InlineLines(JsonElement node, int depth)
    {
        var text = new StringBuilder();
        foreach (var child in Content(node))
        {
            AppendInline(text, child, depth);
        }

        var value = text.ToString();
        return value.Trim().Length == 0 ? [] : [.. value.Split('\n').Select(l => l.TrimEnd())];
    }

    private static void AppendInline(StringBuilder text, JsonElement node, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        switch (NodeType(node))
        {
            case "text":
                text.Append(Marked(node));
                break;
            case "hardBreak":
                text.Append('\n');
                break;
            case "mention":
            {
                var name = Attr(node, "text");
                text.Append(string.IsNullOrWhiteSpace(name) ? "@someone" : name.StartsWith('@') ? name : "@" + name);
                break;
            }

            case "emoji":
                text.Append(Attr(node, "text") ?? Attr(node, "shortName") ?? string.Empty);
                break;
            case "inlineCard":
                if (Attr(node, "url") is { } url && SafeHref(url) is { } href)
                {
                    text.Append('<').Append(href).Append('>');
                }

                break;
            case "status":
                text.Append('[').Append(OneLine(Attr(node, "text") ?? string.Empty)).Append(']');
                break;
            case "date":
                if (long.TryParse(Attr(node, "timestamp"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ms))
                {
                    text.Append(DateTimeOffset.FromUnixTimeMilliseconds(ms).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                }

                break;
            case "mediaInline":
                text.Append("[attachment]");
                break;
            case "placeholder":
                break;
            default:
                foreach (var child in Content(node))
                {
                    AppendInline(text, child, depth + 1);
                }

                break;
        }
    }

    private static string Marked(JsonElement node)
    {
        var text = TextOf(node);
        if (text.Length == 0 || !node.TryGetProperty("marks", out var marks) || marks.ValueKind != JsonValueKind.Array)
        {
            return text;
        }

        string? href = null;
        bool code = false, strong = false, em = false, strike = false;
        foreach (var mark in marks.EnumerateArray())
        {
            switch (NodeType(mark))
            {
                case "code": code = true; break;
                case "strong": strong = true; break;
                case "em": em = true; break;
                case "strike": strike = true; break;
                case "link": href = Attr(mark, "href") is { } h ? SafeHref(h) : null; break;
            }
        }

        if (code)
        {
            text = "`" + text.Replace("`", "'", StringComparison.Ordinal) + "`";
        }

        if (strike)
        {
            text = "~~" + text + "~~";
        }

        if (em)
        {
            text = "*" + text + "*";
        }

        if (strong)
        {
            text = "**" + text + "**";
        }

        return href is null ? text : "[" + text + "](" + href + ")";
    }

    private static string TextOf(JsonElement node) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String
            ? t.GetString() ?? string.Empty
            : string.Empty;

    // -----------------------------------------------------------------------------------------------------------

    /// <summary>Only http(s) and mailto links survive; anything else (javascript:, data:) is dropped.</summary>
    internal static string? SafeHref(string href)
    {
        href = href.Trim();
        return Uri.TryCreate(href, UriKind.Absolute, out var uri) && (uri.Scheme is "http" or "https" or "mailto")
            ? href.Replace(" ", "%20", StringComparison.Ordinal).Replace(")", "%29", StringComparison.Ordinal)
            : null;
    }

    internal static string OneLine(string value) =>
        string.Join(' ', value.Split((char[])['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();

    internal static List<string> Prefix(List<string> lines, string first, string? rest = null)
    {
        var result = new List<string>(lines.Count);
        for (var i = 0; i < lines.Count; i++)
        {
            var prefix = i == 0 ? first : rest ?? new string(' ', first.Length);
            result.Add(lines[i].Length == 0 ? prefix.TrimEnd() : prefix + lines[i]);
        }

        return result;
    }

    private static List<string> Indent(List<string> lines, string indent) => [.. lines.Select(l => l.Length == 0 ? l : indent + l)];

    internal static IEnumerable<string> TrimBlankEdges(List<string> lines)
    {
        var start = 0;
        var end = lines.Count;
        while (start < end && string.IsNullOrWhiteSpace(lines[start]))
        {
            start++;
        }

        while (end > start && string.IsNullOrWhiteSpace(lines[end - 1]))
        {
            end--;
        }

        // Collapse runs of blank lines to one.
        var previousBlank = false;
        for (var i = start; i < end; i++)
        {
            var blank = string.IsNullOrWhiteSpace(lines[i]);
            if (blank && previousBlank)
            {
                continue;
            }

            previousBlank = blank;
            yield return blank ? string.Empty : lines[i];
        }
    }
}

/// <summary>Size caps for text shown to agents.</summary>
public static class BoundedText
{
    public const string TruncationMarker = "\n\n…(truncated)";

    /// <summary>Cap by characters; appends a marker when cut.</summary>
    public static string Cap(string text, int maxChars, out bool truncated)
    {
        truncated = text.Length > maxChars;
        if (!truncated)
        {
            return text;
        }

        var cut = Math.Max(0, maxChars - TruncationMarker.Length);
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
        {
            cut--;
        }

        return text[..cut].TrimEnd() + TruncationMarker;
    }

    /// <summary>Cap by UTF-8 bytes (the scratchpad's 32 KiB limit); appends a marker when cut.</summary>
    public static string CapUtf8(string text, int maxBytes, out bool truncated)
    {
        truncated = Encoding.UTF8.GetByteCount(text) > maxBytes;
        if (!truncated)
        {
            return text;
        }

        var budget = maxBytes - Encoding.UTF8.GetByteCount(TruncationMarker);
        var length = Math.Min(text.Length, budget);
        while (length > 0 && Encoding.UTF8.GetByteCount(text.AsSpan(0, length)) > budget)
        {
            // Shrink proportionally, then by one, to stay O(log n) on mostly-ASCII text.
            var over = Encoding.UTF8.GetByteCount(text.AsSpan(0, length)) - budget;
            length -= Math.Max(1, over / 4);
        }

        if (length > 0 && char.IsHighSurrogate(text[length - 1]))
        {
            length--;
        }

        return text[..Math.Max(0, length)].TrimEnd() + TruncationMarker;
    }
}
