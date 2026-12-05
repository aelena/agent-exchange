using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentExchange.Contracts;

namespace AgentExchange.Hub.Context;

/// <summary>A scratchpad snapshot: bounded Markdown plus what agents may know about the page.</summary>
public sealed record ScratchpadPage(string Title, string? Url, string Version, string Markdown, bool Truncated);

/// <summary>Access to the team's scratchpad page (ADR-0005); agents' limited writes go through <see cref="IScratchpadWriter"/> (ADR-0008).</summary>
public interface IScratchpadSource
{
    Task<ScratchpadPage> FetchAsync(CancellationToken ct);
}

/// <summary>
/// Confluence Cloud REST v2: <c>GET /wiki/api/v2/pages/{id}?body-format=storage</c>; writes are
/// <c>PUT /wiki/api/v2/pages/{id}</c> with the next version number, so a concurrent human edit makes the PUT fail with
/// 409 instead of being overwritten. The Hub then re-reads the page and applies the edit again, once.
/// </summary>
public sealed class ConfluenceCloudSource(AtlassianHttp http, ScratchpadSettings settings) : IScratchpadSource, IScratchpadWriter
{
    public const string PagesPath = "/wiki/api/v2/pages/";

    /// <summary>The site root: <c>https://x.atlassian.net</c> (a configured trailing <c>/wiki</c> is removed).</summary>
    public static string? SiteRoot(string? baseUrl)
    {
        var root = ContextValidation.SafeBaseUrl(baseUrl);
        return root is not null && root.EndsWith("/wiki", StringComparison.OrdinalIgnoreCase) ? root[..^5] : root;
    }

    public async Task<ScratchpadPage> FetchAsync(CancellationToken ct)
    {
        var root = SiteRoot(settings.BaseUrl) ?? throw new SourceFetchException("Scratchpad BaseUrl is not valid.");
        var pageId = settings.PageId?.Trim() ?? throw new SourceFetchException("Scratchpad PageId is missing.");
        var text = await http.SendAsync(
            () => new HttpRequestMessage(HttpMethod.Get, new Uri(root + PagesPath + Uri.EscapeDataString(pageId) + "?body-format=storage")),
            "Confluence", ct);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            throw new SourceFetchException("Confluence returned a response that is not JSON.");
        }

