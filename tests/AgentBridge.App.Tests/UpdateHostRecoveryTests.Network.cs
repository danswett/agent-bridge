using System.Net;
using System.Net.Sockets;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// A connection that times out while an accepted install checks or downloads (#6525): the press,
// its release and the old version are kept, and the check and download are tried again by
// themselves after a saved, jittered, doubling wait, an app restart included.
public sealed partial class UpdateHostRecoveryTests
{
    static HttpRequestException ConnectTimeout() => new(HttpRequestError.ConnectionError,
        "A connection attempt failed because the connected party did not properly respond after a period of time (github.com:443)",
        new SocketException((int)SocketError.TimedOut));

    void Fail(string phase, Exception? e)
    {
        if (phase == "checking") { package.CheckFails = e; }
        else { (package.DownloadFails, package.ReadyNow) = (e, e is null ? package.ReadyNow : () => null); }
    }

    void RetryWithin(int retries)
    {
        var wait = TimeSpan.FromTicks(AutoUpdater.NetworkRetryFirst.Ticks << (retries - 1));
        Assert.Equal(retries, prefs.UpdateInstallPress?.Retries);
        Assert.InRange(prefs.UpdateInstallPress!.RetryAt!.Value - clock.GetUtcNow(), wait, wait * 1.25);
    }

    [Theory]
    [InlineData("checking", false)]
    [InlineData("checking", true)]
    [InlineData("downloading", false)]
    [InlineData("downloading", true)]
    public async Task A_connect_timeout_keeps_the_accepted_install_and_retries_it_without_another_press(string phase, bool restart)
    {
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        Fail(phase, ConnectTimeout());
        await auto.Ask(UpdateAskKind.Install, Request, Make.T0);
        Retained();
        Assert.Contains(log, l => l.StartsWith("auto-update: A connection attempt failed", StringComparison.Ordinal));
        if (phase == "downloading") { Assert.Equal(("0.2.0", "0.2.0"), (auto.State.Available, prefs.UpdateDownloadTarget?.Release)); }
        RetryWithin(1);
        // Nothing is tried before its wait, however the ticks come; then it fails again and waits twice as long.
        clock.Advance(AutoUpdater.NetworkRetryFirst - TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Retained();
        clock.Advance(prefs.UpdateInstallPress!.RetryAt!.Value - clock.GetUtcNow());
        await auto.TickAsync();
        Retained();
        RetryWithin(2);
        Fail(phase, null);
        if (restart) { Restart(); }
        Assert.Equal(Request, auto.State.Request);
        await auto.TickAsync();
        Assert.False(package.Applied);
        clock.Advance(prefs.UpdateInstallPress!.RetryAt!.Value - clock.GetUtcNow());
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Equal(Request, prefs.UpdateRequest);
        Assert.Empty(processes.Started);
    }

    // A retry saved further off than its bound (the clock moved back) is due at once, and checks
    // afresh rather than answering from the failed check cached a moment before.
    [Fact]
    public async Task A_network_retry_too_far_off_checks_afresh_and_installs()
    {
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        Fail("checking", ConnectTimeout());
        await auto.Ask(UpdateAskKind.Install, Request, Make.T0);
        Retained();
        Fail("checking", null);
        prefs = prefs with { UpdateInstallPress = prefs.UpdateInstallPress! with { RetryAt = clock.GetUtcNow() + TimeSpan.FromHours(1) } };
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Equal(Request, prefs.UpdateRequest);
    }

    // Anything else still ends the press as before: a feed's refusal, TLS.
    [Theory]
    [InlineData("checking", "refused")]
    [InlineData("downloading", "refused")]
    [InlineData("downloading", "tls")]
    public async Task A_failure_that_is_not_the_network_still_ends_the_press(string phase, string kind)
    {
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        Fail(phase, kind == "tls"
            ? new HttpRequestException(HttpRequestError.SecureConnectionError, "fake TLS failure", new SocketException((int)SocketError.TimedOut))
            : new HttpRequestException("fake not found", null, HttpStatusCode.NotFound));
        await auto.Ask(UpdateAskKind.Install, Request, Make.T0);
        Assert.Null(auto.State.Request);
        Assert.Equal((UpdateOutcome.Failed, Request), (prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Request));
        Assert.Null(prefs.UpdateInstallPress);
        Assert.False(package.Applied);
    }
}
