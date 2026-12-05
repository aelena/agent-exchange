using AgentExchange.Hub.Infrastructure;

namespace AgentExchange.UnitTests;

public sealed class TokenTests
{
    [Fact]
    public void Node_token_round_trips_node_id_even_with_dots()
    {
        var token = Tokens.NewNodeToken("team.node-a", out var secret);

        Assert.True(Tokens.TryParseNodeToken(token, out var nodeId, out var parsedSecret));
        Assert.Equal("team.node-a", nodeId);
        Assert.Equal(secret, parsedSecret);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bearer x")]
    [InlineData("aexn_")]
    [InlineData("aexn_node-only")]
    [InlineData("aexn_.secret")]
    [InlineData("aexn_node.")]
    [InlineData("aexd_somedelegation")]
    public void Malformed_node_tokens_are_rejected(string token) =>
        Assert.False(Tokens.TryParseNodeToken(token, out _, out _));

    [Fact]
    public void Hash_comparison_accepts_only_the_original_value()
    {
        var token = Tokens.NewDelegationToken();
        var hash = Tokens.Hash(token);

        Assert.True(Tokens.HashEquals(token, hash));
        Assert.False(Tokens.HashEquals(token + "x", hash));
        Assert.Equal(64, hash.Length);
    }

    [Fact]
    public void Secrets_are_unique_and_url_safe()
    {
        var secrets = Enumerable.Range(0, 200).Select(_ => Tokens.NewSecret()).ToList();

        Assert.Equal(secrets.Count, secrets.Distinct().Count());
        Assert.All(secrets, s => Assert.Matches("^[A-Za-z0-9_-]{43}$", s));
    }
}
