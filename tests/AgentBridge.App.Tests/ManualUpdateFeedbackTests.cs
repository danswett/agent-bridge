using AgentBridge.App.Core;
using AgentBridge.Local;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ManualUpdateFeedbackTests
{
    // #10449: an Updating screen held for minutes by sessions in a turn says how many and until when, instead of looking hung.
    [Fact]
    public void The_Updating_screen_says_how_many_sessions_it_waits_for_and_until_when()
    {
        UpdateTurnWait? wait = null;
        var until = new DateTimeOffset(2026, 12, 28, 17, 40, 0, TimeSpan.Zero);
        var screen = new AppUpdateViewModel(() => null, _ => Task.FromResult<string?>(null), () => "0.2.0", turnWait: () => wait);
        Assert.DoesNotContain("Waiting", screen.UpdatingBody, StringComparison.Ordinal);
        wait = new(1, until);
        Assert.StartsWith($"Waiting up to {until.ToLocalTime():t} for 1 session to finish a turn. ", screen.UpdatingBody, StringComparison.Ordinal);
        wait = new(3, until);
        Assert.StartsWith($"Waiting up to {until.ToLocalTime():t} for 3 sessions to finish a turn. ", screen.UpdatingBody, StringComparison.Ordinal);
    }

    // #10469: the line changes under the Updating screen as turns finish; a screen reader hears each wait, only while the screen is up.
    [Fact]
    public void The_Updating_screen_announces_each_turn_wait_only_while_it_is_up()
    {
        UpdateTurnWait? wait = new(2, new DateTimeOffset(2026, 12, 28, 17, 40, 0, TimeSpan.Zero));
        string? updating = null;
        var screen = new AppUpdateViewModel(() => null, _ => Task.FromResult<string?>(null), () => updating, turnWait: () => wait);
        Assert.Equal("", screen.UpdatingAnnouncement);
        updating = "0.2.0";
        Assert.Equal(screen.UpdatingBody, screen.UpdatingAnnouncement);
        wait = wait with { Busy = 1 };
        Assert.Equal(screen.UpdatingBody, screen.UpdatingAnnouncement);
        Assert.Contains("for 1 session", screen.UpdatingAnnouncement, StringComparison.Ordinal);
    }

    // #10575 Q35 P2: a wait that clears under the Updating screen is said too (the line it leaves), never left silent; a screen opened
    // with no wait still says nothing beyond its heading, and a new screen starts afresh.
    [Fact]
    public void The_Updating_screen_announces_a_turn_wait_clearing()
    {
        UpdateTurnWait? wait = null;
        string? updating = "0.2.0";
        var screen = new AppUpdateViewModel(() => null, _ => Task.FromResult<string?>(null), () => updating, turnWait: () => wait);
        Assert.Equal("", screen.UpdatingAnnouncement);
        wait = new(1, new DateTimeOffset(2026, 12, 28, 17, 40, 0, TimeSpan.Zero));
        Assert.Contains("for 1 session", screen.UpdatingAnnouncement, StringComparison.Ordinal);

        wait = null;
        Assert.Equal(screen.UpdatingBody, screen.UpdatingAnnouncement);
        Assert.DoesNotContain("Waiting", screen.UpdatingAnnouncement, StringComparison.Ordinal);

        updating = null;
        Assert.Equal("", screen.UpdatingAnnouncement);
        updating = "0.3.0";
        Assert.Equal("", screen.UpdatingAnnouncement);
    }

    [Theory]
    [InlineData(false, false, AutoUpdater.NotInstalled, "unavailable")]
    [InlineData(true, false, "no update has been downloaded yet", "not-downloaded")]
    [InlineData(true, true, "the profile check failed", "exception")]
    public async Task Every_manual_press_logs_and_shows_its_exact_refusal(bool installed, bool probeFails, string reason, string code)
    {
        await using var host = new FakeHost();
        await using var connection = host.Connect(new LockedDispatcher(), start: false);
        var manager = new HostManager(new InstallLayout(Path.GetTempPath(), host.Folder, "test"),
            new FakeTasks(), new FakeProcesses(), _ => throw new InvalidOperationException("no host should be called"));
        var prefs = new AppPreferences();
        var log = new List<string>();
        var clock = new FakeTimeProvider(Make.T0);
        var updater = new NoPackage(installed) { Ready = probeFails ? "0.2.0" : null };
        var auto = new AutoUpdater(updater, connection, manager, () => prefs, p => prefs = p,
            log.Add, _ => probeFails ? throw new IOException("the profile check failed") : null, clock);
        var banner = AppUpdateViewModel.For(auto);

        Assert.Equal(reason, await banner.RestartAsync(null));
        Assert.Contains(reason, banner.Message, StringComparison.Ordinal);
        Assert.True(banner.Failed);
        Assert.Equal(reason, await banner.RestartAsync(null));
        Assert.Equal(2, log.Count(l => l == "auto-update: manual Restart to update requested"));
        Assert.Equal(2, log.Count(l => l == $"auto-update: manual Restart to update {(probeFails ? "failed" : "refused")} reason={code}: {reason}"));
    }

    [Fact]
    public async Task A_press_while_restarting_logs_the_busy_refusal_without_starting_another_install()
    {
        var gate = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var refusals = new List<string>();
        var installs = 0;
        var banner = new AppUpdateViewModel(() => "0.2.0", _ => { installs++; return gate.Task; }, refused: refusals.Add);
        var first = banner.RestartAsync(null);

        Assert.Equal("an update is already being installed", await banner.RestartAsync(null));
        Assert.Equal(["an update is already being installed"], refusals);
        Assert.Equal(1, installs);
        gate.SetResult(null);
        Assert.Null(await first);
    }

    [Theory]
    [InlineData("this profile's host (pid 4242) could not be reached to stop it and is still running, so its usage probes cannot be held and nothing was stopped; try again later", "install-refused")]
    [InlineData("a host running from this installation (pid 4242) was not this profile's host held for the update, so nothing was installed; try again", "install-refused")]
    [InlineData("profile work's host could not say whether a usage probe it started is still finishing, so nothing was stopped: the pipe closed", "install-refused")]
    [InlineData("bridge profile 'work' host (pid 77) runs from this installation", "other-profile")]
    [InlineData("bridge profile unknown app (pid 88) runs and cannot be looked at", "other-profile")]
    [InlineData(AutoUpdater.NotNow, "interrupted")]
    public async Task Profile_mentions_are_not_mistaken_for_the_other_profile_package_blocker(string reason, string code)
    {
        await using var host = new FakeHost();
        await using var connection = host.Connect(new LockedDispatcher(), start: false);
        var manager = new HostManager(new InstallLayout(Path.GetTempPath(), host.Folder, "test"),
            new FakeTasks(), new FakeProcesses(), _ => throw new InvalidOperationException("no host should be called"));
        var prefs = new AppPreferences();
        var log = new List<string>();
        var auto = new AutoUpdater(new NoPackage(true), connection, manager, () => prefs, _ => { },
            log.Add, _ => null, new FakeTimeProvider(Make.T0));

        auto.LogManualRefusal(reason);

        Assert.Equal($"auto-update: manual Restart to update refused reason={code}: {reason}", Assert.Single(log));
    }

    sealed class NoPackage(bool installed) : IUpdater
    {
        public string? InstalledVersion => installed ? "0.1.0" : null;
        public string? Ready { get; set; }
        public string? PendingNotes => null;
        public Task<string?> CheckAsync() => throw new InvalidOperationException("no check should be made");
        public Task DownloadAsync(Action<int> progress) => throw new InvalidOperationException("no download should be made");
        public void ApplyAndRestart(string version, Action? handedOver = null) => throw new InvalidOperationException("no package to apply");
    }
}
