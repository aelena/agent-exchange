using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using AgentExchange.Contracts;

namespace AgentExchange.Hub.Context;

/// <summary>
/// One change to the scratchpad, already formatted (ADR-0008 §5). <see cref="Line"/> is the text to insert, or for
/// <c>resolve_question</c> the text appended to the ticked question; <see cref="Question"/> is the question to tick.
/// </summary>
public sealed record ScratchpadEdit(string Op, string Line, string? Question = null);

/// <summary>Why a write could not be made: <see cref="M4b2ErrorCodes.ScratchpadConflict"/> or <see cref="M4b2ErrorCodes.ScratchpadReadOnly"/>.</summary>
public sealed class ScratchpadWriteException(string code, string message, Exception? inner = null) : Exception(message, inner)
{
    public string Code { get; } = code;
}

/// <summary>A scratchpad source that agents may change through the Hub (ADR-0008 §6).</summary>
public interface IScratchpadWriter
{
    /// <summary>Apply the edit to the page as it is now and save it only if the page didn't change meanwhile. Returns the new version.</summary>
    Task<string> ApplyAsync(ScratchpadEdit edit, string author, CancellationToken ct);
}

/// <summary>
/// Pure edits of the page text. Each one only inserts a line, or ticks one open question whose text still matches and
/// appends to that line. Nothing else on the page changes. Sections are found by heading name, case-insensitively.
/// </summary>
public static partial class ScratchpadEdits
{
    public const string DecisionsHeading = "Decisions";
    public const string NotesHeading = "Agent notes";
    public const string QuestionsHeading = "Open questions";

    /// <summary>One line of agent text: no line breaks or control characters, no list or checkbox markers of its own, bounded.</summary>
    public static string CleanLine(string? text, int max = M4b2Routes.MaxLineChars)
    {
        var flat = Whitespace().Replace(new string((text ?? string.Empty).Select(c => char.IsControl(c) ? ' ' : c).ToArray()), " ").Trim();
        flat = LeadingMarker().Replace(flat, string.Empty).Trim();
        return flat.Length <= max ? flat : flat[..max].TrimEnd();
    }

    /// <summary>Question text for matching: no leading <c>- [ ]</c>, whitespace collapsed.</summary>
    public static string NormalizeQuestion(string text) => Whitespace().Replace(LeadingMarker().Replace(text.Trim(), string.Empty), " ").Trim();

    // ---------------------------------------------------------------------------------------------------------------
    // Markdown (the fake source)
    // ---------------------------------------------------------------------------------------------------------------

    public static string ApplyMarkdown(string markdown, ScratchpadEdit edit)
    {
        var newline = markdown.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n').ToList();
        switch (edit.Op)
        {
            case ScratchpadOps.AddDecision:
                AppendToSection(lines, DecisionsHeading, "- " + edit.Line);
                break;
            case ScratchpadOps.AddNote:
                AppendToSection(lines, NotesHeading, "- " + edit.Line);
                break;
            case ScratchpadOps.ResolveQuestion:
                TickMarkdown(lines, edit);
                break;
            default:
                throw new ArgumentException($"Unknown scratchpad operation '{edit.Op}'.", nameof(edit));
        }

        return string.Join(newline, lines);
    }

    private static void AppendToSection(List<string> lines, string heading, string line)
    {
        var start = lines.FindIndex(l => HeadingName(l) is { } name && string.Equals(name, heading, StringComparison.OrdinalIgnoreCase));
        if (start < 0)
        {
            // No such section: add it at the end of the page (insertion only).
            while (lines.Count > 0 && lines[^1].Trim().Length == 0)
            {
                lines.RemoveAt(lines.Count - 1);
            }

            lines.AddRange([string.Empty, "## " + heading, string.Empty, line, string.Empty]);
            return;
        }

        var level = HeadingLevel(lines[start]);
        var end = lines.FindIndex(start + 1, l => HeadingLevel(l) is > 0 and var n && n <= level);
        if (end < 0)
        {
            end = lines.Count;
        }

        // After the section's last list item; else right after the heading (with a blank line between).
        var lastItem = Enumerable.Range(start + 1, end - start - 1).LastOrDefault(i => ListItem().IsMatch(lines[i]), -1);
        if (lastItem >= 0)
        {
            lines.Insert(lastItem + 1, line);
        }
        else
        {
            lines.InsertRange(start + 1, [string.Empty, line]);
        }
    }

