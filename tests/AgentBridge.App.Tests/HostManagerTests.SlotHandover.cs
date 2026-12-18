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
    HostManager SlotInstall(string? appImage = null, Func<int, string?>? imageOf = null, string hostVersion = "0.1.14857", string refusal = CallerRefusal)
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
            StartTimeout = TimeSpan.FromSeconds(3),
            StopTimeout = TimeSpan.FromMilliseconds(600),
            Poll = TimeSpan.FromMilliseconds(30),
            PackageHosts = () => [],
            Elevated = () => false,
            Log = handoverLog.Add,
            AppImage = () => appImage ?? Path.Combine(slot, "AgentBridge.exe"),
            AppRelease = () => "0.1.15178",
            ImageOf = imageOf ?? (pid => Path.Combine(root, pid == OldHostPid ? "current" : Path.Combine("slots", Path.GetFileName(slot)), "agent-bridge-host.exe")),
            Keepers = () => [.. keepers],
        };
        Hermetic(m);
        m.SetStartAtSignIn(true);
        host.Status = FakeHost.StatusOf() with { Version = hostVersion, ProcessId = OldHostPid };
        host.On(HostOps.Stop, _ => throw new InvalidOperationException(refusal));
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

    [Fact]
    [Trait("Category", "Network")]
    public async Task An_older_host_that_refuses_the_new_slots_app_is_moved_through_its_sign_in_task_and_keepers_stay()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();

        Assert.Equal("0.1.14857", await m.OlderHostAsync());
        await m.RestartAsync();

        Assert.Equal([m.TaskName], tasks.Ended);
        Assert.Equal([m.TaskName], tasks.Ran);
        Assert.Single(host.Sent(HostOps.Stop));
        // Nothing is ended but the task, and nothing started but by it.
        Assert.Empty(processes.Killed);
        Assert.Empty(processes.Started);
        Assert.Null(await m.OlderHostAsync());
        Assert.Contains(handoverLog, l => l.Contains("refused this app", StringComparison.Ordinal));
        Assert.Contains(handoverLog, l => l.Contains("the host is back on 0.1.15178 (pid 5000, from 0.1.15178-", StringComparison.Ordinal)
            && l.Contains("session keepers: 2 before, 2 after, 2 the same", StringComparison.Ordinal));
    }

    // Each thing that must hold, not holding: nothing is ended, and the person is told why and what to run.
    [Theory]
    [InlineData("slots-off", "(slots) is off")]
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
            imageOf: broken == "host-outside" ? _ => Path.Combine(app, "elsewhere", "current", "agent-bridge-host.exe") : broken == "host-unreadable" ? _ => null : null);
        if (broken == "slots-off") { Assert.Null(SlotActivation.Set(root, false, () => null)); }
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
    [Trait("Category", "Network")]
    public async Task A_refusal_by_a_host_that_is_not_older_or_for_another_reason_is_left_as_it_is(string hostVersion, string refusal)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall(hostVersion: hostVersion, refusal: refusal);

        var refused = await Assert.ThrowsAsync<HostRefusedException>(() => m.RestartAsync());

        Assert.Equal(refusal, refused.Message);
        Assert.Empty(tasks.Ended);
        Assert.DoesNotContain(handoverLog, l => l.Contains("needs you", StringComparison.Ordinal));
    }

    // A host that outlives its task's end, one that does not come back, one that comes back old, and one whose return
    // left no keeper: each is said once, with what to run, and the same host is not handed over a second time.
    [Theory]
    [InlineData("still-running", "was still running")]
    [InlineData("never-back", "the host did not start")]
    [InlineData("back-old", "the host came back on 0.1.14857")]
    [InlineData("no-keepers", "none of the 2 session keepers")]
    [Trait("Category", "Network")]
    public async Task A_handover_that_does_not_move_the_host_is_said_once_and_not_repeated_for_that_host(string failure, string reason)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = SlotInstall();
        var run = tasks.OnRun!;
        if (failure == "still-running") { tasks.OnStop = null; }
        if (failure == "never-back") { tasks.OnRun = null; }
        if (failure == "back-old") { tasks.OnRun = () => { host.Start(); }; }
        if (failure == "no-keepers") { tasks.OnRun = () => { keepers = []; run(); }; }

        var (outcome, detail) = await m.HandOverAsync(CallerRefusal);
        Assert.Equal(SlotHandover.NeedsYou, outcome);
        Assert.Contains(reason, detail, StringComparison.Ordinal);
        Assert.Single(tasks.Ended);

        // The app restarted, the same host still refusing: remembered in the profile's folder, not in this manager.
        if (failure != "still-running") { return; }
        var (again, why) = await SlotInstallAgain(m).HandOverAsync(CallerRefusal);
        Assert.Equal(SlotHandover.NeedsYou, again);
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
            ImageOf = _ => Path.Combine(root, "current", "agent-bridge-host.exe"),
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
