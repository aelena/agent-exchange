using AgentExchange.Contracts;

namespace AgentExchange.Hub.Context;

/// <summary>
/// Per-workspace context sources (ADR-0005), bound from the configuration root section <c>Workspaces</c>:
/// <c>Workspaces:{slug}:DisplayName</c>, <c>Workspaces:{slug}:Jira</c>, <c>Workspaces:{slug}:Scratchpad</c>.
/// Read through <c>IOptionsMonitor</c> so a reload picks up edits. Secrets are never in here: only the
/// <em>name</em> of the environment variable that holds the API token.
/// </summary>
public sealed class WorkspaceContextOptions
{
    public const string Section = "Workspaces";

    public Dictionary<string, WorkspaceContextSettings> Workspaces { get; set; } = new(StringComparer.Ordinal);

    public WorkspaceContextSettings For(string slug) =>
        Workspaces.TryGetValue(slug, out var settings) ? settings : new WorkspaceContextSettings();
}

public sealed class WorkspaceContextSettings
{
    /// <summary>Shown to agents by <c>workspace_info</c>; defaults to the workspace's display name in the Hub database.</summary>
    public string? DisplayName { get; set; }

    /// <summary>
    /// Supervision level until a human changes it in the chat room (ADR-0008): <c>supervised</c> (default) or
    /// <c>autonomous</c>.
    /// </summary>
    public string? Supervision { get; set; }

    public JiraSettings Jira { get; set; } = new();

    public ScratchpadSettings Scratchpad { get; set; } = new();
}

public static class SourceModes
{
    public const string Off = "off";
    public const string Fake = "fake";
    public const string Cloud = "cloud";

    public static string Normalize(string? mode) => string.IsNullOrWhiteSpace(mode) ? Off : mode.Trim().ToLowerInvariant();
}

public sealed class JiraSettings
{
    /// <summary><c>off</c> (default), <c>fake</c> (fixture file) or <c>cloud</c> (Jira Cloud REST v3).</summary>
    public string Mode { get; set; } = SourceModes.Off;

    /// <summary>Site root, e.g. <c>https://example.atlassian.net</c>. Used for API calls (cloud) and issue links (both modes).</summary>
    public string? BaseUrl { get; set; }

    /// <summary>Atlassian account email for Basic auth (cloud). Never shown to agents.</summary>
    public string? Email { get; set; }

    /// <summary>Name of the environment variable holding the API token (cloud).</summary>
    public string? ApiTokenEnv { get; set; }

    /// <summary>
    /// Project keys; also the default query (<c>project in (…) ORDER BY updated DESC</c>) when <see cref="Jql"/> is empty.
    /// An entry may hold several keys separated by commas (<c>"ENG, OPS"</c>), so one environment variable can name them
    /// all. Read them through <see cref="Keys"/>.
    /// </summary>
    public string[] ProjectKeys { get; set; } = [];

