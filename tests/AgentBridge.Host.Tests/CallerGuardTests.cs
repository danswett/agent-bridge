using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

// Who a local connection is (§6.3 invariant 13), from synthetic process chains: nothing here
// depends on what really runs the tests.
public sealed class CallerGuardTests
{
    static readonly DateTimeOffset T0 = new(2026, 10, 29, 20, 0, 0, TimeSpan.Zero);
    const string App = @"C:\Users\me\AppData\Local\AgentBridge\current\AgentBridge.exe";

    static PeerProcess P(int id, string image, int minutes = 0) => new(id, T0.AddMinutes(minutes), image);

    static CallerGuard Guard(params KnownProcess[] known) => new(() => known, App);

    [Fact]
    public void The_app_beside_the_host_started_from_the_desktop_is_the_app()
    {
        var caller = Guard().Classify([P(10, App, 5), P(4, @"C:\Windows\explorer.exe")]);

        Assert.Equal(new Caller(CallerKind.App, $"the {Product.App}"), caller);
    }

    [Fact]
    public void The_app_started_from_inside_an_agent_session_is_that_session_not_the_app()
    {
        var caller = Guard(new KnownProcess(20, T0, "the copilot session 1a2b3c4d")).Classify([P(30, App, 9), P(25, @"C:\Program Files\PowerShell\7\pwsh.exe", 5), P(20, @"C:\nodejs\node.exe")]);

        Assert.Equal(new Caller(CallerKind.Agent, "pid 30, inside the copilot session 1a2b3c4d (pid 20)"), caller);
    }

    [Fact]
    public void An_agent_CLI_in_the_ancestry_is_an_agent_by_its_name_alone()
    {
        var caller = Guard().Classify([P(30, @"C:\tools\agent-bridge-host.exe", 9), P(25, @"C:\Windows\System32\cmd.exe", 5), P(20, @"C:\Users\me\.local\bin\Claude.exe")]);

        Assert.Equal(CallerKind.Agent, caller.Kind);
        Assert.Equal("pid 30, inside a claude process (pid 20)", caller.Description);
    }

    [Fact]
    public void A_session_whose_pid_has_been_reused_is_not_the_process_now_holding_it()
    {
        var caller = Guard(new KnownProcess(20, T0.AddHours(-3), "the copilot session 1a2b3c4d")).Classify([P(30, App, 9), P(20, @"C:\Windows\explorer.exe")]);

        Assert.Equal(CallerKind.App, caller.Kind);
    }

    [Fact]
    public void Anything_else_of_the_users_is_neither_app_nor_agent_and_one_that_cannot_be_traced_is_not_trusted()
    {
        Assert.Equal(new Caller(CallerKind.Other, $"pwsh.exe (pid 30), which is not the {Product.App} beside this host"),
            Guard().Classify([P(30, @"C:\Program Files\PowerShell\7\pwsh.exe"), P(4, @"C:\Windows\explorer.exe")]));
        // The app's name somewhere else is not the app beside this host.
        Assert.Equal(CallerKind.Other, Guard().Classify([P(30, @"C:\Temp\AgentBridge.exe")]).Kind);
        Assert.Equal(new Caller(CallerKind.Other, "a process the host could not trace"), Guard().Classify(Array.Empty<PeerProcess>()));
    }

    [Fact]
    public void The_hosts_own_program_run_by_a_person_is_its_command_line_and_run_inside_a_session_is_that_session()
    {
        const string host = @"C:\Users\me\AppData\Local\AgentBridge\current\agent-bridge-host.exe";
        var guard = new CallerGuard(() => [], App, hostImage: host);

        Assert.Equal(new Caller(CallerKind.HostCli, "agent-bridge-host's command line (pid 30)"),
            guard.Classify([P(30, host, 9), P(25, @"C:\Program Files\PowerShell\7\pwsh.exe", 5), P(4, @"C:\Windows\explorer.exe")]));
        Assert.Equal(CallerKind.Agent, guard.Classify([P(30, host, 9), P(25, @"C:\Program Files\PowerShell\7\pwsh.exe", 5), P(20, @"C:\bin\copilot.exe")]).Kind);
        Assert.Equal(CallerKind.Other, guard.Classify([P(30, @"C:\Temp\agent-bridge-host.exe"), P(4, @"C:\Windows\explorer.exe")]).Kind);
        Assert.Equal(CallerKind.Other, guard.Classify(new ProcessAncestry([P(30, host, 9)], Complete: false)).Kind);
    }

