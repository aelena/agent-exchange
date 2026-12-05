using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentExchange.Contracts;
using AgentExchange.Hub.Api;

namespace AgentExchange.Hub.Application;

/// <summary>Request validation for the M1 commands (PROTOCOL §1, §2.2, §5). Pure; throws <see cref="ProblemException"/>.</summary>
public static partial class CommandValidation
{
    public const int MaxIdempotencyKeyLength = 100;
    public const int MaxRecipients = 50;
    public const int MinClaimTtlSeconds = 5;
    public const int MaxClaimTtlSeconds = 3600;
    public const int MaxPageSize = 100;
    public const string RolePrefix = "role:";

    public static string RequireIdempotencyKey(string? key)
    {
        if (string.IsNullOrEmpty(key))
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.IdempotencyKeyRequired,
                $"This command requires an {AexHeaders.IdempotencyKey} header (1–{MaxIdempotencyKeyLength} chars).");
        }

        if (key.Length > MaxIdempotencyKeyLength)
        {
            throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed,
                $"{AexHeaders.IdempotencyKey} must be at most {MaxIdempotencyKeyLength} characters.");
        }

        return key;
    }

    /// <summary>Body is required; at most <see cref="AexProtocol.MaxBodyBytes"/> UTF-8 bytes (413 beyond).</summary>
    public static string ValidateBody(string? body)
    {
        if (body is null)
        {
            throw Unprocessable("Message body is required.");
        }

        var bytes = Encoding.UTF8.GetByteCount(body);
        if (bytes > AexProtocol.MaxBodyBytes)
        {
            throw new ProblemException(StatusCodes.Status413PayloadTooLarge, ErrorCodes.BodyTooLarge,
                $"Message body is {bytes} bytes; the limit is {AexProtocol.MaxBodyBytes} bytes (UTF-8).");
        }

        if (string.IsNullOrWhiteSpace(body))
        {
            throw Unprocessable("Message body must not be blank.");
        }

        return body;
    }

    public static string ValidateSubject(string? subject)
    {
        if (string.IsNullOrWhiteSpace(subject))
        {
            throw Unprocessable("Subject is required when starting a new thread.");
        }

        if (subject.Length > AexProtocol.MaxSubjectLength)
        {
            throw Unprocessable($"Subject must be at most {AexProtocol.MaxSubjectLength} characters.");
        }

        return subject;
    }

    public static string ValidateType(string? type)
    {
        if (type is null || !MessageTypes.All.Contains(type))
        {
            throw Unprocessable($"Unknown message type '{type}'. Allowed: {string.Join(", ", MessageTypes.All.Order(StringComparer.Ordinal))}.");
        }

        return type;
    }

    /// <summary>
    /// Trim and de-duplicate recipient agent ids (first occurrence wins). <c>role:</c> addresses are reserved
    /// (<c>422 not_supported_yet</c>); an empty list is invalid.
    /// </summary>
    public static IReadOnlyList<string> NormalizeRecipients(IReadOnlyList<string>? to)
    {
        if (to is null || to.Count == 0)
        {
            throw Unprocessable("At least one recipient is required.");
        }

        var result = new List<string>(to.Count);
        foreach (var raw in to)
        {
            var id = raw?.Trim();
            if (string.IsNullOrEmpty(id))
            {
                throw Unprocessable("Recipient ids must not be blank.");
            }

            if (id.StartsWith(RolePrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new ProblemException(StatusCodes.Status422UnprocessableEntity, ErrorCodes.NotSupportedYet,
                    $"Role addressing ('{id}') is not supported yet; address runtime agent ids.");
            }

            if (!result.Contains(id, StringComparer.Ordinal))
            {
                result.Add(id);
            }
        }

        if (result.Count > MaxRecipients)
        {
            throw Unprocessable($"At most {MaxRecipients} recipients per message.");
        }

        return result;
    }

    public static string ValidateScope(string? scope)
    {
        if (string.IsNullOrEmpty(scope) || scope.Length > 50 || !ScopePattern().IsMatch(scope))
        {
            throw Unprocessable($"Invalid claim scope '{scope}': use 1–50 letters, digits, '.', '-', '_' or ':'.");
        }

        return scope;
    }

    public static int ValidateTtl(int ttlSeconds)
    {
        if (ttlSeconds is < MinClaimTtlSeconds or > MaxClaimTtlSeconds)
        {
            throw Unprocessable($"ttlSeconds must be between {MinClaimTtlSeconds} and {MaxClaimTtlSeconds}.");
        }

        return ttlSeconds;
    }

    /// <summary>Page size: <paramref name="fallback"/> when absent, clamped to 1–<see cref="MaxPageSize"/>.</summary>
    public static int PageSize(int? limit, int fallback) => Math.Clamp(limit ?? fallback, 1, MaxPageSize);

    private static ProblemException Unprocessable(string detail) =>
        new(StatusCodes.Status422UnprocessableEntity, ErrorCodes.ValidationFailed, detail);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._:-]*$")]
    private static partial Regex ScopePattern();
}

/// <summary>Canonical request fingerprint for idempotency (PROTOCOL §1: same key + different payload → 409).</summary>
public static class RequestHash
{
    /// <summary>SHA-256 (lower-case hex) of the wire-JSON serialisation of the operation and its payload.</summary>
    public static string Compute(string operation, object payload)
    {
        // `payload` is declared as object, so System.Text.Json serialises it by its runtime type.
        var json = JsonSerializer.SerializeToUtf8Bytes(new { operation, payload }, AexProtocol.Json);
        return Convert.ToHexStringLower(SHA256.HashData(json));
    }
}

/// <summary>
/// Opaque inbox/thread cursor. Encodes the last returned message ordinal; ordinals are gap-safe because they
/// are drawn under the event append lock.
/// </summary>
public static class MessageCursor
{
    private const string Prefix = "m1:";

    public static string Encode(long ordinal) =>
        Base64Url.EncodeToString(Encoding.UTF8.GetBytes(Prefix + ordinal.ToString(CultureInfo.InvariantCulture)));

    public static bool TryDecode(string? cursor, out long ordinal)
    {
        ordinal = 0;
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 64)
        {
            return false;
        }

        try
        {
            var text = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(cursor));
            return text.StartsWith(Prefix, StringComparison.Ordinal)
                && long.TryParse(text.AsSpan(Prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out ordinal);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Decode an optional <c>after</c> parameter: absent → 0; malformed → <c>400 validation_failed</c>.</summary>
    public static long ParseAfter(string? after)
    {
        if (string.IsNullOrEmpty(after))
        {
            return 0;
        }

        return TryDecode(after, out var ordinal)
            ? ordinal
            : throw new ProblemException(StatusCodes.Status400BadRequest, ErrorCodes.ValidationFailed, "Malformed 'after' cursor: pass the nextCursor returned by this same tool (inbox and thread cursors are not interchangeable), or omit it to start from the beginning.");
    }
}
