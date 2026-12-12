using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// Work cancelled from within (#6532) is neither a failure nor the owner's cancellation: the press
// is kept and tried again after CheckAgainAfter. An HTTP timeout is still a failure, not an
// interruption, though one under an accepted press keeps it for a network retry (#6525).
public sealed partial class UpdateHostRecoveryTests
{
    [Theory]
    [InlineData("checking", false)]
    [InlineData("downloading", false)]
    [InlineData("installing", false)]
    [InlineData("downloading", true)]
    public async Task Internal_cancellation_keeps_the_press_and_retries_without_a_failure_but_a_timeout_is_no_interruption(string phase, bool timeout)
    {
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        Exception cancelled = timeout ? new TaskCanceledException("fake HTTP timeout") : new OperationCanceledException("fake internal interruption");
        if (phase == "checking") { package.CheckFails = cancelled; }
        if (phase == "downloading") { (package.ReadyNow, package.DownloadFails) = (() => null, cancelled); }
        if (phase == "installing") { package.ApplyFails = cancelled; }
        await auto.Ask(UpdateAskKind.Install, Request, Make.T0);
        if (timeout)
        {
            Retained();
            Assert.NotNull(prefs.UpdateInstallPress?.RetryAt);
            Assert.Contains("auto-update: fake HTTP timeout", log);
            Assert.DoesNotContain(log, l => l.EndsWith("(reason=interrupted)", StringComparison.Ordinal));
            return;
        }
        Retained();
        Assert.Null(prefs.UpdateRequest);
        Assert.Null(prefs.UpdateRetryAt);
        Assert.Contains(log, l => l.EndsWith("(reason=interrupted)", StringComparison.Ordinal));
        (package.CheckFails, package.DownloadFails) = (null, null);
        clock.Advance(AutoUpdater.CheckAgainAfter - TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.False(package.Applied);
        clock.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Equal(Request, prefs.UpdateRequest);
    }

    // Nor does the shared updater hold the download back for it, as it does after a failure.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Internal_cancellation_leaves_no_download_hold_but_a_timeout_does(bool timeout)
    {
        var observed = new ObservedUpdater(package, clock);
        package.ReadyNow = () => null;
        await observed.CheckAsync();
        package.DownloadFails = new AggregateException(timeout ? new TaskCanceledException("fake HTTP timeout") : new OperationCanceledException("fake interruption"));
        await Assert.ThrowsAsync<AggregateException>(() => observed.DownloadAsync(_ => { }));
        Assert.Equal(timeout, observed.RetryAt is not null);
    }

    // Only the person's decline at Restart to update is logged cancelled, and ends the press it
    // answered so; an interruption of that install is not, and keeps it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_the_persons_decline_is_the_owners_cancellation(bool declined)
    {
        connection.Sessions.BeginSnapshot();
        connection.Sessions.Upsert(Make.Session("s1", SessionStatus.Working));
        connection.Sessions.EndSnapshot();
        channel.Departure = new(UpdateDepartOutcome.Waiting, UpdateWaitingCode.TurnRunning);
        await Press();
        Retained();
        if (!declined) { package.ApplyFails = new OperationCanceledException("fake internal interruption"); }
        var why = await auto.RestartToUpdateAsync(_ => Task.FromResult(!declined));
        Assert.Equal(declined ? AutoUpdater.NotNow : AutoUpdater.Interrupted, why);
        Assert.False(package.Applied);
        Assert.Contains($"auto-update: manual Restart to update refused reason={(declined ? ManageReason.Cancelled : AutoUpdater.InterruptionCode)}: {why}", log);
        if (!declined)
        {
            Retained();
            Assert.DoesNotContain(log, l => l.Contains("reason=cancelled", StringComparison.Ordinal));
            return;
        }
        Assert.Equal((Request, UpdateOutcome.Refused, ManageReason.Cancelled), (prefs.LastUpdate?.Request, prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Code));
        Assert.Null(prefs.UpdateInstallPress);
    }

    // A departed Update now interrupted before hand-over is kept, its record too (D2), and departs
    // again for the same request at a quiet moment, never before a delivery retry is due: the same
    // live host answers committed, a restarted one changed. Its signed release still binds it.
    [Theory]
    [InlineData("quiet")]
    [InlineData("delivery")]
    [InlineData("changed")]
    [InlineData("release")]
    public async Task An_interrupted_departure_departs_again_once_quiet_the_host_deciding(string mode)
    {
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        package.ApplyFails = new OperationCanceledException("fake interruption after departure");
        await Press();
        Assert.Equal(1, channel.Departures);
        Retained();
        Assert.Equal(Request, prefs.UpdateInstallPress?.Request);
        var deliveryAt = clock.GetUtcNow() + TimeSpan.FromMinutes(3);
        // Held (busy, or the delivery retry not due) until heldUntil, whichever tick departs.
        DateTimeOffset heldUntil = deliveryAt, departedAt = default;
        channel.OnDeparture = () => departedAt = clock.GetUtcNow();
        if (mode == "quiet") { connection.Sessions.Upsert(Make.Session("s1", SessionStatus.Working)); }
        if (mode == "delivery") { prefs = prefs with { UpdateDeliveryRetry = new("0.2.0", UpdateDownloadTarget.SourceKey(""), 1, deliveryAt) }; }
        if (mode == "changed") { channel.Departure = new(UpdateDepartOutcome.Refused, ManageReason.Changed); }
        if (mode == "release") { (package.Found, package.ReadyNow) = ("0.3.0", () => "0.3.0"); }
        // Within the retry wait nothing is tried, though a quiet moment may begin.
        clock.Advance(AutoUpdater.CheckAgainAfter / 2);
        await auto.TickAsync();
        Assert.Equal(1, channel.Departures);
        clock.Advance(AutoUpdater.CheckAgainAfter / 2);
        await auto.TickAsync();
        if (mode is "quiet" or "delivery")
        {
            Assert.Equal(1, channel.Departures);
            Retained();
            if (mode == "quiet") { connection.Sessions.Upsert(Make.Session("s1", SessionStatus.Idle)); heldUntil = clock.GetUtcNow() + AutoUpdater.SettleFor; }
            clock.Advance(heldUntil - clock.GetUtcNow());
            await auto.TickAsync();
        }
        // The settle timer's tick may be the one carrying it out.
        await Wait.UntilAsync(() => package.Applied || prefs.LastUpdate is not null, "the departure to be retried");
        var ended = mode is "changed" or "release";
        Assert.Equal(!ended, package.Applied);
        Assert.Equal(mode == "release" ? 1 : 2, channel.Departures);
        if (!ended) { Assert.Equal(Request, prefs.UpdateRequest); Assert.True(departedAt >= heldUntil, $"departed at {departedAt}"); return; }
        Assert.Equal((UpdateOutcome.Refused, mode == "changed" ? ManageReason.Changed : UpdateCode.ReleaseChanged), (prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Code));
        Assert.Null(prefs.UpdateInstallPress);
    }
}
