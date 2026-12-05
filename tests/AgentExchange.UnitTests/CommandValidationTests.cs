using AgentExchange.Contracts;
using AgentExchange.Hub.Api;
using AgentExchange.Hub.Application;

namespace AgentExchange.UnitTests;

public sealed class CommandValidationTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Missing_idempotency_key_is_rejected(string? key)
    {
        var ex = Assert.Throws<ProblemException>(() => CommandValidation.RequireIdempotencyKey(key));
        Assert.Equal(400, ex.Status);
        Assert.Equal(ErrorCodes.IdempotencyKeyRequired, ex.Code);
    }

    [Fact]
    public void Idempotency_key_longer_than_100_chars_is_rejected()
    {
        Assert.Equal("k", CommandValidation.RequireIdempotencyKey("k"));
        Assert.Equal(new string('k', 100), CommandValidation.RequireIdempotencyKey(new string('k', 100)));
        var ex = Assert.Throws<ProblemException>(() => CommandValidation.RequireIdempotencyKey(new string('k', 101)));
        Assert.Equal(ErrorCodes.ValidationFailed, ex.Code);
    }

    [Fact]
    public void Body_limit_is_measured_in_utf8_bytes()
    {
        Assert.Equal(AexProtocol.MaxBodyBytes, CommandValidation.ValidateBody(new string('a', AexProtocol.MaxBodyBytes)).Length);

        // 'é' is two UTF-8 bytes: half the char count already hits the byte limit.
        var multiByte = new string('é', (AexProtocol.MaxBodyBytes / 2) + 1);
        var ex = Assert.Throws<ProblemException>(() => CommandValidation.ValidateBody(multiByte));
        Assert.Equal(413, ex.Status);
        Assert.Equal(ErrorCodes.BodyTooLarge, ex.Code);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public void Blank_body_is_unprocessable(string? body)
    {
        var ex = Assert.Throws<ProblemException>(() => CommandValidation.ValidateBody(body));
        Assert.Equal(422, ex.Status);
    }

    [Fact]
    public void Subject_is_required_and_at_most_300_chars()
    {
        Assert.Equal("ok", CommandValidation.ValidateSubject("ok"));
        CommandValidation.ValidateSubject(new string('s', 300));
        Assert.Equal(ErrorCodes.ValidationFailed, Assert.Throws<ProblemException>(() => CommandValidation.ValidateSubject(new string('s', 301))).Code);
        Assert.Equal(422, Assert.Throws<ProblemException>(() => CommandValidation.ValidateSubject(" ")).Status);
    }

    [Fact]
    public void Only_known_message_types_are_accepted()
    {
        foreach (var type in MessageTypes.All)
        {
            Assert.Equal(type, CommandValidation.ValidateType(type));
        }

        Assert.Equal(422, Assert.Throws<ProblemException>(() => CommandValidation.ValidateType("command")).Status);
        Assert.Equal(422, Assert.Throws<ProblemException>(() => CommandValidation.ValidateType(null)).Status);
    }

    [Fact]
    public void Recipients_are_trimmed_and_deduplicated_in_order()
    {
        var result = CommandValidation.NormalizeRecipients([" demo/b ", "demo/a", "demo/b"]);
        Assert.Equal(["demo/b", "demo/a"], result);
    }

    [Fact]
    public void Role_addresses_are_not_supported_yet()
    {
        var ex = Assert.Throws<ProblemException>(() => CommandValidation.NormalizeRecipients(["demo/a", "role:reviewer"]));
        Assert.Equal(422, ex.Status);
        Assert.Equal(ErrorCodes.NotSupportedYet, ex.Code);
    }

    [Fact]
    public void Empty_or_blank_recipients_are_unprocessable()
    {
        Assert.Equal(ErrorCodes.ValidationFailed, Assert.Throws<ProblemException>(() => CommandValidation.NormalizeRecipients([])).Code);
        Assert.Equal(ErrorCodes.ValidationFailed, Assert.Throws<ProblemException>(() => CommandValidation.NormalizeRecipients(null)).Code);
        Assert.Equal(ErrorCodes.ValidationFailed, Assert.Throws<ProblemException>(() => CommandValidation.NormalizeRecipients([" "])).Code);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    [InlineData(900, true)]
    [InlineData(3600, true)]
    [InlineData(3601, false)]
    public void Claim_ttl_must_be_between_5_and_3600_seconds(int ttl, bool valid)
    {
        if (valid)
        {
            Assert.Equal(ttl, CommandValidation.ValidateTtl(ttl));
        }
        else
        {
            Assert.Equal(422, Assert.Throws<ProblemException>(() => CommandValidation.ValidateTtl(ttl)).Status);
        }
    }

    [Theory]
    [InlineData("work", true)]
    [InlineData("review:api", true)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    public void Claim_scope_is_a_simple_token(string scope, bool valid)
    {
        if (valid)
        {
            Assert.Equal(scope, CommandValidation.ValidateScope(scope));
        }
        else
        {
            Assert.Throws<ProblemException>(() => CommandValidation.ValidateScope(scope));
        }
    }

    [Theory]
    [InlineData(null, 20, 20)]
    [InlineData(0, 20, 1)]
    [InlineData(500, 20, 100)]
    [InlineData(7, 20, 7)]
    public void Page_size_defaults_and_clamps(int? limit, int fallback, int expected) =>
        Assert.Equal(expected, CommandValidation.PageSize(limit, fallback));
}

public sealed class RequestHashTests
{
    [Fact]
    public void Same_payload_hashes_equal_and_defaults_match_explicit_values()
    {
        var a = RequestHash.Compute("message.send", new { workspace = "w", request = new SendMessageRequest(["x/y"], "s", "b") });
        var b = RequestHash.Compute("message.send", new { workspace = "w", request = new SendMessageRequest(["x/y"], "s", "b", MessageTypes.Information) });
        Assert.Equal(a, b);
        Assert.Equal(64, a.Length);
    }

    [Fact]
    public void Any_difference_in_payload_route_or_operation_changes_the_hash()
    {
        var baseline = RequestHash.Compute("message.send", new { workspace = "w", request = new SendMessageRequest(["x/y"], "s", "b") });
        Assert.NotEqual(baseline, RequestHash.Compute("message.send", new { workspace = "w", request = new SendMessageRequest(["x/y"], "s", "B") }));
        Assert.NotEqual(baseline, RequestHash.Compute("message.send", new { workspace = "w2", request = new SendMessageRequest(["x/y"], "s", "b") }));
        Assert.NotEqual(baseline, RequestHash.Compute("message.reply", new { workspace = "w", request = new SendMessageRequest(["x/y"], "s", "b") }));
    }
}

public sealed class MessageCursorTests
{
    [Theory]
    [InlineData(0L)]
    [InlineData(1L)]
    [InlineData(long.MaxValue)]
    public void Cursor_round_trips(long ordinal)
    {
        var cursor = MessageCursor.Encode(ordinal);
        Assert.True(MessageCursor.TryDecode(cursor, out var decoded));
        Assert.Equal(ordinal, decoded);
        Assert.Equal(ordinal, MessageCursor.ParseAfter(cursor));
    }

    [Theory]
    [InlineData("42")]
    [InlineData("not base64!")]
    [InlineData("bTE6LTE")] // "m1:-1"
    [InlineData("eDo0Mg")] // "x:42"
    public void Malformed_cursors_are_rejected(string cursor)
    {
        Assert.False(MessageCursor.TryDecode(cursor, out _));
        var ex = Assert.Throws<ProblemException>(() => MessageCursor.ParseAfter(cursor));
        Assert.Equal(400, ex.Status);
    }

    [Fact]
    public void Absent_cursor_starts_at_the_beginning()
    {
        Assert.Equal(0, MessageCursor.ParseAfter(null));
        Assert.Equal(0, MessageCursor.ParseAfter(""));
    }
}
