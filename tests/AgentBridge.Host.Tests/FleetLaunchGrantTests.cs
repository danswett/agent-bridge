using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Cli;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class FleetLaunchGrantTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-fleet-grant-").FullName;
    static readonly DateTimeOffset Now = new(2026, 11, 17, 0, 0, 0, TimeSpan.Zero);
    static readonly ProcessAncestry Outside = new([new PeerProcess(123, Now, "pwsh.exe")], true);
    static AgentCredential Script => AgentCredential.Script("fixture", "machine", "dispatcher", Now) with { FleetLaunch = true };
    static LaunchRequest Request => new() { Request = Guid.NewGuid().ToString("D"), Agent = "claude",
        Workspace = "workers", Permissions = LaunchProtocol.AllowAll };
    // The app's press: the host's confirmation for this action and script on this connection, sent back with the name.
    static JsonElement Press(AgentCredentials store, string op, IProtocolChannel on, string name = "dispatcher") =>
        JsonSerializer.SerializeToElement(new { name, confirm = store.IssueScriptConfirmation(op, name, on) });
    void Config(string workspace = "workers", bool isolate = true, bool fleetLaunch = true) => File.WriteAllText(Path.Combine(folder, HostSettings.FileName),
        JsonSerializer.Serialize(new { agents = new { enabled = true, fleetLaunch = new { enabled = fleetLaunch }, fleet = new { workspaces = new[] { workspace } } },
            launch = new { workspaces = new[] { new { label = "workers", path = folder, isolate } } } }));
    public void Dispose() => Directory.Delete(folder, true);

    [Fact]
    public void allowAll_is_allowed_only_in_a_ticked_isolated_workspace()
    {
        var grant = new FleetLaunchGrant(folder);
        Config();
        Assert.Null(grant.CheckLaunch(Script, Outside, Request));
        Config("elsewhere");
        Assert.Contains("ticked", grant.CheckLaunch(Script, Outside, Request));
        Config(isolate: false);
        Assert.Contains("isolated", grant.CheckLaunch(Script, Outside, Request));
        Config();
        Assert.Contains("listed", grant.CheckLaunch(Script, Outside, Request with { Workspace = "unknown" }));
    }

    // #2770: the route is a config switch, off by default, set only by the owner in config.json: with it off a launch is refused whatever else is right.
    [Fact]
    public void The_fleet_launch_route_is_off_until_the_owner_sets_agents_fleetLaunch_enabled()
    {
        var grant = new FleetLaunchGrant(folder);
        Config(fleetLaunch: false);
        Assert.Contains("fleetLaunch", grant.CheckLaunch(Script, Outside, Request));
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{"agents":{"enabled":true,"fleet":{"workspaces":["workers"]}}}""");
        Assert.Contains("fleetLaunch", grant.CheckLaunch(Script, Outside, Request));
        Config();
        Assert.Null(grant.CheckLaunch(Script, Outside, Request));
    }

    [Fact]
    public void A_launch_is_refused_when_the_fleet_grant_is_off_with_no_fallback()
    {
        Config();
        var grant = new FleetLaunchGrant(folder);
        Assert.Contains("off", grant.CheckGrant(Script with { FleetLaunch = false }));
        Assert.Contains("off", grant.CheckLaunch(Script with { FleetLaunch = false }, Outside, Request));
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName), """{"agents":{"enabled":true,"fleet":{"workspaces":true}}}""");
        Assert.NotNull(grant.CheckLaunch(Script, Outside, Request));
    }

    [Fact]
    public void Partial_agent_ancestry_wider_scope_and_unsafe_request_shapes_are_refused()
    {
        Config();
        var grant = new FleetLaunchGrant(folder);
        Assert.NotNull(grant.CheckLaunch(Script, Outside with { Complete = false }, Request));
        Assert.NotNull(grant.CheckLaunch(Script, new([new PeerProcess(123, Now, "copilot.exe")], true), Request));
        Assert.NotNull(grant.CheckLaunch(Script with { Scope = AgentProtocol.ScopeReadReplyLaunch }, Outside, Request));
        foreach (var request in new[] { Request with { Resume = "existing" }, Request with { Profile = "override" },
            Request with { Attachments = [new AttachmentRef { Id = Guid.NewGuid().ToString("D") }] } })
        { Assert.NotNull(grant.CheckLaunch(Script, Outside, request)); }
    }

    [Fact]
    public void Only_the_owner_grants_fleet_and_workers_receive_reply_but_never_launch_scope()
    {
        Config();
        var store = new AgentCredentials(folder, "machine");
        var (script, _) = store.MintScript("dispatcher");
        var channel = new Channel();
        var data = JsonSerializer.SerializeToElement(new { name = "dispatcher" });
        var owner = new FixedCallerGuard(new(CallerKind.HostCli, "fixture owner"));
        var app = new FixedCallerGuard(new(CallerKind.App, "fixture app"));
        Assert.Throws<InvalidOperationException>(() => ScriptCredentialCommands.Handle(channel, "scripts.grant-fleet", data,
            new FixedCallerGuard(new(CallerKind.Agent, "fixture agent")), store, new AgentAuditLog(folder)));
        // The terminal no longer grants it (P3); only the app's press with the host's confirmation does.
        Assert.Throws<InvalidOperationException>(() => ScriptCredentialCommands.Handle(channel, "scripts.grant-fleet", Press(store, "scripts.grant-fleet", channel),
            owner, store, new AgentAuditLog(folder)));
        ScriptCredentialCommands.Handle(channel, "scripts.grant-fleet", Press(store, "scripts.grant-fleet", channel), app, store, new AgentAuditLog(folder));
        store.Accept(channel, script);
        Assert.True(store.Of(channel)!.FleetLaunch);
        var restarted = new AgentCredentials(folder, "machine");
        restarted.Accept(channel, script);
        Assert.True(restarted.Of(channel)!.FleetLaunch);
        var token = store.PrepareFleet("worker", "launch");
        var worker = store.Check(token, new([new PeerProcess(124, Now, "claude.exe")], true));
        Assert.Null(worker.Accepted); // Unbound tokens must not authenticate.
        store.Bind("launch", 124, Now);
        var accepted = Assert.IsType<AgentCredential>(store.Check(token, new([new PeerProcess(124, Now, "claude.exe")], true)).Accepted);
        Assert.Equal(AgentProtocol.ScopeReadReply, accepted.Scope);
        Assert.Equal(1, accepted.Depth);
        Assert.False(accepted.FleetLaunch);
        var untick = new Channel();
        ScriptCredentialCommands.Handle(untick, "scripts.revoke-fleet", Press(store, "scripts.revoke-fleet", untick), app, store, new AgentAuditLog(folder));
        Assert.False(store.Of(channel)!.FleetLaunch);
    }

    // Phase 1 (owner, Dec 13 16:24): an ungranted dispatch takes any approved workspace, plain or isolated, still at its approved path,
    // and refuses with a fixed code the sender can show; a grant's dispatch still needs an isolated one.
    [Fact]
    public void An_ungranted_dispatch_takes_a_plain_approved_workspace_and_refuses_with_fixed_codes()
    {
        Config(isolate: false);
        var grant = new FleetLaunchGrant(folder);
        var actual = HostSettings.Load(folder).Settings.Launch;
        Assert.NotNull(grant.CheckDispatch(actual, Request));
        Assert.Null(grant.CheckUngrantedDispatch(actual, Request));
        // #9067: an unlisted name is unknown; an existing folder by full path outside the list dispatches.
        Assert.Equal("workspace-unknown", grant.CheckUngrantedDispatch(actual, Request with { Workspace = "other" }));
        Assert.Null(grant.CheckUngrantedDispatch(actual, Request with { Workspace = Path.GetTempPath() }));
        Assert.Equal("workspace-unknown", grant.CheckUngrantedDispatch(actual, Request with { Workspace = Path.Combine(folder, "missing") }));
        Assert.Equal("workspace-unknown", FleetGrantLaunch.Reason(new(LaunchOutcome.Refused, "workspace-unknown")));
        Assert.Equal("workspace", grant.CheckUngrantedDispatch(actual with { Workspaces = [new("workers", Path.GetTempPath(), false)] }, Request));
        Assert.Equal("workspace", grant.CheckUngrantedDispatch(actual with { Workspaces = [new("workers", folder, true)] }, Request));
        Assert.Contains("workspace", FleetLaunchCommands.Reasons);
        Assert.Equal("workspace", FleetGrantLaunch.Reason(new(LaunchOutcome.Refused, "workspace")));
    }

    [Fact]
    public void An_unconfirmed_launch_carries_its_own_code_and_policy_stays_a_refusal()
    {
        Assert.Equal("target-not-ready", FleetGrantLaunch.Reason(new(LaunchOutcome.Unconfirmed, "Copilot started, but its window was not seen ready") { Code = "target-not-ready" }));
        Assert.Equal("target-not-registered", FleetGrantLaunch.Reason(new(LaunchOutcome.Unconfirmed, "Copilot started, but its session had not appeared") { Code = "target-not-registered" }));
        Assert.Equal("unconfirmed", FleetGrantLaunch.Reason(new(LaunchOutcome.Unconfirmed, "session started, but its fleet name was not saved")));
        Assert.Equal("policy", FleetGrantLaunch.Reason(new(LaunchOutcome.Refused, "some gate said no")));
        // #9088: a refused Copilot account check keeps its own code on the receipt, and the CLI accepts it.
        Assert.Equal("copilot-account", FleetGrantLaunch.Reason(new(LaunchOutcome.Refused, "COPILOT_GITHUB_TOKEN on Lab was rejected by GitHub (401)") { Code = "copilot-account" }));
        Assert.Contains("copilot-account", FleetLaunchCommands.Reasons);
    }

    [Theory]
    [InlineData(LaunchOutcome.Refused, "start-failed")]
    [InlineData(LaunchOutcome.Refused, "credential")]
    [InlineData(LaunchOutcome.Refused, "kill-switch")]
    [InlineData(LaunchOutcome.Refused, "workspace")]
    [InlineData(LaunchOutcome.Refused, "bad-argument")]
    public void A_launch_service_refusal_carries_its_own_fixed_code_not_its_text(LaunchOutcome outcome, string code) =>
        Assert.Equal(code, FleetGrantLaunch.Reason(new(outcome, "free text a receipt cannot carry") { Code = code }));

    [Fact]
    public void A_busy_result_is_busy_and_a_code_outside_the_service_codes_is_not_passed_on()
    {
        Assert.Equal("busy", FleetGrantLaunch.Reason(new(LaunchOutcome.Busy, "Held: a launch in Audit is waiting on its question")));
        Assert.Equal("queue-full", FleetGrantLaunch.Reason(new(LaunchOutcome.Busy, "queue-full")));
        Assert.Equal("policy", FleetGrantLaunch.Reason(new(LaunchOutcome.Refused, "some gate said no") { Code = "made-up-code" }));
        Assert.Equal("policy", FleetGrantLaunch.Reason(new(LaunchOutcome.Refused, "some gate said no") { Code = "busy" }));
        Assert.Equal("audit-unavailable", FleetGrantLaunch.Reason(new(LaunchOutcome.Refused, "the launch audit could not be written durably")));
        Assert.Equal("start-failed", FleetGrantLaunch.Reason(new(LaunchOutcome.Failed, "Access is denied.") { Code = "accessDenied" }));
        Assert.Equal("start-failed", FleetGrantLaunch.Reason(new(LaunchOutcome.Failed, "Copilot in Audit closed before it started")));
        Assert.Equal("queue-timeout", FleetGrantLaunch.Reason(new(LaunchOutcome.Failed, "queue-timeout") { Code = "queue-timeout" }));
    }

    [Fact]
    public void The_active_dispatch_workspace_must_match_current_approval()
    {
        Config();
        var grant = new FleetLaunchGrant(folder);
        var actual = HostSettings.Load(folder).Settings.Launch;
        Assert.Null(grant.CheckDispatch(actual, Request));
        Assert.NotNull(grant.CheckDispatch(actual with { Workspaces = [new("workers", Path.GetTempPath(), true)] }, Request));
    }

    [Theory]
    [InlineData(true, "bind")]
    [InlineData(false, "bind")]
    [InlineData(true, "abandon")]
    [InlineData(false, "abandon")]
    [InlineData(true, "revoke")]
    [InlineData(false, "revoke")]
    public void A_failed_grant_save_cannot_be_persisted_by_later_mutations_after_storage_recovers(bool enabled, string later)
    {
        Config();
        var store = new AgentCredentials(folder, "machine");
        var (script, _) = store.MintScript("dispatcher");
        if (!enabled) { store.SetFleetLaunch("dispatcher", true); }
        store.Prepare("pending", "launch");
        var channel = new Channel();
        store.Accept(channel, script);
        var blocked = Path.Combine(folder, AgentCredentials.FileName) + ".tmp";
        Directory.CreateDirectory(blocked);
        Assert.NotNull(Record.Exception(() => store.SetFleetLaunch("dispatcher", enabled)));
        Directory.Delete(blocked);
        Assert.NotNull(store.Problem);
        Assert.Null(store.Of(channel));
        Assert.Throws<InvalidOperationException>(() => store.SetFleetLaunch("dispatcher", enabled));
        if (later == "bind") { store.Bind("launch", 123, Now); }
        if (later == "abandon") { store.Abandon("launch"); }
        if (later == "revoke") { store.Revoke("pending", "fixture"); }
        var reopened = new AgentCredentials(folder, "machine");
        reopened.Accept(channel, script);
        Assert.Equal(!enabled, reopened.Of(channel)!.FleetLaunch);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(7, 0)]
    [InlineData(8, 0)]
    [InlineData(0, 5)]
    [InlineData(0, 6)]
    [InlineData(8, 6)]
    public async Task Fleet_activation_stays_closed_at_hourly_and_live_boundaries_under_concurrency_and_replay(int hourly, int live)
    {
        File.WriteAllText(Path.Combine(folder, HostSettings.FileName),
            """{"agents":{"enabled":true,"launch":{"enabled":true},"limits":{"launchesPerOriginPerHour":3,"launchesPerMachinePerHour":10,"liveAgentLaunched":6,"agentLaunchedIdleHours":2}}}""");
        var agent = new AgentLaunchGate(folder);
        for (var i = 0; i < 9; i++)
        {
            var origin = $"agent:{i}";
            var request = Guid.NewGuid().ToString();
            var admission = agent.CheckLaunch(origin, request, "hash");
            Assert.True(admission.Allowed, admission.Reason);
            Assert.True(agent.LaunchFinished(origin, request));
        }
        var launcher = new AdmissionLauncher(live);
        var audit = new AgentAuditLog(folder);
        var replay = Request;
        const string principal = "script:machine/dispatcher";
        for (var i = 0; i < hourly; i++)
        {
            replay = Request;
            Assert.Equal(LaunchOutcome.Started, (await GateLaunchAudit.LaunchAsync(launcher, replay, principal,
                audit, new("local", "agent", principal, null), fleet: true)).Outcome);
        }
        var sessions = new SessionService(null!, new("machine", "fixture", "windows", "1"), launcher: launcher);
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<LaunchResult> Attempt(LaunchRequest request)
        {
            await ready.Task;
            return await sessions.LaunchFleetAsync(request, principal, audit, () => null, _ => null);
        }
        var attempts = new[] { Attempt(Request), Attempt(Request) };
        ready.SetResult();
        foreach (var result in await Task.WhenAll(attempts))
        {
            Assert.Equal(LaunchOutcome.Refused, result.Outcome);
            Assert.Contains("admission", result.Reason);
        }
        Assert.Equal(LaunchOutcome.Refused, (await Attempt(replay)).Outcome);
        Assert.Equal(LaunchOutcome.Refused, (await Attempt(replay)).Outcome);
        Assert.Equal(hourly, launcher.Dispatches);
        Assert.Equal(live, launcher.LaunchedProcesses().Count);
        Assert.True(agent.CheckLaunch("agent:last", Guid.NewGuid().ToString(), "hash").Allowed);
        var overflow = agent.CheckLaunch("agent:overflow", Guid.NewGuid().ToString(), "hash");
        Assert.False(overflow.Allowed);
        Assert.Equal("rate-limited", overflow.Reason);
    }

    // The #4459 read: a launch refused for a cap is on an audit row, with the limits in force (the intent row only says "reserved").
    [Fact]
    public async Task A_fleet_launch_refused_for_a_cap_is_audited_with_the_limits_in_force()
    {
        var audit = new AgentAuditLog(folder);
        var sessions = new SessionService(null!, new("machine", "fixture", "windows", "1"), launcher: new CappedLauncher()) { FleetLaunchSwitch = () => true };
        var request = Request;
        var result = await sessions.LaunchFleetAsync(request, "script:machine/dispatcher", audit, () => null, _ => null);
        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        var rows = File.ReadAllLines(Assert.Single(Directory.GetFiles(Path.Combine(folder, AgentAuditLog.FolderName), "agents-*.jsonl")));
        var row = Assert.Single(rows, r => r.Contains("fleet.launch.cap"));
        Assert.Contains("limits in force: 8 an hour, 6 live", row);
        Assert.Contains(request.Request, row);
        Assert.Contains("refused", row);
    }

    sealed class CappedLauncher : ISessionLauncher
    {
        public bool Available => true;
        public LaunchConfig FleetConfig => LaunchConfig.Default;
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchFleetAsync(LaunchRequest request, string principal, Func<Guid, Action<string>?> prepare, CancellationToken cancellationToken = default)
        {
            prepare(Guid.NewGuid());
            return Task.FromResult(new LaunchResult(LaunchOutcome.Refused,
                "fleet launch limit: 8 an hour on this machine; the next slot opens when the oldest of them is an hour old (limits in force: 8 an hour, 6 live)"));
        }
    }

    sealed class AdmissionLauncher(int live) : ISessionLauncher
    {
        public int Dispatches;
        public bool Available => true;
        public LaunchConfig FleetConfig => LaunchConfig.Default;
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IReadOnlyList<Started> LaunchedProcesses() => Enumerable.Range(1, live).Select(i => new Started(i, Now)).ToArray();
        public Task<LaunchResult> LaunchFleetAsync(LaunchRequest request, string principal, Func<Guid, Action<string>?> prepare, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Dispatches);
            var session = Guid.NewGuid().ToString();
            prepare(Guid.NewGuid())?.Invoke(session);
            return Task.FromResult(new LaunchResult(LaunchOutcome.Started) { Session = session });
        }
    }

    [Theory, InlineData(null), InlineData("[]"), InlineData("""["fleet-kusto","fleet-ado"]""")]
    public async Task A_granted_script_still_refuses_scope_overrides_and_an_untraceable_pipe(string? profiles)
    {
        Config();
        var store = new AgentCredentials(folder, "machine");
        var (script, _) = store.MintScript("dispatcher");
        var owner = new FixedCallerGuard(new(CallerKind.HostCli, "fixture owner"));
        var ticking = new Channel();
        ScriptCredentialCommands.Handle(ticking, "scripts.grant-fleet", Press(store, "scripts.grant-fleet", ticking),
            new FixedCallerGuard(new(CallerKind.App, "fixture app")), store, new AgentAuditLog(folder));
        var channel = new Channel();
        store.Accept(channel, script);
        var handler = LocalApi.Handler(null!, null!, owner, credentials: store);
        var shape = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(channel, LaunchProtocol.Launch,
            JsonSerializer.SerializeToElement(new { request = Request.Request, agentScope = "read+reply+launch" })));
        Assert.Contains("unsupported fields", shape.Message);
        var ancestry = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(channel, LaunchProtocol.Launch,
            JsonSerializer.SerializeToElement(Request, ProtocolJson.Options)));
        Assert.Contains("ancestry", ancestry.Message);
        var roled = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(channel, LaunchProtocol.Launch,
            JsonSerializer.SerializeToElement(Request with { SessionRole = "one-shot" }, ProtocolJson.Options)));
        Assert.Contains("ancestry", roled.Message);   // sessionRole is a field a fleet launch may carry
        if (profiles is not null)
        {
            var profiled = JsonSerializer.SerializeToNode(Request, ProtocolJson.Options)!.AsObject();
            profiled["mcpProfiles"] = System.Text.Json.Nodes.JsonNode.Parse(profiles);
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => handler(channel, LaunchProtocol.Launch,
                JsonSerializer.SerializeToElement(profiled, ProtocolJson.Options)));
            Assert.Contains("ancestry", refusal.Message);
        }
    }

    sealed class Channel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
