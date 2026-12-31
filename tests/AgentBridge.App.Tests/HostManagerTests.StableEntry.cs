using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// #6636 (U2 slice 4): once a root stable launcher is beside Update.exe, it is what starts and runs
// at sign-in; after activation, one that is missing starts nothing rather than a stale payload's.
public sealed partial class HostManagerTests
{
    HostManager RootInstall(string root, bool rootLauncher, bool activated, List<string> logs)
    {
        var current = Path.Combine(root, "current");
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(root, "Update.exe"), "");
        File.WriteAllText(Path.Combine(current, "agent-bridge-host.exe"), "");
        File.WriteAllText(Path.Combine(current, "agent-bridge-hostw.exe"), "");
        if (rootLauncher) { File.WriteAllText(Path.Combine(root, "agent-bridge-hostw.exe"), ""); }
        if (activated) { File.WriteAllText(Path.Combine(root, "active-slot.json"), "{}"); }
        var m = new HostManager(new InstallLayout(current, host.Folder, "test"), tasks, processes,
            ct => LocalClient.ConnectAsync(host.Endpoint, TimeSpan.FromMilliseconds(300), ct), userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            StartTimeout = TimeSpan.FromSeconds(5),
            Poll = TimeSpan.FromMilliseconds(50),
            PackageHosts = () => [],
            Elevated = () => false,
            Log = logs.Add,
        };
        Hermetic(m);
        return m;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Network")]
    public async Task The_root_stable_launcher_once_installed_is_what_starts_and_runs_at_sign_in(bool rootLauncher)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = RootInstall(root, rootLauncher, activated: false, []);
        var expected = rootLauncher ? Path.Combine(root, "agent-bridge-hostw.exe") : Path.Combine(root, "current", "agent-bridge-hostw.exe");
        processes.OnStart = () => host.Start();

        await m.StartAsync();
        m.SetStartAtSignIn(true);

