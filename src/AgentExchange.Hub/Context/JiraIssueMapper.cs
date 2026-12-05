using AgentExchange.Contracts;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentExchange.Hub.Context;

/// <summary>A Jira issue reduced to what a work item holds; text already bounded Markdown.</summary>
public sealed record TrackerIssue(
    string Key,
    string Summary,
    string? Description,
    IReadOnlyList<string> AcceptanceCriteria,
    string? Status,
    string? Priority,
    string? IssueType,
    string? Url,
    DateTimeOffset? Updated,
    string? StatusCategory = null,
    string? EpicKey = null,
    IReadOnlyList<string>? BlockedBy = null,
    IReadOnlyList<string>? Roles = null,
    string? Supervision = null);

/// <summary>
/// Maps a Jira REST v3 issue (<c>{ key, fields: { summary, description (ADF), status, priority, issuetype,
/// updated, … } }</c>) to a <see cref="TrackerIssue"/>. Acceptance criteria come from the configured field (ADF,
/// string or string array) or, failing that, from an "Acceptance criteria" heading (or bold label paragraph) in
/// the description; in the latter case that section is removed from the description to avoid repeating it.
/// </summary>
public static partial class JiraIssueMapper
{
    public const int MaxDescriptionChars = 16 * 1024;
    public const int MaxCriteria = 30;
    public const int MaxCriterionChars = 500;
    public const int MaxSummaryChars = 500;
    public const int MaxLinks = 50;

    public static IReadOnlyList<string> Fields(JiraSettings settings)
    {
        var fields = new List<string> { "summary", "description", "status", "priority", "issuetype", "updated", "parent", "issuelinks", "labels" };
        if (!string.IsNullOrWhiteSpace(settings.AcceptanceCriteriaField))
        {
            fields.Add(settings.AcceptanceCriteriaField.Trim());
        }

        return fields;
    }

