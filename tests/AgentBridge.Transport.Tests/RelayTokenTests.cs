using System.Text;
using AgentBridge.Relay;
using AgentBridge.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

// #7608 / VM6: when a relay sign-in ends, read from the token the relay issued; anything else is unknown, never a guess.
public sealed class RelayTokenTests
{
    [Fact]
    public void A_relay_issued_token_says_when_it_ends()
    {
        var tokens = new Tokens(new RelayOptions { TokenKey = Convert.ToBase64String(new byte[32]), TokenLifetime = TimeSpan.FromDays(30) }, NullLogger<Tokens>.Instance);
        var (token, expires) = tokens.Issue(new Account("42", "dana"));
        Assert.Equal(expires.ToUnixTimeSeconds(), RelayToken.ExpiresAt(token)!.Value.ToUnixTimeSeconds());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("no-dot")]
    [InlineData("a.b.c")]
    [InlineData("!!!.mac")]
    public void Anything_not_a_token_is_unknown(string? token) => Assert.Null(RelayToken.ExpiresAt(token));

    [Theory]
    [InlineData("{\"a\":\"1\"}")]
    [InlineData("{\"e\":\"soon\"}")]
    [InlineData("{\"e\":-5}")]
    [InlineData("[1]")]
    [InlineData("not json")]
    public void A_payload_without_a_plain_expiry_is_unknown(string payload)
    {
        var body = Convert.ToBase64String(Encoding.UTF8.GetBytes(payload)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Assert.Null(RelayToken.ExpiresAt(body + ".mac"));
    }
}