        using (doc)
        {
            var page = doc.RootElement;
            var title = Str(page, "title") ?? "Scratchpad";
            var version = page.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Object
                && v.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number
                    ? n.GetInt64().ToString(CultureInfo.InvariantCulture)
                    : "?";
            var storage = page.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object
                && body.TryGetProperty("storage", out var st) && st.ValueKind == JsonValueKind.Object
                    ? Str(st, "value") ?? string.Empty
                    : string.Empty;

            string? url = null;
            if (page.TryGetProperty("_links", out var links) && links.ValueKind == JsonValueKind.Object && Str(links, "webui") is { } webui)
            {
                // _links.base (when present) is the wiki root; otherwise it is <site>/wiki.
                var linkBase = Str(links, "base") is { } b && ContextValidation.SafeBaseUrl(b) is { } safe ? safe : root + "/wiki";
                url = webui.StartsWith('/') ? linkBase + webui : null;
            }

            var markdown = StorageMarkdown.Convert(storage, StorageMarkdown.MaxBytes, out var truncated);
            return new ScratchpadPage(settings.Title ?? AdfMarkdown.OneLine(title), url, version, markdown, truncated);
        }
    }

    public async Task<string> ApplyAsync(ScratchpadEdit edit, string author, CancellationToken ct)
    {
        var root = SiteRoot(settings.BaseUrl) ?? throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadReadOnly, "Scratchpad BaseUrl is not valid.");
        var pageId = settings.PageId?.Trim() ?? throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadReadOnly, "Scratchpad PageId is missing.");
        var uri = new Uri(root + PagesPath + Uri.EscapeDataString(pageId));
        for (var attempt = 1; ; attempt++)
        {
            var (title, version, storage) = await RawAsync(uri, ct);
            var edited = ScratchpadEdits.ApplyStorage(storage, edit);
            var body = new JsonObject
            {
                ["id"] = pageId,
                ["status"] = "current",
                ["title"] = title,
                ["body"] = new JsonObject { ["representation"] = "storage", ["value"] = edited },
                ["version"] = new JsonObject { ["number"] = version + 1, ["message"] = $"AgentExchange: {edit.Op} by {author}" },
            }.ToJsonString();
            try
            {
                await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Put, uri) { Content = new StringContent(body, Encoding.UTF8, "application/json") }, "Confluence", ct);
                return (version + 1).ToString(CultureInfo.InvariantCulture);
            }
            catch (SourceFetchException ex) when (ex.Status == HttpStatusCode.Conflict && attempt == 1)
            {
                // Someone saved the page in between: read it again and re-apply the edit to their version.
            }
            catch (SourceFetchException ex) when (ex.Status is HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized)
            {
                throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadReadOnly, "Confluence refused the write: " + ex.Message, ex);
            }
            catch (SourceFetchException ex) when (ex.Status == HttpStatusCode.Conflict)
            {
                throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadConflict, "The page kept changing while the Hub was writing; try again.", ex);
            }
        }
    }

    private async Task<(string Title, long Version, string Storage)> RawAsync(Uri uri, CancellationToken ct)
    {
        var text = await http.SendAsync(() => new HttpRequestMessage(HttpMethod.Get, new Uri(uri + "?body-format=storage")), "Confluence", ct);
        using var doc = JsonDocument.Parse(text);
        var page = doc.RootElement;
        var version = page.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.Object
            && v.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number
                ? n.GetInt64()
                : throw new SourceFetchException("Confluence returned a page without a version number.");
        var storage = page.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.Object
            && b.TryGetProperty("storage", out var st) && st.ValueKind == JsonValueKind.Object
                ? Str(st, "value") ?? string.Empty
                : string.Empty;
        return (Str(page, "title") ?? "Scratchpad", version, storage);
    }

    private static string? Str(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

/// <summary>
/// Fake scratchpad: a Markdown file read on every refresh. The version is a short hash of the content, so an edit
/// followed by a reload shows up as a new version. The title is <c>Title</c>, else the first <c># heading</c>.
/// With a <paramref name="workingCopy"/> the page is read from, and written to, that copy (seeded from the fixture on
/// the first write), so agents' changes never touch the fixture. Without one the fake is read-only.
/// </summary>
public sealed class FakeScratchpadSource(string path, ScratchpadSettings settings, string? workingCopy = null) : IScratchpadSource, IScratchpadWriter
{
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> Locks = new(StringComparer.OrdinalIgnoreCase);

    private string ReadPath => workingCopy is not null && File.Exists(workingCopy) ? workingCopy : path;

    public async Task<ScratchpadPage> FetchAsync(CancellationToken ct)
    {
        string text;
        try
        {
            text = await File.ReadAllTextAsync(ReadPath, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new SourceFetchException("Scratchpad file could not be read: " + Path.GetFileName(ReadPath), ex);
        }

        text = text.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var version = Version(text);
        var heading = text.Split('\n').FirstOrDefault(l => l.StartsWith("# ", StringComparison.Ordinal))?[2..].Trim();
        var markdown = BoundedText.CapUtf8(text, StorageMarkdown.MaxBytes, out var truncated);
        var url = ContextValidation.SafeBaseUrl(settings.BaseUrl) is { } root && !string.IsNullOrWhiteSpace(settings.PageId)
            ? root + "/wiki/pages/" + Uri.EscapeDataString(settings.PageId.Trim())
            : null;
        return new ScratchpadPage(settings.Title ?? heading ?? Path.GetFileNameWithoutExtension(path), url, version, markdown, truncated);
    }

    public async Task<string> ApplyAsync(ScratchpadEdit edit, string author, CancellationToken ct)
    {
        if (workingCopy is null)
        {
            throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadReadOnly,
                "The fake scratchpad has no WorkingCopyPath, so it is read-only (the fixture itself is never written).");
        }

        var gate = Locks.GetOrAdd(Path.GetFullPath(workingCopy), _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var source = ReadPath;
            var original = await File.ReadAllTextAsync(source, ct);
            var edited = ScratchpadEdits.ApplyMarkdown(original, edit);

            // Save only if nobody changed the file while we edited it (a human editing the working copy, say).
            if (await File.ReadAllTextAsync(source, ct) != original)
            {
                throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadConflict, "The scratchpad changed while the Hub was writing; try again.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(workingCopy))!);
            var temp = workingCopy + ".tmp";
            await File.WriteAllTextAsync(temp, edited, ct);
            File.Move(temp, workingCopy, overwrite: true);
            return Version(edited.Replace("\r\n", "\n", StringComparison.Ordinal).Trim());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ScratchpadWriteException(M4b2ErrorCodes.ScratchpadReadOnly, "The scratchpad working copy could not be written: " + ex.Message, ex);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string Version(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..12];
}
