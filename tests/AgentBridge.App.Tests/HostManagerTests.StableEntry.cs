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
