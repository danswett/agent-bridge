using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class LaunchConsoleFlowTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    [Theory]
    [InlineData("launch")]
    [InlineData("fleet.resume")]
    [InlineData("reboot")]
    public async Task Launch_fleet_resume_and_reboot_restore_pin_the_pre_start_console_command(string route)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        const string id = "79797979-7979-4979-8979-797979797979";
        var config = Config(c => c with { ResumeCount = 0 });
        var commands = new ConsoleCommands(starter, new WindowsAgentStarter(config.HiddenConsole));
        var profile = Directory.CreateDirectory(Path.Combine(f.Root, "profile")).FullName;
        if (route != "launch") { Resumable(id, app, "An earlier session"); }
        if (route == "fleet.resume")
        {
            File.WriteAllText(Path.Combine(profile, "launch-provenance.json"), System.Text.Json.JsonSerializer.Serialize(
                new Dictionary<Guid, object> { [Guid.NewGuid()] = new { session = id, process = new { id = 4242, startedAt = DateTimeOffset.UtcNow.AddHours(-1) }, grant = "fleet" } },
                ProtocolJson.Options));
        }
        var launcher = Launcher(config, credentials: new AgentCredentials(profile, "machine"), starterOverride: commands);
        var settings = new RestoreLaunch("copilot", "App", null, null, null, null, null, LaunchProtocol.Ask);
        if (route == "reboot")
        {
            var record = Path.Combine(profile, RestoreFiles.FileName);
            RestoreFiles.Write(record, new RestoreFile
            {
                Boot = DateTimeOffset.UnixEpoch, Instance = "previous-run", Written = DateTimeOffset.UtcNow.AddMinutes(-5),
                Sessions = [new RestoreEntry { Id = id, Agent = AgentKind.Copilot, Cwd = app, Seen = DateTimeOffset.UtcNow.AddMinutes(-5), Launch = settings }],
            });
            await using var restore = new RestoreRecorder(source, new RestoreOptions
            {
                Path = record, Instance = "after-reboot", Ends = new NoSessionEnds(), Boot = new NewBoot(), Marks = source,
            });
            var notice = new TaskCompletionSource<RestoreNotice>(TaskCreationOptions.RunContinuationsAsynchronously);
            restore.NoticeReady += value => notice.TrySetResult(value);
            var resumer = new ForwardingResumer(launcher);
            restore.Restore(resumer);
            restore.Start();
            // Only the restore's own part is timed; the launch is awaited as the other routes await it (#9714).
            await resumer.Asked.Task.WaitAsync(Patience);
            Assert.Equal(LaunchOutcome.Started, (await resumer.Result.Task).Outcome);
            Assert.Equal(1, (await notice.Task.WaitAsync(Patience)).Restored);
        }
        else
        {
            var result = route == "fleet.resume"
                ? await launcher.ResumeFleetAsync(new ResumeAsk(id, AgentKind.Copilot, settings, "agent:machine/99999999-9999-4999-8999-999999999999"))
                : await launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture");
            Assert.Equal(LaunchOutcome.Started, result.Outcome);
        }

        var spec = Assert.Single(starter.Specs);
        // The pre-start command names the runtime copy a start uses, not the installation.
        var expected = WindowsCommandLine.For(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "conhost.exe"),
            ["-ForceNoHandoff", "--", SessionConsoleImage.Executable, "--session-console",
                "AgentBridge.SessionConsole.00000000000000000000000000000000"], out _)!.Value.CommandLine;
        Assert.Equal(expected, Assert.Single(commands.Checked));
        Assert.Equal(app, spec.WorkingDirectory);
        if (route != "launch") { Assert.Equal(["--session-id", id, "--banner"], spec.Arguments); }
        Assert.Empty(screens.Typed);
    }

    // Keep the production command planner; only process creation/liveness is faked.
    sealed class ConsoleCommands(IAgentStarter processes, IAgentStarter planner) : IAgentStarter
    {
        public readonly List<string> Checked = [];
        public string? Unavailable() => processes.Unavailable();
        public string? CommandLine(StartSpec spec, out string? problem)
        {
            var command = planner.CommandLine(spec, out problem);
            if (command is not null) { Checked.Add(command); }
            return command;
        }
        public Started Start(StartSpec spec) => processes.Start(spec);
        public Task<Started> StartAsync(StartSpec spec, Action<Started> register, SemaphoreSlim? creation = null) =>
            processes.StartAsync(spec, register, creation);
        public bool Running(Started started) => processes.Running(started);
        public bool? Owns(Started started, int processId) => processes.Owns(started, processId);
    }

    sealed class NoSessionEnds : ISessionEnds
    {
        public bool? Ended(AgentKind agent, string id) => false;
    }

    sealed class NewBoot : IBootClock
    {
        public DateTimeOffset Boot() => DateTimeOffset.UtcNow;
    }

    [Fact]
    public async Task An_unreadable_console_observed_after_start_is_not_reported_as_ready()
    {
        starter.AfterStart = started => screens.Unreadable = pid => pid == started.ProcessId;
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), follow: TimeSpan.FromMilliseconds(200));
        var result = await launcher.LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task Discovery_during_console_connection_completes_before_startup_even_while_console_sizing_is_blocked()
    {
        using var requested = new ManualResetEventSlim();
        using var releaseStart = new ManualResetEventSlim();
        var sizing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sized = new TaskCompletionSource<ConsoleWidth>(TaskCreationOptions.RunContinuationsAsynchronously);
        var scanning = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        var launcher = Launcher(Config());
        source.PendingCopilotLaunches = () => { requested.Set(); return launcher.PendingCopilotLaunches(); };
        starter.Registers = false;
        starter.Connecting = spec =>
        {
            var args = spec.Arguments.ToList();
            f.Processes.Run(AgentKind.Copilot, 4242, $"copilot --session-id {args[args.IndexOf("--session-id") + 1]}", DateTimeOffset.UtcNow);
            scanning.SetResult(Task.Run(() => source.RefreshAsync()));
            Assert.True(releaseStart.Wait(Patience));
            f.Processes.Exit(AgentKind.Copilot, 4242);
        };
        screens.Size = () => { sizing.TrySetResult(); return sized.Task; };
        var launch = Task.Run(() => launcher.LaunchAsync(new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture"));
        try
        {
            var scan = await scanning.Task.WaitAsync(Patience);
            Assert.True(requested.Wait(Patience));
            await scan.WaitAsync(Patience);
            Assert.Null(source.Held);
            Assert.Empty(source.Snapshot());
            releaseStart.Set();
            await sizing.Task.WaitAsync(Patience);
            Assert.Null(source.Held);
            Assert.Empty(source.Snapshot());
            starter.Exit(starter.Pids[0]);
            Assert.Empty(launcher.PendingCopilotLaunches());
        }
        finally
        {
            releaseStart.Set();
            sized.TrySetResult(new ConsoleWidth(100, null, false));
            if (starter.Specs.Count > 0) { starter.Exit(starter.Pids[0]); starter.Register(starter.Specs[0]); }
            await launch.WaitAsync(Patience);
        }
        Assert.Null(source.Held);
        Assert.Empty(launcher.PendingCopilotLaunches());
    }

    [Theory]
    [InlineData("copilot", 2)]
    [InlineData("agency", 2)]
    [InlineData("claude", 0)]
    public async Task Only_Copilot_launches_size_their_own_console_at_start_and_first_read(string agent, int attempts)
    {
        locator.Installed[agent] = @"C:\fake\agent.exe";
        var launcher = Launcher(Config());
        var result = await launcher.LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = agent, Workspace = "App" }, "fixture");

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var process = Assert.Single(launcher.LaunchedProcesses());
        Assert.Equal(attempts, screens.Sizes.Count);
        Assert.All(screens.Sizes, s => Assert.Equal((process.ProcessId, process.StartedAt, 100), s));
        Assert.Empty(screens.Typed);
    }

    // The launcher, seen from the restore (#9714): when the restore asks for the resume, and what the launch came to.
    sealed class ForwardingResumer(ISessionResumer inner) : ISessionResumer
    {
        public readonly TaskCompletionSource Asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource<LaunchResult> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<LaunchResult> ResumeAsync(ResumeAsk ask, CancellationToken cancellationToken = default)
        {
            Asked.TrySetResult();
            try
            {
                var result = await inner.ResumeAsync(ask, cancellationToken);
                Result.TrySetResult(result);
                return result;
            }
            catch (Exception e) { Result.TrySetException(e); throw; }
        }
    }
}
