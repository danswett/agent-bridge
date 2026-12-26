using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class LaunchGateAuditTests : LaunchFlowFixture
{
    private protected override bool UsesRelay => false;
    string GateProfile => Path.Combine(f.Root, "profile");
    string GateFolder => Path.Combine(GateProfile, AgentAuditLog.FolderName);

    JsonElement[] LaunchAuditRows() => Directory.Exists(GateFolder)
        ? Directory.GetFiles(GateFolder, "launches-*.jsonl").SelectMany(File.ReadAllLines)
            .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).Where(row => row.TryGetProperty("action", out _)).ToArray()
        : [];

    Func<IProtocolChannel, string, JsonElement, Task<object?>> AuditedLocalLaunch(ISessionLauncher? launcher = null, ISessionSource? discovery = null) =>
        LocalApi.Handler(new SessionService(discovery ?? source, new MachineInfo("host-id", machineName, "windows", "0.1.0"),
            launcher: launcher ?? Launcher(Config())), null!, new FixedCallerGuard(new Caller(CallerKind.App, "fixture")),
            audit: new AgentAuditLog(GateProfile, clock, logged.Enqueue));

    static JsonElement GateLaunch(Guid request) => JsonSerializer.SerializeToElement(new
    {
        request, agent = "copilot", workspace = "App", prompt = "private gate prompt",
        run = Guid.NewGuid(), path = "relay", actorKind = "ha-component",
    });

    [Fact]
    public async Task A_fresh_launch_records_intent_before_start_and_one_confirmed_terminal()
    {
        JsonElement[] beforeStart = [];
        starter.BeforeStart = () => beforeStart = LaunchAuditRows();
        var request = Guid.NewGuid();
        var handler = AuditedLocalLaunch();
        var result = Assert.IsType<LaunchResult>(await handler(new GateAuditChannel(), LaunchProtocol.Launch, GateLaunch(request)));

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var intent = Assert.Single(beforeStart);
        Assert.Equal("intent", intent.GetProperty("gate").GetProperty("phase").GetString());
        Assert.Equal("local", intent.GetProperty("gate").GetProperty("path").GetString());
        Assert.Equal("person-client", intent.GetProperty("gate").GetProperty("actorKind").GetString());
        Assert.Equal(request.ToString(), intent.GetProperty("request").GetString());
        Assert.Equal(request.ToString(), intent.GetProperty("target").GetString());
        Assert.Equal(result, Assert.IsType<LaunchResult>(await handler(new GateAuditChannel(), LaunchProtocol.Launch, GateLaunch(request))));
        Assert.Single(starter.Specs);
        var rows = LaunchAuditRows();
        Assert.Equal(2, rows.Length);
        var terminal = Assert.Single(rows, row => row.GetProperty("gate").GetProperty("phase").GetString() == "terminal");
        Assert.Equal("started", terminal.GetProperty("outcome").GetString());
        Assert.Equal(result.Session, terminal.GetProperty("target").GetString());
        Assert.Equal(request.ToString(), terminal.GetProperty("request").GetString());
        var operation = intent.GetProperty("gate").GetProperty("operation").GetGuid();
        Assert.NotEqual(Guid.Empty, operation);
        Assert.Equal(operation, terminal.GetProperty("gate").GetProperty("operation").GetGuid());
        Assert.Equal(Guid.Empty, intent.GetProperty("gate").GetProperty("run").GetGuid());
        var report = GateAuditProjection.Read(GateProfile, Guid.Empty);
        Assert.False(report.Invalidated);
        Assert.Contains("missing-run-context", report.IncompleteReasons);
        Assert.Equal(0, report.Totals.Sum(total => total.Successes));
        Assert.DoesNotContain("private gate prompt", string.Join("\n", rows.Select(row => row.GetRawText())));
    }

    [Fact]
    public async Task A_launch_without_a_confirmed_terminal_stays_unresolved()
    {
        starter.Registers = false;
        var handler = AuditedLocalLaunch(Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), follow: TimeSpan.FromMilliseconds(200)));
        var result = Assert.IsType<LaunchResult>(await handler(new GateAuditChannel(), LaunchProtocol.Launch, GateLaunch(Guid.NewGuid())));

        Assert.Equal(LaunchOutcome.Unconfirmed, result.Outcome);
        Assert.Equal("intent", Assert.Single(LaunchAuditRows()).GetProperty("gate").GetProperty("phase").GetString());
        var report = GateAuditProjection.Read(GateProfile, Guid.Empty);
        Assert.Contains("unresolved-intent", report.IncompleteReasons);
        Assert.Equal(0, report.Totals.Sum(total => total.Successes));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replaying_a_launch_after_reconstructing_the_host_starts_no_second_process(bool confirmed)
    {
        starter.Registers = confirmed;
        var data = GateLaunch(Guid.NewGuid());
        LaunchService NewLauncher(ISessionSource discovery) => confirmed
            ? Launcher(Config(), discovery: discovery)
            : Launcher(Config(), wait: TimeSpan.FromMilliseconds(100), follow: TimeSpan.FromMilliseconds(200), discovery: discovery);
        var firstHandler = AuditedLocalLaunch(NewLauncher(source));
        var first = Assert.IsType<LaunchResult>(await firstHandler(new GateAuditChannel(), LaunchProtocol.Launch, data));
        Assert.Equal(confirmed ? LaunchOutcome.Started : LaunchOutcome.Unconfirmed, first.Outcome);
        Assert.Single(starter.Specs);
        var before = LaunchAuditRows().Select(row => row.GetRawText()).ToArray();

        await using var rediscovered = new SessionSource(f.Options(), f.Processes, TimeProvider.System);
        await rediscovered.RefreshAsync();
        var reconstructed = AuditedLocalLaunch(NewLauncher(rediscovered), rediscovered);
        var replay = Assert.IsType<LaunchResult>(await reconstructed(new GateAuditChannel(), LaunchProtocol.Launch, data));

        Assert.Single(starter.Specs);
        if (confirmed)
        {
            Assert.Equal(LaunchOutcome.Started, replay.Outcome);
            Assert.Equal(first.Session, replay.Session);
        }
        else { Assert.NotEqual(LaunchOutcome.Started, replay.Outcome); }
        Assert.Equal(before, LaunchAuditRows().Select(row => row.GetRawText()).ToArray());
        var report = GateAuditProjection.Read(GateProfile, Guid.Empty);
        Assert.False(report.Invalidated);
        Assert.Equal(!confirmed, report.IncompleteReasons.Contains("unresolved-intent"));
        Assert.Contains("missing-run-context", report.IncompleteReasons);
        Assert.Equal(0, report.Totals.Sum(total => total.Successes));
    }

    [Fact]
    public async Task An_unwritable_intent_refuses_before_the_starter()
    {
        Directory.CreateDirectory(GateProfile);
        File.WriteAllText(GateFolder, "blocked");
        var handler = AuditedLocalLaunch();
        var result = Assert.IsType<LaunchResult>(await handler(new GateAuditChannel(), LaunchProtocol.Launch, GateLaunch(Guid.NewGuid())));

        Assert.Equal(LaunchOutcome.Refused, result.Outcome);
        Assert.Empty(starter.Specs);
        Assert.Equal("blocked", File.ReadAllText(GateFolder));
    }

    [Fact]
    public async Task A_failed_terminal_append_keeps_the_confirmed_effect_unresolved()
    {
        var held = GateFolder + ".held";
        starter.BeforeStart = () => { Directory.Move(GateFolder, held); File.WriteAllText(GateFolder, "blocked"); };
        var handler = AuditedLocalLaunch();
        LaunchResult result;
        try { result = Assert.IsType<LaunchResult>(await handler(new GateAuditChannel(), LaunchProtocol.Launch, GateLaunch(Guid.NewGuid()))); }
        finally
        {
            if (File.Exists(GateFolder)) { File.Delete(GateFolder); Directory.Move(held, GateFolder); }
        }
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Equal("intent", Assert.Single(LaunchAuditRows()).GetProperty("gate").GetProperty("phase").GetString());
        Assert.Contains("unresolved-intent", GateAuditProjection.Read(GateProfile, Guid.Empty).IncompleteReasons);
        Assert.Contains(logged, line => line.Contains("agent audit log could not write", StringComparison.Ordinal));
    }

    // HA deletion gate E4(f) (docs/design/ha-gate-counters.md; Part of #1396): an HA launch whose terminal audit write fails AFTER dispatch
    // leaves only its intent row. The windowed gate must read it as an HA dispatch with an unresolved intent: FAIL ha-fallback, never PASS.
    [Fact]
    public async Task A_failed_HA_launch_terminal_write_reaches_the_window_gate_as_an_ha_fallback_with_an_unresolved_intent()
    {
        var since = clock.GetUtcNow().AddMinutes(-1);
        var held = GateFolder + ".held";
        starter.BeforeStart = () => { Directory.Move(GateFolder, held); File.WriteAllText(GateFolder, "blocked"); };
        var launcher = Launcher(Config());
        var audit = new AgentAuditLog(GateProfile, clock, logged.Enqueue);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Permissions = "ask" };
        var ingress = new GateLaunchIngress("legacy-ha", "ha-component", "ha-component:local", null);
        LaunchResult result;
        try { result = await GateLaunchAudit.LaunchAsync(launcher, request, "home-assistant", audit, ingress); }
        finally
        {
            if (File.Exists(GateFolder)) { File.Delete(GateFolder); Directory.Move(held, GateFolder); }
        }
        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        Assert.Single(starter.Specs);
        Assert.Contains(logged, line => line.Contains("agent audit log could not write", StringComparison.Ordinal));
        var intent = Assert.Single(LaunchAuditRows()).GetProperty("gate");
        Assert.Equal(("intent", "legacy-ha", "ha-component"), (intent.GetProperty("phase").GetString(), intent.GetProperty("path").GetString(), intent.GetProperty("actorKind").GetString()));

        var report = GateAuditProjection.ReadWindow(GateProfile, since);
        Assert.Equal(1, report.LegacyHaDispatches);
        Assert.Contains("unresolved-intent", report.IncompleteReasons);
        var verdict = GateVerdict.Evaluate(report, new GateMessageEvidence(500, 0));
        Assert.Equal(GateVerdictKind.Fail, verdict.Kind);
        Assert.Contains("ha-fallback: 1 legacy-ha dispatches", verdict.Reasons);
    }

    [Fact]
    public async Task A_grant_replay_without_a_terminal_does_not_trust_the_launchers_started_cache()
    {
        var held = GateFolder + ".held";
        starter.BeforeStart = () => { Directory.Move(GateFolder, held); File.WriteAllText(GateFolder, "blocked"); };
        var launcher = Launcher(Config());
        var audit = new AgentAuditLog(GateProfile, clock, logged.Enqueue);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Permissions = "ask" };
        var ingress = new GateLaunchIngress("local", "agent", "fixture", null, Guid.NewGuid().ToString("D"));
        LaunchResult first;
        try { first = await GateLaunchAudit.LaunchAsync(launcher, request, ingress.Principal, audit, ingress); }
        finally
        {
            if (File.Exists(GateFolder)) { File.Delete(GateFolder); Directory.Move(held, GateFolder); }
        }
        Assert.True(first.Outcome == LaunchOutcome.Unconfirmed, first.Reason);
        var replay = await GateLaunchAudit.LaunchAsync(launcher, request, ingress.Principal, audit, ingress);
        Assert.Equal(LaunchOutcome.Unconfirmed, replay.Outcome);
        Assert.Single(starter.Specs);
        Assert.Equal("intent", Assert.Single(LaunchAuditRows()).GetProperty("gate").GetProperty("phase").GetString());
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_grant_terminal_never_authenticates_a_process_first_seen_after_registration(bool known, bool replaced)
    {
        var discovery = new FleetPublisherTests.Source();
        SessionProcess? first = null, current = null;
        starter.AfterStart = started =>
        {
            var args = starter.Specs.Single().Arguments.ToList();
            var session = args[args.IndexOf("--session-id") + 1];
            discovery.Sessions.Add(discovery.Sessions[0] with { Id = session, Agent = AgentKind.Copilot });
            first = known ? new(started.ProcessId, started.StartedAt) : null;
            current = first;
            discovery.Binding = id => id == session ? current : null;
        };
        screens.Reading = () =>
        {
            var pid = starter.Pids.Single();
            current = new(pid, first?.StartedAt ?? clock.GetUtcNow());
            if (replaced) { current = current with { StartedAt = current.StartedAt!.Value.AddSeconds(1) }; }
            return Task.CompletedTask;
        };
        var launcher = Launcher(Config(), discovery: discovery);
        var namingEvidence = false;
        launcher.RequestRegistered += (id, session) => namingEvidence = launcher.RegisteredLaunch(id, session, discovery.ProcessOf(session));
        var service = new SessionService(discovery, new("host-id", machineName, "windows", "0.1.0"), launcher: launcher);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "copilot", Workspace = "App", Permissions = "ask" };
        var ingress = new GateLaunchIngress("local", "agent", "fixture", null, Guid.NewGuid().ToString("D"));

        var result = await GateLaunchAudit.LaunchAsync(launcher, request, ingress.Principal,
            new AgentAuditLog(GateProfile, clock, logged.Enqueue), ingress, registeredTarget: service.GrantTarget);

        var terminal = Assert.Single(GateAuditProjection.Load(GateProfile).Rows, row => row.Gate?.Phase == "terminal");
        if (known && !replaced)
        {
            Assert.NotNull(terminal.Gate!.LaunchProcess);
            Assert.Equal(first!.Id, terminal.Gate.LaunchProcess.Pid);
            Assert.Equal(first.StartedAt, terminal.Gate.LaunchProcess.StartedAt);
        }
        else
        {
            Assert.Null(terminal.Gate!.LaunchProcess);
            Assert.Null(GateLaunchAudit.Started(GateProfile, request.Request, ingress.Principal, ingress.Grant!, Assert.IsType<string>(terminal.Target)));
        }
        Assert.True(namingEvidence);
        Assert.True(launcher.LaunchedSession(Assert.IsType<string>(terminal.Target), current));
        Assert.Single(starter.Specs);
        Assert.Empty(screens.Typed);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_Codex_grant_keeps_the_process_observation_that_accepted_its_registration(bool known, bool replaced)
    {
        locator.Installed["codex"] = @"C:\fake\codex.cmd";
        var discovery = new FleetPublisherTests.Source();
        SessionProcess? first = null, current = null;
        var reads = 0;
        starter.AfterStart = started =>
        {
            discovery.Sessions.Add(discovery.Sessions[0] with
            { Id = starter.CodexId, Agent = AgentKind.Codex, StartedAt = started.StartedAt });
            first = known ? new(started.ProcessId, started.StartedAt) : null;
            current = new(started.ProcessId, started.StartedAt.AddSeconds(replaced ? 1 : 0));
            discovery.Binding = id => id != starter.CodexId ? null : ++reads == 1 ? first : current;
        };
        var launcher = Launcher(Config(), discovery: discovery);
        var namingEvidence = false;
        launcher.RequestRegistered += (id, session) => namingEvidence = launcher.RegisteredLaunch(id, session, discovery.ProcessOf(session));
        var service = new SessionService(discovery, new("host-id", machineName, "windows", "0.1.0"), launcher: launcher);
        var request = new LaunchRequest { Request = Guid.NewGuid().ToString("D"), Agent = "codex",
            Workspace = "App", Prompt = "fixture", Permissions = "ask" };
        var ingress = new GateLaunchIngress("local", "agent", "fixture", null, Guid.NewGuid().ToString("D"));

        var result = await GateLaunchAudit.LaunchAsync(launcher, request, ingress.Principal,
            new AgentAuditLog(GateProfile, clock, logged.Enqueue), ingress, registeredTarget: service.GrantTarget);

        Assert.Equal(LaunchOutcome.Started, result.Outcome);
        var terminal = Assert.Single(GateAuditProjection.Load(GateProfile).Rows, row => row.Gate?.Phase == "terminal");
        var recovered = GateLaunchAudit.Started(GateProfile, request.Request, ingress.Principal, ingress.Grant!, starter.CodexId);
        if (replaced || !known)
        {
            Assert.Null(terminal.Gate!.LaunchProcess);
            Assert.Null(recovered);
        }
        else
        {
            Assert.Equal(first!.Id, terminal.Gate!.LaunchProcess!.Pid);
            Assert.Equal(first.StartedAt, terminal.Gate.LaunchProcess.StartedAt);
            Assert.NotNull(recovered);
        }
        Assert.True(namingEvidence);
        Assert.True(launcher.LaunchedSession(starter.CodexId, current));
        Assert.Single(starter.Specs);
        Assert.Empty(screens.Typed);
    }

    sealed class GateAuditChannel : IProtocolChannel
    {
        public string PeerId => "local-app";
        public string PeerName => "fixture";
        public string PeerKind => "app";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