        Assert.Equal(expected, Assert.Single(processes.Started).Path);
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.Equal(expected, System.Xml.Linq.XDocument.Parse(Assert.Single(tasks.Registered).Value).Root!
            .Descendants(ns + "Command").Single().Value.Trim('"'));
    }

    // #7820 (S3): turning slots off removes the pointer (its generation kept), keeps the ledger and the aliases, and
    // restarts the running host through the root launcher, which then resolves legacy current.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Turning_slots_off_removes_the_pointer_and_restarts_the_host_through_the_root_launcher()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = ActivatedInstall(root);
        // The stop reaches the host while the pointer still names the slot this app runs from, so the host's guard
        // (SlotLayout.NamedEntries) still takes a slot app's stop for the app's (#8485).
        bool? pointerAtStop = null;
        host.StopsWhenAsked(_ => pointerAtStop = File.Exists(Path.Combine(root, "active-slot.json")));
        host.Start();
        processes.OnStart = () => host.Start();

        var (restarted, notRestarted, ownStayed) = await m.DeactivateSlotsAsync(() => null);

        Assert.True(pointerAtStop);

        Assert.Equal(1, restarted);
        Assert.Empty(notRestarted);
        Assert.False(ownStayed);
        Assert.False(SlotActivation.IsOn(root));
        Assert.False(File.Exists(Path.Combine(root, "active-slot.json")));
        Assert.Equal(5, new SlotPointer(root).HighWater());
        Assert.True(File.Exists(Path.Combine(root, "stable-entry.json")));
        Assert.False(SlotLayout.RefusesNativeApply(root));
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Equal(Path.Combine(root, "agent-bridge-hostw.exe"), Assert.Single(processes.Started).Path);
    }

    // #9353: a cancellation that arrives once the host has stopped still restarts it; a host stopped here is never left down.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Turning_slots_off_restarts_a_stopped_host_even_when_cancelled_after_the_stop()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = ActivatedInstall(root);
        m.SetStartAtSignIn(true);
        using var cts = new CancellationTokenSource();
        host.Start();
        // Asked about the launcher once the host has been asked to stop: the caller cancels there, the stop already made.
        tasks.StillRunningWhile = () => { if (host.Sent(HostOps.Stop).Count > 0) { cts.Cancel(); } return false; };
        tasks.OnRun = () => host.Start();
        processes.OnStart = () => host.Start();

        var (restarted, notRestarted, _) = await m.DeactivateSlotsAsync(() => null, cts.Token);

        Assert.True(cts.IsCancellationRequested);
        Assert.Equal(1, restarted);
        Assert.Empty(notRestarted);
        Assert.False(File.Exists(Path.Combine(root, "active-slot.json")));
        Assert.Equal(1, tasks.Ran.Count + processes.Started.Count);
    }

    // 7HfdVV: a cancellation that arrives once the stop has been sent but before StopAsync returns still restarts the host.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Turning_slots_off_restarts_a_host_whose_stop_was_cancelled_after_it_was_sent()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = ActivatedInstall(root);
        using var cts = new CancellationTokenSource();
        host.StopsWhenAsked(_ => cts.Cancel());
        host.Start();
        processes.OnStart = () => host.Start();

        try { await m.DeactivateSlotsAsync(() => null, cts.Token); }
        catch (OperationCanceledException) { }

        Assert.True(cts.IsCancellationRequested);
        Assert.Single(host.Sent(HostOps.Stop));
        Assert.Single(processes.Started);
    }

    // Only a person turns slots off, and never during an update: refused, nothing changes and no host is touched.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Network")]
    public async Task Turning_slots_off_is_refused_for_an_agent_and_during_an_update(bool updating)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = ActivatedInstall(root);
        if (updating) { File.WriteAllText(Path.Combine(root, "update-txn.json"), "{}"); }
        host.Start();

        await Assert.ThrowsAsync<HostRefusedException>(() => m.DeactivateSlotsAsync(() => updating ? null : "agent session"));
        // An install holding the lock (a slot being published, or a native install) refuses it as well.
        if (updating)
        {
            File.Delete(Path.Combine(root, "update-txn.json"));
            Directory.CreateDirectory(Path.Combine(root, "packages"));
            using var install = new FileStream(Path.Combine(root, "packages", ".velopack_lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            await Assert.ThrowsAsync<HostRefusedException>(() => m.DeactivateSlotsAsync(() => null));
        }

        Assert.True(SlotActivation.IsOn(root));
        Assert.True(File.Exists(Path.Combine(root, "active-slot.json")));
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Started);
    }

    // The person-facing switch turns slot installs on for a legacy install (the app in current) and restarts nothing; on
    // again it stays on.
    [Fact]
    [Trait("Category", "Network")]
    public async Task Turning_slots_on_sets_the_activation_and_restarts_nothing()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var logs = new List<string>();
        var m = RootInstall(root, rootLauncher: false, activated: false, logs);
        host.Start();

        await m.ActivateSlotsAsync(() => null);
        await m.ActivateSlotsAsync(() => null);

        Assert.True(SlotActivation.IsOn(root));
        Assert.True(m.SlotsOn);
        Assert.Empty(host.Sent(HostOps.Stop));
        Assert.Empty(processes.Started);
        Assert.Contains(logs, l => l.StartsWith("slots turned on", StringComparison.Ordinal));
    }

    // Only a person turns slots on, and never during an install or a recorded update: refused, and nothing is written.
    [Theory]
    [InlineData("agent")]
    [InlineData("update")]
    [InlineData("install")]
    [Trait("Category", "Network")]
    public async Task Turning_slots_on_is_refused_for_an_agent_and_during_an_update_or_install(string why)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = RootInstall(root, rootLauncher: false, activated: false, []);
        if (why == "update") { File.WriteAllText(Path.Combine(root, "update-txn.json"), "{}"); }
        Directory.CreateDirectory(Path.Combine(root, "packages"));
        using var install = why == "install"
            ? new FileStream(Path.Combine(root, "packages", ".velopack_lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None) : null;

        await Assert.ThrowsAsync<HostRefusedException>(() => m.ActivateSlotsAsync(() => why == "agent" ? "agent session" : null));

        Assert.False(SlotActivation.IsOn(root));
        Assert.False(File.Exists(Path.Combine(root, SlotActivation.FileName)));
    }
    HostManager ActivatedInstall(string root)
    {
        var m = RootInstall(root, rootLauncher: true, activated: false, []);
        File.WriteAllText(Path.Combine(root, "current", "AgentBridge.exe"), "");
        Assert.Null(SlotActivation.Set(root, true, () => null));
        var slot = new SlotPointer.Target(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
            new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
        File.WriteAllText(Path.Combine(root, "active-slot.json"),
            $$"""{"Current":{{System.Text.Json.JsonSerializer.Serialize(slot)}},"Previous":null,"Generation":4}""");
        File.WriteAllText(Path.Combine(root, "stable-entry.json"), "{}");
        host.StopsWhenAsked();
        return m;
    }

    [Fact]
    [Trait("Category", "Network")]
    public async Task A_stable_launcher_missing_after_activation_starts_and_registers_nothing()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var logs = new List<string>();
        var m = RootInstall(Path.Combine(app, "install"), rootLauncher: false, activated: true, logs);

        Assert.False(m.HostInstalled);
        Assert.Throws<InvalidOperationException>(() => m.SetStartAtSignIn(true));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => m.StartAsync());

        Assert.Empty(processes.Started);
        Assert.Empty(tasks.Registered);
        Assert.Contains(logs, l => l.StartsWith("stable-entry failed: FileNotFoundException", StringComparison.Ordinal));
    }
}
