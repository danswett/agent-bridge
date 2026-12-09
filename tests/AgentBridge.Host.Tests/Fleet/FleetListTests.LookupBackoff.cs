using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetListTests
{
    [Theory]
    [InlineData("refused: local fleet registry unavailable: not-ready", true, "found")]
    [InlineData("refused: local fleet registry unavailable: not-ready", false, "lookupUnavailable")]
    [InlineData("timeout", true, "found")]
    [InlineData("io", false, "lookupUnavailable")]
    [InlineData("refused: local fleet registry update is still being published", false, "registryIncomplete")]
    [InlineData("refused: off: own-account messaging is off or killed", false, "off")]
    [InlineData("refused: notSameAccount: changed", false, "notSameAccount")]
    [InlineData("refused: local fleet registry unavailable: unsupported", false, "local fleet registry unavailable: unsupported")]
    public async Task Host_lookup_backoff_recovers_a_blip_or_exhausts_once_without_retrying_authority_refusals(string refusal, bool recover, string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var clock = new FakeTimeProvider(Started);
        var delays = new List<TimeSpan>();
        var lines = new List<string>();
        var transient = expected is "found" or "lookupUnavailable" or "registryIncomplete";
        var source = new LookupRoster(() =>
        {
            Assert.True(RegistryReads.FreshRequested);
            reads++;
            if (!recover || reads <= 3)
            {
                throw refusal switch
                {
                    "timeout" => new TimeoutException("private-detail"),
                    "io" => new IOException("private-detail"),
                    _ => new InvalidOperationException(refusal)
                };
            }
            return Task.FromResult(new FleetRosterSnapshot("account", [new(Device, true,
                [new(Node, "private-session-text", "idle", Started)], Verified: true, HasRegistryRecord: true)]));
        });
        var op = Lookup(source, delays, lines, () => clock.Advance(delays[^1]));
        var caller = Hello(AgentProtocol.ScopeRead);
        if (recover)
        {
            var reply = JsonSerializer.SerializeToElement(await op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")), Web);
            Assert.Equal(expected, reply.GetProperty("result").GetString());
        }
        else
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(caller, Body($$"""{"sessionId":"{{Node}}"}""")));
            Assert.StartsWith("refused: " + expected, failure.Message);
        }
        Assert.Equal(transient ? 4 : 1, reads);
        Assert.Equal(transient ? new[] { 1, 2, 4 }.Select(s => TimeSpan.FromSeconds(s)) : [], delays);
        Assert.Equal(Started.AddSeconds(transient ? 7 : 0), clock.GetUtcNow());
        Assert.Equal(["fleet.find outcome=" + (recover ? "found" : expected == "registryIncomplete" ? expected : "unavailable")], lines);
        Assert.False(RegistryReads.FreshRequested);
    }

    [Fact]
    public async Task A_credential_revoked_during_lookup_backoff_is_refused_before_another_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var reads = 0;
        var lines = new List<string>();
        var source = new LookupRoster(() => ++reads == 1 ? throw new TimeoutException("blip")
            : Task.FromResult(new FleetRosterSnapshot("account", [new(Device, true, [new(Node, "s", "idle", Started)], Verified: true, HasRegistryRecord: true)])));
        var op = Lookup(source, [], lines, () => store.RevokeSession("sess-1", "test"));
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(Hello(AgentProtocol.ScopeRead), Body($$"""{"sessionId":"{{Node}}"}""")));
        Assert.Equal("refused: the credential is no longer live", failure.Message);
        Assert.Equal(1, reads);
        Assert.Equal(["fleet.find outcome=unavailable"], lines);
    }

    [WindowsFact("Lookup uses Windows credential attribution")]
    public async Task Cancellation_during_lookup_backoff_stops_before_another_read()
    {
        using var canceled = new CancellationTokenSource();
        var reads = 0;
        var source = new LookupRoster(() => { reads++; throw new TimeoutException("private-detail"); });
        var delays = new List<TimeSpan>();
        var lines = new List<string>();
        var op = Lookup(source, delays, lines, canceled.Cancel);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => op.FindAsync(Hello(AgentProtocol.ScopeRead),
            Body($$"""{"sessionId":"{{Node}}"}"""), canceled.Token));
        Assert.Equal(1, reads);
        Assert.Single(delays);
        Assert.Equal(["fleet.find outcome=unavailable"], lines);
    }
}
