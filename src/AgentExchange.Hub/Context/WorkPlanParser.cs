using AgentExchange.Contracts;
using System.Text.RegularExpressions;

namespace AgentExchange.Hub.Context;

/// <summary>One row of the scratchpad's work plan (ADR-0007). <see cref="Rank"/> is the row's position (1-based).</summary>
public sealed record PlanRow(
    string Key,
    string? Title,
    IReadOnlyList<string> Roles,
    string? AgentId,
    IReadOnlyList<string> DependsOn,
    string? EpicKey,
    int Rank,
    string? Supervision = null);

public sealed record WorkPlan(IReadOnlyList<PlanRow> Rows, IReadOnlyList<string> Problems, bool Found);

/// <summary>
/// Reads the scratchpad's <c>## Work plan</c> section: the first Markdown table under a heading named "Work plan"
/// (any level, any case). Columns are found by header name, so their order and extra columns don't matter:
/// <list type="bullet">
/// <item><b>Key</b> (also Item, Story, Issue): the first work-item key in the cell, e.g. <c>DEMO-142</c>. Required.</item>
/// <item><b>Title</b> (Summary): used only for items Jira doesn't have.</item>
/// <item><b>Role</b> (Roles): comma, slash or space separated, e.g. <c>backend</c>.</item>
/// <item><b>Agent</b> (Assignee): a runtime agent id such as <c>demo/claude-b</c>.</item>
/// <item><b>Depends on</b> (Depends, Blocked by, After): every key in the cell.</item>
/// <item><b>Epic</b> (Parent): the epic's key.</item>
/// <item><b>Supervision</b> (Autonomy): <c>supervised</c> or <c>autonomous</c>, the item's own level (ADR-0008).</item>
/// </list>
/// Rows without a key are reported in <see cref="WorkPlan.Problems"/>, never silently dropped.
/// </summary>
public static partial class WorkPlanParser
{
    public const int MaxRows = 200;
    public const int MaxProblems = 20;

    public static WorkPlan Parse(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return new WorkPlan([], [], false);
        }

        var lines = markdown.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var start = Array.FindIndex(lines, l => Heading().Match(l) is { Success: true } m && IsPlanHeading(m.Groups[2].Value));
        if (start < 0)
        {
            return new WorkPlan([], [], false);
        }

        var level = Heading().Match(lines[start]).Groups[1].Value.Length;
        var table = new List<string>();
        for (var i = start + 1; i < lines.Length; i++)
        {
            if (Heading().Match(lines[i]) is { Success: true } h && h.Groups[1].Value.Length <= level)
            {
                break;
            }

            var line = lines[i].Trim();
            if (line.StartsWith('|'))
            {
                table.Add(line);
            }
            else if (table.Count > 0)
            {
                break; // the first table only
            }
        }

        var problems = new List<string>();
        if (table.Count < 2)
        {
            problems.Add("The Work plan section has no table.");
            return new WorkPlan([], problems, true);
        }

        var header = Cells(table[0]).Select(c => c.ToLowerInvariant()).ToList();
        var key = Column(header, "key", "item", "story", "issue", "work item");
        var title = Column(header, "title", "summary");
        var role = Column(header, "role", "roles");
        var agent = Column(header, "agent", "assignee", "agent id");
        var depends = Column(header, "depends on", "depends", "blocked by", "after", "dependencies");
        var epic = Column(header, "epic", "parent");
        var supervision = Column(header, "supervision", "autonomy", "oversight");
        if (key < 0)
        {
            problems.Add("The Work plan table has no Key column.");
            return new WorkPlan([], problems, true);
        }

        var rows = new List<PlanRow>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in table.Skip(1).Where(l => !Separator().IsMatch(l)))
        {
            var cells = Cells(line);
            var rowKey = Keys(Cell(cells, key)).FirstOrDefault();
            if (rowKey is null)
            {
                Problem(problems, $"Row without a work-item key: {Shorten(line)}");
                continue;
            }

            if (!seen.Add(rowKey))
            {
                Problem(problems, $"{rowKey} appears more than once; the first row is used.");
                continue;
            }

            var agentId = Clean(Cell(cells, agent));
            if (agentId is not null && !AgentId().IsMatch(agentId))
            {
                Problem(problems, $"{rowKey}: '{Shorten(agentId)}' is not an agent id (expected e.g. demo/claude-b).");
                agentId = null;
            }

            var levelText = Clean(Cell(cells, supervision));
            var rowLevel = SupervisionLevels.Parse(levelText);
            if (levelText is not null && rowLevel is null)
            {
                Problem(problems, $"{rowKey}: supervision '{Shorten(levelText)}' is not supervised or autonomous.");
            }

            rows.Add(new PlanRow(
                rowKey,
                Clean(Cell(cells, title)) is { } t ? Shorten(t, 500) : null,
                Words(Cell(cells, role)),
                agentId,
                Keys(Cell(cells, depends)).Where(k => k != rowKey).Distinct(StringComparer.Ordinal).ToList(),
                Keys(Cell(cells, epic)).FirstOrDefault(),
                rows.Count + 1,
                rowLevel));
            if (rows.Count >= MaxRows)
            {
                Problem(problems, $"Only the first {MaxRows} rows are used.");
                break;
            }
        }

        return new WorkPlan(rows, problems, true);
    }

    private static bool IsPlanHeading(string text) =>
        Normalize(text) is "work plan" or "workplan" or "plan" or "work plan and dependencies";

    private static string Normalize(string text) => MarkdownMarks().Replace(text, string.Empty).Trim().TrimEnd(':').ToLowerInvariant();

    private static List<string> Cells(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|'))
        {
            trimmed = trimmed[1..];
        }

        if (trimmed.EndsWith('|'))
        {
            trimmed = trimmed[..^1];
        }

        return trimmed.Split('|').Select(c => c.Trim()).ToList();
    }

    private static int Column(List<string> header, params string[] names) =>
        header.FindIndex(h => names.Contains(Normalize(h), StringComparer.Ordinal));

    private static string Cell(List<string> cells, int index) => index >= 0 && index < cells.Count ? cells[index] : string.Empty;

    private static string? Clean(string cell)
    {
        var value = MarkdownMarks().Replace(cell, string.Empty).Trim();
        return value.Length == 0 || value is "-" or "—" or "–" or "n/a" or "none" ? null : value;
    }

    private static List<string> Keys(string cell) => WorkKey().Matches(cell).Select(m => m.Value).ToList();

    private static List<string> Words(string cell) =>
        Clean(cell) is { } value
            ? value.Split([',', '/', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(w => w.ToLowerInvariant())
                .Where(w => w.Length <= 50)
                .Distinct(StringComparer.Ordinal)
                .ToList()
            : [];

    private static void Problem(List<string> problems, string text)
    {
        if (problems.Count < MaxProblems)
        {
            problems.Add(text);
        }
    }

    private static string Shorten(string text, int max = 80) => text.Length <= max ? text : text[..(max - 1)] + "…";

    [GeneratedRegex(@"^\s{0,3}(#{1,6})\s+(.+?)\s*#*\s*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^\|?\s*:?-{2,}")]
    private static partial Regex Separator();

    [GeneratedRegex(@"\b[A-Z][A-Z0-9_]{0,19}-\d{1,9}\b")]
    private static partial Regex WorkKey();

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._-]*/[a-z0-9][a-z0-9._-]*$", RegexOptions.IgnoreCase)]
    private static partial Regex AgentId();

    [GeneratedRegex(@"[*_`]")]
    private static partial Regex MarkdownMarks();
}
