using AgentBridge.App.Core;
using AgentBridge.Local;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class ManualUpdateFeedbackTests
{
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
