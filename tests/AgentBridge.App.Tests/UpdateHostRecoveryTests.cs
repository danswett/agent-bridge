using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class UpdateHostRecoveryTests : IAsyncLifetime
{
    const string Request = "5bb933dc-c33f-4879-b125-189fe3733a90";
    const string Other = "57cc11ae-281c-4447-82d0-81d800902026";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-update-recovery-" + Guid.NewGuid().ToString("N"));
    MemoryHost channel = new();
    readonly FakeProcesses processes = new();
    readonly FakeTasks tasks = new();
    readonly Package package = new();
    readonly List<string> log = [];
    FakeTimeProvider clock = new(Make.T0);
    AppPreferences prefs = new();
    bool saveFails;
    Func<AppPreferences, bool>? refuseSave;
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
        manager = new(layout, tasks, processes, _ => throw new HostNotRunningException("fake absent host"), "test", "test")
        {
            Time = clock,
            Elevated = () => false,
            OtherProfiles = () => [],
            PackageHosts = () => [],
        };
        connection = new(_ => Task.FromResult<IClientChannel>(channel), new LockedDispatcher(), log.Add)
        {
            Subscribes = false,
            Time = clock,
        };
        connection.Start();
        await connection.WhenConnectedAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Create();
    }

    void Create() => auto = new(package, connection, manager, () => prefs, p =>
    {
        if ((saveFails && p.UpdateTaken?.Contains(Other) == true) || refuseSave?.Invoke(p) == true)
        { throw new IOException("fake preferences write failure"); }
        prefs = p;
    }, log.Add, _ => null, clock, new LockedDispatcher());
    Task Press() => auto.Ask(UpdateAskKind.Install, Request, Make.T0,
        new UpdateNowAsk("0.2.0", null, Make.T0 + UpdateProtocol.NowLife), "test device");
    void Retained()
    {
        Assert.Equal(Request, auto.State.Request);
        Assert.Equal(Request, prefs.UpdateInstallAsked);
        Assert.Null(prefs.LastUpdate);
        Assert.False(package.Applied);
        Assert.Empty(processes.Started);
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

    [Theory]
    [InlineData(1, false, false)]
    [InlineData(2, false, false)]
    [InlineData(3, false, false)]
    [InlineData(1, true, false)]
    [InlineData(3, true, true)]
    public async Task Status_loss_before_or_during_preparation_keeps_the_press_and_retries_without_another_press(int failAt, bool restart, bool plain)
    {
        if (plain)
        {
            connection.Sessions.BeginSnapshot();
            connection.Sessions.EndSnapshot();
            await auto.Ask(UpdateAskKind.Install, Request, Make.T0);
            clock.Advance(TimeSpan.FromMinutes(3));
        }
        channel.FailAt = failAt;
        if (plain) { await auto.TickAsync(); } else { await Press(); }
        Retained();
        if (restart) { Restart(); Retained(); }
        channel.FailAt = null;
        if (plain) { await auto.TickAsync(); Assert.False(package.Applied); clock.Advance(TimeSpan.FromMinutes(3)); }
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Equal(plain ? 0 : 1, channel.Departures);
        Assert.Equal(Request, prefs.UpdateRequest);
        Assert.Empty(processes.Started);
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
        Retained();
        Assert.Contains(log, line => line.Contains("not starting it, as only the person"));
        channel = new();
        connection.Reconnect();
        clock.Advance(TimeSpan.FromSeconds(3));
        await connection.WhenConnectedAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await auto.TickAsync();
        Assert.True(package.Applied, string.Join("\n", log));
        Assert.Empty(processes.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_restart_never_replays_a_departure_without_a_durable_waiting_result(bool interrupted)
    {
        AppPreferences? inFlight = null;
        channel.OnDeparture = () => inFlight = prefs;
        channel.Departure = new(UpdateDepartOutcome.Waiting, UpdateWaitingCode.Unknown);
        await Press();
        Retained();
        if (interrupted) { prefs = inFlight!; }
        Restart();
        if (!interrupted) { Retained(); }
        channel.Departure = new(UpdateDepartOutcome.Committed);
        await auto.TickAsync();
        Assert.False(package.Applied);
        Assert.Equal(1, channel.Departures);
    }

    [Fact]
    public async Task Ownership_is_reported_only_after_a_failed_acceptance_write_is_retried()
    {
        channel.Status = channel.Status with { UpdateAsks = [new(Request, UpdateAskKind.Install, "test", Make.T0), new(Other, UpdateAskKind.Install, "test", Make.T0)] };
        await connection.RefreshStatusAsync();
        saveFails = true;
        using var reporter = new UpdateReporter(connection, auto, log.Add);
        await reporter.ReportAsync();
        Assert.All(channel.Reports, report => Assert.DoesNotContain(Other, report.Taken ?? []));
        Assert.DoesNotContain(Other, prefs.UpdateTaken ?? []);
        saveFails = false;
        await connection.RefreshStatusAsync();
        await reporter.ReportAsync();
        Assert.Contains(Other, channel.Reports[^1].Taken ?? []);
        Assert.Contains(Other, prefs.UpdateTaken ?? []);
        Assert.NotNull(prefs.UpdateAccepted);
    }

    [Fact]
    public async Task A_failed_replacement_preserves_the_prior_acceptance_even_before_redelivery()
    {
        channel.FailAt = 1;
        await Press();
        var prior = prefs.UpdateAccepted;
        saveFails = true;
        await Assert.ThrowsAsync<IOException>(() => auto.Ask(UpdateAskKind.Install, Other, Make.T0));
        channel.StatusUnavailable = true;
        await auto.TickAsync();
        Assert.Equal(Request, auto.State.Request);
        Assert.Equal(prior, prefs.UpdateAccepted);
        Assert.DoesNotContain(Other, prefs.UpdateTaken ?? []);
        Assert.False(package.Applied);
        saveFails = false;
        channel.StatusUnavailable = false;
        await auto.Ask(UpdateAskKind.Install, Other, Make.T0);
        Assert.Contains(Other, prefs.UpdateTaken ?? []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Resuming_does_not_require_a_cleanup_write_and_retries_failed_cleanup(bool cleanup)
    {
        channel.FailAt = 1;
        await Press();
        prefs = prefs with { UpdateCheckAsked = cleanup ? Other : null };
        channel.StatusUnavailable = true;
        refuseSave = _ => true;
        Create();
        Retained();
        await auto.TickAsync();
        Retained();
        Assert.Equal(cleanup ? Other : null, prefs.UpdateCheckAsked);
        if (cleanup) { Assert.Contains(log, line => line.Contains("cleanup")); }
        refuseSave = null;
        await auto.TickAsync();
        Assert.Null(prefs.UpdateCheckAsked);
        Retained();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_departure_write_does_not_suppress_expiry_or_send_authority(bool afterWaiting)
    {
        var departed = false;
        if (afterWaiting) { channel.Departure = new(UpdateDepartOutcome.Waiting, UpdateWaitingCode.Unknown); }
        channel.OnDeparture = () => departed = true;
        refuseSave = p => afterWaiting ? departed && p.UpdateAccepted?.Departing == false : p.UpdateAccepted?.Departing == true;
        await Press();
        Assert.Equal(afterWaiting ? 1 : 0, channel.Departures);
        Assert.Equal(afterWaiting, prefs.UpdateAccepted?.Departing);
        refuseSave = null;
        clock.Advance(UpdateProtocol.NowLife);
        await auto.TickAsync();
        Assert.Null(auto.State.Request);
        Assert.Equal(ManageReason.Expired, prefs.LastUpdate?.Code);
        Assert.False(package.Applied);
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
        using var original = new FileStream(path, FileMode.Open, FileAccess.Read,
            FileShare.Read | (blocked ? FileShare.None : FileShare.Delete));
        var after = before with { UpdateInstallAsked = Other, UpdateTaken = [Request, Other] };
        if (blocked) { Assert.Throws<IOException>(() => after.Save(path)); }
        else { after.Save(path); }
        using var reader = new StreamReader(original);
        Assert.DoesNotContain(Other, reader.ReadToEnd());
        Assert.Equal(blocked ? null : Other, AppPreferences.Load(path).UpdateInstallAsked);
        Assert.Equal(blocked ? [Request] : new[] { Request, Other }, AppPreferences.Load(path).UpdateTaken);
        Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
    }

    [Theory]
    [InlineData("unbound")]
    [InlineData("handed-over")]
    [InlineData("applying")]
    [InlineData("answered")]
    public async Task A_restart_does_not_replay_unbound_or_already_completed_work(string state)
    {
        channel.FailAt = 1;
        await Press();
        prefs = state switch
        {
            "unbound" => prefs with { UpdateAccepted = null },
            "handed-over" => prefs with { UpdateHandedOver = true },
            "applying" => prefs with { UpdatedFrom = "0.1.0" },
            _ => prefs with { LastUpdate = new() { Request = Request, Outcome = UpdateOutcome.Failed, At = Make.T0 } },
        };
        Restart();
        channel.FailAt = null;
        await auto.TickAsync();
        Assert.Null(auto.State.Request);
        Assert.False(package.Applied);
        Assert.Equal(0, channel.Departures);
    }

    [Fact]
    public async Task A_lost_departure_answer_is_terminal_and_cannot_replay_authority_after_restart()
    {
        channel.LoseDeparture = true;
        await Press();
        Assert.Null(auto.State.Request);
        Restart();
        channel.LoseDeparture = false;
        await Press();
        Assert.False(package.Applied);
        Assert.Equal(1, channel.Departures);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("relay")]
    [InlineData("profile")]
    [InlineData("folder")]
    [InlineData("machine")]
    [InlineData("read-only")]
    [InlineData("expired")]
    public async Task Recovery_revalidates_the_original_identity_read_only_and_expiry(string change)
    {
        channel.FailAt = 1;
        await Press();
        Retained();
        Restart();
        Retained();
        channel.Status = change switch
        {
            "account" => channel.Status with { Account = new("other", "other") },
            "relay" => channel.Status with { Relay = new(RelayState.Connected, "https://other.invalid") },
            "profile" => channel.Status with { Profile = "other" },
            "folder" => channel.Status with { Folder = "other" },
            "machine" => channel.Status with { Machine = channel.Status.Machine with { Id = "other" } },
            "read-only" => channel.Status with { ReadOnly = "test restriction" },
            _ => channel.Status,
        };
        if (change == "expired") { clock.Advance(UpdateProtocol.NowLife); }
        channel.FailAt = null;
        await auto.TickAsync();
        Assert.Null(auto.State.Request);
        Assert.Equal(UpdateOutcome.Refused, prefs.LastUpdate?.Outcome);
        Assert.Equal(Request, prefs.LastUpdate?.Request);
        Assert.False(package.Applied);
        Assert.Equal(0, channel.Departures);
        Assert.Empty(processes.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_apply_or_quit_never_starts_a_host_that_was_absent_before_apply(bool quitting)
    {
        var quitDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task Apply() => manager.StopAndApplyAsync(() => { }, () => throw new IOException("fake failed apply"),
            preflight: _ =>
            {
                if (quitting && File.Exists(Path.Combine(manager.Layout.ProfileFolder, HostLauncherContract.StopMarker)))
                { manager.Quit(TimeSpan.FromSeconds(10), log.Add); quitDone.SetResult(); }
                return null;
            });
        if (quitting) { await Assert.ThrowsAnyAsync<OperationCanceledException>(Apply); }
        else { Assert.Equal("fake failed apply", (await Assert.ThrowsAsync<IOException>(Apply)).Message); }
        if (quitting) { await quitDone.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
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
        public string? Ready => "0.2.0";
        public string? PendingNotes => null;
        public bool Applied;
        public Task<string?> CheckAsync() => Task.FromResult<string?>("0.2.0");
        public Task DownloadAsync(Action<int> progress) => throw new InvalidOperationException("already downloaded");
        public void ApplyAndRestart(string version, Action? handedOver = null) { Applied = true; handedOver?.Invoke(); }
    }

    sealed class MemoryHost : IClientChannel
    {
        readonly Channel<ChannelEvent> events = Channel.CreateUnbounded<ChannelEvent>();
        readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public HostStatus Status = FakeHost.StatusOf() with
        {
            Account = new("test", "test-account"),
            Relay = new(RelayState.Connected, "https://relay.invalid"),
        };
        public int? FailAt;
        public bool StatusUnavailable;
        int reads;
        public int Departures;
        public bool LoseDeparture;
        public Action? OnDeparture;
        public readonly List<UpdateReport> Reports = [];
        public UpdateDepartResult Departure = new(UpdateDepartOutcome.Committed);
        public string PeerId => "host-id";
        public string PeerName => "test";
        public string PeerKind => "host";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public Exception? CloseReason => null;
        public ChannelReader<ChannelEvent> Events => events.Reader;
        public Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            if (op == HostOps.Status && (++reads == FailAt || StatusUnavailable)) { throw new IOException("fake transient status loss"); }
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
            if (LoseDeparture) { throw new IOException("fake lost departure answer"); }
            return Departure;
        }
        public async Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            (await RequestAsync(op, data, timeout, ct, progress), -1);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new InvalidOperationException("no events sent");
        public ValueTask DisposeAsync() { closed.TrySetResult(); events.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }
}
