using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed partial class FleetStopTests
{
    sealed class TroubledRoster(params FleetSession[] rows) : IScopedFleetRoster
    {
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<FleetMachine>>([new(Device, true, rows, Verified: true, HasRegistryRecord: true) { MessagingTrust = LiteFleetRoster.Trust }]);
        public async Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => new("123", await ReadAsync(ct));
    }

    sealed class TroubledChannel : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.CompletedTask;
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }

    void Troubled(string state)
    {
        Hung(state == "working" ? AttentionKind.NotResponding : AttentionKind.Error);
        if (state != "working") { source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Errored }; }
        if (state == "parked")
        {
            source.Sessions[0] = source.Sessions[0] with
            {
                Attention = source.Sessions[0].Attention! with { Code = "lane-parked", Reason = "foreign-draft" },
                QueueDeferral = new("composerNotEmpty", started, started, 0, false) { LaneError = "foreign-draft" }
            };
        }
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why)
        {
            if (!OperatingSystem.IsWindows()) { Skip = why; }
        }
    }

    [WindowsTheory("fleet list and find are refused off Windows")]
    [InlineData("errored", false)]
    [InlineData("parked", false)]
    [InlineData("working", false)]
    [InlineData(null, true)]
    public async Task Fake_roster_lists_finds_and_ends_troubled_sessions_singly_or_many(string? stateFilter, bool many)
    {
        using var errored = new FleetStopTests();
        using var parked = new FleetStopTests();
        using var hung = new FleetStopTests();
        var targets = new[] { (Fixture: errored, State: "errored"), (Fixture: parked, State: "parked"), (Fixture: hung, State: "working") };
        foreach (var (fixture, state) in targets) { fixture.Own(); fixture.Troubled(state); }
        var rows = targets.Select(t => new FleetSession("agent_bridge_" + t.Fixture.id.Replace("-", "")[..16],
            t.State, t.State, started, t.Fixture.id, SessionId: t.Fixture.id)).ToArray();
        var channel = new TroubledChannel();
        credentials.Accept(channel, caller);
        var fleet = new FleetList(credentials, new TroubledRoster(rows), audit: new AgentAuditLog(Folder));
        async Task<JsonElement> Read(string op, object? data) => JsonSerializer.SerializeToElement(op switch
        {
            FleetList.Op => await fleet.HandleAsync(channel, JsonSerializer.SerializeToElement(data)),
            FleetList.FindOp => await fleet.FindAsync(channel, JsonSerializer.SerializeToElement(data)),
            _ => new { }
        }, ProtocolJson.Options);
        foreach (var json in new[] { false, true })
        {
            using var output = new StringWriter(); using var error = new StringWriter();
            Assert.Equal(0, await FleetListCommands.ExecuteAsync(json ? ["fleet", "list", "--json"] : ["fleet", "list"],
                output, error, "fixture-token", Read));
            foreach (var row in rows) { Assert.Contains(row.State, output.ToString()); Assert.Contains(row.Node, output.ToString()); }
            Assert.Empty(error.ToString());
        }
        var requests = new HashSet<Guid>();
        foreach (var (fixture, state) in targets.Where(t => stateFilter is null || t.State == stateFilter))
        {
            foreach (var selector in new[] { new[] { "--name", state }, new[] { "--session-id", fixture.id } })
            {
                using var output = new StringWriter(); using var error = new StringWriter();
                Assert.Equal(0, await SessionsFindCommands.ExecuteAsync(["sessions", "find", .. selector, "--json"],
                    output, error, "fixture-token", Read));
                var found = JsonSerializer.Deserialize<JsonElement>(output.ToString());
                var match = selector[0] == "--name" ? found.GetProperty("session") : Assert.Single(found.GetProperty("matches").EnumerateArray());
                Assert.Equal(state, match.GetProperty("state").GetString());
                Assert.Empty(error.ToString());
            }
            fixture.control.ExitOnTyping = !many;
            using var ended = new StringWriter(); using var refusal = new StringWriter();
            var request = Guid.NewGuid();
            Assert.True(requests.Add(request));
            var handler = fixture.Provenance((_, process) => process is { Id: 700 });
            Assert.Equal(0, await FleetEndCommands.RunAsync(["fleet", "end", "--request", request.ToString(),
                "--grant", fixture.grant.Id.ToString(), "--session", fixture.id], fixture.f.Root, ended, refusal, "fixture-token",
                async (op, data) => op == FleetStopCommands.Op
                    ? JsonSerializer.SerializeToElement(await handler.HandleAsync(fixture.caller,
                        JsonSerializer.SerializeToElement(data, ProtocolJson.Options),
                        (session, machine) => FleetEndCommands.ReadTargetAsync(session, machine, Read)), ProtocolJson.Options)
                    : await Read(op, data)));
            var result = JsonSerializer.Deserialize<JsonElement>(ended.ToString());
            Assert.Equal("ended", result.GetProperty("outcome").GetString());
            Assert.Equal(fixture.id, result.GetProperty("sessionId").GetString());
            Assert.Empty(refusal.ToString());
            Assert.Equal((state == "parked" ? 0 : 1, many || state == "parked" ? 1 : 0), (fixture.injector.Calls, fixture.control.Trees));
            Assert.Equal(new GrantUsage(1, 1, 0), fixture.counters.Read(fixture.grant.Id, 1).Usage);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Native_lane_error_is_stop_evidence_but_never_delivery_state_and_clearing_it_blocks_termination(bool cleared)
    {
        var nativeStarted = Fixture.T0.AddHours(-1);
        f.Processes.Run(AgentKind.Copilot, 700, startedAt: nativeStarted);
        Assert.True(counters.Reserve(grant.Id, 1, launch, grant.Subjects[0], new('b', 64)).Accepted);
        Assert.True(counters.Commit(launch, new(id, new(700, nativeStarted)), "ask").Accepted);
        var workspace = Path.Combine(f.CopilotHome, "session-state", id, "workspace.yaml");
        File.WriteAllText(workspace, File.ReadAllText(workspace).Replace("/work/repo", f.Root, StringComparison.Ordinal));
        Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"), Copilot.TurnStart(5));
        await using var discovered = f.Source();
        var deferral = new QueueDeferral("composerNotEmpty", started, started, 0, false) { LaneError = "foreign-draft" };
        discovered.QueueDeferral = _ => deferral;
        await discovered.RefreshAsync();
        Assert.Equal(SessionStatus.Working, discovered.Get(id)!.Status);
        Assert.Equal(SessionStatus.Working, discovered.GetForDelivery(id)!.Status);
        Assert.Null(discovered.GetForDelivery(id)!.QueueDeferral);
        Assert.Equal(deferral, discovered.GetForStop(id)!.QueueDeferral);
        Assert.True(StopService.Recoverable(discovered.GetForStop(id)!));
        control.ExitOnTyping = false;
        if (cleared) { control.BeforeWait = () => discovered.QueueDeferral = _ => null; }
        var logs = new List<string>();
        var stop = new StopService(deliveryGate, discovered, f.Processes, probe, injector, control,
            new() { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = TimeSpan.FromMilliseconds(10) }, logs.Add);
        var handler = new FleetStopCommands(Folder, key, () => "123", Device, credentials,
            new(discovered, new(Device, "fixture", "windows", "1"), stops: stop, launcher: new Worker((_, _) => true)), discovered, stop,
            inspect: pid => new(control.Exited ? GrantProcessStatus.Exited : GrantProcessStatus.Live, new(pid, nativeStarted)));
        var receipt = await End(handler);
        Assert.True(receipt.Outcome == (cleared ? "unconfirmed" : "ended"), receipt.Reason + "\n" + string.Join("\n", logs));
        Assert.Equal((cleared ? "unconfirmed" : "ended", cleared ? "still-running" : null), (receipt.Outcome, receipt.Reason));
        Assert.Equal((0, cleared ? 0 : 1), (injector.Calls, control.Trees));
        Assert.Equal(cleared ? 1 : 0, counters.Read(grant.Id, 1).Usage!.Live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Parked_recovery_never_submits_an_existing_or_late_foreign_draft(bool late)
    {
        Own(); Hung(AttentionKind.Error);
        void Park() => source.Sessions[0] = source.Sessions[0] with
        {
            QueueDeferral = new("composerNotEmpty", started, started, 0, false) { LaneError = "foreign-draft" }
        };
        if (late) { injector.BeforeSlot = () => { Park(); return Task.CompletedTask; }; }
        else { Park(); }
        var receipt = await End(Provenance((_, _) => true));
        Assert.Equal((late ? "unconfirmed" : "ended", late ? "still-running" : null), (receipt.Outcome, receipt.Reason));
        Assert.Equal((0, late ? 0 : 1), (injector.Calls, control.Trees));
        Assert.Equal(late ? 1 : 0, counters.Read(grant.Id, 1).Usage!.Live);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_lane_only_recovery_whose_root_leaves_discovery_as_its_lane_clears_never_ends_the_surviving_child(bool attention)
    {
        Own();
        if (attention) { Hung(AttentionKind.Error); }
        source.Sessions[0] = source.Sessions[0] with
        {
            QueueDeferral = new("composerNotEmpty", started, started, 0, false) { LaneError = "foreign-draft" }
        };
        // The root exits and its row, the only live lane evidence, leaves discovery while a child survives.
        control.BeforeWait = () =>
        {
            control.Exited = true;
            source.Sessions.Clear(); source.Binding = _ => null;
            f.Processes.Exit(AgentKind.Copilot, 700);
        };
        control.TreeExited = false;
        control.BeforeTree = () => control.TreeExited = true;
        var receipt = await End(Provenance((_, _) => true));
        Assert.Equal(attention ? ("ended", null) : ("unconfirmed", "still-running"), (receipt.Outcome, receipt.Reason));
        Assert.Equal((0, attention ? 1 : 0), (injector.Calls, control.Trees));
        Assert.Equal(attention ? 0 : 1, counters.Read(grant.Id, 1).Usage!.Live);
    }

    [Theory]
    [InlineData("no-evidence", "person-required")]
    [InlineData("question", "person-required")]
    [InlineData("trust", "person-required")]
    [InlineData("person", "scope")]
    [InlineData("no-grant", "grant-missing")]
    public async Task Errored_state_alone_never_unlocks_recovery(string refusal, string reason)
    {
        Own(); Troubled("errored");
        if (refusal == "no-evidence") { source.Sessions[0] = source.Sessions[0] with { Attention = null }; }
        if (refusal == "question")
        {
            Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"),
                Copilot.ToolStart("q9", "ask_user", new { message = "Which?" }, 5));
        }
        if (refusal == "trust") { stops.LaunchHeld = _ => "folder trust"; }
        var handler = Provenance((_, _) => refusal != "person");
        var receipt = refusal == "no-grant" ? await EndByRecord(handler) : await End(handler);
        Assert.Equal(("refused", reason, 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Trees));
        Assert.Equal(1, counters.Read(grant.Id, 1).Usage!.Live);
    }

    [Fact]
    public async Task Idle_end_refuses_a_lane_error_arriving_at_the_injector_without_submitting_its_draft()
    {
        Own();
        injector.BeforeSlot = () =>
        {
            source.Sessions[0] = source.Sessions[0] with
            {
                QueueDeferral = new("composerNotEmpty", started, started, 0, false) { LaneError = "foreign-draft" }
            };
            return Task.CompletedTask;
        };
        var receipt = await End(Provenance((_, _) => true));
        Assert.Equal(("refused", "person-required", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Trees));
        Assert.Equal(1, counters.Read(grant.Id, 1).Usage!.Live);
    }

    [Fact]
    public async Task Idle_end_refuses_a_lane_error_arriving_while_its_typing_wait_times_out_without_terminating()
    {
        Own();
        // The stop's second open is the one just before it waits for the typing slot, which another typist holds.
        control.Before = () =>
        {
            if (control.Opens != 2) { return; }
            source.Sessions[0] = source.Sessions[0] with
            {
                QueueDeferral = new("composerNotEmpty", started, started, 0, false) { LaneError = "foreign-draft" }
            };
        };
        await deliveryGate.WaitToTypeAsync();
        FleetStopReceipt receipt;
        try { receipt = await End(Provenance((_, _) => true)); }
        finally { deliveryGate.DoneTyping(); }
        Assert.Equal(("refused", "person-required", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Terminations));
        Assert.Equal(1, counters.Read(grant.Id, 1).Usage!.Live);
    }
}
