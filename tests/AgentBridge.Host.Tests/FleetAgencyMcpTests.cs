using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Restore;
using AgentBridge.Host.Core.Usage;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetAgencyMcpTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;
    const string Flags = "--profile-only --no-default-mcps --disable-builtin-mcps --no-aec";
    const string Empty = """[{"name":"fleet-base","mcps":[],"plugins":[]}]""";
    sealed class Credentials : ILaunchCredentials
    {
        public string Prepare(string session, string launchId, int depth) => "fixture-token";
        public string PrepareFleet(string session, string launchId) => "fixture-token";
        public void Bind(string launchId, int processId, DateTimeOffset startedAt) { }
        public void Abandon(string launchId) { }
    }
    sealed class Runner : ICommandRunner
    {
        public string Help = Flags, Profiles = Empty, Raw = "{}";
        public int Fail = -1;
        public readonly List<(string Directory, string[] Arguments)> Probes = [];
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, TimeSpan timeout, CancellationToken cancellationToken = default) =>
            Task.FromResult(new CommandResult(true, false, 0, "No profiles configured.\n"));
        public Task<CommandResult> RunAsync(string program, IReadOnlyList<string> arguments, string workingDirectory, TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            Probes.Add((workingDirectory, [.. arguments]));
            var output = arguments[0] == "copilot" ? Help : arguments[1] == "profiles" ? Profiles : Raw;
            return Task.FromResult(new CommandResult(true, false, Probes.Count - 1 == Fail ? 1 : 0,
                "\U0001F916 Agency fixture\n\U0001F4C1 Log directory: fixture\n" + output));
        }
    }
    void Repository()
    {
        locator.Installed["agency"] = @"C:\fake\agency.exe";
        Git(f.Root, "init", "-q", "-b", "main", app);
        File.WriteAllText(Path.Combine(app, "README.md"), "fixture\n");
        Git(app, "add", ".");
        Git(app, "-c", "user.name=t", "-c", "user.email=t@example.com", "commit", "-q", "-m", "fixture");
    }
    LaunchService Service(ICommandRunner runner, params string[] extras) =>
        Launcher(Config(c => c with
        {
            Workspaces = [new("App", app, true)],
            Agents = new Dictionary<string, AgentConfig> { ["agency"] = new() { ExtraArgs = extras } },
        }), agencyRunner: runner, credentials: new Credentials(), agentWorktreeCheck: (_, _, _) => null, statusFolder: Path.Combine(f.Root, "status"));
    static LaunchRequest Request(string? role = null) => new()
    {
        Request = Guid.NewGuid().ToString("D"), Agent = "agency", Workspace = "App", Prompt = "go", Role = role,
    };

    [Theory, InlineData(null, false), InlineData("review", true), InlineData("build", false)]
    public async Task Fleet_defaults_are_checked_in_the_final_tree_and_recorded_from_the_dispatched_plan(string? role, bool batch)
    {
        Repository();
        if (batch) { locator.Installed["agency"] = @"C:\fake\agency.cmd"; }
        var runner = new Runner();
        var service = Service(runner, "--no-ask-user");
        var request = Request(role);
        var result = await service.LaunchFleetAsync(request, "fleet:test", _ => _ => { });
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var spec = Assert.Single(starter.Specs);
        Assert.NotEqual(app, spec.WorkingDirectory);
        Assert.Equal("fleet-base", result.Launched!.Profile);
        Assert.Equal(["copilot", "--profile-only", "fleet-base"], spec.Arguments.Take(3));
        Assert.All(Flags.Split(' '), flag => Assert.Contains(flag, spec.Arguments));
        Assert.EndsWith("go", spec.Arguments.Last());
        Assert.Contains("Applied Agency profile: fleet-base", spec.Arguments.Last());
        Assert.Equal(3, runner.Probes.Count);
        Assert.All(runner.Probes, p => Assert.Equal(spec.WorkingDirectory, p.Directory));
        Assert.Equal(["config", "profiles", "--json", "--no-aec"], runner.Probes[1].Arguments);
        Assert.Equal(["config", "get", "profiles.fleet-base", "--no-aec"], runner.Probes[2].Arguments);
        Assert.Equal("fleet-base", Assert.Single(service.LaunchStatuses()).Profile);
        service.PublishAlias("fleet:test", Guid.NewGuid().ToString("D"), request, result);
        Assert.Equal("fleet-base", Assert.Single(Service(runner).LaunchStatuses()).Profile);
        Assert.Equal(result, await service.LaunchFleetAsync(request, "fleet:test", _ => _ => { }));
        Assert.Equal(3, runner.Probes.Count);
    }

    [Fact]
    public async Task An_empty_fleet_prompt_keeps_the_Agency_session_idle()
    {
        Repository();
        var request = Request() with { Prompt = "" };
        var result = await Service(new Runner()).LaunchFleetAsync(request, "fleet:test", _ => _ => { });
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal("fleet-base", result.Launched!.Profile);
        Assert.DoesNotContain("-i", Assert.Single(starter.Specs).Arguments);
    }

    [Theory]
    [InlineData("profiles", "[]")]
    [InlineData("profiles", "not-json")]
    [InlineData("profiles", """[{"name":"fleet-base","mcps":["private"],"plugins":[]}]""")]
    [InlineData("profiles", """[{"name":"fleet-base","name":"fleet-base","mcps":[],"plugins":[]}]""")]
    [InlineData("profiles", """[{"name":"fleet-base"}]""")]
    [InlineData("profiles", """[{"name":"fleet-base"},{"name":"fleet-base"}]""")]
    [InlineData("profiles", """[{"name":"fleet-base","mcps":[],"plugins":["private"]}]""")]
    [InlineData("raw", """{"mcps":{"servers":{"hidden":{}}}}""")]
    [InlineData("raw", "plugins: []")]
    [InlineData("raw", "")]
    [InlineData("raw", "not-json\n{}")]
    [InlineData("raw", "[]")]
    [InlineData("help", "--no-default-mcps --disable-builtin-mcps --no-aec")]
    [InlineData("help", "--profile-only --disable-builtin-mcps --no-aec")]
    [InlineData("help", "--profile-only --no-default-mcps --no-aec")]
    [InlineData("help", "--profile-only --no-default-mcps --disable-builtin-mcps")]
    public async Task Missing_malformed_nonempty_or_unsupported_policy_starts_no_agent(string field, string value)
    {
        Repository();
        var runner = new Runner();
        if (field == "profiles") { runner.Profiles = value; }
        else if (field == "raw") { runner.Raw = value; }
        else { runner.Help = value; }
        var result = await Service(runner).LaunchFleetAsync(Request(), "fleet:test", _ => _ => { });
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("fleet-base", result.Reason);
        Assert.Empty(starter.Specs);
    }

    [Theory, InlineData(0), InlineData(1), InlineData(2)]
    public async Task A_failed_probe_refuses_and_the_next_request_checks_fresh(int failed)
    {
        Repository();
        var runner = new Runner { Fail = failed };
        var service = Service(runner);
        Assert.Equal(LaunchOutcome.Refused, (await service.LaunchFleetAsync(Request(), "fleet:test", _ => _ => { })).Outcome);
        Assert.Empty(starter.Specs);
        runner.Fail = -1;
        Assert.Equal(LaunchOutcome.Started, (await service.LaunchFleetAsync(Request(), "fleet:test", _ => _ => { })).Outcome);
        Assert.Equal(failed + 4, runner.Probes.Count);
    }

    [Theory, InlineData("--mcp=private"), InlineData("--profile-only=private"), InlineData("--plugin"), InlineData("--")]
    public async Task Configured_extra_arguments_cannot_reintroduce_MCP_sources(string extra)
    {
        Repository();
        var result = await Service(new Runner(), extra).LaunchFleetAsync(Request(), "fleet:test", _ => _ => { });
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(starter.Specs);
    }

    [Fact]
    public async Task Agent_provenance_enforces_isolation_but_a_personal_role_name_does_not()
    {
        Repository();
        var runner = new Runner();
        var service = Service(runner);
        var personal = await service.LaunchAsync(Request("review"), "phone");
        Assert.Equal(LaunchOutcome.Started, personal.Outcome);
        Assert.Empty(runner.Probes);
        Assert.DoesNotContain("--no-default-mcps", Assert.Single(starter.Specs).Arguments);
        Assert.Equal(LaunchOutcome.Started, (await service.LaunchAsync(Request(), "agent:test/parent")).Outcome);
        Assert.Equal(3, runner.Probes.Count);
    }

    [Fact]
    public async Task A_runner_without_directory_support_fails_closed()
    {
        Repository();
        var result = await Service(agency).LaunchFleetAsync(Request(), "fleet:test", _ => _ => { });
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(starter.Specs);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Recorded_agent_provenance_keeps_resumes_isolated_and_idle(bool fleet)
    {
        Repository();
        const string id = "79797979-7979-4979-8979-797979797979";
        Resumable(id, app, "A worker");
        var path = Path.Combine(Directory.CreateDirectory(Path.Combine(f.Root, "profile")).FullName, "launch-provenance.json");
        File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(new Dictionary<Guid, object>
        {
            [Guid.NewGuid()] = new { session = id, process = new { id = 4242, startedAt = DateTimeOffset.UtcNow }, grant = "fleet" }
        }));
        var runner = new Runner();
        var service = Service(runner);
        var ask = new ResumeAsk(id, AgentKind.Copilot,
            new RestoreLaunch("agency", "App", null, "fleet-base", null, null, null, LaunchProtocol.Ask), "restore");
        var result = fleet ? await service.ResumeFleetAsync(ask) : await service.ResumeAsync(ask);
        Assert.True(result.Outcome == LaunchOutcome.Started, result.Reason);
        Assert.Equal(3, runner.Probes.Count);
        Assert.All(runner.Probes, p => Assert.Equal(app, p.Directory));
        Assert.Equal("fleet-base", result.Launched!.Profile);
        Assert.DoesNotContain("-i", Assert.Single(starter.Specs).Arguments);
    }
}
