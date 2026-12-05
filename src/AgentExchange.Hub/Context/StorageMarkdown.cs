using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace AgentExchange.Hub.Context;

/// <summary>
/// Confluence storage format (XHTML with <c>ac:</c>/<c>ri:</c> elements) → bounded Markdown. Parsed as XML with
/// DTDs prohibited and no resolver; HTML named entities are decoded first. Macros are reduced safely: code
/// macros keep their text, panel-like macros (info, note, warning, tip, panel, expand) keep their rich body, and
/// every other macro is dropped. Mentions become plain text. If the page is not well-formed, tags are stripped.
/// </summary>
public static partial class StorageMarkdown
{
    /// <summary>The scratchpad bound (ADR-0005).</summary>
    public const int MaxBytes = 32 * 1024;

    /// <summary>Larger inputs are refused before parsing (the converted text is capped anyway).</summary>
    public const int MaxInputChars = 4 * 1024 * 1024;

    private const int MaxDepth = 40;

    private static readonly XNamespace Ac = "http://atlassian.com/content";
    private static readonly XNamespace Ri = "http://atlassian.com/resource/identifier";

    private static readonly HashSet<string> PanelMacros = new(StringComparer.OrdinalIgnoreCase)
    {
        "info", "note", "warning", "tip", "panel", "expand", "excerpt", "section", "column", "details",
    };

    public static string Convert(string storage, int maxBytes, out bool truncated)
    {
        if (storage.Length > MaxInputChars)
        {
            storage = storage[..MaxInputChars];
        }

        List<string> lines;
        try
        {
            lines = Blocks(Parse(storage).Nodes(), 0);
        }
        catch (XmlException)
        {
            lines = [.. StripTags(storage).Split('\n')];
        }

        var text = string.Join('\n', AdfMarkdown.TrimBlankEdges(lines));
        return BoundedText.CapUtf8(text, maxBytes, out truncated);
    }

