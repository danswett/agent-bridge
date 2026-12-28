using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #6497: one shared installation's update is one transaction for its same-account profiles.
public sealed partial class HostManagerTests
{
    HostManager SharedInstall(Func<string, CancellationToken, Task<LocalChannel>> connectTo, IProfileApps? apps = null) => new(manager.Layout, tasks, processes,
        ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
    {
        PackageHosts = () => processes.Alive.ToArray(),
        OtherProfiles = () => [Path.Combine(manager.Layout.DataRoot, "other")],
        ConnectTo = connectTo,
        ProfileApps = apps,
        Elevated = () => false,
        LaptopReason = () => null,
        StartTimeout = TimeSpan.FromSeconds(5),
        Poll = TimeSpan.FromMilliseconds(20),
    };

    // Neither host's process can be looked at from here: only a pipe can say whose each is.
    static readonly PackageProcesses.Observed[] HiddenHosts =
        [new(4242, "agent-bridge-host", null, null) { StartedAt = Make.T0 }, new(4343, "agent-bridge-host", null, null) { StartedAt = Make.T0.AddSeconds(1) }];

    void TwoProfileHosts(FakeHost other, HostAccount? account)
    {
        host.Status = host.Status with { Account = new HostAccount("octo", "1") };
        other.Status = other.Status with { ProcessId = 4343, Account = account };
        other.On(HostOps.ProbeHold, _ => new ProbeHoldResult(false, null));
        other.StopsWhenAsked(_ => processes.Alive.Remove(4343));
        other.Start();
        processes.Alive.UnionWith([4242, 4343]);
        processes.StartTimes[4242] = Make.T0;
        processes.StartTimes[4343] = Make.T0.AddSeconds(1);
        host.StopsWhenAsked(_ => processes.Alive.Remove(4242));
        host.Start();
        Directory.CreateDirectory(Path.Combine(manager.Layout.DataRoot, "other"));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Same_account_profiles_update_once_and_the_next_start_restores_both_hosts()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));

        await m.ProveParticipantsAsync();
        Assert.Null(PackageProcesses.Others(app, "test", 10, null, HiddenHosts, m.Participants));
        var applied = 0;
        await m.StopAndApplyAsync(() => { }, () => applied++, waitForFiles: false);

