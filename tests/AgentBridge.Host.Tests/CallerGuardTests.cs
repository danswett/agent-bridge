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
    public void A_complete_chain_with_no_agent_in_it_is_the_app_or_host_command_line_even_when_an_agent_parent_was_lost()
    {
        // The accepted residual of #8488: ProcessChain.Walk ends complete at a parent that has
        // gone or whose id was reused, so an agent's detached child reaches Classify as this
        // one-process chain. Pinned, not endorsed: a positive-person check (C1) is still owed.
        const string host = @"C:\Users\me\AppData\Local\AgentBridge\current\agent-bridge-host.exe";
        var known = new KnownProcess(20, T0, "the copilot session 1a2b3c4d");

        Assert.Equal(CallerKind.App, Guard(known).Classify([P(30, App, 9)]).Kind);
        // The pipe's guard (Program.cs) has no desktop-shell check, so the host's own program is its command line too.
        Assert.Equal(CallerKind.HostCli, new CallerGuard(() => [known], App, hostImage: host).Classify([P(31, host, 9)]).Kind);
        // Where the desktop shell must be the direct parent (GrantCommands), the orphan is nobody.
        Assert.Equal(CallerKind.Other, new CallerGuard(() => [known], null, hostImage: host, desktopShell: () => P(4, @"C:\Windows\explorer.exe")).Classify([P(31, host, 9)]).Kind);
        // What still holds: the same chain cut short, or with the agent still above it, is not the app.
        Assert.Equal(CallerKind.Other, Guard(known).Classify(new ProcessAncestry([P(30, App, 9)], Complete: false)).Kind);
        Assert.Equal(CallerKind.Agent, Guard(known).Classify([P(30, App, 9), P(20, @"C:\nodejs\node.exe")]).Kind);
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

    // #8599: the host's command line counts only with a person present. Below the first shell,
    // the nearest ancestor that says who started it decides; svchost 7 is the Task Scheduler.
    // An ssh login is a person's (owner ruling), even in session 0 where Windows OpenSSH runs it.
    [Theory]
    [InlineData(true, 1, @"C:\Program Files\WindowsApps\Microsoft.WindowsTerminal\WindowsTerminal.exe", @"C:\Windows\System32\svchost.exe")]
    [InlineData(true, 1, @"C:\Windows\explorer.exe", "")]
    [InlineData(true, 1, @"C:\Users\me\AppData\Local\Programs\Microsoft VS Code\Code.exe", @"C:\Windows\explorer.exe")]
    [InlineData(true, 1, @"C:\Windows\System32\sihost.exe", @"C:\Windows\System32\svchost.exe")]
    [InlineData(true, 1, @"C:\Windows\System32\RuntimeBroker.exe", @"C:\Windows\System32\svchost.exe")]
    [InlineData(true, 1, @"C:\Windows\System32\OpenConsole.exe", @"C:\Windows\System32\svchost.exe")]
    [InlineData(true, 1, @"C:\Windows\System32\conhost.exe", @"C:\Windows\System32\svchost.exe")]
    [InlineData(true, 1, @"C:\Windows\System32\svchost.exe", "")]
    [InlineData(true, 1, @"C:\Windows\System32\svchost.exe", "services")]
    [InlineData(true, 1, "", "")]
    [InlineData(false, 1, @"C:\Windows\System32\taskhostw.exe", "")]
    [InlineData(false, 1, @"C:\Windows\System32\taskeng.exe", "")]
    [InlineData(false, 1, @"C:\Windows\System32\wbem\WmiPrvSE.exe", "")]
    [InlineData(false, 1, @"C:\Windows\System32\services.exe", "")]
    [InlineData(true, 1, @"C:\Windows\System32\OpenSSH\sshd.exe", @"C:\Windows\System32\services.exe")]
    [InlineData(true, 0, @"C:\Windows\System32\OpenSSH\sshd.exe", @"C:\Windows\System32\services.exe")]
    [InlineData(false, -1, @"C:\Windows\System32\OpenSSH\sshd.exe", @"C:\Windows\System32\services.exe")]
    [InlineData(false, 1, @"C:\Windows\System32\wscript.exe", "scheduler")]
    [InlineData(false, 0, @"C:\Windows\explorer.exe", "")]
    [InlineData(false, -1, @"C:\Windows\explorer.exe", "")]
    public void The_hosts_command_line_needs_a_person_present(bool person, int session, string above, string top)
    {
        const string host = @"C:\Users\me\AppData\Local\AgentBridge\current\agent-bridge-host.exe";
        var guard = new CallerGuard(() => [], App, hostImage: host,
            sessionOf: _ => session < 0 ? null : (uint)session, scheduler: () => 7);
        List<PeerProcess> chain = [P(30, host, 9), P(25, @"C:\Program Files\PowerShell\7\pwsh.exe", 5), P(24, @"C:\Windows\System32\cmd.exe", 4)];
        if (above.Length > 0) { chain.Add(P(above.EndsWith("svchost.exe") ? 6 : 20, above, 3)); }
        if (top == "scheduler") { chain.Add(P(7, @"C:\Windows\System32\svchost.exe", 1)); }
        // A whole chain: a svchost that is not the Task Scheduler (DcomLaunch, say) sits under services.exe and wininit.exe.
        else if (top == "services") { chain.Add(P(8, @"C:\Windows\System32\services.exe", 1)); chain.Add(P(2, @"C:\Windows\System32\wininit.exe", 0)); }
        else if (top.Length > 0) { chain.Add(P(8, top, 1)); }

        var caller = guard.Classify(chain);

        Assert.Equal(person ? CallerKind.HostCli : CallerKind.Other, caller.Kind);
        if (!person) { Assert.StartsWith("host command line with no person present", caller.Description); }
    }

    // #8813: a console opened inside an ssh login (session 0) still has sshd above it. Only an sshd
    // reached before any unattended launcher or svchost counts, and the session must still be readable.
    [Theory]
    [InlineData(true, 0, "conhost|sshd|services")]
    [InlineData(true, 0, "OpenConsole|conhost|sshd|services")]
    [InlineData(true, 1, "conhost|sshd|services")]
    [InlineData(false, -1, "conhost|sshd")]
    [InlineData(false, 0, "conhost")]
    [InlineData(false, 0, "conhost|services")]
    [InlineData(false, 0, "taskhostw|sshd")]
    [InlineData(false, 0, "conhost|taskhostw|sshd")]
    [InlineData(false, 0, "conhost|scheduler|sshd")]
    [InlineData(false, 0, "conhost|svchost|sshd")]
    [InlineData(false, 0, "conhost|unreadable|sshd")]
    [InlineData(false, 0, "conhost|nameonly|sshd")]
    [InlineData(false, 0, "conhost|spoofed|sshd")]
    [InlineData(false, 0, "conhost|spoofed|services")]
    public void An_ssh_login_counts_through_a_console_opened_inside_it(bool person, int session, string above)
    {
        const string host = @"C:\Users\me\AppData\Local\AgentBridge\current\agent-bridge-host.exe";
        var guard = new CallerGuard(() => [], App, hostImage: host,
            sessionOf: _ => session < 0 ? null : (uint)session, scheduler: () => 7);
        List<PeerProcess> chain = [P(30, host, 9), P(25, @"C:\Program Files\PowerShell\7\pwsh.exe", 5)];
        var id = 20;
        foreach (var name in above.Split('|'))
        {
            chain.Add(name switch
            {
                "scheduler" => P(7, @"C:\Windows\System32\svchost.exe", 1),
                "sshd" => P(id--, @"C:\Windows\System32\OpenSSH\sshd.exe", 2),
                // Only the image Windows OpenSSH installs counts, not any file named sshd.exe.
                "spoofed" => P(id--, @"C:\Users\me\tools\OpenSSH\sshd.exe", 2),
                "unreadable" => new PeerProcess(id--, T0, null),
                // An image query that failed leaves the snapshot's bare name (ProcessChain.Windows).
                "nameonly" => new PeerProcess(id--, T0, "cmd.exe"),
                _ => P(id--, $@"C:\Windows\System32\{name}.exe", 2),
            });
        }

        var caller = guard.Classify(chain);

        Assert.Equal(person ? CallerKind.HostCli : CallerKind.Other, caller.Kind);
        if (!person) { Assert.StartsWith("host command line with no person present", caller.Description); }
    }

    [Fact]
    public void The_task_schedulers_own_process_is_no_person_and_an_unknown_scheduler_refuses_nobody()
    {
        const string host = @"C:\Users\me\AppData\Local\AgentBridge\current\agent-bridge-host.exe";
        PeerProcess[] chain = [P(30, host, 9), P(25, @"C:\Program Files\PowerShell\7\pwsh.exe", 5), P(7, @"C:\Windows\System32\svchost.exe", 1)];

        Assert.Equal(new Caller(CallerKind.Other, "host command line with no person present (started by the Task Scheduler, pid 7)"),
            new CallerGuard(() => [], App, hostImage: host, sessionOf: _ => 1, scheduler: () => 7).Classify(chain));
        Assert.Equal(CallerKind.HostCli, new CallerGuard(() => [], App, hostImage: host, sessionOf: _ => 1, scheduler: () => null).Classify(chain).Kind);
        // Where this desktop's own shell must be the parent, that check alone decides.
        Assert.Equal(CallerKind.HostCli, new CallerGuard(() => [], App, hostImage: host, desktopShell: () => P(4, @"C:\Windows\explorer.exe"),
            sessionOf: _ => 0).Classify([P(30, host, 9), P(4, @"C:\Windows\explorer.exe")]).Kind);
    }

    [Fact]
    public void On_Windows_the_session_and_the_task_scheduler_are_read_from_this_machine()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Null(CallerGuard.SchedulerProcess()); return; }
        Assert.NotNull(CallerGuard.SessionOf(Environment.ProcessId));
        Assert.True(CallerGuard.SchedulerProcess() is { } pid && System.Diagnostics.Process.GetProcessById(pid).ProcessName == "svchost");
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
    public void The_update_observer_is_trusted_only_by_a_complete_ancestry_with_no_agent()
    {
        // Native and fully qualified wherever the suite runs (a Windows-style path is relative on Linux).
        var Observer = Path.Combine(Path.GetTempPath(), "AgentBridge", "current", "AgentBridge.UpdateObserver.exe");
        var guard = new CallerGuard(() => [], App, observerImage: Observer);

        Assert.Equal(CallerKind.UpdateObserver, guard.Classify(new ProcessAncestry([P(40, Observer, 5), P(4, App)], Complete: true)).Kind);
        Assert.Equal(new Caller(CallerKind.Other, "AgentBridge.UpdateObserver.exe (pid 40), whose ancestry could not be read in full"),
            guard.Classify(new ProcessAncestry([P(40, Observer, 5)], Complete: false)));
        Assert.Equal(CallerKind.Agent, guard.Classify(new ProcessAncestry([P(40, Observer, 5), P(20, @"C:\bin\copilot.exe")], Complete: true)).Kind);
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

    // A slot as SlotPreparation names it and SlotPointer points at and verifies it.
    static string Hex(char c) => new(c, 64);
    static string Target(string version, char hex) =>
        $$"""{"Slot":{"RelativePath":"slots\\{{version}}-{{Hex(hex)}}","Version":"{{version}}","Digest":{"Algorithm":"SHA256","Hex":"{{Hex(hex).ToUpperInvariant()}}"},"ManifestIdentity":"m"},"Package":"packages/p.nupkg"}""";
    static string Install(string root, string version, char hex)
    {
        var app = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "slots", $"{version}-{Hex(hex)}")).FullName, CallerGuard.AppExecutable);
        File.WriteAllText(app, "app");
        return app;
    }
    static void Verify(string root, string version, char hex, string? target = null, string entry = CallerGuard.AppExecutable, long length = 3) =>
        File.WriteAllText(Path.Combine(root, "slots", $"{version}-{Hex(hex)}.verified.json"),
            $$"""{"Target":{{target ?? Target(version, hex)}},"PackageLength":10,"Files":[{"Name":"{{entry}}","Length":{{length}},"Sha256":"{{Hex('C')}}"}],"Required":[]}""");
    static void Point(string root, string current, string? previous, string generation = "1") =>
        File.WriteAllText(Path.Combine(root, "active-slot.json"), $$"""{"Current":{{current}},"Previous":{{previous ?? "null"}},"Generation":{{generation}}}""");

    // The path a running image is reported under (QueryFullProcessImageNameW): links, subst and short names resolved.
    static string Final(string file)
    {
        if (!OperatingSystem.IsWindows()) { return file; }
        using var handle = File.OpenHandle(file);
        var buffer = new char[32768];
        var length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Length, 0);
        Assert.InRange(length, 1u, 32767u);
        var path = new string(buffer, 0, (int)length);
        return path.StartsWith(@"\\?\UNC\", StringComparison.Ordinal) ? @"\\" + path[8..] : path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true, CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern uint GetFinalPathNameByHandleW(Microsoft.Win32.SafeHandles.SafeFileHandle file, [System.Runtime.InteropServices.Out] char[] path, uint length, uint flags);

    static string[] Named(string payload, List<string>? notes = null) =>
        [.. (SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable, notes is null ? null : notes.Add) ?? throw new Xunit.Sdk.XunitException("not an installation")).Select(Final)];

    [Fact]
    public void The_named_entries_are_the_pointer_s_current_and_verified_previous_or_what_the_launcher_falls_back_to()
    {
        var root = Directory.CreateTempSubdirectory("ab-slot-").FullName;
        try
        {
            var current = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "current")).FullName, CallerGuard.AppExecutable);
            File.WriteAllText(current, "app");
            var a = Install(root, "0.1.2", 'a');
            var b = Install(root, "0.1.1", 'b');
            var payload = Path.GetDirectoryName(current)!;

            // Not an installation without Update.exe: the caller keeps the app beside the host.
            Assert.Null(SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable));
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            Assert.Null(SlotLayout.NamedEntries(root, CallerGuard.AppExecutable));
            // No pointer: current\ alone.
            Assert.Equal([Final(current)], Named(payload));
            // A pointer: Current even without a kept verification (Ruling A), Previous only once verified, never current\.
            Point(root, Target("0.1.2", 'a'), Target("0.1.1", 'b'));
            var notes = new List<string>();
            Assert.Equal([Final(a)], Named(payload, notes));
            Assert.Contains(notes, n => n.Contains("0.1.2-") && n.Contains("(Current)") && n.Contains("accepted without a kept verification"));
            Assert.Contains(notes, n => n.Contains("0.1.1-") && n.Contains("(Previous)") && n.Contains("no verification"));
            Verify(root, "0.1.2", 'a');
            Assert.Equal([Final(a)], Named(payload));
            Verify(root, "0.1.1", 'b');
            Assert.Equal([Final(a), Final(b)], Named(Path.GetDirectoryName(b)!));
            Point(root, Target("0.1.2", 'a'), null);
            Assert.Equal([Final(a)], Named(payload));

            // A kept verification binds this target and this app, or Current is refused. With nothing else named, current\
            // is NOT trusted either (Fable's design call on #8485): for a mismatched kept file SlotEntry.Current ->
            // SlotPointer.Read -> Restore -> Launch finds Recall null and takes a full Pin, which rewrites the kept file and
            // starts the slot; it reaches LegacyFallback (current\) only if that Pin and a Repair both fail, which a host
            // cannot tell beforehand. So it stays refused, said in one line, until the launcher has verified the slot again.
            foreach (var (target, entry, length) in new (string?, string, long)[]
            {
                (Target("0.1.1", 'b'), CallerGuard.AppExecutable, 3),       // another slot's
                (Target("0.1.2", 'a').Replace("\"m\"", "\"n\""), CallerGuard.AppExecutable, 3), // another build of it
                (null, "Other.exe", 3),                                     // without the app
                (null, CallerGuard.AppExecutable, 4),                       // the app at another length
            })
            {
                Verify(root, "0.1.2", 'a', target, entry, length);
                notes.Clear();
                Assert.Empty(Named(payload, notes));
                Assert.Single(notes);
                Assert.Contains("(Current)", notes[0]);
                Assert.Contains("verifies it again in full", notes[0]);
                Assert.Contains("no app is trusted", notes[0]); // the phrase the update lab (#8528) counts as a refusal
                Assert.DoesNotContain("falls back to", notes[0]);
            }
            var t = Target("0.1.2", 'a');
            foreach (var damaged in new[]
            {
                "", "{}", "{not json", $$"""{"Target":{{t}},"PackageLength":10,"Files":[],"Required":[],"Extra":1}""",
                // What SlotPointer.Recall rejects is a Mismatch too (#8485 Copilot): it reads null and the launcher pins again.
                $$"""{"Target":{{t}},"PackageLength":0,"Files":[{"Name":"AgentBridge.exe","Length":3,"Sha256":"{{Hex('C')}}"}],"Required":[]}""",
                $$"""{"Target":{{t}},"PackageLength":10,"Files":[{"Name":"AgentBridge.exe","Length":3,"Sha256":"{{Hex('c')}}"}],"Required":[]}""",
                $$"""{"Target":{{t}},"PackageLength":10,"Files":[{"Name":"AgentBridge.exe","Length":3}],"Required":[]}""",
                $$"""{"Target":{{t}},"PackageLength":10,"Files":[{"Name":"AgentBridge.exe","Length":3,"Sha256":"{{Hex('C')}}"},{"Name":"agentbridge.EXE","Length":3,"Sha256":"{{Hex('C')}}"}],"Required":[]}""",
                $$"""{"Target":{{t}},"PackageLength":10,"Files":[{"Name":"AgentBridge.exe","Length":3,"Sha256":"{{Hex('C')}}"}],"Required":["../x"]}""",
                $$"""{"Target":{{t}},"PackageLength":10,"Files":[{"Name":"AgentBridge.exe","Length":3,"Sha256":"{{Hex('C')}}"}]}""",
                $$"""{"Target":{{t}},"PackageLength":10,"Files":[{"Name":"AgentBridge.exe","Length":3,"Sha256":"{{Hex('C')}}"},{"Name":"\uD800","Length":3,"Sha256":"{{Hex('C')}}"}],"Required":[]}""",
            })
            {
                File.WriteAllText(Path.Combine(root, "slots", $"0.1.2-{Hex('a')}.verified.json"), damaged);
                Assert.Empty(Named(payload));
            }
            // A byte order mark, which Recall's stream read skips, is no damage.
            File.WriteAllText(Path.Combine(root, "slots", $"0.1.2-{Hex('a')}.verified.json"),
                $$"""{"Target":{{t}},"PackageLength":10,"Files":[{"Name":"AgentBridge.exe","Length":3,"Sha256":"{{Hex('C')}}"}],"Required":[]}""",
                new System.Text.UTF8Encoding(true));
            Assert.Equal([Final(a)], Named(payload));
            Verify(root, "0.1.2", 'a', entry: "Other.exe");
            // A verified Previous is still trusted beside a mismatched Current: the launcher starts it if the Pin fails.
            Point(root, Target("0.1.2", 'a'), Target("0.1.1", 'b'));
            Assert.Equal([Final(b)], Named(payload));
            Point(root, Target("0.1.2", 'a'), null);
            Verify(root, "0.1.2", 'a');
            Assert.Equal([Final(a)], Named(payload));

            // A directory where the kept verification goes is not an absent one: Current is refused, not accepted unverified.
            var kept = Path.Combine(root, "slots", $"0.1.2-{Hex('a')}.verified.json");
            File.Delete(kept);
            Directory.CreateDirectory(kept);
            notes.Clear();
            Assert.Empty(Named(payload, notes));
            Assert.Single(notes, n => n.Contains("verifies it again in full") && n.Contains("no app is trusted"));
            Directory.Delete(kept);
            // Nor is a linked one (#8485 Copilot): Recall's NoLinks reads null for it, so it is a Mismatch, not current\.
            var elsewhere = Directory.CreateTempSubdirectory("ab-slot-link-").FullName;
            try
            {
                Junction(kept, elsewhere);
                notes.Clear();
                Assert.Empty(Named(payload, notes));
                Assert.Single(notes, n => n.Contains("verifies it again in full") && n.Contains("no app is trusted"));
                Directory.Delete(kept);
            }
            finally { Directory.Delete(elsewhere, true); }
            Verify(root, "0.1.2", 'a');

            // A kept verification that is there but cannot be opened is not a reason to trust current\ (#8485 Q12 P2): the
            // launcher's Recall reads null, so it verifies the slot again in full and starts it.
            using (new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                notes.Clear();
                Assert.Empty(Named(payload, notes));
                Assert.Single(notes, n => n.Contains("verifies it again in full") && n.Contains("no app is trusted"));
            }
            Assert.Equal([Final(a)], Named(payload));

            // Anything the launcher would not load is a damaged pointer: current\, as the launcher falls back to.
            var good = Target("0.1.2", 'a');
            foreach (var bad in new[]
            {
                good.Replace(@"slots\\0.1.2-", @"slots\\..\\0.1.2-"), good.Replace(@"slots\\0.1.2-", @"current\\0.1.2-"),
                good.Replace(",\"ManifestIdentity\":\"m\"", ""),
                good.Replace("packages/p.nupkg", "elsewhere/p.nupkg"), good.Replace("\"Package\"", "\"Extra\":1,\"Package\""),
            })
            {
                Point(root, good, bad);
                notes.Clear();
                Assert.Equal([Final(current)], Named(payload, notes));
                Assert.Single(notes, n => n.Contains("not one the launcher would load") && n.Contains("falls back"));
            }
            // A string LoadState cannot decode (a lone surrogate) is damage too, not a throw past the fallback.
            Point(root, good.Replace("\"m\"", "\"\\uD800\""), null);
            notes.Clear();
            Assert.Equal([Final(current)], Named(payload, notes));
            Assert.Single(notes, n => n.Contains("not one the launcher would load"));
            // A byte order mark, which LoadState's stream read skips, is not.
            File.WriteAllText(Path.Combine(root, "active-slot.json"), $$"""{"Current":{{good}},"Previous":null,"Generation":1}""", new System.Text.UTF8Encoding(true));
            Assert.Equal([Final(a)], Named(payload));
            // A folder not named for its version and digest, which the launcher loads (CheckReference does not tie them),
            // is refused alone (#8485 GPT P2): as Previous, Current is still trusted and current\ is not.
            var unbound = new[]
            {
                good.Replace($"0.1.2-{Hex('a')}", "0.1.2-ab"), good.Replace($"0.1.2-{Hex('a')}", $"0.1.3-{Hex('a')}"),
                good.Replace($"\"Hex\":\"{Hex('A')}\"", $"\"Hex\":\"{Hex('B')}\""),
            };
            foreach (var bad in unbound)
            {
                Assert.Contains("\"Hex\"", bad);
                Assert.NotEqual(good, bad);
                Point(root, good, bad);
                notes.Clear();
                Assert.Equal([Final(a)], Named(payload, notes));
                Assert.Single(notes);
                Assert.Contains("(Previous) is not named for its version and digest", notes[0]);
            }
            // As Current: nothing is trusted (the launcher would start it, not current\), unless a verified Previous is usable.
            foreach (var bad in unbound)
            {
                Point(root, bad, null);
                notes.Clear();
                Assert.Empty(Named(payload, notes));
                Assert.Single(notes);
                Assert.Contains("(Current) is not named for its version and digest", notes[0]);
                Assert.Contains("no app is trusted", notes[0]);
                Assert.DoesNotContain("falls back", notes[0]);
                Point(root, bad, Target("0.1.1", 'b'));
                Assert.Equal([Final(b)], Named(payload));
            }
            Point(root, good, null, generation: "0");
            Assert.Equal([Final(current)], Named(payload));
            File.WriteAllText(Path.Combine(root, "active-slot.json"), $$"""{"Current":{{good}},"Previous":null,"Generation":1,"Next":null}""");
            Assert.Equal([Final(current)], Named(payload));
            File.WriteAllText(Path.Combine(root, "active-slot.json"), $$"""{"Current":{{good}},"Previous":null,"Generation":1}""" + new string(' ', 8192));
            Assert.Equal([Final(current)], Named(payload));
            // A hand-truncated pointer (the update lab's case): current\, in one line saying the pointer could not be read.
            var whole = $$"""{"Current":{{good}},"Previous":null,"Generation":1}""";
            File.WriteAllText(Path.Combine(root, "active-slot.json"), whole[..(whole.Length / 2)]);
            notes.Clear();
            Assert.Equal([Final(current)], Named(payload, notes));
            Assert.Single(notes);
            Assert.Contains("could not be read", notes[0]);
            Assert.Contains("falls back", notes[0]);
            // A pointer naming a folder that is not there names no usable folder.
            Point(root, Target("0.1.3", 'c'), null);
            Assert.Equal([Final(current)], Named(payload));

            // Without current\ either, nothing is trusted, and the line says so.
            File.Delete(current);
            notes.Clear();
            Assert.Empty(Named(payload, notes));
            Assert.Single(notes, n => n.Contains("names no usable folder") && n.Contains("no app is trusted"));
            File.WriteAllText(Path.Combine(root, "active-slot.json"), "{not json");
            Assert.Empty(Named(payload));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // SlotPreparation names a SHA1 release's folder for the package's SHA256, which the pointer does not carry, so the
    // name binds no digest: such a Current is trusted only once its kept verification matches (#8485 review).
    [Fact]
    public void A_sha1_current_is_trusted_only_once_verified_as_its_folder_name_binds_no_digest()
    {
        var root = Directory.CreateTempSubdirectory("ab-slot-sha1-").FullName;
        try
        {
            var current = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "current")).FullName, CallerGuard.AppExecutable);
            File.WriteAllText(current, "app");
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            var a = Install(root, "0.1.2", 'a');
            var payload = Path.GetDirectoryName(current)!;
            var sha1 = Target("0.1.2", 'a').Replace("\"SHA256\"", "\"SHA1\"").Replace($"\"Hex\":\"{Hex('A')}\"", $"\"Hex\":\"{new string('D', 40)}\"");
            Assert.Contains("\"SHA1\"", sha1);
            Point(root, sha1, null);
            var notes = new List<string>();
            Assert.Empty(Named(payload, notes));
            Assert.Single(notes);
            Assert.Contains("(Current)", notes[0]);
            Assert.Contains("no app is trusted", notes[0]);
            Assert.DoesNotContain("falls back to", notes[0]);
            Verify(root, "0.1.2", 'a', sha1);
            Assert.Equal([Final(a)], Named(payload));
        }
        finally { Directory.Delete(root, recursive: true); }
    }
    // #8415 Q2: a link above the installation's root (a redirected profile folder) names on as before, in the spelling the
    // caller's image is reported in; a link on one named folder refuses that folder alone.
    [Fact]
    public void The_named_entries_ignore_a_link_above_the_root_and_refuse_one_below_it()
    {
        var top = Directory.CreateTempSubdirectory("ab-slot-link-").FullName;
        var link = Path.Combine(top, "profile");
        var outside = Path.Combine(top, "outside");
        string? previousLink = null;
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(top, "real")).FullName;
            Junction(link, real);
            var root = Path.Combine(link, "AgentBridge");
            var current = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "current")).FullName, CallerGuard.AppExecutable);
            File.WriteAllText(current, "app");
            File.WriteAllText(Path.Combine(root, "Update.exe"), "");
            var slot = Install(root, "0.1.2", 'a');
            Verify(root, "0.1.2", 'a');
            var payload = Path.GetDirectoryName(current)!;
            // The host as installed (its folder spelled through the link) and the app as Windows reports its image.
            var guard = new CallerGuard(() => [], current, namedApps: () => SlotLayout.NamedEntries(payload, CallerGuard.AppExecutable));
            PeerProcess[] desktop = [P(4, @"C:\Windows\explorer.exe")];

            Assert.Equal(CallerKind.App, guard.Classify([P(10, Final(current), 5), .. desktop]).Kind);
            Point(root, Target("0.1.2", 'a'), Target("0.1.1", 'b'));
            Assert.Equal([Final(slot)], Named(payload));
            if (OperatingSystem.IsWindows()) { Assert.DoesNotContain(@"\profile\", Final(slot), StringComparison.OrdinalIgnoreCase); }
            Assert.Equal(CallerKind.App, guard.Classify([P(10, Final(slot), 5), .. desktop]).Kind);
            Assert.Equal(CallerKind.Other, guard.Classify([P(10, Final(current), 5), .. desktop]).Kind);

            // A named folder that is itself a link is refused, and only it: Current still names its app.
            var elsewhere = Directory.CreateDirectory(Path.Combine(outside, $"0.1.1-{Hex('b')}")).FullName;
            File.WriteAllText(Path.Combine(elsewhere, CallerGuard.AppExecutable), "app");
            Verify(root, "0.1.1", 'b');
            previousLink = Path.Combine(root, "slots", $"0.1.1-{Hex('b')}");
            Junction(previousLink, elsewhere);
            var notes = new List<string>();
            Assert.Equal([Final(slot)], Named(payload, notes));
            Assert.Contains(notes, n => n.Contains("(Previous)") && n.Contains("reparse points"));
            Assert.Equal(CallerKind.Other, guard.Classify([P(10, Final(Path.Combine(elsewhere, CallerGuard.AppExecutable)), 5), .. desktop]).Kind);
        }
        finally
        {
            foreach (var j in new[] { previousLink, link })
            { if (j is not null && Directory.Exists(j) && new DirectoryInfo(j).LinkTarget is not null) { Directory.Delete(j); } }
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
}
