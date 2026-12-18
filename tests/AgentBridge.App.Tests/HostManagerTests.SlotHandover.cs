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
        // By hand: the processes to end and the Start to press, which is what worked; never the task's end, which did not.
        Assert.Contains($"move it by hand: in Task Manager end agent-bridge-host.exe (pid {OldHostPid}), then press Start in Settings", refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("schtasks", refused.Message, StringComparison.Ordinal);
        Assert.Empty(processes.Killed);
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
    // Dec 18, a third machine: the hand-over ended the task, the host was not in the task's chain and stayed, and the record
    // of that one try then refused every retry for the release ("already handed over once"), so the host could only be moved
    // by hand. A try that demonstrably did not stop the host (the same pid and start still running) is made again, as far as
    // HandoverAttempts for a release, across the app's restarts (the record is the profile's), and the last refusal says what
    // the tries came to. A second caller while one is under way is told so, not taken for a repeat.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_a_try_did_not_stop_is_tried_again_up_to_the_bound_and_a_handover_under_way_is_not_begun_twice()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        tasks.OnStop = null;

        var first = m.HandOverAsync(CallerRefusal);
        await Wait.UntilAsync(() => tasks.Ended.Count == 1, "the task ended");
        var (during, busy) = await m.HandOverAsync(CallerRefusal);
        var (outcome, said) = await first;
        Assert.Equal(SlotHandover.NeedsYou, outcome);
        Assert.Contains("Press Restart to try again", said, StringComparison.Ordinal);
        Assert.Equal(SlotHandover.NeedsYou, during);
        Assert.Contains("is being moved onto the new release now", busy, StringComparison.Ordinal);

        var (second, _) = await SlotInstallAgain(m).HandOverAsync(CallerRefusal);
        var (third, last) = await SlotInstallAgain(m).HandOverAsync(CallerRefusal);
        Assert.Equal(HostManager.HandoverAttempts, tasks.Ended.Count);
        Assert.Equal((SlotHandover.NeedsYou, SlotHandover.NeedsYou), (second, third));
        Assert.DoesNotContain("Press Restart to try again", last, StringComparison.Ordinal);

        var (fourth, why) = await SlotInstallAgain(m).HandOverAsync(CallerRefusal);
        Assert.Equal(SlotHandover.NeedsYou, fourth);
        Assert.Contains($"it was tried {HostManager.HandoverAttempts} times for this release and that did not move it (the last: the host (pid {OldHostPid}) was still running after its sign-in task was ended", why, StringComparison.Ordinal);
        Assert.Equal(HostManager.HandoverAttempts, tasks.Ended.Count);
        Assert.Empty(processes.Killed);
    }

    // What is on the machines that were stuck: a record in the old form, of the one try that did not stop the host. It counts
    // as one try, so the same host is tried again. A host that was stopped and came back old under another pid is the case
    // the record was for: not ended again within the hour, whatever the form.
    [Theory]
    [InlineData("same-host", true)]
    [InlineData("came-back-old", false)]
    [Trait("Category", "Network")]
    public async Task A_record_from_before_this_change_lets_the_same_host_be_tried_again_and_still_holds_back_one_that_came_back_old(string recorded, bool tries)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        tasks.OnStop = null;
        Directory.CreateDirectory(m.Layout.ProfileFolder);
        File.WriteAllText(Path.Combine(m.Layout.ProfileFolder, "slot-handover.txt"),
            $"0.1.15178|{(recorded == "same-host" ? OldHostPid : 4343)}|{host.Status.StartedAt.UtcTicks}|{DateTimeOffset.UtcNow.UtcTicks}");

        var (outcome, why) = await m.HandOverAsync(CallerRefusal);

        Assert.Equal(SlotHandover.NeedsYou, outcome);
        Assert.Equal(tries ? 1 : 0, tasks.Ended.Count);
        Assert.Equal(!tries, why.Contains("already handed over once for this release, and the host came back on the older release", StringComparison.Ordinal));
        if (tries) { Assert.StartsWith("0.1.15178|4242|", File.ReadAllText(Path.Combine(m.Layout.ProfileFolder, "slot-handover.txt")), StringComparison.Ordinal); Assert.Contains("|2|the host (pid 4242) was still running", File.ReadAllText(Path.Combine(m.Layout.ProfileFolder, "slot-handover.txt")), StringComparison.Ordinal); }
    }

    // Dec 18: the host had been started by the app, not by the task, so ending the task ended nothing. Its launcher is the
    // one on this profile's record, whoever started it; ending that ends the host in its job, and the host is then started.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_the_task_did_not_start_is_ended_through_the_launcher_on_its_profiles_record_and_moved()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        var ends = tasks.OnStop!;
        tasks.OnStop = null;
        using var record = new AgentBridge.HostLauncher.LauncherFiles(m.Layout.ProfileFolder, _ => { });
        Assert.True(record.HoldRecord(77, Make.T0.UtcDateTime));
        processes.Others.Add((77, Make.T0.UtcTicks));
        processes.Alive.Add(77);
        processes.OnKill = pid => { if (pid == 77) { ends(); } };

        var (outcome, detail) = await m.HandOverAsync(CallerRefusal);

        Assert.Equal((SlotHandover.Done, "the host was moved onto 0.1.15178"), (outcome, detail));
        Assert.Equal([77], processes.Killed);
        Assert.Equal([m.TaskName], tasks.Ran);
        Assert.Contains(handoverLog, l => l.Contains($"the host (pid {OldHostPid}) outlived its sign-in task's end", StringComparison.Ordinal) && l.Contains("(pid 77)", StringComparison.Ordinal));
        Assert.Contains("|1|the host was stopped (its sign-in task was ended, its launcher (pid 77) was ended)", File.ReadAllText(Path.Combine(m.Layout.ProfileFolder, "slot-handover.txt")), StringComparison.Ordinal);
    }

    // No task run and no launcher on record holds it: the host process itself is ended, but only as the very process that
    // was checked. Its program file is already tied to this installation and its release (Unmet); here its own command line
    // must say it serves THIS profile, and it is taken on by pid and start time, so a pid since given to another process,
    // another profile's host, or one that cannot be read, is never ended. What was not ended is said, with its pid.
    [Theory]
    [InlineData("this-profile", true, "")]
    [InlineData("other-profile", false, "the host itself was not ended (its command line could not be confirmed as this profile's host (serve --profile test))")]
    [InlineData("quoted", false, "its command line could not be confirmed as this profile's host")]
    [InlineData("unreadable", false, "its command line could not be confirmed as this profile's host")]
    [InlineData("pid-reused", false, "the host itself was not ended (it could not be held by its pid and start time)")]
    [Trait("Category", "Network")]
    public async Task A_host_with_no_launcher_is_ended_itself_only_when_it_is_confirmed_as_this_profiles(string process, bool ended, string reason)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        var ends = tasks.OnStop!;
        tasks.OnStop = null;
        var image = Path.Combine(app, "install", "current", "agent-bridge-host.exe");
        m.HostProcessOf = pid => (process switch
        {
            "other-profile" => $"\"{image}\" serve --profile other",
            "quoted" => $"\"{image}\" serve --profile \"test\"",
            "unreadable" => null,
            _ => $"\"{image}\" serve --profile test",
        }, Make.T0);
        if (process != "pid-reused") { processes.Others.Add((OldHostPid, Make.T0.UtcTicks)); }
        processes.OnKill = pid => { if (pid == OldHostPid) { ends(); } };

        var (outcome, detail) = await m.HandOverAsync(CallerRefusal);

        Assert.Equal(ended ? SlotHandover.Done : SlotHandover.NeedsYou, outcome);
        Assert.Equal(ended ? [OldHostPid] : Array.Empty<int>(), processes.Killed);
        Assert.Equal(!ended, processes.IsRunning(OldHostPid));
        if (ended) { Assert.Contains(handoverLog, l => l.Contains($"ended the host process itself (pid {OldHostPid})", StringComparison.Ordinal)); return; }
        Assert.Contains(reason, detail, StringComparison.Ordinal);
        Assert.Contains($"the host (pid {OldHostPid}) was still running", detail, StringComparison.Ordinal);
        Assert.Contains($"in Task Manager end agent-bridge-host.exe (pid {OldHostPid}), then press Start in Settings", detail, StringComparison.Ordinal);
    }

    // A host that survives even its own end (it could not be opened, say) is said to be still running, with every step that
    // was taken and the pid; the app never says it moved it.
    [Fact]
    [Trait("Category", "Network")]
    public async Task A_host_that_survives_every_step_is_said_to_be_still_running_with_what_was_tried()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        tasks.OnStop = null;
        m.HostProcessOf = _ => ($"\"{Path.Combine(app, "install", "current", "agent-bridge-host.exe")}\" serve --profile test", Make.T0);
        processes.Others.Add((OldHostPid, Make.T0.UtcTicks));
        processes.OnKill = pid => processes.Alive.Add(pid);

        var (outcome, detail) = await m.HandOverAsync(CallerRefusal);

        Assert.Equal(SlotHandover.NeedsYou, outcome);
        Assert.Contains($"the host (pid {OldHostPid}) was still running 1 s after its sign-in task was ended, then the host (pid {OldHostPid}) was ended itself", detail, StringComparison.Ordinal);
        Assert.Contains("Press Restart to try again", detail, StringComparison.Ordinal);
        Assert.Empty(tasks.Ran);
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
