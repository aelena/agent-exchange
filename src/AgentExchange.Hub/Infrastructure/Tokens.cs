using System.Security.Cryptography;
using System.Text;
using AgentExchange.Contracts;

namespace AgentExchange.Hub.Infrastructure;

/// <summary>
/// Opaque high-entropy tokens. Only SHA-256 hashes are persisted; with 256 bits of entropy a slow KDF
/// adds nothing (ADR-0002).
/// </summary>
public static class Tokens
{
    public static string NewSecret() => Base64Url(RandomNumberGenerator.GetBytes(32));

    public static string NewNodeToken(string nodeId, out string secret)
    {
        secret = NewSecret();
        return $"{AexProtocol.NodeTokenPrefix}{nodeId}.{secret}";
    }

    public static string NewDelegationToken() => AexProtocol.DelegationTokenPrefix + NewSecret();

    /// <summary>Splits <c>aexn_&lt;nodeId&gt;.&lt;secret&gt;</c>. Node ids may contain dots, so split on the last one.</summary>
    public static bool TryParseNodeToken(string token, out string nodeId, out string secret)
    {
        nodeId = secret = string.Empty;
        if (!token.StartsWith(AexProtocol.NodeTokenPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        var body = token[AexProtocol.NodeTokenPrefix.Length..];
        var dot = body.LastIndexOf('.');
        if (dot <= 0 || dot == body.Length - 1)
        {
            return false;
        }

        nodeId = body[..dot];
        secret = body[(dot + 1)..];
        return true;
    }

    public static string Hash(string value) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    public static bool HashEquals(string value, string expectedHash) =>
        CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(Hash(value)),
            Encoding.ASCII.GetBytes(expectedHash));

    public static bool FixedTimeEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
