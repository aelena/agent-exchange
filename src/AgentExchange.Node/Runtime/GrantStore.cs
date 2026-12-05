using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentExchange.Contracts;

namespace AgentExchange.Node.Runtime;

/// <summary>
/// Launch grants (ADR-0002 §3). <c>grants.json</c> holds only SHA-256 hashes and metadata; each secret
/// <c>aexg_…</c> is written once to <c>grants/&lt;agent&gt;-&lt;grantId&gt;.grant</c> for an MCP config to
/// reference by path. Every read-modify-write (and every read) happens under an exclusive lock file, so the
/// CLI can create or revoke grants whether or not the Node process is running, and the Node — which re-reads
/// the index on every validation — sees changes without a restart.
/// </summary>
public sealed partial class GrantStore(NodeStateStore state)
{
    private static readonly TimeSpan LockTimeout = TimeSpan.FromSeconds(10);

    public string LockPath => Path.Combine(state.Root, "grants.lock");

    public CreateGrantResponse Create(string workspace, string agentId, string? label, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(workspace) || string.IsNullOrWhiteSpace(agentId))
        {
            throw new ArgumentException("Workspace and agent id are required for a grant.");
        }

        var grantId = Guid.CreateVersion7().ToString("N");
        var secret = AexProtocol.GrantPrefix + NodeStateStore.NewSecret();
        var file = Path.Combine(state.GrantsDir, $"{SanitizeForFileName(agentId)}-{grantId}.grant");
        var record = new GrantRecord(grantId, workspace, agentId, string.IsNullOrWhiteSpace(label) ? null : label,
            (clock ?? TimeProvider.System).GetUtcNow(), null, Hash(secret), file);

        using (AcquireLock())
        {
            // Owner-only on Unix. On Windows the file inherits the ACL of the state dir (normally the user
            // profile); tightening the ACL explicitly is deliberately not done here — see docs/SECURITY.md.
            NodeStateStore.WriteSecret(file, secret);
            var all = ReadUnlocked();
            all.Add(record);
            WriteUnlocked(all);
        }

        return new CreateGrantResponse(grantId, workspace, agentId, file, secret);
    }

    public IReadOnlyList<GrantInfo> List()
    {
        using (AcquireLock())
        {
            return [.. ReadUnlocked().Select(g => g.ToInfo())];
        }
    }

    /// <summary>Marks the grant revoked and deletes its secret file. Returns false when the id is unknown.</summary>
    public bool Revoke(string grantId, TimeProvider? clock = null)
    {
        using (AcquireLock())
        {
            var all = ReadUnlocked();
            var index = all.FindIndex(g => string.Equals(g.GrantId, grantId, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            var grant = all[index];
            if (grant.RevokedAt is null)
            {
                all[index] = grant with { RevokedAt = (clock ?? TimeProvider.System).GetUtcNow() };
                WriteUnlocked(all);
            }

            try
            {
                File.Delete(grant.GrantFile);
            }
            catch (IOException)
            {
                // The hash is revoked; a leftover file is useless.
            }
            catch (UnauthorizedAccessException)
            {
                // Same.
            }

            return true;
        }
    }

    /// <summary>The live (not revoked) grant matching this secret, or null.</summary>
    public GrantRecord? Validate(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret) || !secret.StartsWith(AexProtocol.GrantPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var presented = Convert.FromHexString(Hash(secret.Trim()));
        using (AcquireLock())
        {
            foreach (var grant in ReadUnlocked())
            {
                if (grant.RevokedAt is null && CryptographicOperations.FixedTimeEquals(presented, Convert.FromHexString(grant.SecretHash)))
                {
                    return grant;
                }
            }
        }

        return null;
    }

    public static string Hash(string secret) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(secret)));

    /// <summary>Agent ids contain '/'; file names keep letters, digits, '.', '-', '_' only.</summary>
    public static string SanitizeForFileName(string agentId)
    {
        var cleaned = UnsafeFileChars().Replace(agentId, "_").Trim('.');
        return cleaned.Length == 0 ? "agent" : cleaned[..Math.Min(cleaned.Length, 64)];
    }

    private List<GrantRecord> ReadUnlocked()
    {
        if (!File.Exists(state.GrantIndexPath))
        {
            return [];
        }

        var text = File.ReadAllText(state.GrantIndexPath);
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        try
        {
            return JsonSerializer.Deserialize<GrantIndex>(text, AexProtocol.Json)?.Grants.ToList() ?? [];
        }
        catch (JsonException ex)
        {
            throw new ConfigException($"Grant index '{state.GrantIndexPath}' is corrupt: {ex.Message}");
        }
    }

    private void WriteUnlocked(List<GrantRecord> grants) =>
        NodeStateStore.WriteSecret(state.GrantIndexPath, JsonSerializer.Serialize(new GrantIndex(grants), AexProtocol.Json));

    /// <summary>Cross-process mutual exclusion: an exclusively opened lock file (also excludes other threads).</summary>
    private FileStream AcquireLock()
    {
        var waited = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (waited.Elapsed < LockTimeout)
            {
                Thread.Sleep(Random.Shared.Next(5, 25));
            }
            catch (IOException ex)
            {
                throw new ConfigException($"Could not lock '{LockPath}' within {LockTimeout.TotalSeconds:0} s: {ex.Message}");
            }
        }
    }

    [GeneratedRegex("[^A-Za-z0-9._-]")]
    private static partial Regex UnsafeFileChars();

    private sealed record GrantIndex(IReadOnlyList<GrantRecord> Grants);
}

/// <summary>A launch grant as persisted: never the secret, only its SHA-256 hash.</summary>
public sealed record GrantRecord(
    string GrantId,
    string Workspace,
    string AgentId,
    string? Label,
    DateTimeOffset CreatedAt,
    DateTimeOffset? RevokedAt,
    string SecretHash,
    string GrantFile)
{
    public GrantInfo ToInfo() => new(GrantId, Workspace, AgentId, Label, CreatedAt, RevokedAt is not null);
}
