using System.Net;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Discovery_holds_resume_at_the_durable_deadline_without_a_second_app_schedule(bool limited)
    {
        updater.Found = null;
        using var github = new FakeGitHub(() => new(limited ? HttpStatusCode.TooManyRequests : HttpStatusCode.ServiceUnavailable));
        DateTimeOffset retry;
        using (var before = new ReleaseDiscovery(app, github, time, () => 0, cdn: false))
        {
            retry = (await Assert.ThrowsAsync<ReleaseDiscoveryException>(() =>
                before.ReleasesAsync(ReleaseDiscovery.GitHubList, CancellationToken.None))).RetryAt;
        }
        using var discovery = new ReleaseDiscovery(app, github, time, () => 0, cdn: false);
        updater.Asks = () => discovery.ReleasesAsync(ReleaseDiscovery.GitHubList, CancellationToken.None);
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        Assert.Equal(1, github.Requests);

        time.Advance(retry - time.GetUtcNow() - TimeSpan.FromSeconds(1));
        await AskedAsync(UpdateAskKind.Check, "before-discovery-retry");
        Assert.Equal(1, updater.Checks);
        Assert.Equal(1, github.Requests);
        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        Assert.Equal(2, github.Requests);
        var next = (await Assert.ThrowsAsync<ReleaseDiscoveryException>(() =>
            discovery.ReleasesAsync(ReleaseDiscovery.GitHubList, CancellationToken.None))).RetryAt;

        github.Answer = () => new(HttpStatusCode.OK) { Content = new StringContent("[]") };
        updater.Found = "0.2.0";
        time.Advance(next - time.GetUtcNow());
        await auto.TickAsync();
        Assert.Equal((3, "0.2.0"), (updater.Checks, auto.Pending));
        Assert.Equal(3, github.Requests);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_transient_discovery_hold_keeps_an_accepted_install_and_its_download_until_recheck_succeeds()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(connection.Sessions.Get("s1")?.Status == SessionStatus.Working));
        await AskedAsync(UpdateAskKind.Install);
        Assert.Equal(("0.2.0", Press), (auto.Pending, auto.State.Request));
        time.Advance(AutoUpdater.CheckEvery);
        var retry = time.GetUtcNow() + TimeSpan.FromMinutes(2);
        updater.CheckFails = new InvalidOperationException("The update check could not finish.",
            new ReleaseDiscoveryException("GitHub could not be reached to check for updates.", retry, false));

        await auto.TickAsync();

        Assert.Equal(Press, auto.State.Request);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Equal("0.2.0", auto.Pending);
        connection.Sessions.Upsert(Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Contains("checking again soon", auto.State.Waiting);

        updater.CheckFails = null;
        time.Advance(retry - time.GetUtcNow());
        await auto.TickAsync();

        Assert.Equal(3, updater.Checks);
        Assert.True(updater.Applied);
        Assert.Equal("0.2.0", updater.AppliedVersion);
        Assert.Equal(Press, prefs.UpdateRequest);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_transient_discovery_hold_does_not_follow_the_install_to_a_new_source()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        updater.CheckFails = new ReleaseDiscoveryException("GitHub could not be reached to check for updates.",
            time.GetUtcNow() + TimeSpan.FromMinutes(2), false);
        await AskedAsync(UpdateAskKind.Install);
        Assert.Equal(Press, prefs.UpdateInstallAsked);

        updater.Source = "another-feed";
        updater.CheckFails = null;
        updater.Found = "0.3.0";
        await auto.TickAsync();

        Assert.Equal((2, "0.3.0", Press), (updater.Checks, auto.Pending, auto.State.Request));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_at_the_discovery_deadline_rechecks_before_retrying_its_known_download()
    {
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        time.Advance(AutoUpdater.CheckEvery);
        var retry = time.GetUtcNow() + TimeSpan.FromMinutes(2);
        updater.CheckFails = new ReleaseDiscoveryException("GitHub could not be reached to check for updates.", retry, false);
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);

        updater.DownloadFails = null;
        updater.CheckFails = null;
        time.Advance(retry - time.GetUtcNow());
        await AskedAsync(UpdateAskKind.Install);

        Assert.Equal((3, 2, "0.2.0", Press), (updater.Checks, updater.Downloads, auto.Pending, auto.State.Request));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_kept_through_a_transient_discovery_hold_still_expires_at_its_original_deadline()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var retry = time.GetUtcNow() + TimeSpan.FromHours(1);
        updater.CheckFails = new ReleaseDiscoveryException("GitHub could not be reached to check for updates.", retry, false);
        await NowAsync();
        Assert.Equal(Press, prefs.UpdateInstallAsked);

        time.Advance(UpdateProtocol.NowLife);
        await auto.TickAsync();

        Assert.Equal((UpdateOutcome.Refused, ManageReason.Expired, Press),
            (auto.State.Last!.Outcome, auto.State.Last.Code, auto.State.Last.Request));
        Assert.Null(prefs.UpdateInstallAsked);
        Assert.Empty(Departed());
        Assert.Empty(host.Sent(HostOps.Stop));
        updater.CheckFails = null;
        time.Advance(retry - time.GetUtcNow());
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Pending);
        Assert.Null(auto.State.Request);
        Assert.False(updater.Applied);
    }
}
