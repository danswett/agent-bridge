using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using AgentBridge.App.Core;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData("seconds")]
    [InlineData("date")]
    [InlineData("reset")]
    [InlineData("backoff")]
    [Trait("Category", "Network")]
    public async Task Feed_throttling_keeps_Install_until_the_persisted_retry_deadline_and_recovers_without_another_press(string hint)
    {
        var reset = time.GetUtcNow() + TimeSpan.FromMinutes(45);
        using var github = new FakeGitHub(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (hint == "seconds") { response.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromMinutes(45)); }
            if (hint == "date") { response.Headers.RetryAfter = new RetryConditionHeaderValue(reset); }
            if (hint == "reset")
            {
                response.Headers.Add("X-RateLimit-Remaining", "0");
                response.Headers.Add("X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));
            }
            return response;
        });
        DateTimeOffset retry;
        using (var before = new ReleaseDiscovery(app, github, time, () => 0, cdn: false))
        {
            retry = (await Assert.ThrowsAsync<ReleaseDiscoveryException>(() =>
                before.ReleasesAsync(ReleaseDiscovery.GitHubList, CancellationToken.None))).RetryAt;
        }
        Assert.Equal(hint == "backoff" ? time.GetUtcNow() + ReleaseDiscovery.FirstBackoff : reset, retry);
        using var discovery = new ReleaseDiscovery(app, github, time, () => 0, cdn: false);
        updater.Asks = () => discovery.ReleasesAsync(ReleaseDiscovery.GitHubList, CancellationToken.None);
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));

        await AskedAsync(UpdateAskKind.Install);

        Assert.Equal(Press, auto.State.Request);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Equal((1, 1, 0), (updater.Checks, github.Requests, updater.Downloads));
        time.Advance(retry - time.GetUtcNow() - TimeSpan.FromSeconds(1));
        await AskedAsync(UpdateAskKind.Check, "check-during-feed-hold");
        Assert.Equal(Press, auto.State.Request);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Equal((1, 1), (updater.Checks, github.Requests));
        Assert.Empty(host.Sent(HostOps.Stop));

        github.Answer = () => new(HttpStatusCode.OK) { Content = new StringContent("[]") };
        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();

        Assert.Equal((2, 2, 1, "0.2.0", Press),
            (updater.Checks, github.Requests, updater.Downloads, auto.Pending, auto.State.Request));
        connection.Sessions.Upsert(Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        await auto.TickAsync();
        Assert.True(updater.Applied);
        Assert.Equal(Press, prefs.UpdateRequest);
    }

    [Theory]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.Forbidden)]
    [Trait("Category", "Network")]
    public async Task Feed_throttling_keeps_Install_and_uses_its_downloaded_package_without_another_feed_request(HttpStatusCode status)
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        // A device's Install goes at once over turns (#6504, #6496); only sessions not yet read in
        // full hold it, which keeps it here across the throttled check.
        connection.Sessions.BeginSnapshot();
        await AskedAsync(UpdateAskKind.Install);
        Assert.Equal(("0.2.0", Press), (auto.Pending, auto.State.Request));
        Assert.Equal((1, false), (updater.Checks, updater.Applied));
        time.Advance(AutoUpdater.CheckEvery);
        updater.CheckFails = new HttpRequestException("feed rate limit exceeded", null, status);

        await auto.TickAsync();

        Assert.Equal(Press, auto.State.Request);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Equal("0.2.0", auto.Pending);
        Assert.Equal((2, false), (updater.Checks, updater.Applied));
        connection.Sessions.EndSnapshot();
        await auto.TickAsync();
        await auto.TickAsync();

        Assert.Equal((2, 1, true, "0.2.0"), (updater.Checks, updater.Downloads, updater.Applied, updater.AppliedVersion));
        Assert.Equal(Press, prefs.UpdateRequest);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Feed_throttling_keeps_an_accepted_Update_now_through_its_hold_under_the_current_lifetime_rules()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var retry = time.GetUtcNow() + TimeSpan.FromHours(1);
        updater.CheckFails = Limited(retry);
        Departs(Committed);

        await NowAsync();

        Assert.Equal(Press, prefs.UpdateInstallAsked);
        time.Advance(UpdateProtocol.NowLife);
        await auto.TickAsync();
        Assert.Null(auto.State.Last);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Empty(Departed());
        Assert.Empty(host.Sent(HostOps.Stop));
        updater.CheckFails = null;
        time.Advance(retry - time.GetUtcNow());
        await auto.TickAsync();
        Assert.True(updater.Applied);
        Assert.Equal([Press], Departed());
    }
}
