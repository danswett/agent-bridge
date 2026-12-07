using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using Xunit;

public sealed class HaFleetLaunchRefusalTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ha-fleet-refusal-" + Guid.NewGuid().ToString("N"));
    readonly Launcher launcher = new();
    static readonly FleetRoleLaunchPolicy Enabled = new() { Enabled = true, LeadRoles = ["quality-lead"] };

    static LaunchRequest Request(string? field = null, string? role = null) => new()
    {
        Request = Guid.NewGuid().ToString("D"),
        Agent = "copilot",
        Prompt = "synthetic prompt",
        Role = field == "role" ? role : null,
        CoordinatorRole = field == "coordinatorRole" ? role : null,
        SessionRole = field == "sessionRole" ? role : null,
    };

    [Theory]
    [InlineData("role", "builder")]
    [InlineData("role", "reviewer")]
    [InlineData("role", "quality-lead")]
    [InlineData("coordinatorRole", "quality-lead")]
    [InlineData("sessionRole", "one-shot")]
    public async Task Enabled_native_fleet_launch_refuses_the_HA_route_before_the_launcher_with_or_without_an_audit(string field, string role)
    {
        foreach (var audit in new AgentAuditLog?[] { null, new(folder) })
        {
            var result = await HaRunning.LaunchDelegate(launcher, audit, () => (Enabled, null))(Request(field, role), CancellationToken.None);

            RefusedAndPublished(result, "ha-fleet-launch-disabled");
            Assert.Contains("native", result.Reason);
            Assert.Equal(0, launcher.Calls);
        }
    }

    // HaConnector publishes only LaunchNote (the reason) as the card's note and the request's outcome note, never Code.
    static void RefusedAndPublished(LaunchResult result, string code)
    {
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Equal(code, result.Code);
        Assert.Contains(code, AgentBridge.HomeAssistant.HaConnector.LaunchNote(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task An_HA_resume_whose_fleet_provenance_cannot_be_read_is_refused_by_name_before_either_launcher(bool audited, bool unreadablePolicy)
    {
        launcher.LookupFails = true;
        var request = Request() with { Resume = "unrelated-unfinished-launch", Prompt = null };
        (FleetRoleLaunchPolicy, string?) policy = unreadablePolicy ? (FleetRoleLaunchPolicy.Off, "agents: unreadable") : (Enabled, null);

        var result = await HaRunning.LaunchDelegate(launcher, audited ? new(folder) : null, () => policy)(request, CancellationToken.None);

        RefusedAndPublished(result, "ha-fleet-launch-provenance-unavailable");
        Assert.Equal(0, launcher.Calls);
    }

    [Theory]
    [InlineData(false, "sessionRole", "one-shot")]
    [InlineData(false, "role", "builder")]
    [InlineData(true, null, null)]
    [InlineData(true, "role", "personal-tool")]
    [InlineData(true, "coordinatorRole", "personal-tool")]
    public async Task Disabled_native_fleet_launch_and_non_fleet_roles_keep_the_existing_HA_route(bool enabled, string? field, string? role)
    {
        var request = Request(field, role) with { Prompt = "SG Builder is only prompt text", FleetName = "SG Builder is only a label", DisplayRole = "builder" };
        var result = await HaRunning.LaunchDelegate(launcher, new(folder), () => (Enabled with { Enabled = enabled }, null))(request, CancellationToken.None);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal(1, launcher.Calls);
        Assert.Equal("home-assistant", launcher.Peer);
        Assert.Same(request, launcher.Request);
    }

    [Theory]
    [InlineData(true, null, null)]
    [InlineData(false, "one-shot", null)]
    [InlineData(false, "lead", null)]
    [InlineData(false, null, "quality-lead")]
    [InlineData(false, null, null)]
    public async Task An_HA_resume_uses_recorded_fleet_provenance_not_the_sessions_label(bool fleet, string? sessionRole, string? coordinatorRole)
    {
        launcher.Fleet = fleet;
        launcher.RecordedSessionRole = sessionRole;
        launcher.RecordedCoordinatorRole = coordinatorRole;
        var request = Request() with { Resume = "recorded-session", Prompt = null };
        var result = await HaRunning.LaunchDelegate(launcher, null, () => (Enabled, null))(request, CancellationToken.None);

        var refused = fleet || sessionRole is not null || coordinatorRole is not null;
        Assert.Equal(refused ? LaunchOutcome.Refused : LaunchOutcome.Started, result.Outcome);
        Assert.Equal(refused ? 0 : 1, launcher.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_HA_resume_recorded_as_fleet_after_admission_is_refused_at_dispatch(bool audited)
    {
        launcher.RecordedAtLookup = 2;   // a person's resume records a coordinator role while this request waits
        var request = Request() with { Resume = "recorded-session", Prompt = null };

        var result = await HaRunning.LaunchDelegate(launcher, audited ? new(folder) : null, () => (Enabled, null))(request, CancellationToken.None);

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Contains("ha-fleet-launch-disabled", result.Reason);
        Assert.Equal(0, launcher.Calls);
    }

    [Fact]
    public async Task Refusing_an_HA_fleet_request_does_not_disable_the_native_audited_launch_route()
    {
        var audit = new AgentAuditLog(folder);
        var request = Request("role", "builder");
        Assert.Equal(LaunchOutcome.Refused, (await HaRunning.LaunchDelegate(launcher, audit, () => (Enabled, null))(request, CancellationToken.None)).Outcome);

        var native = await GateLaunchAudit.LaunchAsync(launcher, request, "app", audit,
            new("local", "person-client", "person:fixture", null));

        Assert.Equal(LaunchOutcome.Started, native.Outcome);
        Assert.Equal(1, launcher.Calls);
        Assert.Equal("app", launcher.Peer);
    }

    [Fact]
    public async Task The_HA_refusal_reads_the_native_enable_flag_again_for_each_request()
    {
        var policy = Enabled with { Enabled = false };
        var launch = HaRunning.LaunchDelegate(launcher, null, () => (policy, null));
        Assert.Equal(LaunchOutcome.Started, (await launch(Request("sessionRole", "one-shot"), CancellationToken.None)).Outcome);
        policy = Enabled;

        Assert.Equal(LaunchOutcome.Refused, (await launch(Request("sessionRole", "one-shot"), CancellationToken.None)).Outcome);
        Assert.Equal(1, launcher.Calls);
    }

    [Fact]
    public async Task An_unwritable_HA_audit_cannot_bypass_the_native_fleet_launch_refusal()
    {
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, AgentAuditLog.FolderName), "not a directory");

        var result = await HaRunning.LaunchDelegate(launcher, new(folder), () => (Enabled, null))(Request("sessionRole", "one-shot"), CancellationToken.None);

        RefusedAndPublished(result, "ha-fleet-launch-disabled");
        Assert.Equal(0, launcher.Calls);
    }

    [Theory]
    [InlineData(false, "{ not json")]
    [InlineData(true, "{ not json")]
    [InlineData(false, """{"version":1,"agents":{"fleetRoleLaunch":false}}""")]
    [InlineData(true, """{"version":1,"agents":{"fleetRoleLaunch":false}}""")]
    public async Task Unreadable_policy_refuses_fleet_launches_but_preserves_non_fleet_HA_launches(bool audited, string broken)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, HostSettings.FileName);
        File.WriteAllText(path, """{"version":1,"agents":{"fleetRoleLaunch":{"enabled":true,"livePerMachine":6,"launchesPerCallerPerHour":3,"leadRoles":["quality-lead"]}}}""");
        var problems = new List<string>();
        var launch = HaRunning.LaunchDelegate(launcher, audited ? new(folder) : null, () => HaRunning.ReadRoleLaunch(folder, problems.Add));
        Assert.Equal(LaunchOutcome.Refused, (await launch(Request("sessionRole", "one-shot"), CancellationToken.None)).Outcome);
        File.WriteAllText(path, broken);

        var refused = await launch(Request("sessionRole", "one-shot"), CancellationToken.None);

        RefusedAndPublished(refused, "ha-fleet-launch-policy-unavailable");
        Assert.NotEmpty(problems);
        Assert.Equal(0, launcher.Calls);
        Assert.Equal(LaunchOutcome.Started, (await launch(Request(), CancellationToken.None)).Outcome);
        Assert.Equal(1, launcher.Calls);
    }

    public void Dispose()
    {
        if (Directory.Exists(folder)) { Directory.Delete(folder, true); }
    }

    sealed class Launcher : ISessionLauncher
    {
        public bool Available => true;
        public int Calls { get; private set; }
        public string? Peer { get; private set; }
        public LaunchRequest? Request { get; private set; }
        public bool Fleet { get; set; }
        public string? RecordedSessionRole { get; set; }
        public string? RecordedCoordinatorRole { get; set; }
        public bool LookupFails { get; set; }
        public int Lookups { get; private set; }
        public int? RecordedAtLookup { get; set; }
        // As LaunchProvenance does for unreadable provenance or any unfinished launch, including an unrelated one.
        public bool HasFleetLaunchProvenance(string session) => ++Lookups >= RecordedAtLookup || (LookupFails
            ? throw new InvalidOperationException("refused: an unfinished launch has no durable process binding")
            : session == "recorded-session" && (Fleet || SessionRoles.Known(RecordedSessionRole) is not null ||             RecordedCoordinatorRole is not null));
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default)
        {
            Calls++;
            Peer = peer;
            Request = request;
            return Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = "recorded-session" });
        }
        public async Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
            CancellationToken cancellationToken = default)
        {
            var complete = prepare(Guid.NewGuid());
            if (complete is null) { return new(LaunchOutcome.Refused, "audit unavailable"); }
            var result = await LaunchAsync(request, peer, cancellationToken);
            complete(result.Session!);
            return result;
        }
        public Task<LaunchResult> LaunchAuditedAsync(LaunchRequest request, string peer, Func<Guid, Action<string>?> prepare,
            Func<string?> dispatch, CancellationToken cancellationToken = default) => dispatch() is { } denied
            ? Task.FromResult(new LaunchResult(LaunchOutcome.Refused, denied)) : LaunchAuditedAsync(request, peer, prepare, cancellationToken);
    }
}