    private static void TickMarkdown(List<string> lines, ScratchpadEdit edit)
    {
        var question = NormalizeQuestion(edit.Question ?? string.Empty);
        var open = Enumerable.Range(0, lines.Count).Where(i => OpenTask().Match(lines[i]) is { Success: true } m && NormalizeQuestion(m.Groups[2].Value) == question).ToList();
        if (open.Count == 0)
        {
            var done = lines.Any(l => DoneTask().Match(l) is { Success: true } m && NormalizeQuestion(m.Groups[1].Value).StartsWith(question, StringComparison.Ordinal));
            throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadConflict, done
                ? "That question is already ticked on the scratchpad."
                : "No open question with exactly that text is on the scratchpad any more (it may have been edited or removed). Copy it from workspace_scratchpad.");
        }

        if (open.Count > 1)
        {
            throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadConflict, "More than one open question has that text; a human has to tick it.");
        }

        var match = OpenTask().Match(lines[open[0]]);
        lines[open[0]] = match.Groups[1].Value + "[x] " + match.Groups[2].Value.TrimEnd() + " → " + edit.Line;
    }

    private static int HeadingLevel(string line)
    {
        var trimmed = line.TrimStart();
        var hashes = trimmed.TakeWhile(c => c == '#').Count();
        return hashes is >= 1 and <= 6 && trimmed.Length > hashes && trimmed[hashes] == ' ' ? hashes : 0;
    }

    private static string? HeadingName(string line) =>
        HeadingLevel(line) is > 0 and var n ? line.TrimStart()[n..].Trim().TrimEnd('#').Trim().TrimEnd(':') : null;

    // ---------------------------------------------------------------------------------------------------------------
    // Confluence storage (XHTML)
    // ---------------------------------------------------------------------------------------------------------------

    public static string ApplyStorage(string storage, ScratchpadEdit edit) => edit.Op switch
    {
        ScratchpadOps.AddDecision => AppendStorageItem(storage, DecisionsHeading, edit.Line),
        ScratchpadOps.AddNote => AppendStorageItem(storage, NotesHeading, edit.Line),
        ScratchpadOps.ResolveQuestion => TickStorage(storage, edit),
        _ => throw new ArgumentException($"Unknown scratchpad operation '{edit.Op}'.", nameof(edit)),
    };

    private static string AppendStorageItem(string storage, string heading, string line)
    {
        var item = "<li>" + Escape(line) + "</li>";
        var headings = StorageHeading().Matches(storage);
        var target = headings.FirstOrDefault(h => string.Equals(InnerText(h.Groups[2].Value).TrimEnd(':'), heading, StringComparison.OrdinalIgnoreCase));
        if (target is null)
        {
            return storage + "<h2>" + Escape(heading) + "</h2><ul>" + item + "</ul>";
        }

        var level = target.Groups[1].Value[0] - '0';
        var sectionStart = target.Index + target.Length;
        var next = headings.FirstOrDefault(h => h.Index > target.Index && h.Groups[1].Value[0] - '0' <= level);
        var sectionEnd = next?.Index ?? storage.Length;
        var section = storage[sectionStart..sectionEnd];

        // The section's first top-level list: insert before its matching </ul>.
        var open = section.IndexOf("<ul", StringComparison.OrdinalIgnoreCase);
        if (open >= 0 && MatchingClose(section, open) is { } close)
        {
            return storage.Insert(sectionStart + close, item);
        }

        return storage.Insert(sectionStart, "<ul>" + item + "</ul>");
    }

    private static int? MatchingClose(string text, int openIndex)
    {
        var depth = 0;
        foreach (Match tag in ListTag().Matches(text, openIndex))
        {
            depth += tag.Value.StartsWith("</", StringComparison.Ordinal) ? -1 : 1;
            if (depth == 0)
            {
                return tag.Index;
            }
        }

        return null;
    }

    private static string TickStorage(string storage, ScratchpadEdit edit)
    {
        var question = NormalizeQuestion(edit.Question ?? string.Empty);
        var tasks = StorageTask().Matches(storage)
            .Where(t => TaskStatus().Match(t.Value) is { Success: true } s && s.Groups[1].Value.Trim() == "incomplete"
                && TaskBody().Match(t.Value) is { Success: true } b && NormalizeQuestion(BodyText(b.Groups[1].Value)) == question)
            .ToList();
        if (tasks.Count != 1)
        {
            throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadConflict, tasks.Count == 0
                ? "No open task with exactly that text is on the page any more (it may have been edited, ticked or removed)."
                : "More than one open task has that text; a human has to tick it.");
        }

        var task = tasks[0].Value;
        var ticked = TaskStatus().Replace(task, "<ac:task-status>complete</ac:task-status>", 1);
        var bodyClose = ticked.LastIndexOf("</ac:task-body>", StringComparison.Ordinal);
        var addition = " → " + Escape(edit.Line);
        var lastParagraph = ticked.LastIndexOf("</p>", bodyClose, StringComparison.Ordinal);
        ticked = lastParagraph > ticked.IndexOf("<ac:task-body>", StringComparison.Ordinal)
            ? ticked.Insert(lastParagraph, addition)
            : ticked.Insert(bodyClose, addition);
        return storage[..tasks[0].Index] + ticked + storage[(tasks[0].Index + tasks[0].Length)..];
    }

    /// <summary>The task body as agents see it in the Markdown snapshot.</summary>
    private static string BodyText(string bodyStorage) =>
        string.Join(' ', StorageMarkdown.Convert(bodyStorage, StorageMarkdown.MaxBytes, out _).Split('\n').Where(l => l.Trim().Length > 0));

    private static string InnerText(string html) => WebUtility.HtmlDecode(Tag().Replace(html, string.Empty)).Trim();

    private static string Escape(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            sb.Append(c switch { '&' => "&amp;", '<' => "&lt;", '>' => "&gt;", '"' => "&quot;", _ => c.ToString() });
        }

        return sb.ToString();
    }

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();

    [GeneratedRegex(@"^(?:[-*+]\s+)?(?:\[[ xX]\]\s*)?")]
    private static partial Regex LeadingMarker();

    [GeneratedRegex(@"^\s*[-*+]\s+")]
    private static partial Regex ListItem();

    [GeneratedRegex(@"^(\s*[-*+]\s+)\[ \]\s+(.*)$")]
    private static partial Regex OpenTask();

    [GeneratedRegex(@"^\s*[-*+]\s+\[[xX]\]\s+(.*)$")]
    private static partial Regex DoneTask();

    [GeneratedRegex(@"<h([1-6])(?:\s[^>]*)?>(.*?)</h\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StorageHeading();

    [GeneratedRegex(@"</?ul(?:\s[^>]*)?>", RegexOptions.IgnoreCase)]
    private static partial Regex ListTag();

    [GeneratedRegex(@"<ac:task>.*?</ac:task>", RegexOptions.Singleline)]
    private static partial Regex StorageTask();

    [GeneratedRegex(@"<ac:task-status>(.*?)</ac:task-status>", RegexOptions.Singleline)]
    private static partial Regex TaskStatus();

    [GeneratedRegex(@"<ac:task-body>(.*?)</ac:task-body>", RegexOptions.Singleline)]
    private static partial Regex TaskBody();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tag();
}
