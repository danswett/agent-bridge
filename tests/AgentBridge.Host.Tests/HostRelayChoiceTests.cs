using AgentBridge.Host;
using Xunit;

// #7608 and one VM's 4001 bad-token after the 14021 update: a stored token goes only to the relay that issued it, and a refused
// one is tried again now and then rather than waiting for a restart.
public sealed class HostRelayChoiceTests
{
    static readonly Uri Issued = new("https://relay.slipgates.example/");

    [Fact]
    public void The_account_a_host_starts_with_is_bound_to_the_relay_saved_with_it()
    {
        Assert.Equal(Issued, HostRelayChoice.AccountRelay(hasAccount: true, () => Issued));
        // No account: nothing is bound, and the saved relay is not even read.
        Assert.Null(HostRelayChoice.AccountRelay(hasAccount: false, () => throw new InvalidOperationException("read")));
        // Signed in before relay.txt was kept, or it cannot be read: unbound, as before, never a crash.
        Assert.Null(HostRelayChoice.AccountRelay(hasAccount: true, () => null));
        Assert.Null(HostRelayChoice.AccountRelay(hasAccount: true, () => throw new UnauthorizedAccessException()));
        Assert.Null(HostRelayChoice.AccountRelay(hasAccount: true, () => throw new IOException()));
    }

    // One relay (owner, Dec 15): a release host goes to production whatever was configured; development and CI keep their override.
    [Theory]
    [InlineData("https://staging.slipgates.example/", true, "https://relay.slipgates.com/")]
    [InlineData("https://relay.slipgates.com:8443/", true, "https://relay.slipgates.com/")]
    [InlineData("http://relay.slipgates.com/", true, "https://relay.slipgates.com/")]
    [InlineData("https://relay.slipgates.com.evil.example/", true, "https://relay.slipgates.com/")]
    [InlineData("https://RELAY.slipgates.com/", true, "https://relay.slipgates.com/")]
    [InlineData(null, true, "https://relay.slipgates.com/")]
    [InlineData("https://staging.slipgates.example/", false, "https://staging.slipgates.example/")]
    [InlineData(null, false, null)]
    public void A_release_host_uses_the_one_relay(string? chosen, bool release, string? used) =>
        Assert.Equal(used, HostRelayChoice.ForBuild(chosen is null ? null : new Uri(chosen), release)?.AbsoluteUri);

    [Fact]
    public void A_refused_token_is_tried_again_at_2_4_8_16_then_every_30_minutes()
    {
        Assert.Equal([2, 4, 8, 16, 30, 30], Enumerable.Range(0, 6).Select(i => HostRelayChoice.RefusedRetry(i).TotalMinutes));
        Assert.Equal(TimeSpan.FromMinutes(2), HostRelayChoice.RefusedRetry(-1));
        Assert.Equal(TimeSpan.FromMinutes(30), HostRelayChoice.RefusedRetry(int.MaxValue));
    }
}
