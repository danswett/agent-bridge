using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class UpdateHostRecoveryTests : IAsyncLifetime
{
    const string Request = "5bb933dc-c33f-4879-b125-189fe3733a90";
    const string Other = "57cc11ae-281c-4447-82d0-81d800902026";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-update-recovery-" + Guid.NewGuid().ToString("N"));
    MemoryHost channel = new();
    readonly FakeProcesses processes = new();
    readonly FakeTasks tasks = new();
    readonly Package package = new();
    readonly ConcurrentQueue<string> log = new();
    FakeTimeProvider clock = new(Make.T0);
    // A press from another device is what these follow: a machine set to Restart to update installs nothing by itself.
    AppPreferences prefs = new() { WhenUpdateReady = UpdateWhenReady.RestartToUpdate };
    bool saveFails;
    Exception? freshStatusFailure;
    readonly List<AppPreferences> saves = [];
    HostConnection connection = null!;
    HostManager manager = null!;
    AutoUpdater auto = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(folder);
        var layout = new InstallLayout(folder, folder, "test");
        File.WriteAllText(layout.HostExe, "");
        File.WriteAllText(layout.LauncherExe, "");
        processes.OnStart = () => throw new IOException("unexpected fake host start");
        manager = new(layout, tasks, processes, _ => throw freshStatusFailure ?? new HostNotRunningException("fake absent host"), "test", "test")
        { Time = clock, Elevated = () => false, OtherProfiles = () => [], PackageHosts = () => [] };
        connection = new(_ => Task.FromResult<IClientChannel>(channel), new LockedDispatcher(), log.Enqueue) { Subscribes = false, Time = clock };
        connection.Start();
        await connection.WhenConnectedAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Create();
    }

    void Create() => auto = new(package, connection, manager, () => prefs,
        p => saves.Add(prefs = saveFails && p.UpdateTaken?.Contains(Other) == true ? throw new IOException("fake preferences write failure") : p),
        log.Enqueue, _ => null, clock, new LockedDispatcher());
    Task Press() => auto.Ask(UpdateAskKind.Install, Request, Make.T0, new UpdateNowAsk("0.2.0", null, Make.T0 + UpdateProtocol.NowLife), "test device");
    void Retained(int starts = 0)
    {
        Assert.Equal(Request, auto.State.Request);
        Assert.Equal(Request, prefs.UpdateInstallAsked);
        Assert.Null(prefs.LastUpdate);
        Assert.False(package.Applied);
        Assert.Equal(starts, processes.Started.Count);
        Assert.Empty(tasks.Ran);
    }
    void Restart()
    {
        var path = Path.Combine(folder, "preferences.json");
        prefs.Save(path);
        prefs = AppPreferences.Load(path);
        clock = new(clock.GetUtcNow());
        Create();
    }
    void NothingCarriedOut(int departures)
    {
        Assert.False(package.Applied);
        Assert.Equal(departures, channel.Departures);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, false)]
    [InlineData(3, true)]
    [InlineData(1, false, true)]
    public async Task Status_loss_before_or_during_preparation_keeps_the_press_and_retries_without_another_press(int failAt, bool plain, bool pastLife = false)
    {
        // A device's plain Install goes at once (#6598), so its status loss is set before the ask.
        channel.FailAt = failAt;
        if (plain)
        {
            connection.Sessions.BeginSnapshot();
            connection.Sessions.EndSnapshot();
            await auto.Ask(UpdateAskKind.Install, Request, Make.T0);
        }
        else { await Press(); }
        Retained();
        if (pastLife) { clock.Advance(UpdateProtocol.NowLife); }
        channel.FailAt = null;
        if (plain) { clock.Advance(TimeSpan.FromMinutes(3)); }
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Equal(plain ? 0 : 1, channel.Departures);
        Assert.Equal(Request, prefs.UpdateRequest);
        Assert.Empty(processes.Started);
    }

    // Status reconciliation exhausted (its reconnects or its deadline) is status loss and keeps
    // the press; any other HostBusyException (probe, ownership, foreign host) still refuses it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exhausted_status_reconciliation_keeps_the_press_but_other_busy_hosts_refuse_it(bool statusUnreadable)
    {
        freshStatusFailure = new HostBusyException("fake host busy", new IOException("fake pipe closed")) { StatusUnreadable = statusUnreadable };
        channel.FailAt = 1;
        await Press();
        if (!statusUnreadable)
        {
            Assert.Null(auto.State.Request);
            Assert.Equal(UpdateOutcome.Refused, prefs.LastUpdate?.Outcome);
            return;
        }
        Retained();
        channel.FailAt = null;
        freshStatusFailure = null;
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Equal(1, channel.Departures);
        Assert.Empty(processes.Started);
    }

    // The same exhaustion at the install's first read of its own host, before anything is held or
    // stopped, keeps a plain Install's press; a departed Update now is never carried out again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Exhausted_status_at_the_installs_first_host_read_keeps_only_an_undeparted_press(bool now)
    {
        freshStatusFailure = new HostBusyException("fake host busy", new IOException("fake pipe closed")) { StatusUnreadable = true };
        if (now) { await Press(); }
        else
        {
            connection.Sessions.BeginSnapshot();
            connection.Sessions.EndSnapshot();
            await auto.Ask(UpdateAskKind.Install, Request, Make.T0);
        }
        if (now)
        {
            Assert.Null(auto.State.Request);
            Assert.Equal(UpdateOutcome.Failed, prefs.LastUpdate?.Outcome);
            NothingCarriedOut(1);
            return;
        }
        Retained();
        freshStatusFailure = null;
        clock.Advance(TimeSpan.FromMinutes(3));
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Equal(Request, prefs.UpdateRequest);
        Assert.Empty(processes.Started);
    }

    // An accepted press survives an app restart (D2), however old: replayed from its one saved
    // record, through the normal path, the signed one departing once (the host's checks decide).
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task An_accepted_press_survives_an_app_restart_and_installs(bool signed, bool old)
    {
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        channel.FailAt = 1;
        if (signed) { await Press(); } else { await auto.Ask(UpdateAskKind.Install, Request, Make.T0, by: "test device"); }
        Retained();
        if (old) { clock.Advance(UpdateProtocol.NowLife + TimeSpan.FromHours(1)); }
        Restart();
        Assert.Equal(Request, auto.State.Request);
        Assert.Null(prefs.LastUpdate);
        channel.FailAt = null;
        await auto.TickAsync();
        if (!signed) { clock.Advance(TimeSpan.FromMinutes(3)); await auto.TickAsync(); }
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Equal(signed ? 1 : 0, channel.Departures);
        Assert.Equal(Request, prefs.UpdateRequest);
    }

    // A saved press missing what its replay is checked by is never replayed: it ends as an older
    // app's press does, reported, and is cleared.
    [Theory]
    [InlineData("no-on")]
    [InlineData("no-release")]
    [InlineData("no-request")]
    public async Task An_incomplete_saved_press_is_ended_as_restarted_not_replayed(string row)
    {
        channel.FailAt = 1;
        await Press();
        var p = prefs.UpdateInstallPress!;
        prefs = prefs with
        {
            UpdateInstallPress = row switch
            {
                "no-on" => p with { On = null },
                "no-release" => p with { Now = p.Now! with { Release = null! } },
                _ => p with { Request = null! },
            },
        };
        Restart();
        Assert.Null(auto.State.Request);
        Assert.Null(prefs.UpdateInstallPress);
        Assert.Equal((UpdateOutcome.Refused, AutoUpdater.Restarted, Request),
            (prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Reason, prefs.LastUpdate?.Request));
        channel.FailAt = null;
        await auto.TickAsync();
        NothingCarriedOut(0);
    }

    // A press an older app saved only by its request is ended as that app ended it, not dropped.
    [Fact]
    public void A_legacy_saved_install_press_is_ended_as_restarted()
    {
        var path = Path.Combine(folder, "preferences.json");
        File.WriteAllText(path, $$"""{"updateInstallAsked":"{{Request}}"}""");
        prefs = AppPreferences.Load(path);
        Create();
        Assert.Equal((UpdateOutcome.Refused, AutoUpdater.Restarted, Request), (prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Reason, prefs.LastUpdate?.Request));
        Assert.Null(auto.State.Request);
        prefs.Save(path);
        Assert.DoesNotContain("updateInstallAsked", File.ReadAllText(path));
    }

    // An install that ended (failed, or a departed Update now whose package was replaced) consumes
    // its press in its first save: no state saved once the install began replays it (D2).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ended_install_is_never_replayed_from_any_state_saved_after_it_began(bool replacedAfterDeparture)
    {
        connection.Sessions.BeginSnapshot();
        connection.Sessions.EndSnapshot();
        saves.Clear();
        if (replacedAfterDeparture)
        {
            package.ReadyNow = () => saves.Any(p => p.UpdateRequest == Request) ? "0.3.0" : "0.2.0";
            await Press();
        }
        else
        {
            freshStatusFailure = new HostBusyException("fake host busy");
            await auto.Ask(UpdateAskKind.Install, Request, Make.T0);
        }
        Assert.Equal(replacedAfterDeparture ? UpdateOutcome.Refused : UpdateOutcome.Failed, prefs.LastUpdate?.Outcome);
        var begun = saves.FindIndex(p => p.UpdateRequest == Request);
        Assert.True(begun >= 0);
        freshStatusFailure = null;
        foreach (var saved in saves.Skip(begun).ToList())
        {
            prefs = saved;
            Restart();
            Assert.Null(auto.State.Request);
        }
    }

    // Completed work (handed over, applying, answered) is never replayed after a restart.
    [Theory]
    [InlineData("handed-over")]
    [InlineData("applying")]
    [InlineData("answered")]
    public async Task A_restart_never_replays_completed_work(string state)
    {
        channel.FailAt = 1;
        await Press();
        Retained();
        prefs = state switch
        {
            "handed-over" => prefs with { UpdateHandedOver = true },
            "applying" => prefs with { UpdatedFrom = "0.1.0" },
            _ => prefs with { LastUpdate = new() { Request = Request, Outcome = UpdateOutcome.Failed, At = Make.T0 } },
        };
        Restart();
        Assert.Null(auto.State.Request);
        channel.FailAt = null;
        await auto.TickAsync();
        Assert.Null(auto.State.Request);
        NothingCarriedOut(0);
    }

    [Fact]
    public async Task An_absent_host_retains_the_acceptance_until_the_same_host_reconnects()
    {
        channel.FailAt = 1;
        await Press();
        Retained();
        await channel.DisposeAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the fake channel to close");
        await auto.TickAsync();
        // Started by the app (#7795), that start failing: a press still waits for the host it came through.
        Retained(starts: 1);
        Assert.Contains(log, line => line.Contains("starting it (1 of 3 in a day)"));
        channel = new();
        connection.Reconnect();
        // The loop arms its retry delay on the fake clock only after the link has left Connected, so a
        // single advance can come before it and never be seen (#7752): time moves on until it connects.
        var reconnected = connection.WhenConnectedAsync();
        for (var looks = 0; !reconnected.IsCompleted; looks++)
        {
            Assert.True(looks < FakeHost.Patience / Wait.Look, "the same host was not reconnected");
            clock.Advance(connection.RetryDelay);
            await Task.WhenAny(reconnected, Task.Delay(Wait.Look));
        }
        await reconnected;
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Single(processes.Started);
    }

    // A host that does not answer, with no stop marker, is started by the app, at most three times
    // in a day (#7795); one someone stopped (its marker) is not.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_down_host_is_started_at_most_three_times_a_day_unless_it_was_stopped(bool stopped)
    {
        if (stopped)
        {
            Directory.CreateDirectory(manager.Layout.ProfileFolder);
            File.WriteAllText(Path.Combine(manager.Layout.ProfileFolder, HostLauncherContract.StopMarker), "");
        }
        await channel.DisposeAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the fake channel to close");
        for (var i = 0; i < 20; i++) { await auto.TickAsync(); clock.Advance(AutoUpdater.ReattachAtMost); }
        if (stopped)
        {
            Assert.Empty(processes.Started);
            Assert.Contains(log, line => line.Contains("not starting it, as it was stopped"));
            return;
        }
        Assert.Equal(AutoUpdater.HostStartsAtMost, processes.Started.Count);
        Assert.Contains(log, line => line.Contains("after the app started it 3 times in a day"));
        clock.Advance(AutoUpdater.HostStartsWindow);
        for (var i = 0; i < 5 && processes.Started.Count == AutoUpdater.HostStartsAtMost; i++)
        {
            await auto.TickAsync();
            clock.Advance(AutoUpdater.ReattachAtMost);
            await Task.Delay(20);
        }
        Assert.Equal(AutoUpdater.HostStartsAtMost + 1, processes.Started.Count);
        Assert.False(package.Applied);
    }

    // The app's own start keeps a Stop it finds in its turn (one queued ahead of it), never clearing it.
    [Fact]
    public async Task The_apps_own_start_refuses_a_stopped_host_and_keeps_its_marker()
    {
        Directory.CreateDirectory(manager.Layout.ProfileFolder);
        var marker = Path.Combine(manager.Layout.ProfileFolder, HostLauncherContract.StopMarker);
        File.WriteAllText(marker, "");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.StartUnlessStoppedAsync());
        Assert.True(File.Exists(marker));
        Assert.Empty(processes.Started);
    }

    // The app could not start its host: an automatic install between turns goes ahead without it,
    // as no host is there to run a turn or hold a question, and the release may be its fix (#7795).
    [Fact]
    public async Task An_automatic_install_goes_ahead_when_the_app_could_not_start_its_host()
    {
        prefs = prefs with { WhenUpdateReady = UpdateWhenReady.InstallBetweenTurns };
        await channel.DisposeAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the fake channel to close");
        // The settle timer runs a tick of its own when the clock moves, so the install may be that one's.
        for (var i = 0; i < 24 && !package.Applied; i++)
        {
            await auto.TickAsync();
            clock.Advance(TimeSpan.FromMinutes(5));
            await Task.Delay(20);
        }
        await Wait.UntilAsync(() => package.Applied, "the update installed without the host", why: () => string.Join("\n", log));
        Assert.InRange(processes.Started.Count, 1, AutoUpdater.HostStartsAtMost);
        Assert.Contains(log, line => line.Contains("the update installs without it"));
    }

    // A press sent back to waiting, or one whose app ended while it was asked to depart (its
    // answer lost with the app), asks again after a restart for the same request, the host
    // answering a committed one committed again. One whose answer was lost while the app ran has
    // ended there, and its request is never carried out again.
    [Theory]
    [InlineData("waiting")]
    [InlineData("in-flight")]
    [InlineData("lost")]
    public async Task A_restart_asks_again_for_an_unanswered_departure_but_not_one_already_ended(string mode)
    {
        AppPreferences? inFlight = null;
        channel.OnDeparture = () => inFlight = prefs;
        channel.Departure = new(mode == "in-flight" ? UpdateDepartOutcome.Committed : UpdateDepartOutcome.Waiting, UpdateWaitingCode.Unknown);
        channel.LoseDeparture = mode != "waiting";
        await Press();
        if (mode == "waiting") { Retained(); } else { Assert.Null(auto.State.Request); }
        if (mode == "in-flight") { prefs = inFlight!; }
        Restart();
        Assert.Equal(mode == "lost" ? null : Request, auto.State.Request);
        (channel.Departure, channel.LoseDeparture) = (new(UpdateDepartOutcome.Committed), false);
        if (mode == "lost") { await Press(); } else { await auto.TickAsync(); }
        Assert.Equal(mode != "lost", package.Applied);
        Assert.Equal(mode == "lost" ? 1 : 2, channel.Departures);
    }

    [Fact]
    public async Task Ownership_is_reported_only_after_a_failed_acceptance_write_is_retried()
    {
        channel.Status = channel.Status with { UpdateAsks = [new(Request, UpdateAskKind.Install, "test", Make.T0), new(Other, UpdateAskKind.Install, "test", Make.T0)] };
        await connection.RefreshStatusAsync();
        saveFails = true;
        using var reporter = new UpdateReporter(connection, auto, log.Enqueue);
        await reporter.ReportAsync();
        Assert.All(channel.Reports, report => Assert.DoesNotContain(Other, report.Taken ?? []));
        Assert.DoesNotContain(Other, prefs.UpdateTaken ?? []);
        saveFails = false;
        await connection.RefreshStatusAsync();
        await reporter.ReportAsync();
        Assert.Contains(Other, channel.Reports[^1].Taken ?? []);
        Assert.Contains(Other, prefs.UpdateTaken ?? []);
    }

    [Fact]
    public async Task A_failed_replacement_preserves_the_prior_acceptance_even_before_redelivery()
    {
        channel.FailAt = 1;
        await Press();
        saveFails = true;
        await Assert.ThrowsAsync<IOException>(() => auto.Ask(UpdateAskKind.Install, Other, Make.T0));
        channel.StatusUnavailable = true;
        await auto.TickAsync();
        Assert.Equal(Request, auto.State.Request);
        Assert.Equal(Request, prefs.UpdateInstallAsked);
        Assert.DoesNotContain(Other, prefs.UpdateTaken ?? []);
        Assert.False(package.Applied);
        (saveFails, channel.StatusUnavailable) = (false, false);
        await auto.Ask(UpdateAskKind.Install, Other, Make.T0);
        Assert.Contains(Other, prefs.UpdateTaken ?? []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Saving_preferences_preserves_a_complete_previous_copy_even_if_replacement_fails(bool blocked)
    {
        if (blocked && !OperatingSystem.IsWindows()) { return; } // Unix permits replacing an open file.
        var path = Path.Combine(folder, "atomic.json");
        var before = new AppPreferences { UpdateTaken = [Request] };
        before.Save(path);
        using var original = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | (blocked ? FileShare.None : FileShare.Delete));
        var after = before with { UpdateInstallPress = new(Other), UpdateTaken = [Request, Other] };
        if (blocked) { Assert.Throws<IOException>(() => after.Save(path)); } else { after.Save(path); }
        using var reader = new StreamReader(original);
        Assert.DoesNotContain(Other, reader.ReadToEnd());
        Assert.Equal(blocked ? null : Other, AppPreferences.Load(path).UpdateInstallAsked);
        Assert.Equal(blocked ? [Request] : new[] { Request, Other }, AppPreferences.Load(path).UpdateTaken);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Theory]
    [InlineData("account")]
    [InlineData("relay")]
    [InlineData("profile")]
    [InlineData("folder")]
    [InlineData("machine")]
    [InlineData("read-only")]
    public async Task Recovery_revalidates_the_original_identity_and_read_only(string change)
    {
        channel.FailAt = 1;
        await Press();
        Retained();
        var s = channel.Status;
        channel.Status = change switch
        {
            "account" => s with { Account = new("other", "other") },
            "relay" => s with { Relay = new(RelayState.Connected, "https://other.invalid") },
            "profile" => s with { Profile = "other" },
            "folder" => s with { Folder = "other" },
            "machine" => s with { Machine = s.Machine with { Id = "other" } },
            _ => s with { ReadOnly = "test restriction" },
        };
        channel.FailAt = null;
        await auto.TickAsync();
        Assert.Null(auto.State.Request);
        Assert.Equal((UpdateOutcome.Refused, Request), (prefs.LastUpdate?.Outcome, prefs.LastUpdate?.Request));
        NothingCarriedOut(0);
        Assert.Empty(processes.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_apply_or_quit_never_starts_a_host_that_was_absent_before_apply(bool quitting)
    {
        var quitDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Apply() => manager.StopAndApplyAsync(() => { }, () => throw new IOException("fake failed apply"), preflight: _ =>
        {
            if (quitting && File.Exists(Path.Combine(manager.Layout.ProfileFolder, HostLauncherContract.StopMarker)))
            { manager.Quit(TimeSpan.FromSeconds(10), log.Enqueue); quitDone.SetResult(); }
            return null;
        });
        if (quitting) { await Assert.ThrowsAnyAsync<OperationCanceledException>(Apply); await quitDone.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
        else { Assert.Equal("fake failed apply", (await Assert.ThrowsAsync<IOException>(Apply)).Message); }
        Assert.Empty(processes.Started);
        Assert.Empty(tasks.Ran);
    }

    public async Task DisposeAsync()
    {
        await connection.DisposeAsync();
        Directory.Delete(folder, recursive: true);
    }

    sealed class Package : IUpdater
    {
        public string? InstalledVersion => "0.1.0";
        public string? Ready => ReadyNow();
        public Func<string?> ReadyNow = () => "0.2.0";
        public string Found = "0.2.0";
        public Exception? CheckFails, DownloadFails, ApplyFails;
        public string? PendingNotes => null;
        public bool Applied;
        public Task<string?> CheckAsync() => CheckFails is { } e ? Task.FromException<string?>(e) : Task.FromResult<string?>(Found);
        public Task DownloadAsync(Action<int> progress)
        {
            if (DownloadFails is { } e) { return Task.FromException(e); }
            var found = Found;
            ReadyNow = () => found;
            return Task.CompletedTask;
        }
        public void ApplyAndRestart(string version, Action? handedOver = null)
        {
            if (ApplyFails is { } e) { ApplyFails = null; throw e; }
            Applied = true; handedOver?.Invoke();
        }
    }

    sealed class MemoryHost : IClientChannel
    {
        readonly Channel<ChannelEvent> events = Channel.CreateUnbounded<ChannelEvent>();
        readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HostStatus Status = FakeHost.StatusOf() with { Account = new("test", "test-account"), Relay = new(RelayState.Connected, "https://relay.invalid") };
        public int? FailAt;
        public bool StatusUnavailable, LoseDeparture;
        int reads;
        public int Departures;
        public Action? OnDeparture;
        public readonly List<UpdateReport> Reports = [];
        public UpdateDepartResult Departure = new(UpdateDepartOutcome.Committed);
        public string PeerId => "host-id"; public string PeerName => "test"; public string PeerKind => "host";
        public bool IsOpen => !closed.Task.IsCompleted; public Task Closed => closed.Task; public Exception? CloseReason => null;
        public ChannelReader<ChannelEvent> Events => events.Reader;
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            if (op == HostOps.Status && (++reads >= FailAt || StatusUnavailable)) { throw new IOException("fake transient status loss"); }
            if (op == HostOps.UpdateReport) { Reports.Add((UpdateReport)data!); }
            object answer = op switch
            {
                Ops.Hello => new HelloResult(1, Status.Machine, [HostOps.Capability]),
                HostOps.Subscribe or HostOps.Status => Status,
                HostOps.ProbeHold => new ProbeHoldResult(false),
                HostOps.UpdateDepart => Depart(),
                HostOps.UpdateReport => new { },
                _ => throw new InvalidOperationException("unexpected fake operation: " + op),
            };
            return Task.FromResult(JsonSerializer.SerializeToElement(new { ok = true, result = answer }, ProtocolJson.Options));
        }
        UpdateDepartResult Depart()
        {
            Departures++;
            OnDeparture?.Invoke();
            return LoseDeparture ? throw new IOException("fake lost departure answer") : Departure;
        }
        public async Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            (await RequestAsync(op, data, timeout, ct, progress), -1);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new InvalidOperationException("no events sent");
        public ValueTask DisposeAsync() { closed.TrySetResult(); events.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
