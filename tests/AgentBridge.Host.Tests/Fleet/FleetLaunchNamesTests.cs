using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetLaunchNamesTests : IDisposable
{
    readonly Fixture fixture = new();
    readonly FleetPublisherTests.Source source = new();
    readonly Launcher launcher = new();
    readonly Roster roster = new();
    readonly List<string> logs = [];
    readonly FleetNames names;
    readonly FleetLaunchNames policy;
    string Config => Path.Combine(fixture.Root, HostSettings.FileName);
    public FleetLaunchNamesTests()
    {
        source.Sessions.Clear();
        source.Binding = _ => new(42, Fixture.T0);
        names = new(fixture.Root);
        policy = new(launcher, source, names, roster, fixture.Root, logs.Add);
    }
    public void Dispose() => fixture.Dispose();
    // Owner P0 (Dec 13 19:05): a live session published under the title a person gave it holds that name for a named launch too.
    [Fact]
    public async Task A_named_launch_is_refused_a_name_a_live_session_is_published_under_by_its_title()
    {
        source.Sessions.Add(FleetPublisherTests.NewSession(1) with { NamedTitle = "SG Quality Lead" });

        var result = await policy.RunAsync(Ask("SG Quality Lead"), "fixture", Start);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("already held", result.Reason);
        Assert.Single(source.Sessions);
    }

    static LaunchRequest Ask(string name = "SG Builder 1829") => new() { Request = Guid.NewGuid().ToString(), FleetName = name, Prompt = "private prompt" };
    Task<LaunchResult> Start()
    {
        var session = FleetPublisherTests.NewSession(source.Sessions.Count + 1);
        source.Sessions.Add(session);
        return Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = session.Id });
    }

    [Theory]
    [InlineData("SG Chief of Staff")]
    [InlineData("SG Engineering Lead")]
    [InlineData("SG Quality Lead")]
    [InlineData("SG Product Lead")]
    [InlineData("SG Creative Lead")]
    [InlineData("SG Migration Lead")]
    [InlineData("SG SRE Lead")]
    [InlineData("SG Reviewer A")]
    [InlineData("SG Reviewer Z")]
    [InlineData("SG Builder 1")]
    [InlineData("SG Worker 9999", true)]
    [InlineData("SG Worker 1", false, "/* config */{}")]
    [InlineData("SG Worker 1", false, """{/* config */"fleetNames":{"launchRule":"on"}}""")]
    [InlineData("SG Worker 1", false, """{"other":true,}""")]
    [InlineData("SG Worker 1", false, """{"fleetNames":{"launchRule":"on",},}""")]
    [InlineData("Build api-fix (review)+1")]
    [InlineData("SG Builder roster-identity-1 Chief")]
    [InlineData("SG Builder 10000")]
    [InlineData("SG Reviewer AA")]
    [InlineData("sg Quality Lead")]
    public async Task A_new_launch_publishes_only_its_explicit_name_and_logs_the_caller_without_prompt_text(string name, bool unreadable = false, string? json = null)
    {
        if (json is not null) { File.WriteAllText(Config, json); }
        roster.Unreadable = unreadable;
        var result = await policy.RunAsync(Ask(name), "fixture-principal", Start);
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        JsonElement record = default;
        await new FleetPublisher(source, "fixture", names.Get).PublishAsync((r, _) => { record = r; return Task.CompletedTask; });
        Assert.Equal(name, Assert.Single(record.GetProperty("sessions").EnumerateArray()).GetProperty("name").GetString());
        Assert.Equal(unreadable ? 2 : 1, logs.Count);
        var log = logs[^1];
        Assert.Contains(result.Session!, log);
        Assert.Contains("fixture-principal", log);
        Assert.Contains(name, log);
        Assert.DoesNotContain("private", log);
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad/name")]
    [InlineData("bad:name")]
    [InlineData("   ")]
    [InlineData("12345678901234567890123456789012345678901234567890123456789012345")]
    [InlineData(" SG Quality Lead")]
    [InlineData("SG Quality Lead\n")]
    public async Task Invalid_or_unbounded_names_never_start_a_session(string name)
    {
        Assert.Equal(LaunchOutcome.Refused, (await policy.RunAsync(Ask(name), "fixture", Start)).Outcome);
        Assert.Empty(source.Sessions);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_live_local_or_account_duplicate_is_refused_without_replacing_its_name(bool remote)
    {
        if (remote) { roster.Machines = [new("fixture", true, [new("unused", "SG Builder 1829", "idle", DateTimeOffset.UtcNow)])]; }
        else
        {
            await Start();
            names.Rename(source, JsonSerializer.SerializeToElement(new { id = source.Sessions[0].Id, name = "SG Builder 1829" }));
        }
        var before = source.Sessions.Count;
        Assert.Contains("already", (await policy.RunAsync(Ask(), "fixture", Start)).Reason);
        Assert.Equal(before, source.Sessions.Count);
    }

    [Theory]
    [InlineData("""{"fleetNames":{"launchRule":"off"}}""", false)]
    [InlineData("""{/* config */"fleetNames":{"launchRule":"off"}}""", false)]
    [InlineData("""{"fleetNames":{"launchRule":"off",},}""", false)]
    [InlineData("""{"fleetNames":{"launchRule":"unknown"}}""")]
    [InlineData("""{"fleetNames":{"launchRule":null}}""")]
    [InlineData("""{"fleetNames":false}""")]
    [InlineData("broken")]
    public async Task Off_or_unreadable_policy_refuses_named_launches_on_every_fresh_read(string json, bool invalid = true)
    {
        File.WriteAllText(Config, "{}");
        Assert.Equal(LaunchOutcome.Started, (await policy.RunAsync(Ask(), "fixture", Start)).Outcome);
        File.WriteAllText(Config, json);
        Assert.Equal(LaunchOutcome.Refused, (await policy.RunAsync(Ask("SG Worker 1"), "fixture", Start)).Outcome);
        var count = logs.Count;
        Assert.Equal(LaunchOutcome.Refused, (await policy.RunAsync(Ask("SG Worker 2"), "fixture", Start)).Outcome);
        Assert.Equal(count, logs.Count);
        Assert.Equal(invalid ? 2 : 1, logs.Count);
        Assert.Single(source.Sessions);
    }

    [Theory]
    [InlineData("utf8", null)]
    [InlineData("utf8", "on")]
    [InlineData("utf8", "off")]
    [InlineData("utf16", null)]
    [InlineData("utf16", "on")]
    [InlineData("utf16", "off")]
    [InlineData("utf16be", null)]
    [InlineData("utf16be", "on")]
    [InlineData("utf16be", "off")]
    [InlineData("utf32", null)]
    [InlineData("utf32", "on")]
    [InlineData("utf32", "off")]
    [InlineData("utf32be", null)]
    [InlineData("utf32be", "on")]
    [InlineData("utf32be", "off")]
    public async Task Bom_configurations_accepted_by_the_host_preserve_the_launch_rule(string encoding, string? rule)
    {
        var textEncoding = encoding switch
        {
            "utf8" => new UTF8Encoding(true),
            "utf16" => Encoding.Unicode,
            "utf16be" => Encoding.BigEndianUnicode,
            "utf32" => Encoding.UTF32,
            "utf32be" => new UTF32Encoding(true, true),
            _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
        };
        var json = rule is null ? "{}" : JsonSerializer.Serialize(new { fleetNames = new { launchRule = rule } });
        File.WriteAllText(Config, json, textEncoding);
        Assert.Null(HostSettings.Load(fixture.Root).Problem);
        var result = await policy.RunAsync(Ask(), "fixture", Start);
        Assert.Equal(rule == "off" ? LaunchOutcome.Refused : LaunchOutcome.Started, result.Outcome);
        Assert.Equal(rule == "off" ? 0 : 1, source.Sessions.Count);
        Assert.Equal(rule == "off" ? 0 : 1, logs.Count);
    }

    [Fact]
    public async Task An_existing_session_returned_by_the_launcher_is_not_named()
    {
        var old = await Start();
        var result = await policy.RunAsync(Ask(), "fixture", () => Task.FromResult(old));
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Null(names.Get(old.Session!));
    }

    [Fact]
    public async Task Name_availability_is_read_from_the_registry_fresh_never_from_the_shared_read()
    {
        var request = Ask();
        await policy.RunAsync(request, "fixture", async () =>
        {
            var started = await Start();
            launcher.Register(Guid.Parse(request.Request), started.Session!);
            return started;
        });
        Assert.NotEmpty(roster.Fresh);
        Assert.All(roster.Fresh, Assert.True);
    }

    [Fact]
    public async Task A_durable_write_failure_does_not_claim_that_a_started_session_was_refused()
    {
        Directory.CreateDirectory(Path.Combine(fixture.Root, FleetNames.FileName));
        var request = Ask();
        var result = await policy.RunAsync(request, "fixture", async () =>
        {
            var started = await Start();
            launcher.Register(Guid.Parse(request.Request), started.Session!);
            return started;
        });
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Single(source.Sessions);
        Assert.Null(names.Get(source.Sessions[0].Id));
        Assert.Contains(logs, line => line.Contains("not saved", StringComparison.Ordinal));
        Assert.Null(await PublishedName());
    }

    async Task<string?> PublishedName()
    {
        JsonElement record = default;
        await new FleetPublisher(source, "fixture", names.Get, fixture.Time).PublishAsync((r, _) => { record = r; return Task.CompletedTask; },
            relaySupportsSessionRole: true, relaySupportsDisplayRole: true);
        var row = Assert.Single(record.GetProperty("sessions").EnumerateArray());
        Assert.False(row.TryGetProperty("sessionRole", out _));
        Assert.False(row.TryGetProperty("displayRole", out _));
        if (names.Get(source.Sessions[0].Id) is { } label)
        {
            Assert.False(FleetSessionMatch.Matches(new(row.GetProperty("node").GetString()!, label, "idle", Fixture.T0), label));
        }
        return row.TryGetProperty("name", out var name) ? name.GetString() : null;
    }

    [Theory]
    [InlineData("Person override")]
    [InlineData("")]
    public async Task A_person_rename_or_clear_before_registration_wins_without_a_capture_failure(string name)
    {
        var request = Ask();
        var result = await policy.RunAsync(request, "fixture", async () =>
        {
            var started = await Start();
            names.Rename(source, JsonSerializer.SerializeToElement(new { id = started.Session, name }));
            launcher.Register(Guid.Parse(request.Request), started.Session!);
            return started;
        });
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(name.Length == 0 ? null : name, await PublishedName());
        Assert.DoesNotContain(logs, line => line.Contains("not saved", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("request")]
    [InlineData("session")]
    [InlineData("process")]
    [InlineData("missing")]
    public async Task Capture_requires_the_exact_registered_request_session_and_process(string mismatch)
    {
        var request = Ask();
        var key = Guid.Parse(request.Request);
        var process = new SessionProcess(42, Fixture.T0);
        launcher.Binding = (r, id, p) => r == (mismatch == "request" ? Guid.NewGuid() : key)
            && id == (mismatch == "session" ? "another-session" : source.Sessions[0].Id)
            && p == (mismatch == "process" ? process with { StartedAt = Fixture.T0.AddSeconds(1) } : process)
            && mismatch != "missing";
        var result = await policy.RunAsync(request, "fixture", async () =>
        {
            var started = await Start();
            Assert.Null(await PublishedName());
            launcher.Register(key, started.Session!);
            return started;
        });
        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Null(await PublishedName());
        Assert.Contains(logs, line => line.Contains("not saved", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unconfirmed_launch_reserves_its_name_until_registration_or_proven_failure(bool failed)
    {
        var request = Ask();
        await policy.RunAsync(request, "fixture", () => Task.FromResult(new LaunchResult(LaunchOutcome.Unconfirmed)));
        launcher.Fail(Guid.NewGuid());
        Assert.Contains("already", (await policy.RunAsync(Ask(), "fixture", Start)).Reason);
        if (failed) { launcher.Fail(Guid.Parse(request.Request)); launcher.Fail(Guid.Parse(request.Request)); }
        var late = await Start();
        launcher.Register(Guid.Parse(request.Request), late.Session!);
        Assert.Equal(failed ? null : "SG Builder 1829", names.Get(late.Session!));
    }

    sealed class Roster : IFleetRoster
    {
        public IReadOnlyList<FleetMachine> Machines = [];
        public bool Unreadable;
        public List<bool> Fresh { get; } = [];
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) { Fresh.Add(RegistryReads.FreshRequested); return Read(); }
        Task<IReadOnlyList<FleetMachine>> Read() =>  Unreadable ? throw new System.Net.WebSockets.WebSocketException() : Task.FromResult(Machines);
    }
    sealed class Launcher : ISessionLauncher
    {
        public Func<Guid, string, SessionProcess?, bool> Binding = (_, _, _) => true;
        public bool RegisteredLaunch(Guid request, string session, SessionProcess? process) => Binding(request, session, process);
        public bool Available => true;
        public event Action<Guid, string>? RequestRegistered;
        public event Action<Guid>? RequestFailed;
        public void Fail(Guid request) => RequestFailed?.Invoke(request);
        public void Register(Guid request, string id) => RequestRegistered?.Invoke(request, id);
        public Task<LaunchOptions> OptionsAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken ct) => throw new NotSupportedException();
    }
}
