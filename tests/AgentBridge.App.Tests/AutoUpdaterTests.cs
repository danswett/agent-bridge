using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using AgentBridge.App;
using AgentBridge.App.Core;
using AgentBridge.Host;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Updates in the background, installed only when a person asks (#516), over a host on a real
// pipe: a release downloaded waits for Restart to update however long the host stays idle; an
// Install pressed on another device goes at once over running turns and waiting questions;
// and what an install never does (stop another profile's host,
// apply what it did not download, leave the host down). A read-only host beside agent-ha-bridge
// updates like any other. Velopack and Task Scheduler are fakes.
public sealed partial class AutoUpdaterTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    readonly Updater updater = new();
    readonly FakeTasks tasks = new();
    readonly FakeProcesses processes = new();
    readonly InstallationReleaseClock time = new(Make.T0);
    // The host manager's start and stop timeouts, on a clock that never moves: they wait for the
    // fake host however slow the runner, as HostManagerTests' held stop does (#425). On the wall
    // clock a stall like #909's 7.4 s ran a 2 s stop or 5 s start out with the host on its way.
    // A host that never comes ends at --blame-hang; a test that needs a wait to run out (a usage
    // probe's, #238) advances this clock itself.
    readonly FakeTimeProvider held = new(Make.T0);
    readonly List<string> log = [];
    // The connection's own log, said when a wait for it runs out (#8319).
    readonly System.Collections.Concurrent.ConcurrentQueue<string> linkLog = new();
    readonly string app = Path.Combine(Path.GetTempPath(), "abu-" + Guid.NewGuid().ToString("N")[..8]);
    // The app's folder when it is a slot of an installation built under `app`.
    string? appFolder;
    // An update window open all day (#4468): these tests are of what happens inside it, at Make.T0 (21:00 Pacific, outside
    // the default 02:00-05:00). The window's own tests set the default back (DefaultWindow).
    // Restart to update, chosen: these tests follow what a person's press does; each test of Install between turns sets it.
    // Restart to update set after #8409's migration (by other means), so a restart's Load keeps it.
    AppPreferences prefs = new() { InstallWindowStart = "00:00", InstallWindowEnd = "00:00", WhenUpdateReady = UpdateWhenReady.RestartToUpdate, UpdateWhenMigrated = true };
    Action<AppPreferences>? saved;
    HostConnection connection = null!;
    HostManager manager = null!;
    AutoUpdater auto = null!;
    string? others;
    int? othersAskedFor;
    Func<string?>? othersProbe;
    // How the app's link reaches the host, when a test makes it hang.
    Func<CancellationToken, Task<LocalChannel>>? linkConnect;
    // The UI the link posts to (its state among what it posts), when a test holds it back.
    IUiDispatcher? linkUi;
    Func<CancellationToken, Task<LocalChannel>>? managerConnect;
    // The app's updater as Settings shares it, when a test plays Settings too.
    ObservedUpdater? shared;
    // The app's UI thread, when a test watches what the updater posts there.
    IUiDispatcher? updaterUi;
    // What the installation's blockers are, when a test makes a file there held (the preflight).
    Func<string?>? preflight;
    // What the updater reads of the window as an install begins (#1167): open, or hidden in the tray.
    bool windowOpen;
    // The release of the host files installed beside the app (current\), when a test says (#2869).
    string? hostFiles;
    // The app's diagnostics journal (#737), when a test reads what the updater recorded.
    AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal? journal;
    AgentBridge.Host.Core.Diagnostics.IDiagnosticsJournal? stalledJournal;
    sealed class Updater : IUpdater
    {
        public int Checks;
        public int Downloads;
        public bool Applied;
        public Action? OnApply;
        public string? Found = "0.2.0";
        public string? Ready { get; set; }
        public Exception? ApplyFails;
        public Exception? DownloadFails;
        public PackageDigest? PendingDigest { get; set; }
        public Exception? CheckFails;
        // Held until released, as a check that takes its time.
        public TaskCompletionSource? CheckGate;
        // What the check asks first, as Velopack asks its source for the release list.
        public Func<Task>? Asks;
        // As VelopackUpdater's first check after a start that found a package an earlier run
        // downloaded: the check's own release (the same version) replaces it, not ready until
        // downloaded, whatever version it is.
        public bool CheckDropsReady;
        // The feed and pre-release choice, as VelopackUpdater names them; a download's start.
        public string Source { get; set; } = "";
        public Action? OnDownload;
        public bool ReportsDownloadFacts { get; set; }
        public bool KeepsHostRunning { get; set; }
        public Action<Action<int>, Action<long, long?>>? DownloadWithBytes;
        public TaskCompletionSource? DownloadGate;
        // As Velopack's: a download completes the release it began with, whatever a check finds while it runs.
        public bool DownloadsWhatItBeganWith;
        public string? InstalledVersion { get; set; } = "0.1.0";
        public HaltPolicySnapshot? HaltPolicy { get; set; }
        public DateTimeOffset? DiscoveredAt { get; set; }
        public string? CheckSource { get; set; }
        public int? GitHubRemaining { get; set; }
        public string? SkippedPrerelease { get; set; }
        public DateTimeOffset? GitHubQuotaAt { get; set; }
        public string? PendingNotes => Found is null ? null : $"What {Found} changes";
        public int Probes;
        public Func<ReleaseProbe?>? Probe;
        public Task<ReleaseProbe?> ProbeAsync() { Probes++; return Task.FromResult(Probe?.Invoke()); }
        public async Task<string?> CheckAsync()
        {
            Checks++;
            if (CheckGate is { } gate) { await gate.Task; }
            if (Asks is { } ask) { await ask(); }
            if (CheckFails is { } e) { throw e; }
            if (CheckDropsReady) { Ready = null; }
            return Found;
        }
        public Task DownloadAsync(Action<int> progress) => DownloadAsync(progress, (_, _) => { });
        public async Task DownloadAsync(Action<int> progress, Action<long, long?> bytes)
        {
            Downloads++;
            var began = Found;
            OnDownload?.Invoke();
            DownloadWithBytes?.Invoke(progress, bytes);
            if (DownloadGate is { } gate) { await gate.Task; }
            if (DownloadFails is { } e) { throw e; }
            progress(100);
            Ready = DownloadsWhatItBeganWith ? began : Found;
        }
        public string? AppliedVersion;
        // As VelopackUpdater: only the release named, while it is the one ready.
        // The mode the install was prepared in, as AutoUpdater passes it (D3c); null when not passed.
        public bool? ApplyKeep;
        public void ApplyAndRestart(string version, Action? handedOver, bool keepsHostRunning) { ApplyKeep = keepsHostRunning; if (keepsHostRunning != KeepsHostRunning) { throw new InvalidOperationException("mode changed"); } ApplyAndRestart(version, handedOver); }
        public void ApplyAndRestart(string version, Action? handedOver = null)
        {
            OnApply?.Invoke();
            if (ApplyFails is { } e) { throw e; }
            if (Ready != version) { throw new InvalidOperationException($"{version} is no longer the update downloaded"); }
            (Applied, AppliedVersion) = (true, version);
            handedOver?.Invoke();
        }
    }

    sealed class Toasts : IToastSink
    {
        public List<ToastNotice> Shown { get; } = [];
        public List<string> Withdrawn { get; } = [];
        public void Show(ToastNotice notice) => Shown.Add(notice);
        public void Withdraw(string tag) => Withdrawn.Add(tag);
    }

    public Task InitializeAsync()
    {
        Directory.CreateDirectory(app);
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-host.exe" : "agent-bridge-host"), "");
        File.WriteAllText(Path.Combine(app, OperatingSystem.IsWindows() ? "agent-bridge-hostw.exe" : "agent-bridge-hostw"), "");
        host.StopsWhenAsked();
        return Task.CompletedTask;
    }

    // #2869 G2 (owner: banner only): the app and the host on different releases is said, never acted on. With no
    // release downloaded, nothing installs and the host is never stopped, in either mode, however long it waits.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_host_on_another_release_than_the_app_installs_nothing_in_either_mode(bool betweenTurns)
    {
        if (betweenTurns) { InstallBetweenTurns(); }
        updater.InstalledVersion = "0.1.7684";
        updater.Found = null;
        await StartAsync(FakeHost.StatusOf() with { Version = "0.1.7522" });

        for (var i = 0; i < 6; i++)
        {
            await auto.TickAsync();
            time.Advance(AutoUpdater.WaitAtMost);
        }

        // An install stops the host before it applies, so the Stop assertion is the one that would fail first;
        // Applied alone could not (it is only set after the stop), and is here for what it says.
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal(("0.1.7684", "0.1.7522"), auto.Versions);
    }

    // The host as it is when the app starts: its status and sessions, then connected.
    // #2869 (owner, "Yes, at a quiet moment"): the app newer than its OWN host, whose files for the app's release are
    // already installed beside it (the old host outlived an update), restarts that host onto them once quiet. Not an
    // install: no release, no Stop, and Restart to update is unchanged. The host restart is the host's own (exit 75, the
    // launcher starts the replacement).
    const string AppRelease = "0.1.7845", OldHost = "0.1.7684";

    async Task StartOldHostAsync(bool betweenTurns = false, string? files = AppRelease, string? hostRelease = OldHost, params Session[] sessions)
    {
        if (betweenTurns) { InstallBetweenTurns(); }
        updater.InstalledVersion = AppRelease;
        updater.Found = null;
        hostFiles = files;
        host.On(HostOps.Restart, _ => new { });
        await StartAsync(FakeHost.StatusOf() with { Version = hostRelease! }, sessions);
    }

    async Task QuietTicksAsync(int times = 2)
    {
        for (var i = 0; i < times; i++)
        {
            await auto.TickAsync();
            time.Advance(AutoUpdater.SettleFor);
        }
    }

    // A tick with the host down: the app starts it (#7795), and the fake launcher's host never
    // answers, so that start is run out on the manager's held clock.
    async Task DownTickAsync()
    {
        var tick = auto.TickAsync();
        await Wait.UntilAsync(() => { if (!tick.IsCompleted) { held.Advance(manager.StartTimeout); } return tick.IsCompleted; }, "the tick");
        await tick;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_app_newer_than_its_host_restarts_the_host_onto_its_installed_files_once_quiet_in_either_mode(bool betweenTurns)
    {
        await StartOldHostAsync(betweenTurns);

        await QuietTicksAsync();

        Assert.Single(host.Sent(HostOps.Restart));
        // Not an install: nothing applied, no Stop, no release.
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Null(auto.Pending);
        Assert.Contains(log, l => l.Contains("restarting the host onto", StringComparison.Ordinal));
    }

    // #3002: an install is refused while another host runs from the installation, and that probe takes the host
    // that is still exiting for another profile's. The restart here is the host's own (host.restart), over its own
    // pipe, and touches no other profile: it never asks that probe, so an old host still exiting (or any other
    // host from the same installation) does not stop it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_restart_is_not_blocked_by_another_host_from_the_same_installation_such_as_its_own_exiting_one()
    {
        await StartOldHostAsync();
        othersProbe = () => "another bridge host (pid 4242) runs from this installation";

        await QuietTicksAsync();

        Assert.Single(host.Sent(HostOps.Restart));
        // The install path's gate was never consulted.
        Assert.Null(othersAskedFor);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task It_is_asked_at_most_once_for_a_version_though_the_host_still_reports_the_old_one()
    {
        await StartOldHostAsync();
        await QuietTicksAsync();

        for (var i = 0; i < 12; i++) { await QuietTicksAsync(1); time.Advance(TimeSpan.FromMinutes(1)); }

        Assert.Single(host.Sent(HostOps.Restart));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task It_waits_for_a_quiet_moment_a_turn_running_or_a_question_waiting_is_not_one()
    {
        await StartOldHostAsync(false, AppRelease, OldHost, Make.Session("s1", SessionStatus.Working), Make.Session("s2", SessionStatus.Waiting));

        await QuietTicksAsync(4);
        Assert.Empty(host.Sent(HostOps.Restart));

        await GoIdleAsync("s1");
        await GoIdleAsync("s2");
        await QuietTicksAsync();

        Assert.Single(host.Sent(HostOps.Restart));
    }

    // A question or an approval waiting is not a quiet moment whatever its session's status says: the host carries it,
    // and a restart would take it from the devices it is waiting on (the owner's "quiet", not only "no turn running").
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_question_or_an_approval_waiting_is_not_a_quiet_moment_even_with_no_turn_running()
    {
        await StartOldHostAsync(false, AppRelease, OldHost, Make.Session("s1") with { Status = SessionStatus.Idle, Question = Make.Approval() });

        await QuietTicksAsync(4);
        Assert.Empty(host.Sent(HostOps.Restart));

        await GoIdleAsync("s1");
        // The session was idle already: wait for its question to be gone from what the app reads.
        await Wait.UntilAsync(() => connection.Sessions.Get("s1")?.Question is null, "the question answered");
        await QuietTicksAsync();

        Assert.Single(host.Sent(HostOps.Restart));
    }

    [Theory]
    [InlineData("0.1.7684", "0.1.7684", "the files installed are the host's own old ones: there is nothing newer to run")]
    [InlineData(null, "0.1.7684", "the version of the files can't be read")]
    [InlineData("0.1.7845", "0.1.7845", "the host already runs the app's release")]
    [InlineData("0.1.7845", "0.1.7900", "the host is newer than the app: it is the app that is behind")]
    [InlineData("0.1.7845", "0.0.0", "the host's release is not known")]
    [InlineData("0.1.7845-dev", "0.1.7684", "a prerelease is not a release it can order")]
    [Trait("Category", "Network")]
    public async Task Nothing_restarts_unless_the_host_is_older_and_the_apps_files_are_installed(string? files, string hostRelease, string because)
    {
        await StartOldHostAsync(false, files, hostRelease);

        await QuietTicksAsync(4);

        Assert.True(host.Sent(HostOps.Restart).Count == 0, because);
    }

    // The files must be the APP's own release, not merely newer than the host: files newer than the app are a
    // release nothing here has chosen to run (it may be a halted one), so the host is not restarted onto them.
    [Theory]
    [InlineData("0.1.7900", false)]
    [InlineData("0.1.7900", true)]
    [Trait("Category", "Network")]
    public async Task The_host_is_not_restarted_onto_files_newer_than_the_app_halted_or_not(string files, bool halted)
    {
        await StartOldHostAsync(false, files);
        if (halted) { updater.HaltPolicy = new HaltPolicySnapshot(new VerifiedHaltPolicy(1, "body", [files]), time.GetUtcNow(), Fresh: true); }

        await QuietTicksAsync(4);

        Assert.Empty(host.Sent(HostOps.Restart));
    }

    // Settings' own install (it downloaded the release itself) goes through the host manager and holds no lock of the
    // tick's: while it is under way, with the host still up for a usage probe to finish, no restart is sent over it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task No_restart_is_sent_while_an_update_is_under_way_through_the_host_manager()
    {
        await StartOldHostAsync();
        var probing = true;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(probing, probing ? "a usage probe is finishing" : null));
        var update = Task.Run(() => manager.StopAndApplyAsync(() => { }, () => { }, null, waitForFiles: false));
        await Wait.UntilAsync(() => manager.UpdateUnderWay, "the update under way");
        Assert.Equal(LinkState.Connected, connection.State);

        await QuietTicksAsync(4);
        Assert.Empty(host.Sent(HostOps.Restart));

        probing = false;
        await update;
    }

    // #8992: the minute tick is the updater's own clock (a TimeProvider timer posted to the UI), not a XAML DispatcherTimer, which
    // stopped for hours after a layout cycle the app survived. Each minute ticks, a due check runs, and once stopped nothing more does.
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_minute_tick_is_the_updaters_own_clock_and_stops_when_asked()
    {
        await StartOldHostAsync();
        await QuietTicksAsync(1);
        var checks = updater.Checks;
        auto.StartClock();
        auto.StartClock();
        time.Advance(AutoUpdater.CheckEvery);
        await Wait.UntilAsync(() => updater.Checks > checks, "the clock's tick to check");

        auto.StopClock();
        await Task.Delay(200);
        checks = updater.Checks;
        time.Advance(AutoUpdater.CheckEvery + AutoUpdater.TickEvery);
        await Task.Delay(200);
        Assert.Equal(checks, updater.Checks);
    }

    // Copilot on b8af3b3c: disposing the timer does not retract a tick already posted to a busy UI thread, so Quit's
    // StopClock must also void that tick, or it runs a check while Quit tears the app down.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_minute_tick_posted_before_StopClock_does_nothing_when_it_runs()
    {
        var posted = new List<Action>();
        updaterUi = new Recording(posted);
        await StartOldHostAsync();
        await auto.TickAsync();
        var checks = updater.Checks;
        auto.StartClock();
        time.Advance(AutoUpdater.CheckEvery);
        Assert.NotEmpty(posted);

        auto.StopClock();
        foreach (var tick in posted.ToArray()) { tick(); }
        await Task.Delay(200);
        Assert.Equal(checks, updater.Checks);
    }

    // The same for the settle timer's tick: one posted before Quit stops the clock installs nothing.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_settled_gaps_tick_posted_before_StopClock_installs_nothing()
    {
        InstallBetweenTurns();
        var posted = new List<Action>();
        updaterUi = new Recording(posted);
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        var tick = Assert.Single(posted);

        auto.StopClock();
        tick();
        // The install of the control (no StopClock) lands well inside this.
        await Task.Delay(3000);
        Assert.False(updater.Applied);
    }

    // A press of Restart to update claims the install while the tick is still looking: the tick's host restart, which
    // follows its look, does not go ahead over that claim (and goes ahead once the claim is gone).
    [Fact]
    [Trait("Category", "Network")]
    public async Task No_restart_is_sent_while_a_press_of_Restart_to_update_holds_the_install_claim()
    {
        await StartOldHostAsync();
        await QuietTicksAsync(1);
        // The next look is a check that takes its time, with the tick holding its lock.
        updater.CheckGate = new TaskCompletionSource();
        time.Advance(AutoUpdater.CheckEvery);
        var tick = auto.TickAsync();
        await Wait.UntilAsync(() => updater.Checks > 1, "the check under way");
        // The press claims the install, then waits for the tick's lock.
        var press = auto.RestartToUpdateAsync();
        updater.CheckGate.SetResult();
        await tick;

        Assert.Empty(host.Sent(HostOps.Restart));
        await press;
        await QuietTicksAsync();
        Assert.Single(host.Sent(HostOps.Restart));
    }

    // Not connected: nothing is asked of a host that cannot answer, and nothing is counted against it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task No_restart_is_asked_while_the_host_is_not_connected_and_none_is_counted_as_failed()
    {
        await StartOldHostAsync();
        await QuietTicksAsync(1);
        await host.DisposeAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone");

        // The app starts a host it finds down (#7795); the fake launcher's never answers, so that start runs out.
        await DownTickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await QuietTicksAsync(3);

        Assert.Single(processes.Started);
        Assert.Empty(host.Sent(HostOps.Restart));
        Assert.DoesNotContain(log, l => l.Contains("did not restart", StringComparison.Ordinal) || l.Contains("restarting the host onto", StringComparison.Ordinal));
    }
    // The quiet is the existing settle rule: idle for SettleFor without a break, not a moment sooner.
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_restart_waits_for_the_settle_time_to_the_second()
    {
        await StartOldHostAsync();

        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor - TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Empty(host.Sent(HostOps.Restart));

        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Single(host.Sent(HostOps.Restart));
        Assert.Equal(TimeSpan.FromSeconds(5), AutoUpdater.SettleFor);
    }

    // "Download updates automatically" off is the person's word that nothing happens unasked: the host is left as it is
    // (the banner still says the skew).
    [Fact]
    [Trait("Category", "Network")]
    public async Task With_automatic_updates_turned_off_the_host_is_not_restarted()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartOldHostAsync();

        await QuietTicksAsync(6);

        Assert.Empty(host.Sent(HostOps.Restart));
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_waiting_to_install_takes_the_install_path_not_this()
    {
        await StartOldHostAsync();
        updater.Found = "0.1.7900";

        await QuietTicksAsync(4);

        Assert.Equal("0.1.7900", auto.Pending);
        Assert.Empty(host.Sent(HostOps.Restart));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task The_halt_policy_holds_it_a_halted_release_and_a_policy_that_is_stale(bool halted)
    {
        await StartOldHostAsync();
        updater.HaltPolicy = halted
            ? new HaltPolicySnapshot(new VerifiedHaltPolicy(1, "body", [AppRelease]), time.GetUtcNow(), Fresh: true)
            : new HaltPolicySnapshot(new VerifiedHaltPolicy(1, "body", []), time.GetUtcNow().AddDays(-3), Fresh: false);

        await QuietTicksAsync(4);

        Assert.Empty(host.Sent(HostOps.Restart));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_restart_that_fails_is_not_tried_again_until_its_backoff_has_passed()
    {
        await StartOldHostAsync();
        host.On(HostOps.Restart, _ => throw new InvalidOperationException("the host could not restart"));

        await QuietTicksAsync();
        Assert.Single(host.Sent(HostOps.Restart));

        // However often it is looked at meanwhile, not before the backoff ends.
        for (var i = 0; i < 6; i++) { await QuietTicksAsync(1); }
        Assert.Single(host.Sent(HostOps.Restart));

        time.Advance(UpdateBackoff.Cap);
        await QuietTicksAsync();
        Assert.Equal(2, host.Sent(HostOps.Restart).Count);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_restart_that_keeps_failing_is_tried_three_times_for_a_release_and_then_left_to_the_person()
    {
        await StartOldHostAsync();
        host.On(HostOps.Restart, _ => throw new InvalidOperationException("the host could not restart"));

        // Each backoff passes in full, many times over: still only three.
        for (var i = 0; i < 10; i++)
        {
            await QuietTicksAsync();
            time.Advance(UpdateBackoff.Cap);
        }

        Assert.Equal(AutoUpdater.HealAttemptsMax, host.Sent(HostOps.Restart).Count);
        Assert.Equal(3, AutoUpdater.HealAttemptsMax);
        Assert.Single(log, l => l.Contains("giving up for this release", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_restart_the_host_answers_but_that_leaves_it_old_is_not_asked_again_for_that_release()
    {
        await StartOldHostAsync();
        await QuietTicksAsync();
        Assert.Single(host.Sent(HostOps.Restart));

        // The host never reports the new release: said once, and not asked again, however long it goes on.
        for (var i = 0; i < 180; i++) { time.Advance(TimeSpan.FromMinutes(1)); await QuietTicksAsync(1); }

        Assert.Single(host.Sent(HostOps.Restart));
        Assert.Single(log, l => l.Contains("not restarting it again for this release", StringComparison.Ordinal));
    }

    // #7819: with slots on, the move onto the installed slot is the slot install's own: the host stopped by the marker and
    // started again through the stable entry, never host.restart (which a legacy launcher answers from its own folder), with
    // automatic updates off and outside the update window. Slots off, those still hold it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task With_slots_on_the_host_is_switched_by_stop_and_start_whatever_the_automatic_setting_or_window(bool slots)
    {
        DefaultWindow();
        prefs = prefs with { AutoUpdate = false };
        updater.KeepsHostRunning = slots;
        await StartOldHostAsync();
        processes.OnStart = () => host.Start();

        await QuietTicksAsync();
        await Wait.UntilAsync(() => !slots || processes.Started.Count == 1, "the host started again", TimeSpan.FromSeconds(30));

        Assert.Empty(host.Sent(HostOps.Restart));
        Assert.Equal(slots ? 1 : 0, host.Sent(HostOps.Stop).Count);
        Assert.Equal(slots ? 1 : 0, processes.Started.Count);
        Assert.False(updater.Applied);
        Assert.True(time.GetUtcNow() < WindowOpens);
    }

    // A slot switch whose stop went through but whose start failed is not left with the host down: the start is tried
    // again after the backoff, though no host is connected for the heal to look at; a stop since (a person's) ends that.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_slot_switch_whose_start_failed_starts_the_host_again_later_unless_stopped_since(bool stoppedSince)
    {
        updater.KeepsHostRunning = true;
        await StartOldHostAsync();
        processes.OnStart = () => throw new InvalidOperationException("the launch failed");
        // As on a starved runner (#8229): the stopped host is still going after the failed start, and the manager's looks
        // at it timed out until then, so a look after the failure finds it answering. The start is owed all the same.
        var going = new TaskCompletionSource();
        host.HoldStop = going;
        managerConnect = ct => host.Sent(HostOps.Stop).Count == 1 && processes.Started.Count == 0
            ? Task.FromException<LocalChannel>(new TimeoutException("the look timed out"))
            : LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);

        await QuietTicksAsync();
        // The heal may still be running on a settle tick when the ticks return: wait for its failed start to be handled.
        await Wait.UntilAsync(() => log.Any(l => l.Contains("did not restart onto", StringComparison.Ordinal)), "the failed start handled", TimeSpan.FromSeconds(30));
        Assert.Single(processes.Started);
        Assert.Single(host.Sent(HostOps.Stop));
        going.SetResult();
        await host.GoneAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the stopped host seen gone", TimeSpan.FromSeconds(30));

        processes.OnStart = () => host.Start();
        if (stoppedSince) { await manager.StopAsync(); }
        time.Advance(UpdateBackoff.Cap);
        await QuietTicksAsync();
        if (stoppedSince)
        {
            await QuietTicksAsync(3);
            Assert.Single(processes.Started);
            return;
        }
        await Wait.UntilAsync(() => log.Any(l => l.Contains("is started again", StringComparison.Ordinal)), "the start tried again", TimeSpan.FromSeconds(30));

        Assert.Equal(2, processes.Started.Count);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(host.Sent(HostOps.Restart));
    }

    // #8338 (Dec 17): what a host cut before #8339 is to the app of a new slot. It answers hello as it would any local
    // caller, with no host capability (LocalApi's hello at v0.1.15178), so the link connects and reads sessions but holds
    // no host status; and it refuses what only its app may ask with CallerGuard's words: in a stop, the usage-probe hold
    // first (before any marker or host.stop), or host.stop itself when a test says so. The installation is one with slots on, the app
    // in its active slot, the host in current, and its sign-in task the root launcher's.
    const string CallerRefusal = "refused: this connection is from AgentBridge.exe (pid 59084), which is not the Slipgates app beside this host; "
        + "only the Slipgates app beside this host may stop, restart, sign in, change settings or read the relay account";

    bool markedAtEnd;

    async Task RefusingOldHostAsync(string hostRelease = OldHost, bool refusesHold = true, string refusal = CallerRefusal, params Session[] sessions)
    {
        var root = Path.Combine(app, "install");
        var slot = Path.Combine(root, "slots", AppRelease + "-" + new string('a', 64));
        foreach (var folder in new[] { Path.Combine(root, "current"), slot })
        {
            Directory.CreateDirectory(folder);
            foreach (var file in new[] { "AgentBridge.exe", "agent-bridge-host.exe", "agent-bridge-hostw.exe" }) { File.WriteAllText(Path.Combine(folder, file), ""); }
        }
        foreach (var file in new[] { "Update.exe", "AgentBridge.exe", "agent-bridge-hostw.exe" }) { File.WriteAllText(Path.Combine(root, file), ""); }
        Assert.Null(SlotActivation.Set(root, true, () => null));
        File.WriteAllText(Path.Combine(root, "active-slot.json"), "{\"Current\":{\"Slot\":{\"RelativePath\":\"slots/" + Path.GetFileName(slot) + "\"}},\"Previous\":null,\"Generation\":1}");
        appFolder = slot;
        updater.KeepsHostRunning = true;
        host.Capabilities.Remove(HostOps.Capability);
        await StartOldHostAsync(hostRelease: hostRelease, sessions: sessions);
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(refusal));
        if (refusesHold) { host.On(HostOps.ProbeHold, _ => throw new InvalidOperationException(refusal)); }
        var old = host.Status.ProcessId;
        manager.AppImage = () => Path.Combine(slot, "AgentBridge.exe");
        manager.ImageOf = pid => Path.Combine(pid == old ? Path.Combine(root, "current") : slot, "agent-bridge-host.exe");
        manager.FileRelease = path => path.StartsWith(slot, StringComparison.Ordinal) ? AppRelease : hostRelease;
        manager.Keepers = () => [7001, 7002];
        manager.SetStartAtSignIn(true);
        processes.Alive.Add(old);
        tasks.OnStop = () =>
        {
            markedAtEnd = File.Exists(Path.Combine(host.Folder, "test", HostLauncherContract.StopMarker));
            processes.Alive.Remove(old);
            Task.Run(() => host.StopAsync()).GetAwaiter().GetResult();
        };
        tasks.OnRun = () =>
        {
            host.Capabilities.Add(HostOps.Capability);
            host.Status = FakeHost.StatusOf() with { Version = AppRelease, ProcessId = old + 1 };
            host.Start();
        };
        Assert.Equal(LinkState.Connected, connection.State);
        Assert.Null(connection.Status);
    }

    // The link is connected and the heal had nothing to go on (no status): now the manager reads the older host's release,
    // its refused stop is handed over through its sign-in task once its sessions are quiet, and the link comes back on the
    // new host. A session mid-turn holds it, and so does a list that is not whole (a turn may be under way unseen), but
    // neither past HandoverQuietWithin. The hold is what it refuses: host.stop is never sent, and no stop marker is left.
    [Theory]
    [InlineData("quiet")]
    [InlineData("busy")]
    [InlineData("unread")]
    [Trait("Category", "Network")]
    public async Task An_older_host_that_refuses_the_new_slots_app_is_moved_through_its_sign_in_task_once_quiet_or_at_the_bound(string sessions)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        journal = new AgentBridge.Host.Core.Diagnostics.DiagnosticsJournal(time);
        if (sessions == "unread") { host.HoldSynced = new TaskCompletionSource(); }
        await RefusingOldHostAsync(sessions: sessions == "busy" ? [Make.Session("s1", SessionStatus.Working)] : []);

        await QuietTicksAsync(sessions == "quiet" ? 2 : 4);
        if (sessions != "quiet")
        {
            Assert.Empty(tasks.Ended);
            time.Advance(AutoUpdater.HandoverQuietWithin);
            await QuietTicksAsync();
        }
        await Wait.UntilAsync(() => log.Any(l => l.Contains($"the host was moved onto {AppRelease}", StringComparison.Ordinal)), "the handover", TimeSpan.FromSeconds(30));

        Assert.Equal([manager.TaskName], tasks.Ended);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.False(markedAtEnd);
        Assert.Empty(processes.Killed);
        Assert.Equal(sessions == "busy", log.Any(l => l.Contains("were not quiet for 10 min; moving it now", StringComparison.Ordinal)));
        Assert.Equal(sessions == "unread", log.Any(l => l.Contains("could not see the old host's sessions; moving it now", StringComparison.Ordinal)));
        Assert.Contains(((int?)AgentBridge.Host.Core.Diagnostics.UpdateStepCode.HostRestart, JournalOutcome.Ok, AppRelease, (string?)null), Steps());
        host.HoldSynced?.TrySetResult();
        await Wait.UntilAsync(() => connection.Status?.Version == AppRelease, "the link on the new host", TimeSpan.FromSeconds(30));
        for (var i = 0; i < 3; i++) { await QuietTicksAsync(); time.Advance(UpdateBackoff.Cap); }
        Assert.Equal([manager.TaskName], tasks.Ended);
        Assert.DoesNotContain(log, l => l.Contains("after it was restarted onto", StringComparison.Ordinal));
    }

    // A host as new as the app that answers the same way is never asked; and one the handover may not touch (its task is
    // not the root launcher's) is left running, with what to run said once.
    [Theory]
    [InlineData("0.1.9999", 0)]
    [InlineData(OldHost, 1)]
    [Trait("Category", "Network")]
    public async Task A_host_that_is_not_older_is_never_asked_and_a_handover_it_cannot_make_is_said_once(string hostRelease, int stops)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await RefusingOldHostAsync(hostRelease, refusesHold: false);
        tasks.Registered[manager.TaskName] = tasks.Registered[manager.TaskName].Replace("agent-bridge-hostw.exe", "other.exe");

        for (var i = 0; i < 6; i++) { await QuietTicksAsync(); time.Advance(UpdateBackoff.Cap); }

        Assert.Equal(stops, host.Sent(HostOps.Stop).Count);
        Assert.Empty(tasks.Ended);
        Assert.Equal(stops, log.Count(l => l.Contains("To move it by hand, run: schtasks /End", StringComparison.Ordinal)));
        Assert.DoesNotContain(log, l => l.Contains("after it was restarted onto", StringComparison.Ordinal));
    }

    // An attempt that did not move the host (its stop refused for a delivery, here) leaves no old start of the wait behind:
    // the next try waits for quiet again, to the bound, before it asks.
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_wait_for_quiet_starts_over_after_an_attempt_that_did_not_move_the_host()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await RefusingOldHostAsync(refusesHold: false, refusal: "refused: a delivery is under way", sessions: Make.Session("s1", SessionStatus.Working));

        await QuietTicksAsync(2);
        time.Advance(AutoUpdater.HandoverQuietWithin);
        await QuietTicksAsync(2);
        await Wait.UntilAsync(() => host.Sent(HostOps.Stop).Count == 1, "the first try", TimeSpan.FromSeconds(30));

        time.Advance(UpdateBackoff.Cap);
        await QuietTicksAsync(3);
        Assert.Single(host.Sent(HostOps.Stop));
        time.Advance(AutoUpdater.HandoverQuietWithin);
        await QuietTicksAsync(2);
        await Wait.UntilAsync(() => host.Sent(HostOps.Stop).Count == 2, "the second try, after its own wait", TimeSpan.FromSeconds(30));
        Assert.Empty(tasks.Ended);
    }

    // Its task ended and the host not starting: said as down, and its start is owed and tried again after the backoff.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_handover_that_leaves_the_host_down_says_so_and_starts_it_again_later()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await RefusingOldHostAsync();
        var run = tasks.OnRun!;
        var failing = true;
        tasks.OnRun = () => { if (failing) { throw new InvalidOperationException("Task Scheduler is busy"); } run(); };

        await QuietTicksAsync();
        await Wait.UntilAsync(() => log.Any(l => l.Contains("the host is NOT running", StringComparison.Ordinal)), "said down", TimeSpan.FromSeconds(30));
        Assert.Equal(HostManager.HandoverStarts, tasks.Ran.Count);

        failing = false;
        time.Advance(UpdateBackoff.Cap);
        await QuietTicksAsync();
        await Wait.UntilAsync(() => log.Any(l => l.Contains("is started again", StringComparison.Ordinal)), "the owed start", TimeSpan.FromSeconds(30));
        Assert.Single(tasks.Ended);
    }
    // The slot switch still waits for the quiet moment: a turn running holds it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task With_slots_on_a_running_turn_still_holds_the_switch()
    {
        updater.KeepsHostRunning = true;
        await StartOldHostAsync(sessions: Make.Session("s1", SessionStatus.Working));

        await QuietTicksAsync(4);
        // However long: the bound on the wait is for a host that refuses this app (#8338), not for one that takes it.
        time.Advance(AutoUpdater.HandoverQuietWithin + AutoUpdater.HandoverQuietWithin);
        await QuietTicksAsync(4);

        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(host.Sent(HostOps.Restart));
    }

    async Task StartAsync(HostStatus? status = null, params Session[] sessions)
    {
        host.Status = status ?? FakeHost.StatusOf();
        host.Sessions.AddRange(sessions);
        host.Start();
        connection = linkConnect is { } connect
            ? new HostConnection(connect, linkUi ?? new LockedDispatcher()) { RetryDelay = TimeSpan.FromMilliseconds(100) }
            : host.Connect(new LockedDispatcher(), start: false, log: l => linkLog.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} {l}"));
        connection.Start();
        manager = new HostManager(new InstallLayout(appFolder ?? app, host.Folder, "test"), tasks, processes,
            ct => managerConnect?.Invoke(ct) ?? LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(2),
            Poll = TimeSpan.FromMilliseconds(50),
            // No machine's real processes: the package is what a test says it is.
            PackageHosts = () => [],
            ProbeWait = TimeSpan.FromSeconds(3),
            ProbePoll = TimeSpan.FromMilliseconds(50),
            Elevated = () => false,
            Time = held,
        };
        auto = new AutoUpdater((IUpdater?)shared ?? updater, connection, manager, () => prefs, p => { prefs = p; saved?.Invoke(p); }, log.Add, pid => { othersAskedFor = pid; return othersProbe is { } probe ? probe() : others; }, time, updaterUi, _ => preflight?.Invoke())
        {
            WindowOpen = () => windowOpen,
            InstalledHostVersion = () => hostFiles,
            Journal = stalledJournal ?? journal,
        };
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && (connection.Status is not null || !host.Capabilities.Contains(HostOps.Capability))
            && connection.Sessions.All.Count == sessions.Length && (connection.Sessions.Complete || host.HoldSynced is not null), "the connection");
    }

    public async Task DisposeAsync()
    {
        if (connection is not null) { await connection.DisposeAsync(); }
        await host.DisposeAsync();
        Directory.Delete(app, recursive: true);
    }

    // Idle at one tick, and still at the next two minutes on.
    async Task TwoIdleTicksAsync()
    {
        await auto.TickAsync();
        time.Advance(TimeSpan.FromMinutes(2));
        await auto.TickAsync();
    }

    // An Install pressed on another device: since #516 the only thing that installs by itself,
    // at once (#6496).
    Task PressAsync() => auto.Ask(UpdateAskKind.Install, Press);

    async Task GoIdleAsync(string id)
    {
        await host.SendAsync(Events.SessionUpsert, Make.Session(id, SessionStatus.Idle));
        await Wait.UntilAsync(() => connection.Sessions.Get(id)?.Status == SessionStatus.Idle, "the session going idle");
    }

    async Task UpsertAndWaitAsync(Session session)
    {
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Seen(Session current)
        {
            if (current.Id == session.Id && current.Status == session.Status) { received.TrySetResult(); }
        }
        connection.Sessions.Upserted += Seen;
        try
        {
            await host.SendAsync(Events.SessionUpsert, session);
            await received.Task.WaitAsync(FakeHost.Patience);
        }
        finally { connection.Sessions.Upserted -= Seen; }
    }

    // #238's probe hold, carried into #719's tick: an install going ahead by itself, a device's
    // Install or Install between turns, waits while a usage probe on the host finishes, however
    // long (the backstop's six hours too), says so to the devices, and goes ahead once it is done.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_devices_Install_due_while_a_Codex_probe_finishes_on_the_host_waits_until_the_host_says_it_is_done()
    {
        await StartAsync();
        var finishing = true;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(finishing, finishing ? "Codex's app-server, started to read its allowance, is still answering or finishing" : null));

        await AskedAsync(UpdateAskKind.Install);
        await TwoIdleTicksAsync();
        // Said to the devices, not an idle timer or "installs at the next look".
        Assert.Equal("Codex's app-server, started to read its allowance, is still answering or finishing; it installs once that is done", auto.State.Waiting);
        // Six hours on, it still waits, and the reminder names the probe, not the sessions.
        time.Advance(AutoUpdater.WaitAtMost);
        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.True(host.Sent(HostOps.ProbeHold).Count >= 2);
        Assert.Single(log, l => l.Contains("waiting to install 0.2.0: Codex's app-server", StringComparison.Ordinal));
        Assert.StartsWith("Needs you: the update to 0.2.0 has waited since ", auto.State.Waiting);
        Assert.EndsWith("because Codex's app-server, started to read its allowance, is still answering or finishing", auto.State.Waiting);

        finishing = false;
        await auto.TickAsync();

        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    void OwnInstallationProbes()
    {
        manager = Manager(packageNow: () => host.Sent(HostOps.Stop).Count == 0 ? [4242] : []);
        InstallationProbeOwnership.Register(manager.Layout.DataRoot, app, manager.Layout.ProfileFolder, 4242, Make.T0);
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
    }

    [Theory]
    [InlineData("device")]
    [InlineData("between-turns")]
    [InlineData("now")]
    [Trait("Category", "Network")]
    public async Task A_verified_install_detaches_its_probe_wait_even_when_the_allowance_server_never_answers(string mode)
    {
        if (mode == "between-turns") { InstallBetweenTurns(); }
        await StartAsync();
        OwnInstallationProbes();
        var never = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.ProbeHold, _ => never.Task);
        Departs(Committed);

        var install = mode == "now" ? NowAsync() : mode == "device" ? PressAsync() : auto.TickAsync();
        try
        {
            await install.WaitAsync(FakeHost.Patience);
            if (mode == "between-turns") { time.Advance(AutoUpdater.SettleFor); }
            await auto.TickAsync().WaitAsync(FakeHost.Patience);
            await Wait.UntilAsync(() => updater.Applied, "the verified install without a probe answer", FakeHost.Patience);
            Assert.True(Assert.Single(host.Sent(HostOps.Stop)).GetProperty("abandonUsageProbes").GetBoolean());
            Assert.Empty(host.Sent(HostOps.ProbeHold));
            Assert.Empty(processes.Killed);
            Assert.Null(prefs.LastUpdate);
            Assert.Equal(mode == "between-turns" ? null : Press, prefs.UpdateRequest);
        }
        finally { never.TrySetResult(new ProbeHoldResult(true, "still answering")); }
    }

    [Theory]
    [InlineData("none", false)]
    [InlineData("missing", false)]
    [InlineData("stale", false)]
    [InlineData("mixed", false)]
    [InlineData("none", true)]
    [Trait("Category", "Network")]
    public async Task A_manual_restart_with_unverified_ownership_refuses_an_unreadable_probe_hold(string owner, bool disconnected)
    {
        var linkDown = false;
        if (disconnected)
        {
            linkConnect = ct => linkDown ? new TaskCompletionSource<LocalChannel>().Task.WaitAsync(ct)
                : LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        }
        await StartAsync();
        int[] package = owner switch { "none" => [], "mixed" => [4242, 4343], _ => [4242] };
        manager = Manager(package: package);
        if (owner is "stale" or "mixed")
        {
            InstallationProbeOwnership.Register(manager.Layout.DataRoot, app, manager.Layout.ProfileFolder, 4242,
                owner == "stale" ? Make.T0.AddSeconds(-1) : Make.T0);
        }
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        await auto.TickAsync();
        if (disconnected)
        {
            linkDown = true;
            connection.Reconnect();
            await Wait.UntilAsync(() => connection.State == LinkState.Connecting, "the disconnected app link");
        }
        host.On(HostOps.ProbeHold, _ => throw new IOException("quota-hold RPC pipe died before hold"));

        Assert.NotNull(await auto.RestartToUpdateAsync(_ => Task.FromResult(true)));
        Assert.False(updater.Applied);
        Assert.NotEmpty(host.Sent(HostOps.ProbeHold));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }

    // U9 (#6842): a slot install with too little disk is deferred, recorded as low-disk, without a failure's backoff.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_slot_install_without_disk_space_is_deferred_as_low_disk()
    {
        updater.KeepsHostRunning = true;
        await StartAsync();
        await auto.TickAsync();
        updater.ApplyFails = new LowDiskException("Not enough disk space to install the update (needs 1.2 GB, has 300 MB).");

        Assert.Contains("Not enough disk space", await auto.RestartToUpdateAsync());
        Assert.False(updater.Applied);
        Assert.Equal((UpdateOutcome.Refused, SlotDiskBudget.LowDisk), (auto.State.Last!.Outcome, auto.State.Last.Code));
        Assert.Null(prefs.UpdateRetryAt);
        Assert.Equal("0.2.0", auto.Pending);
        Assert.Contains(log, l => l.Contains("reason=low-disk", StringComparison.Ordinal));
    }

    // U9 (#6842): an automatic install deferred for low disk waits, doubling, before it tries again, not at every poll.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_low_disk_deferral_is_not_tried_again_at_every_poll()
    {
        InstallBetweenTurns();
        updater.KeepsHostRunning = true;
        var attempts = 0;
        updater.OnApply = () => attempts++;
        updater.ApplyFails = new LowDiskException("Not enough disk space to install the update (needs 1.2 GB, has 300 MB).");
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => attempts == 1, "the first low-disk deferral", TimeSpan.FromSeconds(10));

        for (var i = 0; i < 9; i++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await auto.TickAsync();
        }
        Assert.Equal(1, attempts);
        Assert.Null(prefs.UpdateRetryAt);

        updater.ApplyFails = null;
        time.Advance(UpdateBackoff.First);
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => updater.Applied, "the install tried again once the wait is over", TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_manual_restart_abandons_a_usage_probe_that_stays_busy()
    {
        await StartAsync();
        OwnInstallationProbes();
        await auto.TickAsync();
        host.On(HostOps.ProbeHold, _ =>
        {
            held.Advance(manager.ProbeWait + TimeSpan.FromSeconds(1));
            return new ProbeHoldResult(true, "a usage probe never finishes");
        });

        Assert.Null(await auto.RestartToUpdateAsync());
        Assert.True(updater.Applied);
        Assert.Empty(host.Sent(HostOps.ProbeHold));
        Assert.True(Assert.Single(host.Sent(HostOps.Stop)).GetProperty("abandonUsageProbes").GetBoolean());
        Assert.Contains("auto-update: detaching verified usage probe waits for the install", log);
    }

    [Theory]
    [InlineData(false, false, "begin")]
    [InlineData(false, true, "begin")]
    [InlineData(true, false, "begin")]
    [InlineData(true, true, "begin")]
    [InlineData(false, true, "files")]
    [InlineData(true, true, "files")]
    [InlineData(false, true, "vet")]
    [InlineData(true, true, "vet")]
    [InlineData(false, true, "probe")]
    [InlineData(true, true, "probe")]
    [Trait("Category", "Network")]
    public async Task An_admitted_install_keeps_its_request_and_full_session_ids_when_activity_changes(bool automatic, bool question, string stage)
    {
        const string first = "a61dbdce-4202-492b-a9c5-723b7103ee01";
        const string second = "a61dbdce-4202-492b-a9c5-723b7103ee02";
        const string questionId = "a61dbdce-4202-492b-a9c5-723b7103ee03";
        var request = automatic ? null : Press;
        if (automatic) { InstallBetweenTurns(); }
        await StartAsync(null, Make.Session(first, SessionStatus.Idle), Make.Session(second, SessionStatus.Idle));
        await auto.TickAsync();
        var changed = false;
        string? savedRequestAtChange = null;
        void ChangeActivity()
        {
            if (changed) { return; }
            changed = true;
            savedRequestAtChange = prefs.UpdateInstallAsked;
            connection.Sessions.Upsert(Make.Session(first, SessionStatus.Working));
            connection.Sessions.Upsert(Make.Session(second, question ? SessionStatus.Waiting : SessionStatus.Working)
                with
            { Question = question ? Make.Approval() with { Id = questionId } : null });
        }
        var vetCalls = 0;
        var probeCalls = 0;
        var changedBeforeProbe = false;
        othersProbe = () =>
        {
            if (stage == "begin" && auto.State.Phase == UpdatePhase.Installing) { ChangeActivity(); }
            if (stage == "vet" && Interlocked.Increment(ref vetCalls) == (automatic ? 1 : 2))
            {
                changedBeforeProbe = Volatile.Read(ref probeCalls) == 0;
                ChangeActivity();
            }
            return null;
        };
        host.On(HostOps.ProbeHold, _ =>
        {
            if (Interlocked.Increment(ref probeCalls) == 1 && stage == "probe") { ChangeActivity(); }
            return new ProbeHoldResult(false);
        });
        preflight = () => { if (stage == "files") { ChangeActivity(); } return null; };
        (string? Request, string? Asked, string? From, string[] Sessions, string? Question) handoff = (null, null, null, [], null);
        updater.OnApply = () =>
        {
            handoff = (prefs.UpdateRequest, prefs.UpdateInstallAsked, prefs.UpdatedFrom,
                connection.Sessions.All.Select(s => s.Id).Order().ToArray(), connection.Sessions.Get(second)?.Question?.Id);
        };

        time.Advance(AutoUpdater.SettleFor);
        if (automatic) { await auto.TickAsync(); }
        else { await auto.Ask(UpdateAskKind.Install, Press, time.GetUtcNow()); }
        // Three patiences: on a loaded Arm runner the looks themselves went unscheduled for up to 19 s, so the 60 s
        // wall-clock watchdog of one patience ended the wait after only 6 looks (#8025,
        // https://github.com/danswett/agent-bridge/issues/8025). Its 180 s still ends before --blame-hang's 5 min.
        await Wait.UntilAsync(() => updater.Applied, "the admitted install handoff", FakeHost.Patience * 3);

        Assert.True(changed);
        if (stage == "vet") { Assert.True(changedBeforeProbe); }
        Assert.Equal(request, savedRequestAtChange);
        Assert.Equal(request, handoff.Request);
        Assert.Equal(request, handoff.Asked);
        Assert.Equal("0.1.0", handoff.From);
        Assert.Equal([first, second], handoff.Sessions);
        Assert.Equal(question ? questionId : null, handoff.Question);
        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.DoesNotContain(log, l => l.Contains("reason=not-quiet", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_admitted_install_still_waits_for_a_replacement_session_snapshot_to_be_read_in_full()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        othersProbe = () =>
        {
            if (auto.State.Phase == UpdatePhase.Installing) { connection.Sessions.BeginSnapshot(); }
            return null;
        };

        await auto.Ask(UpdateAskKind.Install, Press, time.GetUtcNow());

        Assert.False(updater.Applied);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_replacement_press_does_not_inherit_the_original_presses_quiet_admission()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        const string replacement = "a61dbdce-4202-492b-a9c5-723b7103ee04";
        var replaced = false;
        var queued = Task.CompletedTask;
        host.On(HostOps.ProbeHold, _ =>
        {
            if (!replaced)
            {
                replaced = true;
                connection.Sessions.BeginSnapshot();
                queued = auto.Ask(UpdateAskKind.Install, replacement, time.GetUtcNow());
            }
            return new ProbeHoldResult(false);
        });

        await auto.Ask(UpdateAskKind.Install, Press, time.GetUtcNow());
        await queued;

        Assert.True(replaced);
        Assert.False(updater.Applied);
        Assert.Equal(replacement, prefs.UpdateInstallAsked);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_admitted_install_keeps_its_request_when_a_session_becomes_unreadable_during_the_file_wait()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        var released = false;
        preflight = () => released ? null : "a fixture holding runtime.dll";
        var update = auto.Ask(UpdateAskKind.Install, Press, time.GetUtcNow());
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains("fixture", StringComparison.Ordinal) == true, "the file wait");
        var unreadable = JsonSerializer.SerializeToNode(Make.Session("s1", SessionStatus.Working), ProtocolJson.Options)!.AsObject();
        unreadable["status"] = 3;
        await host.SendAsync(Events.SessionUpsert, unreadable);
        await Wait.UntilAsync(() => connection.Sessions.Unsure, "the unreadable session");
        released = true;

        await time.FinishAsync(update, () => !updater.Applied);

        Assert.False(updater.Applied);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_selected_over_a_running_turn_does_not_wait_again_for_a_question_arriving_during_the_file_wait()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var released = false;
        preflight = () => released ? null : "a fixture holding runtime.dll";
        var update = auto.TickAsync();
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains("fixture", StringComparison.Ordinal) == true, "the file wait");
        var question = Make.Approval();
        await host.SendAsync(Events.SessionUpsert, Make.Session("s1", SessionStatus.Waiting) with { Question = question });
        await Wait.UntilAsync(() => connection.Sessions.Get("s1")?.Question?.Id == question.Id, "the question after admission");
        released = true;

        await time.FinishAsync(update, () => !updater.Applied);
        await Wait.UntilAsync(() => updater.Applied, "the admitted running-turn handoff", FakeHost.Patience);

        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Contains(log, l => l.Contains("without waiting for a running turn", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_a_gap_while_a_Codex_probe_finishes_on_the_host_waits_until_the_host_says_it_is_done()
    {
        InstallBetweenTurns();
        await StartAsync();
        var finishing = true;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(finishing, finishing ? "Codex's app-server, started to read its allowance, is still answering or finishing" : null));

        await auto.TickAsync();
        // The gap settles: its tick (Arm) finds the probe still finishing.
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => log.Any(l => l.Contains("waiting to install 0.2.0: Codex's app-server", StringComparison.Ordinal)), "the hold for the probe");
        // Past the backstop too: still waits.
        time.Advance(AutoUpdater.WaitAtMost);
        await auto.TickAsync();
        await Wait.UntilAsync(() => host.Sent(HostOps.ProbeHold).Count >= 2, "the probe asked about again");

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Single(log, l => l.Contains("waiting to install 0.2.0: Codex's app-server", StringComparison.Ordinal));
        Assert.Equal("Codex's app-server, started to read its allowance, is still answering or finishing; it installs once that is done", auto.State.Waiting);

        finishing = false;
        await auto.TickAsync();

        await Wait.UntilAsync(() => updater.Applied, "the install once the probe is done", TimeSpan.FromSeconds(5));
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Stopping_the_host_waits_until_it_says_no_usage_probe_is_finishing_before_asking_it_to_stop()
    {
        await StartAsync();
        var holds = 0;
        var holdsAtStop = -1;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(Interlocked.Increment(ref holds) < 3, "finishing"));
        host.StopsWhenAsked(_ => holdsAtStop = Volatile.Read(ref holds));

        await manager.StopAsync();

        Assert.Equal(3, holdsAtStop);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stop_still_waiting_on_a_usage_probe_when_its_wait_is_up_refuses_rather_than_ends_the_host()
    {
        await StartAsync();
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));

        // The manager's clock never moves (held), so its wait is run out by hand: the deadline is
        // set before the first hold is asked, and is past once the clock goes beyond ProbeWait.
        var stopping = manager.StopAsync();
        await Wait.UntilAsync(() => host.Sent(HostOps.ProbeHold).Count >= 1, "the first hold");
        held.Advance(manager.ProbeWait + TimeSpan.FromSeconds(1));
        var busy = await Assert.ThrowsAsync<HostBusyException>(() => stopping);

        Assert.Contains("Codex's app-server is still finishing", busy.Message, StringComparison.Ordinal);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.True(await manager.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_hold_that_times_out_or_is_refused_never_reaches_the_stop_or_the_kill()
    {
        await StartAsync();
        // Only the hold is quick to give up: reaching a running host may take a loaded runner longer,
        // and a host not reached is taken for one already stopped.
        var quick = Manager(callTimeout: TimeSpan.FromMilliseconds(300), connectTimeout: TimeSpan.FromSeconds(5));

        // No answer at all, so the hold's call timeout runs out however slow the runner: a 2 s sleep
        // in the handler raced it.
        var never = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.ProbeHold, _ => never.Task);
        var timedOut = await Assert.ThrowsAsync<HostBusyException>(() => quick.StopAsync());
        Assert.Contains("could not say whether a usage probe", timedOut.Message, StringComparison.Ordinal);
        never.SetResult(new ProbeHoldResult(false));

        // An answer that is an error.
        host.On(HostOps.ProbeHold, _ => throw new InvalidOperationException("the probes could not be looked at"));
        await Assert.ThrowsAsync<HostRefusedException>(() => quick.StopAsync());

        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
        Assert.True(await quick.IsRunningAsync());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_older_host_that_does_not_know_the_hold_is_stopped_as_before()
    {
        await StartAsync();

        await manager.StopAsync();

        Assert.Single(host.Sent(HostOps.ProbeHold));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.False(await manager.IsRunningAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_update_can_abandon_other_profiles_probes_without_skipping_package_checks(bool abandon)
    {
        await StartAsync();
        await using var other = new FakeHost();
        await using var elsewhere = new FakeHost();
        other.Start();
        elsewhere.Start();
        other.StopsWhenAsked();
        var otherHolds = 0;
        var otherHoldsAtStop = -1;
        other.On(HostOps.ProbeHold, _ => new ProbeHoldResult(Interlocked.Increment(ref otherHolds) < 3, "finishing"));
        elsewhere.Status = FakeHost.StatusOf() with { ProcessId = 5151 };
        host.StopsWhenAsked(_ => otherHoldsAtStop = Volatile.Read(ref otherHolds));
        other.Status = FakeHost.StatusOf() with { ProcessId = 6161 };
        var updating = Manager(others: [other.Folder, elsewhere.Folder, Path.Combine(app, "no-host-here")], package: [4242, 6161]);
        var applied = false;

        // Settings' Update and restart, and the automatic update, both come this way.
        await updating.StopAndApplyAsync(() => { }, () => applied = true, abandonUsageProbes: abandon);

        Assert.True(applied);
        Assert.Equal(abandon ? 0 : 3, otherHoldsAtStop);
        // Held again after this host stopped, just before the hand-over.
        if (abandon) { Assert.Empty(other.Sent(HostOps.ProbeHold)); }
        else { Assert.True(Volatile.Read(ref otherHolds) > otherHoldsAtStop); }
        // A same-account participant leaves by its own planned stop just before the hand-over (#6497);
        // one not from the package is not asked.
        Assert.Single(other.Sent(HostOps.Stop));
        Assert.Empty(elsewhere.Sent(HostOps.ProbeHold));
        Assert.Empty(elsewhere.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Every_other_profiles_hold_is_renewed_while_another_is_waited_for()
    {
        await StartAsync();
        await using var slow = new FakeHost();
        await using var idle = new FakeHost();
        slow.Start();
        idle.Start();
        slow.StopsWhenAsked();
        idle.StopsWhenAsked();
        slow.Status = FakeHost.StatusOf() with { ProcessId = 6161 };
        idle.Status = FakeHost.StatusOf() with { ProcessId = 7171 };
        var slowHolds = 0;
        slow.On(HostOps.ProbeHold, _ => new ProbeHoldResult(Interlocked.Increment(ref slowHolds) < 6, "finishing"));
        idle.On(HostOps.ProbeHold, _ => new ProbeHoldResult(false));
        var updating = Manager(others: [slow.Folder, idle.Folder], package: [4242, 6161, 7171]);

        await updating.StopAndApplyAsync(() => { }, () => { });

        // Asked as often as the slow one in the first wait: a hold of 15 minutes never lapses
        // while another host's probe takes its 11.
        Assert.True(idle.Sent(HostOps.ProbeHold).Count >= 6, $"held {idle.Sent(HostOps.ProbeHold).Count} times");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_profiles_host_started_while_the_last_hold_waits_is_held_before_the_update_goes_ahead()
    {
        await StartAsync();
        await using var busy = new FakeHost();
        await using var late = new FakeHost();
        busy.Start();
        busy.Status = FakeHost.StatusOf() with { ProcessId = 6161 };
        late.Status = FakeHost.StatusOf() with { ProcessId = 7171 };
        var started = false;
        var afterStop = 0;
        busy.On(HostOps.ProbeHold, _ =>
        {
            if (host.Sent(HostOps.Stop).Count == 0) { return new ProbeHoldResult(false); }
            // Busy a few rounds after this host stopped; another profile's host starts meanwhile.
            var n = Interlocked.Increment(ref afterStop);
            if (n == 2) { late.Start(); Volatile.Write(ref started, true); }
            return new ProbeHoldResult(n < 4, "finishing");
        });
        late.On(HostOps.ProbeHold, _ => new ProbeHoldResult(false));
        busy.StopsWhenAsked();
        late.StopsWhenAsked();
        host.StopsWhenAsked();
        var updating = Manager(others: [busy.Folder, late.Folder], packageNow: () => Volatile.Read(ref started) ? [4242, 6161, 7171] : [4242, 6161]);
        var applied = false;

        await updating.StopAndApplyAsync(() => { }, () => applied = true);

        Assert.True(applied);
        Assert.NotEmpty(late.Sent(HostOps.ProbeHold));
    }

    // #3241: a held host can end while another profile's hold is awaited and its pid go to a host
    // never held, which the settlement took by pid. Another profile's is held before the update
    // goes ahead; one under this profile's own pid, its host already stopped, refuses it, as it does
    // when this profile's host's start time could not be read as the update began.
    [Theory]
    [InlineData(6161, true)]
    [InlineData(4242, true)]
    [InlineData(4242, false)]
    [Trait("Category", "Network")]
    public async Task A_held_hosts_pid_taken_by_another_host_before_the_holds_settle_is_not_taken_for_the_held_one(int reused, bool ownStartKnown)
    {
        await StartAsync();
        processes.OnStart = () => host.Start();
        if (ownStartKnown) { processes.StartTimes[4242] = Make.T0; }
        processes.StartTimes[6161] = processes.StartTimes[7171] = Make.T0;
        await using var first = new FakeHost();
        await using var last = new FakeHost();
        first.Start();
        last.Start();
        first.StopsWhenAsked();
        last.StopsWhenAsked();
        first.Status = FakeHost.StatusOf() with { ProcessId = 6161 };
        last.Status = FakeHost.StatusOf() with { ProcessId = 7171 };
        first.On(HostOps.ProbeHold, _ => new ProbeHoldResult(false));
        var holdsAtReuse = -1;
        last.On(HostOps.ProbeHold, _ =>
        {
            // The last round's first hold is answered; then that host ends and its pid is taken.
            if (host.Sent(HostOps.Stop).Count > 0 && holdsAtReuse < 0)
            {
                holdsAtReuse = first.Sent(HostOps.ProbeHold).Count;
                processes.StartTimes[reused] = Make.T0.AddSeconds(5);
            }
            return new ProbeHoldResult(false);
        });
        host.StopsWhenAsked();
        var updating = Manager(others: [first.Folder, last.Folder], package: [4242, 6161, 7171], startsKnown: false);
        var applied = false;

        var update = updating.StopAndApplyAsync(() => { }, () => applied = true);
        if (reused == 6161)
        {
            await update;
            Assert.True(applied);
            Assert.True(first.Sent(HostOps.ProbeHold).Count > holdsAtReuse, "the host under the reused pid was never held");
            return;
        }
        var refused = await Assert.ThrowsAsync<HostBusyException>(() => update);

        Assert.Contains("pid 4242", refused.Message, StringComparison.Ordinal);
        Assert.False(applied);
        Assert.Single(processes.Started);
    }

    // #2884 review: a host started from the installation during the scan after the stop's waits was
    // never held, and that scan passes the package's own processes; the update would end it mid-probe.
    // One whose pid was reused, or whose start time could not be read when held, is not confirmed.
    [Theory]
    [InlineData("none", 0)]
    [InlineData("arrives", 7171)]
    [InlineData("restarted", 4242)]
    [InlineData("unknown", 4242)]
    [Trait("Category", "Network")]
    public async Task A_host_started_from_the_installation_during_the_last_scan_refuses_the_install_and_brings_the_host_back(string change, int refusedPid)
    {
        await StartAsync();
        processes.OnStart = () => host.Start();
        var started = false;
        var updating = Manager(packageNow: () => Volatile.Read(ref started) ? [4242, 7171] : [4242], startsKnown: change != "unknown");
        var applied = false;
        string? Scan(CancellationToken _)
        {
            if (host.Sent(HostOps.Stop).Count > 0 && change == "arrives") { Volatile.Write(ref started, true); }
            if (host.Sent(HostOps.Stop).Count > 0 && change == "restarted") { processes.StartTimes[4242] = Make.T0.AddSeconds(5); }
            return null;
        }

        var update = updating.StopAndApplyAsync(() => { }, () => applied = true, Scan);
        if (change == "none")
        {
            await update;
            Assert.True(applied);
            Assert.Empty(processes.Started);
            return;
        }
        var refused = await Assert.ThrowsAsync<HostBusyException>(() => update);

        Assert.Contains($"pid {refusedPid}", refused.Message, StringComparison.Ordinal);
        Assert.False(applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Single(processes.Started);
        Assert.False(updating.UpdateUnderWay);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Quitting_while_an_update_waits_for_another_profiles_probe_after_stopping_this_host_starts_it_again_at_once()
    {
        await StartAsync();
        processes.OnStart = () => host.Start();
        await using var other = new FakeHost();
        other.Start();
        other.Status = FakeHost.StatusOf() with { ProcessId = 6161 };
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        other.On(HostOps.ProbeHold, _ =>
        {
            if (host.Sent(HostOps.Stop).Count == 0) { return new ProbeHoldResult(false); }
            waiting.TrySetResult();
            return new ProbeHoldResult(true, "finishing");
        });
        host.StopsWhenAsked();
        // Waits as long as a real update would for that probe.
        var updating = Manager(others: [other.Folder], package: [4242, 6161], probeWait: TimeSpan.FromMinutes(11));
        var applied = false;
        var update = Task.Run(() => updating.StopAndApplyAsync(() => { }, () => applied = true));
        await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var quitLog = new List<string>();
        await Task.Run(() => updating.Quit(TimeSpan.FromSeconds(10), quitLog.Add));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => update.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.False(applied);
        Assert.Empty(quitLog);
        Assert.Single(processes.Started);
        // The other profile's probe is left to finish.
        Assert.Empty(other.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_native_mcp_client_needs_no_serving_host_hold_at_any_update_gate()
    {
        await StartAsync();
        NativeHostProcesses.Observed mcp = new(8181, Path.Combine(app, "agent-bridge-host.exe"),
            "\"agent-bridge-host.exe\" mcp", Make.T0);
        var updating = Manager(packageNow: () => HostManager.HostsFromApp(app, [mcp]));
        var applied = false;

        await updating.StopAndApplyAsync(() => { }, () => applied = true);

        Assert.True(applied);
        Assert.DoesNotContain(8181, processes.Killed);
    }

    [Theory]
    [InlineData("mcp", false, true)]
    [InlineData("mcp", true, false)]
    [InlineData("keeper --profile work", false, true)]
    [InlineData("keeper --profile work", true, false)]
    [InlineData("\"mcp\"", true, true)]
    [InlineData("serve --profile work", true, true)]
    public void The_update_host_inventory_keeps_unreadable_or_noncanonical_clients(string args, bool image, bool started)
    {
        NativeHostProcesses.Observed observed = new(8181, image ? Path.Combine(app, "agent-bridge-host.exe") : null,
            $"\"agent-bridge-host.exe\" {args}", started ? Make.T0 : null);
        Assert.Contains(8181, HostManager.HostsFromApp(app, [observed]));
        Assert.Empty(HostManager.HostsFromApp(app, [observed with { Image = Path.Combine(app + "-other", "agent-bridge-host.exe") }]));
    }

    // The stopped host suspended its keepers and asked them to end (inbox-contract §7.6): the install waits for them, and refuses if one stays.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)] // a host started while the keepers were waited for is looked at before anything is installed
    public async Task An_update_installs_only_once_this_installations_keepers_have_exited(bool exits, bool hostArrives)
    {
        await StartAsync();
        var checks = 0;
        var arrived = false;
        var updating = Manager(packageNow: () => Volatile.Read(ref arrived) ? [7070] : [], keepers: () =>
        {
            if (!exits)
            {
                held.Advance(TimeSpan.FromSeconds(31));
                return [9090];
            }
            if (++checks > 1) { Volatile.Write(ref arrived, hostArrives); return []; }
            // The wait polls on the held clock: move it on until the keeper is checked again.
            _ = Task.Run(async () => { while (Volatile.Read(ref checks) < 2) { await Task.Delay(10); held.Advance(TimeSpan.FromMilliseconds(250)); } });
            return [9090];
        });
        var applied = false;

        if (exits && !hostArrives)
        {
            await updating.StopAndApplyAsync(() => { }, () => applied = true);
            Assert.True(applied);
            return;
        }
        processes.OnStart = () => host.Start();
        var busy = await Assert.ThrowsAsync<HostBusyException>(() => updating.StopAndApplyAsync(() => { }, () => applied = true));
        Assert.Contains(hostArrives ? "(pid 7070) was not one held" : "keeper (pid 9090) did not end", busy.Message, StringComparison.Ordinal);
        Assert.False(applied);
    }

    // Q2 (#9043): an unattended install's bounded turn wait is not a person's press; a keeper that stays still refuses it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_unattended_update_with_a_turn_wait_still_refuses_over_a_keeper_that_stays()
    {
        await StartAsync();
        var updating = Manager(packageNow: () => [], keepers: () => { held.Advance(TimeSpan.FromSeconds(31)); return [9090]; });
        processes.OnStart = () => host.Start();
        var applied = false;

        var busy = await Assert.ThrowsAsync<HostBusyException>(() =>
            updating.StopAndApplyAsync(() => { }, () => applied = true, turnWait: HostStopRequest.AutoTurnWait));

        Assert.Contains("keeper (pid 9090) did not end", busy.Message, StringComparison.Ordinal);
        Assert.False(applied);
        Assert.False(Assert.Single(host.Sent(HostOps.Stop)).TryGetProperty("overTurns", out var o) && o.GetBoolean());
    }

    // #10128 (QL P1): a keeper still running past the wait is one the app cannot prove was suspended (its host crashed, never got the
    // Stop, or runs another profile), so a person's press refuses too rather than install over a live runtime with no resume record;
    // and the next press waits for it again.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_persons_update_refuses_over_a_keeper_that_stays_and_waits_again_in_its_next_attempt()
    {
        await StartAsync();
        var looks = 0;
        var updating = Manager(packageNow: () => [], keepers: () =>
        {
            Interlocked.Increment(ref looks);
            held.Advance(TimeSpan.FromSeconds(31));
            return [9090];
        });
        processes.OnStart = () => host.Start();
        var press = HostStopRequest.PersonTurnWait;
        var applied = false;

        for (var attempt = 0; attempt < 2; attempt++)
        {
            looks = 0;
            var busy = await Assert.ThrowsAsync<HostBusyException>(() =>
                updating.StopAndApplyAsync(() => { }, () => applied = true, turnWait: press, overTurns: true)).WaitAsync(FakeHost.Patience);
            Assert.Contains("keeper (pid 9090) did not end", busy.Message, StringComparison.Ordinal);
            Assert.True(looks >= 1);
        }

        Assert.False(applied);
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_update_stops_nothing_when_a_host_of_the_package_cannot_be_reached()
    {
        await StartAsync();
        var updating = Manager(others: [Path.Combine(app, "refuses-this-app")], package: [4242, 8181]);
        var applied = false;

        var busy = await Assert.ThrowsAsync<HostBusyException>(() => updating.StopAndApplyAsync(() => { }, () => applied = true));

        Assert.Contains("pid 8181", busy.Message, StringComparison.Ordinal);
        Assert.False(applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_update_stops_nothing_when_another_profiles_host_cannot_confirm_its_usage_probe_is_done()
    {
        await StartAsync();
        await using var other = new FakeHost();
        other.Start();
        other.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        other.Status = FakeHost.StatusOf() with { ProcessId = 6161 };
        var updating = Manager(others: [other.Folder], package: [4242, 6161]);
        var applied = false;

        // Its wait is run out on the held clock once the other host is first held, the deadline
        // being set before that.
        var update = updating.StopAndApplyAsync(() => { }, () => applied = true);
        await Wait.UntilAsync(() => other.Sent(HostOps.ProbeHold).Count >= 1, "the other profile's first hold");
        held.Advance(updating.ProbeWait + TimeSpan.FromSeconds(1));
        var busy = await Assert.ThrowsAsync<HostBusyException>(() => update);

        Assert.Contains("still finishing", busy.Message, StringComparison.Ordinal);
        Assert.False(applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(host.Sent(HostOps.ProbeHold));
        Assert.Empty(processes.Killed);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Velopacks_hooks_begin_no_stop_they_would_abandon()
    {
        await StartAsync();
        var hook = Manager();

        // Busy past what the hook has: left running, unasked, for Velopack to end. Its wait is run
        // out on the held clock once the first hold is asked, the deadline being set before it.
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        var busy = hook.StopWithinAsync(TimeSpan.FromMilliseconds(300));
        await Wait.UntilAsync(() => host.Sent(HostOps.ProbeHold).Count >= 1, "the hook's first hold");
        held.Advance(TimeSpan.FromMilliseconds(300) + TimeSpan.FromSeconds(1));
        Assert.Contains("still finishing", await busy, StringComparison.Ordinal);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Killed);

        // Done: stopped as any stop is.
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(false));
        Assert.Null(await hook.StopWithinAsync(TimeSpan.FromMilliseconds(300)));
        Assert.Single(host.Sent(HostOps.Stop));

        // Already stopped, as the app leaves it before every update it starts: nothing is asked.
        var holds = host.Sent(HostOps.ProbeHold).Count;
        Assert.Null(await hook.StopWithinAsync(TimeSpan.FromMilliseconds(300)));
        Assert.Equal(holds, host.Sent(HostOps.ProbeHold).Count);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    HostManager Manager(IReadOnlyList<string>? others = null, IReadOnlyCollection<int>? package = null, TimeSpan? callTimeout = null, Func<IReadOnlyCollection<int>>? packageNow = null, TimeSpan? probeWait = null, TimeSpan? connectTimeout = null, bool startsKnown = true,
        Func<IReadOnlyCollection<int>>? keepers = null)
    {
        // This profile's host's start time is known when an update reads it, before the package's.
        if (startsKnown) { processes.StartTimes.TryAdd(4242, Make.T0); }
        return new(new InstallLayout(app, host.Folder, "test"), tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, connectTimeout ?? TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            StopTimeout = TimeSpan.FromSeconds(2),
            Poll = TimeSpan.FromMilliseconds(50),
            ProbeWait = probeWait ?? TimeSpan.FromSeconds(3),
            ProbePoll = TimeSpan.FromMilliseconds(50),
            ProbeCallTimeout = callTimeout ?? TimeSpan.FromSeconds(5),
            OtherProfiles = () => others ?? [],
            ConnectTo = (folder, ct) => LocalClient.ConnectAsync(LocalEndpoint.For(folder), TimeSpan.FromMilliseconds(300), ct),
            PackageHosts = () =>
            {
                var hosts = packageNow?.Invoke() ?? package ?? [];
                // Known start times, as a reachable host's are; an update refuses a host it can't confirm.
                if (startsKnown) { foreach (var pid in hosts) { processes.StartTimes.TryAdd(pid, Make.T0); } }
                return hosts;
            },
            PackageKeepers = keepers ?? (() => []),
            Elevated = () => false,
            // As the fixture's manager: no wait runs out under a test on a slow runner, and one a
            // test needs to run out is advanced by hand.
            Time = held,
        };
    }

    // #238: the switch turned off while the host answers about its probes stops the install. Since
    // #516 that switch, "Download updates automatically", is what lets Install between turns
    // install by itself.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Turning_it_off_while_the_host_is_asked_about_its_usage_probes_stops_the_install()
    {
        InstallBetweenTurns();
        await StartAsync();
        // The switch goes off while the host answers whether a probe is finishing: none is.
        host.On(HostOps.ProbeHold, _ => { prefs = prefs with { AutoUpdate = false }; return new ProbeHoldResult(false); });

        await auto.TickAsync();
        // The gap settles, and its tick (Arm) asks about the probes; then it looks again as of now.
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => log.Contains($"auto-update: not installing updates: {AutoUpdater.SwitchedOff} (reason=disabled)"), "the switch seen off after the probe question");

        Assert.NotEmpty(host.Sent(HostOps.ProbeHold));
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    // #516: the app used to install by itself two minutes into an idle host, and exit under the
    // person. Downloaded, it now waits for them, however long the host stays idle.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_found_while_no_session_is_busy_is_downloaded_and_waits_for_Restart_to_update_however_long_the_host_stays_idle()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle), Make.Session("s2", SessionStatus.Ending));

        await auto.TickAsync();
        Assert.Equal(("0.2.0", "0.2.0"), (auto.Pending, auto.Ready));
        // Seven hours of an idle host, a check every half hour, a tick every minute between.
        for (var i = 0; i < 14; i++)
        {
            time.Advance(TimeSpan.FromMinutes(2));
            await auto.TickAsync();
            time.Advance(AutoUpdater.CheckEvery - TimeSpan.FromMinutes(2));
            await auto.TickAsync();
        }

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal("0.2.0", auto.Ready);
        // The devices see it available, not waiting to install by itself.
        var state = auto.State;
        Assert.Equal(("0.2.0", UpdatePhase.Idle, false), (state.Available, state.Phase, state.Automatic));
    }

    // Creative on #719 (6643004091): toasts are for what waits on the person, and an update can
    // wait, so the banner and Settings are its only signal; the updater has nowhere to raise one.
    [Fact]
    public void The_updater_raises_no_toast_for_a_release_ready_to_install()
    {
        Assert.DoesNotContain(typeof(AutoUpdater).GetConstructors().SelectMany(c => c.GetParameters()), p => p.ParameterType == typeof(IToastSink));
        Assert.DoesNotContain(typeof(ToastXml).GetMethods(), m => m.Name == "UpdateReady");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Restart_to_update_installs_the_release_downloaded_at_once_after_saying_what_it_would_interrupt()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working), Make.Session("s2") with { Status = SessionStatus.Idle, Question = Make.Approval() });
        var stoppedFirst = false;
        var marked = false;
        updater.OnApply = () => (stoppedFirst, marked) = (host.Sent(HostOps.Stop).Count == 1, manager.UpdateUnderWay);
        await auto.TickAsync();
        Assert.False(updater.Applied);

        // What the app shows the person (RestartDialog), asked last, before the host is stopped.
        string? warned = null;
        var stoppedBeforeAsking = true;
        Assert.Null(await auto.RestartToUpdateAsync(warning =>
        {
            (warned, stoppedBeforeAsking) = (warning, host.Sent(HostOps.Stop).Count > 0);
            return Task.FromResult(true);
        }));

        Assert.StartsWith("1 session here is waiting on you, and 1 has a turn running.", warned);
        Assert.False(stoppedBeforeAsking);
        Assert.True(updater.Applied);
        // The release the person confirmed, by name (r4487830884).
        Assert.Equal("0.2.0", updater.AppliedVersion);
        Assert.True(stoppedFirst);
        Assert.True(marked);
        Assert.Equal(("0.1.0", "What 0.2.0 changes", (string?)null), (prefs.UpdatedFrom, prefs.UpdateNotes, prefs.UpdateRequest));
        Assert.Null(auto.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Not_now_to_the_warning_restarts_nothing_and_keeps_the_release_offered()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();

        Assert.Equal(AutoUpdater.NotNow, await auto.RestartToUpdateAsync(_ => Task.FromResult(false)));
        Assert.Contains(log, l => l == "auto-update: manual Restart to update refused reason=cancelled: not now");

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.False(manager.UpdateUnderWay);
        Assert.Equal("0.2.0", auto.Ready);
        Assert.Null(prefs.LastUpdate);
    }

    // The warning is what a restart would interrupt when the host stops, not when the person
    // pressed: a session that starts a turn while Restart to update checks first is warned of.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_session_busy_by_the_time_Restart_to_update_would_stop_the_host_is_warned_of_though_all_were_idle_at_the_press()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        Assert.Null(auto.WaitingOnYou);
        host.OnAsync(HostOps.Status, async _ =>
        {
            await UpsertAndWaitAsync(Make.Session("s1", SessionStatus.Working));
            return host.Status;
        });
        string? warned = null;

        Assert.Equal(AutoUpdater.NotNow, await auto.RestartToUpdateAsync(warning => { warned = warning; return Task.FromResult(false); }));

        Assert.StartsWith("1 session here has a turn running.", warned);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Restart_to_update_pressed_twice_at_once_installs_once_and_the_second_press_leaves_the_first_alone()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        processes.OnStart = () => host.Start();
        await auto.TickAsync();
        var confirming = new TaskCompletionSource();
        var confirmed = new TaskCompletionSource<bool>();

        // The banner's press waits on its warning; Settings' press comes meanwhile.
        var first = Task.Run(() => auto.RestartToUpdateAsync(_ => { confirming.TrySetResult(); return confirmed.Task; }));
        await confirming.Task;
        var asked = 0;
        Assert.Equal("an update is already being installed", await auto.RestartToUpdateAsync(_ => { asked++; return Task.FromResult(true); }));
        confirmed.SetResult(true);

        Assert.Null(await first);
        Assert.Equal(0, asked);
        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task With_every_session_idle_Restart_to_update_asks_nothing_and_installs()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        var asked = 0;

        Assert.Null(await auto.RestartToUpdateAsync(_ => { asked++; return Task.FromResult(false); }));

        Assert.Equal(0, asked);
        Assert.True(updater.Applied);
    }

    // Reconnecting after its pipe dropped, the host may still be carrying a question the app can't
    // see: Restart to update warns rather than taking that for nothing waiting. A host known not
    // to be running carries nothing.
    [Fact]
    public void Sessions_waiting_or_working_are_warned_of_with_the_machines_bridge_stopping_for_a_moment()
    {
        var warning = RestartWarning.For([Make.Session("s1", SessionStatus.Working)]);

        Assert.Contains("Restarting stops this machine's bridge for a moment", warning);
    }

    [Fact]
    public async Task A_host_that_is_reconnecting_is_warned_of_and_one_not_running_is_not()
    {
        await using var reconnecting = new HostConnection(_ => new TaskCompletionSource<IClientChannel>().Task, new LockedDispatcher());
        Assert.Equal(LinkState.Connecting, reconnecting.State);
        Assert.StartsWith("This machine's bridge isn't connected right now", RestartWarning.For(reconnecting));

        await using var stopped = new HostConnection(_ => Task.FromException<IClientChannel>(new HostNotRunningException("the host is not running")), new LockedDispatcher());
        stopped.Start();
        await Wait.UntilAsync(() => stopped.State == LinkState.NotRunning, "the host not running");
        Assert.Null(RestartWarning.For(stopped));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Nothing_waits_on_the_person_when_every_session_is_idle_so_Restart_to_update_asks_nothing()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));

        Assert.Null(auto.WaitingOnYou);
        connection.Sessions.BeginSnapshot();
        Assert.StartsWith("This machine's sessions are still being read", auto.WaitingOnYou);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_an_earlier_run_downloaded_is_ready_at_start_before_any_check_and_while_the_feed_refuses()
    {
        updater.Ready = "0.2.0";
        updater.CheckFails = new HttpRequestException("API rate limit exceeded");
        await StartAsync();

        Assert.Equal("0.2.0", auto.Ready);
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Ready);
        Assert.False(updater.Applied);

        Assert.Null(await auto.RestartToUpdateAsync());
        Assert.True(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_replaced_before_Restart_to_update_with_downloads_off_sends_the_person_to_Settings_rather_than_promising_a_download()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();
        await updater.DownloadAsync(_ => { });
        othersProbe = () => { updater.Ready = null; return null; };

        var why = await auto.RestartToUpdateAsync();

        Assert.Contains("check for updates in Settings", why);
        Assert.DoesNotContain("being downloaded now", why);
        await auto.TickAsync();
        Assert.Equal(1, updater.Downloads);
        Assert.False(updater.Applied);
    }

    // Velopack keeps a package in its folder whatever the source selected since: a later start
    // offers it only when it came from the source selected then, and is still the bytes verified.
    [Fact]
    public void A_package_downloaded_from_another_feed_or_pre_release_choice_is_not_vouched_for_at_a_later_start()
    {
        var package = Package("agent-bridge-0.2.0-full.nupkg", "release from feed A");
        var mark = new DownloadMark(Path.Combine(app, "data", "update-downloaded.txt"));
        Assert.False(mark.Vouches(package, "0.2.0", "|False"));

        mark.Accept(package, "0.2.0", "https://feed.a|False", Digest("release from feed A"));

        var restarted = new DownloadMark(Path.Combine(app, "data", "update-downloaded.txt"));
        Assert.True(restarted.Vouches(package, "0.2.0", "https://feed.a|False"));
        Assert.False(restarted.Vouches(package, "0.2.0", "https://feed.b|False"));
        Assert.False(restarted.Vouches(package, "0.2.0", "https://feed.a|True"));
        Assert.False(restarted.Vouches(package, "0.3.0", "https://feed.a|False"));
    }

    // Engineering's second-family review of 8880194f (6676612221, HIGH): Velopack takes a package
    // already in its folder under the release's name for the release without checking its bytes,
    // so feed A's package passed for feed B's release of the same name and version, was marked as
    // B's, and installed after an offline restart. Now the bytes are checked against the chosen
    // release's checksum before they are marked, and a fresh download from the chosen source then is.
    [Fact]
    public void A_cached_package_from_another_feed_under_the_same_name_and_version_is_never_marked_and_a_fresh_download_is()
    {
        var package = Package("agent-bridge-0.2.0-full.nupkg", "release from feed A");
        var mark = new DownloadMark(Path.Combine(app, "data", "update-downloaded.txt"));
        var fromB = Digest("release from feed B");

        // As Velopack would, had the cached file been left: taken as the download, refused, gone.
        Assert.Throws<PackageMismatchException>(() => mark.Accept(package, "0.2.0", "https://feed.b|False", fromB));
        Assert.False(File.Exists(package));
        Assert.False(mark.Vouches(package, "0.2.0", "https://feed.b|False"));
        Assert.Null(mark.Hold(package, "0.2.0", "https://feed.b|False"));

        // Before a download, a cached file that is not the chosen release's bytes goes, so the
        // download fetches B's afresh; that one is marked.
        Package("agent-bridge-0.2.0-full.nupkg", "release from feed A");
        DownloadMark.DropMismatch(package, fromB);
        Assert.False(File.Exists(package));
        Package("agent-bridge-0.2.0-full.nupkg", "release from feed B");
        mark.Accept(package, "0.2.0", "https://feed.b|False", fromB);
        Assert.True(mark.Vouches(package, "0.2.0", "https://feed.b|False"));
        // The chosen release's own bytes, already there, stay.
        DownloadMark.DropMismatch(package, fromB);
        Assert.True(File.Exists(package));
    }

    // And bytes changed after they were marked are refused at install, and not offered after a
    // restart; the bytes held for the installer cannot be changed until the app has ended.
    [Fact]
    public void A_package_changed_after_it_was_marked_is_refused_at_install_and_the_one_held_cannot_be_changed()
    {
        var package = Package("agent-bridge-0.2.0-full.nupkg", "release from feed B");
        var mark = new DownloadMark(Path.Combine(app, "data", "update-downloaded.txt"));
        mark.Accept(package, "0.2.0", "https://feed.b|False", Digest("release from feed B"));

        using (var held = mark.Hold(package, "0.2.0", "https://feed.b|False"))
        {
            Assert.NotNull(held);
            // Windows keeps the file as held (the app runs only there); elsewhere sharing is advisory.
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() => File.WriteAllText(package, "tampered"));
                Assert.Throws<IOException>(() => File.Delete(package));
            }
        }

        File.WriteAllText(package, "tampered");
        Assert.Null(mark.Hold(package, "0.2.0", "https://feed.b|False"));
        Assert.False(new DownloadMark(Path.Combine(app, "data", "update-downloaded.txt")).Vouches(package, "0.2.0", "https://feed.b|False"));
    }

    // A feed that gives SHA-1 only (an older releases list) is checked against that.
    [Fact]
    public void A_release_with_only_a_SHA1_is_checked_against_it_and_one_with_neither_is_never_verified()
    {
        var package = Package("agent-bridge-0.2.0-full.nupkg", "release");
        var sha1 = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes("release")));
        Assert.Equal(PackageDigest.Sha1, PackageDigest.Of(null, sha1)!.Algorithm);
        Assert.True(PackageDigest.Of("", sha1)!.Matches(package));
        Assert.False(PackageDigest.Of(null, new string('0', 40))!.Matches(package));
        Assert.Null(PackageDigest.Of(null, " "));
    }

    string Package(string name, string bytes)
    {
        var path = Path.Combine(app, "packages", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, bytes);
        return path;
    }

    static PackageDigest Digest(string bytes) =>
        new(PackageDigest.Sha256, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(bytes))).ToLowerInvariant());

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_an_earlier_run_downloaded_is_available_to_the_devices_while_the_feed_refuses()
    {
        updater.Ready = "0.2.0";
        updater.CheckFails = new HttpRequestException("API rate limit exceeded");
        await StartAsync();

        await auto.TickAsync();

        Assert.Equal("0.2.0", auto.State.Available);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Another_profile_started_while_the_warning_was_open_stops_Restart_to_update_after_Restart_is_chosen()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        const string started = "another profile's app (pid 88) runs from this installation";
        var asked = false;
        othersProbe = () => asked ? started : null;

        Assert.Equal(started, await auto.RestartToUpdateAsync(_ => { asked = true; return Task.FromResult(true); }));

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal("0.2.0", auto.Ready);
        // Copilot on #8730: refused at the stop, not the probe; the shared status still records it.
        var last = prefs.LastUpdate!;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.OtherProfile, "0.2.0"), (last.Outcome, last.Code, last.To));
        Assert.Equal(started, last.Reason);
    }

    // A check under way when Restart to update is pressed may replace or drop the release
    // downloaded: the press waits for it, and installs only what is downloaded after it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Restart_to_update_pressed_during_a_check_waits_for_it_and_stops_nothing_for_a_release_it_dropped()
    {
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        await auto.TickAsync();
        updater.Found = "0.3.0";
        updater.DownloadFails = new IOException("the connection was reset");
        updater.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.Advance(AutoUpdater.CheckEvery);
        var tick = auto.TickAsync();
        await Wait.UntilAsync(() => updater.Checks == 2, "the check under way");

        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed() => changed.TrySetResult();
        shared.Changed += Changed;
        var restart = auto.RestartToUpdateAsync();
        try
        {
            // ApplyingAsync raises Changed synchronously before its first await, so even an install
            // held later by the shared updater would reveal that it bypassed the tick's gate.
            Assert.False(changed.Task.IsCompleted);
            Assert.False(restart.IsCompleted);
            Assert.Empty(host.Sent(HostOps.Stop));
            // The check finds a newer release, dropping the one downloaded (as Velopack's does), whose
            // download then fails.
            updater.Ready = null;
        }
        finally
        {
            shared.Changed -= Changed;
            updater.CheckGate.TrySetResult();
        }
        await tick.WaitAsync(FakeHost.Patience);

        Assert.NotNull(await restart.WaitAsync(FakeHost.Patience));
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    // When an update is ready (owner decision on #689, 6674007815; Product, 6674016765 and
    // 6674052423): set to Install between turns, an agent machine installs at the first moment no
    // session here has a turn running or a question waiting, once the snapshot has settled, not
    // after the two minutes a machine of busy agents never reached. Turns and questions do not
    // hold it; unread sessions still do (#6500, #6530).
    void InstallBetweenTurns() => prefs = prefs with { WhenUpdateReady = UpdateWhenReady.InstallBetweenTurns };

    // Owner, Dec 14 15:09: machines take updates as often as they are offered. Unset is Install between turns, so every
    // machine nobody set moves over. Since #8409 a Restart to update saved before it reads as At once, once; one set after
    // (by other means: Settings no longer offers it) stays.
    [Fact]
    public void When_an_update_is_ready_is_Install_between_turns_on_a_machine_nobody_set()
    {
        Assert.Equal(UpdateWhenReady.InstallBetweenTurns, new AppPreferences().WhenReady);
        // Unset stays unset when saved, so a later default (Product's, for agent machines) reaches it.
        var file = Path.Combine(app, "prefs.json");
        new AppPreferences().Save(file);
        Assert.Null(AppPreferences.Load(file).WhenUpdateReady);
        Assert.DoesNotContain("whenReady", File.ReadAllText(file), StringComparison.Ordinal);
        Assert.DoesNotContain("whenUpdateReady", File.ReadAllText(file), StringComparison.Ordinal);
        (new AppPreferences() with { WhenUpdateReady = UpdateWhenReady.RestartToUpdate }).Save(file);
        Assert.Equal(UpdateWhenReady.InstallBetweenTurns, AppPreferences.Load(file).WhenReady);
        (AppPreferences.Load(file) with { WhenUpdateReady = UpdateWhenReady.RestartToUpdate }).Save(file);
        Assert.Equal(UpdateWhenReady.RestartToUpdate, AppPreferences.Load(file).WhenReady);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_idle_automatic_update_installs_at_the_first_settled_gap_without_the_two_minute_wait()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Pending);
        Assert.False(updater.Applied);
        // The devices see it waiting to install by itself.
        Assert.Equal((UpdatePhase.Waiting, true), (auto.State.Phase, auto.State.Automatic));

        // Settled: installed by the tick the gap set, not the next minute's, with no IdleFor.
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => updater.Applied, "the install between turns", TimeSpan.FromSeconds(5));

        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Contains(log, l => l.StartsWith("auto-update: installing 0.2.0, as it installs between turns", StringComparison.Ordinal));
    }

    // #4468 (owner, Nov 24 ~08:15 PT: "Window 02:00-05:00 PT"): what installs unasked, Install between turns
    // and the host's heal, goes only inside the update window a person chose (02:00-05:00 Pacific Time as offered). Outside it a
    // ready release waits, and says why. A person's press is never held: Restart to update here, a device's Install.
    // A person who chose the update window in Settings, at its offered hours (no longer the default, which is any time).
    void DefaultWindow() => prefs = prefs with { InstallWindowStart = "02:00", InstallWindowEnd = "05:00", InstallWindowZone = null };

    // Make.T0, 2026-10-28 04:00 UTC, is 21:00 PDT the evening before; the window opens at 09:00 UTC (02:00 PDT) and closes
    // at 12:00 UTC (05:00 PDT).
    static readonly DateTimeOffset WindowOpens = new(2026, 10, 28, 9, 0, 0, TimeSpan.Zero);

    void AdvanceTo(DateTimeOffset at) => time.Advance(at - time.GetUtcNow());

    async Task StartWindowAsync(params Session[] sessions)
    {
        InstallBetweenTurns();
        DefaultWindow();
        await StartAsync(null, sessions);
        await auto.TickAsync();
    }

    async Task TickAfterAsync(TimeSpan delay) { time.Advance(delay); await auto.TickAsync(); }

    [Theory]
    [InlineData("manual", "Restart to update")]
    [InlineData("between-turns", "cannot be told")]
    [InlineData("hold", "updates are held")]
    [InlineData("policy", "bad-release protection")]
    [InlineData("failed-handoff", "0.2.0")]
    [Trait("Category", "Network")]
    public async Task A_staged_update_logs_one_decision_at_each_window_edge(string mode, string reason)
    {
        updaterUi = new Recording([]);
        if (mode != "manual") { InstallBetweenTurns(); }
        if (mode == "hold") { prefs = prefs with { InstallHold = true }; }
        if (mode == "policy") { updater.HaltPolicy = new(null, Make.T0, false); }
        DefaultWindow();
        await StartAsync(null, Make.Session("s1", SessionStatus.Waiting));
        await auto.TickAsync();
        if (mode == "between-turns") { connection.Sessions.BeginSnapshot(); }
        if (mode == "failed-handoff") { prefs = prefs with { InstallHold = true }; }
        if (mode.StartsWith("device", StringComparison.Ordinal)) { prefs = prefs with { AutoUpdate = false }; await AskedAsync(UpdateAskKind.Install); }

        AdvanceTo(WindowOpens);
        await auto.TickAsync();
        await auto.TickAsync();
        var opened = Assert.Single(log, l => l.Contains("update window opened", StringComparison.Ordinal));
        Assert.Contains("0.2.0", opened);
        Assert.Contains(reason, opened);

        if (mode == "failed-handoff")
        {
            prefs = prefs with { InstallHold = false };
            processes.OnStart = () => host.Start();
            updater.ApplyFails = new IOException("the fixture installer failed");
            host.StopsWhenAsked(_ => AdvanceTo(WindowOpens.AddHours(3)));
            await GoIdleAsync("s1");
            await auto.TickAsync();
            AdvanceTo(WindowOpens.AddHours(3).AddSeconds(-30));
            await auto.TickAsync();
            Assert.False(updater.Applied);
            Assert.Equal("0.2.0", auto.Pending);
            Assert.Single(host.Sent(HostOps.Stop));
            Assert.Contains(log, l => l.Contains("installing 0.2.0 failed: the fixture installer failed", StringComparison.Ordinal));
        }
        AdvanceTo(WindowOpens.AddHours(3));
        await auto.TickAsync();
        await auto.TickAsync();
        var closed = Assert.Single(log, l => l.Contains("update window closed", StringComparison.Ordinal));
        Assert.Contains(mode == "failed-handoff" ? "): installing 0.2.0" : reason, closed);
        if (mode != "failed-handoff") { Assert.Empty(host.Sent(HostOps.Stop)); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_staged_update_with_readable_status_logs_installing_when_the_window_opens(bool checkSpansOpening)
    {
        updaterUi = new Recording([]);
        await StartWindowAsync();
        var loggedBeforeApply = false;
        updater.OnApply = () => loggedBeforeApply = log.Any(l => l.Contains("update window opened", StringComparison.Ordinal)
            && l.EndsWith("): installing 0.2.0", StringComparison.Ordinal));
        AdvanceTo(WindowOpens.AddSeconds(checkSpansOpening ? -30 : 0));
        if (checkSpansOpening) { updater.Asks = () => { AdvanceTo(WindowOpens); return Task.CompletedTask; }; }
        await auto.TickAsync();

        Assert.True(updater.Applied);
        Assert.True(loggedBeforeApply);
        Assert.Single(host.Sent(HostOps.Stop));
        await auto.TickAsync();
        Assert.Contains("installing 0.2.0", Assert.Single(log, l => l.Contains("update window opened", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("the pipe is closed", 1)]
    [InlineData("the status read timed out", 2)]
    [InlineData("the pipe is closed", 3)]
    [Trait("Category", "Network")]
    public async Task An_unreadable_status_retries_with_backoff_inside_the_window_then_installs(string failure, int failOnRead)
    {
        await StartWindowAsync(Make.Session("s1", SessionStatus.Working));
        var reads = 0;
        host.On(HostOps.Status, _ => ++reads == failOnRead ? throw new IOException(failure) : host.Status);
        AdvanceTo(WindowOpens.AddHours(1));
        await auto.TickAsync();
        Assert.Equal(failOnRead, reads);
        Assert.DoesNotContain("Needs you", auto.State.Waiting ?? "");
        Assert.Contains(failure, auto.State.Waiting);
        await auto.TickAsync();
        Assert.Equal(failOnRead, reads);
        await TickAfterAsync(TimeSpan.FromMinutes(1));

        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.DoesNotContain(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("host status attempt 1/3", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("host status attempt 2/3", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_unreadable_status_reports_only_after_three_attempts_with_increasing_backoff()
    {
        await StartWindowAsync(Make.Session("s1", SessionStatus.Working));
        var reads = 0;
        host.On(HostOps.Status, _ => { reads++; throw new IOException("the pipe is closed"); });
        AdvanceTo(WindowOpens.AddHours(1));
        await auto.TickAsync();
        await TickAfterAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, reads);
        await TickAfterAsync(TimeSpan.FromMinutes(1));
        Assert.Equal(2, reads);
        Assert.DoesNotContain("Needs you", auto.State.Waiting ?? "");
        Assert.DoesNotContain(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        await TickAfterAsync(TimeSpan.FromMinutes(1));
        await auto.TickAsync();

        Assert.Equal(3, reads);
        Assert.StartsWith("Needs you", auto.State.Waiting);
        Assert.Contains(log, l => l.Contains("host status attempt 3/3", StringComparison.Ordinal));
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_status_retry_pauses_when_the_window_closes_and_gets_a_fresh_bound_next_window()
    {
        await StartWindowAsync(Make.Session("s1", SessionStatus.Working));
        var reads = 0;
        host.On(HostOps.Status, _ => ++reads == 1 ? throw new IOException("the pipe is closed") : host.Status);
        AdvanceTo(WindowOpens.AddHours(3).AddSeconds(-30));
        await auto.TickAsync();
        AdvanceTo(WindowOpens.AddHours(3));
        await auto.TickAsync();
        await TickAfterAsync(AutoUpdater.CheckEvery);
        Assert.Equal(1, reads);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Contains("waits for the update window", auto.State.Waiting);
        Assert.DoesNotContain(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        Assert.Contains("the pipe is closed", Assert.Single(log, l => l.Contains("update window closed", StringComparison.Ordinal)));

        AdvanceTo(WindowOpens.AddDays(1));
        await auto.TickAsync();
        Assert.True(updater.Applied);
        Assert.Equal(2, log.Count(l => l.Contains("update window opened", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Automatic_status_vetting_pauses_if_the_window_closes_or_is_held_during_the_file_wait(bool hold)
    {
        await StartWindowAsync(Make.Session("s1", SessionStatus.Working));
        var (reads, scans) = (0, 0);
        host.On(HostOps.Status, _ => ++reads > 2 ? throw new IOException("the pipe is closed") : host.Status);
        AdvanceTo(WindowOpens.AddHours(3).AddSeconds(-30));
        preflight = () =>
        {
            if (Interlocked.Increment(ref scans) == 1) { return "a fixture holding runtime.dll"; }
            if (hold) { prefs = prefs with { InstallHold = true }; }
            else { AdvanceTo(WindowOpens.AddHours(3)); }
            return null;
        };
        await time.FinishAsync(auto.TickAsync(), () => Volatile.Read(ref scans) < 2);
        Assert.Equal(2, reads);
        Assert.Contains(hold ? "updates are held" : "waits for the update window", auto.State.Waiting);
        Assert.DoesNotContain(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        Assert.Empty(host.Sent(HostOps.Stop));
        preflight = null;
        prefs = prefs with { InstallHold = false };
        AdvanceTo(WindowOpens.AddDays(1));
        await auto.TickAsync();
        Assert.Equal(3, reads);
        Assert.Contains("retrying", auto.State.Waiting);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Exhausted_status_reads_resume_in_the_next_window_even_when_sleep_skips_the_closed_period(bool overnight)
    {
        updaterUi = new Recording([]);
        await StartWindowAsync(Make.Session("s1", SessionStatus.Working));
        if (overnight) { prefs = prefs with { InstallWindowStart = "23:00", InstallWindowEnd = "02:00" }; }
        var reads = 0;
        var failed = true;
        host.On(HostOps.Status, _ => { reads++; return failed ? throw new IOException("the pipe is closed") : host.Status; });
        var opens = overnight ? WindowOpens.AddHours(21) : WindowOpens;
        AdvanceTo(opens.AddHours(2));
        await auto.TickAsync();
        await TickAfterAsync(TimeSpan.FromMinutes(1));
        await TickAfterAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(3, reads);

        failed = false;
        AdvanceTo(opens.AddDays(1));
        await auto.TickAsync();
        Assert.True(reads > 3);
        Assert.Equal(2, log.Count(l => l.Contains("update window opened", StringComparison.Ordinal)));
        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_overnight_windows_status_read_bound_does_not_reset_at_midnight()
    {
        updaterUi = new Recording([]);
        await StartWindowAsync(Make.Session("s1", SessionStatus.Working));
        prefs = prefs with { InstallWindowStart = "23:00", InstallWindowEnd = "02:00" };
        var reads = 0;
        host.On(HostOps.Status, _ => { reads++; throw new IOException("the pipe is closed"); });
        var opens = WindowOpens.AddHours(21);
        AdvanceTo(opens.AddMinutes(56));
        await auto.TickAsync();
        await TickAfterAsync(TimeSpan.FromMinutes(1));
        await TickAfterAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(3, reads);

        AdvanceTo(opens.AddHours(1).AddMinutes(1));
        await auto.TickAsync();
        Assert.Equal(3, reads);
        Assert.Single(log, l => l.Contains("update window opened", StringComparison.Ordinal));
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_all_day_windows_exhausted_status_reads_resume_after_a_cooldown(bool failsAgain)
    {
        InstallBetweenTurns();
        updaterUi = new Recording([]);
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        var reads = 0;
        var failed = true;
        host.On(HostOps.Status, _ => { reads++; return failed ? throw new IOException("the pipe is closed") : host.Status; });
        await UpsertAndWaitAsync(Make.Session("s1", SessionStatus.Working));
        await TickAfterAsync(AutoUpdater.WaitAtMost);
        await TickAfterAsync(TimeSpan.FromMinutes(1));
        await TickAfterAsync(TimeSpan.FromMinutes(2));
        Assert.Equal(3, reads);
        Assert.StartsWith("Needs you", auto.State.Waiting);

        failed = failsAgain;
        await GoIdleAsync("s1");
        await TickAfterAsync(AutoUpdater.CheckEvery - TimeSpan.FromMinutes(1));
        Assert.Equal(3, reads);
        await TickAfterAsync(TimeSpan.FromMinutes(1));
        Assert.True(reads > 3);
        if (failsAgain)
        {
            Assert.DoesNotContain("Needs you", auto.State.Waiting ?? "");
            failed = false;
            await TickAfterAsync(TimeSpan.FromMinutes(1));
        }
        await TickAfterAsync(AutoUpdater.SettleFor);
        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_hold_during_status_backoff_says_held_instead_of_retrying()
    {
        await StartWindowAsync(Make.Session("s1", SessionStatus.Working));
        var reads = 0;
        host.On(HostOps.Status, _ => { reads++; throw new IOException("the pipe is closed"); });
        AdvanceTo(WindowOpens.AddHours(1));
        await auto.TickAsync();
        prefs = prefs with { InstallHold = true };
        await TickAfterAsync(TimeSpan.FromMinutes(5));

        Assert.Equal(1, reads);
        Assert.Contains("updates are held", auto.State.Waiting);
        Assert.DoesNotContain("retrying", auto.State.Waiting);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_lost_fake_host_during_a_paused_status_retry_does_not_report_before_exhaustion()
    {
        await StartWindowAsync(Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.Status, _ => throw new IOException("the pipe is closed"));
        AdvanceTo(WindowOpens.AddHours(3).AddSeconds(-30));
        await auto.TickAsync();
        await host.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the fake pipe closing");
        AdvanceTo(WindowOpens.AddHours(3));
        await DownTickAsync();

        Assert.DoesNotContain(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        Assert.DoesNotContain("Needs you", auto.State.Waiting ?? "");
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    // Owner, Dec 13 10:27 PT: Install between turns installs at any time; a machine nobody set has no window. Make.T0 is
    // 21:00 Pacific, outside the old 02:00-05:00 default.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_with_no_window_chosen_a_release_installs_at_any_hour()
    {
        InstallBetweenTurns();
        prefs = prefs with { InstallWindowStart = null, InstallWindowEnd = null, InstallWindowZone = null };
        await StartAsync();
        await QuietTicksAsync(2);

        await Wait.UntilAsync(() => updater.Applied, "the install at 21:00 Pacific", TimeSpan.FromSeconds(5));
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_a_release_outside_the_update_window_waits_for_it_says_so_and_installs_inside_it()
    {
        InstallBetweenTurns();
        DefaultWindow();
        await StartAsync();
        await QuietTicksAsync(3);

        Assert.Equal("0.2.0", auto.Pending);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal((UpdatePhase.Waiting, true), (auto.State.Phase, auto.State.Automatic));
        Assert.Contains("waits for the update window 02:00-05:00 Pacific Time", auto.State.Waiting);

        AdvanceTo(WindowOpens);
        await QuietTicksAsync(2);
        await Wait.UntilAsync(() => updater.Applied, "the install inside the window", TimeSpan.FromSeconds(5));
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_the_backstop_over_a_turn_running_waits_for_the_update_window_too()
    {
        InstallBetweenTurns();
        DefaultWindow();
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        // Past WaitAtMost from T0, but after the window has closed (13:00 UTC is 06:00 PDT): the backstop would install
        // over the turn now, and the window holds it.
        AdvanceTo(WindowOpens.AddHours(4));
        Assert.True(time.GetUtcNow() - Make.T0 > AutoUpdater.WaitAtMost);
        await auto.TickAsync();
        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Contains("waits for the update window 02:00-05:00 Pacific Time", auto.State.Waiting);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Restart_to_update_outside_the_update_window_installs_at_once()
    {
        InstallBetweenTurns();
        DefaultWindow();
        await StartAsync();
        await auto.TickAsync();
        Assert.False(updater.Applied);

        Assert.Null(await auto.RestartToUpdateAsync());

        Assert.True(updater.Applied);
        Assert.True(time.GetUtcNow() < WindowOpens);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_devices_Install_outside_the_update_window_installs_as_it_does_inside_it()
    {
        InstallBetweenTurns();
        DefaultWindow();
        await StartAsync();

        await AskedAsync(UpdateAskKind.Install);
        await TwoIdleTicksAsync();

        await Wait.UntilAsync(() => updater.Applied, "the device's Install outside the window", TimeSpan.FromSeconds(5));
        Assert.True(time.GetUtcNow() < WindowOpens);
    }

    // #4509's review (P2): the gap path itself, outside the window. A session goes idle and the gap settles: unasked, nothing installs.
    // The settle timer's posted tick is kept (Recording), so the ticks here are the ones that act, not one racing the asserts.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_a_settled_gap_outside_the_update_window_installs_nothing()
    {
        InstallBetweenTurns();
        DefaultWindow();
        updaterUi = new Recording([]);
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        await GoIdleAsync("s1");
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await auto.TickAsync();
        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Contains("waits for the update window 02:00-05:00 Pacific Time", auto.State.Waiting);
    }

    // #4509's review (P3): Update now is a person's press, and goes outside the window as inside it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_outside_the_update_window_installs_at_once()
    {
        DefaultWindow();
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(Committed);

        await NowAsync(accept: OneTurn);

        Assert.True(updater.Applied);
        Assert.True(time.GetUtcNow() < WindowOpens);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task The_host_restart_onto_the_apps_installed_files_waits_for_the_update_window_in_either_mode(bool betweenTurns)
    {
        DefaultWindow();
        await StartOldHostAsync(betweenTurns);
        await QuietTicksAsync(3);
        Assert.Empty(host.Sent(HostOps.Restart));

        AdvanceTo(WindowOpens);
        await QuietTicksAsync();
        Assert.Single(host.Sent(HostOps.Restart));
    }

    // #4468 slice 2: the window and the hold are the person's, per machine (Settings). A hold keeps what installs unasked
    // waiting at every hour, the window's own included; a person's press still installs.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_hold_keeps_a_ready_release_waiting_even_inside_the_window_and_Restart_to_update_still_installs()
    {
        InstallBetweenTurns();
        DefaultWindow();
        prefs = prefs with { InstallHold = true };
        await StartAsync();
        await QuietTicksAsync(3);
        AdvanceTo(WindowOpens);
        await QuietTicksAsync(3);

        Assert.Equal("0.2.0", auto.Pending);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal((UpdatePhase.Waiting, true), (auto.State.Phase, auto.State.Automatic));
        Assert.Contains("updates are held on this machine", auto.State.Waiting);

        Assert.Null(await auto.RestartToUpdateAsync());
        Assert.True(updater.Applied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_hold_keeps_the_host_restart_waiting_inside_the_window_in_either_mode(bool betweenTurns)
    {
        DefaultWindow();
        prefs = prefs with { InstallHold = true };
        await StartOldHostAsync(betweenTurns);
        AdvanceTo(WindowOpens);
        await QuietTicksAsync(3);

        Assert.Empty(host.Sent(HostOps.Restart));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_window_a_person_set_decides_when_a_release_installs_at_the_fake_clock()
    {
        InstallBetweenTurns();
        prefs = prefs with { InstallWindowStart = "03:00", InstallWindowEnd = "04:00", InstallWindowZone = null };
        await StartAsync();
        await QuietTicksAsync(3);
        Assert.False(updater.Applied);
        Assert.Contains("waits for the update window 03:00-04:00 Pacific Time", auto.State.Waiting);

        // 21:00 Pacific is inside a window set to 21:00-23:00, so the same release goes at once.
        prefs = prefs with { InstallWindowStart = "21:00", InstallWindowEnd = "23:00" };
        await QuietTicksAsync(2);
        await Wait.UntilAsync(() => updater.Applied, "the install inside the person's window", TimeSpan.FromSeconds(5));
    }


    // #3307: unasked, nothing installs over bad-release protection this machine could not check
    // (stale or unreadable); it holds and says why. A fresh policy installs as before.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Set_to_install_between_turns_an_install_holds_while_bad_release_protection_is_stale_or_unreadable(bool readable, bool fresh)
    {
        InstallBetweenTurns();
        updater.HaltPolicy = new(readable ? new(1, """{"v":1,"halted":[]}""", []) : null, Make.T0, fresh);
        await StartAsync();
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        if (fresh) { await Wait.UntilAsync(() => updater.Applied, "the install between turns", TimeSpan.FromSeconds(5)); return; }
        time.Advance(AutoUpdater.WaitAtMost);
        await auto.TickAsync();
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Contains(AutoUpdater.PolicyHold, auto.State.Waiting);
    }

    // #3307: the app's own policy reader (UpdaterHaltPolicy, as VelopackUpdater composes it, over
    // the host's GitHubHaltListSource and a shared ReleaseDiscovery). Before, production said
    // nothing (null), so an unasked install went over protection never checked. Unknown,
    // unreadable or stale now holds it with the hold's words; Restart to update, a person's press,
    // still installs once. A fresh policy installs unasked as before.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData("unknown")]
    [InlineData("unreadable")]
    [InlineData("stale")]
    [InlineData("fresh")]
    public async Task The_app_updaters_own_policy_reader_holds_unasked_installs_unless_fresh_while_a_persons_press_still_installs(string policy)
    {
        InstallBetweenTurns();
        var halts = await HaltsAsync(policy);
        updater.HaltPolicy = halts.Snapshot;
        Assert.Equal(policy == "fresh", halts.Snapshot.Fresh);
        Assert.Equal(policy is "fresh" or "stale", halts.Snapshot.Policy is not null);
        await StartAsync();
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        if (policy == "fresh") { await Wait.UntilAsync(() => updater.Applied, "the install between turns", TimeSpan.FromSeconds(5)); return; }
        time.Advance(AutoUpdater.WaitAtMost);
        await auto.TickAsync();
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Contains(AutoUpdater.PolicyHold, auto.State.Waiting);
        if (policy == "unreadable") { Assert.Contains(log, l => l.StartsWith("update policy: protection could not be read (IOException)", StringComparison.Ordinal)); }

        Assert.Null(await auto.RestartToUpdateAsync());
        Assert.Equal("0.2.0", updater.AppliedVersion);
    }

    async Task<UpdaterHaltPolicy> HaltsAsync(string policy)
    {
        var folder = Path.Combine(app, "policy");
        Directory.CreateDirectory(folder);
        // A cache generation behind its verified one: the reader throws rather than read.
        if (policy == "unreadable") { File.WriteAllText(Path.Combine(folder, ReleaseDiscovery.FileName), """{"haltPolicy":{"notBefore":"0001-01-01T00:00:00+00:00","attempt":0,"verified":1}}"""); }
        var body = """{"v":1,"halted":[]}"""u8.ToArray();
        var metadata = JsonSerializer.SerializeToUtf8Bytes(new[] { new { tag_name = "v0.1.2349", draft = false, assets = new[] { new { name = "halts.json",
            browser_download_url = "https://github.com/danswett/agent-bridge/releases/download/v0.1.2349/halts.json",
            size = body.Length, digest = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)) } } } });
        var up = policy is "fresh" or "stale";
        var github = new PolicyGitHub(uri => !up ? null : uri.AbsoluteUri == ReleaseDiscovery.HaltPolicyList ? metadata : body);
        var clock = new FakeTimeProvider(Make.T0);
        var halts = new UpdaterHaltPolicy(new GitHubHaltListSource(new HttpClient(github), new ReleaseDiscovery(folder, github, clock, random: () => 0)), log.Add, clock);
        Assert.Equal(new HaltPolicySnapshot(null, null, false), halts.Snapshot);
        await halts.RefreshAsync();
        if (policy == "stale")
        {
            up = false;
            Assert.True(halts.Snapshot.Fresh);
            clock.Advance(ReleaseDiscovery.GithubRevalidateEvery);
            // Past its six hours it is stale before any check renews it.
            Assert.False(halts.Snapshot.Fresh);
            await halts.RefreshAsync();
        }
        return halts;
    }

    sealed class PolicyGitHub(Func<Uri, byte[]?> read) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(read(request.RequestUri!) is { } bytes
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }
                : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
    }

    [Theory]
    [InlineData(SessionStatus.Idle)]
    [InlineData(SessionStatus.Waiting)]
    [Trait("Category", "Network")]
    public async Task An_automatic_update_does_not_wait_for_an_approval_whatever_its_session_status(SessionStatus status)
    {
        InstallBetweenTurns();
        var question = Make.Approval();
        await StartAsync(null, Make.Session("s1", SessionStatus.Working), Make.Session("s2", status) with { Question = question });
        await auto.TickAsync();
        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Empty(host.Sent(Ops.SessionAnswer));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_automatic_update_applies_and_reconnects_without_waiting_for_a_running_turn(bool previouslyRefused)
    {
        InstallBetweenTurns();
        var session = Make.Session("s1", SessionStatus.Working) with { ProcessId = 1234, StartedAt = Make.T0 };
        await StartAsync(null, session);
        if (previouslyRefused)
        {
            others = "another profile is running";
            await auto.TickAsync();
            Assert.False(updater.Applied);
            Assert.Empty(host.Sent(HostOps.Stop));
            others = null;
        }

        var began = time.GetUtcNow();
        await auto.TickAsync();

        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal(began, time.GetUtcNow());
        host.Instance = "updated-host";
        host.Status = host.Status with { Version = "0.2.0" };
        host.Start();
        await Wait.UntilAsync(() => connection.Status?.Version == "0.2.0" && connection.Sessions.Complete
            && connection.Sessions.Get(session.Id)?.ProcessId == session.ProcessId, "the running session re-adopted", FakeHost.Patience);
        var restored = connection.Sessions.Get(session.Id)!;
        Assert.Equal((session.Id, session.ProcessId, session.StartedAt, SessionStatus.Working),
            (restored.Id, restored.ProcessId, restored.StartedAt, restored.Status));
    }

    // Product (6674052423): an automatic install that can't tell whether a question waits skips too.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Automatic_installation_waits_when_whether_a_question_waits_cannot_be_told()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var unreadable = JsonSerializer.SerializeToNode(Make.Session("s1", SessionStatus.Working), ProtocolJson.Options)!.AsObject();
        unreadable["status"] = 3;
        await host.SendAsync(Events.SessionUpsert, unreadable);
        await Wait.UntilAsync(() => connection.Sessions.Unsure, "the session read past its status");
        await auto.TickAsync();
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));

        time.Advance(AutoUpdater.WaitAtMost);
        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.StartsWith("Needs you: the update to 0.2.0", auto.State.Waiting);
        Assert.EndsWith(AutoUpdater.CannotTellQuestions, auto.State.Waiting);
    }
    // Engineering on eae43827 (6674983849): only this machine's sessions hold an install between
    // turns. Another machine's turns and questions are its own host's: an update here restarts
    // only this one.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_another_machines_busy_sessions_do_not_hold_the_install()
    {
        InstallBetweenTurns();
        await using var other = new FakeHost();
        other.Sessions.Add(Make.Session("o1", SessionStatus.Working));
        other.Sessions.Add(Make.Session("o2") with { Status = SessionStatus.Idle, Question = Make.Approval() });
        other.Start();
        await using var otherLink = other.Connect(new LockedDispatcher(), start: false);
        otherLink.Start();
        await Wait.UntilAsync(() => otherLink.Sessions.All.Count == 2 && otherLink.Sessions.Complete, "the other machine's sessions");
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));

        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => updater.Applied, "the install between turns", TimeSpan.FromSeconds(5));

        Assert.Empty(other.Sent(HostOps.Stop));
        Assert.Contains(otherLink.Sessions.All, s => s.Status == SessionStatus.Working);
    }
    // Copilot on eae43827 (r4488279939): the settle timer fires on a thread of its own, while the
    // sessions it reads change on the app's UI thread. Its tick is posted to the UI thread.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_the_settled_gaps_tick_runs_on_the_apps_UI_thread()
    {
        InstallBetweenTurns();
        var posted = new List<Action>();
        updaterUi = new Recording(posted);
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();

        time.Advance(AutoUpdater.SettleFor);
        Assert.False(updater.Applied);
        var tick = Assert.Single(posted);

        tick();
        await Wait.UntilAsync(() => updater.Applied, "the install between turns", TimeSpan.FromSeconds(5));
    }

    // #1308: a host that fails after an update is reported as failed, and a newer build is looked for
    // every 5 minutes (roll forward only) until one is found ready.
    // The fake host for Failed crashes three more starts every time it is asked, so the watch ends on its first look.
    AutoUpdater Watching(HostWatchEnd end)
    {
        var starts = 0;
        return new(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time)
        {
            Watch = new HostWatch(() => end switch { HostWatchEnd.Connected => RelayState.Connected, HostWatchEnd.Quiet => RelayState.SignedOut, _ => null },
                () => end == HostWatchEnd.Failed ? starts += HostWatch.FailedStarts : 0, _ => Task.FromResult(true), time),
        };
    }

    [Fact]
    public async Task A_host_that_failed_after_the_update_is_recorded_as_failed_with_its_reason_and_nothing_is_downgraded()
    {
        await StartAsync();
        updater.Ready = "0.2.0";
        AutoUpdater.Record(() => prefs, p => prefs = p, updater, Press);
        AutoUpdater.HandedOver(() => prefs, p => prefs = p)();
        updater.InstalledVersion = "0.2.0";
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time);
        auto = Watching(HostWatchEnd.Failed);

        await auto.WatchHostAsync();

        var last = prefs.LastUpdate!;
        Assert.Equal(UpdateOutcome.Failed, last.Outcome);
        Assert.Equal("host-start", last.Step);
        Assert.Equal(("0.1.0", "0.2.0", Press), (last.From, last.To, last.Request));
        Assert.Contains("3 times", last.Reason);
        Assert.False(updater.Applied);
    }

    [Theory]
    [InlineData(HostWatchEnd.Connected)]
    [InlineData(HostWatchEnd.Quiet)]
    public async Task A_host_that_connected_or_had_no_relay_to_reach_leaves_no_failed_outcome(HostWatchEnd end)
    {
        await StartAsync();
        auto = Watching(end);

        await auto.WatchHostAsync();

        Assert.Null(prefs.LastUpdate);
    }

    [Fact]
    public async Task While_the_host_has_failed_a_newer_build_is_looked_for_every_five_minutes_until_one_is_ready()
    {
        await StartAsync();
        updater.Found = null;
        auto = Watching(HostWatchEnd.Failed);
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        time.Advance(AutoUpdater.CheckEvery / 6);
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);

        await auto.WatchHostAsync();
        time.Advance(AutoUpdater.CheckAfterFailedHost);
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        updater.Found = "0.3.0";
        time.Advance(AutoUpdater.CheckAfterFailedHost);
        await auto.TickAsync();
        await Wait.UntilAsync(() => auto.Pending == "0.3.0", "the newer build ready", TimeSpan.FromSeconds(5));
        var checks = updater.Checks;

        // Found ready, the usual half hour is back.
        time.Advance(AutoUpdater.CheckAfterFailedHost);
        await auto.TickAsync();
        Assert.Equal(checks, updater.Checks);
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();
        Assert.Equal(checks + 1, updater.Checks);
    }

    void StartWithoutHost()
    {
        connection = new(_ => throw new InvalidOperationException("no host connection expected"), new LockedDispatcher());
        manager = new(new InstallLayout(app, host.Folder, "test"), tasks, processes,
            _ => Task.FromException<LocalChannel>(new IOException("fake absent host")))
        { StartTimeout = TimeSpan.FromMilliseconds(200), Poll = TimeSpan.FromMilliseconds(10) };
        auto = new(shared ?? new ObservedUpdater(updater, time), connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
    }

    [Theory]
    [InlineData(false, false, "changed")]
    [InlineData(true, false, "unchanged")]
    [InlineData(false, false, "failed")]
    [InlineData(false, false, "unavailable")]
    [InlineData(true, false, "failed")]
    [InlineData(true, false, "unavailable")]
    [InlineData(false, true, "changed")]
    public async Task Probes_keep_freshness_and_retry_failed_checks_without_losing_later_lists_or_crossing_sources(bool scheduled, bool moved, string next)
    {
        shared = new ObservedUpdater(updater, time);
        updater.Found = null;
        updater.DiscoveredAt = time.GetUtcNow();
        StartWithoutHost();
        await auto.TickAsync();
        var checkedAt = shared.CheckedAt;
        Assert.Equal((1, 0), (updater.Checks, updater.Probes));
        time.Advance(AutoUpdater.PollEvery);
        var asOf = time.GetUtcNow() - TimeSpan.FromSeconds(5);
        updater.Probe = () => new(false, asOf);
        await auto.TickAsync();
        Assert.Equal((1, 1, asOf, checkedAt), (updater.Checks, updater.Probes, auto.State.CheckedAt, shared.CheckedAt));
        // A check answered from the same kept copy keeps what the probe confirmed.
        await shared.CheckAsync(false);
        Assert.Equal((2, asOf, time.GetUtcNow()), (updater.Checks, shared.FoundAsOf, shared.CheckedAt));

        time.Advance(AutoUpdater.PollEvery / 2);
        await auto.TickAsync();
        Assert.Equal(1, updater.Probes);

        time.Advance(AutoUpdater.PollEvery);
        updater.Probe = () => new(true, null);
        await auto.TickAsync();
        Assert.Equal((3, 2), (updater.Checks, updater.Probes));
        time.Advance(AutoUpdater.CheckEvery - (time.GetUtcNow() - Make.T0));
        updater.Probe = () => new(false, null);
        await auto.TickAsync();
        Assert.Equal((4, 2), (updater.Checks, updater.Probes));

        time.Advance(scheduled ? AutoUpdater.CheckEvery : AutoUpdater.PollEvery);
        updater.Probe = () => new(true, null);
        updater.Asks = () => { updater.DiscoveredAt = time.GetUtcNow(); return Task.CompletedTask; };
        updater.CheckFails = new IOException("channel feed unavailable after list adoption");
        await auto.TickAsync();
        Assert.Equal((5, scheduled ? 2 : 3), (updater.Checks, updater.Probes));
        if (moved)
        {
            updater.Source = "other-feed";
            updater.Probe = () => null;
            updater.CheckFails = Limited(time.GetUtcNow() + TimeSpan.FromHours(1));
            await auto.TickAsync();
            time.Advance(AutoUpdater.PollEvery);
            await auto.TickAsync();
            Assert.Equal(6, updater.Checks);
            return;
        }
        updater.CheckFails = null;
        updater.Found = next == "changed" ? "0.2.0" : "0.3.0";
        updater.Probe = () =>
        {
            if (next == "changed") { updater.Found = "0.3.0"; }
            return next switch { "failed" => throw new IOException("probe unavailable"), "unavailable" => null, _ => new(next == "changed", null) };
        };
        time.Advance(AutoUpdater.PollEvery / 2);
        await auto.TickAsync();
        Assert.Equal(5, updater.Checks);
        time.Advance(AutoUpdater.PollEvery / 2);
        await auto.TickAsync();
        Assert.Equal((6, scheduled ? 3 : 4, "0.3.0"), (updater.Checks, updater.Probes, auto.Pending));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_channel_feed_limit_holds_unchanged_recovery_until_its_deadline_or_a_new_list(bool scheduled, bool changed)
    {
        shared = new ObservedUpdater(updater, time);
        updater.Found = null;
        StartWithoutHost();
        await auto.TickAsync();
        time.Advance(scheduled ? AutoUpdater.CheckEvery : AutoUpdater.PollEvery);
        updater.Probe = () => scheduled ? new(true, null) : new(false, null, true);
        updater.CheckFails = new HttpRequestException("channel feed limited", null, HttpStatusCode.TooManyRequests);
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        var refused = time.GetUtcNow();
        updater.Probe = () => new(false, time.GetUtcNow(), true);
        time.Advance(AutoUpdater.PollEvery);
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        updater.CheckFails = null;
        updater.Found = "0.3.0";
        time.Advance(AutoUpdater.PollEvery);
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        updater.Probe = () => new(changed, null);
        time.Advance(changed ? AutoUpdater.PollEvery : AutoUpdater.CheckEvery * 2 - (time.GetUtcNow() - refused));
        updater.DiscoveredAt = time.GetUtcNow();
        await auto.TickAsync();
        Assert.Equal((3, "0.3.0"), (updater.Checks, auto.Pending));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_relay_change_probed_as_Install_retries_the_known_download_is_still_checked_at_the_next_tick()
    {
        shared = new ObservedUpdater(updater, time);
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        Assert.Equal((1, 1), (updater.Checks, updater.Downloads));

        time.Advance(AutoUpdater.PollEvery);
        updater.DownloadFails = null;
        updater.Probe = () => new(true, null);
        // Keep the app alive after the now-immediate Install so its next check can be observed.
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        await auto.Ask(UpdateAskKind.Install, Press);
        await auto.TickAsync();
        Assert.Equal((2, 1), (updater.Downloads, updater.Probes));
        Assert.False(updater.Applied);

        updater.Probe = () => new(false, null);
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_relay_change_is_checked_during_a_hold_but_an_old_copy_does_not_end_the_hold(bool old)
    {
        shared = new ObservedUpdater(updater, time);
        updater.Found = null;
        await StartAsync();
        await auto.TickAsync();
        time.Advance(AutoUpdater.CheckEvery);
        var refused = time.GetUtcNow();
        updater.CheckFails = Limited(refused + TimeSpan.FromHours(1));
        await auto.TickAsync();
        time.Advance(AutoUpdater.PollEvery);
        updater.Probe = () => new(true, null);
        await auto.TickAsync();
        Assert.Single(log, line => line.Contains("checks held until", StringComparison.Ordinal));
        time.Advance(AutoUpdater.PollEvery);
        updater.CheckFails = null;
        updater.Found = "0.3.0";
        updater.DiscoveredAt = old ? refused - TimeSpan.FromMinutes(1) : time.GetUtcNow();
        updater.Probe = () => new(true, null);
        await auto.TickAsync();
        Assert.Equal((4, "0.3.0"), (updater.Checks, auto.Pending));
        time.Advance(AutoUpdater.PollEvery);
        updater.Probe = () => new(false, time.GetUtcNow());
        await auto.TickAsync();
        Assert.Equal(time.GetUtcNow(), auto.State.CheckedAt);
        updater.Probe = () => new(false, null);
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();
        Assert.Equal(old ? 4 : 5, updater.Checks);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_relay_change_deferred_by_a_Settings_download_is_checked_before_the_feed_hold_ends()
    {
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        await auto.TickAsync();
        time.Advance(AutoUpdater.CheckEvery);
        updater.CheckFails = Limited(time.GetUtcNow() + TimeSpan.FromHours(1));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);

        time.Advance(AutoUpdater.PollEvery);
        updater.CheckFails = null;
        updater.Ready = null;
        var gate = updater.DownloadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Task? download = null;
        updater.Probe = () =>
        {
            download = shared.DownloadAsync(_ => { });
            return new(true, null);
        };
        var tick = auto.TickAsync();
        try
        {
            await Wait.UntilAsync(() => shared.CheckDeferred, "the check deferred by Settings' download", TimeSpan.FromSeconds(5));
            Assert.Equal(2, updater.Checks);
        }
        finally { gate.TrySetResult(); }
        await tick;
        Assert.NotNull(download);
        await download;

        updater.Probe = () => new(false, null);
        updater.Found = "0.3.0";
        updater.CheckDropsReady = true;
        time.Advance(TimeSpan.FromMinutes(1));
        updater.DiscoveredAt = time.GetUtcNow();
        await auto.TickAsync();

        Assert.Equal((3, "0.3.0", false), (updater.Checks, auto.Pending, shared.CheckDeferred));
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(3, updater.Checks);
    }

    sealed class Recording(List<Action> posted) : IUiDispatcher
    {
        public void Post(Action action) { lock (posted) { posted.Add(action); } }
    }

    // A device's Install goes at once whatever the mode, with downloads off too (#6496); Install
    // between turns governs only what installs unasked.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_a_devices_Install_goes_at_once_with_downloads_off()
    {
        InstallBetweenTurns();
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await PressAsync();
        Assert.True(updater.Applied);
    }

    // Creative on #719 (6675195544): a failed install's reason is said as a kind, never with a
    // process id, a path or an error's own words (the log has those); the button carries the
    // retry, as Try again; and while restarting, the button says so to a screen reader.
    [Fact]
    public async Task The_banner_says_a_failed_install_as_a_kind_of_reason_with_Try_again_and_shows_a_restart_under_way()
    {
        var held = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var banner = new AppUpdateViewModel(() => "0.2.0", _ => held.Task);
        Assert.Equal(("Restart to update", "", false), (banner.ActionLabel, banner.ActionStatus, banner.Failed));

        var press = banner.RestartAsync(_ => Task.FromResult(true));
        Assert.Equal(("Restart to update", "Restarting\u2026", true), (banner.ActionLabel, banner.ActionStatus, banner.Restarting));
        held.SetResult("another profile's host (pid 77) runs from this installation");
        await press;

        Assert.Equal("The update didn't install because another bridge profile is running from this installation. Details: another profile's host (pid 77) runs from this installation. " + AppUpdateViewModel.SlotInstallsHint, banner.Message);
        Assert.Equal(("Try again", "", true), (banner.ActionLabel, banner.ActionStatus, banner.Failed));
    }

    [Theory]
    [InlineData("app")]
    [InlineData("host")]
    [InlineData("launcher")]
    public async Task A_profile_refusal_banner_names_the_blocking_profile_and_process(string kind)
    {
        var refusal = $"bridge profile 'work' {kind} (pid 4242) runs from this installation";
        var banner = new AppUpdateViewModel(() => "0.2.0", _ => Task.FromResult<string?>(refusal));

        Assert.Equal(refusal, await banner.RestartAsync(null));

        Assert.Equal($"The update didn't install because {refusal}. {AppUpdateViewModel.SlotInstallsHint}", banner.Message);
        Assert.True(banner.Failed);
        Assert.Equal("Try again", banner.ActionLabel);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Restart_to_update_proceeds_with_only_the_default_profiles_host_and_launcher()
    {
        await StartAsync(FakeHost.StatusOf() with { ProcessId = 20 });
        othersProbe = () => PackageProcesses.Others(app, "default", 10, othersAskedFor,
            [new(20, "agent-bridge-host", Path.Combine(app, "agent-bridge-host.exe"), "host.exe serve --profile default") { StartedAt = Make.T0 },
             new(30, "agent-bridge-hostw", Path.Combine(app, "agent-bridge-hostw.exe"), "hostw.exe serve --profile default") { StartedAt = Make.T0 }]);
        await auto.TickAsync();

        Assert.Null(await auto.RestartToUpdateAsync());
        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Restart_to_update_refuses_a_real_second_profile_before_stopping_anything_and_names_it()
    {
        await StartAsync(FakeHost.StatusOf() with { ProcessId = 20 });
        othersProbe = () => PackageProcesses.Others(app, "default", 10, othersAskedFor,
            [new(4242, "agent-bridge-host", Path.Combine(app, "agent-bridge-host.exe"), "host.exe serve --profile work") { StartedAt = Make.T0 }]);
        await auto.TickAsync();
        var banner = AppUpdateViewModel.For(auto);

        await banner.RestartAsync(null);

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal("The update didn't install because bridge profile 'work' host (pid 4242) runs from this installation. " + AppUpdateViewModel.SlotInstallsHint, banner.Message);
        Assert.Equal("Try again", banner.ActionLabel);
        // Copilot on #8730: the shared status no longer shows it ready; it names the blocking profile and the release.
        var last = prefs.LastUpdate!;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.OtherProfile, "0.2.0"), (last.Outcome, last.Code, last.To));
        Assert.Contains("bridge profile 'work'", last.Reason, StringComparison.Ordinal);
    }

    // Copilot on #8730: a device's Install still held for delivery does not hide a newer local profile refusal.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_local_profile_refusal_shows_over_an_older_held_device_install()
    {
        updaterUi = new Recording([]);
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        await AskedAsync(UpdateAskKind.Install);
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains(AutoUpdater.DeliveryHold) == true, "the device install held by delivery");
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the host still there");
        Assert.Equal(Press, auto.State.Request);
        othersProbe = () => "bridge profile 'work' host (pid 4242) runs from this installation";

        var why = await auto.RestartToUpdateAsync(_ => Task.FromResult(true));

        Assert.Contains("bridge profile 'work'", why, StringComparison.Ordinal);
        Assert.False(updater.Applied);
        Assert.Equal(UpdateStatusKind.CouldNotSwitch, UpdateStatus.From(auto.State, time.GetUtcNow(), TimeZoneInfo.Utc)!.Kind);

        // Copilot on #8730: while a newer local press runs, the older refusal is no longer shown over the device's Install.
        UpdateState? during = null;
        othersProbe = () => { during ??= auto.State; return "bridge profile 'work' host (pid 4242) runs from this installation"; };
        await auto.RestartToUpdateAsync(_ => Task.FromResult(true));
        Assert.Equal(Press, during?.Request);
    }

    // A waiting Update now whose press the host has ACKed; later reports are refused while refuse() says so.
    async Task<UpdateReporter> PressReportedAsync(Func<bool> refuse)
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(WaitingWith(UpdateWaitingCode.TurnRunning), Committed);
        host.On(HostOps.UpdateReport, _ => refuse() ? throw new InvalidOperationException("no") : new { ok = true });
        var reporter = new UpdateReporter(connection, auto, log.Add);
        await NowAsync();
        await Wait.UntilAsync(() => Reports().LastOrDefault()?.State.RequestNow == true, "the press reported");
        return reporter;
    }

    // Copilot on #8730: a refusal shown over a waiting Update now isn't marked one, or devices read it as superseding theirs.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_local_refusal_shown_over_a_waiting_Update_now_is_not_marked_an_Update_now()
    {
        using var reporter = await PressReportedAsync(() => false);
        othersProbe = () => "bridge profile 'work' host (pid 4242) runs from this installation";
        var held = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync(HostOps.UpdateReport, _ => held.Task);

        await auto.RestartToUpdateAsync(_ => Task.FromResult(true));

        var state = auto.State;
        Assert.Equal(UpdateStatusKind.CouldNotSwitch, UpdateStatus.From(state, time.GetUtcNow(), TimeZoneInfo.Utc)!.Kind);
        Assert.NotEqual(Press, state.Request);
        Assert.Equal((false, (string?)null), (state.RequestNow, state.WaitingCode));

        // GPT on #8730: the press resumes as itself, and the host hears so before the stop (its refusal report's ACK held), so takes no other.
        UpdateState? atStop = null;
        host.StopsWhenAsked(_ => atStop = Reports()[^1].State);
        othersProbe = null;
        await GoIdleAsync("s1");
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => auto.State.Phase == UpdatePhase.Installing, "the press resumed", TimeSpan.FromSeconds(5));
        await Task.Delay(300);
        held.TrySetResult(new { ok = true });
        await Wait.UntilAsync(() => updater.Applied, "the install", TimeSpan.FromSeconds(5));
        Assert.Equal((Press, true), (atStop?.Request, atStop?.RequestNow));
    }

    // GPT on #8730: a report refused or timed out is not a host that knows the press goes on, so it gets no stop.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_the_host_was_not_told_is_under_way_is_refused_before_the_stop()
    {
        var refuse = false;
        using var reporter = await PressReportedAsync(() => refuse);
        var stopped = false;
        host.StopsWhenAsked(_ => stopped = true);
        refuse = true;

        await GoIdleAsync("s1");
        time.Advance(AutoUpdater.SettleFor);

        await Wait.UntilAsync(() => auto.State.Last?.Outcome == UpdateOutcome.Refused, "the press refused", TimeSpan.FromSeconds(5));
        Assert.Equal((AutoUpdater.PressUnreported, false, false), (auto.State.Last!.Reason, stopped, updater.Applied));
    }

    // Q34 on #8730: a local Restart to update answers the device's waiting press too, so it waits for the same ACK.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_local_restart_over_a_waiting_Update_now_the_host_was_not_told_of_gets_no_stop()
    {
        var refuse = false;
        using var reporter = await PressReportedAsync(() => refuse);
        var stopped = false;
        host.StopsWhenAsked(_ => stopped = true);
        refuse = true;

        await auto.RestartToUpdateAsync(_ => Task.FromResult(true));

        Assert.Equal((false, false), (stopped, updater.Applied));
    }

    // Q34 on 7b1e3120: host A's ACK is in its memory alone, so a host B started before the stop gets the gate too.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_restarted_after_the_ACK_is_not_stopped_without_its_own()
    {
        var refuse = false;
        using var reporter = await PressReportedAsync(() => refuse);
        var stopped = false;
        manager.StopQueued = () =>
        {
            manager.StopQueued = null;
            host.StopAsync().Wait(TimeSpan.FromSeconds(30));
            refuse = true;
            host.Start();
            host.StopsWhenAsked(_ => stopped = true);
        };

        await auto.RestartToUpdateAsync(_ => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((false, false), (stopped, updater.Applied));
    }

    // QL on d2e9f963: the stop reached host B while the link still held A (its drop not yet seen); A's ACK is not B's.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stop_that_reaches_another_host_than_the_link_does_not_take_the_links_ACK()
    {
        using var reporter = await PressReportedAsync(() => false);
        await using var other = new FakeHost { Status = FakeHost.StatusOf() with { ProcessId = 6161 } };
        other.Start();
        var stopped = false;
        other.StopsWhenAsked(_ => stopped = true);
        managerConnect = ct => LocalClient.ConnectAsync(other.Endpoint, TimeSpan.FromMilliseconds(300), ct);

        await auto.RestartToUpdateAsync(_ => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((false, false), (stopped, updater.Applied));
    }

    // The one exception to that gate: with no host link a local restart is recovery. Nothing holds a request to mislead
    // (the host is gone and devices reach it only through it), so it installs, and the device's press is carried by it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_local_restart_with_no_host_link_over_a_waiting_Update_now_installs_without_the_ACK()
    {
        using var reporter = await PressReportedAsync(() => false);
        processes.OnStart = () => throw new InvalidOperationException("the launch failed");
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone", TimeSpan.FromSeconds(30));
        for (var i = 0; i < 5 && !log.Any(l => l.Contains("an update installs without it", StringComparison.Ordinal)); i++)
        {
            await auto.TickAsync().WaitAsync(TimeSpan.FromSeconds(30));
            time.Advance(AutoUpdater.ReattachAtMost);
        }
        Assert.Contains(log, l => l.Contains("an update installs without it", StringComparison.Ordinal));
        var reports = Reports().Count;

        await auto.RestartToUpdateAsync(_ => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(updater.Applied, auto.State.Last?.Reason);
        Assert.Equal((Press, reports), (auto.State.Request, Reports().Count));
    }

    // Q34 on 6ccdeb1e: a host down at that probe but started before the stop reloads the press; the stop itself is gated.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_started_after_the_no_link_probe_is_not_stopped_without_the_ACK()
    {
        var refuse = false;
        using var reporter = await PressReportedAsync(() => refuse);
        processes.OnStart = () => throw new InvalidOperationException("the launch failed");
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone", TimeSpan.FromSeconds(30));
        refuse = true;
        var stopped = false;
        manager.StopQueued = () => { manager.StopQueued = null; host.Start(); host.StopsWhenAsked(_ => stopped = true); };

        await auto.RestartToUpdateAsync(_ => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((false, false), (stopped, updater.Applied));
        Assert.Equal((null, null, false), (prefs.UpdatedFrom, prefs.UpdateRequest, prefs.UpdateWindowOpen));
    }

    // The host-down probe fails closed: one that can't tell (here it throws) counts as a running host, so the gate holds.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_probe_that_fails_counts_as_a_running_host_for_the_ACK_gate()
    {
        using var reporter = await PressReportedAsync(() => false);
        processes.OnStart = () => throw new InvalidOperationException("the launch failed");
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone", TimeSpan.FromSeconds(30));
        managerConnect = _ => throw new InvalidOperationException("the probe broke");
        await auto.RestartToUpdateAsync(_ => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((false, AutoUpdater.PressUnreported), (updater.Applied, auto.State.Last?.Reason));
    }

    // Q34 on b7586008: the link, not the host, was down (an attempt under way); the host still answers, so it gets the gate.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_local_restart_while_the_link_reconnects_to_a_running_host_gets_no_stop_without_the_ACK()
    {
        TaskCompletionSource? gate = null;
        linkConnect = async ct => { if (Volatile.Read(ref gate) is { } g) { await g.Task.WaitAsync(ct); } return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct); };
        using var reporter = await PressReportedAsync(() => false);
        Volatile.Write(ref gate, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(30));
        host.Start();
        await Wait.UntilAsync(() => connection.State == LinkState.Connecting, "the link's attempt under way", TimeSpan.FromSeconds(30));
        var stopped = false;
        host.StopsWhenAsked(_ => stopped = true);

        await auto.RestartToUpdateAsync(_ => Task.FromResult(true)).WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal((false, false), (stopped, updater.Applied));
        Volatile.Read(ref gate)!.TrySetResult();
    }

    [Theory]
    [InlineData("another profile's app (pid 4242) runs from this installation", "another bridge profile is running from this installation")]
    [InlineData("agent-bridge-host (pid 12) runs and cannot be looked at", "another bridge profile is running from this installation")]
    [InlineData("bridge profile '../work' host (pid 4242) runs from this installation", "another bridge profile is running from this installation")]
    [InlineData("bridge profile 'work' host (pid 4242) runs from this installation\nprivate detail", "another bridge profile is running from this installation")]
    [InlineData(@"installing 0.2.0 failed: C:\Users\dana\AppData\Local\AgentBridge\Update.exe is missing", "the installer reported an error")]
    [InlineData("the host's status could not be read: pipe agent-bridge-7 broken", "the host didn't answer")]
    [InlineData("the update downloaded changed while the host stopped (0.2.0 is no longer the one ready): 0.3.0 is ready now, so choose Restart to update again", "a newer update was downloaded meanwhile")]
    [InlineData("0.2.0 is no longer the update downloaded (0.3.0 is); nothing was installed", "a newer update was downloaded meanwhile")]
    public void A_failed_install_keeps_its_summary_and_shows_the_exact_refusal(string why, string kind)
    {
        var said = AppUpdateViewModel.DidNotInstall(why, again: true);
        // Only a process running from the package (which only the legacy install refuses for) is told of slot installs.
        var hint = why.Contains("runs from this installation", StringComparison.Ordinal) ? $". {AppUpdateViewModel.SlotInstallsHint}" : "";
        Assert.Equal($"The update didn't install because {kind}. Details: {why}{hint}", said);
    }

    // #8408: a reason no rule knows is quoted once, never called "an unexpected error".
    [Fact]
    public void An_unknown_refusal_is_quoted_as_the_updaters_words()
    {
        const string Why = @"Access to the path 'C:\x\y' is denied (0x80070005)";
        Assert.Equal($"The update didn't install because the updater said: {Why}.", AppUpdateViewModel.DidNotInstall(Why, again: true));
    }

    // Copilot on #8767: a multi-line unknown refusal quotes its first line once; Details adds only the rest.
    [Fact]
    public void A_multi_line_unknown_refusal_does_not_repeat_its_first_line()
    {
        Assert.Equal("The update didn't install because the updater said: Access denied. Details: at Foo()",
            AppUpdateViewModel.DidNotInstall("Access denied.\nat Foo()", again: true));
        Assert.Equal("The update didn't install because the updater said: Access denied.",
            AppUpdateViewModel.DidNotInstall("Access denied.", again: true));
    }

    // Copilot on #709 (r4487867309), folded into #719: a check answered from the machine's shared
    // copy of GitHub's list, overlapping one that fetched it afresh, was given the fresh fetch's
    // time, so the devices were told an old answer was new. Checks through the shared updater now
    // run one at a time, each reading its answer and its time together.
    [Fact]
    public async Task Overlapping_checks_never_give_an_older_answer_a_fresher_fetch_time()
    {
        var inner = new SharedList();
        var observed = new ObservedUpdater(inner, time);
        var cachedAt = time.GetUtcNow() - TimeSpan.FromMinutes(10);
        // The first answered from the shared copy; the second fetches GitHub's list afresh.
        inner.Lists.Enqueue(("0.2.0", cachedAt));
        inner.Lists.Enqueue(("0.3.0", time.GetUtcNow()));
        var first = observed.CheckAsync();
        await Wait.UntilAsync(() => inner.Holds.Count == 1, "the first check");

        var second = observed.CheckAsync();
        inner.Holds[0].SetResult();
        await first;

        Assert.Equal(("0.2.0", (DateTimeOffset?)cachedAt), (observed.Found, observed.FoundAsOf));
        await Wait.UntilAsync(() => inner.Holds.Count == 2, "the second check");
        inner.Holds[1].SetResult();
        await second;
        Assert.Equal(("0.3.0", (DateTimeOffset?)time.GetUtcNow()), (observed.Found, observed.FoundAsOf));
    }

    [Fact]
    public void Unknown_update_check_metadata_is_not_reported_as_a_known_source_or_quota()
    {
        var state = UpdateProtocol.Fit(new UpdateState { CheckSource = "other", GitHubRemaining = -1, GitHubQuotaAt = Make.T0 });
        Assert.Null(state.CheckSource);
        Assert.Null(state.GitHubRemaining);
        Assert.Null(state.GitHubQuotaAt);
    }

    [Fact]
    public void A_skipped_pre_release_is_kept_to_a_version_s_length()
    {
        Assert.Equal("0.6.0", UpdateProtocol.Fit(new UpdateState { Skipped = "0.6.0" }).Skipped);
        Assert.True(UpdateProtocol.Fit(new UpdateState { Skipped = new string('9', 500) }).Skipped!.Length <= 64);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_that_skipped_a_newer_pre_release_reports_it_with_nothing_available()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.Found = null;
        updater.SkippedPrerelease = "0.3.0";
        await StartAsync();

        await AskedAsync(UpdateAskKind.Check);
        await TwoIdleTicksAsync();

        Assert.Equal(((string?)null, "0.3.0"), (auto.State.Available, auto.State.Skipped));
    }

    [Fact]
    public async Task A_failed_check_does_not_replace_the_source_of_the_last_successful_check()
    {
        updater.CheckSource = "cdn";
        var observed = new ObservedUpdater(updater, time);
        await observed.CheckAsync();
        updater.CheckSource = "github";
        updater.GitHubRemaining = 0;
        updater.GitHubQuotaAt = time.GetUtcNow();
        updater.CheckFails = new InvalidOperationException("refused");
        await Assert.ThrowsAsync<InvalidOperationException>(observed.CheckAsync);
        Assert.Equal(("cdn", 0, time.GetUtcNow()), (observed.CheckSource, observed.GitHubRemaining, observed.GitHubQuotaAt));
        observed.SourceChanged();
        Assert.Null(observed.CheckSource);
    }

    // The machine's shared release list as the app's updater reads it: each check reads the list
    // (from the shared copy, or GitHub afresh, which moves DiscoveredAt) as it starts, and returns
    // its answer when the test lets it.
    sealed class SharedList : IUpdater
    {
        public DateTimeOffset? DiscoveredAt { get; private set; }
        public readonly Queue<(string? Answer, DateTimeOffset At)> Lists = new();
        public readonly List<TaskCompletionSource> Holds = [];
        public string? InstalledVersion => "0.1.0";
        public string? Ready => null;
        public async Task<string?> CheckAsync()
        {
            var (answer, at) = Lists.Dequeue();
            DiscoveredAt = at;
            var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (Holds) { Holds.Add(hold); }
            await hold.Task;
            return answer;
        }
        public Task DownloadAsync(Action<int> progress) => Task.CompletedTask;
        public void ApplyAndRestart(string version, Action? handedOver = null) { }
    }
    // The host back from a failed install is a gap: without a pause, every gap stopped it again.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_an_install_that_failed_is_not_tried_again_at_every_gap()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        processes.OnStart = () => host.Start();
        updater.ApplyFails = new InvalidOperationException("Update.exe is missing");
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => prefs.LastUpdate is { Outcome: UpdateOutcome.Failed }, "the install failing", TimeSpan.FromSeconds(10));
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the host back");

        for (var i = 0; i < 9; i++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await auto.TickAsync();
        }
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal("update failed; trying again soon, or at Restart to update", auto.State.Waiting);

        updater.ApplyFails = null;
        time.Advance(AutoUpdater.InstallAgainAfter);
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => updater.Applied, "the install tried again an hour on", TimeSpan.FromSeconds(10));
    }

    // The failure's own retry, 1092: a service holding a file in the installation made every retry
    // stop the host, to fail after it. Found before the host is stopped, it costs no stop at all,
    // and each failure waits twice as long, to the cap, until one succeeds.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_file_held_in_the_installation_is_found_before_the_host_stops_and_each_retry_waits_longer_up_to_the_cap()
    {
        InstallBetweenTurns();
        preflight = () => "Connected User Experiences and Telemetry (DiagTrack, pid 4242)";
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await FailedAttemptAsync(1);

        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.False(updater.Applied);
        Assert.Equal(UpdateBackoff.First, prefs.UpdateRetryAt!.Value - time.GetUtcNow());
        Assert.Contains(log, l => l.Contains("DiagTrack, pid 4242", StringComparison.Ordinal) && l.Contains("update failed, retrying at", StringComparison.Ordinal));
        Assert.Equal("update failed; trying again soon, or at Restart to update", auto.State.Waiting);

        var wait = UpdateBackoff.First;
        for (var failures = 2; failures <= 5; failures++)
        {
            time.Advance(wait);
            var retry = auto.TickAsync();
            time.Advance(AutoUpdater.SettleFor);
            await FailedAttemptAsync(failures);
            await retry;
            wait = prefs.UpdateRetryAt!.Value - time.GetUtcNow();
            // The failure may be stamped before or after the settle advance above, so the time left is
            // the backoff less at most that settle.
            Assert.InRange(wait, UpdateBackoff.After(failures) - AutoUpdater.SettleFor, UpdateBackoff.After(failures));
        }
        Assert.InRange(wait, UpdateBackoff.Cap - AutoUpdater.SettleFor, UpdateBackoff.Cap);
        Assert.Empty(host.Sent(HostOps.Stop));

        preflight = null;
        time.Advance(wait);
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => updater.Applied, "the install once nothing holds a file", TimeSpan.FromSeconds(10));
        Assert.Single(host.Sent(HostOps.Stop));

        async Task FailedAttemptAsync(int count)
        {
            await Wait.UntilAsync(() => auto.State.Waiting?.Contains("DiagTrack", StringComparison.Ordinal) == true, "the Windows file wait");
            time.Advance(InstallationFiles.ReleaseWait + AutoUpdater.SettleFor);
            await Wait.UntilAsync(() => prefs.UpdateFailures == count, $"failure {count}", TimeSpan.FromSeconds(10));
        }
    }

    // Update.exe failing ends this process and starts the old app again: the next try is kept in the
    // preferences, so the restarted app does not install again at its first gap.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_retry_time_kept_by_an_earlier_run_holds_the_install_after_the_app_restarts()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        prefs = prefs with { UpdateFailures = 3, UpdateRetryAt = time.GetUtcNow() + TimeSpan.FromMinutes(40) };

        await auto.TickAsync();
        time.Advance(TimeSpan.FromMinutes(2));
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal("update failed; trying again soon, or at Restart to update", auto.State.Waiting);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Waiting_for_Windows_to_release_installation_files_is_not_reported_as_installing()
    {
        await StartAsync();
        await auto.TickAsync();
        var probes = 0;
        var premature = 0;
        preflight = () => Interlocked.Increment(ref probes) == 1 ? "a fixture holding runtime.dll" : null;
        auto.StateChanged += () =>
        {
            if (Volatile.Read(ref probes) < 2 && auto.State.Phase == UpdatePhase.Installing)
            {
                Interlocked.Exchange(ref premature, 1);
            }
        };

        var update = auto.RestartToUpdateAsync();
        await time.FinishAsync(update, () => Volatile.Read(ref probes) < 2);

        Assert.Equal(0, premature);
        Assert.Null(await update);
        Assert.True(updater.Applied);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_turn_starting_during_the_file_wait_is_rechecked_before_manual_or_automatic_install(bool automatic)
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        if (automatic) { InstallBetweenTurns(); time.Advance(AutoUpdater.SettleFor); }
        var released = false;
        var warned = 0;
        preflight = () => released ? null : "a fixture holding runtime.dll";
        Task update = automatic ? auto.TickAsync()
            : auto.RestartToUpdateAsync(_ => { warned++; return Task.FromResult(false); });
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains("fixture", StringComparison.Ordinal) == true, "the file wait");
        await host.SendAsync(Events.SessionUpsert, Make.Session("s1", SessionStatus.Working));
        await Wait.UntilAsync(() => !auto.Idle, "the turn that started while files were held");
        released = true;

        await time.FinishAsync(update, () => !updater.Applied);

        Assert.Equal(automatic, updater.Applied);
        if (automatic) { Assert.Single(host.Sent(HostOps.Stop)); }
        else { Assert.Empty(host.Sent(HostOps.Stop)); }
        Assert.Equal(automatic ? 0 : 1, warned);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_turn_arriving_during_a_clear_scan_is_not_stopped()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        var changed = false;
        var scans = 0;
        preflight = () =>
        {
            if (++scans == 1 && !changed)
            {
                changed = true;
                TestUi.ForTest.Invoke(() => connection.Sessions.Upsert(Make.Session("s2", SessionStatus.Working)));
                Assert.True(TestUi.Read(() => connection.Sessions.All.Any(s => s.Id == "s2")));
            }
            return null;
        };

        await auto.RestartToUpdateAsync(_ => Task.FromResult(false));

        Assert.True(changed);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    // #6481 (51 seen): a turn starting, a question asked or a turn ending while the person's
    // Restart to update dialog was open refused the install they had just confirmed, and asked
    // them to press again.
    [Theory]
    [InlineData("turn")]
    [InlineData("question")]
    [InlineData("ends")]
    [Trait("Category", "Network")]
    public async Task Sessions_that_change_after_Restart_to_update_is_confirmed_do_not_undo_it_or_ask_again(string change)
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        var asked = 0;
        var changed = change switch
        {
            "turn" => Make.Session("s2", SessionStatus.Working),
            "question" => Make.Session("s1", SessionStatus.Waiting),
            _ => Make.Session("s1", SessionStatus.Idle),
        };

        var refusal = await auto.RestartToUpdateAsync(_ =>
        {
            asked++;
            TestUi.ForTest.Invoke(() => connection.Sessions.Upsert(changed));
            return Task.FromResult(true);
        });

        Assert.Null(refusal);
        Assert.Equal(1, asked);
        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal("0.1.0", prefs.UpdatedFrom);
    }

    // #6481 review: no dialog was shown while the sessions were idle, so a turn starting during
    // the last clear scan was never accepted and still refuses the press.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_turn_starting_after_an_idle_Restart_to_update_skipped_the_dialog_is_not_stopped()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        var scans = 0;
        var asked = 0;
        preflight = () =>
        {
            if (++scans == 2) { TestUi.ForTest.Invoke(() => connection.Sessions.Upsert(Make.Session("s2", SessionStatus.Working))); }
            return null;
        };

        var refusal = await auto.RestartToUpdateAsync(_ => { asked++; return Task.FromResult(true); });

        Assert.True(scans >= 2);
        Assert.Equal(0, asked);
        Assert.NotNull(refusal);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task A_remote_install_rechecks_read_only_and_other_profiles_after_the_file_wait(bool readOnly)
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        time.Advance(TimeSpan.FromMinutes(2));
        var scans = 0;
        preflight = () =>
        {
            if (++scans == 1) { return "a fixture holding runtime.dll"; }
            if (readOnly) { host.Status = host.Status with { ReadOnly = "became read-only during the file wait" }; }
            else { others = "another profile started during the file wait"; }
            return null;
        };
        var press = auto.Ask(UpdateAskKind.Install, Press, time.GetUtcNow());

        await time.FinishAsync(press, () => !updater.Applied);

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal(UpdateOutcome.Refused, prefs.LastUpdate!.Outcome);
        Assert.Contains(readOnly ? "read-only" : "another profile", prefs.LastUpdate.Reason, StringComparison.Ordinal);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Time_in_a_local_confirmation_does_not_exhaust_the_completed_file_check_budget()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        var scans = 0;
        preflight = () => ++scans == 1 ? "a fixture holding runtime.dll" : null;
        var update = auto.RestartToUpdateAsync(_ => { time.Advance(TimeSpan.FromMinutes(3)); return Task.FromResult(true); });

        await time.FinishAsync(update, () => scans < 2);

        Assert.Null(await update);
        Assert.True(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_file_held_during_the_local_confirmation_is_checked_again_before_the_host_stops()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        var path = Path.Combine(app, "held-during-dialog.dll");
        File.WriteAllText(path, "old install");
        FileStream? holder = null;
        var scans = 0;
        preflight = () =>
        {
            Interlocked.Increment(ref scans);
            try { using var check = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return null; }
            catch (IOException) { return "a fixture holding held-during-dialog.dll"; }
        };
        try
        {
            var why = await auto.RestartToUpdateAsync(_ =>
            {
                holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                time.Advance(TimeSpan.FromMinutes(3));
                return Task.FromResult(true);
            });
            Assert.Contains("held-during-dialog.dll", why, StringComparison.Ordinal);
            Assert.Equal(2, scans);
            Assert.False(updater.Applied);
            Assert.Null(prefs.UpdatedFrom);
            Assert.Empty(host.Sent(HostOps.Stop));
        }
        finally { holder?.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_local_restart_can_recover_a_stopped_or_reconnecting_host_after_its_warning(bool reconnecting)
    {
        var disconnected = false;
        linkConnect = ct => !disconnected ? LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct)
            : reconnecting ? new TaskCompletionSource<LocalChannel>().Task.WaitAsync(ct)
            : Task.FromException<LocalChannel>(new HostNotRunningException("stopped"));
        await StartAsync();
        await auto.TickAsync();
        // The flag first: from here a connect attempt is the one this test wants (never reaching, or hanging for, a host that has just
        // stopped). Set after the stop, an attempt the connection made in between hit a host that was gone and on Linux, where its socket is
        // simply absent, failed at once with NotRunning; the later attempts then hung and the state never moved to Connecting (a 15 s wait).
        disconnected = true;
        await host.StopAsync();
        connection.Reconnect();
        await Wait.UntilAsync(() => connection.State == (reconnecting ? LinkState.Connecting : LinkState.NotRunning), "the disconnected host");
        var warnings = 0;

        var why = await auto.RestartToUpdateAsync(_ => { warnings++; return Task.FromResult(true); });

        Assert.Null(why);
        Assert.True(updater.Applied);
        Assert.Equal(reconnecting ? 1 : 0, warnings);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_retry_time_far_in_the_future_is_capped_once_so_it_stays_put_and_then_elapses()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        var start = time.GetUtcNow();
        prefs = prefs with { UpdateFailures = 3, UpdateRetryAt = start + TimeSpan.FromDays(3) };

        await auto.TickAsync();
        var capped = prefs.UpdateRetryAt;
        var waiting = auto.State.Waiting;
        Assert.Equal(start + UpdateBackoff.Cap, capped);
        Assert.Equal("update failed; trying again soon, or at Restart to update", waiting);

        time.Advance(TimeSpan.FromMinutes(5));
        await auto.TickAsync();
        Assert.Equal(capped, prefs.UpdateRetryAt);
        Assert.Equal(waiting, auto.State.Waiting);
        Assert.False(updater.Applied);

        time.Advance(UpdateBackoff.Cap);
        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => updater.Applied, "the install once the capped time has passed", TimeSpan.FromSeconds(10));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_newer_release_is_not_held_by_the_backoff_of_the_release_that_failed()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        prefs = prefs with { UpdateFailures = 3, UpdateRetryAt = time.GetUtcNow() + TimeSpan.FromMinutes(40), UpdateFailedRelease = "0.1.5" };

        await auto.TickAsync();
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => updater.Applied, "the newer release installing at its first gap", TimeSpan.FromSeconds(10));
    }

    [Fact]
    public void A_holder_whose_path_cannot_be_read_or_that_is_this_process_is_not_a_blocker()
    {
        const string root = @"C:\Users\u\AppData\Local\AgentBridge\";
        Assert.False(InstallHolder.Blocks(10, 99, null, root));
        Assert.False(InstallHolder.Blocks(99, 99, @"C:\Windows\System32\svchost.exe", root));
        Assert.False(InstallHolder.Blocks(10, 99, root + @"current\agent-bridge-host.exe", root));
        Assert.True(InstallHolder.Blocks(10, 99, @"C:\Windows\System32\svchost.exe", root));
        Assert.True(InstallHolder.Blocks(10, 99, null, root, "DiagTrack"));
        Assert.False(InstallHolder.Blocks(10, 99, root + @"current\host.exe", root, "service"));
    }

    [Fact]
    public void A_retry_time_further_off_than_the_cap_is_saved_as_the_cap_from_now_and_another_release_starts_its_count_again()
    {
        var now = DateTimeOffset.UtcNow;
        var p = new AppPreferences { UpdateFailures = 4, UpdateRetryAt = now + TimeSpan.FromDays(3), UpdateFailedRelease = "0.2.0" };

        var capped = UpdateBackoff.Capped(p, now);
        Assert.Equal(now + UpdateBackoff.Cap, capped.UpdateRetryAt);
        Assert.Same(capped, UpdateBackoff.Capped(capped, now + TimeSpan.FromMinutes(5)));
        Assert.Equal(now + UpdateBackoff.Cap, UpdateBackoff.RetryAt(capped, now, "0.2.0"));
        Assert.Null(UpdateBackoff.RetryAt(capped, now, "0.3.0"));

        UpdateBackoff.Failed(p, now, "0.3.0", out var retryAt);
        Assert.Equal(now + UpdateBackoff.First, retryAt);
    }

    [Fact]
    public void An_update_that_did_not_take_is_counted_and_names_what_holds_the_installation_and_one_that_took_clears_the_count()
    {
        prefs = prefs with { UpdatedFrom = "0.1.0", UpdateHandedOver = true };
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time, _ => "svchost.exe (DiagTrack, pid 4242)");

        Assert.Equal(1, prefs.UpdateFailures);
        Assert.Equal(time.GetUtcNow() + UpdateBackoff.First, prefs.UpdateRetryAt);
        Assert.Contains(log, l => l.Contains("DiagTrack, pid 4242", StringComparison.Ordinal) && l.Contains("update failed, retrying at", StringComparison.Ordinal));

        prefs = prefs with { UpdatedFrom = "0.1.0" };
        updater.InstalledVersion = "0.2.0";
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time);

        Assert.Null(prefs.UpdateFailures);
        Assert.Null(prefs.UpdateRetryAt);
    }

    // A stuck holder scan at startup once had no bound: the first start after a failed update hung.
    [Fact]
    public async Task A_failed_update_start_stops_a_stuck_holder_scan_at_the_two_minute_budget_on_a_ui_thread()
    {
        prefs = prefs with { UpdatedFrom = "0.1.0", UpdateHandedOver = true };
        var entered = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        UpdateAnnouncement? said = null;
        var ui = new Thread(() =>
        {
            SynchronizationContext.SetSynchronizationContext(new Unpumped());
            said = AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time,
                token => { entered.TrySetResult(token); release.Wait(); return null; });
        });
        ui.Start();
        try
        {
            var scan = await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            time.Advance(InstallationFiles.ReleaseWait);
            Assert.True(ui.Join(TimeSpan.FromSeconds(5)), "startup still waiting on the holder scan");
            Assert.True(scan.IsCancellationRequested);
            Assert.NotNull(said);
            Assert.Contains(log, l => l.Contains(InstallationFiles.TimedOut, StringComparison.Ordinal) && l.Contains("update failed, retrying at", StringComparison.Ordinal));
        }
        finally { release.Set(); ui.Join(TimeSpan.FromSeconds(5)); }
    }

    // A UI thread blocked on startup never runs posted continuations.
    sealed class Unpumped : SynchronizationContext
    {
        public override void Post(SendOrPostCallback d, object? state) { }
    }

    [Fact]
    public void The_backoff_doubles_to_the_cap_and_stays_there()
    {
        Assert.Equal(
            [TimeSpan.FromMinutes(10), TimeSpan.FromMinutes(20), TimeSpan.FromMinutes(40), UpdateBackoff.Cap, UpdateBackoff.Cap],
            new[] { 1, 2, 3, 4, 500 }.Select(UpdateBackoff.After));
    }

    // "Download updates automatically" off stops the tick before anything installs: the devices
    // are not told it installs by itself, and keep their Install.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Set_to_install_between_turns_with_downloads_off_the_devices_see_a_release_that_waits_for_a_person()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        Assert.Equal(UpdatePhase.Waiting, auto.State.Phase);

        prefs = prefs with { AutoUpdate = false };
        await auto.TickAsync();

        Assert.Equal((UpdatePhase.Idle, false, "0.2.0"), (auto.State.Phase, auto.State.Automatic, auto.State.Available));
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_same_release_dropped_by_a_check_and_downloaded_again_is_ready_again()
    {
        // A package an earlier run downloaded, ready at start.
        updater.Ready = "0.2.0";
        updater.CheckDropsReady = true;
        await StartAsync();
        Assert.Equal("0.2.0", auto.Ready);

        // The first check finds the same version and drops the package until it is downloaded
        // again: then it is ready again, and nothing is installed.
        await auto.TickAsync();

        Assert.Equal("0.2.0", auto.Ready);
        Assert.Equal(1, updater.Downloads);
        Assert.False(updater.Applied);
    }
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_newer_release_downloaded_while_one_waits_takes_its_place()
    {
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Ready);

        // A check finding another release drops the one downloaded, as Velopack's does.
        updater.Found = "0.3.0";
        updater.Ready = null;
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();

        Assert.Equal("0.3.0", auto.Ready);
        Assert.Equal(2, updater.Downloads);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_download_that_keeps_failing_is_tried_again_in_the_background_more_rarely_each_time_and_never_stops_anything()
    {
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync();
        var downloads = new List<int>();

        await auto.TickAsync();
        downloads.Add(updater.Downloads);
        for (var minute = 10; minute <= 70; minute += 10)
        {
            if (minute == 70) { updater.DownloadFails = null; }
            time.Advance(TimeSpan.FromMinutes(10));
            await auto.TickAsync();
            downloads.Add(updater.Downloads);
        }

        // Ten minutes after the first failure, then twenty, then forty: at 0, 10, 30 and 70.
        Assert.Equal([1, 2, 2, 3, 3, 3, 3, 4], downloads);
        Assert.Equal("0.2.0", auto.Ready);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_read_only_host_beside_a_running_agent_ha_bridge_updates_on_Restart_to_update_like_any_other()
    {
        var status = FakeHost.StatusOf(agentHaBridge: "agent-ha-bridge's daemon is running") with
        {
            Machine = new MachineInfo("host-id", "Test PC", "windows", "0.1.0", ReadOnly: "delivery.readOnly is set"),
        };
        await StartAsync(status);
        Assert.Null(auto.WhyNot());

        await auto.TickAsync();
        Assert.Null(await auto.RestartToUpdateAsync());

        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task It_checks_on_start_and_then_every_half_hour_not_every_tick()
    {
        updater.Found = null;
        await StartAsync();

        await auto.TickAsync();
        time.Advance(TimeSpan.FromMinutes(29));
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);

        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_whose_sessions_are_not_yet_read_in_full_is_not_idle()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        Assert.True(auto.Idle);

        connection.Sessions.BeginSnapshot();

        Assert.False(auto.Idle);
        await PressAsync();
        await TwoIdleTicksAsync();
        Assert.False(updater.Applied);
        // Nor hours on.
        time.Advance(TimeSpan.FromHours(7));
        await auto.TickAsync();
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Without_a_running_host_to_say_what_its_sessions_are_doing_nothing_is_installed_though_releases_are_still_found()
    {
        await StartAsync();
        // Stopped on purpose, so the app does not start it again.
        await manager.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone");

        await TwoIdleTicksAsync();

        // Found and downloaded while the host is gone, and offered for Restart to update (#800).
        Assert.Equal(1, updater.Checks);
        Assert.Equal("0.2.0", auto.Ready);
        Assert.False(updater.Applied);
        Assert.Null(auto.State.Waiting);
    }

    // #7795: a host down with no stop marker is started, but at most HostStartsAtMost times a day
    // however long the link stays down; then it stays down (#800 review kept Stops: see
    // UpdateHostRecoveryTests).
    [Fact]
    [Trait("Category", "Network")]
    public async Task The_updater_starts_a_lost_host_at_most_its_cap_however_long_the_link_is_down()
    {
        await StartAsync();
        await host.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone", TimeSpan.FromSeconds(30));

        for (var i = 0; i < 3 * 60; i++)
        {
            await DownTickAsync();
            time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.Equal(AutoUpdater.HostStartsAtMost, processes.Started.Count);
        Assert.Empty(tasks.Ran);
        Assert.Contains(log, l => l.Contains("does not answer on its pipe", StringComparison.Ordinal) && l.Contains("it stays down", StringComparison.Ordinal));
    }

    // #8992 (one VM, Dec 19): the host gone with no stop marker and every start failing must not hold updates silently.
    // Within a bound the release installs without it ("a host not running holds nothing to lose"), or Needs you is told.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_down_for_good_still_lets_the_update_install_or_says_Needs_you_within_an_hour()
    {
        InstallBetweenTurns();
        // The settle timer's ticks are recorded, not run: every tick here is DownTickAsync's, its host start run out on held.
        updaterUi = new Recording([]);
        await StartAsync();
        await host.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone", TimeSpan.FromSeconds(30));

        for (var i = 0; i < 60 && !updater.Applied && auto.State.Waiting?.StartsWith("Needs you", StringComparison.Ordinal) != true; i++)
        {
            await DownTickAsync();
            time.Advance(TimeSpan.FromMinutes(1));
        }

        Assert.True(updater.Applied || auto.State.Waiting?.StartsWith("Needs you", StringComparison.Ordinal) == true,
            $"neither installed nor Needs you after an hour; waiting: {auto.State.Waiting ?? "(none)"}");
    }

    // node-b's case (#800): the host alive, the app's link to it stuck in an attempt that never ends.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_link_stuck_while_its_host_answers_is_made_again_before_the_update_is_refused_again()
    {
        var hang = 0;
        linkConnect = async ct =>
        {
            if (Interlocked.Exchange(ref hang, 0) == 1) { await Task.Delay(Timeout.Infinite, ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        };
        await StartAsync();
        Volatile.Write(ref hang, 1);
        await host.StopAsync();
        host.Start();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected && Volatile.Read(ref hang) == 0, "the link's attempt hung", TimeSpan.FromSeconds(30));

        // Left its grace first, then made again.
        await auto.TickAsync();
        time.Advance(AutoUpdater.ConnectingGrace);
        await auto.TickAsync();

        Assert.Contains(log, l => l.Contains("the host answers on its pipe", StringComparison.Ordinal) && l.Contains("ended the link's attempt under way and started a new one", StringComparison.Ordinal));
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the link made again", TimeSpan.FromSeconds(30));
        Assert.Empty(processes.Started);
    }

    // A dev machine, Dec 14: the app's own start found its link still being made and ended it at once, cutting the start
    // short (its update report's reply with it). A link still being made is left its grace; past it, a stuck one is made again.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_link_still_being_made_is_left_its_grace_before_it_is_made_again()
    {
        var hang = 0;
        linkConnect = async ct =>
        {
            if (Interlocked.Exchange(ref hang, 0) == 1) { await Task.Delay(Timeout.Infinite, ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        };
        await StartAsync();
        // Its link dropped and its next attempt still under way, as at the app's own start.
        Volatile.Write(ref hang, 1);
        await host.StopAsync();
        host.Start();
        await Wait.UntilAsync(() => connection.State == LinkState.Connecting && Volatile.Read(ref hang) == 0, "the link's attempt under way", TimeSpan.FromSeconds(30));

        await auto.TickAsync();
        time.Advance(AutoUpdater.ConnectingGrace - TimeSpan.FromSeconds(1));
        await auto.TickAsync();

        Assert.DoesNotContain(log, l => l.Contains("ended the link's attempt under way", StringComparison.Ordinal));
        Assert.Contains(log, l => l.Contains("still being made; left to finish", StringComparison.Ordinal));
        Assert.Equal(LinkState.Connecting, connection.State);
        Assert.Contains(log, l => l.Contains(AutoUpdater.HostGone, StringComparison.Ordinal) && !l.Contains("not running, so", StringComparison.Ordinal));

        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Contains(log, l => l.Contains("ended the link's attempt under way", StringComparison.Ordinal));
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the stuck link made again", TimeSpan.FromSeconds(30));
    }

    // A grace ends with its attempt: a link that connected and later dropped gets a fresh grace, not the first one's leftover.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_later_attempt_gets_its_own_grace()
    {
        TaskCompletionSource? gate = null;
        linkConnect = async ct =>
        {
            if (Volatile.Read(ref gate) is { } g) { await g.Task.WaitAsync(ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        };
        await StartAsync();
        async Task DropAsync()
        {
            Volatile.Write(ref gate, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            await host.StopAsync();
            host.Start();
            await Wait.UntilAsync(() => connection.State == LinkState.Connecting, "the link's attempt under way", TimeSpan.FromSeconds(30));
        }
        await DropAsync();
        await auto.TickAsync();
        Volatile.Read(ref gate)!.TrySetResult();
        Volatile.Write(ref gate, null);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the link made", TimeSpan.FromSeconds(30));

        time.Advance(AutoUpdater.ConnectingGrace + TimeSpan.FromSeconds(1));
        await DropAsync();
        await auto.TickAsync();

        Assert.DoesNotContain(log, l => l.Contains("ended the link's attempt under way", StringComparison.Ordinal));
        Volatile.Read(ref gate)?.TrySetResult();
    }

    // The link may move on while the host is being asked: an attempt made since then gets its own grace, never the old one's.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_attempt_made_while_the_host_was_asked_gets_its_own_grace()
    {
        TaskCompletionSource? gate = null, probe = null;
        linkConnect = async ct =>
        {
            if (Volatile.Read(ref gate) is { } g) { await g.Task.WaitAsync(ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        };
        await StartAsync();
        async Task DropAsync()
        {
            Volatile.Write(ref gate, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
            await host.StopAsync();
            host.Start();
            await Wait.UntilAsync(() => connection.State == LinkState.Connecting, "the link's attempt under way", TimeSpan.FromSeconds(30));
        }
        await DropAsync();
        await auto.TickAsync();
        time.Advance(AutoUpdater.ConnectingGrace + TimeSpan.FromSeconds(1));
        Volatile.Write(ref probe, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        managerConnect = async ct =>
        {
            probeStarted.TrySetResult();
            if (Volatile.Read(ref probe) is { } p) { await p.Task.WaitAsync(ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        };

        var tick = auto.TickAsync();
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // While the host is asked: the old attempt connects, then the link drops into a new one.
        Volatile.Read(ref gate)!.TrySetResult();
        Volatile.Write(ref gate, null);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the link made", TimeSpan.FromSeconds(30));
        await DropAsync();
        Volatile.Read(ref probe)!.TrySetResult();
        await tick;

        Assert.DoesNotContain(log, l => l.Contains("ended the link's attempt under way", StringComparison.Ordinal));
        Volatile.Read(ref gate)?.TrySetResult();
    }

    // The same from a link that was not being made when the host was asked (its host said not running): an attempt started
    // meanwhile gets its own grace.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_attempt_started_while_a_down_link_s_host_was_asked_gets_its_own_grace()
    {
        TaskCompletionSource? gate = null, probe = null;
        var down = 0;
        linkConnect = async ct =>
        {
            if (Volatile.Read(ref down) == 1) { throw new HostNotRunningException("not running"); }
            if (Volatile.Read(ref gate) is { } g) { await g.Task.WaitAsync(ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        };
        await StartAsync();
        Volatile.Write(ref down, 1);
        await host.StopAsync();
        host.Start();
        await Wait.UntilAsync(() => connection.State == LinkState.NotRunning, "the link down", TimeSpan.FromSeconds(30));
        Volatile.Write(ref probe, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        var probeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        managerConnect = async ct =>
        {
            probeStarted.TrySetResult();
            if (Volatile.Read(ref probe) is { } p) { await p.Task.WaitAsync(ct); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct);
        };

        var tick = auto.TickAsync();
        await probeStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // While the host is asked, the link comes back, then drops into a new attempt.
        Volatile.Write(ref down, 0);
        connection.Reconnect();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the link made", TimeSpan.FromSeconds(30));
        Volatile.Write(ref gate, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
        await host.StopAsync();
        host.Start();
        await Wait.UntilAsync(() => connection.State == LinkState.Connecting, "the link's attempt under way", TimeSpan.FromSeconds(30));
        Volatile.Read(ref probe)!.TrySetResult();
        await tick;

        Assert.DoesNotContain(log, l => l.Contains("ended the link's attempt under way", StringComparison.Ordinal));
        Volatile.Read(ref gate)?.TrySetResult();
    }

    sealed class TpmChannel : IClientChannel
    {
        readonly System.Threading.Channels.Channel<ChannelEvent> events = System.Threading.Channels.Channel.CreateUnbounded<ChannelEvent>();
        public Func<Task<object>>? ReadStatus;
        public readonly System.Collections.Concurrent.ConcurrentQueue<string> Calls = new();
        public bool Finishing;
        public string PeerId => "fake";
        public string PeerName => "fake";
        public string PeerKind => "windows";
        public bool IsOpen => !Closed.IsCompleted;
        public Task Closed => events.Reader.Completion;
        public Exception? CloseReason => null;
        public System.Threading.Channels.ChannelReader<ChannelEvent> Events => events.Reader;
        public async Task<JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null)
        {
            Calls.Enqueue(op);
            object result = op switch
            {
                Ops.Hello => new HelloResult(1, new MachineInfo("fake", "fake", "windows", "0.1.0"), [HostOps.Capability]),
                HostOps.Status when ReadStatus is { } read => await read(),
                HostOps.Subscribe or HostOps.Status => FakeHost.StatusOf(),
                HostOps.ProbeHold => new ProbeHoldResult(Finishing),
                _ => throw new InvalidOperationException($"Unexpected host operation: {op}"),
            };
            return JsonSerializer.SerializeToElement(new { ok = true, result }, ProtocolJson.Options);
        }
        public async Task<(JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<JsonElement>? progress = null) =>
            (await RequestAsync(op, data, timeout, ct, progress), -1);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() { events.Writer.TryComplete(); return ValueTask.CompletedTask; }
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(0, "the host refused this account")]
    [InlineData(0, "TPM not ready (0x80090031)")]
    [InlineData(0, "TPM not ready (0x80090030) extra")]
    [InlineData(0, "tpm not ready (0x80090030)")]
    [InlineData(0, "TPM not ready (0x80090030); PATHX overflow")]
    [InlineData(0, null, true)]
    [InlineData(1, null, true)]
    [InlineData(2, null, true)]
    [InlineData(1, null)]
    [InlineData(1, "the host refused this account")]
    [InlineData(2, null)]
    [InlineData(2, "the host refused this account")]
    public async Task Accepted_installs_retain_TPM_intent_at_each_async_boundary_without_replaying_departure(int boundary, string? permanentRefusal, bool pathWarning = false)
    {
        var permanent = permanentRefusal is not null;
        string? refusal = null;
        Func<CancellationToken, Task<IClientChannel>>? blocked = null;
        var channel = new TpmChannel();
        connection = new HostConnection(ct => blocked?.Invoke(ct) ?? (refusal is { } why
            ? Task.FromException<IClientChannel>(new LocalRefusedException(why))
            : Task.FromResult<IClientChannel>(channel = new() { Finishing = boundary < 2 })), InlineDispatcher.Instance)
        { Subscribes = false, RetryDelay = TimeSpan.FromMilliseconds(100) };
        connection.Start();
        await Reached(connection.WhenConnectedAsync(), "the fake trusted link connected");
        connection.Sessions.BeginSnapshot();
        connection.Sessions.Upsert(Make.Session("s1", SessionStatus.Working));
        connection.Sessions.EndSnapshot();
        manager = new HostManager(new InstallLayout(app, host.Folder, "test"), tasks, processes,
            _ => throw new InvalidOperationException("No real host connection permitted"), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var status = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        // Event-driven: held until the finally releases it. Its deadlock guard is Wait's own watchdog (6 x Patience, 60 s of wall
        // time), so a stall that the test's pause-counted waits ride out does not trip it, and a real hang fails clearly.
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time,
            preflight: _ =>
            {
                entered.TrySetResult();
                Assert.True(release.Wait(FakeHost.Patience * Wait.Watchdog), $"the preflight hold was never released: {string.Join(" | ", log)}");
                return null;
            });
        if (boundary == 1) { channel.ReadStatus = () => { entered.TrySetResult(); return status.Task; }; }
        var press = boundary >= 2 ? NowAsync(life: TimeSpan.FromMinutes(1)) : PressAsync();
        try
        {
            if (boundary != 0)
            {
                // Reached, or the press ended without reaching it: never a wall-clock bound, which a stalled runner ran out
                // before the install got to its file check (#8317). A press that hangs before it ends at --blame-hang.
                await Task.WhenAny(entered.Task, press);
                if (!entered.Task.IsCompleted) { Assert.Fail($"the press ended before the boundary was reached: {string.Join(" | ", log)}"); }
            }
            else { await press; }
            refusal = permanent && boundary != 0 ? permanentRefusal : DeviceKeyNotReadyException.StatusDetail
                + (pathWarning ? "; PATH overflow: process length 33000" : "");
            connection.Reconnect();
            await Wait.UntilAsync(() => connection.State == LinkState.Refused, "the fake trusted link refused");
        }
        finally { release.Set(); status.TrySetException(new IOException("the status read lost its link")); }
        await press;
        if (boundary == 0 && permanent)
        {
            refusal = permanentRefusal;
            connection.Reconnect();
            await Wait.UntilAsync(() => connection.StateDetail == refusal, "permanent denial before another tick");
            blocked = ct => { entered.TrySetResult(); return new TaskCompletionSource<IClientChannel>().Task.WaitAsync(ct); };
            connection.Reconnect();
            await Reached(entered.Task, "the blocked reconnect began");
            connection.Reconnect();
            await Wait.UntilAsync(() => connection.State == LinkState.Connecting, "the denial is masked by reconnect");
            await auto.TickAsync();
        }
        Assert.Equal(permanent ? null : Press, prefs.UpdateInstallAsked);
        Assert.False(updater.Applied);
        Assert.DoesNotContain(channel.Calls, op => op is HostOps.Stop or HostOps.UpdateDepart);
        if (!permanent)
        {
            refusal = null;
            connection.Reconnect();
            await Reached(connection.WhenConnectedAsync(), "the fake trusted link connected");
            if (boundary < 2) { await auto.TickAsync(); }
            refusal = "the host refused this account";
            connection.Reconnect();
            await Wait.UntilAsync(() => connection.State == LinkState.Refused, "permanent denial after recovery");
            await auto.TickAsync();
        }
        Assert.Null(prefs.UpdateInstallAsked);
        Assert.Equal((UpdateOutcome.Refused, Press), (auto.State.Last!.Outcome, auto.State.Last.Request));

        // Awaits the handoff itself (contributor-workflow.md, Test waits); its deadlock guard is Wait's 60 s watchdog, which
        // rides out a stalled runner (#8317 saw 11 s) where the old 10 s Patience did not.
        static async Task Reached(Task task, string what)
        {
            try { await task.WaitAsync(FakeHost.Patience * Wait.Watchdog); }
            catch (TimeoutException) { Assert.Fail($"{what}: not reached within the {(FakeHost.Patience * Wait.Watchdog).TotalSeconds:F0} s watchdog"); }
        }
    }

    Func<string?, Task> RefusableLink()
    {
        string? refusal = null;
        linkConnect = ct => refusal is { } why
            ? Task.FromException<LocalChannel>(new LocalRefusedException(why))
            : LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        return async why =>
        {
            refusal = why;
            connection.Reconnect();
            await Wait.UntilAsync(() => why is null ? connection.State == LinkState.Connected && connection.Sessions.Complete
                : connection.State == LinkState.Refused && connection.StateDetail == why, "the trusted link changed");
        };
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [Trait("Category", "Network")]
    public async Task A_TPM_not_ready_link_keeps_the_accepted_install_until_the_trusted_link_recovers(bool denied, bool deniedAfterTpm)
    {
        var refuse = RefusableLink();
        await StartAsync();
        await auto.TickAsync();
        await refuse(denied ? "the host refused this account" : DeviceKeyNotReadyException.StatusDetail);

        await PressAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        if (denied)
        {
            Assert.Null(prefs.UpdateInstallAsked);
            Assert.Equal((UpdateOutcome.Refused, Press), (auto.State.Last!.Outcome, auto.State.Last.Request));
        }
        else
        {
            Assert.Equal(Press, prefs.UpdateInstallAsked);
            Assert.Equal(Press, auto.State.Request);
            Assert.Null(auto.State.Last);
        }
        if (deniedAfterTpm)
        {
            await refuse("the host refused this account");
            await auto.TickAsync();
            Assert.Null(prefs.UpdateInstallAsked);
            Assert.Equal((UpdateOutcome.Refused, Press), (auto.State.Last!.Outcome, auto.State.Last.Request));
        }
        await refuse(null);
        await TwoIdleTicksAsync();

        Assert.Equal(!denied && !deniedAfterTpm, updater.Applied);
        Assert.Equal(denied || deniedAfterTpm ? 0 : 1, host.Sent(HostOps.Stop).Count());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [Trait("Category", "Network")]
    public async Task A_TPM_deferred_install_that_recovers_while_busy_ends_on_a_later_unrelated_link_failure(bool reconnecting, bool tickAfterRecovery)
    {
        string? refusal = null;
        TaskCompletionSource? hold = null;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        linkConnect = async ct =>
        {
            if (hold is { } gate)
            {
                started.TrySetResult();
                await gate.Task.WaitAsync(ct);
            }
            if (refusal is { } why) { throw new LocalRefusedException(why); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true));
        await auto.TickAsync();
        refusal = DeviceKeyNotReadyException.StatusDetail;
        connection.Reconnect();
        await Wait.UntilAsync(() => connection.State == LinkState.Refused, "the TPM is unavailable");
        await PressAsync();
        Assert.Equal(Press, prefs.UpdateInstallAsked);

        refusal = null;
        connection.Reconnect();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the trusted link recovered while busy");
        if (tickAfterRecovery) { await auto.TickAsync(); }
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Null(auto.State.Last);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));

        if (reconnecting)
        {
            hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Reconnect();
            await started.Task.WaitAsync(FakeHost.Patience);
            connection.Reconnect();
            await Wait.UntilAsync(() => connection.State == LinkState.Connecting, "an unrelated reconnect is held");
        }
        else
        {
            refusal = "the host refused this account";
            connection.Reconnect();
            await Wait.UntilAsync(() => connection.StateDetail == refusal, "a later permanent denial");
        }
        await auto.TickAsync();

        Assert.Null(prefs.UpdateInstallAsked);
        Assert.Equal((UpdateOutcome.Refused, Press), (auto.State.Last!.Outcome, auto.State.Last.Request));
        Assert.Equal(AutoUpdater.HostGone, auto.State.Last.Reason);
        refusal = null;
        hold?.TrySetResult();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the link recovered after refusal");
        await GoIdleAsync("s1");
        await TwoIdleTicksAsync();
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_TPM_fault_during_the_last_file_scan_defers_the_accepted_install_but_other_refusals_end_it(bool tpm)
    {
        var refuse = RefusableLink();
        await StartAsync();
        await auto.TickAsync();
        var scanned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var scans = 0;
        preflight = () =>
        {
            if (Interlocked.Increment(ref scans) == 2)
            {
                scanned.TrySetResult();
                if (!release.Wait(FakeHost.Patience)) { throw new TimeoutException("the held file scan was not released"); }
            }
            return null;
        };
        var press = PressAsync();
        try
        {
            await scanned.Task.WaitAsync(FakeHost.Patience);
            await refuse(tpm ? DeviceKeyNotReadyException.StatusDetail : "the host refused this account");
        }
        finally { release.Set(); }
        await press;

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal(tpm ? Press : null, prefs.UpdateInstallAsked);
        if (tpm) { Assert.Null(auto.State.Last); }
        else { Assert.Equal((UpdateOutcome.Refused, Press), (auto.State.Last!.Outcome, auto.State.Last.Request)); }
        await refuse(null);
        await TwoIdleTicksAsync();
        Assert.Equal(tpm, updater.Applied);
        Assert.Equal(tpm ? 1 : 0, host.Sent(HostOps.Stop).Count());
    }

    async Task<TaskCompletionSource<string?>> HoldTpmReconnectAsync(bool updateNow = false, bool reconnect = true)
    {
        var refused = false;
        var hold = false;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        linkConnect = async ct =>
        {
            if (hold)
            {
                started.TrySetResult();
                if (await release.Task.WaitAsync(ct) is { } why) { throw new LocalRefusedException(why); }
            }
            else if (refused) { throw new LocalRefusedException(DeviceKeyNotReadyException.StatusDetail); }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        };
        await StartAsync();
        await auto.TickAsync();
        refused = true;
        connection.Reconnect();
        await Wait.UntilAsync(() => connection.State == LinkState.Refused, "the TPM is unavailable");
        if (updateNow) { await NowAsync(life: TimeSpan.FromMinutes(1)); }
        else { await PressAsync(); }
        Assert.Equal(Press, prefs.UpdateInstallAsked);

        hold = true;
        if (!reconnect) { return release; }
        connection.Reconnect();
        await started.Task.WaitAsync(FakeHost.Patience);
        // Cancel an in-flight retry, not the delay after the TPM refusal.
        connection.Reconnect();
        await Wait.UntilAsync(() => connection.State == LinkState.Connecting, "the trusted retry is reconnecting");
        return release;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_TPM_deferred_install_survives_Check_during_reconnect_but_not_a_permanent_denial(bool denied)
    {
        var release = await HoldTpmReconnectAsync();

        await auto.Ask(UpdateAskKind.Check, Again);

        Assert.Equal(LinkState.Connecting, connection.State);
        Assert.Null(prefs.UpdateCheckAsked);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Equal(Press, auto.State.Request);
        Assert.Null(auto.State.Last);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));

        release.SetResult(denied ? "the host refused this account" : null);
        await Wait.UntilAsync(() => denied ? connection.State == LinkState.Refused
            : connection.State == LinkState.Connected && connection.Sessions.Complete, "the trusted retry completed");
        await TwoIdleTicksAsync();

        Assert.Equal(!denied, updater.Applied);
        Assert.Equal(denied ? 0 : 1, host.Sent(HostOps.Stop).Count());
        if (denied)
        {
            Assert.Null(prefs.UpdateInstallAsked);
            Assert.Equal((UpdateOutcome.Refused, Press), (auto.State.Last!.Outcome, auto.State.Last.Request));
        }
        else
        {
            Assert.Equal(Press, prefs.UpdateRequest);
            Assert.True(prefs.UpdateHandedOver);
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_TPM_reconnect_deferral_does_not_outlive_its_request()
    {
        var release = await HoldTpmReconnectAsync(updateNow: true, reconnect: true);
        await auto.TickAsync();
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.Null(auto.State.Last);

        await auto.Ask(UpdateAskKind.Install, Again);

        Assert.Null(prefs.UpdateInstallAsked);
        Assert.Equal((UpdateOutcome.Refused, Again), (auto.State.Last!.Outcome, auto.State.Last.Request));
        Assert.Equal(AutoUpdater.HostGone, auto.State.Last.Reason);
        release.SetResult(null);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the trusted link recovered");
        await TwoIdleTicksAsync();
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_TPM_deferred_install_does_not_strand_a_Check_or_background_download()
    {
        var refuse = RefusableLink();
        await StartAsync();
        await refuse(DeviceKeyNotReadyException.StatusDetail);
        await PressAsync();
        Assert.Equal("0.2.0", auto.Pending);
        Assert.Equal(1, updater.Downloads);

        await AskedAsync(UpdateAskKind.Check, Again);

        Assert.Null(prefs.UpdateCheckAsked);
        Assert.Equal("0.2.0", auto.Pending);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_cancelled_reattach_reconnects_and_reconciles_full_session_ids_before_becoming_complete(bool patches)
    {
        const string kept = "b65e202d-161a-4a56-a377-000000000001";
        const string gone = "b65e202d-161a-4a56-a377-000000000002";
        const string added = "b65e202d-161a-4a56-a377-000000000003";
        if (patches)
        {
            host.Instance = "the-same-host-run";
            host.Capabilities.Add(AgentBridge.Protocol.Capabilities.SessionsPatch);
        }
        var hung = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connects = 0;
        linkConnect = async ct =>
        {
            if (Interlocked.Increment(ref connects) == 2)
            {
                hung.TrySetResult();
                // A cancelled await can unwind and dispose its registration before that callback runs.
                try { await Task.Delay(Timeout.Infinite, ct); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { cancelled.TrySetResult(); throw; }
            }
            return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromSeconds(1), ct);
        };
        await StartAsync(null, Make.Session(kept), Make.Session(gone));
        connection.Reconnect();
        await hung.Task.WaitAsync(FakeHost.Patience);
        await host.SendAsync(Events.SessionRemove, new SessionRemoved(gone));
        await host.SendAsync(Events.SessionUpsert, Make.Session(added));
        var synced = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.HoldSynced = synced;
        var probed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        managerConnect = async ct =>
        {
            probed.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            throw new InvalidOperationException("the cancelled probe must not finish");
        };
        try
        {
            var tick = auto.TickAsync();
            await probed.Task.WaitAsync(FakeHost.Patience);
            time.Advance(TimeSpan.FromSeconds(10));
            await tick.WaitAsync(TimeSpan.FromSeconds(20));
            await cancelled.Task.WaitAsync(FakeHost.Patience);
            await Wait.UntilAsync(() => connection.Sessions.Get(added) is not null, "the reconciled session");

            Assert.False(connection.Sessions.Complete);
            Assert.False(updater.Applied);
            synced.TrySetResult();
            await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the reconciled snapshot whole");
            Assert.Equal(new[] { kept, added }.Order(), connection.Sessions.All.Select(s => s.Id).Order());
            Assert.Null(connection.Sessions.Get(gone));
            Assert.Equal(3, connects);
            Assert.Empty(processes.Started);
            Assert.Empty(tasks.Ran);
            Assert.Contains(log, l => l.Contains("re-attaching to the host was cancelled", StringComparison.Ordinal));
        }
        finally { synced.TrySetResult(); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_refusal_that_lasts_is_logged_every_hour_and_re_attaching_no_more_often()
    {
        await StartAsync();
        await host.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone", TimeSpan.FromSeconds(30));
        // Stopped by someone, so the app does not start it (#7795) and the refusal lasts.
        Directory.CreateDirectory(manager.Layout.ProfileFolder);
        File.WriteAllText(Path.Combine(manager.Layout.ProfileFolder, HostLauncherContract.StopMarker), "");

        for (var i = 0; i < 121; i++)
        {
            await auto.TickAsync();
            time.Advance(TimeSpan.FromMinutes(1));
        }

        // At 0, 60 and 120 minutes; re-attaching (at 0, 1, 3, 7, 15, 31, 61 and 91) at 0 and 61.
        Assert.Equal(3, log.Count(l => l.Contains($"not installing updates: {AutoUpdater.HostGone}", StringComparison.Ordinal)));
        Assert.Equal(2, log.Count(l => l.Contains("does not answer on its pipe", StringComparison.Ordinal)));
    }

    // #800 review: a connected host whose sessions are never read in full held the update with
    // nothing said. However long that lasts, a device's Install waits for it (#516), and past six
    // hours it is told as "Needs you".
    [Fact]
    [Trait("Category", "Network")]
    public async Task Sessions_never_read_in_full_are_told_as_the_machine_holding_the_update_and_a_press_stays_queued()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Pending);
        connection.Sessions.BeginSnapshot();
        await AskedAsync(UpdateAskKind.Install, "5e1f0c2a-7d3b-4c9e-8a61-0f2b3c4d5e6f");

        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(AutoUpdater.SessionsUnread, auto.State.Waiting);

        time.Advance(AutoUpdater.WaitAtMost);
        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.StartsWith("Needs you: the update to 0.2.0", auto.State.Waiting);
        Assert.EndsWith(AutoUpdater.SessionsUnread, auto.State.Waiting);
        Assert.Contains(log, l => l.Contains("Needs you", StringComparison.Ordinal) && l.Contains(AutoUpdater.SessionsUnread, StringComparison.Ordinal));
        Assert.Equal("5e1f0c2a-7d3b-4c9e-8a61-0f2b3c4d5e6f", auto.State.Request);
    }

    // GitHub's limit as the machine's ReleaseDiscovery says it (#530), with GitHub's reset.
    static ReleaseDiscoveryException Limited(DateTimeOffset retryAt) =>
        new("GitHub is limiting how often this network can check for updates.", retryAt, limited: true);

    const string HeldCheckReason = "the release feed's rate limit refused the check; checking again soon";

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_new_app_held_check_keeps_the_reason_recognised_by_an_already_installed_PWA()
    {
        // The same vector drives the frozen old-PWA action selection in update.test.mjs.
        var expected = JsonSerializer.Deserialize<UpdateState>(File.ReadAllText(
            Path.Combine(AppContext.BaseDirectory, "fixtures", "updates", "held-check.json")), ProtocolJson.Options)!;
        await StartAsync();
        await AskedAsync(UpdateAskKind.Check, "available");
        time.Advance(AutoUpdater.CheckEvery);
        updater.CheckFails = Limited(time.GetUtcNow().AddMinutes(45));

        await AskedAsync(UpdateAskKind.Check, "held");

        Assert.Equal(expected.Available, auto.State.Available);
        Assert.Equal(expected.Last!.Outcome, auto.State.Last!.Outcome);
        Assert.Equal(expected.Last.Reason, auto.State.Last.Reason);
        Assert.Null(auto.State.Last.Code);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_held_check_reports_plain_retry_words_and_logs_its_deadline_in_UTC()
    {
        updater.Found = null;
        var reset = time.GetUtcNow().AddMinutes(45);
        updater.CheckFails = Limited(reset);
        await StartAsync();

        await auto.TickAsync();

        Assert.Equal(HeldCheckReason, auto.State.Last!.Reason);
        Assert.Contains(log, l => l.Contains(reset.ToUniversalTime().ToString("O"), StringComparison.Ordinal));
        time.Advance(TimeSpan.FromMinutes(2));
        await AskedAsync(UpdateAskKind.Check);
        Assert.Equal(HeldCheckReason, auto.State.Last!.Reason);
        Assert.Equal(1, updater.Checks);
    }

    [Fact]
    public async Task A_held_download_has_no_machine_local_retry_clock()
    {
        var observed = new ObservedUpdater(updater, time);
        await observed.CheckAsync();
        updater.DownloadFails = new IOException("the connection was reset");
        await Assert.ThrowsAsync<IOException>(() => observed.DownloadAsync(_ => { }));

        var heldDownload = await Assert.ThrowsAsync<DownloadHeldException>(() => observed.DownloadAsync(_ => { }));

        Assert.Equal("downloading 0.2.0 failed just now; trying again soon", heldDownload.Message);
        Assert.Equal(1, updater.Downloads);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_retry_hold_has_no_machine_local_retry_clock()
    {
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        prefs = prefs with { UpdateFailures = 3, UpdateRetryAt = time.GetUtcNow().AddMinutes(40) };

        await auto.TickAsync();

        Assert.Equal("update failed; trying again soon, or at Restart to update", auto.State.Waiting);
        Assert.False(updater.Applied);
    }

    // GitHub's API, answering the release list as a test says.
    sealed class FakeGitHub(Func<HttpResponseMessage> answer) : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Answer = answer;
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            return Task.FromResult(Answer());
        }
    }

    // #709 review (M1): GitHub's list comes through ReleaseDiscovery, whose limit the hold did not
    // know, so the checks went on every half hour and the devices never heard when the next one
    // was. A fake GitHub's 403, through the real ReleaseDiscovery, to the update state.
    [Fact]
    [Trait("Category", "Network")]
    public async Task GitHubs_limit_as_release_discovery_says_it_holds_the_checks_until_its_reset_and_tells_the_devices_when()
    {
        updater.Found = null;
        var reset = DateTimeOffset.FromUnixTimeSeconds((time.GetUtcNow() + TimeSpan.FromMinutes(45)).ToUnixTimeSeconds());
        using var github = new FakeGitHub(() => new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            Headers = { { "X-RateLimit-Remaining", "0" }, { "X-RateLimit-Reset", reset.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) } },
        });
        using var discovery = new ReleaseDiscovery(Path.Combine(app, "discovery"), github, time, random: () => 0);
        updater.Asks = () => discovery.ReleasesAsync(ReleaseDiscovery.ReleasesUrl("https://github.com/danswett/agent-bridge"), CancellationToken.None);
        await StartAsync();

        await auto.TickAsync();

        Assert.Equal(1, updater.Checks);
        Assert.Equal(UpdateOutcome.Failed, auto.State.Last!.Outcome);
        Assert.Equal(HeldCheckReason, auto.State.Last.Reason);

        // Not at the next half hour: at GitHub's reset.
        time.Advance(TimeSpan.FromMinutes(44));
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal((2, 2), (updater.Checks, github.Requests));
    }

    // #800: node-b's app lost its link to a live host and sat on an old release for ~20 h, one log
    // line saying so. Since #516 nothing is forced, but the owner is told, once a day.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_update_the_lost_host_holds_past_six_hours_is_told_to_the_owner_then_and_not_before_and_again_only_daily()
    {
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Pending);
        await manager.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone");

        for (var i = 0; i < 6 * 60 - 2; i++)
        {
            time.Advance(TimeSpan.FromMinutes(1));
            await auto.TickAsync();
        }
        Assert.DoesNotContain(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        Assert.Null(auto.State.Waiting);

        time.Advance(TimeSpan.FromMinutes(2));
        await auto.TickAsync();
        var told = Assert.Single(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        Assert.Contains("the update to 0.2.0 has waited since", told);
        Assert.Contains(AutoUpdater.HostGone, told);
        Assert.StartsWith("Needs you: the update to 0.2.0", auto.State.Waiting);
        // Idle, not Waiting: nothing installs by itself, and devices keep their Install.
        Assert.Equal(UpdatePhase.Idle, auto.State.Phase);

        for (var i = 0; i < 23; i++)
        {
            time.Advance(TimeSpan.FromHours(1));
            await auto.TickAsync();
        }
        Assert.Single(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        time.Advance(TimeSpan.FromHours(1));
        await auto.TickAsync();
        Assert.Equal(2, log.Count(l => l.Contains("Needs you", StringComparison.Ordinal)));
        Assert.False(updater.Applied);
    }

    // SRE on #719: a person who never restarts goes as stale as a machine that is stuck, so a
    // release downloaded and waiting for Restart to update past six hours is told too, daily.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_downloaded_update_not_restarted_into_for_six_hours_is_told_as_Needs_you_daily_and_never_installed()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Idle));
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Ready);

        time.Advance(AutoUpdater.WaitAtMost - TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Null(auto.State.Waiting);
        Assert.DoesNotContain(log, l => l.Contains("Needs you", StringComparison.Ordinal));

        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal($"Needs you: the update to 0.2.0 has waited since {Make.T0.ToLocalTime():g} because {AutoUpdater.WaitsForRestart}", auto.State.Waiting);
        Assert.Single(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        Assert.Equal((UpdatePhase.Idle, "0.2.0"), (auto.State.Phase, auto.State.Available));

        for (var i = 0; i < 23; i++)
        {
            time.Advance(TimeSpan.FromHours(1));
            await auto.TickAsync();
        }
        Assert.Single(log, l => l.Contains("Needs you", StringComparison.Ordinal));
        time.Advance(TimeSpan.FromHours(1));
        await auto.TickAsync();
        Assert.Equal(2, log.Count(l => l.Contains("Needs you", StringComparison.Ordinal)));
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    // A newer release found since the one downloaded, whose own download keeps failing: the
    // reminder says so, never that a release the banner no longer offers waits for Restart.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_newer_release_whose_download_keeps_failing_is_told_as_such_past_six_hours()
    {
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Ready);
        updater.Found = "0.3.0";
        updater.Ready = null;
        updater.DownloadFails = new IOException("the connection was reset");
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();
        Assert.Null(auto.Ready);

        time.Advance(AutoUpdater.WaitAtMost);
        await auto.TickAsync();

        Assert.StartsWith("Needs you: the update to 0.3.0", auto.State.Waiting);
        Assert.EndsWith(AutoUpdater.DownloadFailing, auto.State.Waiting);
    }

    // #923 review, under #516: another profile running from here keeps the update from the person
    // (Restart to update would refuse), and says so as "Needs you"; once it stops, nothing installs
    // by itself, and the reminder says the update waits for Restart.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_overdue_update_another_profile_holds_is_told_as_Needs_you_and_nothing_installs_once_it_stops()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        others = "another profile's host (pid 77) runs from this installation";
        time.Advance(AutoUpdater.WaitAtMost);
        await auto.TickAsync();
        Assert.StartsWith("Needs you: the update to 0.2.0", auto.State.Waiting);
        Assert.EndsWith(others, auto.State.Waiting);

        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.EndsWith(others, auto.State.Waiting);

        others = null;
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.EndsWith(AutoUpdater.WaitsForRestart, auto.State.Waiting);
        time.Advance(TimeSpan.FromHours(1));
        await auto.TickAsync();
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    // #934: a check from Settings that succeeds during a rate-limit hold ends it: a device's Check
    // is not answered with the old failure, and the schedule runs on from that check.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_from_Settings_that_succeeds_during_a_rate_limit_hold_ends_it()
    {
        shared = new ObservedUpdater(updater, time);
        updater.Found = null;
        await StartAsync();
        updater.CheckFails = Limited(time.GetUtcNow() + TimeSpan.FromHours(2));
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        updater.CheckFails = null;
        updater.Found = "0.2.0";

        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal("0.2.0", await shared.CheckAsync());
        time.Advance(TimeSpan.FromMinutes(5));
        await AskedAsync(UpdateAskKind.Check, "7a8b9c0d-1e2f-4a3b-8c4d-5e6f7a8b9c0d");

        Assert.NotEqual("7a8b9c0d-1e2f-4a3b-8c4d-5e6f7a8b9c0d", prefs.LastUpdate?.Request);
        Assert.Equal(3, updater.Checks);
        Assert.Equal("0.2.0", auto.State.Available);
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();
        Assert.Equal(4, updater.Checks);
    }

    // #927: a check from Settings answered from a copy of the release list older than the refusal
    // (the CDN's, or the machine's shared one) is not the feed answering again: the hold stands.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_from_Settings_answered_by_a_cached_list_older_than_a_rate_limit_hold_does_not_end_it()
    {
        shared = new ObservedUpdater(updater, time);
        updater.Found = null;
        await StartAsync();
        var refused = time.GetUtcNow();
        updater.CheckFails = Limited(refused + TimeSpan.FromHours(2));
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        updater.CheckFails = null;
        updater.Found = "0.2.0";
        updater.DiscoveredAt = refused - TimeSpan.FromMinutes(3);

        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal("0.2.0", await shared.CheckAsync());
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();

        Assert.Equal(2, updater.Checks);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_rate_limit_reset_five_minutes_away_is_retried_then_even_after_a_press_just_before_it()
    {
        updater.Found = null;
        await StartAsync();
        updater.CheckFails = Limited(time.GetUtcNow() + TimeSpan.FromMinutes(5));
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        updater.CheckFails = null;

        time.Advance(TimeSpan.FromMinutes(4));
        await AskedAsync(UpdateAskKind.Check, "0c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f");
        Assert.Equal(1, updater.Checks);
        Assert.Equal((UpdateOutcome.Failed, "0c1d2e3f-4a5b-4c6d-8e7f-9a0b1c2d3e4f"), (prefs.LastUpdate!.Outcome, prefs.LastUpdate.Request));
        Assert.Equal(HeldCheckReason, prefs.LastUpdate.Reason);

        // Over at its end: a check then that fails for anything else leaves the next to CheckEvery.
        updater.CheckFails = new HttpRequestException("No such host is known.");
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        time.Advance(AutoUpdater.CheckEvery - TimeSpan.FromMinutes(2));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(3, updater.Checks);
    }

    // #923 review: a reset under CheckAgainAfter away, and a press at it, was answered from the
    // cached failure, and the feed was not asked for CheckEvery more.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_pressed_as_a_short_rate_limit_hold_ends_asks_the_feed_rather_than_the_cached_failure()
    {
        updater.Found = null;
        await StartAsync();
        updater.CheckFails = Limited(time.GetUtcNow() + TimeSpan.FromSeconds(30));
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        updater.CheckFails = null;

        time.Advance(TimeSpan.FromSeconds(30));
        await AskedAsync(UpdateAskKind.Check, "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d");

        Assert.Equal(2, updater.Checks);
        Assert.Equal((UpdateOutcome.Current, "1a2b3c4d-5e6f-4a7b-8c9d-0e1f2a3b4c5d"), (prefs.LastUpdate!.Outcome, prefs.LastUpdate.Request));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Checks_the_feeds_rate_limit_refused_back_off_and_say_why()
    {
        updater.CheckFails = new HttpRequestException("Response status code does not indicate success: 403 (rate limit exceeded).", null, System.Net.HttpStatusCode.Forbidden);
        updater.Found = null;
        await StartAsync();

        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        Assert.Equal(UpdateOutcome.Failed, auto.State.Last!.Outcome);
        Assert.Equal(HeldCheckReason, auto.State.Last.Reason);

        // Not at the next half hour: an hour, then two, and never longer.
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        time.Advance(AutoUpdater.CheckBackoffAtMost - TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(3, updater.Checks);
        time.Advance(AutoUpdater.CheckBackoffAtMost);
        await auto.TickAsync();
        Assert.Equal(4, updater.Checks);

        // The feed's own word on when to ask again is taken, and success ends the backoff.
        time.Advance(AutoUpdater.CheckBackoffAtMost);
        updater.CheckFails = Limited(time.GetUtcNow() + TimeSpan.FromMinutes(45));
        await auto.TickAsync();
        Assert.Equal(5, updater.Checks);
        updater.CheckFails = null;
        time.Advance(TimeSpan.FromMinutes(44));
        await auto.TickAsync();
        Assert.Equal(5, updater.Checks);
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(6, updater.Checks);
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();
        Assert.Equal(7, updater.Checks);
    }

    [Theory]
    [InlineData(UpdateOutcome.Current)]
    [InlineData(UpdateOutcome.Failed)]
    [Trait("Category", "Network")]
    public async Task A_background_rate_limit_preserves_current_but_still_reports_a_real_failed_update(UpdateOutcome outcome)
    {
        updater.Found = null;
        await StartAsync();
        await AskedAsync(UpdateAskKind.Check, "current-check");
        prefs = prefs with { LastUpdate = prefs.LastUpdate! with { Outcome = outcome, Request = null } };
        time.Advance(AutoUpdater.CheckEvery);
        updater.CheckFails = Limited(time.GetUtcNow().AddMinutes(30));
        await auto.TickAsync();
        Assert.Equal(outcome, auto.State.Last!.Outcome);
        if (outcome == UpdateOutcome.Failed) { Assert.Equal(HeldCheckReason, auto.State.Last.Reason); }
        time.Advance(TimeSpan.FromMinutes(29));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
    }

    [Theory]
    [InlineData(UpdateOutcome.Current, false)]
    [InlineData(UpdateOutcome.Current, true)]
    [InlineData(UpdateOutcome.Failed, false)]
    [Trait("Category", "Network")]
    public async Task A_pressed_rate_limited_check_reports_refusal_only_while_no_newer_release_is_known(UpdateOutcome outcome, bool newer)
    {
        updater.Found = null;
        await StartAsync();
        await AskedAsync(UpdateAskKind.Check, "current");
        prefs = prefs with { LastUpdate = prefs.LastUpdate! with { Outcome = outcome } };
        if (newer)
        {
            updater.Found = "0.2.0";
            time.Advance(AutoUpdater.CheckAgainAfter);
            await AskedAsync(UpdateAskKind.Check, "newer");
        }
        time.Advance(AutoUpdater.CheckEvery);
        var retry = time.GetUtcNow().AddMinutes(30);
        updater.CheckFails = Limited(retry);
        foreach (var kind in new[] { UpdateAskKind.Check, UpdateAskKind.Install, UpdateAskKind.Check })
        {
            var request = Guid.NewGuid().ToString();
            var previous = auto.State.Last;
            await AskedAsync(kind, request);
            if (kind == UpdateAskKind.Install)
            {
                Assert.Equal(request, auto.State.Request);
                Assert.Equal(request, prefs.UpdateInstallAsked);
                Assert.Equal(previous, auto.State.Last);
            }
            else
            {
                Assert.Equal((!newer && outcome == UpdateOutcome.Current ? UpdateOutcome.Refused : UpdateOutcome.Failed, request), (auto.State.Last!.Outcome, auto.State.Last.Request));
                Assert.Equal(HeldCheckReason, auto.State.Last.Reason);
            }
            Assert.Equal(newer ? "0.2.0" : null, auto.State.Available);
        }
        Assert.Equal(newer ? 3 : 2, updater.Checks);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_restarted_current_machine_answers_consecutive_held_checks_as_refused()
    {
        updater.Found = null;
        var retry = time.GetUtcNow().AddMinutes(30);
        updater.CheckFails = Limited(retry);
        prefs = prefs with { LastUpdate = new UpdateResult { Outcome = UpdateOutcome.Current, From = updater.InstalledVersion, At = time.GetUtcNow().AddHours(-1) } };
        var observed = new ObservedUpdater(updater, time);
        shared = observed;
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal(UpdateOutcome.Current, prefs.LastUpdate!.Outcome);
        foreach (var request in new[] { Press, "7bdc8aaa-294b-4b23-bda8-bbb8c03a0906" })
        {
            await AskedAsync(UpdateAskKind.Check, request);
            Assert.Equal((UpdateOutcome.Refused, request), (auto.State.Last!.Outcome, auto.State.Last.Request));
            Assert.Equal((UpdateOutcome.Refused, request), (prefs.LastUpdate!.Outcome, prefs.LastUpdate.Request));
            Assert.Equal(HeldCheckReason, auto.State.Last.Reason);
            Assert.Null(observed.CheckedAt);
            Assert.Null(auto.State.Available);
        }
        Assert.Equal(1, updater.Checks);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_rate_limited_check_right_after_an_update_leaves_the_update_for_the_devices_to_see()
    {
        updater.CheckFails = new HttpRequestException("Response status code does not indicate success: 403 (rate limit exceeded).", null, System.Net.HttpStatusCode.Forbidden);
        prefs = prefs with { LastUpdate = new UpdateResult { Outcome = UpdateOutcome.Updated, From = "0.0.9", To = "0.1.0", Request = "r1", At = time.GetUtcNow() } };
        await StartAsync();

        await auto.TickAsync();

        Assert.Equal(1, updater.Checks);
        Assert.Equal((UpdateOutcome.Updated, "r1"), (prefs.LastUpdate!.Outcome, prefs.LastUpdate.Request));
        Assert.Equal(UpdateOutcome.Updated, auto.State.Last!.Outcome);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Restart_to_update_is_refused_while_another_profile_runs_from_the_installation()
    {
        await StartAsync();
        await auto.TickAsync();
        others = "another profile's host (pid 77) runs from this installation";

        Assert.Equal(others, await auto.RestartToUpdateAsync());

        Assert.False(updater.Applied);
        // This profile's own host, by its own word, is not counted as another's.
        Assert.Equal(4242, othersAskedFor);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal("0.2.0", auto.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_replaced_since_it_was_downloaded_does_not_stop_the_host()
    {
        await StartAsync();
        var finishing = true;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(finishing, finishing ? "Codex's app-server is still finishing" : null));
        await PressAsync();
        Assert.Equal("0.2.0", auto.Pending);

        // Settings checked meanwhile and found another release, not yet downloaded.
        updater.Ready = null;
        finishing = false;
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Null(auto.Pending);

        // Then checked and downloaded again, and installed.
        await TwoIdleTicksAsync();
        Assert.True(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_replaced_during_the_last_checks_does_not_stop_the_host()
    {
        await StartAsync();
        await auto.TickAsync();
        // Settings checks during the last of the checks and finds another release.
        othersProbe = () => { updater.Ready = null; return null; };

        Assert.Contains("the newest is being downloaded now", await auto.RestartToUpdateAsync());

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        // Checked for and downloaded again at once, to be offered again.
        await Wait.UntilAsync(() => updater.Downloads == 2 && auto.Ready == "0.2.0", "the release downloaded again");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_failed_install_brings_the_host_back_and_keeps_the_release_offered_for_the_person_to_try_again()
    {
        await StartAsync();
        // The host the failed install stopped is started again, as its launcher would.
        processes.OnStart = () => host.Start();
        updater.ApplyFails = new InvalidOperationException("Update.exe is missing");

        await auto.TickAsync();
        Assert.Equal("installing 0.2.0 failed: Update.exe is missing", await auto.RestartToUpdateAsync());

        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Single(processes.Started);
        Assert.False(manager.UpdateUnderWay);
        // Still downloaded, so still offered: tried again only when the person presses again.
        Assert.Equal(("0.2.0", "0.2.0"), (auto.Pending, auto.Ready));
        Assert.Null(prefs.UpdatedFrom);
        // Said to the devices, though none of them asked for it: the old release still runs.
        Assert.Equal((UpdateOutcome.Failed, "Update.exe is missing", (string?)null), (prefs.LastUpdate!.Outcome, prefs.LastUpdate.Reason, prefs.LastUpdate.Request));
        Assert.Equal("installing", prefs.LastUpdate.Step);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the host back");
        var checks = updater.Checks;
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(checks, updater.Checks);
        Assert.Single(host.Sent(HostOps.Stop));
        // Copilot on #8730: the failure stays shown between presses; a new press is newer than it.
        var zone = TimeZoneInfo.Utc;
        Assert.Equal(UpdateStatusKind.CouldNotSwitch, UpdateStatus.From(auto.State, time.GetUtcNow(), zone)!.Kind);

        updater.ApplyFails = null;
        UpdateStatusLine? during = null;
        updater.OnApply = () => during = UpdateStatus.From(auto.State, time.GetUtcNow(), zone);
        Assert.Null(await auto.RestartToUpdateAsync());
        Assert.True(updater.Applied);
        Assert.NotEqual(UpdateStatusKind.CouldNotSwitch, during!.Kind);
    }

    // Copilot on #8730: a tick's failed check behind a waiting press is newer than it but not its result; the press still shows under way.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_press_waiting_behind_a_failing_check_still_shows_as_under_way()
    {
        await StartAsync();
        await auto.TickAsync();
        updater.CheckFails = new HttpRequestException("rate limited", null, System.Net.HttpStatusCode.TooManyRequests);
        updater.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        time.Advance(AutoUpdater.CheckEvery);
        var tick = auto.TickAsync();
        await Wait.UntilAsync(() => updater.Checks == 2, "the check under way");
        UpdateStatusLine? during = null;
        updater.OnApply = () => during = UpdateStatus.From(auto.State, time.GetUtcNow(), TimeZoneInfo.Utc);
        var restart = auto.RestartToUpdateAsync();
        updater.CheckGate.TrySetResult();
        await tick;
        Assert.Equal(UpdateOutcome.Failed, prefs.LastUpdate?.Outcome);
        Assert.Null(await restart.WaitAsync(FakeHost.Patience));
        Assert.True(updater.Applied);
        Assert.NotEqual(UpdateStatusKind.CouldNotSwitch, during!.Kind);
    }

    // A host slow to go: its pipe still answers after it was asked to stop, until the test lets it
    // go. It went by itself 400 ms on, which a stalled runner could reach before the test's step
    // meant to come between. Asked completes when it has been asked.
    (Task Asked, Action LetGo) HeldStop()
    {
        var asked = new TaskCompletionSource();
        var go = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.On(HostOps.Stop, data =>
        {
            asked.TrySetResult();
            _ = Task.Run(async () => { await go.Task; await host.StopAsync(); });
            return new { stopping = true };
        });
        return (asked.Task, () => go.TrySetResult());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Quitting_while_the_host_stops_for_an_update_applies_nothing_and_starts_the_host_again_once_it_has_stopped()
    {
        await StartAsync();
        processes.OnStart = () => host.Start();
        var (stopAsked, letGo) = HeldStop();
        await auto.TickAsync();

        var tick = Task.Run(() => auto.RestartToUpdateAsync());
        await stopAsked;
        // What App.Quit does on its way out, at the worst moment (off the test's own context, which
        // the fake host's pipe loops run on): it takes the stop under way, then waits for it.
        var quit = Task.Run(() => manager.Quit(TimeSpan.FromSeconds(10), log.Add));
        await Wait.UntilAsync(() => !manager.UpdateUnderWay, "the quit to begin");
        letGo();
        await quit;
        await tick;

        Assert.False(updater.Applied);
        Assert.True(processes.Started.Count == 1, string.Join("\n", log));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.False(manager.UpdateUnderWay);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the host back");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Settings_Restart_to_update_pressed_while_the_banners_installs_is_refused_and_leaves_it_alone()
    {
        await StartAsync();
        var (stopAsked, letGo) = HeldStop();
        await auto.TickAsync();

        var restart = Task.Run(() => auto.RestartToUpdateAsync());
        await stopAsked;
        // Settings' Restart to update, meanwhile.
        var second = false;
        await Assert.ThrowsAsync<UpdateUnderWayException>(() => manager.StopAndApplyAsync(() => second = true, () => second = true));
        letGo();
        Assert.Null(await restart);

        Assert.False(second);
        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal("0.1.0", prefs.UpdatedFrom);
    }

    // Copilot on 569b7e40 (r4487830884): Settings' checks and downloads do not wait for Restart to
    // update, so one could replace the package while the host stopped for it, and Velopack applied
    // the replacement, not the release the person chose, with the chosen one's notes recorded.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_package_replaced_while_the_host_stops_for_Restart_to_update_is_not_applied_and_the_banner_offers_the_new_one()
    {
        await StartAsync();
        processes.OnStart = () => host.Start();
        var (stopAsked, letGo) = HeldStop();
        await auto.TickAsync();
        var banner = AppUpdateViewModel.For(auto);
        Assert.Equal("0.2.0", banner.Version);

        var press = Task.Run(() => banner.RestartAsync(_ => Task.FromResult(true)));
        await stopAsked;
        // Settings' check finds 0.3.0 and downloads it, meanwhile.
        updater.Found = "0.3.0";
        updater.Ready = "0.3.0";
        letGo();
        await press;

        Assert.False(updater.Applied);
        Assert.Single(processes.Started);
        Assert.Equal(((string?)null, (string?)null), (prefs.UpdatedFrom, prefs.UpdateNotes));
        Assert.Null(prefs.LastUpdate);
        banner.Changed();
        Assert.Equal(("0.3.0", true), (banner.Version, banner.CanRestart));
        Assert.Equal(AppUpdateViewModel.DidNotInstall("the update downloaded changed while the host stopped (0.2.0 is no longer the one ready): 0.3.0 is ready now, so choose Restart to update again", again: true), banner.Message);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the host back");
    }
    // Updater robustness (owner, Nov 23: a machine failed 8040 -> 8050 when 8051 landed minutes later). A download or an
    // apply under way completes: a newer release found meanwhile (Settings' check, a tick's) is not looked for until
    // it has finished, so it can neither replace the package being applied nor leave the install to abort or restart.
    // The newer one is checked for afterwards.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_newer_release_found_by_Settings_while_the_host_stops_does_not_abort_the_install_being_applied()
    {
        shared = new ObservedUpdater(updater, time);
        // As Velopack's: a check that finds another release drops the one downloaded.
        updater.CheckDropsReady = true;
        await StartAsync();
        processes.OnStart = () => host.Start();
        var (stopAsked, letGo) = HeldStop();
        await auto.TickAsync();
        var banner = AppUpdateViewModel.For(auto);
        Assert.Equal("0.2.0", banner.Version);
        var checks = updater.Checks;

        var press = Task.Run(() => banner.RestartAsync(_ => Task.FromResult(true)));
        await stopAsked;
        updater.Found = "0.3.0";
        var seen = await shared.CheckAsync();
        letGo();
        await press;

        Assert.Equal("0.2.0", seen);
        Assert.Equal(checks, updater.Checks);
        Assert.True(updater.Applied, string.Join("\n", log));
        Assert.Equal("0.2.0", updater.AppliedVersion);
        Assert.DoesNotContain(log, l => l.Contains("package ready changed"));
        // Applied, not restarted: the host stays down for the installer.
        Assert.Empty(processes.Started);
    }

    [Fact]
    public async Task A_download_under_way_finishes_though_a_newer_release_is_found_and_the_newer_is_checked_for_afterwards()
    {
        shared = new ObservedUpdater(updater, time);
        updater.CheckDropsReady = true;
        updater.DownloadsWhatItBeganWith = true;
        updater.DownloadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await StartAsync();

        var tick = Task.Run(() => auto.TickAsync());
        await Wait.UntilAsync(() => updater.Downloads == 1, "the download to begin");
        updater.Found = "0.3.0";
        var seen = await shared.CheckAsync();
        Assert.Equal("0.2.0", seen);
        Assert.Equal(1, updater.Checks);
        updater.DownloadGate.SetResult();
        await tick;

        Assert.Equal("0.2.0", shared.Ready);
        Assert.Equal("0.2.0", auto.Pending);
        Assert.True(shared.CheckDeferred);
        // Afterwards, the next tick that can asks, and the newer release is downloaded and offered.
        updater.DownloadGate = null;
        time.Advance(AutoUpdater.CheckAgainAfter + TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        Assert.False(shared.CheckDeferred);
        Assert.Equal("0.3.0", auto.Pending);
        Assert.Equal("0.3.0", shared.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_that_failed_leaves_the_newer_release_found_meanwhile_to_be_checked_for_afterwards()
    {
        shared = new ObservedUpdater(updater, time);
        updater.CheckDropsReady = true;
        await StartAsync();
        processes.OnStart = () => host.Start();
        var (stopAsked, letGo) = HeldStop();
        await auto.TickAsync();
        updater.ApplyFails = new IOException("the installer could not start");

        var press = Task.Run(() => auto.RestartToUpdateAsync());
        await stopAsked;
        updater.Found = "0.3.0";
        await shared.CheckAsync();
        Assert.Equal(1, updater.Checks);
        letGo();
        await press;

        Assert.False(updater.Applied);
        Assert.True(shared.CheckDeferred);
        updater.ApplyFails = null;
        time.Advance(AutoUpdater.CheckAgainAfter + TimeSpan.FromSeconds(1));
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the host back");
        await auto.TickAsync();
        Assert.Equal(2, updater.Checks);
        Assert.Equal("0.3.0", shared.Found);
    }

    [Fact]
    public async Task A_hold_for_an_apply_defers_checks_and_other_downloads_until_it_ends()
    {
        var observed = new ObservedUpdater(updater, time);
        updater.CheckDropsReady = true;
        Assert.Equal("0.2.0", await observed.CheckAsync());
        await observed.DownloadAsync(_ => { });
        Assert.Equal("0.2.0", observed.Ready);
        var (checks, downloads) = (updater.Checks, updater.Downloads);

        var hold = await observed.ApplyingAsync();
        updater.Found = "0.3.0";
        Assert.Equal("0.2.0", await observed.CheckAsync());
        await observed.DownloadAsync(_ => { });
        Assert.Equal((checks, downloads), (updater.Checks, updater.Downloads));
        Assert.Equal("0.2.0", observed.Ready);
        Assert.True(observed.CheckDeferred);

        hold.Dispose();
        Assert.Equal("0.3.0", await observed.CheckAsync());
        Assert.False(observed.CheckDeferred);
        Assert.Equal(checks + 1, updater.Checks);
    }

    [Fact]
    public async Task A_check_put_off_and_then_attempted_clears_the_deferral_even_when_it_fails()
    {
        var observed = new ObservedUpdater(updater, time);
        var hold = await observed.ApplyingAsync();
        await observed.CheckAsync();
        Assert.True(observed.CheckDeferred);
        hold.Dispose();

        // A failing feed is asked at the next check, not at every tick.
        updater.CheckFails = new InvalidOperationException("the feed refused");
        await Assert.ThrowsAsync<InvalidOperationException>(observed.CheckAsync);
        Assert.False(observed.CheckDeferred);
    }

    [Fact]
    public async Task A_Changed_handler_that_throws_does_not_leave_an_install_hold_behind()
    {
        var observed = new ObservedUpdater(updater, time);
        void Throws() => throw new InvalidOperationException("a handler failed");
        observed.Changed += Throws;
        await Assert.ThrowsAsync<InvalidOperationException>(observed.ApplyingAsync);
        observed.Changed -= Throws;

        // Nothing is held: a check goes to the feed, and is not put off.
        await observed.CheckAsync();
        Assert.Equal(1, updater.Checks);
        Assert.False(observed.CheckDeferred);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Quitting_after_the_host_stopped_for_an_update_but_before_it_was_applied_starts_the_host_again()
    {
        // A loaded runner can take longer than the fixture's 300 ms to connect to the running host, which
        // the update's stop reads as no host to stop: nothing was stopped, so nothing came back (#6963's
        // ubuntu run). Tried again only while the host is up; a stopped one is still found gone at once.
        managerConnect = async ct =>
        {
            for (var tries = 1; ; tries++)
            {
                try { return await LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct); }
                catch (HostNotRunningException) when (host.Listening && tries < 20) { }
            }
        };
        await StartAsync();
        processes.OnStart = () => host.Start();
        // Quit from another thread just as the update is applied, which then fails: the host comes
        // back once, not twice. Whichever of the two brings it back, Quit has waited for it.
        Task? quit = null;
        updater.OnApply = () => quit = Task.Run(() => manager.Quit(TimeSpan.FromSeconds(10), log.Add));
        updater.ApplyFails = new InvalidOperationException("Update.exe is missing");

        await auto.TickAsync();
        await auto.RestartToUpdateAsync();
        await quit!.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Single(host.Sent(HostOps.Stop));
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "the host back");
        Assert.Single(processes.Started);
        Assert.False(manager.UpdateUnderWay);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Quitting_with_no_update_under_way_starts_nothing_and_no_update_stops_the_host_afterwards()
    {
        await StartAsync();

        manager.Quit(TimeSpan.FromSeconds(10), log.Add);
        await TwoIdleTicksAsync();

        Assert.Empty(processes.Started);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Turned_off_it_neither_checks_nor_installs()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();

        await TwoIdleTicksAsync();

        Assert.Equal(0, updater.Checks);
        Assert.False(updater.Applied);
    }

    [Fact]
    public void The_first_start_after_an_update_says_what_changed_once()
    {
        var toasts = new Toasts();
        prefs = prefs with { UpdatedFrom = "0.1.0", UpdateNotes = "Offline machines and **Forget**" };
        updater.InstalledVersion = "0.2.0";

        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, toasts, log.Add, time);
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, toasts, log.Add, time);

        var toast = Assert.Single(toasts.Shown);
        Assert.Contains($"{Product.Name} updated to 0.2.0", toast.Xml);
        Assert.Contains("from 0.1.0", toast.Xml);
        Assert.Contains("Offline machines and Forget", toast.Xml);
        Assert.Null(prefs.UpdatedFrom);
    }

    // #1167: Update.exe, silent, says nothing when it fails and starts this old version again, so
    // the first start says it, from versions alone: in the window, with Try again while the release
    // is still ready, and as a toast too where the window wasn't open.
    [Fact]
    public void A_start_still_on_the_old_version_says_the_update_couldnt_install_with_Try_again()
    {
        var toasts = new Toasts();
        prefs = prefs with { UpdatedFrom = "0.1.0", UpdateFailedRelease = "0.2.0", UpdateHandedOver = true };

        var said = AutoUpdater.Announce(() => prefs, p => prefs = p, updater, toasts, log.Add, time);

        const string words = $"Couldn't install version 0.2.0. {Product.Name} is still on 0.1.0.";
        Assert.Equal((false, words), (said!.Took, said.Message));
        Assert.Contains(words, System.Net.WebUtility.HtmlDecode(Assert.Single(toasts.Shown).Xml));
        var bar = new AppUpdateViewModel(() => "0.2.0", _ => Task.FromResult<string?>(null));
        bar.Show(said);
        Assert.Equal((true, true, words, "Try again"), (bar.Shown, bar.Failed, bar.Message, bar.ActionLabel));
        Assert.Null(prefs.UpdatedFrom);
        Assert.Equal("restarting", prefs.LastUpdate!.Step);
    }

    // Creative on #1181: "Couldn't install" only when an install was attempted. Recorded, then the
    // app quit or ended before Update.exe started: the next start, still on this version, says
    // nothing to the person, only the log.
    [Fact]
    public void A_start_after_a_hand_over_that_never_reached_the_installer_says_nothing()
    {
        var toasts = new Toasts();
        updater.Ready = "0.2.0";
        AutoUpdater.Record(() => prefs, p => prefs = p, updater, windowOpen: true);

        var said = AutoUpdater.Announce(() => prefs, p => prefs = p, updater, toasts, log.Add, time);

        Assert.Null(said);
        Assert.Empty(toasts.Shown);
        Assert.Null(prefs.UpdatedFrom);
        Assert.Equal("installing", prefs.LastUpdate!.Step);
        Assert.Contains(log, l => l.Contains("was not handed to the installer", StringComparison.Ordinal));
    }

    [Fact]
    public void A_start_on_the_new_version_with_the_window_open_for_it_says_Updated_in_the_window_and_no_failure()
    {
        var toasts = new Toasts();
        prefs = prefs with { UpdatedFrom = "0.1.0", UpdateFailedRelease = "0.2.0", UpdateWindowOpen = true, UpdateHandedOver = true };
        updater.InstalledVersion = "0.2.0";

        var said = AutoUpdater.Announce(() => prefs, p => prefs = p, updater, toasts, log.Add, time);

        Assert.Equal((true, true), (said!.Took, said.WindowOpen));
        Assert.Empty(toasts.Shown);
        var bar = new AppUpdateViewModel(() => null, _ => Task.FromResult<string?>(null));
        bar.Show(said);
        Assert.Equal(("Updated to version 0.2.0.", false, false), (bar.UpdatedMessage, bar.Failed, bar.Shown));
        Assert.Equal("https://github.com/danswett/agent-bridge/releases/tag/v0.2.0", bar.ReleaseNotes!.ToString());
        Assert.False(prefs.UpdateWindowOpen);
    }

    // #1167: the Updating screen is the open window's, while the release is handed over; a window
    // hidden in the tray stays hidden, and nothing shows on a machine no one is looking at (#1159).
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_to_update_shows_the_Updating_screen_only_while_the_window_is_open(bool open)
    {
        windowOpen = open;
        await StartAsync();
        string? updating = "not read";
        bool? handedOverBefore = null;
        DateTimeOffset? installingAt = null;
        updater.OnApply = () => (updating, handedOverBefore, installingAt) = (auto.Updating, prefs.UpdateHandedOver, auto.State.Installing);
        await auto.TickAsync();

        Assert.Null(auto.Updating);
        Assert.Null(auto.State.Installing);
        time.Advance(TimeSpan.FromMinutes(1));
        var began = time.GetUtcNow();
        Assert.Null(await auto.RestartToUpdateAsync(_ => Task.FromResult(true)));

        Assert.True(updater.Applied);
        Assert.Equal(began, installingAt);
        Assert.Equal(open ? "0.2.0" : null, updating);
        Assert.Equal(open, prefs.UpdateWindowOpen);
        // The attempt is marked only once the installer has started (Creative on #1181).
        Assert.Equal(((bool?)false, true), (handedOverBefore, prefs.UpdateHandedOver));
    }

    // #10449: while the host's stop waits for headless sessions to finish their turn, the Updating screen says so (from host.status),
    // rather than looking hung for minutes; it is not the install's to say once the install is over.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Restart_to_update_says_while_the_hosts_stop_waits_for_turns()
    {
        windowOpen = true;
        await StartAsync();
        await auto.TickAsync();
        var wait = new UpdateTurnWait(2, time.GetUtcNow().AddMinutes(10));
        var seen = new List<UpdateTurnWait?>();
        var shown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        auto.TurnWaitChanged += () => { seen.Add(auto.TurnWait); shown.TrySetResult(); };
        // #10469: no install under way, so a wait in host.status is not the app's to show.
        await host.SendAsync(HostOps.StatusEvent, host.Status with { UpdateTurnWait = wait });
        await Wait.UntilAsync(() => connection.Status?.UpdateTurnWait == wait, "the wait in host.status");
        Assert.Null(auto.TurnWait);
        Assert.Empty(seen);
        await host.SendAsync(HostOps.StatusEvent, host.Status with { UpdateTurnWait = null });
        await Wait.UntilAsync(() => connection.Status?.UpdateTurnWait is null, "the wait gone from host.status");
        UpdateTurnWait? afterStop = default;
        (LinkState, UpdateTurnWait?)? atApply = null;
        updater.OnApply = () => { atApply = (connection.State, connection.Status?.UpdateTurnWait); afterStop = auto.TurnWait; };
        host.StopsWhenAsked(_ =>
        {
            host.SendAsync(HostOps.StatusEvent, host.Status with { UpdateTurnWait = wait }).GetAwaiter().GetResult();
            // Named and asserted: the stop is answered only once the app has seen the wait.
            Assert.True(shown.Task.Wait(TimeSpan.FromSeconds(30)), "the app never raised TurnWaitChanged for the host's wait");
        });
        Assert.Null(await auto.RestartToUpdateAsync(_ => Task.FromResult(true)));

        Assert.True(updater.Applied);
        Assert.Equal(wait, seen[0]);
        Assert.All(seen.Skip(1), Assert.Null);
        // #10469: still installing, but the host has gone: its last host.status no longer speaks for it.
        Assert.NotEqual(LinkState.Connected, atApply!.Value.Item1);
        Assert.Equal(wait, atApply.Value.Item2);
        Assert.Null(afterStop);
        var screen = AppUpdateViewModel.For(auto);
        Assert.DoesNotContain("Waiting", screen.UpdatingBody, StringComparison.Ordinal);
    }

    // Asked from another device (#51): the press stands in for the switch, for that release, and
    // waits for the same idle as an automatic update.
    const string Press = "3f2a1b4c-5d6e-4f70-8192-a3b4c5d6e7f8";

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_refused_before_the_manager_admits_it_has_no_start_instant()
    {
        await StartAsync();
        await auto.TickAsync();
        var states = new List<UpdateState>();
        var quitting = false;
        auto.StateChanged += () =>
        {
            var state = auto.State;
            states.Add(state);
            if (state.Phase != UpdatePhase.Installing || quitting) { return; }
            quitting = true;
            manager.Quit(TimeSpan.FromSeconds(10), log.Add);
        };

        Assert.NotNull(await auto.RestartToUpdateAsync());

        Assert.True(quitting);
        Assert.False(updater.Applied);
        Assert.All(states, state => Assert.Null(state.Installing));
    }

    [Theory]
    [InlineData(null, "0.2.0", true, true)]
    [InlineData(Press, "0.2.0", true, true)]
    [InlineData(Press, "0.3.0", true, false)]
    [InlineData(Press, "0.1.0", true, false)]
    [InlineData(Press, "0.2.0", false, false)]
    [Trait("Category", "Network")]
    public async Task A_return_survives_preferences_only_for_the_recorded_target_and_preserves_a_press(string? request, string current, bool handedOver, bool returned)
    {
        await StartAsync();
        updater.Ready = "0.2.0";
        AutoUpdater.Record(() => prefs, p => prefs = p, updater, request);
        if (handedOver) { AutoUpdater.HandedOver(() => prefs, p => prefs = p)(); }
        var path = Path.Combine(app, "preferences.json");
        prefs.Save(path);
        prefs = AppPreferences.Load(path);
        updater.InstalledVersion = current;
        time.Advance(TimeSpan.FromMinutes(1));
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time);
        prefs.Save(path);
        prefs = AppPreferences.Load(path);

        Assert.Equal(returned ? new UpdateBack("0.1.0", "0.2.0", request, time.GetUtcNow()) : null, auto.State.Back);
        Assert.Equal(current, auto.State.Current);
        var back = auto.State.Back;
        time.Advance(TimeSpan.FromMinutes(1));
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time);
        Assert.Equal(back, auto.State.Back);
        updater.InstalledVersion = "0.4.0";
        Assert.Null(auto.State.Back);
        updater.InstalledVersion = current;
        File.WriteAllText(path, "{");
        prefs = AppPreferences.Load(path);
        Assert.Null(auto.State.Back);
    }

    async Task AskedAsync(UpdateAskKind kind, string request = Press)
    {
        await auto.Ask(kind, request);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Install_asked_for_from_another_device_installs_at_once_even_with_automatic_updates_off_and_says_so_after_the_restart()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var states = new List<UpdateState>();
        auto.StateChanged += () => states.Add(auto.State);

        await AskedAsync(UpdateAskKind.Install);
        // Found, downloaded and installed at once, over the turn running.
        Assert.Equal(1, updater.Checks);
        Assert.Contains(states, s => s.Phase == UpdatePhase.Checking);
        Assert.Contains(states, s => s.Phase == UpdatePhase.Downloading && s.Available == "0.2.0");

        Assert.True(updater.Applied);
        Assert.Contains(states, s => s.Phase == UpdatePhase.Installing);
        Assert.Equal(("0.1.0", Press), (prefs.UpdatedFrom, prefs.UpdateRequest));

        // The new version's first start: the outcome, with the press it answers, for the devices.
        updater.InstalledVersion = "0.2.0";
        AutoUpdater.Announce(() => prefs, p => prefs = p, updater, new Toasts(), log.Add, time);
        var last = prefs.LastUpdate!;
        Assert.Equal((UpdateOutcome.Updated, "0.1.0", "0.2.0", Press, time.GetUtcNow()), (last.Outcome, last.From, last.To, last.Request, last.At));
        Assert.Null(prefs.UpdateRequest);
        // Its updater then starts, and the press the update answered stays answered.
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        Assert.Equal(UpdateOutcome.Updated, restarted.State.Last!.Outcome);
        Assert.Null(prefs.UpdateInstallAsked);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_devices_Install_goes_at_once_over_a_turn_running_and_a_question_waiting()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working), Make.Session("s2") with { Status = SessionStatus.Idle, Question = Make.Approval() });
        var unreadable = JsonSerializer.SerializeToNode(Make.Session("s1", SessionStatus.Working), ProtocolJson.Options)!.AsObject();
        unreadable["status"] = 3;
        await host.SendAsync(Events.SessionUpsert, unreadable);
        await Wait.UntilAsync(() => connection.Sessions.Unsure, "the unreadable session before admission");

        await AskedAsync(UpdateAskKind.Install);
        Assert.False(updater.Applied);
        Assert.Equal(Press, prefs.UpdateInstallAsked);
        await host.SendAsync(Events.SessionUpsert, Make.Session("s1", SessionStatus.Working));
        await Wait.UntilAsync(() => !connection.Sessions.Unsure, "the session readable again");
        await auto.TickAsync();

        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal(("0.1.0", Press), (prefs.UpdatedFrom, prefs.UpdateRequest));
        Assert.DoesNotContain(log, l => l.Contains("Needs you", StringComparison.Ordinal));
    }

    // Nor for two minutes of an idle machine, which a machine of busy agents never reaches (#6496).
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_devices_Install_on_a_machine_idle_only_a_moment_does_not_wait_two_minutes()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        await GoIdleAsync("s1");

        await AskedAsync(UpdateAskKind.Install);

        Assert.True(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    // #6493 (8 seen): the host refused to stop while a delivery or typing outlasted its fence, and the
    // device's Install was failed, ended and backed off, so the device had to press again.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_install_the_host_would_not_stop_for_while_a_delivery_typed_is_kept_across_retries(bool betweenTurns)
    {
        updaterUi = new Recording([]);
        if (betweenTurns) { InstallBetweenTurns(); }
        else { prefs = prefs with { AutoUpdate = false }; }
        await StartAsync();
        // A press is refused past its turn wait (#8864) with how many sessions were still in a turn, and shows it.
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(betweenTurns ? HostStopRequest.DeliveryBusy : HostStopRequest.TurnsBusy(2, HostStopRequest.PersonTurnWait)));

        if (betweenTurns) { await TwoIdleTicksAsync(); }
        else { await AskedAsync(UpdateAskKind.Install); }
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains(AutoUpdater.DeliveryHold) == true, "the install held by delivery");

        Assert.False(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal(betweenTurns ? null : Press, auto.State.Request);
        Assert.Null(prefs.LastUpdate);
        Assert.Equal((null, null, (string?)null), (prefs.UpdateRetryAt, prefs.UpdatedFrom, prefs.UpdateRequest));
        Assert.Contains(AutoUpdater.DeliveryHold, auto.State.Waiting);
        Assert.Contains(log, l => l.Contains($"waiting to install 0.2.0: {AutoUpdater.DeliveryHold}"));
        Assert.Equal(!betweenTurns, auto.State.Waiting!.Contains("(2 headless sessions still in a turn after 10 min; none was interrupted"));
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the host still there");

        time.Advance(TimeSpan.FromSeconds(59));
        await auto.TickAsync();
        Assert.Single(host.Sent(HostOps.Stop));
        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        await Wait.UntilAsync(() => host.Sent(HostOps.Stop).Count == 2 && auto.State.Phase == UpdatePhase.Waiting, "the install held again");

        Assert.False(updater.Applied);
        Assert.Equal(2, host.Sent(HostOps.Stop).Count);
        Assert.Equal(betweenTurns ? null : Press, auto.State.Request);
        Assert.Null(prefs.LastUpdate);
        Assert.Null(prefs.UpdateRetryAt);
        Assert.Contains(AutoUpdater.DeliveryHold, auto.State.Waiting);
        Assert.Single(log, l => l.Contains($"waiting to install 0.2.0: {AutoUpdater.DeliveryHold}"));
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the host still there after another refusal");

        // The delivery finishes during the second, longer backoff; no second press is needed.
        host.StopsWhenAsked();
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        Assert.Equal(2, host.Sent(HostOps.Stop).Count);
        Assert.Equal(betweenTurns ? null : Press, auto.State.Request);
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        await Wait.UntilAsync(() => updater.Applied, "the install after delivery");

        Assert.True(updater.Applied);
        Assert.Equal(3, host.Sent(HostOps.Stop).Count);
        Assert.Equal(("0.1.0", betweenTurns ? null : Press), (prefs.UpdatedFrom, prefs.UpdateRequest));
    }

    // #9044: a refusal naming the sessions in a turn says which, by title (an id the list lacks, by its start), and so
    // does Needs you once the hold outlasts its bound. A refusal naming none keeps the count alone (unknown, not idle).
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_held_for_sessions_in_a_turn_names_them_while_waiting_and_in_Needs_you()
    {
        updaterUi = new Recording([]);
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", title: "Fix the build"), Make.Session("s2", title: null) with { DisplayTitle = "Ship it" });
        host.On(HostOps.Stop, _ => throw new SessionsInTurnException(HostStopRequest.TurnsBusy(3, HostStopRequest.PersonTurnWait), ["s1", "s2", "0123456789abcdef"]));

        await TwoIdleTicksAsync();
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains(AutoUpdater.DeliveryHold) == true, "the install held for turns");
        const string named = "Update waiting: \u201cFix the build\u201d, \u201cShip it\u201d and session 01234567 are in a turn";
        Assert.StartsWith(named, auto.State.Waiting);
        Assert.Contains("(3 headless sessions still in a turn after 10 min; none was interrupted", auto.State.Waiting);

        var started = time.GetUtcNow();
        while (time.GetUtcNow() - started < AutoUpdater.DeliveryHoldAtMost)
        {
            var stops = host.Sent(HostOps.Stop).Count;
            time.Advance(TimeSpan.FromMinutes(5));
            await auto.TickAsync();
            await Wait.UntilAsync(() => host.Sent(HostOps.Stop).Count > stops && auto.State.Phase == UpdatePhase.Waiting, "the install held again");
        }
        Assert.StartsWith("Needs you: the update to 0.2.0", auto.State.Waiting);
        Assert.EndsWith("; \u201cFix the build\u201d, \u201cShip it\u201d and session 01234567 are in a turn; Restart to update on this machine installs, pausing those that run from this installation; the others keep running", auto.State.Waiting);
    }

    // #9044 (review on #9702): three 60-character CJK titles are 540 bytes, past Waiting's 512. The names are fitted to what
    // the message leaves, so every session is still named and the explanation, and Needs you's names, are never cut.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Long_titles_of_sessions_in_a_turn_are_shortened_so_the_whole_held_message_fits()
    {
        updaterUi = new Recording([]);
        InstallBetweenTurns();
        string Title(char c) => new(c, 60);
        await StartAsync(null, Make.Session("s1", title: Title('\u6F22')), Make.Session("s2", title: Title('\u5B57')), Make.Session("s3", title: Title('\u8A9E')));
        host.On(HostOps.Stop, _ => throw new SessionsInTurnException(HostStopRequest.TurnsBusy(3, HostStopRequest.PersonTurnWait), ["s1", "s2", "s3"]));

        await TwoIdleTicksAsync();
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains(AutoUpdater.DeliveryHold) == true, "the install held for turns");
        Assert.Matches("^Update waiting: \u201c\u6F22+\u2026?\u6F22*\u201d, \u201c\u5B57+\u2026?\u5B57*\u201d and \u201c\u8A9E+\u2026?\u8A9E*\u201d are in a turn; ", auto.State.Waiting);
        Assert.Contains("; retrying at ", auto.State.Waiting);
        Assert.True(Encoding.UTF8.GetByteCount(auto.State.Waiting!) <= UpdateProtocol.Reason);

        var started = time.GetUtcNow();
        while (time.GetUtcNow() - started < AutoUpdater.DeliveryHoldAtMost)
        {
            var stops = host.Sent(HostOps.Stop).Count;
            time.Advance(TimeSpan.FromMinutes(5));
            await auto.TickAsync();
            await Wait.UntilAsync(() => host.Sent(HostOps.Stop).Count > stops && auto.State.Phase == UpdatePhase.Waiting, "the install held again");
        }
        Assert.StartsWith("Needs you: the update to 0.2.0", auto.State.Waiting);
        // The action is reserved first: the names shorten (or fewer are listed) to fit, and it is never cut.
        Assert.EndsWith($" in a turn; {AutoUpdater.PausesAndInstalls}", auto.State.Waiting);
        Assert.Contains("\u2026", auto.State.Waiting);
        Assert.True(Encoding.UTF8.GetByteCount(auto.State.Waiting!) <= UpdateProtocol.Reason);
    }

    // #9044 slice C: titles that would only just fit without the action. Its bytes are reserved before the names are
    // fitted, so they shorten further and the whole line, action included, stays within Waiting's 512.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Needs_you_names_the_restart_action_in_full_even_when_the_names_only_just_fit()
    {
        updaterUi = new Recording([]);
        InstallBetweenTurns();
        string Title(char c) => new(c, 60);
        await StartAsync(null, Make.Session("s1", title: Title('\u0416')), Make.Session("s2", title: Title('\u0434')), Make.Session("s3", title: Title('\u8A9E')));
        host.On(HostOps.Stop, _ => throw new SessionsInTurnException(HostStopRequest.TurnsBusy(3, HostStopRequest.PersonTurnWait), ["s1", "s2", "s3"]));

        await TwoIdleTicksAsync();
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains(AutoUpdater.DeliveryHold) == true, "the install held for turns");
        var started = time.GetUtcNow();
        while (time.GetUtcNow() - started < AutoUpdater.DeliveryHoldAtMost)
        {
            var stops = host.Sent(HostOps.Stop).Count;
            time.Advance(TimeSpan.FromMinutes(5));
            await auto.TickAsync();
            await Wait.UntilAsync(() => host.Sent(HostOps.Stop).Count > stops && auto.State.Phase == UpdatePhase.Waiting, "the install held again");
        }
        Assert.StartsWith("Needs you: the update to 0.2.0", auto.State.Waiting);
        Assert.EndsWith($" are in a turn; {AutoUpdater.PausesAndInstalls}", auto.State.Waiting);
        Assert.True(Encoding.UTF8.GetByteCount(auto.State.Waiting!) <= UpdateProtocol.Reason);
    }

    // #9035 (vm0X, 16325 to 16349): the host refused every stop for a delivery, so every try ended silently after the
    // first hold, and nothing said so. Each hold is logged, and holds refusing every try past their bound are "Needs you".
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_held_by_delivery_on_every_try_is_logged_each_time_and_told_as_Needs_you_within_its_bound()
    {
        updaterUi = new Recording([]);
        InstallBetweenTurns();
        await StartAsync();
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));

        await TwoIdleTicksAsync();
        await Wait.UntilAsync(() => auto.State.Waiting?.Contains(AutoUpdater.DeliveryHold) == true, "the install held by delivery");
        var started = time.GetUtcNow();
        while (time.GetUtcNow() - started < AutoUpdater.DeliveryHoldAtMost)
        {
            var stops = host.Sent(HostOps.Stop).Count;
            Assert.DoesNotContain("Needs you", auto.State.Waiting ?? "");
            time.Advance(TimeSpan.FromMinutes(5));
            await auto.TickAsync();
            await Wait.UntilAsync(() => host.Sent(HostOps.Stop).Count > stops && auto.State.Phase == UpdatePhase.Waiting, "the install held again");
        }

        Assert.False(updater.Applied);
        Assert.Single(log, l => l.Contains($"waiting to install 0.2.0: {AutoUpdater.DeliveryHold}"));
        Assert.Equal(host.Sent(HostOps.Stop).Count - 1, log.Count(l => l.Contains("auto-update: still waiting to install 0.2.0 (held ", StringComparison.Ordinal)));
        Assert.StartsWith("Needs you: the update to 0.2.0", auto.State.Waiting);
        Assert.Contains(AutoUpdater.DeliveryHold, auto.State.Waiting);

        // The delivery finishes: the next try installs, and nothing is left to tell.
        host.StopsWhenAsked();
        time.Advance(TimeSpan.FromMinutes(5));
        await auto.TickAsync();
        await Wait.UntilAsync(() => updater.Applied, "the install after delivery");
    }

    [Theory]
    [InlineData(true, HostStopRequest.DeliveryBusy)]
    [InlineData(false, "the host refused to stop for another reason")]
    [Trait("Category", "Network")]
    public async Task A_delivery_hold_does_not_hide_a_departed_or_unrelated_stop_failure(bool departed, string refusal)
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(refusal));

        if (departed)
        {
            Departs(Committed);
            await NowAsync();
        }
        else
        {
            await AskedAsync(UpdateAskKind.Install);
            await TwoIdleTicksAsync();
        }

        Assert.False(updater.Applied);
        Assert.Single(host.Sent(HostOps.Stop));
        var last = Assert.IsType<UpdateResult>(auto.State.Last);
        Assert.Equal((UpdateOutcome.Failed, refusal, Press),
            (last.Outcome, last.Reason, last.Request));
        Assert.Null(auto.State.Request);
        Assert.NotNull(prefs.UpdateRetryAt);
        Assert.DoesNotContain(log, l => l.Contains($"waiting to install 0.2.0: {AutoUpdater.DeliveryHold}"));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("source")]
    [InlineData("profile")]
    [InlineData("declined")]
    [InlineData("busy")]
    [Trait("Category", "Network")]
    public async Task A_local_restart_pins_its_release_and_renews_confirmation_before_retrying_delivery(string changed)
    {
        updaterUi = new Recording([]);
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        var confirmations = 0;
        var installing = auto.RestartToUpdateAsync(_ => { confirmations++; return Task.FromResult(changed != "declined" || confirmations == 1); });
        await Wait.UntilAsync(() => installing.IsCompleted || auto.WaitingForDelivery,
            "the local install waiting for delivery");
        Assert.False(installing.IsCompleted);
        Assert.Null(prefs.LastUpdate);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Contains("already", await auto.RestartToUpdateAsync(_ => throw new InvalidOperationException("second confirmation")));
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the live host");
        if (changed == "source") { updater.Source = "other-feed"; }
        if (changed == "profile") { others = "another profile now runs from this installation"; }
        if (changed == "busy")
        {
            await GoIdleAsync("s1");
            var scans = 0;
            preflight = () => { if (++scans == 2) { TestUi.ForTest.Invoke(() => connection.Sessions.Upsert(Make.Session("s2", SessionStatus.Working))); } return null; };
        }
        host.StopsWhenAsked();
        time.Advance(TimeSpan.FromSeconds(59));
        await auto.TickAsync();
        Assert.Single(host.Sent(HostOps.Stop));
        time.Advance(TimeSpan.FromSeconds(1));
        var result = await installing.WaitAsync(FakeHost.Patience);
        Assert.Equal(changed == "none", updater.Applied);
        Assert.Equal(2, confirmations);
        if (changed == "declined") { Assert.Equal(AutoUpdater.NotNow, result); Assert.Single(host.Sent(HostOps.Stop)); }
        else if (changed != "none") { Assert.Contains(changed == "source" ? "changed" : changed == "busy" ? "became busy" : "another profile", result); Assert.Single(host.Sent(HostOps.Stop)); }
        else { Assert.Null(result); Assert.Equal(2, host.Sent(HostOps.Stop).Count); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_signed_Update_now_is_processed_during_a_local_delivery_wait_or_retry_dialog(bool dialog)
    {
        shared = new ObservedUpdater(updater, time);
        updaterUi = new Recording([]);
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        var confirmation = new TaskCompletionSource<bool>();
        var prompts = 0;
        var installing = auto.RestartToUpdateAsync(_ => ++prompts == 1 ? Task.FromResult(true) : confirmation.Task);
        await Wait.UntilAsync(() => prefs.UpdateDeliveryRetry is not null && auto.State.Phase != UpdatePhase.Installing, "the local delivery wait");
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the fake host reconnected");
        if (dialog)
        {
            time.Advance(TimeSpan.FromMinutes(5));
            await Wait.UntilAsync(() => prompts == 2, "the unanswered retry dialog");
        }
        host.StopsWhenAsked();
        Departs(new UpdateDepartResult(UpdateDepartOutcome.Refused, ManageReason.Cancelled));
        try
        {
            await NowAsync(accept: OneTurn, life: TimeSpan.FromSeconds(30));
            Assert.Equal([Press], Departed());
            Assert.Equal((Press, UpdateOutcome.Refused), (auto.State.Last?.Request, auto.State.Last?.Outcome));
            // Copilot on #8730: the newer refusal shows, not the older local wait as ready.
            Assert.Equal(UpdateStatusKind.CouldNotSwitch, UpdateStatus.From(auto.State, time.GetUtcNow(), TimeZoneInfo.Utc)!.Kind);
            var checks = updater.Checks;
            await shared.CheckAsync();
            Assert.Equal(checks + 1, updater.Checks);
            Assert.False(installing.IsCompleted);
        }
        finally
        {
            confirmation.TrySetResult(false);
            time.Advance(TimeSpan.FromMinutes(5));
            await installing.WaitAsync(FakeHost.Patience);
        }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_local_delivery_wait_can_be_cancelled_and_ends_after_one_retry()
    {
        updaterUi = new Recording([]);
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        var banner = AppUpdateViewModel.For(auto);
        auto.StateChanged += banner.Changed;
        var confirmations = 0;
        var installing = banner.RestartAsync(_ => Task.FromResult(++confirmations == 1));
        await Wait.UntilAsync(() => auto.WaitingForDelivery, "the cancellable delivery wait");
        updater.Ready = null;
        Assert.True(banner.CanRestart);
        Assert.Equal("Cancel restart", banner.ActionLabel);
        string? told = "";
        void Told() => told = auto.State.Request;
        auto.StateChanged += Told;
        Assert.Equal(AutoUpdater.NotNow, await banner.RestartAsync(null));
        Assert.Equal(AutoUpdater.NotNow, await installing.WaitAsync(FakeHost.Patience));
        auto.StateChanged -= Told;
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.False(updater.Applied);
        // Copilot on #8730: devices are told the ended press is gone, not left showing it.
        Assert.Null(auto.State.Request);
        Assert.Null(told);
        updater.Ready = "0.2.0";
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the fake host");
        installing = auto.RestartToUpdateAsync(_ => Task.FromResult(true));
        await Wait.UntilAsync(() => auto.WaitingForDelivery, "another bounded local wait");
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the fake host again");
        time.Advance(TimeSpan.FromMinutes(5));
        Assert.Equal(AutoUpdater.DeliveryHold, await installing.WaitAsync(FakeHost.Patience));
        Assert.Equal(3, host.Sent(HostOps.Stop).Count);
        Assert.False(auto.WaitingForDelivery);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_delivery_retry_saves_no_private_feed_location_in_preferences()
    {
        updater.Source = "https://updates.example.test/private-feed?key=private-marker|True";
        updaterUi = new Recording([]);
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        await auto.TickAsync();
        Assert.NotNull(prefs.UpdateDeliveryRetry);

        var path = Path.Combine(app, "preferences.json");
        prefs.Save(path);
        var json = File.ReadAllText(path);
        Assert.DoesNotContain("updates.example.test", json);
        Assert.DoesNotContain("private-feed", json);
        Assert.DoesNotContain("private-marker", json);
        Assert.Equal(prefs.UpdateDeliveryRetry, AppPreferences.Load(path).UpdateDeliveryRetry);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_saved_delivery_retry_survives_a_restart_but_does_not_hold_a_different_feed(bool changed)
    {
        updater.Source = "feed-a|True";
        shared = new ObservedUpdater(updater, time);
        shared.SourceChanged();
        updaterUi = new Recording([]);
        InstallBetweenTurns();
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        await auto.TickAsync();
        Assert.Single(host.Sent(HostOps.Stop));
        var retry = Assert.IsType<UpdateDeliveryRetry>(prefs.UpdateDeliveryRetry);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the host");
        var path = Path.Combine(app, "preferences.json");
        prefs.Save(path);
        prefs = AppPreferences.Load(path);
        if (changed) { updater.Source = "feed-b|True"; }
        auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time, updaterUi);
        host.StopsWhenAsked();

        time.Advance(TimeSpan.FromSeconds(59));
        await auto.TickAsync();
        Assert.Equal(changed, updater.Applied);
        Assert.Equal(changed ? 2 : 1, host.Sent(HostOps.Stop).Count);
        if (changed) { return; }
        Assert.Equal(retry, prefs.UpdateDeliveryRetry);
        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.True(updater.Applied);
        Assert.Equal(2, host.Sent(HostOps.Stop).Count);
        Assert.Null(prefs.UpdateDeliveryRetry);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_kept_delivery_backoff_caps_clock_rollback_and_repeat_waits_at_five_minutes()
    {
        updaterUi = new Recording([]);
        shared = new ObservedUpdater(updater, time);
        prefs = prefs with
        {
            WhenUpdateReady = UpdateWhenReady.InstallBetweenTurns,
            UpdateDeliveryRetry = new("0.2.0", UpdateDownloadTarget.SourceKey(updater.Source), int.MaxValue, time.GetUtcNow().AddDays(1))
        };
        await StartAsync();
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(HostStopRequest.DeliveryBusy));
        await auto.TickAsync();
        var savedRetry = prefs.UpdateDeliveryRetry! with { RetryAt = time.GetUtcNow().AddDays(1) };
        prefs = prefs with { UpdateDeliveryRetry = savedRetry };
        var saves = 0;
        saved = _ => saves++;
        _ = auto.State;
        _ = auto.State;
        Assert.Equal(0, saves);
        Assert.Equal(savedRetry, prefs.UpdateDeliveryRetry);
        await auto.TickAsync();
        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Contains("retrying at", auto.State.Waiting);
        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal(time.GetUtcNow().AddMinutes(5), prefs.UpdateDeliveryRetry?.RetryAt);
        Assert.Null(prefs.UpdateRetryAt);
        await Wait.UntilAsync(() => connection.State == LinkState.Connected && connection.Sessions.Complete, "the host");
        host.StopsWhenAsked();
        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Single(host.Sent(HostOps.Stop));
        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.True(updater.Applied);
        Assert.Null(prefs.UpdateDeliveryRetry);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Install_asked_for_while_another_profile_runs_from_the_installation_is_refused_at_once_and_nothing_is_downloaded()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();
        others = "another profile's host (pid 77) runs from this installation";

        await AskedAsync(UpdateAskKind.Install);

        Assert.Equal((0, 0), (updater.Checks, updater.Downloads));
        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, others, Press), (last.Outcome, last.Reason, last.Request));
        Assert.Null(auto.State.Request);
        await TwoIdleTicksAsync();
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Install_asked_for_with_nothing_newer_says_it_is_current_and_stops_nothing()
    {
        updater.Found = null;
        await StartAsync();

        await AskedAsync(UpdateAskKind.Install);
        await TwoIdleTicksAsync();

        Assert.Equal((UpdateOutcome.Current, Press), (auto.State.Last!.Outcome, auto.State.Last.Request));
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    // Update now (#1159, docs/protocol/v1-update.md, Going): an Install the host verified as the
    // person's signed press, carrying what they confirmed and its 15 minutes. The host's half (the
    // lease, the comparison with the confirmation, the commit) answers host.update.depart here.
    const string Again = "9b8c7d6e-5f40-4321-8abc-def012345678";
    const string Phone = "pwa 1a2b3c4d";

    // Pressed now, signed now unless life says how long it has left.
    Task NowAsync(string request = Press, UpdateBusy? accept = null, TimeSpan? life = null) =>
        auto.Ask(UpdateAskKind.Install, request, time.GetUtcNow(), new UpdateNowAsk("0.2.0", accept, time.GetUtcNow() + (life ?? UpdateProtocol.NowLife)), Phone);

    // How the host answers host.update.depart, one answer for each ask, the last kept.
    void Departs(params UpdateDepartResult[] answers)
    {
        var n = -1;
        host.On(HostOps.UpdateDepart, _ => answers[Math.Min(Interlocked.Increment(ref n), answers.Length - 1)]);
    }

    static readonly UpdateDepartResult Committed = new(UpdateDepartOutcome.Committed, Transition: "t-1");
    static UpdateDepartResult WaitingWith(string code) => new(UpdateDepartOutcome.Waiting, code);

    List<string> Departed() => [.. host.Sent(HostOps.UpdateDepart).Select(d => d.Deserialize<UpdateDepartRequest>(ProtocolJson.Options)!.Request)];

    static readonly UpdateBusy OneTurn = new() { Working = 1, Sessions = [new UpdateBusySession("s1", UpdateBusyState.Working)] };

    // An older host ignores KeepRunning and departs: it is stopped for the install as ever, never left fenced.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_slot_install_whose_host_departed_anyway_stops_it_as_a_legacy_install_does()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.KeepsHostRunning = true;
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(Committed);

        await NowAsync(accept: OneTurn);

        Assert.True(updater.Applied);
        // Still a slot install, its host stopped: the mode is the attempt's, not whether the host stays.
        Assert.Equal(true, updater.ApplyKeep);
        Assert.Single(host.Sent(HostOps.Stop));
    }

    // A Cleared press is spent on the host: an install interrupted after it ends interrupted, never departing again on it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task An_interrupted_cleared_slot_install_ends_its_press_interrupted()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.KeepsHostRunning = true;
        updater.ApplyFails = new OperationCanceledException("interrupted inside the updater");
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(new UpdateDepartResult(UpdateDepartOutcome.Cleared));

        await NowAsync(accept: OneTurn);

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, AutoUpdater.InterruptionCode, Press), (last.Outcome, last.Code, last.Request));
        Assert.Single(Departed());
    }

    // IUpdater's own check, for an updater that does not pin the mode itself: a mode that changed refuses, nothing applied.
    [Fact]
    public void An_updater_refuses_an_install_prepared_in_another_mode()
    {
        IUpdater shared = new SharedList();
        Assert.Throws<InvalidOperationException>(() => shared.ApplyAndRestart("0.2.0", null, keepsHostRunning: true));
        shared.ApplyAndRestart("0.2.0", null, keepsHostRunning: false);
    }

    // The setting switched off between the host's answer and the apply: the install's mode no longer holds, so nothing is
    // installed (no slot install falls back to the legacy hand-over with its host left running).
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_slot_install_whose_mode_changes_before_the_apply_installs_nothing()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.KeepsHostRunning = true;
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.UpdateDepart, _ => { updater.KeepsHostRunning = false; return new UpdateDepartResult(UpdateDepartOutcome.Cleared); });

        await NowAsync(accept: OneTurn);

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    List<bool> KeptRunning() => [.. host.Sent(HostOps.UpdateDepart).Select(d => d.Deserialize<UpdateDepartRequest>(ProtocolJson.Options)!.KeepRunning)];

    // D3c (#7234): a slot install asks the host for the departure's checks without leaving, and installs on Cleared without
    // stopping the host; a legacy install never sends KeepRunning, and a Cleared it was not asking for installs nothing.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_Update_now_slot_install_is_cleared_by_the_host_and_installs_without_stopping_it(bool slot)
    {
        prefs = prefs with { AutoUpdate = false };
        updater.KeepsHostRunning = slot;
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(new UpdateDepartResult(UpdateDepartOutcome.Cleared));

        await NowAsync(accept: OneTurn);

        Assert.Equal(slot, updater.Applied);
        Assert.Equal(slot ? true : null, updater.ApplyKeep);
        Assert.Equal([Press], Departed());
        Assert.Equal([slot], KeptRunning());
        Assert.Empty(host.Sent(HostOps.Stop));
        // The legacy request is unchanged: no keepRunning member at all.
        Assert.Equal(slot, host.Sent(HostOps.UpdateDepart).Single().GetRawText().Contains("keepRunning", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_ask_installs_without_waiting_for_the_machine_to_be_idle()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(Committed);

        await NowAsync(accept: OneTurn);

        // No settled gap: the host was asked to leave at once, then stopped.
        Assert.True(updater.Applied);
        Assert.Equal([Press], Departed());
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal(("0.1.0", Press), (prefs.UpdatedFrom, prefs.UpdateRequest));
        Assert.Single(log, l => l == $"update now: pressed on {Phone}, going over 1 with a turn running and 0 with a question or approval waiting");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_new_signed_Update_now_does_not_inherit_an_earlier_delivery_backoff()
    {
        shared = new ObservedUpdater(updater, time);
        prefs = prefs with { UpdateDeliveryRetry = new("0.2.0", UpdateDownloadTarget.SourceKey(updater.Source), 4, time.GetUtcNow().AddMinutes(5)) };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(Committed);
        await NowAsync(accept: OneTurn, life: TimeSpan.FromSeconds(30));
        Assert.True(updater.Applied);
        Assert.Equal([Press], Departed());
        Assert.Equal(Press, prefs.UpdateRequest);
    }

    // D3c (C3): a slot install stops no host, so another profile's running host does not hold it back.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_Update_now_ask_with_another_profile_running_is_refused_before_anything_is_downloaded(bool slot)
    {
        prefs = prefs with { AutoUpdate = false };
        updater.KeepsHostRunning = slot;
        await StartAsync();
        Departs(slot ? new UpdateDepartResult(UpdateDepartOutcome.Cleared) : Committed);
        others = "another profile's host (pid 77) runs from this installation";

        await NowAsync();

        if (slot)
        {
            Assert.True(updater.Applied);
            Assert.Equal([Press], Departed());
            Assert.Empty(host.Sent(HostOps.Stop));
            return;
        }

        Assert.Equal((0, 0), (updater.Checks, updater.Downloads));
        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.OtherProfile, Press), (last.Outcome, last.Code, last.Request));
        Assert.Empty(Departed());
        Assert.False(updater.Applied);
    }

    // #8945 (a): a host that committed its departure has already closed delivery, so a turn wait could only
    // outlast the departure watchdog; that stop asks for none. Only that press skips it: a device's Install press and the
    // person's own Restart to update still let turns finish (#8864), with the same wait.
    [Theory]
    [Trait("Category", "Network")]
    [InlineData("now")]
    [InlineData("press")]
    [InlineData("local")]
    [InlineData("auto")]
    public async Task Only_a_departed_Update_now_stops_without_a_turn_wait(string kind)
    {
        // #2866: an unattended install between turns holds each session as it goes idle too, for a shorter wait.
        if (kind == "auto") { InstallBetweenTurns(); }
        else { prefs = prefs with { AutoUpdate = false }; }
        // Restart to update installs what was downloaded; Update now and the press fetch it themselves.
        if (kind == "local") { updater.Ready = "0.2.0"; }
        await StartAsync();
        if (kind != "auto") { Departs(Committed); }

        if (kind == "now") { await NowAsync(); }
        else if (kind == "press") { await PressAsync(); }
        else if (kind == "auto") { await TwoIdleTicksAsync(); }
        else { Assert.Null(await auto.RestartToUpdateAsync(_ => Task.FromResult(true))); }
        await Wait.UntilAsync(() => updater.Applied, "the install", FakeHost.Patience);

        var stop = Assert.Single(host.Sent(HostOps.Stop));
        var wait = stop.TryGetProperty("turnWait", out var w) && w.ValueKind == System.Text.Json.JsonValueKind.String ? w.GetString() : null;
        if (kind == "now") { Assert.Null(wait); }
        else
        {
            Assert.NotNull(wait);
            Assert.Equal(kind == "auto" ? HostStopRequest.AutoTurnWait : HostStopRequest.PersonTurnWait,
                TimeSpan.Parse(wait, System.Globalization.CultureInfo.InvariantCulture));
        }
        // #8396: only a person's install (the press or Restart to update) asks the host to wait past turns.
        Assert.Equal(kind is "press" or "local", stop.TryGetProperty("overTurns", out var o) && o.ValueKind == System.Text.Json.JsonValueKind.True);
        if (kind == "now") { Assert.Equal([Press], Departed()); }
        else { Assert.Empty(Departed()); }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_ask_on_a_copy_the_updater_did_not_install_is_refused_unavailable()
    {
        updater.InstalledVersion = null;
        await StartAsync();
        Departs(Committed);

        await NowAsync();

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, ManageReason.Unavailable, AutoUpdater.NotInstalled), (last.Outcome, last.Code, last.Reason));
        Assert.Equal((0, 0), (updater.Checks, updater.Downloads));
        Assert.Empty(Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_refused_departure_starts_nothing_and_keeps_the_release_offered()
    {
        await StartAsync();
        Departs(new UpdateDepartResult(UpdateDepartOutcome.Refused, UpdateCode.RestartCap));

        await NowAsync();
        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal([Press], Departed());
        var state = auto.State;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.RestartCap, Press), (state.Last!.Outcome, state.Last.Code, state.Last.Request));
        Assert.Equal(("0.2.0", "0.2.0", (string?)null, false), (auto.Ready, state.Available, state.Request, state.RequestNow));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_quiet_press_that_finds_a_turn_running_after_the_download_keeps_the_download_installs_nothing_and_waits_with_turn_running()
    {
        await StartAsync(null, Make.Session("s1"));
        // The turn starts while the release downloads: the host, comparing at the lease, sends it back.
        updater.OnDownload = () => _ = host.SendAsync(Events.SessionUpsert, Make.Session("s1", SessionStatus.Working));
        Departs(WaitingWith(UpdateWaitingCode.TurnRunning));

        await NowAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal(1, updater.Downloads);
        var state = auto.State;
        Assert.Equal((UpdatePhase.Waiting, UpdateWaitingCode.TurnRunning, true, Press), (state.Phase, state.WaitingCode, state.RequestNow, state.Request));
        Assert.Equal("0.2.0", auto.Ready);
        Assert.Null(state.Last);
        // Still busy: nothing more is asked of the host however long it stays so.
        await Wait.UntilAsync(() => connection.Sessions.Get("s1")?.Status == SessionStatus.Working, "the turn seen");
        await TwoIdleTicksAsync();
        Assert.Equal([Press], Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_waiting_Update_now_installs_at_the_next_quiet_moment()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(WaitingWith(UpdateWaitingCode.TurnRunning), Committed);
        await NowAsync();
        Assert.Equal(UpdateWaitingCode.TurnRunning, auto.State.WaitingCode);

        await GoIdleAsync("s1");
        // Install between turns' settled gap.
        time.Advance(AutoUpdater.SettleFor);

        await Wait.UntilAsync(() => updater.Applied, "the install at the quiet moment", TimeSpan.FromSeconds(5));
        Assert.Equal([Press, Press], Departed());
        Assert.Equal(Press, prefs.UpdateRequest);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_pressed_again_while_one_waits_replaces_it_without_downloading_again()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(WaitingWith(UpdateWaitingCode.TurnRunning), Committed);
        await NowAsync();
        Assert.Equal(UpdatePhase.Waiting, auto.State.Phase);

        // The person saw the confirmation again, and pressed: it goes at once, still busy.
        await NowAsync(Again, OneTurn);

        Assert.True(updater.Applied);
        Assert.Equal(1, updater.Downloads);
        Assert.Equal([Press, Again], Departed());
        Assert.Equal(Again, prefs.UpdateRequest);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_waiting_Update_now_15_minutes_past_its_signature_still_installs_at_the_next_quiet_moment_without_a_new_press()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        Departs(WaitingWith(UpdateWaitingCode.TurnRunning), Committed);
        await NowAsync();

        time.Advance(UpdateProtocol.NowLife + TimeSpan.FromHours(1));
        await auto.TickAsync();

        var state = auto.State;
        Assert.Null(state.Last);
        Assert.Equal((Press, true, UpdateWaitingCode.TurnRunning), (state.Request, state.RequestNow, state.WaitingCode));
        await GoIdleAsync("s1");
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => updater.Applied, "the install at the quiet moment", TimeSpan.FromSeconds(5));
        Assert.Equal(1, updater.Downloads);
        Assert.Equal([Press, Press], Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_waits_in_usage_check_while_a_Codex_usage_check_runs_spending_no_restart_slot()
    {
        await StartAsync();
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        Departs(Committed);

        await NowAsync();
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();

        var state = auto.State;
        Assert.Equal((UpdatePhase.Waiting, UpdateWaitingCode.UsageCheck, true, Press), (state.Phase, state.WaitingCode, state.RequestNow, state.Request));
        // Restart slots are spent only at the host's commit, which nothing asked for.
        Assert.Empty(Departed());
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task When_the_usage_check_ends_busy_is_compared_with_the_confirmation_again_before_the_lease()
    {
        await StartAsync();
        var finishing = true;
        var departedWhileHeld = false;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(finishing, finishing ? "Codex's app-server is still finishing" : null));
        // The host compares what is busy then with the confirmation (none: the machine was quiet)
        // before it takes the lease: a turn started during the hold sends it back to wait.
        host.On(HostOps.UpdateDepart, _ =>
        {
            departedWhileHeld |= finishing;
            return WaitingWith(UpdateWaitingCode.TurnRunning);
        });

        await NowAsync();
        Assert.Equal(UpdateWaitingCode.UsageCheck, auto.State.WaitingCode);
        finishing = false;
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();

        Assert.False(departedWhileHeld);
        Assert.Equal([Press], Departed());
        Assert.Equal((UpdatePhase.Waiting, UpdateWaitingCode.TurnRunning), (auto.State.Phase, auto.State.WaitingCode));
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_still_held_by_a_usage_check_after_11_minutes_ends_refused_usage_check()
    {
        await StartAsync();
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        Departs(Committed);

        await NowAsync();
        time.Advance(auto.UsageCheckAtMost - TimeSpan.FromSeconds(1));
        await auto.TickAsync();
        Assert.Equal(UpdateWaitingCode.UsageCheck, auto.State.WaitingCode);
        time.Advance(TimeSpan.FromSeconds(1));
        await auto.TickAsync();

        var state = auto.State;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.UsageCheck, Press), (state.Last!.Outcome, state.Last.Code, state.Last.Request));
        Assert.Equal(("0.2.0", (string?)null), (auto.Ready, state.Request));
        Assert.Empty(Departed());
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_whose_15_minutes_run_out_during_the_usage_check_wait_ends_usage_check_at_the_holds_end()
    {
        await StartAsync();
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        Departs(Committed);

        // Signed 5 minutes before the app had it downloaded: 10 minutes left, under the hold's 11.
        await NowAsync(life: UpdateProtocol.NowLife - TimeSpan.FromMinutes(5));
        time.Advance(UpdateProtocol.NowLife - TimeSpan.FromMinutes(5));
        await auto.TickAsync();
        Assert.Equal((Press, UpdateWaitingCode.UsageCheck), (auto.State.Request, auto.State.WaitingCode));
        time.Advance(auto.UsageCheckAtMost - (UpdateProtocol.NowLife - TimeSpan.FromMinutes(5)));
        await auto.TickAsync();

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.UsageCheck, Press), (last.Outcome, last.Code, last.Request));
        Assert.Empty(Departed());
        Assert.Equal("0.2.0", auto.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_new_press_during_the_usage_check_hold_replaces_the_first_without_restarting_the_11_minutes()
    {
        await StartAsync();
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        Departs(Committed);

        await NowAsync();
        time.Advance(TimeSpan.FromMinutes(6));
        await auto.TickAsync();
        await NowAsync(Again);
        Assert.Equal((Again, UpdateWaitingCode.UsageCheck), (auto.State.Request, auto.State.WaitingCode));
        // 11 minutes from the first press's hold, though the second has 10 of its own left.
        time.Advance(auto.UsageCheckAtMost - TimeSpan.FromMinutes(6));
        await auto.TickAsync();

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.UsageCheck, Again), (last.Outcome, last.Code, last.Request));
        Assert.Equal(1, updater.Downloads);
        Assert.Empty(Departed());
    }

    const string Third = "c3d4e5f6-0718-4293-a4b5-c6d7e8f90a1b";

    [Fact]
    [Trait("Category", "Network")]
    public async Task Presses_that_replace_one_another_during_the_usage_check_hold_before_it_is_looked_at_again_keep_its_11_minutes()
    {
        await StartAsync();
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        Departs(Committed);
        await NowAsync();
        time.Advance(TimeSpan.FromMinutes(6));
        await auto.TickAsync();

        // The second press's tick is held in its check; a third replaces it before the probe is
        // asked about again.
        updater.CheckGate = new TaskCompletionSource();
        var second = NowAsync(Again);
        await Wait.UntilAsync(() => updater.Checks == 2, "the second press's check");
        await NowAsync(Third);
        updater.CheckGate.SetResult();
        await second;
        Assert.Equal((Third, UpdateWaitingCode.UsageCheck), (auto.State.Request, auto.State.WaitingCode));
        time.Advance(auto.UsageCheckAtMost - TimeSpan.FromMinutes(6));
        await auto.TickAsync();

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.UsageCheck, Third), (last.Outcome, last.Code, last.Request));
        Assert.Empty(Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_whose_15_minutes_end_while_its_release_is_still_being_found_goes_on_to_the_host()
    {
        await StartAsync();
        Departs(Committed);
        updater.CheckGate = new TaskCompletionSource();
        var asked = NowAsync();
        await Wait.UntilAsync(() => updater.Checks == 1, "the check under way");

        time.Advance(UpdateProtocol.NowLife);
        Assert.Null(auto.State.Last);
        updater.CheckGate.SetResult();
        await asked;

        Assert.True(updater.Applied);
        Assert.Equal([Press], Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_sent_back_to_wait_while_this_machine_already_looks_quiet_goes_again_once_that_has_settled_not_at_the_next_minute()
    {
        await StartAsync();
        Departs(WaitingWith(UpdateWaitingCode.Unknown), Committed);

        await NowAsync();
        Assert.Equal(UpdateWaitingCode.Unknown, auto.State.WaitingCode);
        time.Advance(AutoUpdater.SettleFor);

        await Wait.UntilAsync(() => updater.Applied, "the install once the quiet moment settled", TimeSpan.FromSeconds(5));
        Assert.Equal([Press, Press], Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_waiting_Update_now_held_by_a_usage_check_at_its_quiet_moment_says_it_waits_for_the_turn_again_once_a_turn_starts()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var finishing = false;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(finishing, finishing ? "Codex's app-server is still finishing" : null));
        Departs(WaitingWith(UpdateWaitingCode.TurnRunning), Committed);
        await NowAsync();
        Assert.Equal(UpdateWaitingCode.TurnRunning, auto.State.WaitingCode);

        finishing = true;
        await GoIdleAsync("s1");
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => auto.State.WaitingCode == UpdateWaitingCode.UsageCheck, "the hold at the quiet moment", TimeSpan.FromSeconds(5));
        await host.SendAsync(Events.SessionUpsert, Make.Session("s1", SessionStatus.Working));
        await Wait.UntilAsync(() => connection.Sessions.Get("s1")?.Status == SessionStatus.Working, "the turn seen");
        await auto.TickAsync();

        Assert.Equal((UpdatePhase.Waiting, UpdateWaitingCode.TurnRunning), (auto.State.Phase, auto.State.WaitingCode));
        Assert.Equal([Press], Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_the_host_left_for_just_before_its_15_minutes_ended_is_installed_not_reported_expired()
    {
        await StartAsync();
        // The host commits within the press's life; its end passes while the answer comes back.
        host.On(HostOps.UpdateDepart, d =>
        {
            time.Advance(UpdateProtocol.NowLife);
            return Committed;
        });

        await NowAsync();

        Assert.True(updater.Applied);
        Assert.Equal(Press, prefs.UpdateRequest);
        Assert.Null(prefs.LastUpdate);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_file_held_during_committed_departure_is_checked_before_stop_or_handoff()
    {
        await StartAsync();
        var path = Path.Combine(app, "held-during-depart.dll");
        File.WriteAllText(path, "old install");
        FileStream? holder = null;
        var scans = 0;
        preflight = () =>
        {
            Interlocked.Increment(ref scans);
            try { using var check = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return null; }
            catch (IOException) { return "a fixture holding held-during-depart.dll"; }
        };
        host.On(HostOps.UpdateDepart, _ =>
        {
            holder = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            time.Advance(UpdateProtocol.NowLife);
            return Committed;
        });
        try
        {
            await NowAsync();
            Assert.Equal(2, scans);
            Assert.False(updater.Applied);
            Assert.False(prefs.UpdateHandedOver);
            Assert.Null(prefs.UpdatedFrom);
            Assert.Empty(host.Sent(HostOps.Stop));
            Assert.Contains("held-during-depart.dll", prefs.LastUpdate!.Reason, StringComparison.Ordinal);
        }
        finally { holder?.Dispose(); }
    }

    // #2884 review: an outside process taking an image the app already holds leaves the locked-file
    // set unchanged, so only a fresh Restart Manager scan sees it before the host stops.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_outside_holder_of_an_image_the_app_already_holds_is_found_before_stop_or_handoff(bool departing)
    {
        if (departing) { await StartAsync(); }
        else { await StartAsync(null, Make.Session("s1", SessionStatus.Working)); await auto.TickAsync(); }
        var path = Path.Combine(app, "held-by-the-app.dll");
        File.WriteAllText(path, "old install");
        using var own = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        FileStream? outside = null;
        var scans = 0;
        preflight = () => { Interlocked.Increment(ref scans); return outside is null ? null : "an outside fixture (pid 42)"; };
        void Take() => outside = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        host.On(HostOps.UpdateDepart, _ => { Take(); return Committed; });
        try
        {
            string? why;
            if (departing) { await NowAsync(); why = prefs.LastUpdate?.Reason; }
            else { why = await auto.RestartToUpdateAsync(_ => { Take(); return Task.FromResult(true); }); }
            Assert.Equal(2, scans);
            Assert.Contains("pid 42", why, StringComparison.Ordinal);
            Assert.False(updater.Applied);
            Assert.Empty(host.Sent(HostOps.Stop));
        }
        finally { outside?.Dispose(); }
    }

    // #2884 review: the host's stop can wait minutes on probes and other profiles after the last
    // scan before it; a holder appearing then is found by a scan after those waits, before apply.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_holder_appearing_while_the_host_stops_refuses_the_install_and_brings_the_host_back(bool departing)
    {
        if (departing) { await StartAsync(); }
        else { await StartAsync(null, Make.Session("s1", SessionStatus.Working)); await auto.TickAsync(); }
        processes.OnStart = () => host.Start();
        var taken = false;
        preflight = () => Volatile.Read(ref taken) ? "an outside fixture (pid 42)" : null;
        host.On(HostOps.UpdateDepart, _ => Committed);
        host.StopsWhenAsked(_ => Volatile.Write(ref taken, true));

        if (departing) { await NowAsync(); }
        else { await auto.RestartToUpdateAsync(_ => Task.FromResult(true)); }

        Assert.False(updater.Applied);
        Assert.Equal(UpdateOutcome.Failed, prefs.LastUpdate?.Outcome);
        Assert.Contains("pid 42", prefs.LastUpdate!.Reason, StringComparison.Ordinal);
        Assert.NotNull(prefs.UpdateRetryAt);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Single(processes.Started);
        Assert.False(manager.UpdateUnderWay);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Inconclusive_scans_do_not_block_manual_or_committed_updates(bool departing)
    {
        await StartAsync();
        await auto.TickAsync();
        var scans = 0;
        preflight = () => { Interlocked.Increment(ref scans); return InstallationFiles.Unknown; };
        host.On(HostOps.UpdateDepart, _ => Committed);

        var update = departing ? NowAsync() : auto.RestartToUpdateAsync();
        await time.FinishAsync(update);

        Assert.True(updater.Applied);
        Assert.True(prefs.UpdateHandedOver);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.InRange(scans, 3, 15);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_whose_15_minutes_end_while_the_host_tries_its_lease_ends_with_the_hosts_own_refusal()
    {
        await StartAsync();
        host.On(HostOps.UpdateDepart, d =>
        {
            time.Advance(UpdateProtocol.NowLife);
            return new UpdateDepartResult(UpdateDepartOutcome.Refused, ManageReason.NotQuiet);
        });

        await NowAsync();

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, ManageReason.NotQuiet, Press), (last.Outcome, last.Code, last.Request));
        Assert.Equal("0.2.0", auto.Ready);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_waiting_Update_now_that_finds_a_turn_started_while_it_was_looked_at_again_says_it_waits_for_the_turn_not_the_usage_check()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var finishing = false;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(finishing, finishing ? "Codex's app-server is still finishing" : null));
        Departs(WaitingWith(UpdateWaitingCode.TurnRunning), Committed);
        await NowAsync();
        finishing = true;
        await GoIdleAsync("s1");
        time.Advance(AutoUpdater.SettleFor);
        await Wait.UntilAsync(() => auto.State.WaitingCode == UpdateWaitingCode.UsageCheck, "the hold at the quiet moment", TimeSpan.FromSeconds(5));

        // The next look finds it quiet, then a turn starts while the machine is asked about.
        var turned = false;
        host.OnAsync(HostOps.Status, async _ =>
        {
            if (!turned)
            {
                turned = true;
                await UpsertAndWaitAsync(Make.Session("s1", SessionStatus.Working));
            }
            return host.Status;
        });
        await auto.TickAsync();

        Assert.True(turned);
        Assert.Equal((UpdatePhase.Waiting, UpdateWaitingCode.TurnRunning), (auto.State.Phase, auto.State.WaitingCode));
        Assert.Equal([Press], Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_press_that_replaces_an_Update_now_while_the_host_leaves_for_it_doesnt_take_its_place_in_the_install()
    {
        await StartAsync();
        // A plain Install from another device arrives while the host is asked to leave; the host
        // left for the Update now.
        host.On(HostOps.UpdateDepart, d =>
        {
            _ = auto.Ask(UpdateAskKind.Install, Again);
            return Committed;
        });

        await NowAsync();

        Assert.True(updater.Applied);
        Assert.Equal(Press, prefs.UpdateRequest);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_for_a_release_other_than_the_one_shown_is_refused_release_changed_and_nothing_departs()
    {
        await StartAsync();
        updater.Found = "0.3.0";
        Departs(Committed);

        await NowAsync();

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, UpdateCode.ReleaseChanged), (last.Outcome, last.Code));
        Assert.Empty(Departed());
        Assert.Equal("0.3.0", auto.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_whose_installation_files_are_held_is_refused_before_the_host_is_asked_to_leave()
    {
        await StartAsync();
        preflight = () => "the Windows Search indexer (pid 9)";
        Departs(Committed);

        var press = NowAsync();
        await time.FinishAsync(press);

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, ManageReason.Unavailable), (last.Outcome, last.Code));
        Assert.Equal(new UpdateBlockedException("the Windows Search indexer (pid 9)").Message, last.Reason);
        Assert.Empty(Departed());
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_Update_now_a_host_cant_be_asked_to_leave_for_ends_refused_unavailable_and_installs_nothing()
    {
        // No handler: the host answers it as an op it doesn't know.
        await StartAsync();

        await NowAsync();

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, ManageReason.Unavailable, Press), (last.Outcome, last.Code, last.Request));
        Assert.Single(Departed());
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_plain_Install_carries_no_code_and_is_never_asked_to_depart()
    {
        await StartAsync();
        Departs(Committed);
        others = "another profile's host (pid 77) runs from this installation";

        await AskedAsync(UpdateAskKind.Install);

        var state = auto.State;
        Assert.Equal((UpdateOutcome.Refused, (string?)null, false), (state.Last!.Outcome, state.Last.Code, state.RequestNow));
        others = null;
        await AskedAsync(UpdateAskKind.Install, Again);
        await TwoIdleTicksAsync();
        Assert.True(updater.Applied);
        Assert.Empty(Departed());
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Check_asked_for_finds_the_release_without_installing_it_when_automatic_updates_are_off()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();

        await AskedAsync(UpdateAskKind.Check);
        await TwoIdleTicksAsync();

        var state = auto.State;
        Assert.Equal(1, updater.Checks);
        Assert.Equal(("0.2.0", "What 0.2.0 changes", UpdatePhase.Idle, time.GetUtcNow() - TimeSpan.FromMinutes(2)), (state.Available, state.Notes, state.Phase, state.CheckedAt));
        Assert.False(state.Automatic);
        Assert.Null(state.Request);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_answered_from_the_machines_shared_copy_tells_the_devices_when_GitHub_was_asked_not_when_it_was_read()
    {
        prefs = prefs with { AutoUpdate = false };
        var asked = time.GetUtcNow() - TimeSpan.FromMinutes(8);
        updater.DiscoveredAt = asked;
        updater.CheckSource = "cdn";
        updater.GitHubRemaining = 37;
        updater.GitHubQuotaAt = asked - TimeSpan.FromMinutes(2);
        await StartAsync();

        await AskedAsync(UpdateAskKind.Check);
        await auto.TickAsync();

        Assert.Equal(1, updater.Checks);
        Assert.Equal(("0.2.0", asked), (auto.State.Available, auto.State.CheckedAt));
        Assert.Equal(("cdn", 37, updater.GitHubQuotaAt), (auto.State.CheckSource, auto.State.GitHubRemaining, auto.State.GitHubQuotaAt));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Install_asked_for_that_fails_says_so_and_the_host_comes_back()
    {
        await StartAsync();
        processes.OnStart = () => host.Start();
        updater.ApplyFails = new InvalidOperationException("the package is damaged");

        await AskedAsync(UpdateAskKind.Install);
        await TwoIdleTicksAsync();

        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Failed, "the package is damaged", "0.2.0", Press), (last.Outcome, last.Reason, last.To, last.Request));
        Assert.Null(prefs.UpdateRequest);
        Assert.Single(processes.Started);
    }

    List<UpdateReport> Reports() => [.. host.Sent(HostOps.UpdateReport).Select(r => r.Deserialize<UpdateReport>(ProtocolJson.Options)!)];

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_hosts_asks_reach_the_updater_once_each_and_the_host_hears_what_it_did_and_which_it_took()
    {
        prefs = prefs with { AutoUpdate = false };
        host.On(HostOps.UpdateReport, _ => new { ok = true });
        await StartAsync(FakeHost.StatusOf() with { UpdateAsks = [new UpdateAsk(Press, UpdateAskKind.Check, "pwa 1a2b3c4d", Make.T0)] });

        using var reporter = new UpdateReporter(connection, auto, log.Add);

        await Wait.UntilAsync(() => Reports().Any(r => r.Taken?.Contains(Press) == true) && Reports().Any(r => r.State.Available == "0.2.0"), "the check reported");
        Assert.Equal(1, updater.Checks);
        // The host's status again with the ask still in it (the report not yet applied there): it
        // is not asked for twice. Once the connection holds that status, the reporter has read it.
        var before = TestUi.Read(() => connection.Status);
        await host.SendAsync(HostOps.StatusEvent, host.Status);
        await Wait.UntilAsync(() => !ReferenceEquals(connection.Status, before), "the status again");
        Assert.Equal(1, updater.Checks);
        Assert.Single(log, l => l == "update: check asked for");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_press_the_app_comes_to_after_it_lapsed_at_the_host_is_refused_not_carried_out_late()
    {
        prefs = prefs with { AutoUpdate = false };
        host.On(HostOps.UpdateReport, _ => new { ok = true });
        var pressed = Make.T0 - UpdateProtocol.Lapses - TimeSpan.FromSeconds(1);
        await StartAsync(FakeHost.StatusOf() with { UpdateAsks = [new UpdateAsk(Press, UpdateAskKind.Install, "pwa 1a2b3c4d", pressed)] });

        using var reporter = new UpdateReporter(connection, auto, log.Add);

        await Wait.UntilAsync(() => Reports().Any(r => r.Taken?.Contains(Press) == true && r.State.Last?.Request == Press), "the lapse reported");
        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, AutoUpdater.Lapsed), (last.Outcome, last.Reason));
        Assert.Equal(0, updater.Checks);
        Assert.Null(auto.State.Request);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_restarted_host_is_told_at_once_and_an_unchanged_state_is_not_sent_again()
    {
        host.On(HostOps.UpdateReport, _ => new { ok = true });
        updater.Found = null;
        await StartAsync();
        using var reporter = new UpdateReporter(connection, auto, log.Add);
        await Wait.UntilAsync(() => Reports().Count >= 1, "the first report");
        await reporter.ReportAsync();
        var sent = Reports().Count;

        await host.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the host gone");
        host.Status = host.Status with { StartedAt = host.Status.StartedAt.AddMinutes(1) };
        host.Start();

        await Wait.UntilAsync(() => Reports().Count > sent, "the restarted host told");
        Assert.Equal("0.1.0", Reports()[^1].State.Current);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_copy_the_updater_cannot_update_says_so_and_takes_no_asks()
    {
        host.On(HostOps.UpdateReport, _ => new { ok = true });
        await StartAsync(FakeHost.StatusOf() with { UpdateAsks = [new UpdateAsk(Press, UpdateAskKind.Install, "pwa 1a2b3c4d", Make.T0)] });

        using var reporter = new UpdateReporter(connection, null, log.Add);

        await Wait.UntilAsync(() => Reports().Count >= 1, "the report");
        var report = Reports()[0];
        Assert.Equal((false, AutoUpdater.NotInstalled), (report.State.Installer, report.State.Unavailable));
        Assert.Null(report.Taken);
        // Nor says it carries Update now: the devices are told old-app.
        Assert.False(report.CarriesUpdateNow);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_app_tells_the_host_it_carries_Update_now_and_carries_one_the_host_hands_it_to_the_departure()
    {
        host.On(HostOps.UpdateReport, _ => new { ok = true });
        Departs(Committed);
        var ask = new UpdateAsk(Press, UpdateAskKind.Install, Phone, Make.T0, new UpdateNowAsk("0.2.0", null, Make.T0 + UpdateProtocol.NowLife));
        await StartAsync(FakeHost.StatusOf() with { UpdateAsks = [ask] });

        using var reporter = new UpdateReporter(connection, auto, log.Add);

        await Wait.UntilAsync(() => updater.Applied && Reports().Count >= 1, "the Update now carried out");
        Assert.All(Reports(), r => Assert.True(r.CarriesUpdateNow));
        Assert.Equal([Press], Departed());
        Assert.Single(log, l => l == $"update now: pressed on {Phone}, going over nothing busy");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_downloaded_in_the_background_is_offered_to_the_devices_as_available_not_as_installing_by_itself()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));

        await auto.TickAsync();

        var state = auto.State;
        Assert.Equal((UpdatePhase.Idle, "0.2.0", (string?)null, false), (state.Phase, state.Available, state.Waiting, state.Automatic));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_that_finds_nothing_newer_drops_the_release_an_earlier_check_found()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();
        await AskedAsync(UpdateAskKind.Check);
        Assert.Equal("0.2.0", auto.State.Available);

        // The feed changed, or pre-releases were turned off: nothing newer now.
        updater.Found = null;
        updater.Ready = null;
        time.Advance(AutoUpdater.CheckAgainAfter);
        await AskedAsync(UpdateAskKind.Check, "9b8c7d6e-5f40-4321-8abc-def012345678");

        Assert.Null(auto.State.Available);
        Assert.Equal(UpdateOutcome.Current, auto.State.Last!.Outcome);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_pipe_that_drops_under_a_host_still_running_is_told_again_when_it_comes_back()
    {
        host.On(HostOps.UpdateReport, _ => new { ok = true });
        updater.Found = null;
        await StartAsync();
        using var reporter = new UpdateReporter(connection, auto, log.Add);
        await Wait.UntilAsync(() => Reports().Count >= 1, "the first report");
        await reporter.ReportAsync();
        var sent = Reports().Count;

        // The same run of the host (its status unchanged), a new connection to it: the host forgot
        // the app when the old one closed.
        await host.StopAsync();
        await Wait.UntilAsync(() => connection.State != LinkState.Connected, "the pipe gone");
        host.Start();

        await Wait.UntilAsync(() => Reports().Count > sent, "the host told again");
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task What_Settings_checks_and_downloads_is_what_the_devices_are_told()
    {
        prefs = prefs with { AutoUpdate = false };
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        var told = new List<UpdateState>();
        auto.StateChanged += () => told.Add(auto.State);

        // Settings' Check, then its Download, through the updater they share.
        Assert.Equal("0.2.0", await shared.CheckAsync());
        await shared.DownloadAsync(_ => { });

        Assert.Contains(told, s => s.Phase == UpdatePhase.Checking);
        Assert.Contains(told, s => s.Phase == UpdatePhase.Downloading);
        Assert.Equal(("0.2.0", UpdatePhase.Idle), (auto.State.Available, auto.State.Phase));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Real_download_bytes_are_reported_but_only_a_checked_package_is_downloaded(bool badHash)
    {
        updater.ReportsDownloadFacts = true;
        await StartAsync();
        var during = new List<UpdateState>();
        updater.DownloadWithBytes = (progress, bytes) =>
        {
            bytes(3, 10);
            during.Add(auto.State);
            bytes(10, 10);
            progress(100);
            during.Add(auto.State);
        };
        if (badHash) { updater.DownloadFails = new PackageMismatchException("the package checksum did not match"); }

        await auto.TickAsync();

        Assert.Equal(new long?[] { 3, 10 }, during.Select(s => s.Bytes));
        Assert.All(during, s =>
        {
            Assert.Equal(10, s.Total);
            Assert.Equal(false, s.Downloaded);
        });
        Assert.Equal(!badHash, auto.State.Downloaded);
        Assert.Null(auto.State.Bytes);
        Assert.Null(auto.State.Total);
        Assert.Equal(badHash ? null : "0.2.0", auto.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_updater_without_download_facts_keeps_them_unknown_even_when_ready()
    {
        await StartAsync();
        await auto.TickAsync();

        Assert.Equal("0.2.0", auto.Ready);
        Assert.Null(auto.State.Bytes);
        Assert.Null(auto.State.Total);
        Assert.Null(auto.State.Downloaded);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Download_counts_from_a_replaced_feed_do_not_belong_to_the_new_feed()
    {
        updater.ReportsDownloadFacts = true;
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        UpdateState? moved = null;
        updater.DownloadWithBytes = (_, bytes) =>
        {
            bytes(3, 10);
            updater.Source = "another-feed";
            updater.Ready = null;
            shared.SourceChanged();
            bytes(10, 10);
            moved = auto.State;
        };
        updater.DownloadFails = new PackageMismatchException("the old feed did not finish");

        await auto.TickAsync();

        Assert.NotNull(moved);
        Assert.Null(moved.Bytes);
        Assert.Null(moved.Total);
        Assert.Null(moved.Downloaded);
    }

    [Fact]
    public async Task Byte_callbacks_queued_by_a_finished_download_cannot_repopulate_its_counts()
    {
        updater.ReportsDownloadFacts = true;
        var observed = new ObservedUpdater(updater, time);
        Action<long, long?>? queued = null;
        updater.DownloadWithBytes = (_, bytes) => queued = bytes;
        await observed.CheckAsync();
        await observed.DownloadAsync(_ => { });

        Assert.NotNull(queued);
        queued(10, 10);

        Assert.Null(observed.Bytes);
        Assert.Null(observed.Total);
    }

    [Fact]
    public async Task A_new_release_found_after_a_download_has_none_of_the_old_releases_counts()
    {
        updater.ReportsDownloadFacts = true;
        updater.DownloadGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        updater.DownloadWithBytes = (_, bytes) => bytes(3, 10);
        var observed = new ObservedUpdater(updater, time);
        await observed.CheckAsync();
        var downloading = observed.DownloadAsync(_ => { });
        Assert.Equal(3, observed.Bytes);

        // A download under way completes first: the check is put off, so the release downloading keeps its own counts.
        updater.Found = "0.3.0";
        await observed.CheckAsync();
        var during = (observed.Found, observed.Bytes, observed.Total);
        updater.DownloadGate.SetResult();
        await downloading;
        Assert.Equal(("0.2.0", (long?)3, (long?)10), during);

        // The newer release is found once it has ended, and none of the old release's counts go with it.
        await observed.CheckAsync();
        Assert.Equal("0.3.0", observed.Found);
        Assert.Equal(((long?)null, (long?)null), (observed.Bytes, observed.Total));
    }

    // Copilot's review of 8898ae93: a check on the old source, then Include pre-releases changed
    // (Settings, through the updater they share). Velopack drops what it found and downloaded on
    // the old source; the new one has a pre-release.
    async Task SwitchedToPrereleasesAfterACheckAsync()
    {
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal(("0.2.0", 1), (auto.Ready, updater.Checks));
        shared.SourceChanged();
        updater.Found = "0.3.0-pre.1";
        updater.Ready = null;
        Assert.Null(auto.Ready);
    }

    // Copilot's review of 35d9157a: feed.txt changed, with no word from the app. A failure on feed A
    // held the same version on feed B for up to four hours.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_failed_download_on_one_feed_holds_nothing_on_another()
    {
        var observed = new ObservedUpdater(updater, time);
        updater.Source = "feed-a";
        updater.DownloadFails = new IOException("the connection was reset");
        Assert.Equal("0.2.0", await observed.CheckAsync());
        await Assert.ThrowsAsync<IOException>(() => observed.DownloadAsync(_ => { }));
        Assert.NotNull(observed.RetryAt);

        updater.Source = "feed-b";
        updater.DownloadFails = null;
        Assert.Equal("0.2.0", await observed.CheckAsync());
        await observed.DownloadAsync(_ => { });

        Assert.Equal((2, "0.2.0"), (updater.Downloads, observed.Ready));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_download_that_fails_after_its_feed_changed_holds_nothing_on_the_new_feed()
    {
        var observed = new ObservedUpdater(updater, time);
        updater.Source = "feed-a";
        Assert.Equal("0.2.0", await observed.CheckAsync());
        updater.OnDownload = () => updater.Source = "feed-b";
        updater.DownloadFails = new IOException("the connection was reset");
        await Assert.ThrowsAsync<IOException>(() => observed.DownloadAsync(_ => { }));

        (updater.OnDownload, updater.DownloadFails) = (null, null);
        Assert.Equal("0.2.0", await observed.CheckAsync());
        await observed.DownloadAsync(_ => { });

        Assert.Equal((2, "0.2.0"), (updater.Downloads, observed.Ready));
    }

    // Copilot's review of 35d9157a: Settings downloaded a release the background updates had not
    // adopted yet; Restart to update adopts it, and the banner shows it at once, Not now or not.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_Settings_downloaded_shows_in_the_banner_as_soon_as_Restart_to_update_adopts_it()
    {
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        updater.Ready = "0.2.0";
        Assert.Null(auto.Pending);
        var told = 0;
        auto.StateChanged += () => told++;

        Assert.Equal(AutoUpdater.NotNow, await auto.RestartToUpdateAsync(_ => Task.FromResult(false)));

        Assert.Equal("0.2.0", auto.Ready);
        Assert.True(told > 0);
    }

    // The rebase onto #923: a rate-limit hold is the old source's answer, like its cached check
    // (a feed.txt elsewhere has no such limit), so the new source is asked at once.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_rate_limit_hold_on_the_old_source_does_not_hold_the_new_one()
    {
        updater.Source = "feed-a";
        await StartAsync();
        updater.CheckFails = Limited(time.GetUtcNow() + TimeSpan.FromHours(2));
        await auto.TickAsync();
        Assert.Equal(1, updater.Checks);
        updater.CheckFails = null;

        updater.Source = "feed-b";
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();

        Assert.Equal(2, updater.Checks);
        Assert.Equal("0.2.0", auto.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_device_check_right_after_the_source_changes_asks_the_new_source()
    {
        await SwitchedToPrereleasesAfterACheckAsync();

        await AskedAsync(UpdateAskKind.Check, "check-after-switch");

        Assert.Equal(2, updater.Checks);
        Assert.Equal("0.3.0-pre.1", auto.State.Available);
        Assert.NotEqual(UpdateOutcome.Current, auto.State.Last?.Outcome);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_device_install_right_after_the_source_changes_asks_the_new_source_and_is_kept()
    {
        await SwitchedToPrereleasesAfterACheckAsync();

        await AskedAsync(UpdateAskKind.Install);

        Assert.Equal(2, updater.Checks);
        Assert.Equal("0.3.0-pre.1", auto.State.Available);
        Assert.NotEqual(UpdateOutcome.Current, auto.State.Last?.Outcome);
        // Waiting for the host to be idle long enough, to install the new source's release.
        Assert.Equal(Press, auto.State.Request);
        Assert.Equal("0.3.0-pre.1", auto.Pending);
    }

    [Theory]
    [InlineData(true, "installing")]
    [InlineData(false, "downloading")]
    [Trait("Category", "Network")]
    public async Task An_update_from_Settings_that_fails_is_what_the_devices_are_told_at_once(bool recorded, string step)
    {
        prefs = prefs with { AutoUpdate = false };
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        var told = new List<UpdateState>();
        auto.StateChanged += () => told.Add(auto.State);

        AutoUpdater.Failed(() => prefs, p => prefs = p, shared, "0.2.0", "the host did not stop", recorded, time);

        var last = Assert.Single(told).Last!;
        Assert.Equal((UpdateOutcome.Failed, "0.2.0", "the host did not stop"), (last.Outcome, last.To, last.Reason));
        Assert.Equal(step, last.Step);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_pressed_beside_an_install_an_update_answered_is_reported_unfinished_after_the_restart()
    {
        await StartAsync();
        prefs = prefs with
        {
            UpdateInstallPress = new(Press),
            UpdateCheckAsked = "5d0c1e2f-3a4b-4c5d-8e6f-7a8b9c0d1e2f",
            LastUpdate = new UpdateResult { Outcome = UpdateOutcome.Updated, Request = Press, At = time.GetUtcNow() },
        };

        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);

        var last = restarted.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, AutoUpdater.Restarted, "5d0c1e2f-3a4b-4c5d-8e6f-7a8b9c0d1e2f"), (last.Outcome, last.Reason, last.Request));
        Assert.Null(prefs.UpdateCheckAsked);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_whose_download_failed_is_still_reported_as_there()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync();

        await AskedAsync(UpdateAskKind.Check);

        Assert.Equal("0.2.0", auto.State.Available);
        Assert.Equal((UpdateOutcome.Failed, "the connection was reset"), (auto.State.Last!.Outcome, auto.State.Last.Reason));
        Assert.Equal("downloading", auto.State.Last.Step);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_feed_check_that_fails_did_not_reach_the_download_step()
    {
        updater.CheckFails = new IOException("the feed is offline");
        await StartAsync();

        await AskedAsync(UpdateAskKind.Check);

        Assert.Equal(UpdateOutcome.Failed, auto.State.Last!.Outcome);
        Assert.Null(auto.State.Last.Step);
        Assert.Equal(0, updater.Downloads);
    }

    [Theory]
    [InlineData(UpdateOutcome.Updated, null)]
    [InlineData(UpdateOutcome.Failed, Press)]
    [Trait("Category", "Network")]
    public async Task A_background_download_failure_and_its_retry_preserve_the_unseen_update_or_press_outcome(UpdateOutcome outcome, string? request)
    {
        var last = new UpdateResult { Outcome = outcome, From = "0.0.9", To = "0.1.0", Request = request, At = time.GetUtcNow() };
        prefs = prefs with { LastUpdate = last };
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync();

        await auto.TickAsync();

        Assert.Equal(1, updater.Downloads);
        Assert.Equal(last, auto.State.Last);
        time.Advance(ObservedUpdater.DownloadAgainAfter);
        await auto.TickAsync();
        Assert.Equal(2, updater.Downloads);
        Assert.Equal(last, auto.State.Last);
        Assert.Contains(log, line => line.Contains("the connection was reset", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_pressed_while_another_runs_gets_a_check_of_its_own()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.Found = null;
        await StartAsync();
        updater.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        const string Second = "9b8c7d6e-5f40-4321-8abc-def012345678";

        var first = auto.Ask(UpdateAskKind.Check, Press);
        await Wait.UntilAsync(() => updater.Checks == 1, "the first check under way");
        // A minute on, so the first check does not answer for it.
        time.Advance(AutoUpdater.CheckAgainAfter);
        await auto.Ask(UpdateAskKind.Check, Second);
        updater.CheckGate.SetResult();
        await first;

        Assert.Equal(2, updater.Checks);
        Assert.Equal((UpdateOutcome.Current, Second), (auto.State.Last!.Outcome, auto.State.Last.Request));
        Assert.Null(auto.State.Request);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_pressed_while_another_is_looked_at_is_looked_at_too_before_anything_downloads()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync();
        const string Second = "9b8c7d6e-5f40-4321-8abc-def012345678";
        others = "another profile's host (pid 77) runs from this installation";
        var pressed = false;
        // The second press comes while the first is being looked at.
        othersProbe = () =>
        {
            if (!pressed) { pressed = true; _ = auto.Ask(UpdateAskKind.Install, Second); }
            return others;
        };

        await auto.Ask(UpdateAskKind.Install, Press);
        await Wait.UntilAsync(() => auto.State.Last?.Request == Second, "the second press answered");

        Assert.Equal((0, 0), (updater.Checks, updater.Downloads));
        Assert.Equal((UpdateOutcome.Refused, others), (auto.State.Last!.Outcome, auto.State.Last.Reason));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Downloads_turned_on_hours_after_a_check_found_a_release_install_nothing_by_themselves()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await AskedAsync(UpdateAskKind.Check);
        Assert.Equal("0.2.0", auto.Pending);
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();

        time.Advance(TimeSpan.FromHours(7));
        prefs = prefs with { AutoUpdate = true };
        await auto.TickAsync();
        await GoIdleAsync("s1");
        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Equal("0.2.0", auto.Ready);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task An_install_pressed_hours_after_the_release_was_found_goes_at_once_over_the_busy_sessions(bool automaticWhenFound)
    {
        prefs = prefs with { AutoUpdate = automaticWhenFound };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        // Found by a check pressed from a device, or by the automatic updates, which were then
        // turned off: either way never installed by itself.
        if (automaticWhenFound) { await auto.TickAsync(); } else { await AskedAsync(UpdateAskKind.Check); }
        Assert.Equal("0.2.0", auto.Pending);
        prefs = prefs with { AutoUpdate = false };

        time.Advance(TimeSpan.FromHours(7));
        Assert.False(updater.Applied);
        await AskedAsync(UpdateAskKind.Install, "9b8c7d6e-5f40-4321-8abc-def012345678");

        Assert.True(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Presses_within_a_minute_of_a_check_are_answered_from_it_without_asking_the_feed_again()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.Found = null;
        await StartAsync();

        await AskedAsync(UpdateAskKind.Check);
        await AskedAsync(UpdateAskKind.Check, "9b8c7d6e-5f40-4321-8abc-def012345678");
        await AskedAsync(UpdateAskKind.Install, "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        Assert.Equal(1, updater.Checks);
        Assert.Equal((UpdateOutcome.Current, "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d"), (auto.State.Last!.Outcome, auto.State.Last.Request));

        time.Advance(AutoUpdater.CheckAgainAfter);
        await AskedAsync(UpdateAskKind.Check, "1b2c3d4e-5f60-4b7c-8d9e-0f1a2b3c4d5e");
        Assert.Equal(2, updater.Checks);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_from_Settings_that_succeeds_ends_the_failure_a_press_soon_after_would_be_answered_with()
    {
        prefs = prefs with { AutoUpdate = false };
        shared = new ObservedUpdater(updater, time);
        updater.CheckFails = new HttpRequestException("No such host is known.");
        await StartAsync();
        await AskedAsync(UpdateAskKind.Check);
        Assert.Equal(UpdateOutcome.Failed, auto.State.Last!.Outcome);

        // Settings checks, a few seconds on, and the feed answers this time.
        updater.CheckFails = null;
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal("0.2.0", await shared.CheckAsync());
        await AskedAsync(UpdateAskKind.Check, "9b8c7d6e-5f40-4321-8abc-def012345678");

        Assert.Equal(Press, auto.State.Last!.Request);
        Assert.Equal("0.2.0", auto.State.Available);
        Assert.Equal(2, updater.Checks);
    }

    // Downloads as Velopack's does: one at a time, a second while one runs failing at once (its
    // global update lock), not waiting.
    sealed class GatedDownloads : IUpdater
    {
        public readonly TaskCompletionSource Gate = new();
        public int Downloads;
        bool running;
        public string? InstalledVersion => "0.1.0";
        public string? PendingNotes => null;
        public string? Ready { get; private set; }
        public Task<string?> CheckAsync() => Task.FromResult<string?>("0.2.0");
        public async Task DownloadAsync(Action<int> progress)
        {
            if (running) { throw new IOException("could not acquire the update lock: another update is under way"); }
            running = true;
            Downloads++;
            try
            {
                progress(40);
                await Gate.Task;
                Ready = "0.2.0";
            }
            finally { running = false; }
        }
        public void ApplyAndRestart(string version, Action? handedOver = null) { }
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_check_pressed_while_Settings_downloads_waits_for_that_download_rather_than_failing()
    {
        prefs = prefs with { AutoUpdate = false };
        var gated = new GatedDownloads();
        shared = new ObservedUpdater(gated, time);
        await StartAsync();
        // Settings' Check, then its Download, still running.
        await shared.CheckAsync();
        var settingsDownload = shared.DownloadAsync(_ => { });

        var ask = auto.Ask(UpdateAskKind.Check, Press);
        gated.Gate.SetResult();
        await settingsDownload;
        await ask;

        Assert.Equal(1, gated.Downloads);
        Assert.Null(auto.State.Last);
        Assert.Equal(("0.2.0", "0.2.0"), (auto.State.Available, auto.Pending));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task Try_again_now_downloads_once_before_the_hold_ends_without_replaying_the_press()
    {
        shared = new ObservedUpdater(updater, time);
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true, "Codex's app-server is still finishing"));
        await auto.TickAsync();
        Assert.Equal(1, updater.Downloads);
        Assert.NotNull(shared.RetryAt);

        time.Advance(TimeSpan.FromMinutes(2));
        updater.DownloadFails = null;
        updater.CheckFails = new IOException("the feed is offline");
        await auto.Ask(UpdateAskKind.Install, Press);
        await auto.Ask(UpdateAskKind.Install, Press);
        await auto.TickAsync();

        Assert.Equal(2, updater.Downloads);
        Assert.Equal(1, updater.Checks);
        Assert.Equal("0.2.0", shared.Ready);
        Assert.Equal((UpdatePhase.Waiting, Press), (auto.State.Phase, auto.State.Request));
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Try_again_now_that_fails_keeps_background_retries_held_and_the_failure_backoff(bool signed)
    {
        shared = new ObservedUpdater(updater, time);
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal(1, updater.Downloads);
        time.Advance(TimeSpan.FromMinutes(2));
        if (signed) { await NowAsync(); }
        else { await auto.Ask(UpdateAskKind.Install, Press); }
        var counts = new List<int> { updater.Downloads };
        var retryAt = shared.RetryAt;
        await auto.Ask(UpdateAskKind.Install, Press);
        counts.Add(updater.Downloads);
        time.Advance(TimeSpan.FromMinutes(8));
        await auto.TickAsync();
        counts.Add(updater.Downloads);
        time.Advance(TimeSpan.FromMinutes(11));
        await auto.TickAsync();
        counts.Add(updater.Downloads);
        time.Advance(TimeSpan.FromMinutes(1));
        await auto.TickAsync();
        counts.Add(updater.Downloads);

        Assert.Equal([2, 2, 2, 2, 3], counts);
        Assert.Equal(Make.T0 + TimeSpan.FromMinutes(22), retryAt);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task A_retry_stays_bound_to_the_release_selected_before_its_download_starts(bool anotherFailure)
    {
        shared = new ObservedUpdater(updater, time);
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        await auto.TickAsync();
        updater.CheckGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var otherCheck = shared.CheckAsync();
        Assert.False(otherCheck.IsCompleted);
        Task? otherDownload = null;
        var changed = false;
        shared.Changed += () =>
        {
            if (changed || shared.Phase != UpdatePhase.Downloading) { return; }
            changed = true;
            // Settings' already-running check finishes after Install selected the failed release.
            updater.Found = "0.3.0";
            if (anotherFailure) { otherDownload = shared.DownloadAsync(_ => { }); }
            else { updater.DownloadFails = null; }
            updater.CheckGate.SetResult();
        };
        time.Advance(TimeSpan.FromMinutes(2));

        await auto.Ask(UpdateAskKind.Install, Press);

        Assert.Equal("0.3.0", await otherCheck);
        if (anotherFailure)
        {
            Assert.NotNull(otherDownload);
            await Assert.ThrowsAsync<IOException>(() => otherDownload);
        }
        Assert.Equal(anotherFailure ? 2 : 1, updater.Downloads);
        Assert.Equal(anotherFailure ? Make.T0 + TimeSpan.FromMinutes(12) : (DateTimeOffset?)null, shared.RetryAt);
        Assert.Null(shared.Ready);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_download_that_failed_in_Settings_is_not_tried_again_for_a_while_by_a_devices_press()
    {
        prefs = prefs with { AutoUpdate = false };
        shared = new ObservedUpdater(updater, time);
        await StartAsync();
        updater.DownloadFails = new IOException("the connection was reset");
        await shared.CheckAsync();
        await Assert.ThrowsAsync<IOException>(() => shared.DownloadAsync(_ => { }));
        updater.DownloadFails = null;

        time.Advance(TimeSpan.FromMinutes(2));
        await AskedAsync(UpdateAskKind.Check);

        Assert.Equal(1, updater.Downloads);
        Assert.Equal(UpdateOutcome.Failed, auto.State.Last!.Outcome);
        Assert.Contains("trying again soon", auto.State.Last.Reason);
        time.Advance(AutoUpdater.DownloadAgainAfter);
        await AskedAsync(UpdateAskKind.Check, "9b8c7d6e-5f40-4321-8abc-def012345678");
        Assert.Equal(2, updater.Downloads);
    }

    [Fact]
    public async Task A_download_waiting_on_one_that_fails_does_not_try_again_at_once()
    {
        var inner = new GatedDownloads();
        var observed = new ObservedUpdater(inner, time);
        await observed.CheckAsync();
        var first = observed.DownloadAsync(_ => { });
        var second = observed.DownloadAsync(_ => { });

        inner.Gate.SetException(new IOException("the connection was reset"));

        await Assert.ThrowsAsync<IOException>(() => first);
        await Assert.ThrowsAsync<DownloadHeldException>(() => second);
        Assert.Equal(1, inner.Downloads);
    }

    [Fact]
    public async Task Overlapping_downloads_from_Settings_and_the_app_both_end_well_with_the_release_downloaded_once()
    {
        var inner = new GatedDownloads();
        var observed = new ObservedUpdater(inner, time);
        Assert.Equal("0.2.0", await observed.CheckAsync());
        var first = observed.DownloadAsync(_ => { });
        var second = observed.DownloadAsync(_ => { });
        Assert.False(second.IsCompleted);
        Assert.Equal((UpdatePhase.Downloading, (int?)40), (observed.Phase, observed.Progress));

        inner.Gate.SetResult();
        await first;
        await second;

        Assert.Equal(1, inner.Downloads);
        Assert.Equal("0.2.0", observed.Ready);
        Assert.Equal((UpdatePhase.Idle, (int?)null), (observed.Phase, observed.Progress));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_download_that_failed_is_not_tried_again_for_a_while_however_often_a_device_checks()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.DownloadFails = new IOException("the connection was reset");
        await StartAsync();
        await AskedAsync(UpdateAskKind.Check);
        Assert.Equal(1, updater.Downloads);

        time.Advance(TimeSpan.FromMinutes(2));
        await AskedAsync(UpdateAskKind.Check, "9b8c7d6e-5f40-4321-8abc-def012345678");
        Assert.Equal(1, updater.Downloads);
        Assert.Equal(UpdateOutcome.Failed, auto.State.Last!.Outcome);
        Assert.Contains("trying again soon", auto.State.Last.Reason);

        updater.DownloadFails = null;
        time.Advance(AutoUpdater.DownloadAgainAfter);
        await AskedAsync(UpdateAskKind.Check, "0a1b2c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d");
        Assert.Equal(2, updater.Downloads);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_pressed_and_not_carried_out_when_the_app_restarts_is_carried_out_by_the_next_start()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var finishing = true;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(finishing, finishing ? "Codex's app-server is still finishing" : null));
        await AskedAsync(UpdateAskKind.Install);
        Assert.Equal((UpdatePhase.Waiting, Press), (auto.State.Phase, auto.State.Request));

        // The app quit, or the machine restarted, while the usage check ran.
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        finishing = false;
        await restarted.TickAsync();
        time.Advance(TimeSpan.FromMinutes(2));
        await restarted.TickAsync();

        Assert.True(updater.Applied);
        Assert.Equal(Press, prefs.UpdateRequest);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_waiting_press_survives_process_loss_without_installing_over_the_turn()
    {
        prefs = prefs with { AutoUpdate = false };
        var file = Path.Combine(app, "settings.json");
        saved = p => p.Save(file);
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(true));
        await AskedAsync(UpdateAskKind.Install);

        prefs = AppPreferences.Load(file);
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => { p.Save(file); prefs = p; }, log.Add, _ => null, time);

        await restarted.TickAsync();
        Assert.Equal(Press, restarted.State.Request);
        Assert.Null(prefs.LastUpdate);
        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        prefs = AppPreferences.Load(file);
        Assert.Equal(Press, new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time).State.Request);
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData("0.1.0", UpdateOutcome.Failed)]
    [InlineData("0.2.0", UpdateOutcome.Updated)]
    public async Task An_installer_return_supersedes_the_durable_installing_phase(string current, UpdateOutcome outcome)
    {
        var file = Path.Combine(app, "settings.json");
        saved = p => p.Save(file);
        await StartAsync();
        await auto.TickAsync();
        Assert.Null(await auto.RestartToUpdateAsync());
        prefs = AppPreferences.Load(file);
        Assert.Equal(UpdatePhase.Installing, prefs.UpdateInProgress!.Phase);

        updater.InstalledVersion = current;
        AutoUpdater.Announce(() => prefs, p => { p.Save(file); prefs = p; }, updater, new Toasts(), log.Add, time);
        prefs = AppPreferences.Load(file);
        Assert.Null(prefs.UpdateInProgress);
        var last = prefs.LastUpdate;
        Assert.Equal(outcome, last!.Outcome);
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        Assert.Equal(last, restarted.State.Last);
        Assert.Null(restarted.State.Request);
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_automatic_ready_wait_preserves_its_last_outcome_across_process_loss(bool refused)
    {
        InstallBetweenTurns();
        prefs = prefs with { InstallHold = true };
        var file = Path.Combine(app, "settings.json");
        saved = p => p.Save(file);
        await StartAsync(null, Make.Session("s1", SessionStatus.Waiting) with { Question = Make.Approval() });
        await auto.TickAsync();
        if (refused) { await auto.Ask(UpdateAskKind.Check, Press, time.GetUtcNow() - UpdateProtocol.Lapses * 2); }
        Assert.Equal(UpdatePhase.Waiting, auto.State.Phase);
        var last = auto.State.Last;
        Assert.Null(prefs.UpdateInProgress);

        prefs = AppPreferences.Load(file);
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        Assert.Equal(last, restarted.State.Last);
        Assert.DoesNotContain(log, line => line.Contains("interrupted", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_press_taken_before_the_app_restarted_is_not_carried_out_again()
    {
        prefs = prefs with { AutoUpdate = false };
        updater.Found = null;
        await StartAsync();
        await AskedAsync(UpdateAskKind.Check);
        Assert.Equal(1, updater.Checks);

        // The app restarted while the host still listed the press (the report it was taken lost).
        var restarted = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p, log.Add, _ => null, time);
        time.Advance(AutoUpdater.CheckAgainAfter);
        await restarted.Ask(UpdateAskKind.Check, Press);

        Assert.Equal(1, updater.Checks);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_asked_for_is_not_carried_out_once_the_machine_has_become_read_only()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(null, Make.Session("s1", SessionStatus.Working));
        var finishing = true;
        host.On(HostOps.ProbeHold, _ => new ProbeHoldResult(finishing, finishing ? "Codex's app-server is still finishing" : null));
        await AskedAsync(UpdateAskKind.Install);
        Assert.Equal(UpdatePhase.Waiting, auto.State.Phase);

        // agent-ha-bridge started there while the install waited for a usage check.
        host.Status = host.Status with { ReadOnly = "agent-ha-bridge is running for this user" };
        finishing = false;
        await TwoIdleTicksAsync();

        Assert.False(updater.Applied);
        Assert.Empty(host.Sent(HostOps.Stop));
        var last = auto.State.Last!;
        Assert.Equal((UpdateOutcome.Refused, Press), (last.Outcome, last.Request));
        Assert.Contains("read-only for other devices now: agent-ha-bridge is running", last.Reason);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_install_asked_for_on_a_read_only_machine_is_refused_before_anything_downloads()
    {
        prefs = prefs with { AutoUpdate = false };
        await StartAsync(FakeHost.StatusOf() with { ReadOnly = "delivery.readOnly is set in config.json" });

        await AskedAsync(UpdateAskKind.Install);

        Assert.Equal((0, 0), (updater.Checks, updater.Downloads));
        Assert.Equal(UpdateOutcome.Refused, auto.State.Last!.Outcome);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_development_copy_refuses_what_it_is_asked()
    {
        updater.InstalledVersion = null;
        await StartAsync();

        await AskedAsync(UpdateAskKind.Install);

        Assert.Equal(UpdateOutcome.Refused, auto.State.Last!.Outcome);
        Assert.Equal(AutoUpdater.NotInstalled, auto.State.Unavailable);
        Assert.False(auto.State.Installer);
        Assert.Equal(0, updater.Checks);
    }

    [Fact]
    public async Task The_banner_keeps_Restart_to_update_after_a_restart_that_did_not_install_and_says_why()
    {
        const string why = "another profile's host (pid 77) runs from this installation";
        var restarts = 0;
        var ready = "0.2.0";
        var banner = new AppUpdateViewModel(() => ready, _ => { restarts++; return Task.FromResult<string?>(why); });
        Assert.Equal((true, true), (banner.Shown, banner.CanRestart));
        Assert.Equal("Version 0.2.0 is ready. Restart to update.", banner.Message);

        await banner.RestartAsync(_ => Task.FromResult(true));

        Assert.Equal(1, restarts);
        Assert.Equal((true, true), (banner.Shown, banner.CanRestart));
        Assert.Equal("The update didn't install because another bridge profile is running from this installation. Details: " + why + ". " + AppUpdateViewModel.SlotInstallsHint, banner.Message);

        // Another release ready since: that failure is old news.
        ready = "0.3.0";
        banner.Changed();
        Assert.Equal("Version 0.3.0 is ready. Restart to update.", banner.Message);
    }

    // Copilot's review of 4aa1cb96: the button was disabled as soon as it was pressed, so a refused
    // restart left keyboard focus nowhere (ui.md §9.1 A4).
    [Fact]
    public async Task The_banners_button_stays_while_a_restart_is_checked_and_a_second_press_does_nothing()
    {
        var restarts = 0;
        var probing = new TaskCompletionSource<string?>();
        var banner = new AppUpdateViewModel(() => "0.2.0", _ => { restarts++; return probing.Task; });

        var first = banner.RestartAsync(_ => Task.FromResult(true));
        Assert.True(banner.Offered);
        await banner.RestartAsync(_ => Task.FromResult(true));
        Assert.Equal(1, restarts);

        probing.SetResult("another profile's host (pid 77) runs from this installation");
        await first;
        Assert.Equal((true, true), (banner.Offered, banner.CanRestart));
    }

    // Creative on #719 (6643004091), ui.md §9.1 A6: the bar is a polite live region, its words
    // said once each time they change (ready, restarting, failed), and not again unchanged.
    [Fact]
    public async Task The_banner_announces_each_change_of_its_words_once()
    {
        const string why = "another profile's host (pid 77) runs from this installation";
        var said = new List<string>();
        AppUpdateViewModel banner = null!;
        banner = new AppUpdateViewModel(() => "0.2.0", _ => { said.Add("during: " + banner.Message); return Task.FromResult<string?>(why); });
        banner.Announced += () => said.Add(banner.Message);

        banner.Changed();
        banner.Changed();
        await banner.RestartAsync(_ => Task.FromResult(true));
        banner.Changed();

        Assert.Equal(["Version 0.2.0 is ready. Restart to update.", "Restarting to update\u2026", "during: Restarting to update\u2026",
            "The update didn't install because another bridge profile is running from this installation. Details: " + why + ". " + AppUpdateViewModel.SlotInstallsHint], said);
    }

    [Fact]
    public async Task The_banner_says_nothing_went_wrong_when_the_person_chose_Not_now_and_never_says_it_restarts_while_it_asks()
    {
        var banner = new AppUpdateViewModel(() => "0.2.0", async confirm => await confirm!("1 session here has a turn running.") ? null : AutoUpdater.NotNow);
        var whileAsked = "";

        await banner.RestartAsync(_ => { whileAsked = banner.Message; return Task.FromResult(false); });

        Assert.Equal("Version 0.2.0 is ready. Restart to update.", whileAsked);
        Assert.Equal(whileAsked, banner.Message);
        Assert.Equal((true, true), (banner.Shown, banner.CanRestart));
    }

    // Copilot's review of 4aa1cb96: a download Settings' newer find overtook ended without its
    // package ready, and the release was still announced as ready.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_download_that_ends_without_its_package_ready_is_not_announced()
    {
        await StartAsync();
        // The download ends, but what it fetched is no longer the updater's ready package.
        updater.OnDownload = () => updater.Found = null;

        await auto.TickAsync();

        Assert.Null(auto.Pending);
        Assert.Null(auto.Ready);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_release_overtaken_by_a_newer_one_not_yet_downloaded_is_not_offered()
    {
        await StartAsync();
        await auto.TickAsync();
        Assert.Equal("0.2.0", auto.Ready);

        // A later check finds a newer release, whose download fails.
        updater.Found = "0.3.0";
        updater.Ready = null;
        updater.DownloadFails = new IOException("the connection was reset");
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();

        Assert.Null(auto.Ready);
        Assert.False(updater.Applied);
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_tick_while_Restart_to_update_installs_neither_checks_nor_takes_the_install_from_it()
    {
        await StartAsync();
        processes.OnStart = () => host.Start();
        var (stopAsked, letGo) = HeldStop();
        await auto.TickAsync();
        var checks = updater.Checks;

        var restart = Task.Run(() => auto.RestartToUpdateAsync());
        await stopAsked;
        time.Advance(AutoUpdater.CheckEvery);
        await auto.TickAsync();
        Assert.Equal(checks, updater.Checks);
        Assert.Equal(UpdatePhase.Installing, auto.State.Phase);

        letGo();
        Assert.Null(await restart);
        Assert.True(updater.Applied);
    }
}
