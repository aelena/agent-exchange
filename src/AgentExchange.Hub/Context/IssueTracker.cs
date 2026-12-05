using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentExchange.Hub.Context;

/// <summary>
/// Access to an issue tracker (ADR-0005). The only write is a comment from an agent (<c>jira_comment</c>);
/// implementations never transition, assign or edit issues.
/// </summary>
public interface IIssueTrackerAdapter
{
    /// <summary>Base URL used for issue links (never carries credentials); null when unknown.</summary>
    string? BaseUrl { get; }

    /// <summary>Every issue matching the configured query, up to the configured maximum.</summary>
    Task<IReadOnlyList<TrackerIssue>> SearchAsync(CancellationToken ct);

    /// <summary>One issue by key, or null when it does not exist.</summary>
    Task<TrackerIssue?> GetIssueAsync(string key, CancellationToken ct);

    /// <summary>Post a comment on an issue, attributed to an agent. Never retried after it may have been applied.</summary>
    Task<TrackerComment> AddCommentAsync(string key, string author, string text, CancellationToken ct);
}

/// <summary>A posted comment: the tracker's id and, when known, a link to it.</summary>
public sealed record TrackerComment(string Id, string? Url);

/// <summary>Comment bodies in Atlassian Document Format: an attribution line, then one paragraph per block of text.</summary>
public static class JiraCommentBody
{
    public static string ToAdf(string author, string text)
    {
        var content = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "paragraph",
                ["content"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = author + " (agent, via AgentExchange):",
                        ["marks"] = new JsonArray { new JsonObject { ["type"] = "strong" } },
                    },
                },
            },
        };

        var blocks = text.Replace("\r\n", "\n").Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var block in blocks)
        {
            var inline = new JsonArray();
            var lines = block.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    inline.Add(new JsonObject { ["type"] = "hardBreak" });
                }

                if (lines[i].Length > 0)
                {
                    inline.Add(new JsonObject { ["type"] = "text", ["text"] = lines[i] });
                }
            }

            content.Add(new JsonObject { ["type"] = "paragraph", ["content"] = inline });
        }

        return new JsonObject { ["body"] = new JsonObject { ["type"] = "doc", ["version"] = 1, ["content"] = content } }.ToJsonString();
    }
}

/// <summary>
/// Jira Cloud REST v3: <c>POST /rest/api/3/search/jql</c> with <c>jql</c>, <c>fields</c>, <c>maxResults</c> and
/// <c>nextPageToken</c> paging, and <c>GET /rest/api/3/issue/{key}</c>.
/// </summary>
public sealed class JiraCloudAdapter(AtlassianHttp http, JiraSettings settings) : IIssueTrackerAdapter
{
    public const string SearchPath = "/rest/api/3/search/jql";
    public const string IssuePath = "/rest/api/3/issue/";
    public const string MyselfPath = "/rest/api/3/myself";
    private const int PageSize = 100;
    private const int MaxPages = 100;

    public string? BaseUrl { get; } = ContextValidation.SafeBaseUrl(settings.BaseUrl);

    public async Task<IReadOnlyList<TrackerIssue>> SearchAsync(CancellationToken ct)
    {
        var baseUrl = BaseUrl ?? throw new SourceFetchException("Jira BaseUrl is not valid.");
        var fields = JiraIssueMapper.Fields(settings);
        var issues = new List<TrackerIssue>();
        var max = Math.Max(1, settings.MaxIssues);
        string? pageToken = null;
        for (var page = 0; page < MaxPages && issues.Count < max; page++)
        {
            var body = new JsonObject
            {
                ["jql"] = settings.EffectiveJql(),
                ["fields"] = new JsonArray([.. fields.Select(f => (JsonNode)f)]),
                ["maxResults"] = Math.Min(PageSize, max - issues.Count),
            };
            if (pageToken is not null)
            {
                body["nextPageToken"] = pageToken;
            }

            var json = body.ToJsonString();
            var text = await http.SendAsync(
                () => new HttpRequestMessage(HttpMethod.Post, new Uri(baseUrl + SearchPath))
                {
                    Content = new StringContent(json, Encoding.UTF8, "application/json"),
                },
                "Jira", ct);

            using var doc = Parse(text);
            if (doc.RootElement.TryGetProperty("issues", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                issues.AddRange(list.EnumerateArray().Select(i => JiraIssueMapper.Map(i, settings, baseUrl)).OfType<TrackerIssue>());
            }

            var isLast = doc.RootElement.TryGetProperty("isLast", out var last) && last.ValueKind == JsonValueKind.True;
            pageToken = doc.RootElement.TryGetProperty("nextPageToken", out var next) && next.ValueKind == JsonValueKind.String ? next.GetString() : null;
            if (isLast || string.IsNullOrEmpty(pageToken))
            {
                break;
            }
        }

        if (issues.Count == 0)
        {
            await RequireAcceptedCredentialsAsync(baseUrl, ct);
        }

        return issues.Take(max).ToList();
    }

    /// <summary>
    /// Atlassian Cloud treats a rejected API token as an anonymous request: a search then answers <c>200</c> with no
    /// issues instead of <c>401</c>, so a typo in the token would look like an empty project. An empty result is
    /// therefore confirmed with <c>GET /rest/api/3/myself</c>, which anonymous requests cannot pass. Any answer other
    /// than <c>401</c> keeps the empty result (the project may simply be empty).
    /// </summary>
    private async Task RequireAcceptedCredentialsAsync(string baseUrl, CancellationToken ct)
    {
        try
        {
            await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl + MyselfPath)), "Jira", ct);
        }
        catch (SourceFetchException ex) when (ex.Status == System.Net.HttpStatusCode.Unauthorized)
        {
            throw new SourceFetchException(
                "Jira returned no issues and treats the request as anonymous (401 on /rest/api/3/myself): check Email and the API token.",
                status: System.Net.HttpStatusCode.Unauthorized);
        }
        catch (SourceFetchException)
        {
            // Not a credential problem (or undecidable): the search itself succeeded, keep its empty result.
        }
    }

    public async Task<TrackerIssue?> GetIssueAsync(string key, CancellationToken ct)
    {
        var baseUrl = BaseUrl ?? throw new SourceFetchException("Jira BaseUrl is not valid.");
        var query = "?fields=" + Uri.EscapeDataString(string.Join(',', JiraIssueMapper.Fields(settings)));
        try
        {
            var text = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(baseUrl + IssuePath + Uri.EscapeDataString(key) + query)), "Jira", ct);
            using var doc = Parse(text);
            return JiraIssueMapper.Map(doc.RootElement, settings, baseUrl);
        }
        catch (SourceFetchException ex) when (ex.Status == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
    }

    public async Task<TrackerComment> AddCommentAsync(string key, string author, string text, CancellationToken ct)
    {
        var baseUrl = BaseUrl ?? throw new SourceFetchException("Jira BaseUrl is not valid.");
        var body = JiraCommentBody.ToAdf(author, text);
        var answer = await http.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Post, new Uri(baseUrl + IssuePath + Uri.EscapeDataString(key) + CommentSuffix))
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json"),
            },
            "Jira", ct, retrySafe: false);
        using var doc = Parse(answer);
        var id = doc.RootElement.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        if (string.IsNullOrEmpty(id))
        {
            throw new SourceFetchException("Jira accepted the comment but returned no id.");
        }

        return new TrackerComment(id, $"{baseUrl}/browse/{Uri.EscapeDataString(key)}?focusedCommentId={Uri.EscapeDataString(id)}");
    }

    public const string CommentSuffix = "/comment";

    private static JsonDocument Parse(string text)
    {
        try
        {
            return JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 256 });
        }
        catch (JsonException)
        {
            throw new SourceFetchException("Jira returned a response that is not JSON.");
        }
    }
}