    [Fact]
    public void The_hosts_MCP_server_under_the_shim_is_the_agent_above_it_and_under_a_shim_with_no_agent_above_it_is_nobody()
    {
        const string host = @"C:\Users\me\AppData\Local\AgentBridge\current\agent-bridge-host.exe";
        const string shim = @"C:\Users\me\.agent-ha-bridge\runtime\mcp\0123abcd\agent-bridge-mcp.exe";
        var guard = new CallerGuard(() => [new KnownProcess(20, T0, "the copilot session 1a2b3c4d")], App, hostImage: host);

        Assert.Equal(new Caller(CallerKind.Agent, "pid 30, inside the copilot session 1a2b3c4d (pid 20)"),
            guard.Classify([P(30, host, 9), P(25, shim, 5), P(20, @"C:\nodejs\node.exe")]));
        Assert.Equal(CallerKind.Agent, guard.Classify([P(31, host, 9), P(26, shim, 5), P(21, @"C:\bin\copilot.exe", 1)]).Kind);
        // A shim a person or script starts is not the host's command line run by that person.
        Assert.Equal(new Caller(CallerKind.Other, "the MCP shim (pid 25) outside an agent session"),
            guard.Classify([P(30, host, 9), P(25, shim, 5), P(4, @"C:\Windows\explorer.exe")]));
    }

