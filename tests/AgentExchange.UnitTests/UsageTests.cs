using AgentExchange.Hub.Application;
using AgentExchange.Node.Cli;

namespace AgentExchange.UnitTests;

public sealed class TranscriptUsageTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), "aex-usage-test-" + Guid.NewGuid().ToString("N") + ".jsonl");

    public void Dispose() => File.Delete(_path);

    private static string Assistant(string id, string model, int input, int output, int cacheRead = 0, int cacheWrite = 0, string at = "2026-10-30T09:00:00Z") =>
        new System.Text.Json.Nodes.JsonObject
        {
            ["type"] = "assistant",
            ["timestamp"] = at,
            ["message"] = new System.Text.Json.Nodes.JsonObject
            {
                ["id"] = id,
                ["model"] = model,
                ["usage"] = new System.Text.Json.Nodes.JsonObject
                {
                    ["input_tokens"] = input,
                    ["output_tokens"] = output,
                    ["cache_read_input_tokens"] = cacheRead,
                    ["cache_creation_input_tokens"] = cacheWrite,
                },
            },
        }.ToJsonString();

    [Fact]
    public void Counts_each_response_once_even_when_its_usage_repeats_on_every_content_block()
    {
        File.WriteAllLines(_path,
        [
            """{"type":"user","message":{"role":"user","content":"hi"}}""",
            Assistant("msg_1", "claude-opus-5-5", 10, 5, 1000, 200),
            Assistant("msg_1", "claude-opus-5-5", 10, 5, 1000, 200), // second content block of the same response
            Assistant("msg_2", "claude-opus-5-5", 3, 7),
            Assistant("msg_3", "<synthetic>", 0, 0),
            Assistant("msg_4", "claude-haiku-5-5", 1, 1),
        ]);

        var (lines, next) = TranscriptUsage.Read(_path, new UsageCursor());

        var opus = Assert.Single(lines, l => l.Model == "claude-opus-5-5");
        Assert.Equal((13L, 12L, 1000L, 200L, 2), (opus.InputTokens, opus.OutputTokens, opus.CacheReadTokens, opus.CacheWriteTokens, opus.Responses));
        Assert.Equal(new DateOnly(2026, 10, 30), opus.Day);
        Assert.Single(lines, l => l.Model == "claude-haiku-5-5");
        Assert.DoesNotContain(lines, l => l.Model.StartsWith('<'));
        Assert.Equal(new FileInfo(_path).Length, next.Offset);
    }

    [Fact]
    public void Continues_from_the_cursor_and_skips_a_half_written_last_line()
    {
        File.WriteAllText(_path, Assistant("msg_1", "claude-sonnet-5-5", 10, 10) + "\n" + Assistant("msg_2", "claude-sonnet-5-5", 1, 1)[..40]);
        var (first, cursor) = TranscriptUsage.Read(_path, new UsageCursor());
        Assert.Equal(10, Assert.Single(first).InputTokens);

        // The client finishes the line and writes another block of msg_1 plus a new response.
        File.WriteAllText(_path, Assistant("msg_1", "claude-sonnet-5-5", 10, 10) + "\n" + Assistant("msg_2", "claude-sonnet-5-5", 1, 1) + "\n"
            + Assistant("msg_1", "claude-sonnet-5-5", 10, 10) + "\n");
        var (second, _) = TranscriptUsage.Read(_path, cursor);

        var line = Assert.Single(second);
        Assert.Equal((1L, 1), (line.InputTokens, line.Responses));
    }

    [Fact]
    public void A_replaced_shorter_transcript_is_read_from_the_start()
    {
        File.WriteAllText(_path, Assistant("msg_9", "claude-opus-5-5", 5, 5) + "\n");
        var (lines, _) = TranscriptUsage.Read(_path, new UsageCursor { Offset = 1_000_000, RecentIds = ["msg_9"] });

        Assert.Equal(5, Assert.Single(lines).InputTokens);
    }
}

public sealed class UsagePricingTests
{
    [Theory]
    [InlineData("claude-opus-5-5", 4, 20)]
    [InlineData("claude-opus-5", 5, 25)]
    [InlineData("claude-fable-5-1", 10, 50)]
    [InlineData("claude-sonnet-4-5-20250929", 3, 15)]
    [InlineData("claude-haiku-5-5", 0.10, 0.50)]
    public void Longest_prefix_wins(string model, double input, double output)
    {
        var price = new UsageOptions().Find(model);
        Assert.NotNull(price);
        Assert.Equal((decimal)input, price.Input);
        Assert.Equal((decimal)output, price.Output);
    }

    [Fact]
    public void Cost_uses_explicit_cache_prices_and_the_default_multipliers_otherwise()
    {
        var opus55 = new UsageOptions().Find("claude-opus-5-5")!;
        // 1M each: input 4 + output 20 + cache read 0.20 + cache write 1.25 x 4 = 29.20
        Assert.Equal(29.20m, opus55.Cost(1_000_000, 1_000_000, 1_000_000, 1_000_000));

        var opus5 = new UsageOptions().Find("claude-opus-5")!;
        // cache read 0.1 x 5 = 0.5, cache write 1.25 x 5 = 6.25
        Assert.Equal(6.75m, opus5.Cost(0, 0, 1_000_000, 1_000_000));
    }

    [Fact]
    public void Configured_prices_override_defaults_and_unknown_models_have_none()
    {
        var options = new UsageOptions { Prices = [new ModelPrice { Prefix = "claude-opus-5-5", Input = 1, Output = 2 }, new ModelPrice { Prefix = "gpt-5", Input = 1.25m, Output = 10 }] };

        Assert.Equal(1m, options.Find("claude-opus-5-5")!.Input);
        Assert.Equal(10m, options.Find("gpt-5-codex")!.Output);
        Assert.Null(new UsageOptions().Find("gpt-5-codex"));
        Assert.Null(options.Find("grok-code-fast-1"));
    }
}