        Assert.Equal(1, applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.NotEmpty(other.Sent(HostOps.ProbeHold));
        // The participant leaves through its own delivery-fenced planned stop, never only by Update.exe's kill.
        Assert.True(Assert.Single(other.Sent(HostOps.Stop)).GetProperty("plannedReplacement").GetBoolean());

        // Update.exe ends every process of the installation; the new app's start brings both back.
        await other.StopAsync();
        processes.Alive.Remove(4343);
        processes.OnStart = () => (processes.Started[^1].Args[^1] == "other" ? other : host).Start();
        await SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct)).StartAsync();

        Assert.Equal(["serve --profile other", "serve --profile test"], processes.Started.Select(s => string.Join(' ', s.Args)));
        Assert.False(File.Exists(Path.Combine(manager.Layout.ProfileFolder, "host.update.json")));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task A_durable_probe_owner_still_proves_its_account_over_a_live_pipe(bool sameAccount)
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", sameAccount ? "1" : "2"));
        AgentBridge.Host.Core.Usage.InstallationProbeOwnership.Register(manager.Layout.DataRoot, app,
            Path.Combine(manager.Layout.DataRoot, "other"), 4343, Make.T0.AddSeconds(1));
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));
        var applied = false;
        var journal = Path.Combine(manager.Layout.ProfileFolder, "host.update.json");

        if (sameAccount)
        {
            await m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false);
            Assert.Contains("\"Participants\":\"other\"", File.ReadAllText(journal));
        }
        else
        {
            await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false));
            Assert.Empty(host.Sent(HostOps.Stop));
            Assert.False(File.Exists(journal));
        }

        Assert.Equal(sameAccount, applied);
        // Durable ownership spares the probe wait either way, never the participant's own stop.
        Assert.Empty(other.Sent(HostOps.ProbeHold));
        Assert.Equal(sameAccount ? 1 : 0, other.Sent(HostOps.Stop).Count);
        Assert.Empty(processes.Killed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task A_participant_stop_lets_turns_finish_for_a_persons_update_as_this_profiles_does(bool person)
    {
        // #8888: a participant mid-turn is given the same bounded wait as this profile's host, not refused at once.
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));

        await m.StopAndApplyAsync(() => { }, () => { }, waitForFiles: false, turnWait: person ? HostStopRequest.PersonTurnWait : null, overTurns: person);

        static string? Wait(System.Text.Json.JsonElement data) =>
            data.TryGetProperty("turnWait", out var w) && w.ValueKind == System.Text.Json.JsonValueKind.String ? w.GetString() : null;
        Assert.Equal(person ? "00:10:00" : null, Wait(Assert.Single(host.Sent(HostOps.Stop))));
        Assert.Equal(person ? "00:10:00" : null, Wait(Assert.Single(other.Sent(HostOps.Stop))));
        static bool Over(System.Text.Json.JsonElement data) => data.TryGetProperty("overTurns", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.True;
        Assert.Equal(person, Over(Assert.Single(host.Sent(HostOps.Stop))));
        Assert.Equal(person, Over(Assert.Single(other.Sent(HostOps.Stop))));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_participant_whose_turns_outlast_the_plain_stop_call_is_still_waited_for_and_the_update_applies()
    {
        // #8888: its stop answers only once its turns end, past the 115 s a plain stop waits; a person's Update still waits for it.
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        var (calls, turns) = (new StopCallClock(), new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        other.OnAsync(HostOps.Stop, async _ => { await turns.Task; processes.Alive.Remove(4343); return new { stopping = true }; });
        var m = SharedInstall(async (_, ct) =>
        {
            var ch = await LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct);
            typeof(LocalChannel).GetProperty("Time", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(ch, calls);
            return ch;
        });
        var applied = 0;
        var update = m.StopAndApplyAsync(() => { }, () => applied++, waitForFiles: false, turnWait: HostStopRequest.PersonTurnWait, overTurns: true);

        var call = await calls.Out.Task.WaitAsync(TimeSpan.FromSeconds(30));
        calls.Advance(HostStopRequest.ReplacementCall + TimeSpan.FromSeconds(1));
        Assert.False(call.IsCompleted, "the participant's stop was given up while its turns were still running");
        turns.SetResult();
        await update.WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, applied);
    }

    // The participant's stop call: its reply wait arms a timer at least as long as a plain stop's, whose state is that wait.
    sealed class StopCallClock() : FakeTimeProvider(Make.T0)
    {
        public readonly TaskCompletionSource<Task> Out = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (dueTime >= HostStopRequest.ReplacementCall && state is Task wait) { Out.TrySetResult(wait); }
            return timer;
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_participant_whose_delivery_outlasts_its_fence_keeps_the_update_back_and_is_never_cut()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        other.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        processes.OnStart = () => host.Start();
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));
        var applied = false;

        var refused = await Assert.ThrowsAsync<HostRefusedException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false));

        // The same refusal as this profile's host's, so the update backs off (#6493) rather than failing.
        Assert.Equal(HostStopRequest.DeliveryBusy, refused.Message);
        Assert.False(applied);
        Assert.Single(other.Sent(HostOps.Stop));
        Assert.Contains(4343, processes.Alive);
        Assert.Empty(processes.Killed);
        Assert.Equal(["serve --profile test"], processes.Started.Select(s => string.Join(' ', s.Args)));
        Assert.False(File.Exists(Path.Combine(manager.Layout.ProfileFolder, "host.update.json")));
    }

    // #9044: another profile's host refusing for sessions in a turn names them, as this profile's own refusal does.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_participant_refusing_for_sessions_in_a_turn_names_them()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        other.On(HostOps.Stop, _ => throw new SessionsInTurnException(HostStopRequest.TurnsBusy(2, HostStopRequest.PersonTurnWait), ["s1", "s2"]));
        processes.OnStart = () => host.Start();
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));

        var refused = await Assert.ThrowsAsync<HostRefusedException>(() => m.StopAndApplyAsync(() => { }, () => { }, waitForFiles: false));

        Assert.Equal(["s1", "s2"], refused.InTurn);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_participant_unreachable_at_the_hand_over_but_still_running_keeps_the_update_back()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        var gone = false;
        other.On(HostOps.ProbeHold, _ => { Volatile.Write(ref gone, host.Sent(HostOps.Stop).Count > 0); return new ProbeHoldResult(false, null); });
        processes.OnStart = () => host.Start();
        var m = SharedInstall((_, ct) => Volatile.Read(ref gone)
            ? throw new IOException("its pipe hung")
            : LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));
        var applied = false;

        var busy = await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false));

        Assert.Contains("pid 4343", busy.Message, StringComparison.Ordinal);
        Assert.False(applied);
        Assert.Empty(other.Sent(HostOps.Stop));
        Assert.Equal(["serve --profile test"], processes.Started.Select(s => string.Join(' ', s.Args)));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_participant_stopped_for_an_update_that_then_fails_is_started_again_at_once()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        processes.OnStart = () => (processes.Started[^1].Args[^1] == "other" ? other : host).Start();
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));

        await Assert.ThrowsAsync<InvalidOperationException>(() => m.StopAndApplyAsync(() => { }, () => throw new InvalidOperationException("apply failed"), waitForFiles: false));

        Assert.Single(other.Sent(HostOps.Stop));
        Assert.Equal(["serve --profile other", "serve --profile test"], processes.Started.Select(s => string.Join(' ', s.Args)));
        Assert.False(File.Exists(Path.Combine(manager.Layout.ProfileFolder, "host.update.json")));
    }

    [Theory]
    [InlineData("another-account")]
    [InlineData("signed-out")]
    [InlineData("unreachable")]
    [Trait("Category", "Network")]
    public async Task A_host_of_another_account_or_unproved_is_never_held_stopped_or_updated(string kind)
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, kind == "another-account" ? new HostAccount("someone", "2") : null);
        var m = SharedInstall((_, ct) => kind == "unreachable"
            ? throw new IOException("refused at another elevation")
            : LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct));

        await m.ProveParticipantsAsync();
        Assert.Equal([4242], m.Participants.Keys);
        Assert.NotNull(PackageProcesses.Others(app, "test", 10, null, HiddenHosts, m.Participants));
        var applied = false;
        await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false));

        Assert.False(applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(other.Sent(HostOps.ProbeHold));
        Assert.Empty(other.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }

    // #7004: another same-account profile's app, as the update sees it.
    sealed class FakeApps : IProfileApps
    {
        public readonly HashSet<string?> Open = [];
        public string? Refuse;
        public readonly List<string> Asked = [], Started = [];
        IReadOnlyList<string?> IProfileApps.Open() => [.. Open];
        public Task<string?> QuitForUpdateAsync(string profile, string profileFolder, CancellationToken ct)
        {
            Asked.Add(profile);
            if (Refuse is { } why) { return Task.FromResult<string?>(why); }
            Open.Remove(profile);
            return Task.FromResult<string?>(null);
        }
        public void Start(string profile) { Started.Add(profile); Open.Add(profile); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Another_same_account_profiles_app_quits_for_the_update_and_the_next_start_restores_it()
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        var apps = new FakeApps();
        apps.Open.Add("other");
        Task<LocalChannel> Other(string _, CancellationToken ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        var applied = false;

        await SharedInstall(Other, apps).StopAndApplyAsync(() => { }, () => applied = true, waitForFiles: false);

        Assert.True(applied);
        Assert.Equal(["other"], apps.Asked);
        Assert.Contains("\"Apps\":\"other\"", File.ReadAllText(Path.Combine(manager.Layout.ProfileFolder, "host.update.json")));
        processes.OnStart = () => (processes.Started[^1].Args[^1] == "other" ? other : host).Start();
        await SharedInstall(Other, apps).StartAsync();
        Assert.Equal(["other"], apps.Started);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_app_that_will_not_close_keeps_the_update_back_and_one_quit_for_a_failed_update_comes_back_at_once(bool quits)
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        processes.OnStart = () => host.Start();
        var apps = new FakeApps { Refuse = quits ? null : "a reply or an answer is being written in it" };
        apps.Open.Add("other");
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct), apps);

        if (quits)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => m.StopAndApplyAsync(() => { }, () => throw new InvalidOperationException("apply failed"), waitForFiles: false));
            Assert.Equal(["other"], apps.Started);
        }
        else
        {
            var busy = await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => { }, waitForFiles: false));
            Assert.Equal("profile other's app was not closed for the update because a reply or an answer is being written in it, so nothing was installed", busy.Message);
            Assert.Empty(other.Sent(HostOps.Stop));
            Assert.Empty(apps.Started);
            Assert.Contains("other", apps.Open);
        }
        Assert.False(File.Exists(Path.Combine(manager.Layout.ProfileFolder, "host.update.json")));
    }

    [Theory]
    [InlineData("else")]
    [InlineData(null)]
    [Trait("Category", "Network")]
    public async Task An_app_the_update_cannot_ask_to_close_keeps_it_back(string? open)
    {
        await using var other = new FakeHost();
        TwoProfileHosts(other, new HostAccount("octo", "1"));
        processes.OnStart = () => host.Start();
        var apps = new FakeApps();
        apps.Open.Add(open);
        var m = SharedInstall((_, ct) => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct), apps);

        var busy = await Assert.ThrowsAsync<HostBusyException>(() => m.StopAndApplyAsync(() => { }, () => { }, waitForFiles: false));

        Assert.StartsWith(open is null ? "an app that this update cannot ask" : "profile else's app that this update cannot ask", busy.Message, StringComparison.Ordinal);
        Assert.Empty(apps.Asked);
        Assert.Empty(other.Sent(HostOps.Stop));
    }
}