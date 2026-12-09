using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData("checking")]
    [InlineData("downloading")]
    public async Task An_interrupted_Check_retries_its_download_without_a_failure_hold(string phase)
    {
        prefs = prefs with { AutoUpdate = false };
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        var cancelled = new OperationCanceledException("fake internal interruption");
        if (phase == "checking") { updater.CheckFails = cancelled; }
        else { updater.DownloadFails = cancelled; }

        await auto.Ask(UpdateAskKind.Check, Press);

        Assert.Equal(Press, prefs.UpdateCheckAsked);
        Assert.Null(shared.RetryAt);
        Assert.Null(prefs.LastUpdate);
        (updater.CheckFails, updater.DownloadFails) = (null, null);
        await auto.TickAsync();

        Assert.Equal("0.2.0", auto.Ready);
        Assert.Null(prefs.UpdateCheckAsked);
        Assert.Null(prefs.LastUpdate);
        Assert.False(updater.Applied);
        Assert.Single(prefs.UpdateTaken!);
    }

    [Theory]
    [InlineData("checking")]
    [InlineData("downloading")]
    [InlineData("installing")]
    public async Task Internal_cancellation_keeps_the_accepted_press_and_retries_without_another_owner_action(string phase)
    {
        prefs = prefs with { AutoUpdate = false };
        processes.OnStart = () => host.Start();
        await StartAsync();
        var cancelled = new OperationCanceledException("fake internal interruption");
        if (phase == "checking") { updater.CheckFails = cancelled; }
        if (phase == "downloading") { updater.DownloadFails = cancelled; }
        if (phase == "installing") { updater.ApplyFails = cancelled; }
        await auto.Ask(UpdateAskKind.Install, Press);
        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.Equal(Press, auto.State.Request);
        Assert.Null(prefs.LastUpdate);
        Assert.Null(prefs.UpdateRetryAt);
        var path = Path.Combine(app, "interrupted-preferences.json");
        prefs.Save(path);
        var durable = AppPreferences.Load(path);
        Assert.Equal(Press, durable.UpdateInstallAsked);
        Assert.Contains(Press, durable.UpdateTaken!);
        Assert.DoesNotContain(log, l => l.Contains("reason=cancelled", StringComparison.Ordinal));

        (updater.CheckFails, updater.DownloadFails, updater.ApplyFails) = (null, null, null);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the fake host recovered");
        await TwoIdleTicksAsync();

        Assert.True(updater.Applied, string.Join(Environment.NewLine, log));
        Assert.Equal(Press, prefs.UpdateRequest);
        Assert.Single(prefs.UpdateTaken!);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_an_explicit_local_owner_decline_ends_the_pending_press_as_cancelled(bool signed)
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.UpdateDepart, _ => new UpdateDepartResult(UpdateDepartOutcome.Waiting, UpdateWaitingCode.TurnRunning));
        await auto.Ask(UpdateAskKind.Install, Press,
            now: signed ? new UpdateNowAsk("0.2.0", null, time.GetUtcNow().AddMinutes(15)) : null);
        var confirmations = 0;

        Assert.Equal(AutoUpdater.NotNow, await auto.RestartToUpdateAsync(_ =>
        {
            confirmations++;
            return Task.FromResult(false);
        }));

        Assert.Equal(1, confirmations);
        Assert.Null(auto.State.Request);
        Assert.Equal((Press, UpdateOutcome.Refused, AutoUpdater.NotNow),
            (prefs.LastUpdate?.Request, prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Reason));
        if (signed) { Assert.Equal(ManageReason.Cancelled, prefs.LastUpdate?.Code); }
        await GoIdleAsync("s1");
        await TwoIdleTicksAsync();
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Contains(log, l => l == "auto-update: manual Restart to update refused reason=cancelled: not now");
    }

    [Fact]
    public async Task Internal_cancellation_after_departure_does_not_extend_the_signed_press()
    {
        prefs = prefs with { AutoUpdate = false };
        processes.OnStart = () => host.Start();
        await StartAsync();
        Departs(Committed);
        updater.ApplyFails = new OperationCanceledException("fake interruption after departure");
        await NowAsync();
        Assert.Equal(Press, auto.State.Request);
        Assert.Null(prefs.LastUpdate);

        updater.ApplyFails = null;
        time.Advance(UpdateProtocol.NowLife + TimeSpan.FromSeconds(1));
        await auto.TickAsync();

        Assert.Null(auto.State.Request);
        Assert.Equal(ManageReason.Expired, prefs.LastUpdate?.Code);
        Assert.False(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    public async Task An_interrupted_signed_install_recovers_when_quiet_without_reusing_its_consumed_departure()
    {
        prefs = prefs with { AutoUpdate = false };
        processes.OnStart = () => host.Start();
        await StartAsync();
        Departs(Committed, new UpdateDepartResult(UpdateDepartOutcome.Refused, ManageReason.Changed));
        updater.ApplyFails = new OperationCanceledException("fake interruption after departure");
        await NowAsync();
        Assert.Equal(Press, auto.State.Request);
        updater.ApplyFails = null;
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the fake host recovered");
        await UpsertAndWaitAsync(Make.Session("s1", SessionStatus.Working));

        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Equal(Press, auto.State.Request);
        Assert.Null(prefs.LastUpdate);
        await GoIdleAsync("s1");
        await TwoIdleTicksAsync();

        Assert.True(updater.Applied, string.Join(Environment.NewLine, log));
        Assert.Equal(Press, prefs.UpdateRequest);
        Assert.Equal([Press], Departed());
        Assert.Single(prefs.UpdateTaken!);
    }

    [Theory]
    [InlineData("release")]
    [InlineData("read-only")]
    [InlineData("expired-after-stop")]
    public async Task A_recovered_signed_install_rechecks_its_release_read_only_and_lifetime(string changed)
    {
        prefs = prefs with { AutoUpdate = false };
        processes.OnStart = () => host.Start();
        await StartAsync();
        Departs(Committed, new UpdateDepartResult(UpdateDepartOutcome.Refused, ManageReason.Changed));
        updater.ApplyFails = new OperationCanceledException("fake interruption after departure");
        await NowAsync(life: AutoUpdater.IdleFor + TimeSpan.FromMinutes(1));
        updater.ApplyFails = null;
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the fake host recovered");
        if (changed == "release") { updater.Found = updater.Ready = "0.3.0"; }
        var expired = false;
        preflight = () =>
        {
            if (changed == "read-only") { host.Status = host.Status with { ReadOnly = "fixture read-only" }; }
            if (changed == "expired-after-stop" && !expired && host.Sent(HostOps.Stop).Count == 2)
            {
                expired = true;
                time.Advance(TimeSpan.FromMinutes(1));
            }
            return null;
        };

        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.Null(prefs.UpdateInstallAsked);
        Assert.Null(prefs.UpdateRequest);
        Assert.Equal(UpdateOutcome.Refused, prefs.LastUpdate!.Outcome);
        Assert.Equal(changed switch
        {
            "release" => UpdateCode.ReleaseChanged,
            "read-only" => ManageReason.ReadOnly,
            _ => ManageReason.Expired,
        }, prefs.LastUpdate.Code);
        Assert.Equal([Press], Departed());
        Assert.Equal(changed == "expired-after-stop" ? 2 : 1, host.Sent(HostOps.Stop).Count);
    }

    [Theory]
    [InlineData(UpdateAskKind.Check)]
    [InlineData(UpdateAskKind.Install)]
    public async Task A_download_timeout_remains_a_visible_failure_not_an_internal_or_owner_cancellation(UpdateAskKind kind)
    {
        prefs = prefs with { AutoUpdate = false };
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        updater.DownloadFails = new TaskCanceledException("fake HTTP timeout", new TimeoutException());

        await auto.Ask(kind, Press);
        await TwoIdleTicksAsync();

        Assert.Null(auto.State.Request);
        Assert.NotNull(shared.RetryAt);
        Assert.Equal((UpdateOutcome.Failed, "downloading"), (prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Step));
        Assert.False(updater.Applied);
        Assert.Single(prefs.UpdateTaken!);
        Assert.DoesNotContain(log, l => l.Contains("reason=cancelled", StringComparison.Ordinal));
    }
}