/// <summary>
/// Fake tracker for demos and CI: a fixture file shaped like a Jira search response (<c>{ "issues": [ … ] }</c>,
/// descriptions in ADF), read on every sync so edits are picked up by a reload. Optional top-level
/// <c>"jql"</c>-style filtering is limited to the configured project keys.
/// </summary>
public sealed class FakeJiraAdapter(string fixturePath, JiraSettings settings, string? commentsPath = null) : IIssueTrackerAdapter
{
    public string? BaseUrl { get; } = ContextValidation.SafeBaseUrl(settings.BaseUrl);

    public async Task<IReadOnlyList<TrackerIssue>> SearchAsync(CancellationToken ct)
    {
        using var doc = await LoadAsync(ct);
        var root = doc.RootElement;
        var list = root.ValueKind == JsonValueKind.Array
            ? root
            : root.TryGetProperty("issues", out var issues) && issues.ValueKind == JsonValueKind.Array
                ? issues
                : throw new SourceFetchException("Jira fixture has no 'issues' array.");
        var keys = settings.Keys().Select(k => k + "-").ToList();
        return list.EnumerateArray()
            .Select(i => JiraIssueMapper.Map(i, settings, BaseUrl))
            .OfType<TrackerIssue>()
            .Where(i => keys.Count == 0 || keys.Any(k => i.Key.StartsWith(k, StringComparison.OrdinalIgnoreCase)))
            .Take(Math.Max(1, settings.MaxIssues))
            .ToList();
    }

    public async Task<TrackerIssue?> GetIssueAsync(string key, CancellationToken ct) =>
        (await SearchAsync(ct)).FirstOrDefault(i => string.Equals(i.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>Appends the comment to <see cref="JiraSettings.CommentsPath"/> (resolved by the caller) as one JSON line.</summary>
    public async Task<TrackerComment> AddCommentAsync(string key, string author, string text, CancellationToken ct)
    {
        var id = "fake-" + Guid.CreateVersion7().ToString("N")[..12];
        if (commentsPath is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(commentsPath))!);
            var line = new JsonObject { ["id"] = id, ["key"] = key, ["author"] = author, ["text"] = text, ["at"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture) };
            await File.AppendAllTextAsync(commentsPath, line.ToJsonString() + "\n", ct);
        }

        return new TrackerComment(id, BaseUrl is null ? null : $"{BaseUrl}/browse/{Uri.EscapeDataString(key)}?focusedCommentId={id}");
    }

    private async Task<JsonDocument> LoadAsync(CancellationToken ct)
    {
        try
        {
            await using var stream = File.OpenRead(fixturePath);
            return await JsonDocument.ParseAsync(stream, new JsonDocumentOptions { MaxDepth = 256, CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SourceFetchException("Jira fixture could not be read: " + Path.GetFileName(fixturePath), ex);
        }
        catch (JsonException ex)
        {
            throw new SourceFetchException(string.Create(CultureInfo.InvariantCulture, $"Jira fixture is not valid JSON (line {ex.LineNumber + 1})."), ex);
        }
    }
}
