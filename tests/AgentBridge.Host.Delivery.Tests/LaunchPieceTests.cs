using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery.Launch;
using CopilotAuth = AgentBridge.Host.Delivery.CopilotAuth;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The pieces a launch is made of, each against the real thing where it is cheap: the command
// lines agent-ha-bridge builds, Windows' own parsing of them (through cmd.exe for a batch
// shim, as an npm install of Copilot or Codex is), git worktrees in throwaway repositories,
// and the stores resumable sessions are read from. No agent is ever started: the program
// launched is the tests' own console echo.
public sealed class LaunchPieceTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("ablaunch-").FullName;

    public void Dispose()
    {
        // git marks some of its files read-only.
        foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) { File.SetAttributes(f, FileAttributes.Normal); }
        try { Directory.Delete(root, true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    static Launcher L(string id) => Launchers.Find(id)!;

    // ---- command lines, exactly as agent-ha-bridge's Get-BridgeNewSessionArguments ----

    [Fact]
    public void A_new_copilot_session_is_named_up_front_and_its_prompt_goes_last()
    {
        Assert.Equal(["--session-id", "S", "--banner", "--model", "gpt-6.1-sol", "--reasoning-effort", "high", "--context", "long_context", "--allow-all", "--x", "-i", "Fix it"],
            Launchers.Arguments(L("copilot"), "S", resume: false, "gpt-6.1-sol", "high", "long_context", allowAll: true, ["--x", " "], "", "Fix it"));
        // Resuming is the same --session-id, and nothing is passed for what was left to the agent.
        Assert.Equal(["--session-id", "S", "--banner"], Launchers.Arguments(L("copilot"), "S", resume: true, "", "", "", false, [], "", ""));
    }

    [Fact]
    public void Agency_starts_copilot_with_its_profile_only_and_passes_copilots_options_on()
    {
        Assert.Equal(["copilot", "--profile-only", "home", "--session-id", "S", "--banner", "-i", "go"],
            Launchers.Arguments(L("agency"), "S", false, "", "", "", false, [], "home", "go"));
        Assert.Equal(["copilot", "--session-id", "S", "--banner"], Launchers.Arguments(L("agency"), "S", false, "", "", "", false, [], "", ""));
    }

    // Chief/owner, Dec 13: a fleet launch's name is the new session's title (Copilot's --name writes workspace.yaml name and user_named),
    // so the card shows it instead of an auto title; a resume keeps the title it has, and Claude and Codex take none.
    [Theory]
    [InlineData("copilot", false, true)]
    [InlineData("agency", false, true)]
    [InlineData("copilot", true, false)]
    [InlineData("claude", false, false)]
    [InlineData("codex", false, false)]
    public void A_new_copilot_session_takes_the_launch_name_as_its_title(string agent, bool resume, bool named)
    {
        foreach (var name in new[] { "SG Builder 266", "-Builder" })
        {
            var args = Launchers.Arguments(L(agent), "S", resume, "", "", "", false, [], "", "go", name: name).ToList();
            // One token: a name starting with "-" is never read as an option.
            Assert.Equal(named, args.Contains("--name=" + name));
            Assert.DoesNotContain(args, a => a == "--name" || a == name);
            if (named) { Assert.True(args.IndexOf("--name=" + name) < args.IndexOf("-i")); }
        }
        Assert.DoesNotContain(Launchers.Arguments(L(agent), "S", resume, "", "", "", false, [], "", "go"), a => a.StartsWith("--name", StringComparison.Ordinal));
    }

    [Fact]
    public void Claude_resumes_with_its_own_flag_and_takes_the_prompt_after_a_double_dash()
    {
        Assert.Equal(["--session-id", "S", "--model", "opus", "--effort", "max", "--autocompact", "1m", "--dangerously-skip-permissions", "--", "--not-a-flag"],
            Launchers.Arguments(L("claude"), "S", false, "opus", "max", "1m", true, [], "", "--not-a-flag"));
        Assert.Equal(["--resume", "S"], Launchers.Arguments(L("claude"), "S", true, "", "", "", false, [], "", ""));
        // #1008: a person's yes to Claude's Bypass Permissions warning, and only with Allow all.
        Assert.Equal(["--session-id", "S", "--dangerously-skip-permissions", "--settings", Launchers.SkipBypassWarning, "--", "go"],
            Launchers.Arguments(L("claude"), "S", false, "", "", "", true, [], "", "go", bypassAccepted: true));
        Assert.Equal(["--session-id", "S", "--", "go"], Launchers.Arguments(L("claude"), "S", false, "", "", "", false, [], "", "go", bypassAccepted: true));
    }

    [Fact]
    public void Codex_takes_effort_and_context_as_overrides_and_its_resume_id_after_the_extras()
    {
        Assert.Equal(["--no-daemon", "-c", "model_reasoning_summary=detailed", "-c", "model_reasoning_effort=high", "-c", "model_context_window=400000",
            "--model", "gpt-6-sol", "--ask-for-approval", "never", "--", "go"],
            Launchers.Arguments(L("codex"), "", false, "gpt-6-sol", "high", "400000", true, [], "", "go"));
        Assert.Equal(["--no-daemon", "-c", "model_reasoning_summary=detailed", "resume", "--x", "S", "--", "go"],
            Launchers.Arguments(L("codex"), "S", true, "", "", "", false, ["--x"], "", "go"));
    }

    // ---- what Windows makes of those lines ----

    static readonly string[] Nasty =
    [
        "--banner", "-i",
        "a & calc | x < y > z ^ caret %PATH% %% 100% !USERNAME! \"quoted\" 'single' (paren) trailing\\",
        @"C:\path with space\", "", "émoji 🚀 — “smart”", "%%cd:~,%", "\\\"", "plain",
    ];

    [WindowsFact]
    [Trait("Category", "Process")]
    public void An_executable_reads_back_exactly_the_arguments_it_was_given()
    {
        var line = WindowsCommandLine.For(Echo, ["--args", Out("exe.json"), .. Nasty], out var problem);
        Assert.Null(problem);
        Assert.Equal(Nasty, RunAndRead(line!.Value, "exe.json"));
    }

    [WindowsFact]
    [Trait("Category", "Process")]
    public void A_batch_shim_passes_every_argument_on_through_cmd_exe_without_running_or_expanding_any_of_it()
    {
        // As npm's shims are: the script hands %* to the real program.
        var shim = Path.Combine(root, "agent.cmd");
        File.WriteAllText(shim, $"@\"{Echo}\" --args \"{Out("bat.json")}\" %*\r\n");
        var canary = Path.Combine(root, "ran.txt");
        string[] args = [.. Nasty, $"x & echo pwned > \"{canary}\"", $"\" & echo pwned > \"{canary}\" & \""];
        var line = WindowsCommandLine.For(shim, args, out var problem);
        Assert.Null(problem);
        Assert.EndsWith("cmd.exe", line!.Value.Application);
        Assert.Equal(args, RunAndRead(line.Value, "bat.json"));
        Assert.False(File.Exists(canary));
    }

    [WindowsFact]
    [Trait("Category", "Process")]
    public async Task Agency_installed_as_a_batch_shim_still_lists_its_profiles_from_a_folder_cmd_exe_would_misread_unquoted()
    {
        // Program Files (x86): an unquoted ( or & is where cmd.exe goes wrong.
        var folder = Directory.CreateDirectory(Path.Combine(root, "Program Files (x86) & co")).FullName;
        var shim = Path.Combine(folder, "agency.cmd");
        File.WriteAllText(shim, $"@echo Profiles:\r\n@echo   home\r\n@echo   work\r\n@\"{Echo}\" --args \"{Out("agency.json")}\" %*\r\n");

        var ran = await new BatchFileRunner(new AgentBridge.Host.Core.Usage.CommandRunner()).RunAsync(shim, ["config", "profiles"], TimeSpan.FromSeconds(30));
        Assert.Equal((true, 0), (ran.Ran, ran.ExitCode));
        Assert.Equal(["config", "profiles"], Read("agency.json"));
        Assert.Equal(["home", "work"], await new AgencyCatalog(new BatchFileRunner(new AgentBridge.Host.Core.Usage.CommandRunner())).ProfilesAsync(shim));
    }

    [WindowsFact]
    [Trait("Category", "Process")]
    public Task A_version_probe_timeout_terminates_an_orphaned_grandchild_holding_its_output() => ProbeDescendant(false, false);

    [Fact]
    public async Task A_version_probe_whose_parent_exited_still_waits_for_output_until_the_fake_deadline()
    {
        var time = new FakeTimeProvider();
        var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = VersionCommandRunner.WaitForOutputAsync(Task.WhenAll(Task.CompletedTask, output.Task, errors.Task), TimeSpan.FromSeconds(10), time);
        errors.SetResult();
        time.Advance(TimeSpan.FromSeconds(10) - TimeSpan.FromTicks(1));
        Assert.False(pending.IsCompleted);

        time.Advance(TimeSpan.FromTicks(1));

        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
        output.SetResult();
    }

    [Fact]
    public async Task A_version_probe_finishes_once_both_output_pipes_close_without_advancing_the_clock()
    {
        var time = new FakeTimeProvider();
        var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var errors = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = VersionCommandRunner.WaitForOutputAsync(Task.WhenAll(Task.CompletedTask, output.Task, errors.Task), TimeSpan.FromSeconds(10), time);
        output.SetResult();
        Assert.False(pending.IsCompleted);

        errors.SetResult();

        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task Cancelling_a_version_probe_is_not_reported_as_a_timeout_even_when_its_fake_deadline_also_passes()
    {
        var time = new FakeTimeProvider();
        using var stop = new CancellationTokenSource();
        var output = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = VersionCommandRunner.WaitForOutputAsync(output.Task, TimeSpan.FromSeconds(10), time, stop.Token);

        stop.Cancel();
        time.Advance(TimeSpan.FromSeconds(10));

        var failure = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(stop.Token, failure.CancellationToken);
        output.SetResult();
    }

    [WindowsTheory]
    [InlineData(0), InlineData(1), InlineData(2)]
    public async Task Directory_aware_probes_use_the_requested_cwd_without_changing_the_host(int mode)
    {
        var cwd = Directory.CreateDirectory(Path.Combine(root, "probe cwd")).FullName;
        var before = Environment.CurrentDirectory;
        AgentBridge.Host.Core.Usage.ICommandRunner runner = new AgentBridge.Host.Core.Usage.CommandRunner();
        var program = Echo;
        if (mode > 0) { runner = new BatchFileRunner(runner); }
        if (mode == 2)
        {
            program = Path.Combine(root, "probe.cmd");
            File.WriteAllText(program, $"@\"{Echo}\" %*\r\n");
        }
        var result = await runner.RunAsync(program, ["--args", "relative.json", "fixture"], cwd, TimeSpan.FromSeconds(30));
        Assert.Equal((true, false, 0), (result.Ran, result.TimedOut, result.ExitCode));
        Assert.Equal(["fixture"], Assert.IsType<string[]>(JsonSerializer.Deserialize<string[]>(File.ReadAllText(Path.Combine(cwd, "relative.json")))));
        Assert.Equal(before, Environment.CurrentDirectory);
    }

    [WindowsFact]
    [Trait("Category", "Process")]
    public async Task A_probe_resolves_a_new_runtime_from_its_fresh_child_PATH_without_changing_the_host()
    {
        var runtime = Out("new-runtime-\u03bb");
        Directory.CreateDirectory(runtime);
        File.WriteAllText(Path.Combine(runtime, "fixture-runtime.cmd"), "@echo fixture version 1.2.3\r\n");
        var shim = Out("fresh-cli.cmd");
        File.WriteAllText(shim, "@echo off\r\ncall fixture-runtime.cmd\r\n");
        var inherited = Environment.GetEnvironmentVariable("PATH");
        IReadOnlyDictionary<string, string?> environment = new Dictionary<string, string?>();
        var runner = new VersionCommandRunner(() => environment);
        environment = new Dictionary<string, string?> { ["PATH"] = runtime };

        var result = await runner.RunAsync(shim, ["--help"], TimeSpan.FromSeconds(15));

        Assert.True(result.Ran);
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("fixture version 1.2.3", result.Output);
        Assert.Equal(inherited, Environment.GetEnvironmentVariable("PATH"));
    }

    [WindowsFact]
    [Trait("Category", "Process")]
    public Task Cancelling_a_version_probe_terminates_its_orphaned_grandchild_before_returning() => ProbeDescendant(false, true);

    [WindowsFact]
    [Trait("Category", "Process")]
    public Task A_successful_version_probe_also_terminates_descendants_that_closed_their_output() => ProbeDescendant(true, false);

    [WindowsFact]
    [Trait("Category", "Process")]
    public Task A_usage_command_cannot_inherit_a_probe_writer_from_another_launch() => SharedInheritanceWindow(false);

    [WindowsFact]
    [Trait("Category", "Process")]
    public Task A_batch_command_cannot_inherit_a_probe_writer_from_another_launch() => SharedInheritanceWindow(true);

    [WindowsFact]
    [Trait("Category", "Process")]
    public Task A_usage_probe_cannot_inherit_a_probe_writer_from_another_launch() => SharedInheritanceWindow(false, usageProbe: true);

    async Task SharedInheritanceWindow(bool batch, bool usageProbe = false)
    {
        var pidFile = Out("concurrent.pid");
        var shim = Out("concurrent.cmd");
        File.WriteAllText(shim, $"@\"{Echo}\" --probe-child \"{pidFile}\" close\r\n");
        // Every bound below only stops a real hang. What is tested is when the reader sees the end
        // of the pipe: at once, while the child still runs, unless the child holds a copy of the
        // writer, which it would until it ended. A two-second bound on that end failed on a
        // loaded Windows runner (#553).
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        using var entered = new ManualResetEventSlim();
        using var window = AgentBridge.Host.Core.Processes.ProcessLaunch.HoldInheritableHandles();
        using var pipe = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var reader = new StreamReader(pipe);
        AgentBridge.Host.Core.Usage.ICommandRunner runner = batch
            ? new BatchFileRunner(new AgentBridge.Host.Core.Usage.CommandRunner())
            : new AgentBridge.Host.Core.Usage.CommandRunner();
        AgentBridge.Host.Core.Usage.IProbeProcess? probe = null;
        var pending = usageProbe
            ? Task.Run(() =>
            {
                entered.Set();
                probe = new ProbeLauncher().Start(new AgentBridge.Host.Core.Usage.ProbeCommand(Echo, ["--probe-child", pidFile, "close"], Path.GetDirectoryName(pidFile)!,
                    new Dictionary<string, string?>()));
            })
            : Task.Run(() =>
            {
                entered.Set();
                return runner.RunAsync(batch ? shim : Echo, batch ? [] : ["--probe-child", pidFile, "close"], TimeSpan.FromMinutes(2), stop.Token);
            });
        Process? child = null;
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(30)));
            // Give the competing launch a chance to inherit the writer if it ignores the gate.
            var beforeRelease = DateTime.UtcNow.AddMilliseconds(500);
            while (!File.Exists(pidFile) && DateTime.UtcNow < beforeRelease) { Thread.Sleep(10); }
            pipe.DisposeLocalCopyOfClientHandle();
            window.Dispose();
            child = await FixtureChild(pidFile, TimeSpan.FromSeconds(30));
            Assert.False(child.HasExited);
            Assert.Equal("", await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(30)));
            Assert.False(child.HasExited, "The pipe ended only when the competing launch's child did: it held the writer.");
        }
        finally
        {
            window.Dispose();
            stop.Cancel();
            try { await pending.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            probe?.Dispose();
            if (child is not null)
            {
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                child.Dispose();
            }
        }
    }

    // The fixture's child writes its pid to a file it then renames into place. Reading it the
    // moment it appears can still meet the rename's handle (or a scanner's) and fail as in use,
    // so it is read until it can be.
    static async Task<Process> FixtureChild(string pidFile, TimeSpan within)
    {
        var deadline = DateTime.UtcNow + within;
        while (true)
        {
            string problem;
            try { return Process.GetProcessById(int.Parse(File.ReadAllText(pidFile))); }
            catch (IOException e) { problem = e.Message; }
            Assert.True(DateTime.UtcNow < deadline, $"The fixture descendant did not start: {problem}");
            await Task.Delay(10);
        }
    }

    async Task ProbeDescendant(bool closeOutput, bool cancel)
    {
        var shim = Out("version.cmd");
        var intermediate = Out("intermediate.cmd");
        var pidFile = Out("probe.pid");
        var wrapperPid = Out("wrapper.pid");
        var intermediatePid = Out("intermediate.pid");
        var release = Out("release.txt");
        File.WriteAllText(intermediate, $"@\"{Echo}\" --parent-pid \"{intermediatePid}\"\r\n@start \"\" /b \"{Echo}\" --probe-child \"{pidFile}\" {(closeOutput ? "close" : "keep")}\r\n:wait\r\n@if not exist \"{release}\" goto wait\r\n");
        File.WriteAllText(shim, $"@echo off\r\n\"{Echo}\" --parent-pid \"{wrapperPid}\"\r\nstart \"\" /b cmd.exe /d /c \"\"{intermediate}\"\"\r\n:wait\r\nif not exist \"{release}\" goto wait\r\necho fixture 1.2.3\r\n");
        // Arm the probe's deadline on fake time, then expire it only after the descendant starts.
        // The real bounds only stop a hang; a loaded runner cannot consume the startup budget.
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var time = new FakeTimeProvider();
        var runner = new VersionCommandRunner(time: time);
        // Only the timeout variant is meant to reach the probe's timeout. The others end when
        // released, so a long one keeps a slow start from turning them into timeouts.
        var timedOut = !closeOutput && !cancel;
        var pending = runner.RunAsync(shim, ["--version"], timedOut ? TimeSpan.FromSeconds(10) : TimeSpan.FromMinutes(1), stop.Token);
        Process? child = null;
        try
        {
            child = await FixtureChild(pidFile, TimeSpan.FromSeconds(30));
            _ = child.SafeHandle;
            using var wrapper = await FixtureChild(wrapperPid, TimeSpan.FromSeconds(30));
            using var middle = await FixtureChild(intermediatePid, TimeSpan.FromSeconds(30));
            _ = wrapper.SafeHandle;
            _ = middle.SafeHandle;
            File.WriteAllText(release, "continue");
            await Task.WhenAll(wrapper.WaitForExitAsync(), middle.WaitForExitAsync()).WaitAsync(TimeSpan.FromMinutes(1));
            if (!closeOutput)
            {
                Assert.False(child.HasExited, "The orphan must still hold the output after both wrappers exit.");
                Assert.False(pending.IsCompleted, "An exited wrapper is not a completed probe while its orphan holds output.");
            }
            if (timedOut) { time.Advance(TimeSpan.FromSeconds(10)); }
            if (cancel) { stop.Cancel(); }
            AgentBridge.Host.Core.Usage.CommandResult? result = null;
            var failure = await Record.ExceptionAsync(async () => result = await pending.WaitAsync(TimeSpan.FromSeconds(60)));
            Assert.True(child.HasExited, "The version probe left its fixture descendant running.");
            if (cancel) { Assert.IsAssignableFrom<OperationCanceledException>(failure); }
            else
            {
                Assert.Null(failure);
                Assert.NotNull(result);
                Assert.Equal(!closeOutput, result.TimedOut);
                if (closeOutput) { Assert.Equal(0, result.ExitCode); Assert.Contains("1.2.3", result.Output); }
            }
        }
        finally
        {
            stop.Cancel();
            if (child is not null)
            {
                if (!child.HasExited) { child.Kill(); await child.WaitForExitAsync(); }
                child.Dispose();
            }
            try { await pending.WaitAsync(TimeSpan.FromSeconds(30)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    [WindowsFact]
    public async Task Codex_home_is_isolated_for_both_executables_and_batch_shims_without_changing_the_parent()
    {
        var inherited = Environment.GetEnvironmentVariable("CODEX_HOME");
        var home = Path.Combine(root, "selected-codex-home");
        var environment = new Dictionary<string, string> { ["CODEX_HOME"] = home };
        var runner = new BatchFileRunner(new AgentBridge.Host.Core.Usage.CommandRunner(environment), environment);
        var command = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        var native = await runner.RunAsync(command, ["/d", "/c", "set CODEX_HOME"], TimeSpan.FromSeconds(30));
        var shim = Path.Combine(root, "codex.cmd");
        File.WriteAllText(shim, "@set CODEX_HOME\r\n");
        var batch = await runner.RunAsync(shim, [], TimeSpan.FromSeconds(30));
        Assert.Equal(0, native.ExitCode);
        Assert.Equal(0, batch.ExitCode);
        Assert.Equal("CODEX_HOME=" + home, native.Output.Trim());
        Assert.Equal(native.Output.Trim(), batch.Output.Trim());
        Assert.Equal(inherited, Environment.GetEnvironmentVariable("CODEX_HOME"));
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_usage_probe_runs_in_its_folder_with_the_profiles_home_set_a_removed_variable_gone_and_nothing_on_its_input()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "usage probe")).FullName;
        string script;
        if (OperatingSystem.IsWindows())
        {
            // An npm shim, as claude.cmd is: run through cmd.exe.
            script = Path.Combine(root, "claude.cmd");
            File.WriteAllText(script, "@echo off\r\necho home=%CLAUDE_CONFIG_DIR%\r\necho gone=%AGENT_BRIDGE_PROBE_TEST%\r\necho cwd=%CD%\r\nset /p LINE=\r\necho stdin=[%LINE%]\r\nexit /b 3\r\n");
        }
        else
        {
            script = Path.Combine(root, "claude");
            File.WriteAllText(script, "#!/bin/sh\necho \"home=$CLAUDE_CONFIG_DIR\"\necho \"gone=$AGENT_BRIDGE_PROBE_TEST\"\necho \"cwd=$(pwd)\"\nread LINE\necho \"stdin=[$LINE]\"\nexit 3\n");
            File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        Environment.SetEnvironmentVariable("AGENT_BRIDGE_PROBE_TEST", "inherited");
        try
        {
            using var probe = new ProbeLauncher().Start(new AgentBridge.Host.Core.Usage.ProbeCommand(script, ["auth", "status"], folder,
                new Dictionary<string, string?> { ["CLAUDE_CONFIG_DIR"] = Path.Combine(root, "profile"), ["AGENT_BRIDGE_PROBE_TEST"] = null }))!;

            Assert.Equal(3, await probe.Exited.WaitAsync(TimeSpan.FromSeconds(30)));
            var lines = (await probe.Output).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Assert.Equal([$"home={Path.Combine(root, "profile")}", "gone=", $"cwd={folder}", "stdin=[]"], lines);
            Assert.Null(probe.Input);
        }
        finally { Environment.SetEnvironmentVariable("AGENT_BRIDGE_PROBE_TEST", null); }
    }

    [Fact]
    public void A_line_too_long_for_cmd_exe_is_refused_rather_than_cut()
    {
        Assert.Null(WindowsCommandLine.For(@"C:\npm\copilot.cmd", ["-i", new string('a', 9000)], out var problem));
        Assert.Contains("cmd.exe takes at most 8191", problem);
        Assert.NotNull(WindowsCommandLine.For(@"C:\bin\copilot.exe", ["-i", new string('a', 9000)], out _));
        Assert.Null(WindowsCommandLine.For(@"C:\bin\copilot.exe", ["-i", new string('a', 33000)], out problem));
        Assert.Contains("Windows takes at most", problem);
    }

    [Fact]
    public void A_launched_console_is_shown_normally_and_a_hidden_one_stays_hidden()
    {
        Assert.Equal(new ConsoleStartup.Shape(ConsoleStartup.UseShowWindow, ConsoleStartup.ShowNormal), ConsoleStartup.For(hidden: false));
        Assert.Equal(ConsoleStartup.Hide, ConsoleStartup.For(hidden: true).Show);
    }

    [Theory]
    [InlineData(@"C:\bin\copilot.exe", false)]
    [InlineData(@"C:\bin\copilot.exe", true)]
    [InlineData(@"C:\npm & tools\copilot.cmd", false)]
    [InlineData(@"C:\npm & tools\copilot.cmd", true)]
    public void Agent_consoles_use_a_dedicated_conhost_and_preserve_the_exact_client_command(string executable, bool hidden)
    {
        var spec = new StartSpec(executable, ["--session-id", "S", .. Nasty], root);
        var plan = ConsoleStartup.Command(spec, "fixture-pipe", hidden, out var problem);
        Assert.Null(problem);
        Assert.NotNull(plan);
        var system = Environment.GetFolderPath(Environment.SpecialFolder.System);
        Assert.Equal(Path.Combine(system, "conhost.exe"), plan.Console.Application);
        Assert.Equal(WindowsCommandLine.For(Path.Combine(system, "conhost.exe"),
            ["-ForceNoHandoff", "--", Path.Combine(AppContext.BaseDirectory, "agent-bridge-host.exe"), "--session-console", "fixture-pipe"], out _)!.Value.CommandLine,
            plan.Console.CommandLine);
        var client = WindowsCommandLine.For(spec.Executable, spec.Arguments, out _)!.Value;
        Assert.Equal((client.Application, client.CommandLine), (plan.Application, plan.CommandLine));
        Assert.Equal(hidden, plan.Hidden);
        Assert.Null(ConsoleStartup.Command(new(@"C:\npm\copilot.cmd", ["-i", new string('a', 9000)], root),
            "fixture-pipe", false, out problem));
        Assert.Contains("cmd.exe takes at most 8191", problem);
    }

    [Theory]
    [InlineData(0, 0, true)]
    [InlineData(25, 512, true)]
    [InlineData(101, 512, false)]
    [InlineData(-1, 0, false)]
    [InlineData(0, -1, false)]
    public void Session_caps_are_opt_in_and_invalid_caps_refuse_launching(int cpuPercent, int memoryMiB, bool valid)
    {
        var (config, problems) = LaunchConfig.Read(JsonSerializer.SerializeToElement(new { sessionCaps = new { cpuPercent, memoryMiB } }));
        Assert.Equal(valid, config.Enabled);
        if (!valid) { Assert.NotEmpty(problems); return; }
        Assert.Equal(new SessionJobCaps(cpuPercent, memoryMiB), config.SessionCaps);
        if (!OperatingSystem.IsWindows()) { return; }
        var limits = SessionJob.LimitsFor(config.SessionCaps);
        Assert.Equal(0x2000u | (memoryMiB > 0 ? 0x200u : 0u), limits.Basic.Flags);
        Assert.Equal((nuint)(memoryMiB * 1024L * 1024), limits.JobMemory);
    }

    [Theory]
    [InlineData(null, CopilotAuth.Auto, true)]
    [InlineData("pat", CopilotAuth.Pat, true)]
    [InlineData("cli", CopilotAuth.Cli, true)]
    [InlineData("danswett", CopilotAuth.Auto, false)]
    public void Launch_copilotAuth_is_auto_unless_set_and_an_unknown_value_turns_launching_off(string? auth, CopilotAuth read, bool enabled)
    {
        var (config, problems) = Config(auth is null ? "{}" : "{\"copilotAuth\":\"" + auth + "\"}");

        Assert.Equal(enabled, config.Enabled);
        if (enabled) { Assert.Equal(read, config.CopilotAuth); } else { Assert.Contains("launch.copilotAuth 'danswett' is not auto, pat or cli", problems.Single()); }
    }

    [WindowsFact]
    public void A_handed_off_session_keeps_its_job_until_the_last_descendant_exits()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var counts = new Queue<uint>([2, 1, 1, 0]);
        var pauses = 0;
        SessionConsole.WaitForSession(() => counts.Dequeue(), () => pauses++);
        Assert.Empty(counts);
        Assert.Equal(3, pauses);
    }

    [WindowsFact]
    public void A_session_long_bootstrap_never_locks_an_image_in_the_updatable_package()
    {
        var plan = ConsoleStartup.Command(new(@"C:\bin\copilot.exe", [], root),
            "fixture-pipe", true, out _, new SessionJobCaps())!;
        Assert.DoesNotContain(AppContext.BaseDirectory, plan.Console.CommandLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void The_console_runtime_is_a_complete_versioned_copy_that_survives_package_replacement()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
        var cache = Path.Combine(root, "cache");
        var manifest = """{"runtimeTarget":{"name":"fixture"},"targets":{"fixture":{"host/1":{"runtime":{"lib/agent.dll":{}},"native":{"runtimes/win-x64/native/hostfxr.dll":{},"createdump.exe":{}}}}}}""";
        foreach (var file in new[] { "agent-bridge-host.exe", "agent-bridge-host.dll", "agent-bridge-host.runtimeconfig.json", "agent.dll", "hostfxr.dll" })
        { File.WriteAllText(Path.Combine(source, file), file); }
        File.WriteAllText(Path.Combine(source, "agent-bridge-host.deps.json"), manifest);
        var image = SessionConsoleImage.Describe(source, cache);
        using var held = SessionConsoleImage.Prepare(image);
        using var again = SessionConsoleImage.Prepare(image);
        Assert.Throws<IOException>(() => SessionConsoleImage.Describe(source, Path.Combine(source, "nested")));
        File.WriteAllText(Path.Combine(source, "agent.dll"), "updated");
        var next = SessionConsoleImage.Describe(source, cache);
        Assert.NotEqual(image.Folder, next.Folder);
        File.Delete(Path.Combine(source, "hostfxr.dll"));
        Assert.IsType<FileNotFoundException>(Assert.Throws<SessionConsoleUnavailableException>(() => ConsoleStartup.Runtime(() => SessionConsoleImage.Prepare(next))).InnerException);
        Assert.False(Directory.Exists(next.Folder));
        foreach (var file in image.Files) { File.Delete(Path.Combine(source, file)); }
        Assert.Equal("agent.dll", File.ReadAllText(Path.Combine(image.Folder, "agent.dll")));
        Assert.Equal(manifest, File.ReadAllText(Path.Combine(image.Folder, "agent-bridge-host.deps.json")));
        Assert.Equal("hostfxr.dll", File.ReadAllText(Path.Combine(image.Folder, "hostfxr.dll")));
    }

    [Fact]
    public void A_damaged_cached_copy_is_copied_again_never_trusted_by_its_name()
    {
        var source = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
        File.WriteAllText(Path.Combine(source, "agent-bridge-host.deps.json"), """{"runtimeTarget":{"name":"fixture"},"targets":{"fixture":{"host/1":{"runtime":{"agent.dll":{}}}}}}""");
        foreach (var file in new[] { "agent-bridge-host.exe", "agent-bridge-host.dll", "agent-bridge-host.runtimeconfig.json", "agent.dll" })
        { File.WriteAllText(Path.Combine(source, file), file); }
        var image = SessionConsoleImage.Describe(source, Path.Combine(root, "cache"));
        using (SessionConsoleImage.Prepare(image)) { }
        File.WriteAllText(Path.Combine(image.Folder, "agent-bridge-host.exe"), "");
        File.Delete(Path.Combine(image.Folder, "agent.dll"));
        Assert.False(SessionConsoleImage.Intact(image));
        using (SessionConsoleImage.Prepare(image)) { }
        Assert.True(SessionConsoleImage.Intact(image));
        Assert.Equal("agent-bridge-host.exe", File.ReadAllText(image.Executable));
        Assert.Equal("agent.dll", File.ReadAllText(Path.Combine(image.Folder, "agent.dll")));
    }

    [Fact]
    public void A_same_length_altered_file_in_a_cached_copy_is_copied_again()
    {
        var runtime = new CachedConsoleRuntime(root);
        var image = runtime.Image.Get();
        using (SessionConsoleImage.Prepare(image)) { }
        var dll = Path.Combine(image.Folder, "obsolete.dll");
        File.WriteAllText(dll, "OBSOLETE.DLL");

        Assert.False(SessionConsoleImage.Intact(image));
        using (SessionConsoleImage.Prepare(image)) { }
        Assert.Equal("obsolete.dll", File.ReadAllText(dll));
        Assert.True(SessionConsoleImage.Intact(image));
    }

    [Fact]
    public void A_directory_in_place_of_a_cached_file_is_copied_again()
    {
        var runtime = new CachedConsoleRuntime(root);
        var image = runtime.Image.Get();
        using (SessionConsoleImage.Prepare(image)) { }
        var dll = Path.Combine(image.Folder, "obsolete.dll");
        File.Delete(dll);
        Directory.CreateDirectory(dll);

        Assert.False(SessionConsoleImage.Intact(image));
        using (SessionConsoleImage.Prepare(image)) { }
        Assert.Equal("obsolete.dll", File.ReadAllText(dll));
        Assert.True(SessionConsoleImage.Intact(image));
    }

    [WindowsFact]
    public void A_verified_copy_is_held_against_writes_until_the_package_changes()
    {
        var runtime = new CachedConsoleRuntime(root);
        using (runtime.Image.Prepare()) { }
        var dll = Path.Combine(runtime.Image.Get().Folder, "obsolete.dll");
        Assert.Throws<IOException>(() => File.WriteAllText(dll, "OBSOLETE.DLL"));
        Assert.Throws<IOException>(() => File.Delete(dll));
        using (runtime.Image.Prepare()) { }
        Assert.Equal("obsolete.dll", File.ReadAllText(dll));

        runtime.WriteManifest(includeObsolete: false);
        runtime.Image.Get();
        File.WriteAllText(dll, "OBSOLETE.DLL");
    }

    [Fact]
    public void Prepare_after_the_manifest_drops_an_obsolete_asset_and_the_old_cache_is_pruned_copies_the_new_list()
    {
        var runtime = new CachedConsoleRuntime(root);
        var old = runtime.Image.Get();
        using (runtime.Image.Prepare()) { }
        runtime.WriteManifest(includeObsolete: false);
        File.Delete(Path.Combine(runtime.Source, "obsolete.dll"));
        // Seeing the package change releases this process's holds on the old copy (#8717), so it can be pruned.
        runtime.Image.Get();
        Directory.Delete(old.Folder, recursive: true);

        using var prepared = runtime.Image.Prepare();

        var expected = SessionConsoleImage.Describe(runtime.Source, runtime.Cache);
        Assert.NotEqual(old.Folder, expected.Folder);
        Assert.Equal(expected.Executable, runtime.Image.Executable);
        Assert.True(File.Exists(expected.Executable));
        Assert.DoesNotContain("obsolete.dll", Directory.GetFiles(expected.Folder).Select(Path.GetFileName));
        Assert.Equal(2, runtime.Descriptions);
    }

    [Fact]
    public void A_required_asset_missing_after_a_manifest_change_throws_the_redescribe_failure()
    {
        var runtime = new CachedConsoleRuntime(root);
        using (runtime.Image.Prepare()) { }
        runtime.WriteManifest(includeObsolete: false);
        var missing = Path.Combine(runtime.Source, "agent-bridge-host.dll");
        File.Delete(missing);

        var failure = Assert.Throws<SessionConsoleUnavailableException>(() => ConsoleStartup.Runtime(runtime.Image.Prepare));

        Assert.Equal(missing, Assert.IsType<FileNotFoundException>(failure.InnerException).FileName);
        Assert.Equal(2, runtime.Descriptions);
    }

    [Fact]
    public void Restoring_the_missing_asset_lets_the_next_prepare_succeed_without_a_stamp_change()
    {
        var runtime = new CachedConsoleRuntime(root);
        using (runtime.Image.Prepare()) { }
        runtime.WriteManifest(includeObsolete: false);
        var missing = Path.Combine(runtime.Source, "agent-bridge-host.dll");
        File.Delete(missing);
        Assert.Throws<SessionConsoleUnavailableException>(() => ConsoleStartup.Runtime(runtime.Image.Prepare));

        File.WriteAllText(missing, "restored host");
        using var prepared = runtime.Image.Prepare();

        Assert.Equal(3, runtime.Descriptions);
        Assert.Equal("restored host", File.ReadAllText(Path.Combine(runtime.Image.Get().Folder, "agent-bridge-host.dll")));
    }

    [Fact]
    public void An_unchanged_stamp_describes_once()
    {
        var runtime = new CachedConsoleRuntime(root);
        using (runtime.Image.Prepare()) { }
        using (runtime.Image.Prepare()) { }
        using (runtime.Image.Prepare()) { }

        Assert.Equal(1, runtime.Descriptions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Either_package_stamp_refreshes_the_executable_and_snapshot(bool manifest)
    {
        var runtime = new CachedConsoleRuntime(root);
        var old = runtime.Image.Get();
        File.WriteAllText(Path.Combine(runtime.Source, "agent-bridge-host.dll"), "updated host");
        if (manifest) { runtime.ManifestStamp = new(runtime.ManifestStamp.Length + 1, runtime.ManifestStamp.LastWriteTicks); }
        else { runtime.AssemblyStamp = new(1, 2); }

        var executable = runtime.Image.Executable;

        Assert.NotEqual(old.Executable, executable);
        Assert.Equal(SessionConsoleImage.Describe(runtime.Source, runtime.Cache).Executable, executable);
        Assert.Equal(executable, runtime.Image.Get().Executable);
        Assert.Equal(2, runtime.Descriptions);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_package_change_between_preparation_and_command_keeps_the_prepared_runtime(bool manifest)
    {
        var runtime = new CachedConsoleRuntime(root);
        using var prepared = runtime.Image.Prepare();
        var executable = runtime.Image.Get().Executable;
        File.WriteAllText(Path.Combine(runtime.Source, "agent-bridge-host.dll"), "updated host");
        if (manifest) { runtime.ManifestStamp = new(runtime.ManifestStamp.Length + 1, runtime.ManifestStamp.LastWriteTicks); }
        else { runtime.AssemblyStamp = new(2, 2); }

        var plan = ConsoleStartup.PreparedCommand(new(@"C:\bin\copilot.exe", [], root),
            "fixture-pipe", true, out var problem, new SessionJobCaps(), prepared);

        Assert.Null(problem);
        Assert.NotNull(plan);
        var conhost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
        Assert.Equal(WindowsCommandLine.For(conhost,
            ["-ForceNoHandoff", "--", executable, "--session-console", "fixture-pipe"], out _)!.Value.CommandLine,
            plan.Console.CommandLine);
        Assert.True(File.Exists(executable));
        Assert.Equal(1, runtime.Descriptions);
        using var next = runtime.Image.Prepare();
        Assert.NotEqual(executable, runtime.Image.Executable);
        Assert.True(File.Exists(executable));
        Assert.True(File.Exists(runtime.Image.Executable));
        prepared.Dispose();
        if (OperatingSystem.IsWindows())
        {
            SessionConsoleImage.Prune(runtime.Image.Get());
            Assert.False(File.Exists(executable));
        }
    }

    // #6134: a package changed under unchanged stamps leaves a stale file list, whose copy fails.
    [Fact]
    public void A_copy_that_fails_on_a_stale_description_is_described_again_once_and_succeeds()
    {
        var runtime = new CachedConsoleRuntime(root);
        var stamp = runtime.ManifestStamp;
        runtime.Image.Get();
        File.Delete(Path.Combine(runtime.Source, "obsolete.dll"));
        runtime.WriteManifest(includeObsolete: false);
        runtime.ManifestStamp = stamp;

        using var prepared = runtime.Image.Prepare();

        Assert.True(File.Exists(prepared.Executable));
        Assert.Equal(2, runtime.Descriptions);
    }

    [Fact]
    public void A_copy_that_still_fails_is_described_again_only_once_and_names_the_file_without_its_folder()
    {
        var runtime = new CachedConsoleRuntime(root);
        runtime.Image.Get();
        File.Delete(Path.Combine(runtime.Source, "obsolete.dll"));

        var e = Assert.Throws<SessionConsoleUnavailableException>(() => ConsoleStartup.Runtime(runtime.Image.Prepare));

        Assert.Equal(2, runtime.Descriptions);
        Assert.Contains("FileNotFoundException", e.Message);
        Assert.Contains("'obsolete.dll'", e.Message);
        Assert.DoesNotContain(root, e.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Path.DirectorySeparatorChar.ToString(), e.Message);
    }

    // #9780's review: a folder with an apostrophe in it (a user's name) is still cut to the file's leaf.
    [Theory]
    [InlineData(@"Could not find file 'C:\Users\O'Brien\current\obsolete.dll'.", "FileNotFoundException: Could not find file 'obsolete.dll'.")]
    [InlineData(@"Access to the path 'C:\Users\O'Brien\cache\it's.dll' is denied.", "FileNotFoundException: Access to the path 'it's.dll' is denied.")]
    [InlineData(@"Could not find a part of the path C:\Users\O'Brien\current.", "FileNotFoundException: Could not find a part of the path current.")]
    public void A_runtime_failure_names_no_folder_with_an_apostrophe(string message, string expected) =>
        Assert.Equal(expected, SessionConsoleUnavailableException.Detail(new FileNotFoundException(message)));

    [Fact]
    public void A_keeper_starts_from_the_copy_while_its_lease_is_held()
    {
        var runtime = new CachedConsoleRuntime(root);
        var lease = runtime.Image.Get().Folder + ".lease";
        var log = new List<string>();

        var started = SessionConsoleImage.Start("keeper", @"C:\installed\agent-bridge-host.exe", exe =>
        {
            if (OperatingSystem.IsWindows())
            { Assert.Throws<IOException>(() => new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete).Dispose()); }
            return exe;
        }, log.Add, runtime.Image.Prepare);

        Assert.Equal(runtime.Image.Executable, started);
        Assert.True(File.Exists(started));
        Assert.Empty(log);
        new FileStream(lease, FileMode.Open, FileAccess.ReadWrite, FileShare.Delete).Dispose();
    }

    [Fact]
    public void A_keeper_without_a_copy_starts_from_the_installation_and_says_so()
    {
        var log = new List<string>();

        var started = SessionConsoleImage.Start("keeper", @"C:\installed\agent-bridge-host.exe", exe => exe, log.Add,
            () => throw new UnauthorizedAccessException("denied"));

        Assert.Equal(@"C:\installed\agent-bridge-host.exe", started);
        Assert.Equal("keeper runtime copy unavailable (UnauthorizedAccessException: denied); started from the installation, which blocks app updates while it runs", Assert.Single(log));
    }

    [Fact]
    public void An_uncapped_session_console_runs_from_its_prepared_copy()
    {
        var runtime = new CachedConsoleRuntime(root);
        using var prepared = SessionConsoleImage.TryPrepare("session console", _ => Assert.Fail("prepared"), runtime.Image.Prepare);

        var plan = ConsoleStartup.PreparedCommand(new(@"C:\bin\copilot.exe", [], root), "fixture-pipe", false, out var problem, null, prepared);

        Assert.Null(problem);
        var conhost = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe");
        Assert.Equal(WindowsCommandLine.For(conhost, ["-ForceNoHandoff", "--", runtime.Image.Executable, "--session-console", "fixture-pipe"], out _)!.Value.CommandLine,
            plan!.Console.CommandLine);
        Assert.Null(plan.Caps);
    }

    sealed class CachedConsoleRuntime
    {
        public string Source { get; }
        public string Cache { get; }
        public int Descriptions { get; private set; }
        public SessionConsoleImage.FileStamp ManifestStamp = new(1, 1);
        public SessionConsoleImage.FileStamp AssemblyStamp = new(1, 1);
        public SessionConsoleImage.Cached Image { get; }

        public CachedConsoleRuntime(string root)
        {
            Source = Directory.CreateDirectory(Path.Combine(root, "package")).FullName;
            Cache = Path.Combine(root, "cache");
            foreach (var file in new[] { "agent-bridge-host.exe", "agent-bridge-host.dll", "agent-bridge-host.runtimeconfig.json", "obsolete.dll" })
            { File.WriteAllText(Path.Combine(Source, file), file); }
            WriteManifest(includeObsolete: true);
            Image = new(() => { Descriptions++; return SessionConsoleImage.Describe(Source, Cache); },
                file => file == "agent-bridge-host.deps.json" ? ManifestStamp : file == "agent-bridge-host.dll" ? AssemblyStamp
                    : throw new InvalidOperationException("Unexpected stamped asset."));
        }

        public void WriteManifest(bool includeObsolete)
        {
            var assets = includeObsolete ? "\"obsolete.dll\":{}" : "";
            File.WriteAllText(Path.Combine(Source, "agent-bridge-host.deps.json"),
                "{\"runtimeTarget\":{\"name\":\"fixture\"},\"targets\":{\"fixture\":{\"host/1\":{\"runtime\":{" + assets + "}}}}}");
            ManifestStamp = new(ManifestStamp.Length + 1, ManifestStamp.LastWriteTicks + 1);
        }
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Probe_runtime_survives_host_EOF_and_is_prunable_only_after_the_probe_exits(bool prematureExit)
    {
        var runtime = new CachedConsoleRuntime(root);
        var old = runtime.Image.Get();
        using (runtime.Image.Prepare()) { }
        var clock = new FakeTimeProvider();
        var probe = new CustodyProbe();
        var leaseFile = Path.Combine(root, "probe.lock");
        var acquired = 0;
        var running = ProbeCustodian.RunAsync([leaseFile, "1000", "fake"], _ => probe,
            new MemoryStream(), new MemoryStream(), clock, () => { acquired++; return runtime.Image.Prepare(); });
        runtime.WriteManifest(includeObsolete: false);
        var next = runtime.Image.Get();
        SessionConsoleImage.Prune(next);
        Assert.True(Directory.Exists(old.Folder));
        Assert.Equal(1, acquired);
        Assert.Null(new AgentBridge.Host.Core.DevBox.FileKeepAwakeLock(leaseFile).TryTake());
        Assert.False(running.IsCompleted); // The fake's output already ended, but its process has not.
        if (!prematureExit)
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            await probe.Closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
            SessionConsoleImage.Prune(next);
            Assert.True(Directory.Exists(old.Folder));
            Assert.Null(new AgentBridge.Host.Core.DevBox.FileKeepAwakeLock(leaseFile).TryTake());
        }
        probe.Ended.SetResult(0);
        Assert.Equal(0, await running.WaitAsync(TimeSpan.FromSeconds(10)));
        clock.Advance(TimeSpan.FromMinutes(1));
        using var released = new AgentBridge.Host.Core.DevBox.FileKeepAwakeLock(leaseFile).TryTake();
        Assert.NotNull(released);
        SessionConsoleImage.Prune(next);
        Assert.False(Directory.Exists(old.Folder));
        SessionConsoleImage.Prune(next);
        Assert.Empty(Directory.GetDirectories(runtime.Cache));
        Assert.Equal(1, probe.Disposals);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refused_probe_or_runtime_lease_starts_nothing(bool probeLeaseLost)
    {
        var lease = Path.Combine(root, "probe.lock");
        using var held = probeLeaseLost ? new AgentBridge.Host.Core.DevBox.FileKeepAwakeLock(lease).TryTake() : null;
        Assert.Equal(probeLeaseLost ? 3 : 4, await ProbeCustodian.RunAsync([lease, "1000", "fake"], _ => throw new InvalidOperationException("probe started"),
            new MemoryStream(), new MemoryStream(), new FakeTimeProvider(), () => throw new IOException("runtime lease busy")));
    }

    sealed class CustodyProbe : AgentBridge.Host.Core.Usage.IProbeProcess
    {
        public readonly TaskCompletionSource<int> Ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Disposals;
        public int Id => 1;
        public Task<int> Exited => Ended.Task;
        public Task<string> Output => Task.FromResult("");
        public Stream Input { get; } = new MemoryStream();
        public Stream Reader { get; } = new MemoryStream();
        public void CloseInput() => Closed.TrySetResult();
        public void Dispose() { Disposals++; Input.Dispose(); Reader.Dispose(); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_custodian_that_cannot_prepare_or_start_never_starts_the_probe_directly(bool prepareFails)
    {
        var launcher = new ProbeLauncher(() => prepareFails ? throw new NotSupportedException("fixture")
            : (Path.Combine(root, "missing.exe"), [], null));
        var custody = new AgentBridge.Host.Core.Usage.ProbeCustody(Path.Combine(root, "probe.lock"),
            new MemoryStream(), TimeSpan.FromMinutes(1));
        Assert.Null(launcher.Start(new AgentBridge.Host.Core.Usage.ProbeCommand(Echo, ["--args", Out("direct.json")],
            root, new Dictionary<string, string?>(), Stdio: true, custody)));
        Assert.False(File.Exists(Out("direct.json")));
    }

    [WindowsFact]
    public void Runtime_pruning_preserves_live_leases_and_removes_only_idle_owned_versions_and_staging()
    {
        var cache = Directory.CreateDirectory(Path.Combine(root, "pruning")).FullName;
        var current = new SessionConsoleImage.Snapshot(root, Path.Combine(cache, new string('B', 64)), []);
        var old = Directory.CreateDirectory(Path.Combine(cache, new string('A', 64))).FullName;
        var exe = Path.Combine(old, "agent-bridge-host.exe");
        File.WriteAllText(exe, "fixture");
        using (var starting = File.Open(old + ".lease", FileMode.OpenOrCreate, FileAccess.Read, FileShare.Read | FileShare.Delete))
        { SessionConsoleImage.Prune(current); Assert.True(Directory.Exists(old)); }
        using (var live = File.OpenRead(exe))
        {
            SessionConsoleImage.Prune(current);
            Assert.True(Directory.Exists(old));
        }
        File.WriteAllText(Path.Combine(old, "busy.dll"), "fixture");
        using (var busy = File.OpenRead(Path.Combine(old, "busy.dll")))
        { SessionConsoleImage.Prune(current); Assert.True(!Directory.Exists(old) || File.Exists(exe)); }
        var abandoned = Directory.CreateDirectory(old + "." + Guid.NewGuid().ToString("N")).FullName;
        File.WriteAllText(Path.Combine(abandoned, ".copying"), "");
        Directory.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddHours(-2));
        var unrelated = Directory.CreateDirectory(Path.Combine(cache, "unrelated")).FullName;
        var sameVersion = Directory.CreateDirectory(current.Folder + "." + Guid.NewGuid().ToString("N")).FullName;
        Directory.SetLastWriteTimeUtc(sameVersion, DateTime.UtcNow.AddHours(-2));
        using var prepared = SessionConsoleImage.Prepare(current);
        Assert.False(Directory.Exists(sameVersion));
        Assert.False(Directory.Exists(old));
        Assert.False(Directory.Exists(abandoned));
        Assert.True(Directory.Exists(unrelated));
    }

    [WindowsTheory]
    [InlineData(false)]
    [InlineData(true)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task The_console_bootstrap_authenticates_transfers_and_publishes_before_running_or_fails_closed(bool fail)
    {
        using var pipe = SessionConsole.Server(out var name);
        var caps = new SessionJobCaps(25, 512);
        var plan = ConsoleStartup.Command(new(@"C:\npm & tools\copilot.cmd", Nasty, root), name, true, out _, caps)!;
        var identity = new Started(4242, DateTimeOffset.UtcNow);
        var published = false;
        using var creation = new SemaphoreSlim(1, 1);
        var exchange = SessionConsole.ExchangeAsync(pipe, plan, _ => published = true, CancellationToken.None, creation);
        Assert.True(creation.Wait(0));
        creation.Release();
        var bootstrap = Task.Run(() => SessionConsole.Run(name, client =>
            {
                Assert.False(creation.Wait(0));
                Assert.Equal((plan.Application, plan.CommandLine, true), (client.Application, client.CommandLine, client.Hidden));
                Assert.Equal(caps, client.Caps);
                if (fail) { throw new System.ComponentModel.Win32Exception(2); }
                return identity;
            }, () => Assert.True(published), connect: (address, options) =>
            {
                Assert.True(options.HasFlag(PipeOptions.CurrentUserOnly));
                return new NamedPipeClientStream(".", address, PipeDirection.InOut, options);
            }));
        if (fail) { await Assert.ThrowsAsync<IOException>(() => exchange); }
        else { Assert.Equal(identity, await exchange); }
        Assert.Equal(fail ? 1 : 0, await bootstrap);
        Assert.True(creation.Wait(0));
        creation.Release();
    }

    // S3 row 3: a proof that lapses while the console creates the agent (suspended): it is never resumed, nothing is registered.
    // #7492: the last look is awaited there (a re-prove), and one that passes lets the agent run.
    [WindowsTheory]
    [InlineData("unavailable")]
    [InlineData(null)]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task A_proof_that_lapses_while_the_console_creates_the_agent_never_lets_it_run(string? late)
    {
        using var pipe = SessionConsole.Server(out var name);
        var plan = ConsoleStartup.Command(new(@"C:\bin\copilot.exe", [], root), name, false, out _)!;
        var (looks, registered, resumed) = (0, false, false);
        var exchange = SessionConsole.ExchangeAsync(pipe, plan, _ => registered = true, CancellationToken.None,
            lapsed: async _ => { looks++; await Task.Yield(); return late; });
        var bootstrap = Task.Run(() => SessionConsole.Run(name, _ => new Started(4242, DateTimeOffset.UtcNow), () => resumed = true));

        if (late is null) { Assert.Equal(4242, (await exchange).ProcessId); }
        else { Assert.Equal(late, (await Assert.ThrowsAsync<StartLapsedException>(() => exchange)).Message); }
        Assert.Equal(late is null ? 0 : 1, await bootstrap);
        Assert.Equal((1, late is null, late is null), (looks, registered, resumed));
    }

    [WindowsFact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public async Task Control_events_preserve_the_console_and_dead_or_untrusted_pipes_cannot_start_a_client()
    {
        var args = (ConsoleCancelEventArgs)Activator.CreateInstance(typeof(ConsoleCancelEventArgs), System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, [ConsoleSpecialKey.ControlBreak], null)!;
        SessionConsole.KeepAlive(null, args);
        Assert.True(args.Cancel);
        using var pipe = SessionConsole.Server(out var name);
        var plan = ConsoleStartup.Command(new(@"C:\bin\copilot.exe", [], root), name, false, out _)!;
        using var dead = new CancellationTokenSource();
        dead.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SessionConsole.ExchangeAsync(pipe, plan, _ => Assert.Fail("dead console registered"), dead.Token));
        Assert.Equal(1, SessionConsole.Run(name, _ => throw new Xunit.Sdk.XunitException("untrusted command executed"),
            connect: (_, _) => throw new UnauthorizedAccessException()));
    }

    [Theory]
    [InlineData("""{}""", true, true)]
    [InlineData("""{"hiddenConsole":true}""", true, true)]
    [InlineData("""{"hiddenConsole":false}""", true, false)]
    [InlineData("""{"hiddenConsole":"true"}""", false, true)]
    public void Console_settings_default_to_hidden_allow_explicit_visibility_and_refuse_invalid_values(string json, bool valid, bool hidden)
    {
        using var document = JsonDocument.Parse(json);
        var (config, problems) = LaunchConfig.Read(document.RootElement);
        Assert.Equal((valid, valid), (config.Enabled, problems.Count == 0));
        Assert.Equal(hidden, config.HiddenConsole);
    }

    [WindowsFact]
    [Trait("Category", "Process")]
    public void The_starter_opens_a_console_of_the_agents_own_in_the_working_directory_and_can_tell_when_it_has_gone()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var starter = new WindowsAgentStarter(hidden: true);
        var cwd = Directory.CreateDirectory(Path.Combine(root, "work dir")).FullName;
        var started = starter.Start(new StartSpec(Echo, ["--args", Out("start.json"), "-i", "a prompt"], cwd));
        Assert.True(started.ProcessId > 0);
        Assert.True(Math.Abs((started.StartedAt - DateTimeOffset.UtcNow).TotalSeconds) < 60);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        Assert.Equal(["-i", "a prompt"], ReadOnceWritten("start.json", deadline));
        while (starter.Running(started) && DateTime.UtcNow < deadline) { Thread.Sleep(50); }
        Assert.False(starter.Running(started));
        Assert.False(starter.Running(started with { StartedAt = started.StartedAt.AddMinutes(-5) }));
    }

    [WindowsFact]
    public void A_child_environment_override_can_remove_an_inherited_variable_without_changing_the_host()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var name = "AGENT_BRIDGE_TEST_REMOVED_" + Guid.NewGuid().ToString("N");
        try
        {
            Environment.SetEnvironmentVariable(name, "parent");

            var entries = WindowsAgentStarter.EnvironmentBlock(new Dictionary<string, string?>
            {
                [name] = null, [name + "_CHILD"] = "child",
            }).Split('\0', StringSplitOptions.RemoveEmptyEntries);

            Assert.DoesNotContain(entries, entry => entry.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(name + "_CHILD=child", entries);
            Assert.Equal("parent", Environment.GetEnvironmentVariable(name));
        }
        finally { Environment.SetEnvironmentVariable(name, null); }
    }

    [WindowsFact]
    [Trait("Category", "Process")]
    public void A_started_agent_gets_the_session_variable_on_top_of_the_hosts_own_environment()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Environment.SetEnvironmentVariable("AGENT_BRIDGE_TEST_INHERITED", "kept");
        var shim = Path.Combine(root, "env.cmd");
        File.WriteAllText(shim, $"@echo %{Launchers.SessionVariable}% %AGENT_BRIDGE_TEST_INHERITED%> \"{Out("env.txt")}\"\r\n");
        var started = new WindowsAgentStarter(hidden: true).Start(new StartSpec(shim, [], root, new Dictionary<string, string?> { [Launchers.SessionVariable] = "5b0e1f2a" }));

        Assert.True(started.ProcessId > 0);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        string? said = null;
        while (said is null && DateTime.UtcNow < deadline)
        {
            try { said = File.ReadAllText(Out("env.txt")).Trim(); }
            catch (IOException) { Thread.Sleep(50); }
        }
        Assert.Equal("5b0e1f2a kept", said);
    }

    [WindowsFact]
    [Trait("Category", "Process")]
    public void A_process_is_the_launchs_own_only_if_it_runs_under_the_process_started_for_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var starter = new WindowsAgentStarter(hidden: true);
        // As npm installs an agent: cmd.exe runs the shim, and the agent runs under it.
        var shim = Path.Combine(root, "agent.cmd");
        File.WriteAllText(shim, $"@\"{Echo}\" \"{Out("agent.log")}\"\r\n");
        var started = starter.Start(new StartSpec(shim, [], root));
        int agent = 0;
        try
        {
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (agent == 0 && DateTime.UtcNow < deadline)
            {
                try
                {
                    // Shared, since the agent holds its log open for writing.
                    using var log = new StreamReader(new FileStream(Out("agent.log"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
                    if (log.ReadToEnd().Split(' ') is ["ready", var pid, ..]) { agent = int.Parse(pid); }
                }
                catch (IOException) { }
                Thread.Sleep(50);
            }
            Assert.NotEqual(0, agent);
            Assert.True(starter.Owns(started, agent));
            Assert.True(starter.Owns(started, started.ProcessId));
            Assert.False(starter.Owns(started, Environment.ProcessId));
        }
        finally
        {
            if (agent != 0) { try { Process.GetProcessById(agent).Kill(); } catch (ArgumentException) { } }
        }
        var gone = DateTime.UtcNow.AddSeconds(20);
        while (starter.Running(started) && DateTime.UtcNow < gone) { Thread.Sleep(50); }
        // Once the launcher has gone, nothing can be traced to it.
        Assert.Null(starter.Owns(started, agent));
    }

    static string Echo => Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "agent-bridge-console-echo.exe" : "agent-bridge-console-echo");

    string Out(string name) => Path.Combine(root, name);

    string[] Read(string name) => JsonSerializer.Deserialize<string[]>(File.ReadAllText(Out(name)))!;

    // For a file another process is writing. It exists from the moment the writer creates it,
    // and is locked until the writer has finished, and sometimes for a few milliseconds more
    // by something else (a virus scanner, not visible to the Restart Manager). Reading as soon
    // as it appeared, as the starter's test once did, got "being used by another process":
    // 61 times in 300 when polling for it under load.
    string[] ReadOnceWritten(string name, DateTime deadline)
    {
        while (true)
        {
            try { return Read(name); }
            catch (Exception e) when ((e is IOException or JsonException) && DateTime.UtcNow < deadline) { Thread.Sleep(50); }
        }
    }

    string[] RunAndRead((string Application, string CommandLine) line, string name)
    {
        // The line as CreateProcess gets it, run windowless: what follows the program is passed on as is.
        var program = $"\"{line.Application}\"";
        var rest = line.CommandLine.StartsWith(program, StringComparison.Ordinal) ? line.CommandLine[program.Length..].TrimStart() : line.CommandLine[(line.CommandLine.IndexOf(' ') + 1)..];
        using var p = AgentBridge.Host.Core.Processes.ProcessLaunch.Start(new ProcessStartInfo(line.Application, rest) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        p.WaitForExit(20000);
        return Read(name);
    }

    // ---- folders ----

    [Fact]
    public void System_folders_and_drive_roots_are_never_places_to_launch()
    {
        Assert.True(Folders.IsSystemDirectory(Path.GetPathRoot(root)!));
        Assert.True(Folders.IsSystemDirectory(Path.Combine(Path.GetTempPath(), "x")) || !OperatingSystem.IsWindows());
        if (OperatingSystem.IsWindows()) { Assert.True(Folders.IsSystemDirectory(Path.Combine(Environment.GetEnvironmentVariable("WINDIR")!, "System32"))); }
        // Not the runner's own profile: a service account's lives under WINDIR (a NetworkService runner).
        Assert.False(Folders.IsSystemDirectory(Path.Combine(Path.GetPathRoot(root)!, "Users", "someone", "repos", "app")));
    }

    [Fact]
    public void A_folder_is_in_a_workspace_by_where_it_really_is_and_a_sibling_with_the_same_prefix_is_not()
    {
        var app = Directory.CreateDirectory(Path.Combine(root, "app")).FullName;
        var sub = Directory.CreateDirectory(Path.Combine(app, "src")).FullName;
        var sibling = Directory.CreateDirectory(Path.Combine(root, "app-other")).FullName;
        IReadOnlyList<WorkspaceConfig> ws = [new("App", app, false)];
        Assert.Equal("App", Folders.Containing(ws, sub)?.Label);
        Assert.Equal("App", Folders.Containing(ws, app + Path.DirectorySeparatorChar)?.Label);
        Assert.Null(Folders.Containing(ws, sibling));
        Assert.Null(Folders.Containing(ws, Path.Combine(app, "missing")));

        // A link inside an approved folder that leads out of it does not carry approval with it.
        var link = Path.Combine(app, "escape");
        try { Directory.CreateSymbolicLink(link, sibling); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        Assert.Null(Folders.Containing(ws, link));
        Assert.Equal(Folders.Physical(sibling), Folders.Physical(link));
    }

    [Fact]
    public void A_start_folder_belongs_to_its_workspace_only_where_it_really_is()
    {
        var repos = Directory.CreateDirectory(Path.Combine(root, "repos")).FullName;
        var other = Directory.CreateDirectory(Path.Combine(root, "other")).FullName;
        IReadOnlyList<WorkspaceConfig> ws = [new("Repos", repos, false)];
        var start = Folders.StartIn(repos);
        Assert.Equal(Path.Combine(repos, Folders.StartFolder), start);
        Assert.Equal("Repos", Folders.Launched(ws, start!)?.Label);
        Assert.Null(Folders.Launched(ws, Directory.CreateDirectory(Path.Combine(repos, "src")).FullName));
        Assert.Null(Folders.Launched(ws, Directory.CreateDirectory(Path.Combine(other, Folders.StartFolder)).FullName));

        // A link in its place is not used, even to a folder beside it in the workspace.
        Directory.Delete(start!);
        var sibling = Directory.CreateDirectory(Path.Combine(repos, "project")).FullName;
        try { Directory.CreateSymbolicLink(start!, sibling); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        Assert.Null(Folders.StartIn(repos));
        Assert.Null(Folders.Launched(ws, start!));
    }

    // ---- worktrees, against real git ----

    string Repo(bool subfolder = false)
    {
        var origin = Path.Combine(root, "origin");
        Git(root, "init", "-q", "-b", "main", origin);
        File.WriteAllText(Path.Combine(origin, "README.md"), "hello\n");
        Directory.CreateDirectory(Path.Combine(origin, "src", "svc"));
        File.WriteAllText(Path.Combine(origin, "src", "svc", "a.txt"), "a\n");
        Git(origin, "add", ".");
        Git(origin, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "one");
        var work = Path.Combine(root, "work");
        Git(root, "clone", "-q", origin, work);
        return subfolder ? Path.Combine(work, "src", "svc") : work;
    }

    static void Git(string dir, params string[] args)
    {
        // Fixture setup is not testing git's production timeout. A loaded runner took
        // longer than its default 30 seconds just to create the seed commit (#664).
        var r = AgentBridge.Host.Delivery.Launch.Git.Run(dir, args, timeout: TimeSpan.FromMinutes(2));
        Assert.True(r.Ok, $"git {string.Join(' ', args)}: {r.Said}");
    }

    LaunchConfig WorktreeConfig(int limit = 10) => LaunchConfig.Default with { WorktreeRoot = Path.Combine(root, "wt"), WorktreeLimit = limit };

    [Fact]
    [Trait("Category", "Process")]
    public void An_isolated_launch_gets_a_detached_worktree_at_the_fetched_base_named_by_time_and_marked_as_this_hosts()
    {
        var work = Repo();
        var made = Worktrees.Create(work, WorktreeConfig(), () => new DateTime(2026, 10, 28, 13, 14, 43));
        Assert.Null(made.Problem);
        Assert.Equal(Path.Combine(root, "wt", "work-20261028-131443"), made.Worktree);
        Assert.Equal(made.Worktree, made.Path);
        Assert.True(File.Exists(Path.Combine(made.Path!, "README.md")));
        Assert.True(Worktrees.IsManaged(made.Worktree!));
        Assert.False(Worktrees.IsManaged(work));
        // Detached: no branch is checked out in it.
        Assert.False(AgentBridge.Host.Delivery.Launch.Git.Run(made.Path!, ["symbolic-ref", "--quiet", "HEAD"]).Ok);
        Assert.Contains("at origin/main", made.Detail);

        // The same second again gets a name of its own.
        var again = Worktrees.Create(work, WorktreeConfig(), () => new DateTime(2026, 10, 28, 13, 14, 43));
        Assert.Equal(Path.Combine(root, "wt", "work-20261028-131443-1"), again.Worktree);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_workspace_in_a_subfolder_of_its_repository_launches_in_the_same_subfolder_of_the_worktree_and_resumes_there()
    {
        var svc = Repo(subfolder: true);
        var made = Worktrees.Create(svc, WorktreeConfig(), () => new DateTime(2026, 10, 28, 9, 0, 0));
        Assert.Equal(Path.Combine(made.Worktree!, "src", "svc"), made.Path);

        IReadOnlyList<WorkspaceConfig> ws = [new("Svc", svc, true)];
        var managed = Worktrees.Managed(ws, made.Path!);
        Assert.Equal(("Svc", made.Worktree), (managed?.Workspace.Label, managed?.Worktree));
        // Elsewhere in the worktree is outside what the workspace approves.
        Assert.Null(Worktrees.Managed(ws, made.Worktree!));
        // Not isolated: its worktrees are nothing to it.
        Assert.Null(Worktrees.Managed([new("Svc", svc, false)], made.Path!));
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_session_folder_outside_any_repository_is_not_in_a_worktree_and_git_is_never_started_to_say_so()
    {
        var work = Repo();
        var outside = Directory.CreateDirectory(Path.Combine(root, "cases", "20261019-023600")).FullName;
        IReadOnlyList<WorkspaceConfig> ws = [new("Work", work, true)];

        var before = AgentBridge.Host.Delivery.Launch.Git.RunsOnThisThread;
        Assert.Null(Worktrees.Managed(ws, outside));
        Assert.Equal(before, AgentBridge.Host.Delivery.Launch.Git.RunsOnThisThread);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_session_in_one_of_agent_ha_bridges_worktrees_is_resumable_there_but_the_worktree_is_never_this_hosts_to_lock()
    {
        var work = Repo();
        var theirs = Path.Combine(root, "wt", "theirs");
        Git(work, "worktree", "add", "--detach", theirs, "HEAD");
        IReadOnlyList<WorkspaceConfig> ws = [new("Work", work, true)];
        Assert.Null(Worktrees.Managed(ws, theirs));

        File.WriteAllText(Path.Combine(Worktrees.AdminFolder(theirs)!, Worktrees.AgentHaBridgeMarker), DateTime.Now.ToString("o"));

        Assert.Equal("Work", Worktrees.Managed(ws, theirs)?.Workspace.Label);
        Assert.False(Worktrees.IsManaged(theirs));
        Assert.Equal((null, null), Worktrees.Reserve(theirs));
        Assert.False(File.Exists(Path.Combine(Worktrees.AdminFolder(theirs)!, "locked")));
    }

    [Fact]
    [Trait("Category", "Process")]
    public void The_cap_counts_only_this_hosts_worktrees_and_refuses_rather_than_falling_back()
    {
        var work = Repo();
        // One of agent-ha-bridge's, with its own marker: never counted, never touched.
        var theirs = Path.Combine(root, "wt", "theirs");
        Git(work, "worktree", "add", "--detach", theirs, "HEAD");
        File.WriteAllText(Path.Combine(Worktrees.AdminFolder(theirs)!, "agent-bridge-created"), DateTime.Now.ToString("o"));

        Assert.Null(Worktrees.Create(work, WorktreeConfig(limit: 1), () => new DateTime(2026, 10, 28, 9, 0, 0)).Problem);
        var refused = Worktrees.Create(work, WorktreeConfig(limit: 1), () => new DateTime(2026, 10, 28, 9, 0, 1));
        Assert.Null(refused.Path);
        Assert.StartsWith("1 worktrees this host created already exist for this repository (limit 1)", refused.Problem);
        Assert.True(Directory.Exists(theirs));
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_workspace_folder_that_the_fetched_base_turns_into_a_link_out_of_the_worktree_is_never_launched_in()
    {
        var work = Repo();
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        var origin = Path.Combine(root, "origin");
        // origin replaces src/svc, a folder in the checkout, with a link to a folder elsewhere.
        File.WriteAllText(Path.Combine(root, "link-target"), outside);
        var blob = AgentBridge.Host.Delivery.Launch.Git.Run(origin, ["hash-object", "-w", Path.Combine(root, "link-target")]).Output.Trim();
        Git(origin, "rm", "-r", "-q", "--cached", "src/svc");
        Git(origin, "update-index", "--add", "--cacheinfo", $"120000,{blob},src/svc");
        Git(origin, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "link");

        var made = Worktrees.Create(Path.Combine(work, "src", "svc"), WorktreeConfig(), () => new DateTime(2026, 10, 28, 9, 0, 0));
        // Where git can make the link it is caught as one; where it cannot (Windows without the
        // privilege), git writes a file there instead, and the folder is absent. Never a launch.
        Assert.Null(made.Path);
        Assert.Matches("a link out of the isolated worktree|absent from the isolated base", made.Problem);
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_folder_outside_git_fails_closed()
    {
        var plain = Directory.CreateDirectory(Path.Combine(root, "plain")).FullName;
        var made = Worktrees.Create(plain, WorktreeConfig(), null);
        Assert.Null(made.Path);
        Assert.StartsWith("Cannot establish the repository for isolation", made.Problem);
        Assert.False(Directory.Exists(Path.Combine(root, "wt")));
    }

    [Fact]
    [Trait("Category", "Process")]
    public void A_worktree_is_locked_while_its_session_starts_and_only_this_launchs_lock_is_lifted()
    {
        var work = Repo();
        var made = Worktrees.Create(work, WorktreeConfig(), () => new DateTime(2026, 10, 28, 9, 0, 0));
        var (token, problem) = Worktrees.Reserve(made.Worktree!);
        Assert.Null(problem);
        Assert.StartsWith(Worktrees.ReservationPrefix, token);
        Assert.Equal(token, File.ReadAllText(Path.Combine(Worktrees.AdminFolder(made.Worktree!)!, "locked")).Trim());
        // Already locked, by anyone: left as it is.
        Assert.Equal(((string?)null, (string?)null), Worktrees.Reserve(made.Worktree!));
        Assert.False(Worktrees.Release(made.Worktree!, Worktrees.ReservationPrefix + new string('0', 32)));
        Assert.True(Worktrees.Release(made.Worktree!, token!));
        Assert.False(File.Exists(Path.Combine(Worktrees.AdminFolder(made.Worktree!)!, "locked")));
    }

    // ---- what can be resumed ----

    [Fact]
    public void Resumable_sessions_come_from_each_agents_store_with_a_title_and_the_folder_they_ran_in()
    {
        var copilot = Path.Combine(root, ".copilot");
        var claude = Path.Combine(root, ".claude");
        var codex = Path.Combine(root, ".codex");
        string Id(int n) => $"{n:D8}-0000-4000-8000-000000000000";

        var named = Directory.CreateDirectory(Path.Combine(copilot, "session-state", Id(1))).FullName;
        File.WriteAllText(Path.Combine(named, "workspace.yaml"), "id: x\ncwd: C:\\repos\\app\nsummary: Fix the flaky test\nupdated_at: 2026-10-28T03:30:00.000Z\n");
        var prompted = Directory.CreateDirectory(Path.Combine(copilot, "session-state", Id(2))).FullName;
        File.WriteAllText(Path.Combine(prompted, "workspace.yaml"), "cwd: C:\\repos\\app\n");
        File.WriteAllText(Path.Combine(prompted, "events.jsonl"), """{"type":"user.message","data":{"content":"<context>x</context>"}}""" + "\n" + """{"type":"user.message","data":{"content":"  Write\nthe docs "}}""" + "\n");
        Directory.CreateDirectory(Path.Combine(copilot, "session-state", Id(3)));

        var project = Directory.CreateDirectory(Path.Combine(claude, "projects", "-repos-app")).FullName;
        File.WriteAllText(Path.Combine(project, Id(4) + ".jsonl"),
            """{"type":"user","cwd":"C:\\repos\\app","message":{"content":[{"type":"text","text":"Plan the release"}]}}""" + "\n" + """{"type":"ai-title","aiTitle":"Release plan"}""" + "\n");

        var rollout = Directory.CreateDirectory(Path.Combine(codex, "sessions", "2026", "10", "28")).FullName;
        File.WriteAllText(Path.Combine(rollout, $"rollout-2026-10-28T04-00-00-{Id(5)}.jsonl"),
            $$$"""{"type":"session_meta","payload":{"id":"{{{Id(5)}}}","cwd":"C:\\repos\\api"}}""" + "\n" + """{"type":"event_msg","payload":{"type":"user_message","message":"Add pagination"}}""" + "\n");
        File.WriteAllText(Path.Combine(codex, "session_index.jsonl"), $$"""{"id":"{{Id(5)}}","thread_name":"Pagination"}""" + "\n");
        // Unnamed, from a Codex that records the prompt in the newer item_completed event.
        File.WriteAllText(Path.Combine(rollout, $"rollout-2026-10-28T05-00-00-{Id(6)}.jsonl"),
            $$$"""{"type":"session_meta","payload":{"id":"{{{Id(6)}}}","cwd":"C:\\repos\\api"}}""" + "\n"
            + """{"type":"event_msg","payload":{"type":"item_completed","item":{"type":"UserMessage","id":"u1","content":[{"type":"text","text":"Measure four"}]}}}""" + "\n");

        var entries = new ResumableStore(copilot, claude, codex).Read(["copilot", "claude", "codex"]);
        var byId = entries.ToDictionary(e => e.Id);
        Assert.Equal(("Fix the flaky test", @"C:\repos\app", AgentKind.Copilot), (byId[Id(1)].Summary, byId[Id(1)].Folder, byId[Id(1)].Agent));
        Assert.Equal("Write the docs", byId[Id(2)].Summary);
        // Opened and closed without a prompt: nothing to go back to.
        Assert.False(byId.ContainsKey(Id(3)));
        Assert.Equal(("Release plan", @"C:\repos\app", AgentKind.Claude), (byId[Id(4)].Summary, byId[Id(4)].Folder, byId[Id(4)].Agent));
        Assert.Equal(("Pagination", @"C:\repos\api", AgentKind.Codex), (byId[Id(5)].Summary, byId[Id(5)].Folder, byId[Id(5)].Agent));
        Assert.Equal("Measure four", byId[Id(6)].Summary);
        Assert.DoesNotContain(entries, e => e.Agent == AgentKind.Claude && !byId.ContainsKey(e.Id));
        Assert.DoesNotContain(new ResumableStore(copilot, claude, codex).Read(["codex"]), e => e.Agent != AgentKind.Codex);
    }

    [Fact]
    public void A_copilot_session_used_recently_is_offered_however_old_its_folder_and_however_many_others_there_are()
    {
        var copilot = Path.Combine(root, ".copilot");
        var state = Path.Combine(copilot, "session-state");
        string Id(int n) => $"{n:D8}-0000-4000-8000-000000000000";
        for (var i = 1; i <= ResumableStore.ScanLimit; i++)
        {
            var d = Directory.CreateDirectory(Path.Combine(state, Id(i))).FullName;
            File.WriteAllText(Path.Combine(d, "workspace.yaml"), $"cwd: C:\\repos\\app\nsummary: Session {i}\n");
        }
        // Started long ago and reopened just now: only its transcript says so.
        var old = Directory.CreateDirectory(Path.Combine(state, Id(9999))).FullName;
        File.WriteAllText(Path.Combine(old, "workspace.yaml"), "cwd: C:\\repos\\app\nsummary: The old one\n");
        File.WriteAllText(Path.Combine(old, "events.jsonl"), """{"type":"user.message","data":{"content":"again"}}""" + "\n");
        File.SetLastWriteTimeUtc(Path.Combine(old, "workspace.yaml"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        Directory.SetLastWriteTimeUtc(old, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

        Assert.Contains(new ResumableStore(copilot, root, root).Read(["copilot"]), e => e.Id == Id(9999));
    }

    // Copilot on #837: a Copilot session with no summary and no prompt is left off the list, but one
    // asked for by its id (a restore after a reboot) is found, with a title to show.
    [Fact]
    public void A_copilot_session_with_nothing_to_call_it_by_is_not_listed_but_is_found_by_its_id()
    {
        var copilot = Path.Combine(root, ".copilot");
        const string Id = "00000007-0000-4000-8000-000000000000";
        var dir = Directory.CreateDirectory(Path.Combine(copilot, "session-state", Id)).FullName;
        File.WriteAllText(Path.Combine(dir, "workspace.yaml"), "cwd: C:\\repos\\app\n");
        var store = new ResumableStore(copilot, root, root);

        Assert.DoesNotContain(store.Read(["copilot"]), e => e.Id == Id);
        var found = store.Find(Id, ["copilot"]);
        Assert.NotNull(found);
        Assert.Equal((Id, "Copilot session", @"C:\repos\app"), (found.Id, found.Summary, found.Folder));
    }

    // #8170 read: retention archived a session while a read was in flight; that read's list is not kept, so the next read omits it.
    [Fact]
    public void A_read_forgotten_while_in_flight_is_not_kept()
    {
        var copilot = Path.Combine(root, ".copilot");
        const string Id = "00000008-0000-4000-8000-000000000000";
        var dir = Directory.CreateDirectory(Path.Combine(copilot, "session-state", Id)).FullName;
        File.WriteAllText(Path.Combine(dir, "workspace.yaml"), "cwd: C:\\repos\\app\nsummary: Archived meanwhile\n");
        using var store = new ResumableStore(copilot, root, root);
        store.Scanned = _ => { Directory.Delete(dir, true); store.Forget(); store.Scanned = null; };

        Assert.Contains(store.Read(["copilot"]), e => e.Id == Id);
        Assert.DoesNotContain(store.Read(["copilot"]), e => e.Id == Id);
    }

    // #7697: a change is reported with the session its path is of, so the launch service can pass over a live session's writes.
    [Fact]
    public void A_store_change_names_the_session_its_path_is_of()
    {
        const string Id = "0000000a-0000-4000-8000-000000000000";
        using var store = new ResumableStore(Path.Combine(root, "c"), Path.Combine(root, "cl"), Path.Combine(root, "cx"));
        var touched = new List<string?>();
        store.Touched = touched.Add;

        store.Changed("copilot", Path.Combine(root, "c", "session-state", Id, "events.jsonl"));
        store.Changed("claude", Path.Combine(root, "cl", "projects", "-repo", Id + ".jsonl"));
        store.Changed("claude", Path.Combine(root, "cl", "projects", "-repo", Id, "subagents", "a.jsonl"));
        store.Changed("codex", Path.Combine(root, "cx", "sessions", "2026", "12", "28", $"rollout-2026-12-28T10-00-00-{Id}.jsonl"));
        store.Changed("codex", Path.Combine(root, "cx", "session_index.jsonl"));
        store.Changed("claude", Path.Combine(root, "cl", "projects", "-repo"));
        store.Forget();

        Assert.Equal([Id, Id, Id, Id, null, null, null, null, null], touched);
    }

    // #7698: each agent's store is read once and kept until its files change, however long that is, and every asker meanwhile shares the one read.
    static string StoredSession(string copilot, int n, string summary)
    {
        var id = $"{n:D8}-0000-4000-8000-000000000000";
        var d = Directory.CreateDirectory(Path.Combine(copilot, "session-state", id)).FullName;
        File.WriteAllText(Path.Combine(d, "workspace.yaml"), $"cwd: C:\\repos\\app\nsummary: {summary}\n");
        return id;
    }

    // Windows records a write on its folder lazily, the first read after it, and the watcher reports that too; reads until none does.
    static IReadOnlyList<ResumeEntry> Quiet(ResumableStore store, string agent)
    {
        var until = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (true)
        {
            store.Read([agent]);
            Thread.Sleep(300);
            var scans = store.Scans(agent);
            var read = store.Read([agent]);
            if (store.Scans(agent) == scans || DateTime.UtcNow > until) { return read; }
        }
    }

    [Fact]
    public void An_agents_stored_sessions_are_read_once_and_read_again_only_when_its_store_changes()
    {
        var copilot = Path.Combine(root, ".copilot");
        var first = StoredSession(copilot, 1, "First");
        using var store = new ResumableStore(copilot, Path.Combine(root, ".claude"), Path.Combine(root, ".codex"));
        Assert.Contains(Quiet(store, "copilot"), e => e.Id == first);

        // Concurrent askers share one read, and then no read until a change.
        store.Changed("copilot");
        var scans = store.Scans("copilot");
        Parallel.For(0, 8, _ => Assert.Contains(store.Read(["copilot"]), e => e.Id == first));
        Assert.Equal(scans + 1, store.Scans("copilot"));

        var second = StoredSession(copilot, 2, "Second");
        var kept = Quiet(store, "copilot");
        Assert.Contains(kept, e => e.Id == second);
        scans = store.Scans("copilot");
        Assert.Equal(kept, store.Read(["copilot"]));
        Assert.Equal(scans, store.Scans("copilot"));
        using var uncached = new ResumableStore(copilot, root, root);
        Assert.Equal(kept, uncached.Read(["copilot"]));
    }

    [Fact]
    public void A_change_to_one_agents_store_reads_only_that_agents_again()
    {
        var copilot = Path.Combine(root, ".copilot");
        var claude = Path.Combine(root, ".claude");
        StoredSession(copilot, 1, "First");
        var project = Directory.CreateDirectory(Path.Combine(claude, "projects", "-repos-app")).FullName;
        using var store = new ResumableStore(copilot, claude, Path.Combine(root, ".codex"));
        Quiet(store, "copilot");
        Quiet(store, "claude");
        var copilotScans = store.Scans("copilot");

        File.WriteAllText(Path.Combine(project, "00000004-0000-4000-8000-000000000000.jsonl"),
            """{"type":"user","cwd":"C:\\repos\\app","message":{"content":[{"type":"text","text":"Plan the release"}]}}""" + "\n");
        Assert.Single(Quiet(store, "claude"));
        store.Read(["copilot", "claude"]);

        Assert.Equal(copilotScans, store.Scans("copilot"));
    }

    [Fact]
    public void A_store_that_lost_its_watch_or_changed_during_a_read_is_read_again()
    {
        var copilot = Path.Combine(root, ".copilot");
        StoredSession(copilot, 1, "First");
        using var store = new ResumableStore(copilot, root, root);
        Quiet(store, "copilot");
        var scans = store.Scans("copilot");

        // A watcher error or overflow: whatever it missed, the list kept is not trusted.
        store.Lost("copilot");
        store.Scanned = agent => store.Changed(agent);
        store.Read(["copilot"]);
        // And a change reported while the store was being read: that read may have missed it, so it is not kept.
        store.Scanned = null;
        store.Read(["copilot"]);
        store.Read(["copilot"]);
        Assert.Equal(scans + 2, store.Scans("copilot"));
    }
    // #10011: a read that could not open a file is not kept, so the next ask reads it again.
    [Fact]
    public void A_read_that_failed_to_open_a_file_is_read_again_on_the_next_ask()
    {
        var copilot = Path.Combine(root, ".copilot");
        var id = StoredSession(copilot, 1, "First");
        using var store = new ResumableStore(copilot, root, root);
        Quiet(store, "copilot");

        using (new FileStream(Path.Combine(copilot, "session-state", id, "workspace.yaml"), FileMode.Open, FileAccess.Read, FileShare.None))
        {
            store.Changed("copilot");
            Assert.DoesNotContain(store.Read(["copilot"]), e => e.Id == id);
        }
        Assert.Contains(store.Read(["copilot"]), e => e.Id == id);
    }

    // #10011: a watch whose watcher errored while it was being set up is not trusted, and the next ask watches again.
    [Fact]
    public void A_watch_that_errored_while_it_started_is_set_up_again()
    {
        var copilot = Path.Combine(root, ".copilot");
        StoredSession(copilot, 1, "First");
        using var store = new ResumableStore(copilot, root, root);
        store.Watching = (agent, watchers) =>
        {
            store.Watching = null;
            foreach (var w in watchers) { w.Dispose(); }
            store.Lost(agent);
        };
        Quiet(store, "copilot");

        var second = StoredSession(copilot, 2, "Second");
        Assert.Contains(Quiet(store, "copilot"), e => e.Id == second);
    }

    [Fact]
    public void A_store_that_does_not_exist_yet_is_read_on_each_ask_until_it_does()
    {
        var copilot = Path.Combine(root, ".copilot");
        using var store = new ResumableStore(copilot, root, root);
        Assert.Empty(store.Read(["copilot"]));

        var id = StoredSession(copilot, 1, "First");
        Assert.Contains(store.Read(["copilot"]), e => e.Id == id);
    }


    [Fact]
    public void Agencys_listings_are_read_as_it_prints_them()
    {
        Assert.Equal(["home", "work"], AgencyCatalog.ParseProfiles("Agency 1.2\nProfiles:\n  home\n    MCPs: none\n    Plugins: none\n  work\n    MCPs: github\nDone.\n"));
        Assert.Empty(AgencyCatalog.ParseProfiles("No profiles configured.\n")!);
        Assert.Null(AgencyCatalog.ParseProfiles("error: unknown command"));
    }

    sealed class ProfileRunner : AgentBridge.Host.Core.Usage.ICommandRunner
    {
        public int Calls;
        public Task<AgentBridge.Host.Core.Usage.CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new AgentBridge.Host.Core.Usage.CommandResult(true, false, 0, "Profiles:\n  work\n"));
        }
    }

    [Fact]
    public async Task Agencys_profiles_are_asked_once_and_kept_ten_minutes()
    {
        var runner = new ProfileRunner();
        var time = new FakeTimeProvider();
        var catalog = new AgencyCatalog(runner, time);

        Assert.Equal(["work"], await catalog.ProfilesAsync("agency"));
        time.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(["work"], await catalog.ProfilesAsync("agency"));
        Assert.Equal(1, runner.Calls);

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(["work"], await catalog.ProfilesAsync("agency"));
        Assert.Equal(2, runner.Calls);
    }

    // Codex's folder trust question as it drew it on the test VM (2026-10-30).
    internal static readonly string[] CodexTrust =
    [
        "  Folder access",
        "  C:\\Users\\me\\agent-tests\\claude-test",
        "  Note: You're in a subdirectory of a Git project. Trusting will apply to the repository root:",
        "  Trust this folder? Codex can read, edit, and run files here, subject to your permission settings. Folder settings",
        "› 1. Trust and continue",
        "  2. Quit",
        "  enter continue · esc quit",
    ];

    [Fact]
    public void Questions_an_agent_stops_on_before_it_starts_are_told_apart_by_what_it_draws()
    {
        Assert.Equal(StartupQuestion.Trust, StartupQuestions.Read(["╭ Confirm folder trust ─╮", "│ C:\\repos\\app │", "Do you trust the files in this folder?", "❯ 1. Yes"]));
        Assert.Equal(StartupQuestion.Trust, StartupQuestions.Read([" Do you trust the files in this folder?", " ❯ 1. Yes, I trust this folder", "   2. No, exit"]));
        Assert.Equal(StartupQuestion.BypassPermissions, StartupQuestions.Read(["Bypass Permissions mode", "❯ 1. No, exit", "  2. Yes, I accept"]));
        Assert.Equal(StartupQuestion.Trust, StartupQuestions.Read(CodexTrust));
        Assert.Equal(StartupQuestion.HooksReview, StartupQuestions.Read(["Hooks need review"]));
        // Codex's hook review offers "Trust all and continue", which is not its folder question.
        Assert.Equal(StartupQuestion.HooksReview, StartupQuestions.Read(["Hooks need review", "› 1. Trust all and continue", "  2. Quit"]));
        Assert.Equal(StartupQuestion.None, StartupQuestions.Read(["> Welcome to Copilot", "Yes, I accept the risk of reading this"]));
        Assert.Equal(StartupQuestion.None, StartupQuestions.Read(null));
    }

    // Codex's question as 0.165 drew it on the test VM (2026-10-31), every row of the window.
    static readonly string[] CodexAsks =
    [
        "",
        "  Folder access",
        "  C:\\Users\\me\\agent-tests\\claude-test",
        "",
        "  Note: You’re in a subdirectory of a Git project. Trusting will apply to the repository root:",
        "  c:\\users\\me\\agent-tests",
        "",
        "  Trust this folder? Codex can read, edit, and run files here, subject to your permission settings. Folder settings",
        "  can run code automatically, even without a model request. Continue only if you trust these files. Your trust",
        "  decision will be saved.",
        "",
        "› 1. Trust and continue",
        "  2. Quit",
        "",
        "  enter continue · esc quit",
    ];

    // Claude's (2.x) and Copilot's (1.0.105), seen there the same day.
    static readonly string[] ClaudeAsks =
    [
        "────────────────",
        " Accessing workspace:",
        "",
        " C:\\Users\\me\\agent-tests\\untrusted-4",
        "",
        " Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open source",
        " project, or work from your team). If not, take a moment to review what's in this folder first.",
        "",
        " Claude Code'll be able to read, edit, and execute files here.",
        "",
        " Security guide",
        "",
        " > No, exit",
        "   Yes, I trust this folder",
        "",
        " Enter to confirm · Esc to cancel",
    ];

    static readonly string[] CopilotAsks =
    [
        "╭────────────────╮",
        "│ Confirm folder trust │",
        "│ ╭──────────────╮ │",
        "│ │ C:\\Users\\me\\agent-tests\\untrusted-4 │ │",
        "│ ╰──────────────╯ │",
        "│ │",
        "│ Copilot can read files in this folder and, with your permission, edit them or run code and shell commands. It will │",
        "│ remember your permissions for the rest of this session. │",
        "│ │",
        "│ Do you trust the files in this folder? │",
        "│ │",
        "│ ❯ 1. Yes │",
        "│   2. Yes, and remember this folder for future sessions │",
        "│   3. No (Esc) │",
        "│ │",
        "│ ↑/↓ to navigate · enter to select · esc to cancel │",
        "╰────────────────╯",
    ];

    [Fact]
    public void Two_trust_questions_that_differ_only_past_what_is_shown_are_still_two_questions()
    {
        string[] Asks(string tail) =>
        [
            " Accessing workspace:",
            "",
            " C:\\w",
            "",
            " Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open source project, or work from your team). If not, take a moment to review what's in this folder first. " + new string('x', TrustProtocol.MaxText + 10) + tail,
            "",
            " Claude Code'll be able to read, edit, and execute files here.",
            "",
            " > No, exit",
            "   Yes, I trust this folder",
        ];
        var a = StartupQuestions.ReadTrust(AgentKind.Claude, Asks("one"), "C:\\w")!;
        var b = StartupQuestions.ReadTrust(AgentKind.Claude, Asks("two"), "C:\\w")!;
        // What is shown is cut, and reads the same; the words in full do not.
        Assert.Equal(a.Warning, b.Warning);
        Assert.False(StartupQuestions.SameQuestion(a, b));
        Assert.True(StartupQuestions.SameQuestion(a, StartupQuestions.ReadTrust(AgentKind.Claude, Asks("one"), "C:\\w")));

        // Without the agent's words about what trusting lets it do, it is not the whole question.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Claude, [" Accessing workspace:", "", " C:\\w", "", " > No, exit", "   Yes, I trust this folder"], "C:\\w"));
    }

    [Fact]
    public void A_trust_question_missing_any_of_the_agents_safety_warning_is_not_answerable()
    {
        // Copilot's, with its permission paragraph gone: "Do you trust the files…" alone is not it.
        var cut = CopilotAsks.Where(r => !r.Contains("Copilot can read files", StringComparison.Ordinal) && !r.Contains("remember your permissions", StringComparison.Ordinal)).ToArray();
        Assert.NotNull(StartupQuestions.ReadTrust(AgentKind.Copilot, CopilotAsks, "c:\\users\\me\\agent-tests\\untrusted-4"));
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Copilot, cut, "c:\\users\\me\\agent-tests\\untrusted-4"));
        // Claude's, with what it will be able to do gone.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Claude, [.. ClaudeAsks.Where(r => !r.Contains("execute files here", StringComparison.Ordinal))], "C:\\Users\\me\\agent-tests\\untrusted-4"));
        // Codex's, cut to its first sentence's end.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Codex, [.. CodexAsks.Select(r => r.Replace("Trust this folder? Codex can read, edit, and run files here", "Trust this folder?"))], "C:\\Users\\me\\agent-tests\\claude-test"));
        // Codex's, with its first sentence whole but the rest gone: that folder settings can run
        // code without a model request is part of what a person is asked to accept.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Codex, [.. CodexAsks[..7], "  Trust this folder? Codex can read, edit, and run files here, subject to your permission settings.", .. CodexAsks[10..]], "C:\\Users\\me\\agent-tests\\claude-test"));
    }

    [Fact]
    public void A_row_drawn_against_the_options_is_a_changed_layout_left_for_the_machine()
    {
        var at = Array.IndexOf(ClaudeAsks, "   Yes, I trust this folder");
        Assert.NotNull(StartupQuestions.ReadTrust(AgentKind.Claude, ClaudeAsks, "C:\\Users\\me\\agent-tests\\untrusted-4"));
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Claude, [.. ClaudeAsks[..(at + 1)], "   Yes, I accept", .. ClaudeAsks[(at + 1)..]], "C:\\Users\\me\\agent-tests\\untrusted-4"));
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Claude, [.. ClaudeAsks[..(at - 1)], "   Yes, I accept", .. ClaudeAsks[(at - 1)..]], "C:\\Users\\me\\agent-tests\\untrusted-4"));
    }

    [Fact]
    public void A_repository_root_under_Codexs_note_is_never_taken_for_the_folder_launched_in()
    {
        // Launched at the root, while the question on screen is for a folder under it.
        string[] under = [.. CodexAsks.Select(r => r.Replace("C:\\Users\\me\\agent-tests\\claude-test", "C:\\Users\\me\\agent-tests\\claude-test\\web"))];
        Assert.NotNull(StartupQuestions.ReadTrust(AgentKind.Codex, under, "C:\\Users\\me\\agent-tests\\claude-test\\web"));
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Codex, under, "C:\\Users\\me\\agent-tests"));
    }

    [Fact]
    public void A_folder_trust_question_is_read_in_full_with_the_agents_own_words_and_where_its_highlight_is()
    {
        var codex = StartupQuestions.ReadTrust(AgentKind.Codex, CodexAsks, "C:\\Users\\me\\agent-tests\\claude-test")!;
        Assert.Equal(("c:\\users\\me\\agent-tests", "Note: You’re in a subdirectory of a Git project. Trusting will apply to the repository root:"), (codex.Root, codex.RootNote));
        Assert.Equal("Trust this folder? Codex can read, edit, and run files here, subject to your permission settings. Folder settings can run code automatically, even without a model request. Continue only if you trust these files. Your trust decision will be saved.", codex.Warning);
        Assert.Equal([11, 12], codex.Options);
        Assert.Equal((0, 0), (codex.Selected, codex.TrustAt));
        // Everything from the folder to the last option, as read: root, words, blanks, highlight.
        Assert.Equal(Enumerable.Range(2, 11), codex.Hold.Select(h => h.Row));
        Assert.Equal(("  c:\\users\\me\\agent-tests", "› 1. Trust and continue"), (codex.Hold[3].Text, codex.Hold[^2].Text));

        // Claude draws "No, exit" first, and highlights it.
        var claude = StartupQuestions.ReadTrust(AgentKind.Claude, ClaudeAsks, "C:\\Users\\me\\agent-tests\\untrusted-4")!;
        Assert.Equal((0, 1, (string?)null), (claude.Selected, claude.TrustAt, claude.Root));
        Assert.Equal("Quick safety check: Is this a project you created or one you trust? (Like your own code, a well-known open source project, or work from your team). If not, take a moment to review what's in this folder first.\nClaude Code'll be able to read, edit, and execute files here.", claude.Warning);

        var copilot = StartupQuestions.ReadTrust(AgentKind.Copilot, CopilotAsks, "c:\\users\\me\\agent-tests\\untrusted-4")!;
        Assert.Equal([11, 12, 13], copilot.Options);
        Assert.Equal((0, 0), (copilot.Selected, copilot.TrustAt));
        Assert.Equal("Copilot can read files in this folder and, with your permission, edit them or run code and shell commands. It will remember your permissions for the rest of this session.\nDo you trust the files in this folder?", copilot.Warning);

        // A long folder, wrapped over two rows, is still the folder.
        string[] wrapped = [.. CodexAsks[..2], "  C:\\Users\\me\\agent-tests\\clau", "  de-test", .. CodexAsks[3..]];
        Assert.NotNull(StartupQuestions.ReadTrust(AgentKind.Codex, wrapped, "C:\\Users\\me\\agent-tests\\claude-test"));
    }

    [Fact]
    public void A_trust_question_that_does_not_read_exactly_as_expected_is_left_for_the_machine()
    {
        // Another folder than the one launched in; another agent's question.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Codex, CodexAsks, "C:\\Users\\me\\agent-tests\\other"));
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Claude, CodexAsks, "C:\\Users\\me\\agent-tests\\claude-test"));
        // Claude's bypass-permissions warning is not a folder question.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Claude, [" Bypass Permissions mode", " C:\\Users\\me\\agent-tests\\untrusted-4", " ❯ 1. No, exit", "   2. Yes, I accept"], "C:\\Users\\me\\agent-tests\\untrusted-4"));
        // An option nobody knows, two highlights, or none.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Codex, [.. CodexAsks[..13], "  3. Trust everything", .. CodexAsks[13..]], "C:\\Users\\me\\agent-tests\\claude-test"));
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Codex, [.. CodexAsks[..12], "› 2. Quit", .. CodexAsks[13..]], "C:\\Users\\me\\agent-tests\\claude-test"));
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Codex, [.. CodexAsks[..11], "  1. Trust and continue", .. CodexAsks[12..]], "C:\\Users\\me\\agent-tests\\claude-test"));
        // Claude's options with one it never offers highlighted, or one of its own twice.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Claude, [.. ClaudeAsks[..12], "   No, exit", "   Yes, I trust this folder", " > Yes, I accept", .. ClaudeAsks[14..]], "C:\\Users\\me\\agent-tests\\untrusted-4"));
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Claude, [.. ClaudeAsks[..12], " > Yes, I trust this folder", "   Yes, I trust this folder", .. ClaudeAsks[14..]], "C:\\Users\\me\\agent-tests\\untrusted-4"));
        // A repository root it says trusting applies to, but does not show.
        Assert.Null(StartupQuestions.ReadTrust(AgentKind.Codex, [.. CodexAsks[..5], .. CodexAsks[6..]], "C:\\Users\\me\\agent-tests\\claude-test"));
    }

    [Fact]
    public void Copilot_is_ready_once_its_input_box_or_key_footer_is_drawn_and_no_question_covers_it()
    {
        Assert.True(StartupQuestions.CopilotReady(["  Current   Sessions", "╻▄▄▄▄▄▄", "┃", "╹▀▀▀▀▀▀"]));
        Assert.True(StartupQuestions.CopilotReady([" ← open sidebar · Interactive · Allow All · / commands · ? help · tab next tab"]));
        // 1.0.125's plain box, as the fleet's sessions draw it (composer samples): a '❯' row
        // between '─' rules, its footer with no "/ commands" under it, then blank rows.
        string[] plain = ["  Current   Sessions", "", " ~\\repos  main", "────────", "❯", "────────", " ● Claude Opus · 1x", "", ""];
        Assert.True(StartupQuestions.CopilotReady(plain));
        Assert.True(StartupQuestions.CopilotReady(plain[..6]));
        Assert.True(StartupQuestions.CopilotInputBoxSeen(plain));
        Assert.True(StartupQuestions.CopilotReady([.. plain[..4], "! ls", .. plain[5..]]));
        // The same rows in output, with more drawn below them, are not its box; nor is a ruled
        // row with no prompt glyph.
        Assert.False(StartupQuestions.CopilotReady([.. plain[..7], " more output", " and more"]));
        Assert.False(StartupQuestions.CopilotReady([.. plain[..4], " text", .. plain[5..]]));
        // Before its window is drawn, and while it asks about the folder (1.0.105, seen live).
        Assert.False(StartupQuestions.CopilotReady(["  Current   Sessions   Issues   Pull requests   Gists"]));
        Assert.False(StartupQuestions.CopilotReady(["╭─────╮", "│ Confirm folder trust", "│ Do you trust the files in this folder?", "│ ❯ 1. Yes", "│ ↑/↓ to navigate · enter to select · esc to cancel", "╰─────╯"]));
        Assert.False(StartupQuestions.CopilotReady(["╻▄▄▄", "┃", "╹▀▀▀", "Do you trust the files in this folder?"]));
        Assert.False(StartupQuestions.CopilotReady(null));
    }

    // ---- config ----

    static (LaunchConfig, IReadOnlyList<string>) Config(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return LaunchConfig.Read(doc.RootElement.Clone());
    }

    [Theory]
    [InlineData("""{}""", 0, 14, false)]
    [InlineData("""{"resumableKeep":200,"resumableMinAgeDays":30}""", 200, 30, false)]
    [InlineData("""{"resumableKeep":0}""", 0, 14, false)]
    [InlineData("""{"resumableKeep":10}""", 0, 14, true)]
    [InlineData("""{"resumableKeep":-1}""", 0, 14, true)]
    [InlineData("""{"resumableKeep":60.5}""", 0, 14, true)]
    [InlineData("""{"resumableMinAgeDays":0}""", 0, 14, true)]
    public void Resumable_retention_is_off_unless_set_and_a_bad_value_is_left_out(string json, int keep, double days, bool warned)
    {
        var (config, problems) = Config(json);
        Assert.Equal((keep, days, warned, 0, true), (config.ResumableKeep, config.ResumableMinAgeDays, config.RetentionWarnings.Count > 0, problems.Count, config.Enabled));
    }

    [Theory]
    [InlineData("""{}""", false, false)]
    [InlineData("""{"resumableArchive":true}""", true, false)]
    [InlineData("""{"resumableArchive":"yes"}""", false, true)]
    public void Resumable_retention_only_counts_until_resumableArchive_is_true(string json, bool archive, bool warned)
    {
        var (config, problems) = Config(json);
        Assert.Equal((archive, warned, 0, true), (config.ResumableArchive, config.RetentionWarnings.Count > 0, problems.Count, config.Enabled));
    }

    [Fact]
    public void Named_tokens_and_agent_accounts_are_read_as_names_only_and_their_credential_targets_come_from_the_name()
    {
        var (config, problems) = Config("""
            { "tokens": [ { "name": "work", "agent": "copilot", "expectedLogin": "dswett" }, { "name": "spare.1", "agent": "agency", "note": "work profile" } ],
              "agents": { "copilot": { "account": { "source": "token", "name": "work" } }, "claude": { "account": { "source": "login" } } } }
            """);
        Assert.Empty(problems);
        Assert.True(config.Enabled);
        Assert.Equal([new AgentToken("work", "copilot", "dswett"), new AgentToken("spare.1", "agency", null) { Note = "work profile" }], config.Tokens);
        Assert.Equal("AgentBridge/agent-token/work", config.Tokens[0].Target);
        Assert.Equal(new AgentAccount(false, "work"), config.Agent("copilot").Account);
        Assert.Equal(AgentAccount.StoredLogin, config.Agent("claude").Account);
        Assert.Null(config.Agent("codex").Account);
    }

    [Theory]
    [InlineData("""{"tokens":[{"name":"a/b","agent":"copilot"}]}""", "launch.tokens[0].name")]
    [InlineData("""{"tokens":[{"name":"-lead","agent":"copilot"}]}""", "launch.tokens[0].name")]
    [InlineData("""{"tokens":[{"name":"x","agent":"gemini"}]}""", "launch.tokens[0].agent")]
    [InlineData("""{"tokens":[{"name":"x","agent":"copilot","value":"ghp_x"}]}""", "launch.tokens[0]")]
    [InlineData("""{"tokens":[{"name":"x","agent":"copilot"},{"name":"x","agent":"claude"}]}""", "names 'x' twice")]
    [InlineData("""{"tokens":[{"name":"work","agent":"copilot"},{"name":"Work","agent":"copilot"}]}""", "names 'Work' twice")]
    [InlineData("""{"tokens":{"name":"x"}}""", "launch.tokens is not a list")]
    [InlineData("""{"agents":{"copilot":{"account":{"source":"token"}}}}""", "account")]
    [InlineData("""{"agents":{"copilot":{"account":{"source":"login","name":"x"}}}}""", "account")]
    [InlineData("""{"agents":{"copilot":{"account":{"source":"env"}}}}""", "account")]
    [InlineData("""{"agents":{"copilot":{"account":"work"}}}""", "account")]
    // Copilot review (#7183): a name is read as written, never trimmed into a different one.
    [InlineData("""{"tokens":[{"name":" work ","agent":"copilot"}]}""", "launch.tokens[0].name")]
    [InlineData("""{"agents":{"copilot":{"account":{"source":"token","name":" work "}}}}""", "account")]
    // Copilot review (#7183): a member written twice is refused, not settled by whichever the parser keeps.
    [InlineData("""{"tokens":[{"name":"x","name":"y","agent":"copilot"}]}""", "launch.tokens[0]")]
    [InlineData("""{"tokens":[{"name":"x","agent":"claude","agent":"copilot"}]}""", "launch.tokens[0]")]
    [InlineData("""{"agents":{"copilot":{"account":{"source":"token","name":"x","name":"y"}}}}""", "account")]
    [InlineData("""{"agents":{"copilot":{"account":{"source":"login","source":"login"}}}}""", "account")]
    [InlineData("""{"tokens":[],"tokens":[{"name":"x","agent":"copilot"}]}""", "launch names tokens twice")]
    // Q35 P1 on #10115: expectedLogin is a GitHub login, never a pasted token.
    [InlineData("""{"tokens":[{"name":"x","agent":"copilot","expectedLogin":"ghp_x"}]}""", "launch.tokens[0].expectedLogin")]
    [InlineData("""{"tokens":[{"name":"x","agent":"copilot","expectedLogin":"sk-ghp_x"}]}""", "launch.tokens[0].expectedLogin")]
    [InlineData("""{"tokens":[{"name":"x","agent":"copilot","expectedLogin":"two words"}]}""", "launch.tokens[0].expectedLogin")]
    public void A_token_list_or_account_that_is_not_exactly_names_turns_launching_off_and_says_where(string json, string where)
    {
        var (config, problems) = Config(json);
        Assert.False(config.Enabled);
        Assert.Contains(problems, p => p.Contains(where));
        Assert.DoesNotContain(problems, p => p.Contains("ghp_x"));
    }
    // Q35 P1: a pasted token is never a name, so it is refused without being repeated, and a name is logged only through LogName.
    [Theory]
    [InlineData("ghp_Q35testQ35testQ35testQ35testQ35test0")]
    [InlineData("GHO_Q35testQ35testQ35testQ35testQ35test0")]
    [InlineData("github_pat_Q35testQ35testQ35testQ35testQ35test")]
    [InlineData("sk-ant-Q35testQ35testQ35testQ35test")]
    [InlineData("0123456789abcdef0123456789abcdef01234567")]
    public void A_token_shaped_name_is_refused_and_never_repeated_or_logged(string pasted)
    {
        Assert.False(AgentToken.IsName(pasted));
        Assert.DoesNotContain(pasted, AgentToken.LogName(pasted), StringComparison.OrdinalIgnoreCase);
        foreach (var json in new[]
        {
            "{\"tokens\":[{\"name\":\"" + pasted + "\",\"agent\":\"copilot\"}]}",
            "{\"agents\":{\"copilot\":{\"account\":{\"source\":\"token\",\"name\":\"" + pasted + "\"}}}}",
        })
        {
            var (config, problems) = Config(json);
            Assert.False(config.Enabled);
            Assert.NotEmpty(problems);
            Assert.DoesNotContain(problems, p => p.Contains(pasted, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Theory]
    [InlineData("work")]
    [InlineData("spare.1")]
    [InlineData("work-ghp_notes")]
    [InlineData("skills")]
    [InlineData("copilot-work-account-2026-dev-box")]
    public void An_ordinary_name_is_still_a_name_and_is_logged_as_written(string name)
    {
        Assert.True(AgentToken.IsName(name));
        Assert.Equal(name, AgentToken.LogName(name));
    }

    [Fact]
    public void A_name_that_is_not_a_name_is_never_logged_as_written()
    {
        Assert.Equal("(no name)", AgentToken.LogName(null));
        Assert.DoesNotContain("a/b", AgentToken.LogName("a/b"));
        Assert.True(AgentToken.LogName(new string('a', 300)).Length <= 64);
    }
    [Fact]
    public void Worker_MCP_is_read_by_role_and_a_role_that_could_never_be_named_or_a_list_that_is_not_names_is_not_taken()
    {
        var (config, problems) = Config("""{"workerMcp":{"review":["github-mcp-server"," "],"bad role":["x"],"none":[]}}""");
        Assert.Equal(["github-mcp-server"], config.WorkerMcp["review"]);
        Assert.Empty(config.WorkerMcp["none"]);
        Assert.False(config.WorkerMcp.ContainsKey("bad role"));
        Assert.Contains(problems, p => p.StartsWith("launch.workerMcp.bad role"));
        Assert.Empty(LaunchConfig.Read(null).Config.WorkerMcp);

        var (off, why) = Config("""{"workerMcp":{"review":"github"}}""");
        Assert.False(off.Enabled);
        Assert.Contains(why, p => p.Contains("launch.workerMcp.review"));
    }

    [Fact]
    public void Nothing_is_approved_and_a_launch_that_does_not_say_allows_all_unless_ask_is_set()
    {
        var (config, problems) = LaunchConfig.Read(null);
        Assert.Empty(config.Workspaces);
        // Phase 1 (#7711): only the prompt mode defaults to allowAll; no folder is approved by it.
        Assert.Equal(("allowAll", "auto", "~/repos/wt", 10, 12), (config.Permissions, config.DefaultAgent, config.WorktreeRoot, config.WorktreeLimit, config.ResumeCount));
        Assert.True(config.Enabled);
        Assert.Empty(problems);

        var (asked, none) = Config("""{ "permissions": "ask" }""");
        Assert.Equal("ask", asked.Permissions);
        Assert.Empty(none);
    }

    [Fact]
    public void A_workspace_entry_that_is_wrong_is_left_out_and_a_section_that_is_wrong_turns_launching_off()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var (config, problems) = Config("""
            { "workspaces": [ "~/repos/a", { "path": "~/repos/b", "label": "B", "isolate": true }, { "path": "~/repos/c", "isolate": "yes" }, "relative/d", { "path": "~/repos/a2", "label": "a" } ],
              "agents": { "copilot": { "model": "gpt-6.1-sol", "models": ["gpt-6.1-sol", "claude-opus-5.5"] }, "gemini": {} } }
            """);
        Assert.Equal([("a", Path.Combine(home, "repos", "a"), false), ("B", Path.Combine(home, "repos", "b"), true), ($"a ({Path.Combine(home, "repos", "a2")})", Path.Combine(home, "repos", "a2"), false)],
            config.Workspaces.Select(w => (w.Label, w.Path, w.Isolate)));
        Assert.Contains(problems, p => p.Contains("isolate is not true or false"));
        Assert.Contains(problems, p => p.Contains("is not an absolute path"));
        Assert.Contains(problems, p => p.Contains("gemini"));
        Assert.Equal("gpt-6.1-sol", config.Agent("copilot").Model);
        Assert.True(config.Enabled);

        var (off, why) = Config("""{ "permissions": "always" }""");
        Assert.False(off.Enabled);
        Assert.Contains(why, p => p.EndsWith("launching is off", StringComparison.Ordinal));
        Assert.False(Config("""{ "worktrees": { "limit": 2.5 } }""").Item1.Enabled);
    }

    [Fact]
    public void Transfers_default_to_25_MiB_each_way_and_take_at_most_200_MiB()
    {
        Assert.Equal(new TransferConfig { Serve = true, Receive = true, MaxBytes = 25L << 20, MaxSourceBytes = 250L << 20 }, LaunchConfig.Read(null).Config.Transfer);

        var (config, problems) = Config("""{ "transfer": { "serve": false, "maxBytes": 209715200 } }""");
        Assert.Empty(problems);
        Assert.Equal((false, true, 200L << 20, 2000L << 20), (config.Transfer.Serve, config.Transfer.Receive, config.Transfer.MaxBytes, config.Transfer.MaxSourceBytes));

        // Over the ceiling, or a flag that is not a boolean: launching is off rather than guessed.
        Assert.False(Config("""{ "transfer": { "maxBytes": 209715201 } }""").Item1.Enabled);
        Assert.False(Config("""{ "transfer": { "serve": "no" } }""").Item1.Enabled);
    }

    // #5551 (Q5): 32 queued and 10 minutes by default; a setting may lower either, never raise it.
    [Fact]
    public void The_start_queue_defaults_to_32_launches_and_10_minutes_and_stays_within_those_caps()
    {
        var config = LaunchConfig.Read(null).Config;
        Assert.Equal((32, TimeSpan.FromMinutes(10)), (config.QueueMax, config.QueueWait));
        var (set, problems) = Config("""{ "queue": { "maxQueued": 4, "waitSeconds": 90 } }""");
        Assert.Empty(problems);
        Assert.Equal((4, TimeSpan.FromSeconds(90), true), (set.QueueMax, set.QueueWait, set.Enabled));
        foreach (var bad in new[] { """{ "maxQueued": 33 }""", """{ "maxQueued": 0 }""", """{ "waitSeconds": 601 }""", """{ "waitSeconds": 0 }""", "[]" })
        { Assert.False(Config($$"""{ "queue": {{bad}} }""").Item1.Enabled, bad); }
    }
}