    private static XElement Parse(string storage)
    {
        var xml = "<root xmlns:ac=\"" + Ac.NamespaceName + "\" xmlns:ri=\"" + Ri.NamespaceName + "\">"
            + NamedEntity().Replace(storage, DecodeEntity) + "</root>";
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            MaxCharactersInDocument = MaxInputChars * 2L,
        };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        return XElement.Load(reader, LoadOptions.PreserveWhitespace);
    }

    /// <summary>HTML entities (<c>&amp;nbsp;</c>, <c>&amp;rarr;</c>, …) are not XML; decode all but the XML five.</summary>
    private static string DecodeEntity(Match m) =>
        m.Groups[1].Value is "amp" or "lt" or "gt" or "quot" or "apos"
            ? m.Value
            : WebUtility.HtmlDecode(m.Value) is var decoded && decoded != m.Value
                ? SecurityElement(decoded)
                : string.Empty;

    private static string SecurityElement(string text) =>
        text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal);

    // -----------------------------------------------------------------------------------------------------------
    // Blocks
    // -----------------------------------------------------------------------------------------------------------

    private static List<string> Blocks(IEnumerable<XNode> nodes, int depth)
    {
        var lines = new List<string>();
        var inline = new StringBuilder();

        void FlushInline()
        {
            var text = inline.ToString();
            inline.Clear();
            if (text.Trim().Length == 0)
            {
                return;
            }

            if (lines.Count > 0)
            {
                lines.Add(string.Empty);
            }

            lines.AddRange(text.Split('\n').Select(l => l.Trim()));
        }

        foreach (var node in nodes)
        {
            if (node is XElement element && IsBlock(element))
            {
                FlushInline();
                var rendered = Block(element, depth + 1);
                if (rendered.Count == 0)
                {
                    continue;
                }

                if (lines.Count > 0)
                {
                    lines.Add(string.Empty);
                }

                lines.AddRange(rendered);
            }
            else
            {
                Inline(inline, node, depth + 1);
            }
        }

        FlushInline();
        return lines;
    }

    private static bool IsBlock(XElement e) =>
        e.Name.Namespace == XNamespace.None
            ? e.Name.LocalName is "p" or "h1" or "h2" or "h3" or "h4" or "h5" or "h6" or "ul" or "ol" or "pre" or "blockquote"
                or "hr" or "table" or "div" or "section" or "li" or "tbody" or "thead"
            : e.Name == Ac + "structured-macro" || e.Name == Ac + "macro" || e.Name == Ac + "task-list"
                || e.Name == Ac + "layout" || e.Name == Ac + "layout-section" || e.Name == Ac + "layout-cell"
                || e.Name == Ac + "rich-text-body";

    private static List<string> Block(XElement e, int depth)
    {
        if (depth > MaxDepth)
        {
            return [];
        }

        if (e.Name.Namespace == Ac)
        {
            return e.Name.LocalName switch
            {
                "structured-macro" or "macro" => Macro(e, depth),
                "task-list" => TaskList(e, depth),
                _ => Blocks(e.Nodes(), depth),
            };
        }

        switch (e.Name.LocalName)
        {
            case "p":
                return InlineLines(e, depth);
            case "h1" or "h2" or "h3" or "h4" or "h5" or "h6":
            {
                var text = string.Join(' ', InlineLines(e, depth));
                return text.Length == 0 ? [] : [new string('#', e.Name.LocalName[1] - '0') + " " + text];
            }

            case "ul":
                return e.Elements().Where(li => li.Name.LocalName == "li").SelectMany(li => AdfMarkdown.Prefix(ListItem(li, depth), "- ")).ToList();
            case "ol":
            {
                var n = 1;
                return e.Elements().Where(li => li.Name.LocalName == "li")
                    .SelectMany(li =>
                    {
                        var marker = n++ + ". ";
                        return AdfMarkdown.Prefix(ListItem(li, depth), marker);
                    }).ToList();
            }

            case "li":
                return AdfMarkdown.Prefix(ListItem(e, depth), "- ");
            case "pre":
                return Code(e.Value, null);
            case "blockquote":
                return AdfMarkdown.Prefix(Blocks(e.Nodes(), depth), "> ", "> ");
            case "hr":
                return ["---"];
            case "table":
                return Table(e, depth);
            default:
                return Blocks(e.Nodes(), depth);
        }
    }

    private static List<string> ListItem(XElement li, int depth)
    {
        var lines = Blocks(li.Nodes(), depth).Where(l => l.Length > 0).ToList();
        return lines.Count == 0 ? [string.Empty] : lines;
    }

    private static List<string> Macro(XElement macro, int depth)
    {
        var name = (string?)macro.Attribute(Ac + "name") ?? string.Empty;
        if (name is "code" or "noformat")
        {
            var language = macro.Elements(Ac + "parameter").FirstOrDefault(p => (string?)p.Attribute(Ac + "name") == "language")?.Value;
            return Code(macro.Element(Ac + "plain-text-body")?.Value ?? string.Empty, language);
        }

        if (PanelMacros.Contains(name) && macro.Element(Ac + "rich-text-body") is { } body)
        {
            var lines = Blocks(body.Nodes(), depth);
            var title = macro.Elements(Ac + "parameter").FirstOrDefault(p => (string?)p.Attribute(Ac + "name") == "title")?.Value;
            var label = name is "info" or "note" or "warning" or "tip"
                ? $"**{char.ToUpperInvariant(name[0])}{name[1..]}{(string.IsNullOrWhiteSpace(title) ? string.Empty : ": " + AdfMarkdown.OneLine(title))}:** "
                : string.IsNullOrWhiteSpace(title) ? string.Empty : $"**{AdfMarkdown.OneLine(title)}** ";
            return name is "expand" or "excerpt" or "section" or "column" or "details"
                ? (label.Length > 0 ? [label.Trim(), .. lines] : lines)
                : AdfMarkdown.Prefix(lines.Count == 0 ? [string.Empty] : lines, "> " + label, "> ");
        }

        if (name == "jira")
        {
            var key = macro.Elements(Ac + "parameter").FirstOrDefault(p => (string?)p.Attribute(Ac + "name") == "key")?.Value;
            return string.IsNullOrWhiteSpace(key) ? [] : ["[Jira " + AdfMarkdown.OneLine(key) + "]"];
        }

        // toc, children, include, html, iframe and anything unknown: dropped.
        return [];
    }

    private static List<string> TaskList(XElement list, int depth) =>
        list.Elements(Ac + "task").SelectMany(task =>
        {
            var done = string.Equals(task.Element(Ac + "task-status")?.Value.Trim(), "complete", StringComparison.OrdinalIgnoreCase);
            var body = task.Element(Ac + "task-body");
            var lines = body is null ? [] : Blocks(body.Nodes(), depth).Where(l => l.Length > 0).ToList();
            return AdfMarkdown.Prefix(lines.Count == 0 ? [string.Empty] : lines, done ? "- [x] " : "- [ ] ", "      ");
        }).ToList();

    private static List<string> Code(string code, string? language)
    {
        var lines = new List<string> { "```" + (language?.Trim() ?? string.Empty) };
        lines.AddRange(code.Replace("\r\n", "\n", StringComparison.Ordinal).Trim('\n').Split('\n'));
        lines.Add("```");
        return lines;
    }

    private static List<string> Table(XElement table, int depth)
    {
        var rows = table.Descendants().Where(e => e.Name.LocalName == "tr")
            .Select(tr => tr.Elements().Where(c => c.Name.LocalName is "td" or "th")
                .Select(c => string.Join(' ', Blocks(c.Nodes(), depth).Where(l => l.Length > 0)).Replace("|", "\\|", StringComparison.Ordinal))
                .ToList())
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
            lines.Add("| " + string.Join(" | ", rows[i].Concat(Enumerable.Repeat(string.Empty, width - rows[i].Count))) + " |");
            if (i == 0)
            {
                lines.Add("|" + string.Concat(Enumerable.Repeat(" --- |", width)));
            }
        }

        return lines;
    }

    // -----------------------------------------------------------------------------------------------------------
    // Inline
    // -----------------------------------------------------------------------------------------------------------

    private static List<string> InlineLines(XElement e, int depth)
    {
        // A paragraph may still contain block macros (e.g. a code macro); render those as their own blocks.
        if (e.Elements().Any(IsBlock))
        {
            return Blocks(e.Nodes(), depth);
        }

        var text = new StringBuilder();
        foreach (var node in e.Nodes())
        {
            Inline(text, node, depth + 1);
        }

        var value = text.ToString();
        return value.Trim().Length == 0 ? [] : [.. value.Split('\n').Select(l => l.Trim())];
    }

    private static void Inline(StringBuilder text, XNode node, int depth)
    {
        if (depth > MaxDepth)
        {
            return;
        }

        switch (node)
        {
            case XText t:
                text.Append(CollapseWhitespace(t.Value));
                return;
            case not XElement:
                return;
        }

        var e = (XElement)node;
        if (e.Name.Namespace == Ac)
        {
            switch (e.Name.LocalName)
            {
                case "link":
                    text.Append(LinkText(e));
                    return;
                case "image":
                    text.Append("[image]");
                    return;
                case "emoticon":
                    return;
                case "structured-macro" or "macro":
                    foreach (var line in Macro(e, depth))
                    {
                        text.Append(line).Append(' ');
                    }

                    return;
                case "placeholder":
                    return;
                default:
                    InlineChildren(text, e, depth);
                    return;
            }
        }

        if (e.Name.Namespace != XNamespace.None)
        {
            return; // ri:* outside a link: nothing to show
        }

        switch (e.Name.LocalName)
        {
            case "br":
                text.Append('\n');
                return;
            case "strong" or "b":
                Wrap(text, e, "**", depth);
                return;
            case "em" or "i":
                Wrap(text, e, "*", depth);
                return;
            case "s" or "del":
                Wrap(text, e, "~~", depth);
                return;
            case "code":
                text.Append('`').Append(e.Value.Replace("`", "'", StringComparison.Ordinal)).Append('`');
                return;
            case "a":
            {
                var inner = new StringBuilder();
                InlineChildren(inner, e, depth);
                var label = inner.ToString().Trim();
                var href = (string?)e.Attribute("href") is { } h ? AdfMarkdown.SafeHref(h) : null;
                text.Append(href is null ? label : $"[{(label.Length == 0 ? href : label)}]({href})");
                return;
            }

            case "time":
                text.Append((string?)e.Attribute("datetime") ?? e.Value);
                return;
            case "img":
                text.Append("[image]");
                return;
            case "script" or "style":
                return;
            default:
                InlineChildren(text, e, depth);
                return;
        }
    }

    private static void InlineChildren(StringBuilder text, XElement e, int depth)
    {
        foreach (var child in e.Nodes())
        {
            Inline(text, child, depth + 1);
        }
    }

    private static void Wrap(StringBuilder text, XElement e, string mark, int depth)
    {
        var inner = new StringBuilder();
        InlineChildren(inner, e, depth);
        var value = inner.ToString();
        if (value.Trim().Length == 0)
        {
            text.Append(value);
            return;
        }

        text.Append(mark).Append(value.Trim()).Append(mark);
    }

    /// <summary><c>ac:link</c>: user mentions become <c>@name</c>, page links the page title, otherwise the link body.</summary>
    private static string LinkText(XElement link)
    {
        var body = link.Element(Ac + "link-body") ?? link.Element(Ac + "plain-text-link-body");
        var bodyText = body is null ? null : AdfMarkdown.OneLine(body.Value);
        if (link.Element(Ri + "user") is not null)
        {
            return string.IsNullOrWhiteSpace(bodyText) ? "@someone" : "@" + bodyText.TrimStart('@');
        }

        if (!string.IsNullOrWhiteSpace(bodyText))
        {
            return bodyText;
        }

        var page = link.Element(Ri + "page");
        if ((string?)page?.Attribute(Ri + "content-title") is { Length: > 0 } title)
        {
            return "\"" + AdfMarkdown.OneLine(title) + "\"";
        }

        var url = (string?)link.Element(Ri + "url")?.Attribute(Ri + "value");
        return url is not null && AdfMarkdown.SafeHref(url) is { } href ? "<" + href + ">" : string.Empty;
    }

    private static string CollapseWhitespace(string value) => Whitespace().Replace(value.Replace(' ', ' '), " ");

    /// <summary>Fallback for malformed markup: drop tags, decode entities, keep paragraph breaks.</summary>
    internal static string StripTags(string storage)
    {
        var withBreaks = BlockBreak().Replace(storage, "\n");
        var text = WebUtility.HtmlDecode(Tag().Replace(withBreaks, " "));
        return string.Join('\n', text.Split('\n').Select(l => Whitespace().Replace(l, " ").Trim()));
    }

    [GeneratedRegex("&([A-Za-z][A-Za-z0-9]{1,31});")]
    private static partial Regex NamedEntity();

    [GeneratedRegex(@"[ \t\r\n]+")]
    private static partial Regex Whitespace();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex Tag();

    [GeneratedRegex(@"</?(p|br|li|h[1-6]|tr|div|pre|blockquote)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockBreak();
}
