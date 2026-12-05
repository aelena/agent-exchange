using System.Security.Cryptography;
using System.Text.Json;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runtime;

/// <summary>
/// The Node's private state directory: identity credential, event cursor, launch grants and the local
/// admin token. Files are written atomically (temp + rename) and, on Unix, with owner-only permissions.
/// On Windows they inherit the ACL of the (user-profile) directory; see docs/SECURITY.md.
/// The Node never stores a copy of the global inbox here.
/// </summary>
public sealed class NodeStateStore
{
    private readonly object _cursorLock = new();

    public NodeStateStore(string stateDir)
    {
        Root = Path.GetFullPath(stateDir);
        Directory.CreateDirectory(Root);
        Directory.CreateDirectory(GrantsDir);
        RestrictDirectory(Root);
    }

    public string Root { get; }

    public string NodeTokenPath => Path.Combine(Root, "node.token");

    public string CursorPath => Path.Combine(Root, "cursor.json");

    public string AdminTokenPath => Path.Combine(Root, "admin.token");

    public string GrantsDir => Path.Combine(Root, "grants");

    public string GrantIndexPath => Path.Combine(Root, "grants.json");

    public string PidPath => Path.Combine(Root, "node.pid");

    public bool HasNodeToken => File.Exists(NodeTokenPath);

    public string ReadNodeToken()
    {
        if (!File.Exists(NodeTokenPath))
        {
            throw new ConfigException($"Node is not enrolled: '{NodeTokenPath}' is missing. Run 'aex admin seed' (or enroll) first.");
        }

        return File.ReadAllText(NodeTokenPath).Trim();
    }

    public void WriteNodeToken(string token) => WriteSecret(NodeTokenPath, token);

    /// <summary>Last fully applied Hub event cursor (0 when never synced).</summary>
    public long ReadCursor()
    {
        lock (_cursorLock)
        {
            if (!File.Exists(CursorPath))
            {
                return 0;
            }

            var doc = JsonSerializer.Deserialize<CursorFile>(File.ReadAllText(CursorPath), AexProtocol.Json);
            return doc?.Cursor ?? 0;
        }
    }

    /// <summary>Persist the cursor atomically; called only after a page was processed (ADR-0003).</summary>
    public void WriteCursor(string nodeId, long cursor)
    {
        lock (_cursorLock)
        {
            WriteAtomic(CursorPath, JsonSerializer.Serialize(new CursorFile(nodeId, cursor, DateTimeOffset.UtcNow), AexProtocol.Json));
        }
    }

    /// <summary>Local operator token protecting admin routes of the loopback API; created on first use.</summary>
    public string GetOrCreateAdminToken()
    {
        if (File.Exists(AdminTokenPath))
        {
            return File.ReadAllText(AdminTokenPath).Trim();
        }

        var token = "aexa_" + NewSecret();
        WriteSecret(AdminTokenPath, token);
        return token;
    }

    public string? TryReadAdminToken() => File.Exists(AdminTokenPath) ? File.ReadAllText(AdminTokenPath).Trim() : null;

    public static string NewSecret() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static void WriteSecret(string path, string content)
    {
        WriteAtomic(path, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    public static void WriteAtomic(string path, string content)
    {
        var temp = path + ".tmp-" + Environment.ProcessId;
        File.WriteAllText(temp, content);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        File.Move(temp, path, overwrite: true);
    }

    private static void RestrictDirectory(string dir)
    {
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private sealed record CursorFile(string NodeId, long Cursor, DateTimeOffset UpdatedAt);
}
