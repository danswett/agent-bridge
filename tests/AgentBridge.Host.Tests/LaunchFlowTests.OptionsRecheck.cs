using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #7698 S2b: while a channel watches, launch.options is read again every RecheckEvery (and soon after config.json is written), so
// a change no event marks moves the version and is told without anyone asking. A failed or partial read changes nothing.
public sealed partial class LaunchFlowTests
{
    static readonly TimeSpan RecheckEvery = TimeSpan.FromSeconds(60);

    sealed class Owns : IInputOwnership
    {
        public volatile bool All;
        public bool InboxOwns(string sessionId) => All;
    }

    // Steps the clock until a notice is told, never past cap, so a later recheck is not what told it. It steps only when ready and
    // never while a recheck reads, which takes real time: a step then would pass before its NoticeDelay timer exists.
    static async Task<List<int>> ToldAsync(List<int> told, FakeTimeProvider time, TimeSpan step, TimeSpan cap, LaunchService launcher, Func<bool>? ready = null)
    {
        var moved = TimeSpan.Zero;
        for (var end = DateTime.UtcNow + Patience; DateTime.UtcNow < end; await Task.Delay(20))
        {
            lock (told) { if (told.Count > 0) { return [.. told]; } }
            if (moved < cap && !launcher.Rechecking && (ready?.Invoke() ?? true)) { time.Advance(step); moved += step; }
        }
        lock (told) { return [.. told]; }
    }

    [Theory]
    [InlineData("an agent gone from PATH")]
    [InlineData("Agency installed")]
    [InlineData("a workspace removed")]
    [InlineData("agent launch turned on")]
    [InlineData("input ownership")]
    [InlineData("a new resumable session")]
    public async Task A_recheck_while_watched_finds_a_change_no_event_marks_and_tells_it(string input)
    {
        Resumable(Newest, app, "Newest", DateTimeOffset.UtcNow.AddHours(-1));
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var changed = false;
        var owns = new Owns();
        var launcher = Launcher(Config(), time: time, inputOwnership: owns, agentLaunchCheck: () => changed && input == "agent launch turned on",
            currentWorkspaces: () => changed && input == "a workspace removed" ? [new("App", app, false)] : Config().Workspaces);
        var told = Notices(launcher);
        launcher.Watched(1);
        await launcher.RecheckAsync();

        changed = true;
        switch (input)
        {
            case "an agent gone from PATH": locator.Installed.Remove("copilot"); break;
            case "Agency installed": locator.Installed["agency"] = @"C:\fake\agency.exe"; break;
            case "input ownership": owns.All = true; break;
            case "a new resumable session": Resumable("44444444-4444-4444-8444-444444444444", app, "Newer", DateTimeOffset.UtcNow); break;
        }
        time.Advance(RecheckEvery);

        Assert.Equal([2], await ToldAsync(told, time, NoticeDelay, TimeSpan.FromSeconds(30), launcher));
    }

    [Theory]
    [InlineData("no watcher left")]
    [InlineData("the read failed")]
    [InlineData("sessions were left out")]
    public async Task A_recheck_changes_nothing_when_nobody_watches_or_its_read_is_not_whole(string why)
    {
        var (service, time, held) = await BudgetedAsync(hold: why == "sessions were left out");
        var fails = false;
        if (why == "the read failed") { locator.Finding = () => { if (fails) { throw new IOException("PATH unreadable"); } }; }
        held.Release.Set();
        Assert.Equal(1, (await service.OptionsResolvedAsync()).Options.Version);
        var told = Notices(service);
        service.Watched(1);
        if (why == "no watcher left") { service.Watched(0); }

        held.Release.Reset();
        fails = true;
        Resumable("44444444-4444-4444-8444-444444444444", app, "Newer", DateTimeOffset.UtcNow);
        try
        {
            for (var i = 0; i < 3; i++) { time.Advance(RecheckEvery); await Task.Delay(100); }
            time.Advance(NoticeDelay);
            await Task.Delay(100);
            Assert.Empty(told);
        }
        finally { held.Release.Set(); }
    }

    [Fact]
    public async Task A_write_to_config_json_is_rechecked_at_once_not_at_the_next_minute()
    {
        var folder = Directory.CreateDirectory(Path.Combine(f.Root, "config")).FullName;
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var removed = false;
        var launcher = Launcher(Config(), time: time, configFolder: folder,
            currentWorkspaces: () => removed ? [new("App", app, false)] : Config().Workspaces);
        var told = Notices(launcher);
        launcher.Watched(1);
        await launcher.RecheckAsync();

        removed = true;
        File.WriteAllText(Path.Combine(folder, "config.json"), "{}");

        Assert.Equal([2], await ToldAsync(told, time, TimeSpan.FromMilliseconds(500), RecheckEvery / 2, launcher, () => launcher.ConfigSettling));
    }

    [Fact]
    public async Task A_channel_whose_hello_offered_launch_is_told_a_change_found_by_the_recheck()
    {
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var launcher = Launcher(Config(), time: time);
        host.Hub.Handler = new SessionService(source, new MachineInfo("host-id", machineName, "windows", "0.1.0"), launcher: launcher).HandleAsync;
        var ch = await OpenAsync();
        await RequestAsync(ch, Ops.Hello, new { changes = true });
        await launcher.RecheckAsync();

        locator.Installed["claude"] = @"C:\fake\claude.exe";
        time.Advance(RecheckEvery);
        var ready = ch.Events.WaitToReadAsync().AsTask();
        for (var end = DateTime.UtcNow + Patience; !ready.IsCompleted && DateTime.UtcNow < end;)
        {
            await Task.WhenAny(ready, Task.Delay(50));
            if (!launcher.Rechecking) { time.Advance(NoticeDelay); }
        }

        var told = await ch.Events.ReadAsync().AsTask().WaitAsync(Patience);
        Assert.Equal(LaunchProtocol.OptionsChanged, told.Name);
        Assert.Equal(2, told.Data.GetProperty("version").GetInt32());
    }
}