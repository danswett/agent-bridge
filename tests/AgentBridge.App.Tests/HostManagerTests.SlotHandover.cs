using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// #8338 (Dec 17): after a slot switch a host cut before #8339 refuses the new slot's app, so the app can neither connect
// nor stop it. The app then moves that host itself, the way it was moved by hand that day: its own sign-in task is ended
// and run, and only when everything about the installation, the host and the task is as expected.
public sealed partial class HostManagerTests
{
    // What a host on 0.1.14857 and 0.1.15178 answered the app of a newer slot (a machine's app.log that afternoon).
    const string CallerRefusal = "refused: this connection is from AgentBridge.exe (pid 59084), which is not the Slipgates app beside this host; "
        + "only the Slipgates app beside this host may stop, restart, sign in, change settings or read the relay account";
    const int OldHostPid = 4242, NewHostPid = 5000;

    List<int> keepers = [7001, 7002];
    readonly List<string> handoverLog = [];

    // An installation with slots on whose app runs from the active slot (0.1.15178), and a host on 0.1.14857 still running from
    // current, started by this profile's sign-in task, that refuses the app's stop as an old host does.
    HostManager SlotInstall(string? appImage = null, Func<int, string?>? imageOf = null, string hostVersion = "0.1.14857", string refusal = CallerRefusal, string? hostFile = "", bool refusesHold = false)
    {
        var root = Path.Combine(app, "install");
        var slot = Path.Combine(root, "slots", "0.1.15178-" + new string('a', 64));
        foreach (var folder in new[] { Path.Combine(root, "current"), slot })
        {
            Directory.CreateDirectory(folder);
            foreach (var file in new[] { "AgentBridge.exe", "agent-bridge-host.exe", "agent-bridge-hostw.exe" }) { File.WriteAllText(Path.Combine(folder, file), ""); }
        }
        foreach (var file in new[] { "Update.exe", "AgentBridge.exe", "agent-bridge-hostw.exe" }) { File.WriteAllText(Path.Combine(root, file), ""); }
        Assert.Null(SlotActivation.Set(root, true, () => null));
        File.WriteAllText(Path.Combine(root, "active-slot.json"),
            "{\"Current\":{\"Slot\":{\"RelativePath\":\"slots/" + Path.GetFileName(slot) + "\"}},\"Previous\":null,\"Generation\":1}");
        var m = new HostManager(new InstallLayout(slot, host.Folder, "test"), tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(1),
            StopTimeout = TimeSpan.FromMilliseconds(600),
            Poll = TimeSpan.FromMilliseconds(30),
            PackageHosts = () => [],
            Elevated = () => false,
            Log = handoverLog.Add,
            AppImage = () => appImage ?? Path.Combine(slot, "AgentBridge.exe"),
            AppRelease = () => "0.1.15178",
            ImageOf = imageOf ?? (pid => Path.Combine(root, pid == OldHostPid ? "current" : Path.Combine("slots", Path.GetFileName(slot)), "agent-bridge-host.exe")),
            Keepers = () => [.. keepers],
            // The host's own file says what its status says, unless a test has them differ.
            FileRelease = path => path.Contains(Path.Combine("install", "current"), StringComparison.Ordinal) ? hostFile == "" ? hostVersion : hostFile : "0.1.15178",
        };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        host.Status = FakeHost.StatusOf() with { Version = hostVersion, ProcessId = OldHostPid };
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(refusal));
        // What a real old host refuses first in a stop: the usage-probe hold, with the same words, before host.stop is sent.
        if (refusesHold) { host.On(HostOps.ProbeHold, _ => throw new InvalidOperationException(refusal)); }
        host.Start();
        processes.Alive.Add(OldHostPid);
        // Ending the task ends the launcher and the host in its job; running it starts the host from the active slot.
        tasks.OnStop = () => { processes.Alive.Remove(OldHostPid); Task.Run(() => host.StopAsync()).GetAwaiter().GetResult(); };
        tasks.OnRun = () =>
        {
            host.Status = FakeHost.StatusOf() with { Version = "0.1.15178", ProcessId = NewHostPid };
            processes.Alive.Add(NewHostPid);
            host.Start();
        };
        return m;
    }

    // Whichever op the host refuses first: the probe hold, as a real one does (no marker written, host.stop never sent),
    // or host.stop itself.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task An_older_host_that_refuses_the_new_slots_app_is_moved_through_its_sign_in_task_and_keepers_stay(bool refusesHold)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall(refusesHold: refusesHold);
        var marked = false;
        tasks.OnStop += () => marked = File.Exists(Path.Combine(host.Folder, "test", HostLauncherContract.StopMarker));

        await m.RestartAsync();

        Assert.Equal([m.TaskName], tasks.Ended);
        Assert.Equal([m.TaskName], tasks.Ran);
        Assert.Equal(refusesHold ? 0 : 1, host.Sent(HostOps.Stop).Count);
        Assert.Single(host.Sent(HostOps.ProbeHold));
        Assert.False(marked);
        // Nothing is ended but the task, and nothing started but by it.
        Assert.Empty(processes.Killed);
        Assert.Empty(processes.Started);
        Assert.Contains(handoverLog, l => l.Contains("refused this app", StringComparison.Ordinal));
        Assert.Contains(handoverLog, l => l.Contains("the host is back on 0.1.15178 (pid 5000, from 0.1.15178-", StringComparison.Ordinal)
            && l.Contains("session keepers: 2 before, 2 after, 2 the same", StringComparison.Ordinal));
    }

    // Each thing that must hold, not holding: nothing is ended, and the person is told why and what to run.
    [Theory]
    [InlineData("file-newer", "could not be confirmed as the older release")]
    [InlineData("file-unreadable", "could not be confirmed as the older release")]
    [InlineData("app-elsewhere", "not running from the installation's active slot")]
    [InlineData("host-outside", "does not run from this installation")]
    [InlineData("host-unreadable", "could not be read")]
    [InlineData("no-task", "there is no sign-in task")]
    [InlineData("task-command", "does not run this installation's host launcher")]
    [InlineData("task-arguments", "does not run this installation's host launcher")]
    [Trait("Category", "Network")]
    public async Task A_handover_whose_conditions_do_not_all_hold_ends_nothing_and_says_what_to_run(string broken, string reason)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = SlotInstall(
            appImage: broken == "app-elsewhere" ? Path.Combine(root, "current", "AgentBridge.exe") : null,
            imageOf: broken == "host-outside" ? _ => Path.Combine(app, "elsewhere", "current", "agent-bridge-host.exe") : broken == "host-unreadable" ? _ => null : null,
            hostFile: broken == "file-newer" ? "0.1.15178" : broken == "file-unreadable" ? null : "");
        if (broken == "no-task") { tasks.Delete(m.TaskName); }
        if (broken == "task-command") { tasks.Registered[m.TaskName] = tasks.Registered[m.TaskName].Replace(Path.Combine(root, "agent-bridge-hostw.exe"), Path.Combine(root, "other.exe")); }
        if (broken == "task-arguments") { tasks.Registered[m.TaskName] = tasks.Registered[m.TaskName].Replace("--profile test", "--profile other"); }

        var refused = await Assert.ThrowsAsync<HostRefusedException>(() => m.RestartAsync());

        Assert.Contains(reason, refused.Message, StringComparison.Ordinal);
        Assert.Contains($"schtasks /End /TN \"\\{m.TaskName}\"", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("this connection is from", refused.Message, StringComparison.Ordinal);
        Assert.Empty(tasks.Ended);
        Assert.Empty(tasks.Ran);
        Assert.True(processes.IsRunning(OldHostPid));
    }

    // A host as new as the app, or newer, that refuses is refusing for a reason of its own; and an older one that refuses
    // for anything but who is asking (a delivery under way) is not ended over it. The refusal stands as it was said.
    [Theory]
    [InlineData("0.1.15178", CallerRefusal)]
    [InlineData("0.1.15200", CallerRefusal)]
    [InlineData("0.1.14857", "refused: a delivery is under way")]
    // Slots off: exactly as before this change, the refusal and nothing else.
    [InlineData("0.1.14857", CallerRefusal, false)]
    [Trait("Category", "Network")]
    public async Task A_refusal_by_a_host_that_is_not_older_or_for_another_reason_is_left_as_it_is(string hostVersion, string refusal, bool slots = true)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall(hostVersion: hostVersion, refusal: refusal);
        if (!slots) { Assert.Null(SlotActivation.Set(Path.Combine(app, "install"), false, () => null)); }

        var refused = await Assert.ThrowsAsync<HostRefusedException>(() => m.RestartAsync());

        Assert.Equal(refusal, refused.Message);
        Assert.Empty(tasks.Ended);
        Assert.DoesNotContain(handoverLog, l => l.Contains("slot handover", StringComparison.Ordinal));
    }

    // After the task is ended the host is down, and what is said is what is so: a host that outlives the end, or comes
    // back old, is still running the old release; one that does not start is NOT running, said with the one line that
    // starts it and nothing about moving it; keepers lost are not "sessions keep running"; a Stop pressed in between is
    // the person's, and nothing is started over it.
    [Theory]
    [InlineData("still-running", SlotHandover.NeedsYou, "was still running", 0)]
    [InlineData("back-old", SlotHandover.NeedsYou, "the host came back on 0.1.14857", 1)]
    [InlineData("never-back", SlotHandover.HostDown, "the host is NOT running", HostManager.HandoverStarts)]
    [InlineData("no-keepers", SlotHandover.NeedsYou, "none of the 2 session keepers", 1)]
    [InlineData("stopped-meanwhile", SlotHandover.NeedsYou, "was stopped while it was being moved", 0)]
    [Trait("Category", "Network")]
    public async Task A_handover_that_does_not_move_the_host_says_what_is_so_and_what_to_run(string failure, SlotHandover expected, string reason, int runs)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        var (stop, run) = (tasks.OnStop!, tasks.OnRun!);
        if (failure == "still-running") { tasks.OnStop = null; }
        if (failure == "never-back") { tasks.OnRun = null; }
        if (failure == "back-old") { tasks.OnRun = () => { host.Start(); }; }
        if (failure == "no-keepers") { tasks.OnRun = () => { keepers = []; run(); }; }
        if (failure == "stopped-meanwhile") { tasks.OnStop = () => { stop(); Task.Run(() => m.StopAsync()).GetAwaiter().GetResult(); }; }

        var (outcome, detail) = await m.HandOverAsync(CallerRefusal);

        Assert.Equal(expected, outcome);
        Assert.Contains(reason, detail, StringComparison.Ordinal);
        Assert.Single(tasks.Ended);
        Assert.Equal(runs, tasks.Ran.Count);
        var down = failure is "never-back" or "stopped-meanwhile";
        Assert.Equal(down, detail.Contains($"schtasks /Run /TN \"\\{m.TaskName}\"", StringComparison.Ordinal) && !detail.Contains("schtasks /End", StringComparison.Ordinal));
        Assert.Equal(failure is "still-running" or "back-old", detail.Contains("(sessions keep running)", StringComparison.Ordinal));
        Assert.Equal(failure is "still-running" or "back-old", detail.Contains("is on an older release", StringComparison.Ordinal));
    }

    // A start that fails once is tried again before anything is said: the host is not left down over one failure.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_whose_start_fails_once_after_its_task_was_ended_is_started_again_and_moved()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        var run = tasks.OnRun!;
        var failed = false;
        tasks.OnRun = () => { if (!failed) { failed = true; throw new InvalidOperationException("Task Scheduler is busy"); } run(); };

        var (outcome, _) = await m.HandOverAsync(CallerRefusal);

        Assert.Equal(SlotHandover.Done, outcome);
        Assert.Equal(2, tasks.Ran.Count);
        Assert.Contains(handoverLog, l => l.Contains("the host did not start (InvalidOperationException: Task Scheduler is busy), attempt 1 of 3", StringComparison.Ordinal));
    }

    // Settings' Restart says a host left down as it is: not running, and how to start it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_restart_that_leaves_the_host_down_says_it_is_not_running()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        tasks.OnRun = null;

        var refused = await Assert.ThrowsAsync<HostRefusedException>(() => m.RestartAsync());

        Assert.Contains("the host is NOT running", refused.Message, StringComparison.Ordinal);
    }

    // A handover that leaves the old host down still tells the caller it is gone, so turning slots off does not report the
    // app's host as still running from its slot; one still running (NeedsYou) does not (#8979's review).
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task A_restart_whose_handover_leaves_the_host_down_says_the_old_host_is_gone(bool down)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        if (down) { tasks.OnRun = null; } else { tasks.OnStop = null; }
        var stopped = false;

        await Assert.ThrowsAsync<HostRefusedException>(() => m.RestartAsync(() => stopped = true, CancellationToken.None));

        Assert.Equal(down, stopped);
    }
    // Ended once for a release: not again for the same host, nor within the hour for one that came back old under another
    // pid, though the app has restarted since (the record is the profile's); and a second caller while one is under way
    // is told so, not taken for a repeat.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_is_ended_once_for_a_release_and_a_handover_under_way_is_not_begun_twice()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        tasks.OnStop = null;

        var first = m.HandOverAsync(CallerRefusal);
        await Wait.UntilAsync(() => tasks.Ended.Count == 1, "the task ended");
        var (during, busy) = await m.HandOverAsync(CallerRefusal);
        Assert.Equal(SlotHandover.NeedsYou, (await first).Outcome);
        Assert.Equal(SlotHandover.NeedsYou, during);
        Assert.Contains("is being moved onto the new release now", busy, StringComparison.Ordinal);

        var (again, why) = await SlotInstallAgain(m).HandOverAsync(CallerRefusal);
        host.Status = host.Status with { ProcessId = 4343 };
        var (other, _) = await SlotInstallAgain(m).HandOverAsync(CallerRefusal);

        Assert.Equal((SlotHandover.NeedsYou, SlotHandover.NeedsYou), (again, other));
        Assert.Contains("already handed over once", why, StringComparison.Ordinal);
        Assert.Single(tasks.Ended);
    }
    HostManager SlotInstallAgain(HostManager first)
    {
        var slot = first.Layout.AppFolder;
        var root = Path.GetDirectoryName(Path.GetDirectoryName(slot))!;
        var m = new HostManager(first.Layout, tasks, processes, ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StopTimeout = TimeSpan.FromMilliseconds(600), Poll = TimeSpan.FromMilliseconds(30), PackageHosts = () => [], Elevated = () => false, Log = handoverLog.Add,
            AppImage = () => Path.Combine(slot, "AgentBridge.exe"), AppRelease = () => "0.1.15178", Keepers = () => [.. keepers],
            ImageOf = _ => Path.Combine(root, "current", "agent-bridge-host.exe"), FileRelease = _ => "0.1.14857",
        };
        Hermetic(m);
        return m;
    }

    [Theory]
    [InlineData(CallerRefusal, true)]
    [InlineData("refused: this connection is from pwsh.exe (pid 4), which is not the Slipgates app beside this host", true)]
    [InlineData("refused: a delivery is under way", false)]
    [InlineData("refused: stopping, restarting, signing in, changing settings and reading the relay account are for the person, from the Slipgates app", false)]
    public void Only_the_hosts_answer_to_a_caller_that_is_not_its_app_is_a_caller_refusal(string message, bool caller) =>
        Assert.Equal(caller, HostManager.RefusedTheCaller(message));
}
