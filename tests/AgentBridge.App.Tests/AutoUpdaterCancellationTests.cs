using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Theory]
    [InlineData(true, false, null)]
    [InlineData(false, true, null)]
    [InlineData(false, false, "stale")]
    [InlineData(false, true, "new")]
    public async Task Recovery_uses_fresh_authority_and_rechecks_policy_without_departing(bool policyRefused, bool revoked, string? readOnly)
    {
        await MemoryUpdaterAsync(recovery: true, eligible: false, readOnly: readOnly == "stale");
        time.Advance(UpdateProtocol.NowLife + TimeSpan.FromSeconds(1));
        recoveryChannel.Status = recoveryChannel.Status with { UpdateRecoveryEligible = true, ReadOnly = null };
        recoveryChannel.RecoveryCode = policyRefused ? UpdateCode.PolicyUnreadable : null;
        var path = Path.Combine(app, "recovery-terms.json");
        prefs = prefs with { UpdateDeparture = prefs.UpdateDeparture! with { Terms = prefs.UpdateDeparture.Terms with { Batch = true, Unchecked = true } } };
        prefs.Save(path);
        Assert.Equal(prefs.UpdateDeparture, AppPreferences.Load(path).UpdateDeparture);
        var scans = 0;
        preflight = () =>
        {
            if (revoked && ++scans == 2) { recoveryChannel.Status = recoveryChannel.Status with { UpdateRecoveryEligible = readOnly == "new", ReadOnly = readOnly == "new" ? "new read-only" : null }; connection.RefreshStatusAsync().GetAwaiter().GetResult(); }
            return null;
        };
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        await TwoIdleTicksAsync();
        Assert.Equal(policyRefused, prefs.LastUpdate?.Code == UpdateCode.PolicyUnreadable);
        Assert.Equal(!policyRefused && !revoked, log.Any(l => l.StartsWith("auto-update: installing 0.2.0", StringComparison.Ordinal)));
        Assert.True(recoveryChannel.RecoveryChecks > 0);
    }

    [Fact]
    public async Task Remote_recovery_revocation_does_not_remove_the_local_owners_restart_choice()
    {
        await MemoryUpdaterAsync(recovery: true, eligible: false);
        updater.Ready = "0.2.0";
        connection.Sessions.BeginSnapshot();
        connection.Sessions.Upsert(Make.Session("busy", SessionStatus.Working));
        connection.Sessions.EndSnapshot();
        var confirmed = false;
        var why = await auto.RestartToUpdateAsync(_ => { confirmed = true; return Task.FromResult(false); });
        Assert.True(confirmed, why);
        Assert.Equal(AutoUpdater.NotNow, why);
        Assert.False(updater.Applied);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [InlineData(null)]
    public async Task Cold_recovery_waits_for_a_snapshot_then_requires_current_authority(bool? eligible)
    {
        await MemoryUpdaterAsync(recovery: true, connected: false, eligible);
        await auto.TickAsync();
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.NotNull(prefs.UpdateDeparture);
        Assert.Null(prefs.LastUpdate);
        connection.Start();
        await connection.WhenConnectedAsync();
        await auto.TickAsync();
        Assert.Equal(Press, auto.State.Request);
        time.Advance(UpdateProtocol.NowLife + TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.NotNull(prefs.UpdateDeparture);
        Assert.Null(prefs.LastUpdate);
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        await auto.TickAsync();
        Assert.Equal(eligible == true ? Press : null, auto.State.Request);
        if (eligible is null) { Assert.Equal(0, recoveryChannel.RecoveryChecks); }
        Assert.False(updater.Applied);
    }

    UpdateReporterTests.ReportChannel recoveryChannel = null!;
    async Task MemoryUpdaterAsync(bool recovery = false, bool connected = true, bool? eligible = true, bool readOnly = false)
    {
        prefs = prefs with
        {
            AutoUpdate = false,
            UpdateTaken = recovery ? [Press] : null,
            UpdateInstallAsked = recovery ? Press : null,
            UpdateDeparture = recovery ? new(Press, new("0.2.0", null, time.GetUtcNow() + UpdateProtocol.NowLife), null) : null
        };
        var channel = recoveryChannel = new UpdateReporterTests.ReportChannel { Status = FakeHost.StatusOf() with { UpdateRecoveryEligible = eligible, ReadOnly = readOnly ? "stale read-only" : null } };
        connection = new HostConnection(_ => Task.FromResult<AgentBridge.Transport.IClientChannel>(channel), InlineDispatcher.Instance) { Subscribes = false };
        manager = new HostManager(new InstallLayout(app, host.Folder, "test"), tasks, processes,
            _ => throw new InvalidOperationException("no host management in a memory-only test"));
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time, preflight: _ => preflight?.Invoke());
        if (connected) { connection.Start(); await connection.WhenConnectedAsync(); }
    }

    [Theory]
    [InlineData("checking")]
    [InlineData("downloading")]
    [InlineData("wrapped")]
    [InlineData("replaced")]
    [Trait("Category", "Network")]
    public async Task An_interrupted_Check_retries_its_download_without_a_failure_hold(string phase)
    {
        shared = new ObservedUpdater(updater, time);
        await StartCancellationAsync();
        var cancelled = new OperationCanceledException("fake internal interruption");
        if (phase is "checking" or "replaced") { updater.CheckFails = cancelled; }
        else { updater.DownloadFails = phase == "wrapped" ? new AggregateException(new InvalidOperationException("recovery continues", cancelled)) : cancelled; }

        await auto.Ask(UpdateAskKind.Check, Press);

        Assert.Equal(Press, prefs.UpdateCheckAsked);
        Assert.Null(shared.RetryAt);
        Assert.Null(prefs.LastUpdate);
        var attempts = (updater.Checks, updater.Downloads);
        await auto.TickAsync();
        Assert.Equal(attempts, (updater.Checks, updater.Downloads));
        (updater.CheckFails, updater.DownloadFails) = (null, null);
        if (phase == "replaced") { await auto.Ask(UpdateAskKind.Check, Again); }
        else { time.Advance(AutoUpdater.CheckAgainAfter); await auto.TickAsync(); }

        Assert.Equal("0.2.0", auto.Ready);
        Assert.Null(prefs.UpdateCheckAsked);
        Assert.Null(prefs.LastUpdate);
        Assert.False(updater.Applied);
        Assert.Equal(phase == "replaced" ? 2 : 1, prefs.UpdateTaken!.Count());
    }

    [Theory]
    [InlineData("checking")]
    [InlineData("downloading")]
    [InlineData("installing")]
    [InlineData("pending-recovery")]
    [Trait("Category", "Network")]
    public async Task Internal_cancellation_keeps_the_accepted_press_and_retries_without_another_owner_action(string phase)
    {
        await StartCancellationAsync();
        var cancelled = new OperationCanceledException("fake internal interruption");
        if (phase == "checking") { updater.CheckFails = cancelled; }
        if (phase == "downloading") { updater.DownloadFails = cancelled; }
        if (phase is "installing" or "pending-recovery") { updater.ApplyFails = phase == "installing" ? cancelled : new InvalidOperationException("recovery continues", cancelled); }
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
    [Trait("Category", "Network")]
    public async Task Recovery_only_preserves_cancellation_while_the_host_restart_is_pending(bool pending)
    {
        await StartCancellationAsync();
        TaskCompletionSource recovering = new(TaskCreationOptions.RunContinuationsAsynchronously), resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new OperationCanceledException("internal interruption");
        processes.OnStart = () => { recovering.TrySetResult(); if (pending) { resume.Task.GetAwaiter().GetResult(); } throw new UnauthorizedAccessException("fake restart failure"); };
        var update = manager.StopAndApplyAsync(() => { }, () => throw cancelled);
        try
        {
            await recovering.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (pending) { held.Advance(manager.RecoveryReportTimeout); }
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => update.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(pending, ObservedUpdater.InternalCancellation(error));
            if (pending) { Assert.Same(cancelled, error.InnerException); }
            else { Assert.Collection(Assert.IsType<AggregateException>(error.InnerException).InnerExceptions, e => Assert.Same(cancelled, e), e => Assert.IsType<UnauthorizedAccessException>(e)); }
        }
        finally { resume.TrySetResult(); await Record.ExceptionAsync(() => update.WaitAsync(TimeSpan.FromSeconds(5))); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [Trait("Category", "Network")]
    public async Task An_interrupted_signed_install_recovers_when_quiet_without_reusing_its_consumed_departure(bool restart, bool recorded)
    {
        await InterruptSignedAsync(restart, recorded);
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
    [InlineData("release", false)]
    [InlineData("read-only", false)]
    [InlineData("expired-after-stop", false)]
    [InlineData("expired", false)]
    [InlineData("release", true)]
    [InlineData("read-only", true)]
    [InlineData("expired-after-stop", true)]
    [InlineData("expired", true)]
    [Trait("Category", "Network")]
    public async Task A_recovered_signed_install_rechecks_authority_but_does_not_expire(string changed, bool restart)
    {
        await InterruptSignedAsync(restart, life: AutoUpdater.IdleFor + TimeSpan.FromMinutes(1));
        if (changed == "release") { updater.Found = updater.Ready = "0.3.0"; }
        if (changed == "expired") { time.Advance(UpdateProtocol.NowLife + TimeSpan.FromSeconds(1)); }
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

        if (changed is "expired" or "expired-after-stop")
        {
            Assert.True(updater.Applied, string.Join(Environment.NewLine, log));
            Assert.Equal(Press, prefs.UpdateRequest);
            Assert.Equal([Press], Departed());
            Assert.Equal(2, host.Sent(HostOps.Stop).Count);
            return;
        }
        Assert.False(updater.Applied);
        Assert.Null(prefs.UpdateInstallAsked);
        Assert.Null(prefs.UpdateRequest);
        Assert.Equal(UpdateOutcome.Refused, prefs.LastUpdate!.Outcome);
        Assert.Equal(changed == "release" ? UpdateCode.ReleaseChanged : ManageReason.ReadOnly, prefs.LastUpdate.Code);
        Assert.Equal([Press], Departed());
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(UpdateAskKind.Check, false)]
    [InlineData(UpdateAskKind.Install, false)]
    [InlineData(UpdateAskKind.Check, true)]
    [InlineData(UpdateAskKind.Install, true)]
    [Trait("Category", "Network")]
    public async Task A_download_timeout_remains_a_visible_failure_not_an_internal_or_owner_cancellation(UpdateAskKind kind, bool innerTimeout)
    {
        shared = new ObservedUpdater(updater, time);
        await StartCancellationAsync();
        var timeout = new TaskCanceledException("fake HTTP timeout", innerTimeout ? new TimeoutException() : null);
        updater.DownloadFails = innerTimeout ? new InvalidOperationException("recovery failed", new AggregateException(new OperationCanceledException(), timeout)) : timeout;

        await auto.Ask(kind, Press);
        await TwoIdleTicksAsync();

        Assert.Null(auto.State.Request);
        Assert.NotNull(shared.RetryAt);
        Assert.Equal((UpdateOutcome.Failed, "downloading"), (prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Step));
        Assert.False(updater.Applied);
        Assert.Single(prefs.UpdateTaken!);
        Assert.DoesNotContain(log, l => l.Contains("reason=cancelled", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("replaced")]
    [InlineData("completed")]
    [InlineData("handed-over")]
    [InlineData("not-taken")]
    [Trait("Category", "Network")]
    public async Task A_saved_departure_never_replays_a_replaced_completed_or_handed_over_press(string ended)
    {
        await InterruptSignedAsync();
        prefs = prefs with
        {
            UpdateInstallAsked = ended == "replaced" ? Again : Press,
            LastUpdate = ended == "completed" ? new UpdateResult { Request = Press, Outcome = UpdateOutcome.Updated, At = time.GetUtcNow() } : null,
            UpdateHandedOver = ended == "handed-over",
            UpdateTaken = ended == "not-taken" ? [] : prefs.UpdateTaken,
        };
        RestartInterruptedUpdater();

        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.Null(auto.State.Request);
        Assert.Equal([Press], Departed());
        Assert.Null(prefs.UpdateDeparture);
    }

    async Task StartCancellationAsync()
    {
        prefs = prefs with { AutoUpdate = false };
        processes.OnStart = () => host.Start();
        host.On(HostOps.UpdateRecovery, _ => new UpdateRecoveryResult(true));
        await StartAsync();
    }

    async Task InterruptSignedAsync(bool restart = false, bool recorded = false, TimeSpan? life = null)
    {
        await StartCancellationAsync();
        Departs(Committed, new UpdateDepartResult(UpdateDepartOutcome.Refused, ManageReason.Changed));
        updater.ApplyFails = new OperationCanceledException("fake interruption after departure");
        await NowAsync(life: life);
        Assert.Equal(Press, auto.State.Request);
        Assert.Null(prefs.LastUpdate);
        updater.ApplyFails = null;
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the fake host recovered");
        if (recorded) { AutoUpdater.Record(() => prefs, p => prefs = p, updater, Press); }
        if (restart) { RestartInterruptedUpdater(); }
    }

    void RestartInterruptedUpdater()
    {
        var path = Path.Combine(app, "interrupted-preferences.json");
        prefs.Save(path);
        prefs = AppPreferences.Load(path);
        time = new InstallationReleaseClock(time.GetUtcNow());
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time);
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add,
            _ => others, time, preflight: _ => preflight?.Invoke());
    }
}
