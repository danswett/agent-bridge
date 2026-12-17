using AgentBridge.App.Core;
using Xunit;

// U3 of #6637: once the root aliases exist, the logon task and the Run entry go through them; without them, and for
// anything a person turned off, nothing is touched.
public sealed partial class HostManagerTests
{
    sealed class RunEntry(bool enabled) : IAppAtSignIn
    {
        public bool Enabled { get; private set; } = enabled;
        public int Writes;
        public void Set(bool on) { Enabled = on; Writes++; }
    }

    static readonly System.Xml.Linq.XNamespace TaskXml = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    string Command(string name) => System.Xml.Linq.XDocument.Parse(tasks.Registered[name]).Root!.Descendants(TaskXml + "Command").Single().Value.Trim('"');

    [Fact]
    public void After_the_root_aliases_exist_the_logon_task_and_run_entry_go_through_them()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = RootInstall(root, rootLauncher: false, activated: false, []);
        m.SetStartAtSignIn(true);
        Assert.Equal(Path.Combine(root, "current", "agent-bridge-hostw.exe"), Command(m.TaskName));
        // SlotMigration installs both aliases.
        File.WriteAllText(Path.Combine(root, "agent-bridge-hostw.exe"), "");
        File.WriteAllText(Path.Combine(root, "AgentBridge.exe"), "");
        var run = new RunEntry(enabled: true);
        var logs = new List<string>();

        Assert.Equal((true, true), StableEntryRoutes.Route(m, run, logs.Add));

        Assert.Equal(Path.Combine(root, "agent-bridge-hostw.exe"), Command(m.TaskName));
        Assert.Equal(1, run.Writes);
        Assert.Contains(logs, line => line.Contains("through the root alias", StringComparison.Ordinal));
    }

    [Fact]
    public void Without_the_root_aliases_nothing_at_sign_in_is_touched()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var m = RootInstall(Path.Combine(app, "install"), rootLauncher: false, activated: false, []);
        m.SetStartAtSignIn(true);
        // Marked, so any write over it shows.
        tasks.Registered[m.TaskName] = "as registered before";
        var run = new RunEntry(enabled: true);

        Assert.Equal((false, false), StableEntryRoutes.Route(m, run));

        Assert.Equal("as registered before", tasks.Registered[m.TaskName]);
        Assert.Equal(0, run.Writes);
    }

    [Fact]
    public void What_a_person_turned_off_stays_off()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = RootInstall(root, rootLauncher: true, activated: false, []);
        File.WriteAllText(Path.Combine(root, "AgentBridge.exe"), "");
        var run = new RunEntry(enabled: false);

        Assert.Equal((false, false), StableEntryRoutes.Route(m, run));

        Assert.False(m.StartsAtSignIn);
        Assert.Equal((false, 0), (run.Enabled, run.Writes));
    }

    [Fact]
    public void A_logon_task_a_person_disabled_is_not_registered_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = RootInstall(root, rootLauncher: true, activated: false, []);
        File.WriteAllText(Path.Combine(root, "AgentBridge.exe"), "");
        m.SetStartAtSignIn(true);
        tasks.Registered[m.TaskName] = "disabled in Task Scheduler";
        tasks.Disabled.Add(m.TaskName);
        var run = new RunEntry(enabled: true);

        Assert.Equal((false, true), StableEntryRoutes.Route(m, run));

        Assert.Equal("disabled in Task Scheduler", tasks.Registered[m.TaskName]);
        Assert.Equal(1, run.Writes);
    }

    [Fact]
    public void An_alias_the_stable_entry_cannot_resolve_changes_nothing_and_says_why()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var m = RootInstall(root, rootLauncher: true, activated: false, []);
        m.SetStartAtSignIn(true);
        var before = tasks.Registered[m.TaskName];
        // The host's alias is there but the app's is not: the stable entry refuses rather than half-routing.
        var run = new RunEntry(enabled: true);
        var logs = new List<string>();

        Assert.Equal((false, false), StableEntryRoutes.Route(m, run, logs.Add));

        Assert.Equal(before, tasks.Registered[m.TaskName]);
        Assert.Equal(0, run.Writes);
        Assert.Contains(logs, line => line.StartsWith("stable-entry routes not changed", StringComparison.Ordinal));
    }

    // D3c: before a slot install hands over, every profile's enabled logon task goes through the root alias; a disabled one,
    // a missing one and every host are left as they are.
    [Fact]
    public void A_slot_install_routes_every_profiles_enabled_logon_task_through_the_root_alias()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var root = Path.Combine(app, "install");
        var own = RootInstall(root, rootLauncher: false, activated: false, []);
        foreach (var name in new[] { "other", "disabled", "none" }) { Directory.CreateDirectory(Path.Combine(host.Folder, name)); }
        var m = new HostManager(own.Layout, tasks, processes, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001")
        {
            OtherProfiles = () => new[] { "other", "disabled", "none" }.Select(n => Path.Combine(host.Folder, n)),
            PackageHosts = () => [], Elevated = () => false,
        };
        HostManager For(string profile) => new(own.Layout with { Profile = profile }, tasks, processes, userId: @"PC\dana", userSid: "S-1-5-21-1-2-3-1001");
        m.SetStartAtSignIn(true);
        For("other").SetStartAtSignIn(true);
        For("disabled").SetStartAtSignIn(true);
        tasks.Disabled.Add(For("disabled").TaskName);
        var before = tasks.Registered[For("disabled").TaskName];
        Assert.Equal(0, m.RouteSignInThroughStableEntry());
        File.WriteAllText(Path.Combine(root, "agent-bridge-hostw.exe"), "");

        Assert.Equal(2, m.RouteSignInThroughStableEntry());

        var alias = Path.Combine(root, "agent-bridge-hostw.exe");
        Assert.Equal((alias, alias), (Command(m.TaskName), Command(For("other").TaskName)));
        Assert.Equal(before, tasks.Registered[For("disabled").TaskName]);
        Assert.False(tasks.Registered.ContainsKey(For("none").TaskName));
        Assert.Empty(tasks.Ran);
        Assert.Empty(processes.Started);
    }
}
