using AgentBridge.App.Core;
using AgentBridge.Host.Core.Processes;
using Xunit;

public sealed class PackageProcessesTests
{
    static readonly string Root = Path.Combine(Path.GetTempPath(), "profile-refusal", "current");
    static PackageProcesses.Observed Process(int pid, string name, string? args = "serve --profile default") =>
        new(pid, name, Path.Combine(Root, name + ".exe"), args is null ? null : $"\"{Path.Combine(Root, name + ".exe")}\" {args}")
        { StartedAt = DateTimeOffset.UnixEpoch };

    [Theory]
    [InlineData("conhost")]
    [InlineData("cmd")]
    [InlineData("pwsh")]
    [InlineData("node")]
    [InlineData("copilot")]
    [InlineData("claude")]
    [InlineData("git")]
    public void Agent_processes_are_not_other_package_profiles_even_with_an_image_or_argument_inside_current(string name)
    {
        var agent = Process(700, name, "--profile work");
        var outside = Path.Combine(Path.GetTempPath(), "system", name + ".exe");

        Assert.Null(PackageProcesses.Others(Root, "default", 10, null, [agent]));
        Assert.Null(PackageProcesses.Others(Root, "default", 10, null,
            [agent with { Image = outside, CommandLine = $"\"{outside}\" --cwd \"{Path.Combine(Root, "work")}\" --profile work" }]));
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null,
            [agent, Process(701, "agent-bridge-host", "serve --profile work")]));
    }

    [Fact]
    public void Another_profiles_stable_root_launcher_beside_update_exe_still_refuses()
    {
        var install = Path.Combine(Path.GetTempPath(), "abp-" + Guid.NewGuid().ToString("N")[..8]);
        var current = Path.Combine(install, "current");
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(install, "Update.exe"), "");
        try
        {
            var image = Path.Combine(install, "agent-bridge-hostw.exe");
            PackageProcesses.Observed launcher = new(702, "agent-bridge-hostw", image, $"\"{image}\" serve --profile work") { StartedAt = DateTimeOffset.UnixEpoch };

            Assert.Contains("'work' launcher (pid 702)", PackageProcesses.Others(current, "default", 10, null, [launcher]), StringComparison.Ordinal);
            Assert.Null(PackageProcesses.Others(current, "work", 10, null, [launcher]));
            var elsewhere = Path.Combine(install, "tools", "agent-bridge-hostw.exe");
            Assert.Null(PackageProcesses.Others(current, "default", 10, null, [launcher with { Image = elsewhere }]));
        }
        finally { Directory.Delete(install, recursive: true); }
    }

    [Fact]
    public void Startup_files_wait_for_a_host_that_holds_state_or_its_launcher_but_not_for_a_client_or_an_app()
    {
        var install = Path.GetDirectoryName(Root)!;
        Assert.Null(PackageProcesses.StateHolder(install, [Process(1, "agent-bridge-host", "status"), Process(2, "AgentBridge", "--profile work")]));
        Assert.Contains("host (pid 3) runs from this installation", PackageProcesses.StateHolder(install, [Process(3, "agent-bridge-host")]), StringComparison.Ordinal);
        Assert.Contains("launcher (pid 4)", PackageProcesses.StateHolder(install, [Process(4, "agent-bridge-hostw")]), StringComparison.Ordinal);
        Assert.Contains("cannot be looked at", PackageProcesses.StateHolder(install, [new(5, "agent-bridge-host", null, null)]), StringComparison.Ordinal);
        var elsewhere = Path.Combine(Path.GetTempPath(), "another-install", "agent-bridge-host.exe");
        Assert.Null(PackageProcesses.StateHolder(install, [Process(6, "agent-bridge-host") with { Image = elsewhere }]));
    }

    [Fact]
    public void A_host_that_cannot_be_looked_at_joins_the_update_only_once_its_own_pipe_proves_it()
    {
        var hidden = new PackageProcesses.Observed(35080, "agent-bridge-host", null, null) { StartedAt = DateTimeOffset.UnixEpoch };
        var proven = new Dictionary<int, PackageProcesses.Participant> { [35080] = new(DateTimeOffset.UnixEpoch, "work") };

        Assert.Contains("cannot be looked at", PackageProcesses.Others(Root, "default", 10, null, [hidden]));
        Assert.Null(PackageProcesses.Others(Root, "default", 10, null, [hidden, Process(35079, "agent-bridge-hostw", "serve --profile work")], proven));
        // Another generation under the pid, an unreadable start, the participant's app or an unproved profile still refuse.
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [hidden with { StartedAt = DateTimeOffset.UnixEpoch.AddSeconds(1) }], proven));
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [hidden with { StartedAt = null }], proven));
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [Process(35081, "AgentBridge", "--profile work")], proven));
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [Process(35082, "agent-bridge-hostw", "serve --profile else")], proven));
    }

    [Fact]
    public void An_app_started_from_the_stable_root_entry_is_one_of_the_installations_apps()
    {
        var install = Path.Combine(Path.GetTempPath(), "abp-" + Guid.NewGuid().ToString("N")[..8]);
        var current = Path.Combine(install, "current");
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(install, "Update.exe"), "");
        try
        {
            var image = Path.Combine(install, "AgentBridge.exe");
            PackageProcesses.Observed app = new(703, "AgentBridge", image, $"\"{image}\" --profile work") { StartedAt = DateTimeOffset.UnixEpoch };

            Assert.Equal(["work"], PackageProcesses.Apps(current, 10, [app]));
        }
        finally { Directory.Delete(install, recursive: true); }
    }

    // #10773: the root entry that started the updating app stays running beside it; it is that app's launcher, not another app.
    [Fact]
    public void The_root_entry_that_launched_the_updating_app_is_not_another_app_but_any_other_still_is()
    {
        var install = Path.Combine(Path.GetTempPath(), "abp-" + Guid.NewGuid().ToString("N")[..8]);
        var current = Path.Combine(install, "current");
        Directory.CreateDirectory(current);
        File.WriteAllText(Path.Combine(install, "Update.exe"), "");
        try
        {
            var image = Path.Combine(install, "AgentBridge.exe");
            var started = DateTimeOffset.UnixEpoch.AddHours(1);
            PackageProcesses.Observed root = new(8688, "AgentBridge", image, $"\"{image}\" --background") { StartedAt = started };
            var own = Process(9392, "AgentBridge", "--background") with { Image = Path.Combine(current, "AgentBridge.exe") };

            Assert.Empty(PackageProcesses.Apps(current, 9392, [root, own], launcher: (8688, started)));
            // A second real app of the profile still refuses.
            Assert.Equal(["default"], PackageProcesses.Apps(current, 9392, [root, own, own with { Pid = 9500 }], launcher: (8688, started)));
            // A root entry that started another (older) app, or whose pid was since given to another process, still refuses.
            Assert.Equal(["default"], PackageProcesses.Apps(current, 9392, [root, own], launcher: (7000, started)));
            Assert.Equal(["default"], PackageProcesses.Apps(current, 9392, [root, own], launcher: (8688, started.AddSeconds(-5))));
            Assert.Equal(["default"], PackageProcesses.Apps(current, 9392, [root, own], launcher: null));
            // Only a stable root entry is a launcher: a payload app that started this one is another app.
            Assert.Equal(["default"], PackageProcesses.Apps(current, 9392, [root with { Image = Path.Combine(current, "AgentBridge.exe") }, own], launcher: (8688, started)));
        }
        finally { Directory.Delete(install, recursive: true); }
    }
    [Fact]
    public void The_installations_other_apps_are_read_by_profile_and_one_that_cannot_be_asked_is_null()
    {
        var outside = Path.Combine(Path.GetTempPath(), "elsewhere", "AgentBridge.exe");
        PackageProcesses.Observed[] running =
        [
            Process(10, "AgentBridge", "--profile mine"),
            Process(11, "AgentBridge", "--profile Work"),
            Process(12, "AgentBridge", "--profile work --demo"),
            Process(13, "AgentBridge", "--profile hidden") with { Image = null },
            Process(14, "AgentBridge", "--profile far") with { Image = outside },
            Process(15, "agent-bridge-host", "serve --profile work"),
        ];

        Assert.Equal(["Work", null, null], PackageProcesses.Apps(Root, 10, running));
    }
    [Fact]
    public void A_joined_profiles_app_joins_only_when_the_update_asks_apps_to_quit()
    {
        var proven = new Dictionary<int, PackageProcesses.Participant> { [35080] = new(DateTimeOffset.UnixEpoch, "work") };
        var app = Process(35081, "AgentBridge", "--profile work");

        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [app], proven));
        Assert.Null(PackageProcesses.Others(Root, "default", 10, null, [app], proven, appsJoin: true));
        // Not a joined profile's, nor a demo app, nor one that cannot be looked at.
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [Process(35082, "AgentBridge", "--profile else")], proven, appsJoin: true));
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [Process(35083, "AgentBridge", "--profile work --demo")], proven, appsJoin: true));
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [app with { Image = null }], proven, appsJoin: true));
    }
    [Theory]
    [InlineData(true, "serve --profile work")]
    [InlineData(false, "serve --profile default")]
    [InlineData(true, null)]
    public void Order93_a_cached_host_pid_does_not_exempt_another_or_unreadable_process(bool readableImage, string? args)
    {
        var observed = Process(4242, "agent-bridge-host", args);
        if (!readableImage) { observed = observed with { Image = null }; }

        var why = PackageProcesses.Others(Root, "default", 10, 4242, [observed]);

        Assert.NotNull(why);
        Assert.Contains("pid 4242", why, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--demo")]
    [InlineData("--demo --profile default")]
    [InlineData("--self-test result.json --profile default")]
    public void Order93_a_demo_app_is_a_distinct_blocking_profile_with_a_banner(string args)
    {
        var why = PackageProcesses.Others(Root, "default", 10, null, [Process(4242, "AgentBridge", args)]);

        Assert.NotNull(why);
        Assert.Contains("demo", AppUpdateViewModel.DidNotInstall(why, true), StringComparison.Ordinal);
        Assert.Contains("4242", AppUpdateViewModel.DidNotInstall(why, true), StringComparison.Ordinal);
    }

    [Fact]
    public void An_unreadable_creation_time_does_not_exempt_even_the_cached_host_pid()
    {
        var observed = Process(4242, "agent-bridge-host") with { StartedAt = null };

        Assert.Equal("bridge profile 'default' host (pid 4242) runs and cannot be looked at",
            PackageProcesses.Others(Root, "default", 10, 4242, [observed]));
    }

    [Fact]
    public void A_demo_is_distinct_even_when_the_updating_real_profile_is_named_demo()
    {
        Assert.NotNull(PackageProcesses.Others(Root, "demo", 10, null, [Process(4242, "AgentBridge", "--demo --profile demo")]));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(20)]
    public void The_default_host_and_its_launcher_are_one_profile_even_without_a_connected_host_pid(int? ownHost)
    {
        Assert.Null(PackageProcesses.Others(Root, "default", 10, ownHost,
            [Process(10, "AgentBridge", "--profile default"), Process(20, "agent-bridge-host"), Process(30, "agent-bridge-hostw")]));
    }

    [Theory]
    [InlineData("serve")]
    [InlineData("serve --profile DEFAULT")]
    public void A_same_profile_host_with_implicit_or_case_insensitive_profile_does_not_block(string args)
    {
        Assert.Null(PackageProcesses.Others(Root, "default", 10, null, [Process(20, "agent-bridge-host", args)]));
    }

    [Theory]
    [InlineData("default")]
    [InlineData("work")]
    public void The_native_stdio_mcp_client_is_not_a_serving_profile(string updating)
    {
        var mcp = Process(20, "agent-bridge-host", "mcp");
        Assert.Null(PackageProcesses.Others(Root, updating, 10, null, [mcp]));
        Assert.Equal("bridge profile 'other' host (pid 30) runs from this installation",
            PackageProcesses.Others(Root, updating, 10, null, [mcp, Process(30, "agent-bridge-host", "serve --profile other")]));
    }

    [Theory]
    [InlineData("agent-bridge-host", "mcp", false, true)]
    [InlineData("agent-bridge-host", "mcp", true, false)]
    [InlineData("agent-bridge-host", "keeper --profile work", false, true)]
    [InlineData("agent-bridge-host", "keeper --profile work", true, false)]
    [InlineData("agent-bridge-host", "migrate", true, true)]
    [InlineData("agent-bridge-host", "rollback", true, true)]
    [InlineData("agent-bridge-host", "migration status", true, true)]
    [InlineData("agent-bridge-host", "--session-console pipe", true, true)]
    [InlineData("agent-bridge-host", "--probe-custodian lease.json 1000 codex", true, true)]
    [InlineData("agent-bridge-host", "hooks install --agent codex", true, true)]
    [InlineData("agent-bridge-host", "hooks remove --agent claude", true, true)]
    [InlineData("agent-bridge-host", "hooks cleanup", true, true)]
    [InlineData("agent-bridge-host", "sign-in --relay https://relay.example", true, true)]
    [InlineData("agent-bridge-host", "config set messageDelivery.mailbox off", true, true)]
    [InlineData("agent-bridge-host", "workspace add \"C:\\Agent Data\"", true, true)]
    [InlineData("agent-bridge-host", "peers pin 0123456789abcdef", true, true)]
    [InlineData("agent-bridge-host", "roster-pin accept", true, true)]
    [InlineData("agent-bridge-host", "host-sign init", true, true)]
    [InlineData("agent-bridge-host", "grants issue --session-id 0123456789abcdef", true, true)]
    [InlineData("agent-bridge-host", "shadow run", true, true)]
    [InlineData("agent-bridge-host", "setup-unattended", true, true)]
    [InlineData("agent-bridge-host", "disable-unattended", true, true)]
    [InlineData("agent-bridge-host", "audit archive", true, true)]
    [InlineData("agent-bridge-host", "whoami --profile work", true, true)]
    [InlineData("agent-bridge-host", "agents lite kill", true, true)]
    [InlineData("agent-bridge-host", "agents adopt 0123456789abcdef", true, true)]
    [InlineData("agent-bridge-host", "audit \"archive\"", true, true)]
    [InlineData("agent-bridge-host", "send --session-id 0123456789abcdef --text-file m.txt", false, true)]
    [InlineData("agent-bridge-host", "\"mcp\"", true, true)]
    [InlineData("agent-bridge-host", "\"send\" --text-file m.txt", true, true)]
    [InlineData("agent-bridge-host", "se\"nd\" --text-file m.txt", true, true)]
    [InlineData("agent-bridge-host", "Send --text-file m.txt", true, true)]
    [InlineData("agent-bridge-host", "", true, true)]
    [InlineData("agent-bridge-host", null, true, true)]
    [InlineData("agent-bridge-hostw", "mcp", true, true)]
    public void An_unreadable_or_noncanonical_mcp_process_still_blocks(string name, string? args, bool image, bool started)
    {
        var observed = Process(20, name, args);
        observed = observed with { Image = image ? observed.Image : null, StartedAt = started ? observed.StartedAt : null };
        Assert.NotNull(PackageProcesses.Others(Root, "default", 10, null, [observed]));
    }

    // Seen Dec 13 to 15: a busy machine always runs one of these, and each refused the update as an unknown host.
    [Theory]
    [InlineData("send --session-id 0123456789abcdef --text-file m.txt")]
    [InlineData("inbox read --session-id 0123456789abcdef --through m7")]
    [InlineData("fleet list")]
    [InlineData("fleet end 0123456789abcdef")]
    [InlineData("mcp --profile work")]
    // Dec 16: a quoted path or text after the verb, or any other verb, made the run an unknown host.
    [InlineData("send --session-id 0123456789abcdef --text-file \"C:\\Agent Data\\m.txt\"")]
    [InlineData("send --session-id 0123456789abcdef --text \"hello there\"")]
    [InlineData("inbox read --session-id 0123456789abcdef --profile \"work\"")]
    [InlineData("inbox purge --session-id 0123456789abcdef")]
    [InlineData("fleet launch --role coder --prompt-file \"C:\\Agent Data\\p.md\"")]
    [InlineData("fleet options set x")]
    [InlineData("status")]
    [InlineData("watch --json")]
    [InlineData("audit")]
    [InlineData("audit gate --since 2026-12-16T00:00:00Z")]
    [InlineData("devbox status")]
    public void A_cli_client_run_is_not_a_serving_profile(string args)
    {
        Assert.Null(PackageProcesses.Others(Root, "default", 10, null, [Process(20, "agent-bridge-host", args)]));
        Assert.Empty(HostManager.HostsFromApp(Root, [new(20, Path.Combine(Root, "agent-bridge-host.exe"), $"\"agent-bridge-host.exe\" {args}", DateTimeOffset.UnixEpoch)]));
    }

    // A keeper goes with its host's update stop (inbox-contract §7.6), and the install waits for it to exit; it is not another profile's host.
    [Theory]
    [InlineData("keeper --profile work")]
    [InlineData("keeper --profile work --directory \"C:\\a b\" --resume 0123")]
    public void A_keeper_is_not_a_serving_profile_but_is_waited_for(string args)
    {
        NativeHostProcesses.Observed keeper = new(20, Path.Combine(Root, "agent-bridge-host.exe"), $"\"agent-bridge-host.exe\" {args}", DateTimeOffset.UnixEpoch);
        Assert.Null(PackageProcesses.Others(Root, "default", 10, null, [Process(20, "agent-bridge-host", args)]));
        Assert.Empty(HostManager.HostsFromApp(Root, [keeper]));
        Assert.Equal([20], NativeHostProcesses.Keepers(Root, [keeper, keeper with { Pid = 21, Image = Path.Combine(Root + "-other", "agent-bridge-host.exe") },
            keeper with { Pid = 22, CommandLine = "\"agent-bridge-host.exe\" serve --profile keeper" }]).Select(p => p.Pid));
    }

    // Velopack's apply ends every process under the root (#10398), so the install waits for keepers in current\ and sibling slots alike.
    [Fact]
    public void A_keeper_running_from_current_or_a_sibling_slot_blocks_an_install_from_a_slot()
    {
        var root = Path.Combine(Path.GetTempPath(), "abp-keepers-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(Path.Combine(root, "slots", "a"));
        File.WriteAllText(Path.Combine(root, "Update.exe"), "");
        try
        {
            NativeHostProcesses.Observed Keeper(int pid, params string[] folder) =>
                new(pid, Path.Combine([root, .. folder, "agent-bridge-host.exe"]), "\"agent-bridge-host.exe\" keeper --profile work", DateTimeOffset.UnixEpoch);
            Assert.Equal([1, 2, 3], HostManager.KeepersUnderRoot(Path.Combine(root, "slots", "a"),
                [Keeper(1, "slots", "a"), Keeper(2, "slots", "b"), Keeper(3, "current"), Keeper(4) with { Image = Path.Combine(root + "-other", "current", "agent-bridge-host.exe") }]));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void An_installation_root_that_cannot_be_read_refuses_the_install_rather_than_counting_no_keepers()
    {
        var busy = Assert.Throws<HostBusyException>(() => HostManager.KeepersUnderRoot(Root, [], _ => throw new UnauthorizedAccessException("denied")));
        Assert.Contains("nothing was installed", busy.Message);
    }

    [Fact]
    public void Only_cli_clients_that_end_on_their_own_are_waited_for()
    {
        NativeHostProcesses.Observed Run(int pid, string args, string? folder = null) =>
            new(pid, Path.Combine(folder ?? Root, "agent-bridge-host.exe"), $"\"agent-bridge-host.exe\" {args}", DateTimeOffset.UnixEpoch);
        Assert.Equal([1, 2], PackageProcesses.Clients(Root, 9, [Run(1, "send --session-id 0123456789abcdef --text-file \"C:\\Agent Data\\m.txt\""), Run(2, "fleet launch"),
            Run(3, "mcp"), Run(4, "mcp --profile work"), Run(5, "keeper --profile work"), Run(6, "serve"), Run(7, "fleet list", Root + "-other"),
            Run(9, "fleet list"), Run(8, "send") with { StartedAt = null }]));
    }

    [Fact]
    public void Stale_profile_markers_without_running_processes_do_not_block()
    {
        var root = Path.Combine(Path.GetTempPath(), "profile-refusal-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(root, "profiles", "work");
        Directory.CreateDirectory(profile);
        try
        {
            File.WriteAllText(Path.Combine(profile, "host.lock"), "4242");
            File.WriteAllText(Path.Combine(profile, "launcher.pid"), "4242 1");

            Assert.Null(PackageProcesses.Others(Path.Combine(root, "current"), "default", 10, null, []));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("agent-bridge-host", "serve --profile work", "host")]
    [InlineData("agent-bridge-hostw", "serve --profile work", "launcher")]
    [InlineData("AgentBridge", "--background --profile work", "app")]
    public void A_second_profile_refuses_with_its_name_and_pid(string name, string args, string kind)
    {
        var why = PackageProcesses.Others(Root, "default", 10, 20, [Process(4242, name, args)]);

        Assert.NotNull(why);
        Assert.Equal($"bridge profile 'work' {kind} (pid 4242) runs from this installation", why);
        Assert.Equal($"The update didn't install because {why}. {AppUpdateViewModel.SlotInstallsHint}", AppUpdateViewModel.DidNotInstall(why, true));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("serve --profile")]
    [InlineData("serve --profile ../work")]
    [InlineData("serve --profile default --profile work")]
    [InlineData("serve --profile=work")]
    public void An_unreadable_or_ambiguous_profile_is_not_assumed_to_be_default(string? args)
    {
        var why = PackageProcesses.Others(Root, "default", 10, null, [Process(4242, "agent-bridge-host", args)]);

        Assert.Equal("bridge profile unknown host (pid 4242) runs from this installation", why);
    }

    // Windows reads `"C:\Agent Data\\"` as one argument ending in a backslash and `"--pro""file"`
    // as `--pro"file`, and splits only on spaces and tabs; CommandLine.Split reads each of them
    // differently, so a near miss must not pass another profile as ours.
    [Theory]
    [InlineData("agent-bridge-host", "serve --copilot-home \"C:\\Agent Data\\\\\" --profile work", "default", "host")]
    [InlineData("agent-bridge-hostw", "serve --copilot-home \"C:\\Agent Data\\\\\" --profile work", "default", "launcher")]
    [InlineData("AgentBridge", "--background --log \"C:\\Agent Data\\\\\" --profile work", "default", "app")]
    [InlineData("agent-bridge-host", "serve \"--pro\"\"file\" work", "work", "host")]
    [InlineData("agent-bridge-host", "serve x\u00A0--profile\u00A0work", "work", "host")]
    public void A_command_line_windows_reads_differently_cannot_pass_another_profile_as_ours(string name, string args, string updating, string kind)
    {
        var why = PackageProcesses.Others(Root, updating, 10, null, [Process(4242, name, args)]);

        Assert.Equal($"bridge profile unknown {kind} (pid 4242) runs from this installation", why);
    }

    [Fact]
    public void Our_own_host_with_an_unquoted_program_and_tabs_still_does_not_block()
    {
        var observed = Process(20, "agent-bridge-host") with { CommandLine = "agent-bridge-host.exe serve\t--profile  default" };

        Assert.Null(PackageProcesses.Others(Root, "default", 10, null, [observed]));
    }

    [Fact]
    public void An_unreadable_image_still_refuses_even_when_the_arguments_name_our_profile()
    {
        var observed = Process(4242, "agent-bridge-host") with { Image = null };
        var why = PackageProcesses.Others(Root, "default", 10, null, [observed]);

        Assert.NotNull(why);
        Assert.Equal("bridge profile 'default' host (pid 4242) runs and cannot be looked at", why);
        Assert.Equal($"The update didn't install because {why}.", AppUpdateViewModel.DidNotInstall(why, true));
    }

    [Fact]
    public void A_similarly_named_installation_beside_this_one_is_not_inside_it()
    {
        var observed = Process(4242, "agent-bridge-host", "serve --profile work")
            with { Image = Path.Combine(Root + "-other", "agent-bridge-host.exe") };

        Assert.Null(PackageProcesses.Others(Root, "default", 10, null, [observed]));
    }

    // #9013: an elevated process of the same user opens only for query-limited information, which is enough to say what it is.
    [Fact]
    [Trait("Category", "Process")]
    public void A_process_open_only_for_query_limited_information_is_still_identified()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var child = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.SystemDirectory, "ping.exe"), "-n 60 127.0.0.1")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
        try
        {
            // #9205: MainModule is null until ping's loader has run; its first line says it has.
            child.StandardOutput.ReadLine();
            var image = Path.Combine(Environment.SystemDirectory, "ping.exe");
            var started = new DateTimeOffset(child.StartTime.ToUniversalTime(), TimeSpan.Zero);
            QueryLimitedOnly(child.SafeHandle);
            using var seen = System.Diagnostics.Process.GetProcessById(child.Id);

            var observed = PackageProcesses.Observe(seen, "agent-bridge-host");

            Assert.NotNull(observed);
            Assert.Equal(image, observed.Image, ignoreCase: true);
            Assert.Equal(started, observed.StartedAt);
            Assert.Contains("127.0.0.1", observed.CommandLine, StringComparison.Ordinal);
        }
        finally { child.Kill(); }
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    // Leaves the process's DACL granting this user only PROCESS_QUERY_LIMITED_INFORMATION and SYNCHRONIZE.
    static void QueryLimitedOnly(Microsoft.Win32.SafeHandles.SafeProcessHandle process)
    {
        var acl = new System.Security.AccessControl.RawAcl(System.Security.AccessControl.RawAcl.AclRevision, 1);
        acl.InsertAce(0, new System.Security.AccessControl.CommonAce(System.Security.AccessControl.AceFlags.None,
            System.Security.AccessControl.AceQualifier.AccessAllowed, 0x1000 | 0x100000,
            System.Security.Principal.WindowsIdentity.GetCurrent().User!, false, null));
        var dacl = new byte[acl.BinaryLength];
        acl.GetBinaryForm(dacl, 0);
        Assert.Equal(0u, SetSecurityInfo(process, 6, 4, IntPtr.Zero, IntPtr.Zero, dacl, IntPtr.Zero));
    }

    [System.Runtime.InteropServices.DllImport("advapi32.dll")]
    static extern uint SetSecurityInfo(Microsoft.Win32.SafeHandles.SafeProcessHandle handle, int objectType, int securityInfo,
        IntPtr owner, IntPtr group, byte[] dacl, IntPtr sacl);
}