    [Theory]
    [InlineData(25, "pwsh.exe", 0)]
    [InlineData(25, "python.exe", 0)]
    [InlineData(25, "explorer.exe", 0)]
    [InlineData(4, "explorer.exe", 1)]
    [InlineData(4, "explorer.exe", 0)]
    public void Where_required_only_this_desktops_own_shell_as_direct_parent_is_a_person_CLI(int parent, string image, int minutes)
    {
        var guard = new CallerGuard(() => [], null, hostImage: App, desktopShell: () => P(4, @"C:\Windows\explorer.exe"));
        Assert.Equal(parent == 4 && minutes == 0 ? CallerKind.HostCli : CallerKind.Other,
            guard.Classify([P(30, App, 9), P(parent, @"C:\" + image, minutes), P(4, @"C:\Windows\explorer.exe")]).Kind);
    }

    [Fact]
    public void Only_a_migrate_or_rollback_that_is_not_a_dry_run_is_refused_inside_a_session()
    {
        Assert.True(MigrateCommands.Writes(["migrate"]));
        Assert.True(MigrateCommands.Writes(["rollback", "--profile", "work"]));
        Assert.False(MigrateCommands.Writes(["migrate", "--dry-run"]));
        Assert.False(MigrateCommands.Writes(["migration", "status"]));
    }

    [Fact]
    public void An_ancestry_read_only_in_part_is_not_the_app_but_an_agent_in_the_part_read_still_counts()
    {
        var partial = new ProcessAncestry([P(10, App, 5)], Complete: false);

        Assert.Equal(new Caller(CallerKind.Other, "AgentBridge.exe (pid 10), whose ancestry could not be read in full"), Guard().Classify(partial));
        Assert.Equal(CallerKind.Agent, Guard().Classify(new ProcessAncestry([P(30, App, 9), P(20, @"C:\bin\copilot.exe")], Complete: false)).Kind);
    }

    [Fact]
    public void The_hosts_command_line_knows_it_runs_inside_a_session_by_its_ancestry_or_by_the_variable_a_launch_sets()
    {
        var inAgent = new ProcessAncestry([P(30, @"C:\app\agent-bridge-host.exe", 9), P(20, @"C:\bin\copilot.exe")], true);
        var atDesk = new ProcessAncestry([P(30, @"C:\app\agent-bridge-host.exe", 9), P(25, @"C:\Windows\explorer.exe")], true);

        Assert.Equal("inside a copilot process (pid 20)", AgentAncestry.Inside(null, inAgent, () => []));
        Assert.Null(AgentAncestry.Inside(null, atDesk, () => []));
        // Started detached, its parent gone: the variable every launched agent inherits says it.
        Assert.Equal($"inside a session the {Product.HostName} launched (AGENT_BRIDGE_SESSION is set)", AgentAncestry.Inside("5b0e…", atDesk, () => []));
        Assert.Equal(Launchers.SessionVariable, AgentAncestry.SessionVariable);
        // Not knowing is not leave: macOS without ps, or an ancestor /proc will not show.
        Assert.StartsWith("in a process tree that could not be traced in full", AgentAncestry.Inside(null, atDesk with { Complete = false }, () => []));
        Assert.StartsWith("in a process tree that could not be traced in full", AgentAncestry.Inside(null, ProcessAncestry.Unknown, () => []));
    }

    [Fact]
    public void A_connection_is_classified_once_for_its_session_ops_but_afresh_for_managing_the_host()
    {
        var scans = 0;
        var time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(T0);
        var guard = new CallerGuard(() => { scans++; return []; }, App, time: time,
            ancestryOf: _ => new ProcessAncestry([P(10, App, 5), P(4, @"C:\Windows\explorer.exe")], true));
        var channel = new Channel();

        for (var chunk = 0; chunk < 1000; chunk++) { Assert.Equal(CallerKind.App, guard.Classify(channel).Kind); }
        Assert.Equal(1, scans);

        guard.Classify(channel, fresh: true);
        Assert.Equal(2, scans);
        time.Advance(CallerGuard.MaxAge);
        guard.Classify(channel);
        Assert.Equal(3, scans);
        // Another connection is classified on its own.
        guard.Classify(new Channel());
        Assert.Equal(4, scans);
    }

    sealed class Channel : AgentBridge.Transport.IProtocolChannel
    {
        public string PeerId => "local-10";
        public string PeerName => "app";
        public string PeerKind => "local";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    [Fact]
    public void A_canonical_image_does_not_make_an_in_process_or_relay_channel_an_update_reporter()
    {
        var image = Path.Combine(Path.GetTempPath(), "canonical-app", CallerGuard.AppExecutable);
        var guard = new CallerGuard(() => [], image,
            ancestryOf: _ => new ProcessAncestry([P(10, image, 5)], Complete: true));

        Assert.False(guard.IsUpdateReporter(new Channel()));
    }

    [Fact]
    public void In_an_installation_only_the_named_apps_are_the_app_and_outside_one_the_app_beside_the_host_is()
    {
        const string Slot = @"C:\Users\me\AppData\Local\AgentBridge\slots\0.1.2-ab\AgentBridge.exe";
        const string Previous = @"C:\Users\me\AppData\Local\AgentBridge\slots\0.1.1-cd\AgentBridge.exe";
        IReadOnlyList<string>? named = [Slot, Previous];
        var guard = new CallerGuard(() => [], App, namedApps: () => named);
        PeerProcess[] desktop = [P(4, @"C:\Windows\explorer.exe")];

        Assert.Equal(CallerKind.App, guard.Classify([P(10, Slot, 5), .. desktop]).Kind);
        Assert.Equal(CallerKind.App, guard.Classify([P(10, Previous, 5), .. desktop]).Kind);
        // The folder beside the host is no app's once it is not named.
        Assert.Equal(CallerKind.Other, guard.Classify([P(10, App, 5), .. desktop]).Kind);
        Assert.Equal(CallerKind.Other, guard.Classify([P(10, @"C:\Users\me\AppData\Local\AgentBridge\slots\0.1.0-ef\AgentBridge.exe", 5), .. desktop]).Kind);
        // An agent above any app is still an agent's, from every folder.
        foreach (var image in new[] { Slot, Previous, App, @"C:\Users\me\AppData\Local\AgentBridge\slots\0.1.0-ef\AgentBridge.exe" })
        { Assert.Equal(CallerKind.Agent, guard.Classify([P(10, image, 5), P(9, @"C:\tools\copilot.exe", 3), .. desktop]).Kind); }
        // A lookalike of a named folder is not it, and is refused with the text released apps match on.
        var lookalike = guard.Classify([P(10, @"C:\Users\me\AppData\Local\AgentBridge\slots\0.1.2-ab-evil\AgentBridge.exe", 5), .. desktop]);
        Assert.Equal(CallerKind.Other, lookalike.Kind);
        Assert.EndsWith($"which is not the {Product.App} beside this host", lookalike.Description);
        named = [];
        Assert.Equal(CallerKind.Other, guard.Classify([P(10, Slot, 5), .. desktop]).Kind);
        named = null;
        Assert.Equal(CallerKind.App, guard.Classify([P(10, App, 5), .. desktop]).Kind);
        Assert.Equal(CallerKind.Other, guard.Classify([P(10, Slot, 5), .. desktop]).Kind);
    }

    [Fact]
    public void The_named_entries_are_the_verified_apps_of_the_pointer_s_current_and_previous_or_current_without_one()
    {
        var root = Directory.CreateTempSubdirectory("ab-slot-").FullName;
        try
        {
            static string Target(string relative) => $$"""{"Slot":{"RelativePath":{{System.Text.Json.JsonSerializer.Serialize(relative)}},"Version":"0.1.2"},"Package":"packages/p"}""";
            var pointer = Path.Combine(root, "active-slot.json");
            void Point(string current, string? previous) =>
                File.WriteAllText(pointer, $$"""{"Current":{{Target(current)}},"Previous":{{(previous is null ? "null" : Target(previous))}},"Generation":1}""");
            string Install(string folder)
            {
                var app = Path.Combine(Directory.CreateDirectory(Path.Combine(root, folder)).FullName, CallerGuard.AppExecutable);
                File.WriteAllText(app, "");
                return app;
            }
            void Verify(string name) => File.WriteAllText(Path.Combine(root, "slots", name + ".verified.json"), "{}");
            var current = Install("current");
            var a = Install(@"slots\0.1.2-ab");
            var b = Install(@"slots\0.1.1-cd");
            var payload = Path.GetDirectoryName(current)!;

            // Not an installation without Update.exe: the caller keeps the app beside the host.
            Assert.Null(SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable));
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            Assert.Null(SlotLayout.NamedEntries(root, CallerGuard.AppExecutable));
            // No pointer: current\ alone.
            Assert.Equal([current], SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable));
            // A pointer: its folders, each once verified, and never current\.
            Point(@"slots\0.1.2-ab", @"slots\0.1.1-cd");
            Assert.Empty(SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable)!);
            Verify("0.1.2-ab");
            Assert.Equal([a], SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable));
            Verify("0.1.1-cd");
            Assert.Equal([a, b], SlotLayout.NamedEntries(Path.GetDirectoryName(b)!, CallerGuard.AppExecutable));
            Point(@"slots\0.1.2-ab", null);
            Assert.Equal([a], SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable));
            // An empty verification is none.
            File.WriteAllText(Path.Combine(root, "slots", "0.1.2-ab.verified.json"), "");
            Assert.Empty(SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable)!);
            Verify("0.1.2-ab");
            // Anything damaged names nothing.
            foreach (var bad in new[] { @"slots\..", @"slots\0.1.2-ab\x", @"current", @"..\slots\0.1.2-ab", @"slots\" })
            {
                Point(@"slots\0.1.2-ab", bad);
                Assert.Empty(SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable)!);
            }
            File.WriteAllText(pointer, "{not json");
            Assert.Empty(SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable)!);
            Point(@"slots\0.1.3-missing", null);
            Assert.Empty(SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable)!);
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // #8415 Q2: a link above the installation's root (a redirected profile folder) names on as before; one below it does not.
    [Fact]
    public void The_named_entries_ignore_a_link_above_the_root_and_refuse_one_below_it()
    {
        var top = Directory.CreateTempSubdirectory("ab-slot-link-").FullName;
        var link = Path.Combine(top, "profile");
        var outside = Path.Combine(top, "outside");
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(top, "real")).FullName;
            Junction(link, real);
            var root = Path.Combine(link, "AgentBridge");
            var current = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "current")).FullName, CallerGuard.AppExecutable);
            File.WriteAllText(current, "");
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            var slot = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.2-ab")).FullName, CallerGuard.AppExecutable);
            File.WriteAllText(slot, "");
            File.WriteAllText(Path.Combine(root, "slots", "0.1.2-ab.verified.json"), "{}");
            var payload = Path.GetDirectoryName(current)!;

            Assert.Equal([current], SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable));
            File.WriteAllText(Path.Combine(root, "active-slot.json"),
                """{"Current":{"Slot":{"RelativePath":"slots/0.1.2-ab","Version":"0.1.2"},"Package":"packages/p"},"Previous":{"Slot":{"RelativePath":"slots/0.1.1-cd","Version":"0.1.1"},"Package":"packages/p"},"Generation":1}""");
            Assert.Equal([slot], SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable));

            // A named folder that is itself a link names nothing.
            Directory.CreateDirectory(Path.Combine(outside, "0.1.1-cd"));
            File.WriteAllText(Path.Combine(outside, "0.1.1-cd", CallerGuard.AppExecutable), "");
            File.WriteAllText(Path.Combine(root, "slots", "0.1.1-cd.verified.json"), "{}");
            Junction(Path.Combine(root, "slots", "0.1.1-cd"), Path.Combine(outside, "0.1.1-cd"));
            Assert.Empty(SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable)!);
        }
        finally
        {
            foreach (var j in new[] { Path.Combine(link, "AgentBridge", "slots", "0.1.1-cd"), link })
            { if (Directory.Exists(j) && new DirectoryInfo(j).LinkTarget is not null) { Directory.Delete(j); } }
            Directory.Delete(top, recursive: true);
        }
    }

    static void Junction(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        Assert.True(mklink.ExitCode == 0, $"mklink /J {link} {target}: {mklink.StandardError.ReadToEnd()}");
    }

    [Fact]
    public void The_active_entry_is_the_app_of_the_slot_the_pointer_names_from_either_payload()
    {
        var root = Directory.CreateTempSubdirectory("ab-slot-").FullName;
        try
        {
            string Pointer(string relative) => $$"""{"Current":{"Slot":{"RelativePath":{{System.Text.Json.JsonSerializer.Serialize(relative)}},"Version":"0.1.2"},"Package":"packages/p"},"Previous":null,"Generation":1}""";
            var current = Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
            var slot = Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.2-ab")).FullName;
            var app = Path.Combine(slot, CallerGuard.AppExecutable);
            File.WriteAllText(app, "");
            File.WriteAllText(Path.Combine(root, "active-slot.json"), Pointer(@"slots\0.1.2-ab"));

            // Not an installation without Update.exe.
            Assert.Null(SlotLayout.ActiveEntry(current, CallerGuard.AppExecutable));
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            Assert.Equal(app, SlotLayout.ActiveEntry(current, CallerGuard.AppExecutable));
            Assert.Equal(app, SlotLayout.ActiveEntry(slot + Path.DirectorySeparatorChar, CallerGuard.AppExecutable));
            // A folder that is not a payload of the installation.
            Assert.Null(SlotLayout.ActiveEntry(root, CallerGuard.AppExecutable));
            foreach (var bad in new[] { @"slots\..", @"slots\0.1.2-ab\x", @"current", @"..\slots\0.1.2-ab", @"slots\" })
            {
                File.WriteAllText(Path.Combine(root, "active-slot.json"), Pointer(bad));
                Assert.Null(SlotLayout.ActiveEntry(current, CallerGuard.AppExecutable));
            }
            File.WriteAllText(Path.Combine(root, "active-slot.json"), "{not json");
            Assert.Null(SlotLayout.ActiveEntry(current, CallerGuard.AppExecutable));
            File.WriteAllText(Path.Combine(root, "active-slot.json"), Pointer(@"slots\0.1.3-missing"));
            Assert.Null(SlotLayout.ActiveEntry(current, CallerGuard.AppExecutable));
            File.Delete(Path.Combine(root, "active-slot.json"));
            Assert.Null(SlotLayout.ActiveEntry(current, CallerGuard.AppExecutable));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void The_app_the_guard_lets_manage_the_host_is_the_executable_the_app_ships_as()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) { root = Path.GetDirectoryName(root)!; }
        var project = System.Xml.Linq.XDocument.Load(Path.Combine(root, "src", "AgentBridge.App", "AgentBridge.App.csproj"));
        var assembly = project.Descendants("AssemblyName").Single().Value;
        var pack = File.ReadAllText(Path.Combine(root, "build", "pack-app.ps1"));

        Assert.Equal(CallerGuard.AppExecutable, assembly + ".exe");
        Assert.Contains($"-e {CallerGuard.AppExecutable}", pack, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, "workspace", "add")]
    [InlineData(true, "workspace", "remove")]
    [InlineData(true, "config", "set")]
    [InlineData(true, "config", "unset")]
    [InlineData(false, "workspace", "list")]
    [InlineData(false, "config", "show")]
    public void Only_the_config_commands_that_change_the_file_are_refused_inside_a_session(bool writes, string noun, string verb)
    {
        Assert.Equal(writes, ConfigCommands.Writes([noun, verb, "x", "y"]));
    }

    [Theory]
    [InlineData(true, "token", "set")]
    [InlineData(true, "token", "clear")]
    [InlineData(false, "status", null)]
    [InlineData(false, "token", null)]
    public void Only_the_home_assistant_commands_that_change_the_token_are_refused_inside_a_session(bool writes, string noun, string? verb)
    {
        Assert.Equal(writes, HaCommands.Writes(verb is null ? ["ha", noun] : ["ha", noun, verb]));
    }
}
