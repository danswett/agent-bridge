using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class AutoUpdaterTests
{
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_press_is_not_acknowledged_until_its_journal_is_durable_and_a_save_failure_is_retried()
    {
        prefs = prefs with { AutoUpdate = false };
        host.On(HostOps.UpdateReport, _ => new { ok = true });
        await StartAsync(FakeHost.StatusOf() with { UpdateAsks = [new UpdateAsk(Press, UpdateAskKind.Check, "device", Make.T0)] });
        var fail = true;
        var journaled = new AutoUpdater(updater, connection, manager, () => prefs, p =>
        {
            if (fail) { throw new IOException("fake journal unavailable"); }
            prefs = p;
        }, log.Add, _ => null, time);
        using var reporter = new UpdateReporter(connection, journaled, log.Add);
        await reporter.ReportAsync();
        Assert.All(Reports(), r => Assert.Null(r.Taken));
        Assert.Null(prefs.UpdateTaken);

        fail = false;
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => Reports().Any(r => r.Taken?.Contains(Press) == true), "durable acceptance reported");

        Assert.Single(prefs.UpdateTaken!);
        Assert.Equal(1, updater.Checks);
    }

    [Theory]
    [InlineData("accepted")]
    [InlineData("checking")]
    [InlineData("downloading")]
    [InlineData("waiting")]
    [Trait("Category", "Network")]
    public async Task An_accepted_install_survives_death_at_each_pre_handoff_boundary(string boundary)
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        AppPreferences? durable = null;
        var dying = new AutoUpdater(updater, connection, manager, () => prefs, p =>
        {
            prefs = p;
            if (boundary == "accepted" && durable is null && p.UpdateTaken?.Contains(Press) == true)
            {
                durable = p;
                throw new InvalidOperationException("fake process death after durable acceptance");
            }
        }, log.Add, _ => null, time);
        updater.Asks = () =>
        {
            if (boundary == "checking") { durable = prefs; }
            return Task.CompletedTask;
        };
        updater.OnDownload = () => { if (boundary == "downloading") { durable = prefs; } };
        if (boundary == "accepted")
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => dying.Ask(UpdateAskKind.Install, Press));
        }
        else
        {
            await dying.Ask(UpdateAskKind.Install, Press);
            if (boundary == "waiting") { durable = prefs; }
        }
        var path = Path.Combine(app, "accepted-preferences.json");
        Assert.IsType<AppPreferences>(durable).Save(path);
        prefs = AppPreferences.Load(path);
        updater.Asks = null;
        updater.OnDownload = null;
        updater.Ready = null;
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);

        Assert.Equal(Press, restarted.State.Request);
        await restarted.Ask(UpdateAskKind.Install, Press);
        await GoIdleAsync("s1");
        await restarted.TickAsync();
        time.Advance(AutoUpdater.IdleFor);
        await restarted.TickAsync();

        Assert.True(updater.Applied);
        Assert.Equal(Press, prefs.UpdateRequest);
        Assert.Single(prefs.UpdateTaken!);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Network")]
    public async Task Replay_keeps_an_Update_now_expiry_instead_of_turning_it_into_an_unbounded_install(bool offline, bool fault)
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var replaying = false;
        host.On(HostOps.UpdateDepart, _ => fault && replaying ? throw new IOException("fake reconcile failure") : new UpdateDepartResult(UpdateDepartOutcome.Waiting, UpdateWaitingCode.TurnRunning));
        var terms = new UpdateNowAsk("0.2.0", null, time.GetUtcNow().AddMinutes(15));
        await auto.Ask(UpdateAskKind.Install, Press, now: terms, by: "device");
        var durable = prefs;
        replaying = true;
        if (offline) { await host.StopAsync(); await Wait.UntilAsync(() => connection.State != LinkState.Connected, "fake host disconnected"); }
        time.Advance(TimeSpan.FromMinutes(16));
        prefs = durable;

        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        await restarted.TickAsync();
        if (offline || fault) { Assert.Equal(Press, restarted.State.Request); time.Advance(AutoUpdater.DepartWait); await restarted.TickAsync(); await restarted.TickAsync(); }

        Assert.False(updater.Applied);
        Assert.Null(restarted.State.Request);
        Assert.Equal(ManageReason.Expired, restarted.State.Last?.Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Death_at_handoff_retries_only_if_the_new_version_did_not_take(bool installed)
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();
        AppPreferences? durable = null;
        updater.OnApply = () => durable = prefs;
        await auto.Ask(UpdateAskKind.Install, Press);
        await TwoIdleTicksAsync();
        Assert.True(updater.Applied);
        prefs = Assert.IsType<AppPreferences>(durable);
        updater.OnApply = null;
        updater.Applied = false;
        if (installed)
        {
            updater.InstalledVersion = "0.2.0";
            updater.Found = null;
            updater.Ready = null;
        }
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time);
        await connection.DisposeAsync();
        await StartAsync();
        var restarted = auto;
        await restarted.TickAsync();
        time.Advance(AutoUpdater.IdleFor);
        await restarted.TickAsync();

        Assert.Equal(!installed, updater.Applied);
        Assert.Single(prefs.UpdateTaken!);
        if (installed) { Assert.Null(restarted.State.Request); }
        else { Assert.Equal(Press, prefs.UpdateRequest); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Replay_waits_for_the_starting_host_and_rechecks_its_current_read_only_boundary()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.Ask(UpdateAskKind.Install, Press);
        await host.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "fake host disconnected");
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        var checks = updater.Checks;
        await restarted.TickAsync();
        Assert.Equal(checks + 1, updater.Checks);
        Assert.Equal(Press, restarted.State.Request);
        Assert.False(updater.Applied);

        host.Status = host.Status with { ReadOnly = "owner disabled remote writes" };
        host.Start();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Status?.ReadOnly is not null, "fake host reconnected");
        await restarted.TickAsync();

        Assert.False(updater.Applied);
        Assert.Null(restarted.State.Request);
        Assert.Contains("read-only", restarted.State.Last?.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_refusal_commits_its_outcome_together_with_the_taken_identity(bool expired)
    {
        await StartAsync();
        var writes = new List<AppPreferences>();
        var journaled = new AutoUpdater(updater, connection, manager, () => prefs, p => { prefs = p; writes.Add(p); }, log.Add, _ => null, time);
        await journaled.Ask(UpdateAskKind.Install, Press,
            at: expired ? null : time.GetUtcNow() - UpdateProtocol.Lapses - TimeSpan.FromSeconds(1),
            now: expired ? new UpdateNowAsk("0.2.0", null, time.GetUtcNow()) : null);

        Assert.All(writes.Where(p => p.UpdateTaken?.Contains(Press) == true), p => Assert.Equal(Press, p.LastUpdate?.Request));
        Assert.Equal(UpdateOutcome.Refused, prefs.LastUpdate?.Outcome);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_finished_press_never_loses_its_journal_before_its_outcome_is_durable()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.Found = null;
        await StartAsync();
        var writes = new List<AppPreferences>();
        var journaled = new AutoUpdater(updater, connection, manager, () => prefs, p => { prefs = p; writes.Add(p); }, log.Add, _ => null, time);
        await journaled.Ask(UpdateAskKind.Check, Press);

        Assert.All(writes.Where(p => p.UpdateTaken?.Contains(Press) == true && p.UpdatePending?.Any(x => x.Request == Press) != true),
            p => Assert.Equal(Press, p.LastUpdate?.Request));
        Assert.Equal(UpdateOutcome.Current, prefs.LastUpdate?.Outcome);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_reported_installer_failure_does_not_replay_the_same_press_forever()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.Ask(UpdateAskKind.Install, Press);
        AutoUpdater.Record(() => prefs, p => prefs = p, updater, Press);
        AutoUpdater.HandedOver(() => prefs, p => prefs = p)();
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time);

        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);

        Assert.Equal(UpdateOutcome.Failed, restarted.State.Last?.Outcome);
        Assert.Null(restarted.State.Request);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_accepted_press_still_runs_when_its_redundant_bookkeeping_save_failed()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.Found = null;
        await StartAsync();
        var writes = 0;
        var fail = false;
        var journaled = new AutoUpdater(updater, connection, manager, () => prefs, p =>
        {
            if (fail && ++writes == 2) { throw new IOException("fake trailing save failure"); }
            prefs = p;
        }, log.Add, _ => null, time);
        await journaled.Ask(UpdateAskKind.Check, "earlier");
        time.Advance(AutoUpdater.CheckAgainAfter + TimeSpan.FromSeconds(1));
        fail = true;
        await Assert.ThrowsAsync<IOException>(() => journaled.Ask(UpdateAskKind.Check, Press));
        await journaled.Ask(UpdateAskKind.Check, Press);
        await journaled.TickAsync();

        Assert.Equal(2, updater.Checks);
        Assert.Equal(Press, prefs.LastUpdate?.Request);
        time.Advance(AutoUpdater.CheckAgainAfter + TimeSpan.FromSeconds(1));
        await journaled.Ask(UpdateAskKind.Check, Press);
        Assert.Equal(2, updater.Checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_unwritable_journal_during_install_does_not_leave_the_installing_flag_latched(bool deliveryBusy)
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();
        var fail = !deliveryBusy;
        var recording = false;
        if (deliveryBusy) { host.On(HostOps.Stop, _ => { fail = true; throw new InvalidOperationException(HostStopRequest.DeliveryBusy); }); }
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p =>
        {
            recording |= p.UpdatedFrom is not null;
            if (fail && recording) { throw new IOException("fake persistent disk failure"); }
            prefs = p;
        }, log.Add, _ => null, time);
        await auto.Ask(UpdateAskKind.Install, Press);
        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.NotEqual(UpdatePhase.Installing, auto.State.Phase);
        Assert.Equal(Press, auto.State.Request);
        Assert.Contains(log, l => l.Contains("fake persistent disk failure", StringComparison.Ordinal));
        fail = false;
        host.StopsWhenAsked();
        await TwoIdleTicksAsync();
        Assert.True(updater.Applied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Legacy_startup_save_failures_do_not_abort_the_updater_or_replay_legacy_presses(bool unauthorized)
    {
        prefs = prefs with { AutoUpdate = false };
        updater.Found = null;
        await StartAsync();
        prefs = prefs with { UpdatePending = null, UpdateInstallAsked = "old-install", UpdateCheckAsked = "old-check" };
        var writes = 0;
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p =>
        {
            if (++writes == 1) { throw unauthorized ? new UnauthorizedAccessException("fake startup disk failure") : new IOException("fake startup disk failure"); }
            prefs = p;
        }, log.Add, _ => null, time);

        Assert.Null(restarted.State.Request);
        Assert.Contains(log, l => l.Contains("legacy", StringComparison.Ordinal) && l.Contains("could not be saved", StringComparison.Ordinal));
        await restarted.Ask(UpdateAskKind.Check, Press);
        Assert.Equal(1, updater.Checks);
        Assert.False(updater.Applied);
        Assert.Equal(Press, prefs.LastUpdate?.Request);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [Trait("Category", "Network")]
    public async Task Replay_reconciles_a_consumed_departure_only_when_that_host_actually_committed(bool beforeReply, bool commit, bool crossExpiry = false)
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        AppPreferences? durable = null;
        var consumed = false;
        var replays = 0;
        var departures = 0;
        var applies = 0;
        updater.OnApply = () => applies++;
        UpdateDepartResult? committed = null;
        host.On(HostOps.UpdateDepart, _ =>
        {
            if (consumed) { if (crossExpiry && commit && ++replays == 1) { throw new IOException("fake transient reconcile fault"); } return committed ?? new(UpdateDepartOutcome.Refused, ManageReason.Changed); }
            consumed = true;
            if (crossExpiry) { time.Advance(TimeSpan.FromMinutes(15) - TimeSpan.FromSeconds(1)); }
            if (commit) { departures++; committed = new(UpdateDepartOutcome.Committed, Transition: Guid.NewGuid().ToString()); }
            if (beforeReply)
            {
                durable = prefs;
                throw new IOException("fake app death after consumption before reply");
            }
            return committed ?? new(UpdateDepartOutcome.Refused, ManageReason.Changed);
        });
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p =>
        {
            if (!beforeReply && durable is null && p.UpdatedFrom is not null)
            {
                durable = prefs;
                throw new IOException("fake app death after reply before persistence");
            }
            prefs = p;
        }, log.Add, _ => null, time);
        await auto.Ask(UpdateAskKind.Install, Press, now: new UpdateNowAsk("0.2.0", null, time.GetUtcNow().AddMinutes(15)));
        Assert.False(updater.Applied);
        if (crossExpiry) { time.Advance(TimeSpan.FromSeconds(2)); }
        prefs = Assert.IsType<AppPreferences>(durable);
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        await auto.TickAsync();
        await auto.TickAsync();

        Assert.Equal(commit, updater.Applied);
        Assert.Equal(commit ? 1 : 0, applies);
        Assert.Equal(commit ? 1 : 0, departures);
        Assert.Equal(crossExpiry && commit ? 4 : 2, host.Sent(HostOps.UpdateDepart).Count);
        Assert.All(Departed(), request => Assert.Equal(Press, request));
        Assert.Single(prefs.UpdateTaken!);
        if (!commit) { Assert.Equal(UpdateOutcome.Refused, prefs.LastUpdate?.Outcome); }
    }
}