    /// <summary><see cref="ProjectKeys"/> split on commas, trimmed, blanks and duplicates removed.</summary>
    public IReadOnlyList<string> Keys() =>
        ProjectKeys.SelectMany(k => (k ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

    public string? Jql { get; set; }

    /// <summary>Custom field holding acceptance criteria (e.g. <c>customfield_10042</c>). Without it, an "Acceptance criteria" heading in the description is used.</summary>
    public string? AcceptanceCriteriaField { get; set; }

    /// <summary>Fixture for <c>fake</c> mode: a Jira search response (<c>{ "issues": [ … ] }</c>). Relative paths resolve against the settings file's directory.</summary>
    public string? FixturePath { get; set; }

    public int SyncMinutes { get; set; } = 10;

    /// <summary>Labels starting with this prefix name roles (ADR-0007): <c>role-backend</c> → role <c>backend</c>. Empty disables.</summary>
    public string RoleLabelPrefix { get; set; } = "role-";

    /// <summary>Upper bound on issues synced per run.</summary>
    public int MaxIssues { get; set; } = 500;

    /// <summary>Whether agents may comment on the issues behind work items (<c>jira_comment</c>). They never transition them.</summary>
    public bool AgentComments { get; set; } = true;

    /// <summary><c>fake</c> mode only: agents' comments are appended here as JSON lines. Without it they are only audited.</summary>
    public string? CommentsPath { get; set; }

    public string EffectiveJql() =>
        !string.IsNullOrWhiteSpace(Jql)
            ? Jql.Trim()
            : $"project in ({string.Join(", ", Keys())}) ORDER BY updated DESC";
}

public sealed class ScratchpadSettings
{
    /// <summary><c>off</c> (default), <c>fake</c> (Markdown file) or <c>cloud</c> (Confluence Cloud REST v2).</summary>
    public string Mode { get; set; } = SourceModes.Off;

    /// <summary>Site root, e.g. <c>https://example.atlassian.net</c> (a trailing <c>/wiki</c> is accepted).</summary>
    public string? BaseUrl { get; set; }

    public string? PageId { get; set; }

    public string? Email { get; set; }

    public string? ApiTokenEnv { get; set; }

    /// <summary>Markdown file for <c>fake</c> mode. Relative paths resolve against the settings file's directory.</summary>
    public string? FixturePath { get; set; }

    /// <summary>
    /// <c>fake</c> mode: where agents' changes are written (ADR-0008), seeded from <see cref="FixturePath"/> on the first
    /// write and read from then on. Without it the fake is read-only; the fixture itself is never written.
    /// </summary>
    public string? WorkingCopyPath { get; set; }

    /// <summary>Whether agents may change the page through <c>scratchpad_update</c> (ADR-0008). Cloud writes need a token with write access.</summary>
    public bool AgentWrites { get; set; } = true;

    public int RefreshMinutes { get; set; } = 5;

    /// <summary>Overrides the page title shown to agents.</summary>
    public string? Title { get; set; }
}

/// <summary>Where relative fixture paths are resolved: the <c>--settings</c> file's directory, else the content root.</summary>
public sealed record ContextPaths(string BaseDirectory)
{
    public string Resolve(string path) => Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(BaseDirectory, path));
}

/// <summary>Startup/reload validation. Errors become the source's status <c>error</c>; the Hub still starts.</summary>
public static class ContextValidation
{
    public static string? Validate(JiraSettings jira, ContextPaths paths)
    {
        var mode = SourceModes.Normalize(jira.Mode);
        switch (mode)
        {
            case SourceModes.Off:
                return null;
            case SourceModes.Fake:
                return FixtureError(jira.FixturePath, paths) ?? (jira.BaseUrl is null ? null : UrlError(jira.BaseUrl, "Jira BaseUrl"));
            case SourceModes.Cloud:
                if (UrlError(jira.BaseUrl, "Jira BaseUrl") is { } urlError)
                {
                    return urlError;
                }

                if (jira.Keys().Count == 0 && string.IsNullOrWhiteSpace(jira.Jql))
                {
                    return "Jira needs ProjectKeys or Jql.";
                }

                return CredentialError(jira.Email, jira.ApiTokenEnv, "Jira");
            default:
                return $"Unknown Jira Mode '{jira.Mode}' (use off, fake or cloud).";
        }
    }

    public static string? Validate(ScratchpadSettings pad, ContextPaths paths)
    {
        var mode = SourceModes.Normalize(pad.Mode);
        switch (mode)
        {
            case SourceModes.Off:
                return null;
            case SourceModes.Fake:
                return FixtureError(pad.FixturePath, paths);
            case SourceModes.Cloud:
                if (UrlError(pad.BaseUrl, "Scratchpad BaseUrl") is { } urlError)
                {
                    return urlError;
                }

                if (string.IsNullOrWhiteSpace(pad.PageId) || !pad.PageId.Trim().All(char.IsAsciiDigit))
                {
                    return "Scratchpad PageId must be the numeric Confluence page id.";
                }

                return CredentialError(pad.Email, pad.ApiTokenEnv, "Scratchpad");
            default:
                return $"Unknown Scratchpad Mode '{pad.Mode}' (use off, fake or cloud).";
        }
    }

    /// <summary>A base URL that is safe to show to agents and to call: absolute, https (http only for loopback), no credentials.</summary>
    public static string? UrlError(string? value, string what)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri))
        {
            return $"{what} must be an absolute URL.";
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            return $"{what} must not contain credentials.";
        }

        if (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        {
            return $"{what} must use https (http is allowed only for loopback).";
        }

        return null;
    }

    private static string? FixturePath(string? path, ContextPaths paths) =>
        string.IsNullOrWhiteSpace(path) ? null : paths.Resolve(path);

    /// <summary>A missing file is a fetch failure (keeps the last snapshot as stale), not a configuration error.</summary>
    private static string? FixtureError(string? path, ContextPaths paths) =>
        FixturePath(path, paths) is null ? "FixturePath is required in fake mode." : null;

    private static string? CredentialError(string? email, string? tokenEnv, string what)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return $"{what} Email is required in cloud mode.";
        }

        if (string.IsNullOrWhiteSpace(tokenEnv))
        {
            return $"{what} ApiTokenEnv (the name of the environment variable holding the API token) is required in cloud mode.";
        }

        return string.IsNullOrEmpty(Environment.GetEnvironmentVariable(tokenEnv))
            ? $"Environment variable {tokenEnv} (named by {what} ApiTokenEnv) is not set."
            : null;
    }

    public static string SourceTitle(JiraSettings jira) =>
        jira.Keys() is { Count: > 0 } keys ? "Jira " + string.Join(", ", keys) : "Jira";

    public static string? SafeBaseUrl(string? baseUrl) =>
        UrlError(baseUrl, "url") is null ? baseUrl!.Trim().TrimEnd('/') : null;

}