    public static TrackerIssue? Map(JsonElement issue, JiraSettings settings, string? baseUrl)
    {
        if (issue.ValueKind != JsonValueKind.Object
            || Str(issue, "key") is not { Length: > 0 and <= 100 } key
            || !issue.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var summary = AdfMarkdown.OneLine(Str(fields, "summary") ?? key);
        if (summary.Length > MaxSummaryChars)
        {
            summary = summary[..(MaxSummaryChars - 1)] + "…";
        }

        IReadOnlyList<string> criteria = [];
        if (settings.AcceptanceCriteriaField is { Length: > 0 } acField
            && fields.TryGetProperty(acField.Trim(), out var acValue))
        {
            criteria = CriteriaFromField(acValue);
        }

        string? description = null;
        if (fields.TryGetProperty("description", out var descriptionValue))
        {
            if (descriptionValue.ValueKind == JsonValueKind.Object)
            {
                var blocks = AdfMarkdown.Content(descriptionValue).ToList();
                if (criteria.Count == 0 && ExtractSection(blocks) is { } section)
                {
                    criteria = section.Criteria;
                    blocks = section.Remaining;
                }

                description = AdfMarkdown.Convert(blocks, MaxDescriptionChars, out _);
            }
            else if (descriptionValue.ValueKind == JsonValueKind.String)
            {
                // Some fixtures and older APIs return plain text.
                description = BoundedText.Cap(descriptionValue.GetString() ?? string.Empty, MaxDescriptionChars, out _);
            }
        }

        var url = baseUrl is null ? null : baseUrl.TrimEnd('/') + "/browse/" + Uri.EscapeDataString(key);
        return new TrackerIssue(
            key,
            summary,
            string.IsNullOrWhiteSpace(description) ? null : description,
            criteria,
            Cap(Named(fields, "status"), 100),
            Cap(Named(fields, "priority"), 100),
            Cap(Named(fields, "issuetype"), 100),
            url,
            DateTimeOffset.TryParse(Str(fields, "updated"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var updated) ? updated.ToUniversalTime() : null,
            StatusCategory(fields),
            fields.TryGetProperty("parent", out var parent) && parent.ValueKind == JsonValueKind.Object && Key(parent) is { } epic ? epic : null,
            BlockedBy(fields),
            Roles(fields, settings.RoleLabelPrefix),
            Supervision(fields));
    }

    /// <summary>
    /// The item's own level from the labels <c>aex-supervised</c> / <c>aex-autonomous</c> (ADR-0008); when both are
    /// present the stricter wins. Null when neither is.
    /// </summary>
    public static string? Supervision(JsonElement fields)
    {
        if (!fields.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var names = labels.EnumerateArray().Select(l => l.ValueKind == JsonValueKind.String ? l.GetString() : null).OfType<string>().ToList();
        return names.Contains(SupervisionLabels.Supervised, StringComparer.OrdinalIgnoreCase) ? SupervisionLevels.Supervised
            : names.Contains(SupervisionLabels.Autonomous, StringComparer.OrdinalIgnoreCase) ? SupervisionLevels.Autonomous
            : null;
    }

    /// <summary><c>status.statusCategory.key</c> (new, indeterminate, done), when present.</summary>
    public static string? StatusCategory(JsonElement fields) =>
        fields.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.Object
        && status.TryGetProperty("statusCategory", out var category) && category.ValueKind == JsonValueKind.Object
        && Str(category, "key") is { } key && key is Contracts.StatusCategories.ToDo or Contracts.StatusCategories.InProgress or Contracts.StatusCategories.Done
            ? key
            : null;

    /// <summary>
    /// Keys this issue "is blocked by": links of type <c>Blocks</c> where the other issue is the inward one (on issue
    /// B, "A blocks B" appears as <c>{ type: Blocks, inwardIssue: A }</c>).
    /// </summary>
    public static IReadOnlyList<string> BlockedBy(JsonElement fields)
    {
        if (!fields.TryGetProperty("issuelinks", out var links) || links.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return links.EnumerateArray()
            .Where(l => l.ValueKind == JsonValueKind.Object
                && l.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.Object
                && string.Equals(Str(type, "name"), "Blocks", StringComparison.OrdinalIgnoreCase))
            .Select(l => l.TryGetProperty("inwardIssue", out var inward) && inward.ValueKind == JsonValueKind.Object ? Key(inward) : null)
            .OfType<string>()
            .Distinct(StringComparer.Ordinal)
            .Take(MaxLinks)
            .ToList();
    }

    /// <summary>Labels starting with the role prefix, without it: <c>role-backend</c> → <c>backend</c>.</summary>
    public static IReadOnlyList<string> Roles(JsonElement fields, string? prefix)
    {
        if (string.IsNullOrEmpty(prefix) || !fields.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return labels.EnumerateArray()
            .Select(l => l.ValueKind == JsonValueKind.String ? l.GetString() : null)
            .Where(l => l is not null && l.Length > prefix.Length && l.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(l => l![prefix.Length..].ToLowerInvariant())
            .Where(r => r.Length <= 50)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxLinks)
            .ToList();
    }

    private static string? Key(JsonElement issue) => Str(issue, "key") is { Length: > 0 and <= 100 } key ? key : null;

    /// <summary>Criteria held in a dedicated field: ADF (list items, else paragraphs), plain text (lines) or an array.</summary>
    public static IReadOnlyList<string> CriteriaFromField(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Object => Bound(ListItems(AdfMarkdown.Content(value)) is { Count: > 0 } items
            ? items
            : AdfMarkdown.Content(value).Select(AdfMarkdown.PlainLine)),
        JsonValueKind.String => Bound((value.GetString() ?? string.Empty).Split('\n')),
        JsonValueKind.Array => Bound(value.EnumerateArray().Select(v => v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty)),
        _ => [],
    };

    /// <summary>
    /// Finds an "Acceptance criteria" heading (or a paragraph that is only that label) and returns the criteria
    /// under it plus the description without that section, or null when there is none.
    /// </summary>
    public static (IReadOnlyList<string> Criteria, List<JsonElement> Remaining)? ExtractSection(List<JsonElement> blocks)
    {
        for (var i = 0; i < blocks.Count; i++)
        {
            var type = AdfMarkdown.NodeType(blocks[i]);
            if (type is not ("heading" or "paragraph") || !IsCriteriaLabel(AdfMarkdown.PlainLine(blocks[i])))
            {
                continue;
            }

            var level = type == "heading" && int.TryParse(AdfMarkdown.Attr(blocks[i], "level"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? l : 7;
            var end = i + 1;
            while (end < blocks.Count)
            {
                var next = blocks[end];
                var nextType = AdfMarkdown.NodeType(next);
                if (nextType == "heading"
                    && (level == 7 || (int.TryParse(AdfMarkdown.Attr(next, "level"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var nl) ? nl : 1) <= level))
                {
                    break;
                }

                // A label paragraph only owns the lists right after it.
                if (level == 7 && nextType is not ("bulletList" or "orderedList" or "taskList") && end > i + 1)
                {
                    break;
                }

                end++;
            }

            var section = blocks.GetRange(i + 1, end - i - 1);
            var items = ListItems(section);
            var criteria = Bound(items.Count > 0 ? items : section.Select(AdfMarkdown.PlainLine));
            if (criteria.Count == 0)
            {
                continue;
            }

            var remaining = blocks.Take(i).Concat(blocks.Skip(end)).ToList();
            return (criteria, remaining);
        }

        return null;
    }

    private static bool IsCriteriaLabel(string text)
    {
        var label = MarkdownMarks().Replace(text, string.Empty).Trim().TrimEnd(':').Trim();
        return label.Equals("acceptance criteria", StringComparison.OrdinalIgnoreCase)
            || label.Equals("acceptance criterion", StringComparison.OrdinalIgnoreCase)
            || label.Equals("AC", StringComparison.Ordinal);
    }

    private static List<string> ListItems(IEnumerable<JsonElement> blocks)
    {
        var items = new List<string>();
        foreach (var block in blocks)
        {
            switch (AdfMarkdown.NodeType(block))
            {
                case "bulletList" or "orderedList":
                    items.AddRange(AdfMarkdown.Content(block).Select(AdfMarkdown.PlainLine));
                    break;
                case "taskList":
                    items.AddRange(AdfMarkdown.Content(block).Where(t => AdfMarkdown.NodeType(t) == "taskItem").Select(AdfMarkdown.PlainLine));
                    break;
            }
        }

        return items;
    }

    private static List<string> Bound(IEnumerable<string> lines) =>
        lines.Select(l => BulletPrefix().Replace(AdfMarkdown.OneLine(l), string.Empty).Trim())
            .Where(l => l.Length > 0)
            .Select(l => l.Length > MaxCriterionChars ? l[..(MaxCriterionChars - 1)] + "…" : l)
            .Take(MaxCriteria)
            .ToList();

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static string? Named(JsonElement fields, string name) =>
        fields.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Object ? Str(v, "name") : null;

    private static string? Cap(string? value, int max) =>
        value is null ? null : AdfMarkdown.OneLine(value) is var one && one.Length > max ? one[..max] : one;

    [GeneratedRegex(@"^\s*(?:[-*•]|\d+[.)]|\[[ xX]\])\s+")]
    private static partial Regex BulletPrefix();

    [GeneratedRegex(@"[*_#`]")]
    private static partial Regex MarkdownMarks();
}
