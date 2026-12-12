using System.ComponentModel;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Transport;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class LaunchStartFailureTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;
    const string PrivateDetail = @"PRIVATE C:\secret\agent.exe prompt-text credential-value";
    // A launch here makes and removes a real git worktree: seconds of git on an idle machine and more on a loaded runner, which
    // no fake-time budget governs, so Patience timed it out under CI load (#6835). Bounded still, so a hang fails this test alone.
    static readonly TimeSpan GitPatience = TimeSpan.FromSeconds(90);

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Starter_failure_refunds_only_proven_no_start_and_unproved_following_survives_restart(bool published, bool followed, bool live)
    {
        Git(f.Root, "init", "-q", "-b", "main", app);
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "--allow-empty", "-m", "fixture");
        using var key = P256KeyPair.Generate();
        var accountingTime = new FakeTimeProvider(clock.GetUtcNow());
        var audit = new AgentAuditLog(Path.Combine(f.Root, "role-profile"), accountingTime, logged.Enqueue) { DeviceKey = key };
        var caller = new FleetRoleCaller(new("123", new('a', 32), "11111111-1111-4111-8111-111111111111",
            "AAAAAAAAAAAAAAAAAAAAAA", new(42, DateTimeOffset.UnixEpoch)), [], "Engineering", "");
        var policy = new FleetRoleLaunchPolicy { Enabled = true, LivePerMachine = 1,
            LaunchesPerCallerPerHour = 1, LeadRoles = ["Engineering"] };
        var launcher = Launcher(Config(c => c with { Workspaces = [new("App", app, true)] }), wait: followed ? TimeSpan.FromMilliseconds(200) : null,
            agentWorktreeCheck: (_, _, _) => null,
            starterOverride: published ? new FailingStarter(starter, new IOException(PrivateDetail), publish: true, follow: followed) : null);
        var sessions = new SessionService(source, new("machine", "fixture", "windows", "1"), launcher: launcher);
        FleetRoleLaunchAdapter Adapter() => new(launcher, sessions, audit, _ => new(caller, policy,
            new("123", new('a', 32), new HashSet<string>([new('a', 32)]), 0, 0), true), accountingTime,
            pid => live ? new(GrantProcessStatus.Live, new(pid, accountingTime.GetUtcNow())) : new(GrantProcessStatus.Unknown));
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"),
            Agent = "copilot", Workspace = "App", DisplayRole = "builder" };
        var failures = 0;
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        launcher.RequestFailed += _ => { failures++; failed.TrySetResult(); };
        if (followed) { starter.Registers = false; }
        else { starter.Throws = new IOException(PrivateDetail); }
        using (var adapter = Adapter())
        {
            var result = await adapter.LaunchAsync(request).WaitAsync(GitPatience);
            if (followed)
            {
                await failed.Task.WaitAsync(Patience);
                Assert.True(starter.Running(new(starter.Pids.Single(), accountingTime.GetUtcNow())));
            }
            Assert.True(result.Outcome == LaunchOutcome.Failed || followed && result.Outcome == LaunchOutcome.Unconfirmed, result.Reason);
            Assert.Equal(followed ? null : "processStartFailed", result.Code);
            Assert.Equal(followed ? 1 : 0, failures);
        }
        if (followed) { accountingTime.Advance(TimeSpan.FromHours(2)); }
        using var restarted = Adapter();
        var replay = await restarted.LaunchAsync(request).WaitAsync(Patience);
        if (published)
        {
            Assert.Equal(LaunchOutcome.Unconfirmed, replay.Outcome);
            Assert.Equal("cap", (await restarted.LaunchAsync(request with { Request = Guid.NewGuid().ToString("D") })).Reason);
            if (followed) { Assert.Single(starter.Specs); }
            return;
        }
        Assert.Equal((LaunchOutcome.Refused, "no-start"), (replay.Outcome, replay.Reason));
        starter.Throws = null;
        var next = await restarted.LaunchAsync(request with { Request = Guid.NewGuid().ToString("D") }).WaitAsync(GitPatience);
        Assert.Equal((LaunchOutcome.Started, (string?)null), (next.Outcome, next.Reason));
        Assert.Single(starter.Specs);
    }

    [Theory]
    [InlineData(2, "executableNotFound", "the launch executable was not found")]
    [InlineData(3, "pathNotFound", "a launch path was not found")]
    [InlineData(5, "accessDenied", "access to a launch resource was denied")]
    [InlineData(267, "pathNotFound", "a launch path was not found")]
    [InlineData(193, "processStartFailed", null)]
    [InlineData(-1, "executableNotFound", "the launch executable was not found")]
    [InlineData(-2, "pathNotFound", "a launch path was not found")]
    [InlineData(-3, "accessDenied", "access to a launch resource was denied")]
    [InlineData(-4, "processStartFailed", null)]
    public async Task Startup_failures_return_a_safe_cause_and_leave_no_session(int error, string code, string? detail)
    {
        Exception failure = error switch
        {
            -1 => new FileNotFoundException(PrivateDetail, PrivateDetail),
            -2 => new DirectoryNotFoundException(PrivateDetail),
            -3 => new UnauthorizedAccessException(PrivateDetail),
            -4 => new IOException(PrivateDetail),
            _ => new Win32Exception(error, PrivateDetail),
        };
        var failing = new FailingStarter(starter, failure);
        var credentials = new Credentials();
        var launcher = Launcher(Config(), starterOverride: failing, credentials: credentials);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App", Prompt = "prompt-text" };

        var result = await launcher.LaunchAsync(request, "fixture").WaitAsync(Patience);
        var replay = await launcher.LaunchAsync(request, "fixture").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.Equal(code, JsonSerializer.SerializeToElement(result, ProtocolJson.Options).GetProperty("code").GetString());
        Assert.Equal("Copilot couldn't be started" + (detail is null ? "" : ": " + detail), result.Reason);
        Assert.Equal(result, replay);
        Assert.Equal(1, failing.Attempts);
        Assert.Null(result.Session);
        Assert.Empty(launcher.LaunchedProcesses());
        Assert.Empty(launcher.PendingCopilotLaunches());
        Assert.Empty(source.Snapshot());
        Assert.Empty(starter.Specs);
        Assert.Equal((1, 0), (credentials.Abandoned, credentials.Bound));
        using var provenance = JsonDocument.Parse(File.ReadAllText(Path.Combine(f.Root, "profile", "launch-provenance.json")));
        Assert.Empty(provenance.RootElement.EnumerateObject());
        Assert.DoesNotContain(PrivateDetail, result.Reason);
        Assert.DoesNotContain(PrivateDetail, string.Join('\n', logged));
        Assert.Contains(logged, line => line.EndsWith("could not be started: code=" + code, StringComparison.Ordinal));
        Assert.Empty(screens.Typed);
    }

    [Fact]
    public async Task An_agent_replay_keeps_the_existing_failure_redaction()
    {
        const string principal = "agent:fixture/parent";
        var launcher = Launcher(Config());
        var failure = new LaunchResult(LaunchOutcome.Failed, "access to a launch resource was denied")
        {
            Code = "accessDenied",
            Launched = new() { Agent = "copilot", Cwd = app, Permissions = LaunchProtocol.Ask },
        };
        launcher.NamedLaunch = (_, _, _) => Task.FromResult(failure);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString(), FleetName = "fixture" };
        Assert.Equal(failure, await launcher.LaunchAsync(request, principal));

        var replay = launcher.ReplayAsync(request, principal);
        Assert.NotNull(replay);
        var redacted = await replay;

        Assert.Equal(LaunchOutcome.Failed, redacted.Outcome);
        Assert.False(JsonSerializer.SerializeToElement(redacted, ProtocolJson.Options).TryGetProperty("code", out _));
        Assert.Equal("the launch could not be completed; check details at the machine", redacted.Reason);
        Assert.Null(redacted.Launched!.Cwd);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task A_starter_failure_after_publication_removes_the_pending_identity()
    {
        var failing = new FailingStarter(starter, new IOException(PrivateDetail), publish: true);
        var launcher = Launcher(Config(), starterOverride: failing);
        var started = 0;
        launcher.SessionStarted += (_, _) => started++;

        var result = await launcher.LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "App" }, "fixture").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Failed, result.Outcome);
        Assert.Equal("processStartFailed", JsonSerializer.SerializeToElement(result, ProtocolJson.Options).GetProperty("code").GetString());
        Assert.Empty(launcher.PendingCopilotLaunches());
        Assert.Empty(launcher.LaunchedProcesses());
        Assert.Empty(source.Snapshot());
        Assert.Equal(0, started);
    }

    [Fact]
    public async Task A_success_keeps_the_same_start_spec_and_does_not_add_a_failure_code()
    {
        var result = await Launcher(Config()).LaunchAsync(
            new LaunchRequest { Request = Guid.NewGuid().ToString(), Agent = "copilot", Workspace = "API", Prompt = "go" }, "fixture").WaitAsync(Patience);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.False(JsonSerializer.SerializeToElement(result, ProtocolJson.Options).TryGetProperty("code", out _));
        Assert.Null(result.Reason);
        var spec = Assert.Single(starter.Specs);
        Assert.Equal((@"C:\fake\copilot.exe", api), (spec.Executable, spec.WorkingDirectory));
        Assert.Equal(["--session-id", result.Session!, "--banner", "-i", "go"], spec.Arguments);
        Assert.Equal(LaunchProtocol.Ask, result.Launched!.Permissions);
        Assert.Equal(result.Session, Assert.Single(source.Snapshot()).Id);
        Assert.Empty(screens.Typed);
    }

    sealed class FailingStarter(IAgentStarter planner, Exception failure, bool publish = false, bool follow = false) : IAgentStarter
    {
        public int Attempts;
        public string? Unavailable() => null;
        public string? CommandLine(StartSpec spec, out string? problem) => planner.CommandLine(spec, out problem);
        public Started Start(StartSpec spec) => throw failure;
        public Task<Started> StartAsync(StartSpec spec, Action<Started> register, SemaphoreSlim? creation = null)
        {
            Attempts++;
            if (follow) { return planner.StartAsync(spec, register, creation); }
            if (publish) { register(new Started(4242, DateTimeOffset.UtcNow)); }
            return Task.FromException<Started>(failure);
        }
        public bool Running(Started started) => !follow && publish;
    }

    sealed class Credentials : ILaunchCredentials
    {
        public int Bound, Abandoned;
        public string? Prepare(string session, string launchId, int depth) => "credential-fixture";
        public void Bind(string launchId, int processId, DateTimeOffset startedAt) => Bound++;
        public void Abandon(string launchId) => Abandoned++;
    }
}
