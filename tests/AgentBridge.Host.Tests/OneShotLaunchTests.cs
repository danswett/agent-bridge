using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class OneShotLaunchTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;

    static LaunchRequest Request(bool oneShot = true, string? agent = "copilot", string? prompt = "Review this head", string? resume = null) =>
        JsonSerializer.Deserialize<LaunchRequest>(JsonSerializer.Serialize(new
        {
            request = Guid.NewGuid().ToString(), agent, prompt, resume, oneShot,
        }), ProtocolJson.Options)!;

    [Theory]
    [InlineData("missing")]
    [InlineData("asking")]
    [InlineData("permission")]
    public async Task A_transcript_only_start_stays_started_when_its_evidence_is_lost_before_exit(string evidence)
    {
        starter.Registers = false;
        screens.Rows = [];
        var events = "";
        starter.AfterStart = process =>
        {
            var args = starter.Specs[0].Arguments.ToList();
            events = f.CopilotSession(args[args.IndexOf("--session-id") + 1], null);
            Fixture.Append(events, Copilot.User("Review this head", 1).Replace(Copilot.At(1), process.StartedAt.ToString("O")));
        };
        var launcher = Launcher(Config(), statusFolder: Path.Combine(f.Root, "status"));
        var registered = 0;
        var failed = 0;
        launcher.RequestRegistered += (_, _) => Interlocked.Increment(ref registered);
        launcher.RequestFailed += _ => Interlocked.Increment(ref failed);
        var request = Request();
        var result = await launcher.LaunchAsync(request, "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        if (evidence == "missing") { File.Delete(events); }
        else if (evidence == "asking") { Fixture.Append(events, Copilot.ToolStart("question", "ask_user", new { message = "Which?" }, 2)); }
        else { Fixture.Append(events, Copilot.Event("permission.requested", new { requestId = "permission" }, 2)); }
        // A later trust screen makes the follower's removal observable without answering it.
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?"];
        await WaitAsync(() => Task.FromResult(launcher.TrustQuestions().Count == 1));
        starter.Exit(starter.Pids[0]);
        await WaitAsync(() => Task.FromResult(launcher.TrustQuestions().Count == 0));

        Assert.Equal("started", Assert.Single(launcher.LaunchStatuses()).Outcome);
        Assert.Equal(1, registered);
        Assert.Equal(0, failed);
        Assert.Equal(result, await launcher.LaunchAsync(request, "fixture").WaitAsync(Patience));
        Assert.Empty(source.Snapshot());
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task A_transcript_only_start_stays_pending_for_discovery_until_its_real_registration()
    {
        starter.Registers = false;
        screens.Rows = [];
        starter.AfterStart = process =>
        {
            var args = starter.Specs[0].Arguments.ToList();
            var events = f.CopilotSession(args[args.IndexOf("--session-id") + 1], null);
            Fixture.Append(events, Copilot.User("Review this head", 1).Replace(Copilot.At(1), process.StartedAt.ToString("O")));
            f.Processes.Run(AgentKind.Copilot, process.ProcessId, "copilot", process.StartedAt);
        };
        var launcher = Launcher(Config());
        source.PendingCopilotLaunches = launcher.PendingCopilotLaunches;
        var result = await launcher.LaunchAsync(Request(), "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(result.Session, Assert.Single(launcher.PendingCopilotLaunches()).SessionId);
        await source.RefreshAsync();
        Assert.Null(source.Held);
        Assert.Empty(source.Snapshot());

        starter.Register(Assert.Single(starter.Specs));
        await WaitAsync(async () => { await source.RefreshAsync(); return launcher.PendingCopilotLaunches().Count == 0; });
        Assert.NotNull(source.Get(result.Session!));
        starter.Exit(source.ProcessOf(result.Session!)!.Id);
        starter.Exit(starter.Pids[0]);
    }

    [Fact]
    public async Task One_shot_with_a_fleet_name_is_refused_before_starting_any_process()
    {
        var request = Request() with { FleetName = "SG Worker 1829" };
        starter.Registers = false;
        starter.ExitsAtOnce = true;
        var launcher = Launcher(Config(), wait: TimeSpan.FromSeconds(1), follow: TimeSpan.FromSeconds(2));
        launcher.NamedLaunch = new FleetLaunchNames(launcher, source, new FleetNames(f.Root),
            new RelayFleetRoster(), f.Root, logged.Enqueue).RunAsync;
        var result = await launcher.LaunchAsync(request, "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("fleetName", result.Reason);
        Assert.Contains("fleetName", LaunchProtocol.Check(request));
        Assert.Empty(starter.Specs);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_transcript_only_start_keeps_provenance_after_late_discovery_or_exit_and_resume(bool exited)
    {
        starter.Registers = false;
        screens.Rows = [];
        starter.AfterStart = process =>
        {
            var args = starter.Specs[0].Arguments.ToList();
            var events = f.CopilotSession(args[args.IndexOf("--session-id") + 1], null);
            Fixture.Append(events, Copilot.User("Review this head", 1).Replace(Copilot.At(1), process.StartedAt.ToString("O")));
            if (exited) { starter.Exit(process.ProcessId); }
            // Neither budget is under test. The follow's 2 s one ran out on a slow runner before the test's late Register, so the
            // record stayed bound to the launcher's process, never the agent's. The 1 s registration wait (#9364) could run out
            // before a loaded follow's first look decided the exited one-shot as started, answering unconfirmed.
            clock.Freeze();
        };
        var launcher = Launcher(Config(), wait: TimeSpan.FromSeconds(1), follow: TimeSpan.FromSeconds(2));
        var first = await launcher.LaunchAsync(Request() with { SessionRole = SessionRoles.OneShot }, "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Started, first.Outcome);
        if (!exited)
        {
            starter.Register(Assert.Single(starter.Specs));
            await WaitAsync(async () =>
            {
                await source.RefreshAsync();
                return launcher.SessionRoleOf(first.Session!, source.ProcessOf(first.Session!)) == SessionRoles.OneShot;
            });
            starter.Exit(source.ProcessOf(first.Session!)!.Id);
            starter.Exit(starter.Pids[0]);
        }
        await source.RefreshAsync();
        Resumable(first.Session!, app, "Finished one-shot");
        starter.AfterStart = null;
        starter.Registers = true;
        screens.Rows = CopilotReady;
        var reopened = Launcher(Config());

        var resumed = await reopened.LaunchAsync(new LaunchRequest
        { Request = Guid.NewGuid().ToString(), Resume = first.Session }, "fixture").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Started, resumed.Outcome);
        Assert.Equal(SessionRoles.OneShot, reopened.SessionRoleOf(first.Session!, source.ProcessOf(first.Session!)));
        Assert.Null(reopened.LaunchRole(first.Session!));
        starter.Exit(starter.Pids[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_one_shot_turn_starts_without_an_interactive_composer_even_if_it_already_exited(bool exited)
    {
        screens.Rows = [];
        starter.Registers = !exited;
        starter.AfterStart = process =>
        {
            var args = starter.Specs[0].Arguments.ToList();
            var id = args[args.IndexOf("--session-id") + 1];
            var events = f.CopilotSession(id, null);
            Fixture.Append(events, Copilot.User("Review this head", 1).Replace(Copilot.At(1), process.StartedAt.ToString("O")),
                Copilot.TurnStart(2).Replace(Copilot.At(2), process.StartedAt.ToString("O")),
                Copilot.TurnEnd(3).Replace(Copilot.At(3), process.StartedAt.ToString("O")));
            if (exited) { starter.Exit(process.ProcessId); }
        };
        var folder = Path.Combine(f.Root, "status");
        var launcher = Launcher(Config(), wait: TimeSpan.FromSeconds(1), follow: TimeSpan.FromSeconds(2), statusFolder: folder);
        var request = Request();
        var registered = new List<string>();
        launcher.RequestRegistered += (_, id) => registered.Add(id);

        var result = await launcher.LaunchAsync(request, "fixture").WaitAsync(Patience);
        var again = await launcher.LaunchAsync(request, "fixture").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(result, again);
        var spec = Assert.Single(starter.Specs);
        Assert.Contains("-p", spec.Arguments);
        Assert.Contains("--no-ask-user", spec.Arguments);
        Assert.DoesNotContain("-i", spec.Arguments);
        Assert.Equal("Review this head", spec.Arguments[^1]);
        Assert.True(JsonSerializer.SerializeToElement(result.Launched, ProtocolJson.Options).GetProperty("oneShot").GetBoolean());
        Assert.Equal(result.Session, Assert.Single(registered));
        Assert.Equal("started", Assert.Single(new LaunchStatusLedger(folder, _ => { }).Read()).Outcome);
        Assert.Empty(screens.Typed);
        if (exited)
        {
            await source.RefreshAsync();
            Assert.Empty(source.Snapshot());
            Assert.Empty(launcher.LaunchedProcesses());
            Assert.Equal("started", Assert.Single(launcher.LaunchStatuses()).Outcome);
        }
        else { starter.Exit(starter.Pids[0]); }
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("old")]
    [InlineData("asking")]
    [InlineData("permission")]
    public async Task An_exit_without_this_turns_unblocked_activity_is_not_a_successful_one_shot_launch(string evidence)
    {
        starter.Registers = false;
        starter.ExitsAtOnce = true;
        starter.AfterStart = process =>
        {
            if (evidence == "missing") { return; }
            var args = starter.Specs[0].Arguments.ToList();
            var events = f.CopilotSession(args[args.IndexOf("--session-id") + 1], null);
            Fixture.Append(events, Copilot.User("Review this head", 1).Replace(Copilot.At(1),
                (evidence == "old" ? process.StartedAt.AddMinutes(-1) : process.StartedAt).ToString("O")));
            if (evidence == "asking")
            {
                Fixture.Append(events, Copilot.ToolStart("question", "ask_user", new { message = "Which?" }, 2));
            }
            if (evidence == "permission")
            {
                Fixture.Append(events, JsonSerializer.Serialize(new { type = "permission.requested", data = new { requestId = "permission" } }));
            }
        };
        var launcher = Launcher(Config(), wait: TimeSpan.FromSeconds(1), follow: TimeSpan.FromSeconds(2));

        var result = await launcher.LaunchAsync(Request(), "fixture").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.Equal("failed", Assert.Single(launcher.LaunchStatuses()).Outcome);
    }

    [Fact]
    public async Task Configured_extra_arguments_cannot_override_one_shot_mode()
    {
        var config = Config(c => c with
        {
            Agents = new Dictionary<string, AgentConfig> { ["copilot"] = new() { ExtraArgs = ["--interactive", "continue"] } },
        });
        var launcher = Launcher(config, wait: TimeSpan.FromMilliseconds(100), follow: TimeSpan.FromMilliseconds(200));
        Assert.Null((await launcher.OptionsAsync()).Agents.Single(a => a.Id == "copilot").OneShot);
        var result = await launcher.LaunchAsync(Request(), "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("extraArgs", result.Reason);
        Assert.Empty(starter.Specs);
    }

    [Theory]
    [InlineData(null, "go", null)]
    [InlineData("agency", "go", null)]
    [InlineData("claude", "go", null)]
    [InlineData("codex", "go", null)]
    [InlineData("copilot", " ", null)]
    [InlineData("copilot", "go", "previous")]
    public async Task One_shot_is_only_for_an_explicit_new_Copilot_session_with_a_prompt(string? agent, string prompt, string? resume)
    {
        var request = Request(agent: agent, prompt: prompt, resume: resume);
        Assert.NotNull(LaunchProtocol.Check(request));
        var result = await Launcher(Config()).LaunchAsync(request, "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task An_ordinary_launch_stays_interactive_and_only_Copilot_advertises_one_shot()
    {
        locator.Installed["claude"] = @"C:\fake\claude.exe";
        var launcher = Launcher(Config());
        var result = await launcher.LaunchAsync(Request(oneShot: false), "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var args = Assert.Single(starter.Specs).Arguments;
        Assert.Contains("-i", args);
        Assert.DoesNotContain("-p", args);
        var options = JsonSerializer.SerializeToElement(await launcher.OptionsAsync(), ProtocolJson.Options);
        var agents = options.GetProperty("agents").EnumerateArray().ToArray();
        Assert.True(agents.Single(a => a.GetProperty("id").GetString() == "copilot").GetProperty("oneShot").GetBoolean());
        Assert.False(agents.Single(a => a.GetProperty("id").GetString() == "claude").TryGetProperty("oneShot", out _));
        starter.Exit(starter.Pids[0]);
    }

    [Fact]
    public async Task Transcript_activity_does_not_replace_interactive_readiness_without_the_opt_in()
    {
        screens.Rows = [];
        starter.AfterStart = process =>
        {
            var args = starter.Specs[0].Arguments.ToList();
            var events = f.CopilotSession(args[args.IndexOf("--session-id") + 1], null);
            Fixture.Append(events, Copilot.User("Review this head", 1).Replace(Copilot.At(1), process.StartedAt.ToString("O")));
        };
        var launcher = Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), follow: TimeSpan.FromMilliseconds(200));
        var result = await launcher.LaunchAsync(Request(oneShot: false), "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        starter.Exit(starter.Pids[0]);
    }

    [Fact]
    public async Task A_finished_turn_after_local_trust_is_not_failed_when_its_last_screen_still_asked()
    {
        starter.Registers = false;
        screens.Rows = ["Confirm folder trust", app, "Do you trust the files in this folder?"];
        var startedAt = DateTimeOffset.MinValue;
        starter.AfterStart = process => startedAt = process.StartedAt;
        var launcher = Launcher(Config(), wait: TimeSpan.FromSeconds(1), follow: TimeSpan.FromSeconds(2));
        var registered = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.RequestRegistered += (_, id) => registered.TrySetResult(id);
        launcher.RequestFailed += _ => failed.TrySetResult(true);
        var result = await launcher.LaunchAsync(Request(), "fixture").WaitAsync(Patience);
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Contains("trust", result.Reason);
        var args = Assert.Single(starter.Specs).Arguments.ToList();
        var id = args[args.IndexOf("--session-id") + 1];
        starter.Looking = () =>
        {
            starter.Looking = null;
            screens.Unreadable = _ => true;
            starter.Exit(starter.Pids[0]);
            var events = f.CopilotSession(id, null);
            Fixture.Append(events, Copilot.TurnStart(1).Replace(Copilot.At(1), startedAt.ToString("O")));
        };
        await Task.WhenAny(registered.Task, failed.Task).WaitAsync(Patience);
        Assert.True(registered.Task.IsCompletedSuccessfully);
        Assert.Equal(id, await registered.Task.WaitAsync(Patience));
        Assert.Equal("started", Assert.Single(launcher.LaunchStatuses()).Outcome);
        Assert.Empty(screens.Typed);
    }
}
