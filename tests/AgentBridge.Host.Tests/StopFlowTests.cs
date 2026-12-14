using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// session.stop end to end: fixture sessions read by the real SessionSource, a stop sent by a
// client through the in-process relay and carried out by the real StopService (sharing its
// gate with a real ReplyService), with a fake injector and a fake process control that play
// the agent: it exits on /exit, or not, and can be terminated. Nothing here touches a real
// process; the real worker and the real process control against a console of the tests' own
// are in InjectorIntegrationTests.
[Trait("Category", "Network")]
public sealed class StopFlowTests : IAsyncLifetime
{
    const string Id = "77777777-7777-4777-8777-777777777777";
    const string Other = "88888888-8888-4888-8888-888888888888";
    const int Pid = 700;
    static readonly DateTimeOffset Started = Fixture.T0.AddHours(-1);
    static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    readonly Fixture f = new();
    readonly FakeProbe probe = new();
    readonly FakeInjector injector = new();
    readonly FakeControl control;
    readonly System.Collections.Concurrent.ConcurrentQueue<string> logged = new();
    readonly System.Collections.Concurrent.ConcurrentDictionary<(ulong Channel, string Request), string> stopStages = new();
    readonly DeliveryGate gate = new();
    readonly FakeTimeProvider clock = new(Fixture.T0.AddHours(2));
    TestRelay relay = null!;
    SessionSource source = null!;
    Device host = null!;
    Device client = null!;
    string events = "";
    int second = 10;
    int cliConnections;

    public StopFlowTests() => control = new FakeControl(f);

    public async Task InitializeAsync()
    {
        events = f.CopilotSession(Id, Pid, name: "Ending session");
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        control.Run(AgentKind.Copilot, Pid, Started);
        var o = f.Options();
        // Every change goes out at once, so the ending upsert is seen however quickly a
        // session then goes.
        source = new SessionSource(new SessionSourceOptions
        {
            CopilotHome = o.CopilotHome,
            ClaudeHome = o.ClaudeHome,
            CodexHome = o.CodexHome,
            ClaudeRegistrationRoots = o.ClaudeRegistrationRoots,
            CodexRegistrationRoots = o.CodexRegistrationRoots,
            UseFileSystemWatcher = false,
            CoalesceInterval = TimeSpan.Zero,
        }, f.Processes, new FakeTimeProvider(Fixture.T0));
        await source.RefreshAsync();
        relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "octo");
        host = await relay.ConnectAsync(token, "Test host", "host");
        host.Hub.JsonOptions = ProtocolJson.Options;
        client = await relay.ConnectAsync(token, "Phone", "pwa");
        Serve(Stopper());
        // By default the agent exits on /exit, as Copilot, Claude Code and Codex do.
        injector.OnInject = (pid, _) => control.Exit(pid);
    }

    public async Task DisposeAsync()
    {
        await relay.DisposeAsync();
        await source.DisposeAsync();
        f.Dispose();
    }

    StopService Stopper(bool platform = true, int graceMs = 600) => new(source, f.Processes, probe, injector, control, new StopOptions
    {
        CopilotHome = f.CopilotHome,
        PlatformSupported = platform,
        Grace = TimeSpan.FromMilliseconds(graceMs),
        TerminateWait = TimeSpan.FromMilliseconds(600),
        Time = clock,
    }, log: logged.Enqueue, gate: gate);

    ReplyService Replier() => new(source, f.Processes, probe, new NoGuard(), injector, new ReplyOptions
    {
        CopilotHome = f.CopilotHome,
        PlatformSupported = true,
        ConfirmTimeout = TimeSpan.FromSeconds(2),
        PollInterval = TimeSpan.FromMilliseconds(25),
    }, gate: gate);

    void Serve(ISessionStopper? stops, ISessionReplier? replies = null)
    {
        var service = new SessionService(source, new MachineInfo("host-id", "Test host", "windows", "0.1.0"), replies: replies, stops: stops);
        host.Hub.Handler = async (channel, op, data) =>
        {
            if (op != Ops.SessionStop) { return await service.HandleAsync(channel, op, data); }
            var key = (channel.Id, data.GetProperty("request").GetString()!);
            stopStages[key] = "handler entered";
            var result = await service.HandleAsync(channel, op, data);
            stopStages[key] = "handler returned";
            return result;
        };
    }

    async Task<SecureChannel> OpenAsync()
    {
        await client.Relay.WaitForPeerAsync(p => p.Id == host.Id, Patience);
        return await client.Hub.OpenAsync(host.Id);
    }

    sealed record Outcome(string Outcome_, string? Reason, string? Confirm, int? Seconds, bool? Forced);

    async Task<Outcome> StopAsync(SecureChannel ch, string? confirm = null, string? request = null, string id = Id)
    {
        request ??= Guid.NewGuid().ToString();
        var data = new Dictionary<string, object?> { ["id"] = id, ["request"] = request };
        if (confirm is not null) { data["confirm"] = confirm; }
        var response = await ObserveStopAsync(() => ch.RequestAsync(Ops.SessionStop, data), () => DescribeStop(ch, request, id));
        Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
        var r = response.GetProperty("result");
        string? S(string name) => r.TryGetProperty(name, out var v) ? v.GetString() : null;
        return new Outcome(S("outcome")!, S("reason"), S("confirm"),
            r.TryGetProperty("confirmSeconds", out var n) ? n.GetInt32() : null,
            r.TryGetProperty("forced", out var b) ? b.GetBoolean() : null);
    }

    internal static async Task<T> ObserveStopAsync<T>(Func<Task<T>> press, Func<string> describe)
    {
        try { return await press(); }
        catch (TimeoutException error)
        {
            throw new TimeoutException($"Stop fixture timed out awaiting response: {describe()}", error);
        }
    }

    string DescribeStop(SecureChannel ch, string request, string id)
    {
        var stage = stopStages.TryGetValue((ch.Id, request), out var seen) ? seen : "handler not observed";
        int plans;
        lock (injector.Plans) { plans = injector.Plans.Count; }
        return $"{stage}; channel open {ch.IsOpen}, close {ch.CloseReason?.GetType().Name ?? "none"}; "
            + $"client sees host {client.Relay.Presence.Any(p => p.Id == host.Id)}, "
            + $"host sees client {host.Relay.Presence.Any(p => p.Id == client.Id)}; "
            + $"process opens {Volatile.Read(ref control.Opens)}, injections {plans}, "
            + $"session {source.Get(id)?.Status.ToString() ?? "removed"}; "
            + TestTimeoutDiagnostics.Describe();
    }

    static (string, string?) Pair(Outcome o) => (o.Outcome_, o.Reason);

    LocalServer CliServer(CallerKind caller = CallerKind.HostCli, string? response = null)
    {
        var handler = LocalApi.Handler(new SessionService(source, new MachineInfo("fixture", "Fixture", "windows", "0.1.0"), stops: Stopper()),
            null!, new FixedCallerGuard(new Caller(caller, "fixture")));
        return LocalServer.Start(LocalEndpoint.For(f.Root), (channel, op, data) =>
            op == Ops.SessionStop && response is not null
                ? Task.FromResult<object?>(System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(response))
                : handler(channel, op, data));
    }

    async Task<(int Exit, string Output, string Error)> CliAsync(string? confirm = null, bool refused = false, string[]? args = null,
        IClientChannel? channel = null)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = await StopCommands.RunWithProfileAsync(args ?? ["stop", Id,
            .. confirm is null ? Array.Empty<string>() : ["--confirm", confirm],
            "--profile", Path.GetFileName(f.Root)], Path.GetDirectoryName(f.Root)!, () => refused, output, error, async endpoint =>
            {
                Interlocked.Increment(ref cliConnections);
                return channel ?? await LocalClient.ConnectAsync(endpoint);
            });
        return (exit, output.ToString(), error.ToString());
    }

    static StopResult CliResult(string output) =>
        System.Text.Json.JsonSerializer.Deserialize<StopResult>(output, ProtocolJson.Options)!;

    LocalServer AuditedStops(string profile)
    {
        var audit = new AgentAuditLog(profile, clock, logged.Enqueue);
        var service = new SessionService(source, new MachineInfo("fixture", "Fixture", "windows", "0.1.0"), stops: Stopper());
        host.Hub.Handler = (channel, op, data) => service.HandleAsync(channel, op, data, null, audit);
        return LocalServer.Start(LocalEndpoint.For(f.Root), LocalApi.Handler(service, null!,
            new FixedCallerGuard(new Caller(CallerKind.App, "fixture")), audit: audit));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Stop_gate_evidence_precedes_dispatch_and_credits_one_ended_incarnation_not_replays(bool relayPath, bool forced)
    {
        var profile = Path.Combine(f.Root, "gate");
        List<AuditCommands.Row> Rows() => GateAuditProjection.Load(profile).Rows;
        var before = -1;
        injector.OnInject = forced ? null : (pid, _) => { before = Rows().Count; control.Exit(pid); };
        await using var local = AuditedStops(profile);
        await using var pipe = await LocalClient.ConnectAsync(LocalEndpoint.For(f.Root));
        IClientChannel channel = relayPath ? new RelayClientChannel(client.Hub, await OpenAsync()) : pipe;
        async Task<StopResult> Send(string request)
        {
            var response = await channel.RequestAsync(Ops.SessionStop, new
            {
                id = Id, request, run = Guid.NewGuid(), path = relayPath ? "local" : "relay",
                actorKind = "ha-component", reason = "private stop prompt and path",
            });
            Assert.True(response.GetProperty("ok").GetBoolean(), response.GetRawText());
            return response.GetProperty("result").Deserialize<StopResult>(ProtocolJson.Options)!;
        }
        var request = Guid.NewGuid().ToString();
        var result = await Send(request);
        Assert.Equal(StopOutcome.Ended, result.Outcome);
        Assert.Equal(forced, result.Forced == true);
        if (!forced) { Assert.Equal(1, before); }
        Assert.Equal(result, await Send(request));
        Assert.Equal(StopOutcome.Stale, (await Send(Guid.NewGuid().ToString())).Outcome);
        Assert.Single(injector.Plans);
        var rows = Rows();
        Assert.Equal(new[] { "intent", "terminal" }, rows.Select(r => r.Gate!.Phase));
        Assert.Equal("ended", rows[1].Outcome);
        Assert.All(rows, r =>
        {
            Assert.Equal(Ops.SessionStop, r.Action);
            Assert.Equal(Id, r.Target);
            Assert.Equal(relayPath ? "relay" : "local", r.Gate!.Path);
            Assert.Equal("person-client", r.Gate.ActorKind);
            Assert.Equal(Guid.Empty, r.Gate.Run);
            Assert.Null(r.DataSha256);
            Assert.Null(r.TextLength);
        });
        Assert.NotEqual(Guid.Empty, rows[0].Gate!.Incarnation);
        Assert.Equal(rows[0].Gate!.Operation, rows[1].Gate!.Operation);
        Assert.Equal(rows[0].Gate!.Incarnation, rows[1].Gate!.Incarnation);
        Assert.DoesNotContain("private", string.Concat(Directory.GetFiles(Path.Combine(profile, "audit")).Select(File.ReadAllText)));
        var run = Guid.NewGuid();
        var qualified = Path.Combine(f.Root, "qualified");
        foreach (var row in rows)
        {
            Assert.True(new AgentAuditLog(qualified).Append(new AgentAuditEntry(row.Direction!, row.Request!, row.Principal,
                row.Chain!, row.Action, row.Target!, row.Outcome, Gate: row.Gate! with { Run = run })));
        }
        var report = GateAuditProjection.Read(qualified, run);
        Assert.Equal(1, Assert.Single(report.Totals).Successes);
        Assert.False(report.Invalidated);
        Assert.Empty(report.IncompleteReasons);
    }

    [Fact]
    public async Task An_HA_stop_through_the_connectors_composed_delegate_is_attributed_to_the_connector_and_counted_by_the_gate()
    {
        var stopper = Stopper();
        await WorkingAsync();
        var stop = HaRunning.StopDelegate(stopper, source, new AgentAuditLog(StopAuditProfile, clock, logged.Enqueue))!;
        var arm = await stop(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString() }, CancellationToken.None);
        Assert.Equal(StopOutcome.Confirm, arm.Outcome);

        var confirm = new StopRequest { Id = Id, Request = Guid.NewGuid().ToString(), Confirm = arm.Confirm };
        Assert.Equal(StopOutcome.Ended, (await stop(confirm, CancellationToken.None)).Outcome);
        // The same press again is answered from its record: no new row, so the gate does not count it twice.
        var rows = StopRows().Count;
        Assert.Equal(StopOutcome.Ended, (await stop(confirm, CancellationToken.None)).Outcome);
        Assert.Equal(rows, StopRows().Count);

        Assert.All(StopRows(), row =>
        {
            Assert.Equal(("legacy-ha", "ha-component"), (row.Gate!.Path, row.Gate.ActorKind));
            Assert.Equal("ha:connector", row.Principal);
        });
        // Each press that reaches the host over HA is a dispatch: the one that asked for confirmation and the one that confirmed it.
        Assert.Equal(2, GateAuditProjection.ReadWindow(StopAuditProfile, clock.GetUtcNow().AddHours(-1)).LegacyHaDispatches);
    }

    [Fact]
    public async Task With_no_audit_log_the_HA_stop_delegate_still_stops()
    {
        var stopper = Stopper();
        await WorkingAsync();
        var stop = HaRunning.StopDelegate(stopper, source, null)!;
        var arm = await stop(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString() }, CancellationToken.None);

        Assert.Equal(StopOutcome.Ended, (await stop(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString(), Confirm = arm.Confirm }, CancellationToken.None)).Outcome);
    }

    // The audit is readable but refuses the intent (its quota is exhausted): the stop is still performed and recorded as unaudited.
    [Fact]
    public async Task An_HA_stop_is_still_performed_when_the_audit_is_readable_but_refuses_the_intent()
    {
        var audit = new AgentAuditLog(StopAuditProfile, clock, logged.Enqueue, maxBytes: 0);
        var stopper = Stopper();
        await WorkingAsync();
        var stop = HaRunning.StopDelegate(stopper, source, audit)!;
        var arm = await stop(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString() }, CancellationToken.None);

        Assert.Equal(StopOutcome.Ended, (await stop(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString(), Confirm = arm.Confirm }, CancellationToken.None)).Outcome);

        Assert.Contains(logged, l => l.StartsWith("audit_write_failed kind=stop ", StringComparison.Ordinal));
        Assert.True(audit.PendingUnauditedHa >= 1);
    }

    // OWNER DECISION (b): an HA stop is still performed when its audit row cannot be written; audit_write_failed is logged and the
    // count is flushed once at the next successful audit write, which the gate counts as an unaudited HA dispatch (FAIL).
    [Fact]
    public async Task An_HA_stop_is_still_performed_when_the_audit_cannot_be_written_and_counted_once_when_it_next_writes()
    {
        Directory.CreateDirectory(StopAuditProfile);
        var blocker = Path.Combine(StopAuditProfile, AgentAuditLog.FolderName);
        File.WriteAllText(blocker, "not a folder");
        var audit = new AgentAuditLog(StopAuditProfile, clock, logged.Enqueue);
        var stopper = Stopper();
        await WorkingAsync();
        var stop = HaRunning.StopDelegate(stopper, source, audit)!;
        var arm = await stop(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString() }, CancellationToken.None);

        Assert.Equal(StopOutcome.Ended, (await stop(new StopRequest { Id = Id, Request = Guid.NewGuid().ToString(), Confirm = arm.Confirm }, CancellationToken.None)).Outcome);

        // One event per press that reached the host over HA unaudited: the arm press and the confirming press.
        var lines = logged.Where(l => l.StartsWith("audit_write_failed", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, lines.Length);
        Assert.All(lines, line => Assert.Matches(@"^audit_write_failed kind=stop session=[A-Za-z0-9._-]{1,64} at=\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(\.\d+)?Z$", line));
        Assert.Equal(2, audit.PendingUnauditedHa);
        File.Delete(blocker);
        var pending = audit.PendingUnauditedHa;
        Assert.True(audit.Append(new AgentAuditEntry("local", "r1", "someone", [], "agent.note", "x", "ok")));
        Assert.True(audit.Append(new AgentAuditEntry("local", "r2", "someone", [], "agent.note", "x", "ok")));
        Assert.Equal(pending.ToString(), Assert.Single(StopRows(), r => r.Action == "audit_write_failed").Target);
        var report = GateAuditProjection.ReadWindow(StopAuditProfile, clock.GetUtcNow().AddHours(-1));
        Assert.Equal(pending, report.LegacyHaDispatches);
        Assert.Equal(GateVerdictKind.Fail, GateVerdict.Evaluate(report, new GateMessageEvidence(500, 0)).Kind);
    }

    // Owner decision (A), Dec 12: a person's End proceeds when the stop audit cannot be read, recorded as unaudited (as HA's is).
    [Fact]
    public async Task An_unreadable_stop_audit_still_ends_a_persons_stop_and_records_it_unaudited()
    {
        var profile = Path.Combine(f.Root, "gate");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "audit"), "blocked");
        await using var local = AuditedStops(profile);
        await using var channel = await LocalClient.ConnectAsync(LocalEndpoint.For(f.Root));
        var response = await channel.RequestAsync(Ops.SessionStop, new { id = Id, request = Guid.NewGuid().ToString() });
        Assert.Equal("ended", response.GetProperty("result").GetProperty("outcome").GetString());
        Assert.Contains(logged, l => l.StartsWith("audit_write_failed kind=stop ", StringComparison.Ordinal));
    }

    // The fallback still binds the request to its caller in memory: another person cannot join or read it.
    [Fact]
    public async Task An_unaudited_persons_stop_keeps_its_request_bound_to_its_caller()
    {
        Directory.CreateDirectory(StopAuditProfile);
        File.WriteAllText(Path.Combine(StopAuditProfile, AgentAuditLog.FolderName), "blocked");
        var stopper = Stopper();
        var request = Guid.NewGuid().ToString();
        Assert.Equal(StopOutcome.Ended, (await AuditStopAsync(stopper, request: request, principal: "person:a")).Outcome);
        var other = await AuditStopAsync(stopper, request: request, principal: "person:b");
        Assert.Equal((StopOutcome.Refused, "the stop request belongs to another operation"), (other.Outcome, other.Reason));
    }

    // Eng's C3: the retention window is the stop idempotency window. Live rows decide first; a request whose day retention retired
    // is refused as expired from the device-key stop index, on the audited path and on the fallback when the audit is incomplete.
    [Fact]
    public async Task A_replay_of_a_stop_request_whose_day_retention_retired_is_refused_as_expired_and_never_performed()
    {
        using var deviceKey = P256KeyPair.Generate();
        var stopper = Stopper();
        Task<StopResult> Stop(string request, string path = "local") => StopAudit.StopAsync(stopper, source,
            new AgentAuditLog(StopAuditProfile, clock, logged.Enqueue) { DeviceKey = deviceKey },
            new StopRequest { Id = Id, Request = request }, path, path == "legacy-ha" ? "ha:connector" : "person:local");
        var request = Guid.NewGuid().ToString();
        Assert.Equal(StopOutcome.Ended, (await Stop(request)).Outcome);
        Assert.Equal(StopOutcome.Ended, (await Stop(request)).Outcome);
        for (var day = 0; day < 2; day++)
        {
            clock.Advance(TimeSpan.FromDays(31));
            Assert.True(new AgentAuditLog(StopAuditProfile, clock, logged.Enqueue) { DeviceKey = deviceKey }
                .Append(new AgentAuditEntry("local", "r", "someone", [], "agent.note", "x", "ok")));
        }
        Assert.DoesNotContain(StopRows(), r => r.Request == request);
        var plans = injector.Plans.Count;

        foreach (var path in new[] { "local", "relay", "legacy-ha" })
        {
            var replay = await Stop(request, path);
            Assert.Equal(StopOutcome.Refused, replay.Outcome);
            Assert.Contains("has expired", replay.Reason!, StringComparison.Ordinal);
        }
        Assert.Equal(StopOutcome.Stale, (await Stop(Guid.NewGuid().ToString())).Outcome);

        File.AppendAllText(Directory.GetFiles(Path.Combine(StopAuditProfile, AgentAuditLog.FolderName), "agents-*.jsonl").Max()!, "not a row\n");
        Assert.False(GateAuditProjection.Load(StopAuditProfile).Complete);
        Assert.Contains("has expired", (await Stop(request, "legacy-ha")).Reason!, StringComparison.Ordinal);
        Assert.Contains("has expired", (await Stop(request)).Reason!, StringComparison.Ordinal);
        Assert.Equal(StopOutcome.Stale, (await Stop(Guid.NewGuid().ToString())).Outcome);
        Assert.Equal(plans, injector.Plans.Count);

        Assert.DoesNotContain(logged, line => line.Contains("stops.index", StringComparison.Ordinal));
        var index = Path.Combine(StopAuditProfile, AgentAuditLog.FolderName, AgentAuditLog.StopIndexName);
        File.WriteAllText(index, File.ReadAllText(index).Replace(request, Guid.NewGuid().ToString(), StringComparison.Ordinal));
        Assert.Equal(StopOutcome.Stale, (await Stop(request)).Outcome);
        Assert.Contains(logged, line => line.Contains("stops.index failed verification", StringComparison.Ordinal));
    }

    string StopAuditProfile => Path.Combine(f.Root, "gate");
    List<AuditCommands.Row> StopRows() => GateAuditProjection.Load(StopAuditProfile).Rows;
    Task<StopResult> AuditStopAsync(StopService stopper, string id = Id, string? request = null, string? confirm = null,
        string path = "local", string? principal = null, ClientIdentity? client = null) =>
        StopAudit.StopAsync(stopper, source, new AgentAuditLog(StopAuditProfile, clock, logged.Enqueue),
            new StopRequest { Id = id, Request = request ?? Guid.NewGuid().ToString(), Confirm = confirm },
            path, principal ?? (path == "legacy-ha" ? "ha:connector" : "person:local"), client: client);

    [Theory]
    [InlineData("relay", true, "app", "windows")]
    [InlineData("relay", false, null, null)]
    [InlineData("local", true, null, null)]
    [InlineData("legacy-ha", true, null, null)]
    public async Task A_relay_stop_carries_the_client_from_the_roster_and_every_other_stop_carries_none(string path, bool given, string? kind, string? platform)
    {
        var stopper = Stopper();
        stopper.LaunchHeld = _ => "fixture launch is not ready";
        var client = given ? new ClientIdentity("app", "windows") : null;
        var arm = await AuditStopAsync(stopper, path: path, principal: path == "relay" ? "person:0123456789abcdef" : null, client: client);
        Assert.Equal(StopOutcome.Confirm, arm.Outcome);
        var rows = StopRows();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, row => Assert.Equal((kind, platform), (row.Gate!.ClientKind, row.Gate.ClientPlatform)));
    }
    GateAuditReport QualifiedStopReport()
    {
        var (rows, complete) = GateAuditProjection.Load(StopAuditProfile);
        var run = Guid.NewGuid();
        return GateAuditProjection.Project(rows.Select(row => row with { Gate = row.Gate! with { Run = run } }).ToArray(), complete, run);
    }

    [Theory]
    [InlineData(Other, "person:local")]
    [InlineData(Id, "person:other")]
    [InlineData(Other, "person:other")]
    [InlineData(Id, "person:local")]
    public async Task Overlapping_stop_requests_keep_one_operation_and_refuse_foreign_joins(string target, string principal)
    {
        var sameOwner = target == Id && principal == "person:local";
        if (sameOwner)
        {
            injector.OnInject = null;
            control.TerminateWorks = false;
        }
        var stopper = Stopper();
        var request = Guid.NewGuid().ToString();
        await gate.WaitToTypeAsync();
        gate.TypingQueued = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = AuditStopAsync(stopper, request: request);
        Task<StopResult> overlapping;
        try
        {
            await gate.TypingQueued.Task.WaitAsync(Patience);
            Assert.Empty(StopRows());
            overlapping = AuditStopAsync(stopper, target, request, principal: principal);
        }
        finally { gate.DoneTyping(); }
        var firstResult = await first.WaitAsync(Patience);
        Assert.Equal(sameOwner ? StopOutcome.Failed : StopOutcome.Ended, firstResult.Outcome);
        Assert.Equal(sameOwner ? StopOutcome.Failed : StopOutcome.Refused, (await overlapping.WaitAsync(Patience)).Outcome);
        var third = await AuditStopAsync(stopper, target, request, principal: principal);
        Assert.Equal(sameOwner ? StopOutcome.Failed : StopOutcome.Refused, third.Outcome);
        if (sameOwner)
        {
            Assert.Equal(firstResult, third);
        }
        Assert.Equal(sameOwner ? StopOutcome.Failed : StopOutcome.Ended, (await AuditStopAsync(stopper, request: request)).Outcome);
        Assert.Equal(2, StopRows().Count);
        Assert.Single(StopRows().Select(row => row.Gate!.Operation).Distinct());
        Assert.Single(injector.Plans);
        Assert.Equal(sameOwner ? new[] { Pid } : Array.Empty<int>(), control.Terminated);
    }

    [Theory]
    [InlineData("local", true)]
    [InlineData("local", false)]
    [InlineData("legacy-ha", true)]
    [InlineData("legacy-ha", false)]
    public async Task Stop_confirmation_records_intent_and_confirm_but_credits_only_one_confirmed_end(string path, bool working)
    {
        var stopper = Stopper();
        if (working) { await WorkingAsync(); }
        else { stopper.LaunchHeld = _ => "fixture launch is not ready"; }
        var arm = await AuditStopAsync(stopper, path: path);
        Assert.Equal(StopOutcome.Confirm, arm.Outcome);
        Assert.NotEmpty(arm.Confirm!);
        var rows = StopRows();
        Assert.Equal(new[] { "intent", "terminal" }, rows.Select(row => row.Gate!.Phase));
        Assert.Equal("confirm", rows[1].Outcome);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
        Assert.Equal(0, Assert.Single(QualifiedStopReport().Totals).Successes);
        Assert.Empty(QualifiedStopReport().IncompleteReasons);
        var request = Guid.NewGuid().ToString();
        var ended = await AuditStopAsync(stopper, request: request, confirm: arm.Confirm, path: path);
        Assert.Equal(StopOutcome.Ended, ended.Outcome);
        Assert.Equal(!working, ended.Forced == true);
        Assert.Equal(ended, await AuditStopAsync(stopper, request: request, confirm: arm.Confirm, path: path));
        Assert.Equal(1, injector.Plans.Count + control.Terminated.Count);
        Assert.Equal(new[] { "confirm", "ended" }, StopRows().Where(row => row.Gate!.Phase == "terminal").Select(row => row.Outcome));
        Assert.All(StopRows(), row => Assert.Equal((path, path == "legacy-ha" ? "ha-component" : "person-client"),
            (row.Gate!.Path, row.Gate.ActorKind)));
        var report = QualifiedStopReport();
        Assert.Equal(1, Assert.Single(report.Totals).Successes);
        Assert.Empty(report.IncompleteReasons);
        Assert.False(report.Invalidated);
    }

    [Theory]
    [InlineData("local", false)]
    [InlineData("local", true)]
    [InlineData("legacy-ha", false)]
    [InlineData("legacy-ha", true)]
    public async Task Terminal_only_stop_refusals_and_busy_results_are_neither_credit_nor_unresolved(string path, bool busy)
    {
        var claim = Guid.NewGuid();
        if (busy) { Assert.True(gate.TryClaim(Id, claim)); }
        else { control.Refusal = "fixture process refuses access"; }
        StopResult result;
        try { result = await AuditStopAsync(Stopper(), path: path); }
        finally { gate.Release(Id, claim); }
        Assert.Equal(busy ? StopOutcome.Busy : StopOutcome.Refused, result.Outcome);
        Assert.Equal("terminal", Assert.Single(StopRows()).Gate!.Phase);
        var report = QualifiedStopReport();
        Assert.Equal(0, Assert.Single(report.Totals).Successes);
        Assert.Empty(report.IncompleteReasons);
        Assert.False(report.Invalidated);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    [Fact]
    public async Task Reconstructing_stop_admission_refuses_a_recorded_confirmation_without_another_effect()
    {
        await WorkingAsync();
        var request = Guid.NewGuid().ToString();
        Assert.Equal(StopOutcome.Confirm, (await AuditStopAsync(Stopper(), request: request)).Outcome);
        var before = StopRows().ToArray();
        Assert.Equal(StopOutcome.Refused, (await AuditStopAsync(Stopper(), request: request)).Outcome);
        Assert.Equal(before, StopRows().ToArray());
        Assert.Equal(0, Assert.Single(QualifiedStopReport().Totals).Successes);
        Assert.Empty(QualifiedStopReport().IncompleteReasons);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    [Fact]
    public async Task A_failed_stop_terminal_write_leaves_the_confirmed_effect_unresolved()
    {
        var folder = Path.Combine(StopAuditProfile, AgentAuditLog.FolderName);
        var held = folder + ".held";
        injector.OnInject = (pid, _) => { Directory.Move(folder, held); File.WriteAllText(folder, "blocked"); control.Exit(pid); };
        StopResult result;
        try { result = await AuditStopAsync(Stopper()); }
        finally
        {
            if (File.Exists(folder)) { File.Delete(folder); Directory.Move(held, folder); }
        }
        Assert.Equal(StopOutcome.Ended, result.Outcome);
        Assert.Single(injector.Plans);
        Assert.Equal("intent", Assert.Single(StopRows()).Gate!.Phase);
        var report = QualifiedStopReport();
        Assert.Equal(0, Assert.Single(report.Totals).Successes);
        Assert.Contains("unresolved-intent", report.IncompleteReasons);
        Assert.False(report.Invalidated);
        Assert.Contains(logged, line => line.Contains("agent audit log could not write", StringComparison.Ordinal));
    }

    // HA deletion gate E4(f) (docs/design/ha-gate-counters.md; Part of #1396): an HA stop whose terminal audit write fails AFTER dispatch
    // leaves only its intent row. The windowed gate must read it as an HA dispatch with an unresolved intent: FAIL ha-fallback, never PASS.
    [Fact]
    public async Task A_failed_HA_stop_terminal_write_reaches_the_window_gate_as_an_ha_fallback_with_an_unresolved_intent()
    {
        var since = clock.GetUtcNow().AddMinutes(-1);
        var folder = Path.Combine(StopAuditProfile, AgentAuditLog.FolderName);
        var held = folder + ".held";
        injector.OnInject = (pid, _) => { Directory.Move(folder, held); File.WriteAllText(folder, "blocked"); control.Exit(pid); };
        StopResult result;
        try { result = await AuditStopAsync(Stopper(), path: "legacy-ha"); }
        finally
        {
            if (File.Exists(folder)) { File.Delete(folder); Directory.Move(held, folder); }
        }
        Assert.Equal(StopOutcome.Ended, result.Outcome);
        Assert.Single(injector.Plans);
        Assert.Contains(logged, line => line.Contains("agent audit log could not write", StringComparison.Ordinal));
        var intent = Assert.Single(StopRows());
        Assert.Equal(("intent", "legacy-ha", "ha-component"), (intent.Gate!.Phase, intent.Gate.Path, intent.Gate.ActorKind));

        var report = GateAuditProjection.ReadWindow(StopAuditProfile, since);
        Assert.Equal(1, report.LegacyHaDispatches);
        Assert.Contains("unresolved-intent", report.IncompleteReasons);
        var verdict = GateVerdict.Evaluate(report, new GateMessageEvidence(500, 0));
        Assert.Equal(GateVerdictKind.Fail, verdict.Kind);
        Assert.Contains("ha-fallback: 1 legacy-ha dispatches", verdict.Reasons);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cli_stop_idle_session_ends_on_one_press(bool forced)
    {
        if (forced) { injector.OnInject = null; }
        await using var local = CliServer();
        var result = await CliAsync();
        Assert.Equal(0, result.Exit);
        Assert.Equal(StopOutcome.Ended, CliResult(result.Output).Outcome);
        Assert.Equal(forced, CliResult(result.Output).Forced == true);
        Assert.Equal("", result.Error);
        Assert.Single(injector.Plans);
        Assert.Null(source.Get(Id));
    }

    [Fact]
    public async Task Cli_stop_busy_session_arms_then_ends_only_on_a_second_press_with_its_token()
    {
        await WorkingAsync();
        await using var local = CliServer();
        var first = await CliAsync();
        Assert.Equal(3, first.Exit);
        var armed = CliResult(first.Output);
        Assert.Equal(StopOutcome.Confirm, armed.Outcome);
        Assert.Equal(10, armed.ConfirmSeconds);
        Assert.NotEmpty(armed.Confirm!);
        Assert.Equal(3, (await CliAsync()).Exit);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
        var secondPress = await CliAsync(armed.Confirm);
        Assert.Equal(0, secondPress.Exit);
        Assert.Equal(StopOutcome.Ended, CliResult(secondPress.Output).Outcome);
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task Cli_stop_with_a_stale_confirmation_does_not_end_the_session()
    {
        await WorkingAsync();
        await using var local = CliServer();
        var first = await CliAsync();
        Assert.Equal(3, first.Exit);
        var token = CliResult(first.Output).Confirm;
        clock.Advance(TimeSpan.FromSeconds(11));
        var late = await CliAsync(token);
        Assert.Equal(3, late.Exit);
        Assert.Equal(StopOutcome.Confirm, CliResult(late.Output).Outcome);
        Assert.NotEqual(token, CliResult(late.Output).Confirm);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    [Fact]
    public async Task Cli_stop_from_an_agent_child_is_refused()
    {
        await using var local = CliServer(CallerKind.Agent);
        var early = await CliAsync(refused: true);
        Assert.Equal(4, early.Exit);
        Assert.Equal("", early.Output);
        Assert.Contains("refused", early.Error);
        Assert.Equal(0, Volatile.Read(ref cliConnections));
        var hostRefusal = await CliAsync();
        Assert.Equal(4, hostRefusal.Exit);
        Assert.Equal("", hostRefusal.Output);
        Assert.Contains("refused", hostRefusal.Error);
        Assert.Equal(1, Volatile.Read(ref cliConnections));
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("stop", Id, "--profile")]
    [InlineData("stop", Id, "--profile", "../outside")]
    [InlineData("stop", Id, "--confirm")]
    [InlineData("stop", Id, "--confirm", "<invalid>")]
    [InlineData("stop", Id, "--confirm", "a", "--confirm", "b")]
    [InlineData("stop", Id, "--unknown", "value")]
    public async Task Cli_stop_invalid_arguments_never_connect(params string[] args)
    {
        await using var local = CliServer();
        var result = await CliAsync(args: args);
        Assert.Equal(2, result.Exit);
        Assert.Equal("", result.Output);
        Assert.NotEmpty(result.Error);
        Assert.Equal(0, Volatile.Read(ref cliConnections));
        Assert.Empty(injector.Plans);
        Assert.Equal(0, (await CliAsync()).Exit);
        Assert.Equal(1, Volatile.Read(ref cliConnections));
    }

    [Fact]
    public async Task Cli_stop_pipe_admission_refusal_is_redacted_and_exits_four()
    {
        const string privateReason = "private-admission-account-and-machine";
        var stops = 0;
        await using var local = LocalServer.Start(LocalEndpoint.For(f.Root), async (channel, op, _) =>
        {
            if (op == Ops.Hello)
            {
                await channel.SendEventAsync(LocalServer.RefusedEvent, new { reason = privateReason });
                throw new InvalidOperationException(privateReason);
            }
            Interlocked.Increment(ref stops);
            return new StopResult(StopOutcome.Ended);
        });
        var result = await CliAsync();
        Assert.Equal(4, result.Exit);
        Assert.Equal("", result.Output);
        Assert.Contains("refused", result.Error);
        Assert.DoesNotContain(privateReason, result.Error);
        Assert.Equal(0, Volatile.Read(ref stops));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cli_stop_waits_past_thirty_seconds_for_a_result_or_connection_failure(bool disconnected)
    {
        var pending = new PendingStopChannel(clock);
        var stopping = CliAsync(channel: pending);
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.False(stopping.IsCompleted);
        if (disconnected) { pending.Response.SetException(new IOException("private-connection-detail")); }
        else
        {
            pending.Response.SetResult(System.Text.Json.JsonSerializer.SerializeToElement(
                new { ok = true, result = new StopResult(StopOutcome.Ended) }, ProtocolJson.Options));
        }
        var result = await stopping;
        Assert.Equal(disconnected ? 1 : 0, result.Exit);
        if (disconnected)
        {
            Assert.Equal("", result.Output);
            Assert.Contains("stop result unavailable", result.Error);
            Assert.DoesNotContain("private-connection-detail", result.Error);
        }
        else { Assert.Equal(StopOutcome.Ended, CliResult(result.Output).Outcome); }
    }

    sealed class PendingStopChannel(FakeTimeProvider time) : IClientChannel
    {
        public readonly TaskCompletionSource<System.Text.Json.JsonElement> Response = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PeerId => "fixture";
        public string PeerName => "Fixture";
        public string PeerKind => "host";
        public bool IsOpen => true;
        public Task Closed => throw new NotSupportedException();
        public Exception? CloseReason => null;
        public System.Threading.Channels.ChannelReader<ChannelEvent> Events => throw new NotSupportedException();
        public Task<System.Text.Json.JsonElement> RequestAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<System.Text.Json.JsonElement>? progress = null)
        {
            if (op == Ops.Hello)
            {
                return Task.FromResult(System.Text.Json.JsonSerializer.SerializeToElement(
                    new { ok = true, result = new HelloResult(1, new MachineInfo("fixture", "Fixture", "windows", "0.1.0"), []) }, ProtocolJson.Options));
            }
            Assert.Equal(Ops.SessionStop, op);
            return Response.Task.WaitAsync(timeout ?? TimeSpan.FromSeconds(15), time, ct);
        }
        public Task<(System.Text.Json.JsonElement Response, long EventsBefore)> RequestOrderedAsync(string op, object? data = null, TimeSpan? timeout = null, CancellationToken ct = default, Action<System.Text.Json.JsonElement>? progress = null) => throw new NotSupportedException();
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => throw new NotSupportedException();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task Cli_stop_refusal_does_not_echo_host_details()
    {
        probe.Reason = "private-network-account-and-machine";
        await using var local = CliServer();
        var result = await CliAsync();
        Assert.Equal(4, result.Exit);
        Assert.Equal(StopOutcome.Refused, CliResult(result.Output).Outcome);
        Assert.Null(CliResult(result.Output).Reason);
        Assert.DoesNotContain(probe.Reason, result.Output + result.Error);
        Assert.Empty(injector.Plans);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"outcome":0}""")]
    [InlineData("""{"outcome":"unknown"}""")]
    [InlineData("""{"outcome":"confirm"}""")]
    [InlineData("""{"outcome":"confirm","confirm":"bad!","confirmSeconds":10}""")]
    public async Task Cli_stop_unreadable_result_is_never_reported_as_ended(string response)
    {
        await using var local = CliServer(response: response);
        var result = await CliAsync();
        Assert.Equal(1, result.Exit);
        Assert.DoesNotContain("ended", result.Output);
        Assert.NotEmpty(result.Output + result.Error);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task Cli_stop_does_not_end_a_replacement_process()
    {
        await WorkingAsync();
        await using var local = CliServer();
        var first = await CliAsync();
        Assert.Equal(3, first.Exit);
        control.Run(AgentKind.Copilot, Pid, Started.AddMinutes(5));
        await source.RefreshAsync();
        var replaced = await CliAsync(CliResult(first.Output).Confirm);
        Assert.Equal(3, replaced.Exit);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    static async Task<string[]> CapabilitiesAsync(SecureChannel ch)
    {
        var hello = await ch.RequestAsync(Ops.Hello, new { });
        return [.. hello.GetProperty("result").GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()!)];
    }

    async Task WorkingAsync()
    {
        Fixture.Append(events, Copilot.User("next", second++), Copilot.TurnStart(second++),
            Copilot.ToolStart("t" + second, "powershell", new { command = "dotnet test" }, second++));
        await source.RefreshAsync();
    }

    string[] Typed => [.. injector.Plans.Select(p => $"{p.Pid}:{string.Join('|', p.Plan.Sends.Select(s => s.Text + (s.Enter ? "⏎" : "")))}")];

    [Fact]
    public async Task Hello_offers_ending_sessions_only_while_agent_ha_bridge_is_not_running_and_only_where_a_stopper_can_act()
    {
        var ch = await OpenAsync();
        Assert.Equal([Capabilities.SessionsRead, Capabilities.SessionsPatch, Capabilities.SessionsHandles, Capabilities.HelloChanged, Capabilities.SessionsFocus, HistoryProtocol.Capability, Capabilities.SessionsStop, Capabilities.Load], await CapabilitiesAsync(ch));

        probe.Reason = "agent-ha-bridge is running for this user";
        Assert.Equal([Capabilities.SessionsRead, Capabilities.SessionsPatch, Capabilities.SessionsHandles, Capabilities.HelloChanged, Capabilities.SessionsFocus, HistoryProtocol.Capability, Capabilities.Load], await CapabilitiesAsync(ch));
        probe.Reason = null;

        Serve(new UnsupportedPlatformStopper());
        Assert.Equal([Capabilities.SessionsRead, Capabilities.SessionsPatch, Capabilities.SessionsHandles, Capabilities.HelloChanged, Capabilities.SessionsFocus, HistoryProtocol.Capability, Capabilities.Load], await CapabilitiesAsync(ch));
        Assert.Equal(("refused", "ending sessions is not supported on this platform yet; end it at the machine"), Pair(await StopAsync(ch)));
        Serve(Stopper(platform: false));
        Assert.Equal([Capabilities.SessionsRead, Capabilities.SessionsPatch, Capabilities.SessionsHandles, Capabilities.HelloChanged, Capabilities.SessionsFocus, HistoryProtocol.Capability, Capabilities.Load], await CapabilitiesAsync(ch));
        Assert.Equal("refused", (await StopAsync(ch)).Outcome_);
        Serve(null);
        Assert.Equal("this host does not end sessions; end it at the machine", (await StopAsync(ch)).Reason);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Copilot was started here and its window has not been seen ready")]
    public async Task An_idle_session_whose_launch_is_not_ready_needs_confirmation_and_is_ended_without_typing_exit(string held)
    {
        var stopper = Stopper();
        stopper.LaunchHeld = id => id == Id ? held : null;
        Serve(stopper);

        await AssertIdleNeedsConfirmationWithoutTypingAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_idle_session_whose_transcript_cannot_be_read_needs_confirmation_and_is_ended_without_typing_exit(bool missing)
    {
        if (missing) { File.Delete(events); }
        using var locked = missing ? null : new FileStream(events, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        await AssertIdleNeedsConfirmationWithoutTypingAsync();
    }

    async Task AssertIdleNeedsConfirmationWithoutTypingAsync()
    {
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);
        Assert.Null(source.Get(Id)!.Question);
        var ch = await OpenAsync();

        var first = await StopAsync(ch);
        Assert.Equal(("confirm", 10), (first.Outcome_, first.Seconds));
        Assert.NotEmpty(first.Confirm!);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);

        foreach (var invalid in new[] { "", new string('x', Stops.MaxConfirmLength + 1) })
        {
            var refused = await StopAsync(ch, invalid);
            Assert.Equal(("refused", "the confirmation is not one this host issued"), Pair(refused));
            Assert.Empty(injector.Plans);
            Assert.Empty(control.Terminated);
        }
        Assert.Equal("confirm", (await StopAsync(ch, new string('x', Stops.MaxConfirmLength))).Outcome_);
        Assert.Equal("confirm", (await StopAsync(ch)).Outcome_);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);

        clock.Advance(TimeSpan.FromSeconds(11));
        var late = await StopAsync(ch, first.Confirm);
        Assert.Equal("confirm", late.Outcome_);
        Assert.NotEmpty(late.Confirm!);
        Assert.NotEqual(first.Confirm, late.Confirm);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);

        clock.Advance(TimeSpan.FromSeconds(9));
        var result = await StopAsync(ch, late.Confirm);
        Assert.Equal(("ended", (bool?)true), (result.Outcome_, result.Forced));
        Assert.Empty(injector.Plans);
        Assert.Equal([Pid], control.Terminated);
        Assert.Null(source.Get(Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_idle_session_ends_on_one_press_with_exit_typed_into_its_console_shows_as_ending_and_is_then_removed(bool emptyTranscript)
    {
        if (emptyTranscript) { File.WriteAllText(events, ""); }
        using var feed = source.Subscribe();
        var ch = await OpenAsync();

        var result = await StopAsync(ch);

        Assert.Equal(new Outcome("ended", null, null, null, null), result);
        Assert.Equal([$"{Pid}:/exit⏎"], Typed);
        Assert.Empty(control.Terminated);
        Assert.Null(source.Get(Id));
        var seen = new List<string>();
        while (feed.Events.TryRead(out var ev))
        {
            seen.Add(ev.Data switch { Session s => $"upsert {s.Status}", SessionRemoved => "remove", _ => ev.Name });
        }
        Assert.Equal(["upsert Idle", Events.SessionsSynced, "upsert Ending", "remove"], seen);
    }

    [Fact]
    public async Task An_empty_transcript_stop_shows_ending_but_does_not_report_ended_before_its_injection_finishes()
    {
        File.WriteAllText(events, "");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        injector.Gate = release.Task;
        var ch = await OpenAsync();

        var stopping = StopAsync(ch);
        Outcome result;
        try
        {
            var progressed = await Task.WhenAny(injector.Entered.Task, stopping);
            await progressed;
            Assert.Same(injector.Entered.Task, progressed);
            Assert.Equal(SessionStatus.Ending, source.Get(Id)!.Status);
            Assert.Equal([$"{Pid}:/exit⏎"], Typed);
            Assert.False(stopping.IsCompleted);
            Assert.Empty(control.Terminated);
        }
        finally
        {
            release.TrySetResult();
            result = await stopping;
        }

        Assert.Equal(new Outcome("ended", null, null, null, null), result);
        Assert.Null(source.Get(Id));
        Assert.Empty(control.Terminated);
    }

    [Fact]
    public async Task A_working_session_takes_a_second_press_with_the_token_the_first_returned_and_the_first_press_does_nothing()
    {
        source.QueueDeferral = _ => new("composer-unverified", f.Time.GetUtcNow(), f.Time.GetUtcNow(), 0, true) { LaneError = "composer-unverified" };
        await WorkingAsync();
        var ch = await OpenAsync();

        var first = await StopAsync(ch);

        Assert.Equal(("confirm", "this session is still working; the confirmation lapses in 10 s", 10), (first.Outcome_, first.Reason, first.Seconds));
        Assert.Matches("^[A-Za-z0-9_-]{22}$", first.Confirm);
        Assert.Empty(injector.Plans);
        Assert.Equal((SessionStatus.Working, SessionStatus.Working), (source.Get(Id)!.Status, source.GetForDelivery(Id)!.Status));

        // A second press without the token is another first press.
        Assert.Equal("confirm", (await StopAsync(ch)).Outcome_);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.Equal("ended", (await StopAsync(ch, first.Confirm)).Outcome_);
        Assert.Equal([$"{Pid}:/exit⏎"], Typed);
    }

    [Fact]
    public async Task A_second_press_after_the_window_lapsed_asks_again_rather_than_ending()
    {
        await WorkingAsync();
        var ch = await OpenAsync();
        var first = await StopAsync(ch);

        clock.Advance(TimeSpan.FromSeconds(11));
        var late = await StopAsync(ch, first.Confirm);

        Assert.Equal(("confirm", "the first press has lapsed; this session is still working; the confirmation lapses in 10 s"), (late.Outcome_, late.Reason));
        Assert.NotEqual(first.Confirm, late.Confirm);
        Assert.Empty(injector.Plans);
        // The press it asked for is good.
        Assert.Equal("ended", (await StopAsync(ch, late.Confirm)).Outcome_);
    }

    [Fact]
    public async Task A_confirmation_never_ends_a_process_that_replaced_the_one_the_first_press_saw()
    {
        await WorkingAsync();
        var ch = await OpenAsync();
        var first = await StopAsync(ch);

        // The same pid, now another process: the session was resumed and the id reused, and
        // discovery has seen it.
        control.Run(AgentKind.Copilot, Pid, Started.AddMinutes(5));
        await source.RefreshAsync();
        var replaced = await StopAsync(ch, first.Confirm);

        Assert.Equal(("confirm", "the session's process has changed since the first press; this session is still working; the confirmation lapses in 10 s"), (replaced.Outcome_, replaced.Reason));
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
        Assert.Equal("ended", (await StopAsync(ch, replaced.Confirm)).Outcome_);
    }

    [Fact]
    public async Task A_process_that_took_the_id_of_a_session_that_has_exited_is_never_ended_in_its_place()
    {
        var ch = await OpenAsync();

        // The idle session's CLI exited and another agent process took its pid, before any
        // discovery pass noticed: the card is still there, still idle.
        control.Exit(Pid);
        control.Run(AgentKind.Copilot, Pid, Started.AddMinutes(30));
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);

        Assert.Equal(("stale", "the session's process has ended"), Pair(await StopAsync(ch)));
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    [Fact]
    public async Task A_session_that_starts_working_while_its_one_press_waits_to_type_needs_a_second_press_after_all()
    {
        var other = f.CopilotSession(Other, Pid + 1, name: "Another");
        Fixture.Append(other, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        control.Run(AgentKind.Copilot, Pid + 1, Started);
        await source.RefreshAsync();
        Serve(Stopper(), Replier());
        var release = new TaskCompletionSource();
        injector.Gate = release.Task;
        injector.OnInject = null;
        var ch = await OpenAsync();

        // A reply to another session holds the one typing turn.
        _ = ch.RequestAsync(Ops.SessionReply, new { id = Other, request = Guid.NewGuid().ToString(), text = "hello" });
        await HostWait.UntilAsync(() => injector.Plans.Count == 1, "the reply to start typing", Patience);
        var stopping = StopAsync(ch);
        await HostWait.UntilAsync(() => Volatile.Read(ref control.Opens) == 2, "the stop to wait for the typing turn", Patience);
        source.QueueDeferral = _ => new("composer-unverified", f.Time.GetUtcNow(), f.Time.GetUtcNow(), 0, true) { LaneError = "composer-unverified" };
        await WorkingAsync();
        release.SetResult();

        var result = await stopping;
        Assert.Equal(("confirm", "the session is no longer idle; this session is still working; the confirmation lapses in 10 s"), Pair(result));
        Assert.DoesNotContain(injector.Plans, p => p.Pid == Pid);
        Assert.Empty(control.Terminated);
        Assert.Equal((SessionStatus.Working, SessionStatus.Working), (source.Get(Id)!.Status, source.GetForDelivery(Id)!.Status));
        // And its token is good for the second press.
        Assert.Equal("ended", (await StopAsync(ch, result.Confirm)).Outcome_);
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("launch")]
    [InlineData("question")]
    public async Task An_idle_session_that_becomes_unsafe_to_type_into_while_waiting_needs_confirmation(string state)
    {
        var stopper = Stopper();
        Serve(stopper);
        var ch = await OpenAsync();
        await gate.WaitToTypeAsync();
        Task<Outcome> stopping;
        try
        {
            stopping = StopAsync(ch);
            await HostWait.UntilAsync(() => Volatile.Read(ref control.Opens) == 2, "the stop to wait for the typing turn", Patience);
            switch (state)
            {
                case "unreadable": File.Delete(events); break;
                case "launch": stopper.LaunchHeld = _ => "not ready"; break;
                case "question": Fixture.Append(events, Copilot.ToolStart("q9", "ask_user", new { message = "Which?" }, 5, agentId: "a1")); break;
            }
        }
        finally { gate.DoneTyping(); }

        var first = await stopping;
        Assert.Equal("confirm", first.Outcome_);
        Assert.NotEmpty(first.Confirm!);
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
        var result = await StopAsync(ch, first.Confirm);
        Assert.Equal(("ended", (bool?)true), (result.Outcome_, result.Forced));
        Assert.Empty(injector.Plans);
        Assert.Equal([Pid], control.Terminated);
    }

    [Fact]
    public async Task A_token_confirms_only_the_session_it_was_given_for()
    {
        var other = f.CopilotSession(Other, Pid + 1, name: "Another");
        Fixture.Append(other, Copilot.User("go", 1), Copilot.TurnStart(2));
        control.Run(AgentKind.Copilot, Pid + 1, Started);
        await WorkingAsync();
        var ch = await OpenAsync();

        var first = await StopAsync(ch);
        var wrong = await StopAsync(ch, first.Confirm, id: Other);

        Assert.Equal("confirm", wrong.Outcome_);
        Assert.Empty(injector.Plans);
        Assert.Equal("ended", (await StopAsync(ch, first.Confirm)).Outcome_);
        Assert.NotNull(source.Get(Other));
    }

    [Fact]
    public async Task A_session_waiting_for_background_work_or_on_you_takes_two_presses_too()
    {
        // The main agent started a background agent and ended its own turn: idle, delegating.
        Fixture.Append(events, Copilot.User("delegate it", 5), Copilot.TurnStart(6), Copilot.Assistant("", 7, tools: ["t1"]),
            Copilot.ToolStart("t1", "task", new { name = "helper", description = "Help out", mode = "background" }, 7),
            Copilot.SubagentStarted("t1", "a1", 7), Copilot.ToolDone("t1", 8), Copilot.TurnEnd(8), Copilot.TurnStart(9),
            Copilot.User("the task prompt", 9, "a1"), Copilot.TurnStart(9, "a1"), Copilot.Assistant("Started it.", 10), Copilot.TurnEnd(11));
        await source.RefreshAsync();
        Assert.Equal((SessionStatus.Idle, 1), (source.Get(Id)!.Status, source.Get(Id)!.Activity.Background!.Agents));
        var ch = await OpenAsync();

        Assert.Equal("this session is waiting for background agents it started; the confirmation lapses in 10 s", (await StopAsync(ch)).Reason);

        Fixture.Append(events, Copilot.ToolStart("q1", "ask_user", new { message = "Which?" }, 12));
        await source.RefreshAsync();
        Assert.Equal("this session is waiting on you; the confirmation lapses in 10 s", (await StopAsync(ch)).Reason);
        Assert.Empty(injector.Plans);
    }

    [Fact]
    public async Task A_session_asking_a_question_is_terminated_without_exit_being_typed_which_would_answer_it()
    {
        Fixture.Append(events, Copilot.User("next", 5), Copilot.TurnStart(6), Copilot.ToolStart("q1", "ask_user", new { message = "Which?" }, 7));
        await source.RefreshAsync();
        var ch = await OpenAsync();
        var first = await StopAsync(ch);

        var result = await StopAsync(ch, first.Confirm);

        Assert.Equal(("ended", true), (result.Outcome_, result.Forced));
        Assert.Empty(injector.Plans);
        Assert.Equal([Pid], control.Terminated);
    }

    [Fact]
    public async Task An_idle_session_with_a_transcript_only_question_needs_confirmation_and_is_ended_without_typing_exit()
    {
        // Written after the session source's last pass, so only the transcript has it. (Since
        // #173 the source reports a subagent's question too, once it reads it.)
        Fixture.Append(events, Copilot.ToolStart("q9", "ask_user", new { message = "Which?" }, 5, agentId: "a1"));
        await AssertIdleNeedsConfirmationWithoutTypingAsync();
    }

    [Fact]
    public async Task A_session_that_does_not_exit_on_exit_is_terminated_after_the_grace_and_says_so()
    {
        injector.OnInject = null;
        var ch = await OpenAsync();

        var result = await StopAsync(ch);

        Assert.Equal(new Outcome("ended", null, null, null, true), result);
        Assert.Equal([$"{Pid}:/exit⏎"], Typed);
        Assert.Equal([Pid], control.Terminated);
        Assert.Null(source.Get(Id));
    }

    [Fact]
    public async Task A_stop_that_fails_before_it_is_tried_says_fixed_words_and_keeps_the_exceptions_text_in_the_log()
    {
        control.ThrowOnOpen = (1, new InvalidOperationException("SECRET-C:\\Users\\x\\denied.dll"));
        var ch = await OpenAsync();

        var result = await StopAsync(ch);

        Assert.Equal(("refused", "the machine couldn't end the session"), (result.Outcome_, result.Reason));
        Assert.Contains(logged, line => line.Contains("SECRET-C:\\Users\\x\\denied.dll"));
    }

    [Fact]
    public async Task A_stop_that_fails_part_way_says_fixed_words_with_check_at_the_machine_and_keeps_the_exceptions_text_in_the_log()
    {
        control.ThrowOnOpen = (2, new InvalidOperationException("SECRET-C:\\Users\\x\\denied.dll"));
        var ch = await OpenAsync();

        var result = await StopAsync(ch);

        Assert.Equal(("failed", "the machine couldn't finish ending the session; check at the machine"), (result.Outcome_, result.Reason));
        Assert.Contains(logged, line => line.Contains("SECRET-C:\\Users\\x\\denied.dll"));
    }

    [Theory]
    [InlineData("OS-DENIED: C:\\private\\session.exe")]
    [InlineData("OS-FAILURE: the handle is invalid\r\nsystem detail")]
    public async Task A_process_that_will_not_go_says_fixed_words_logs_the_OS_error_and_restores_its_status(string osError)
    {
        injector.OnInject = null;
        control.TerminateWorks = false;
        control.TerminateError = osError;
        var ch = await OpenAsync();

        var result = await StopAsync(ch);

        Assert.Equal(("failed", "the machine couldn't end the session"), (result.Outcome_, result.Reason));
        Assert.DoesNotContain(osError, result.Reason!);
        Assert.Contains(logged, line => line.Contains(osError, StringComparison.Ordinal));
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);
    }

    [Fact]
    public async Task What_the_host_must_not_end_is_refused_on_the_first_press_and_nothing_is_typed_or_terminated()
    {
        var ch = await OpenAsync();

        probe.Reason = "agent-ha-bridge is running for this user (AgentBridgeDaemon_x)";
        Assert.Equal(("refused", probe.Reason), Pair(await StopAsync(ch)));
        probe.Reason = null;

        control.Refusal = "the session runs as another user; end it at the machine";
        Assert.Equal(("refused", control.Refusal), Pair(await StopAsync(ch)));
        control.Refusal = null;

        Assert.Equal(("refused", "request must be a UUID"), Pair(await StopAsync(ch, request: "7")));
        Assert.Equal(("refused", "the confirmation is not one this host issued"), Pair(await StopAsync(ch, confirm: "<script>")));

        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    [Fact]
    public async Task Agent_ha_bridge_starting_after_the_press_stops_the_host_before_it_types()
    {
        var ch = await OpenAsync();

        // Free on arrival, running by the time the typing turn comes.
        probe.Answers = new Queue<string?>([null, "agent-ha-bridge is running for this user"]);
        var result = await StopAsync(ch);

        Assert.Equal(("refused", "agent-ha-bridge is running for this user"), (result.Outcome_, result.Reason));
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
        Assert.Equal(SessionStatus.Idle, source.Get(Id)!.Status);
    }

    [Fact]
    public async Task Ending_waits_for_an_answer_or_reply_being_typed_and_holds_the_session_against_them_until_it_has_gone()
    {
        Serve(Stopper(graceMs: 3000), Replier());
        var release = new TaskCompletionSource();
        injector.Gate = release.Task;
        injector.OnInject = (_, plan) => Fixture.Append(events, Copilot.Event("user.message", new { content = plan.Sends[0].Text, delivery = "idle" }, second++));
        var ch = await OpenAsync();

        var reply = ch.RequestAsync(Ops.SessionReply, new { id = Id, request = Guid.NewGuid().ToString(), text = "hello" });
        await HostWait.UntilAsync(() => injector.Plans.Count == 1, "the reply to start typing", Patience);
        Assert.Equal(("busy", "an answer or reply to this session is being delivered, or it is already being ended"), Pair(await StopAsync(ch)));
        release.SetResult();
        Assert.Equal("delivered", (await reply).GetProperty("result").GetProperty("outcome").GetString());

        // While the session is being ended (it ignores /exit), a reply is busy.
        Fixture.Append(events, Copilot.TurnStart(second++), Copilot.Assistant("Hello.", second++), Copilot.TurnEnd(second++));
        await source.RefreshAsync();
        injector.OnInject = null;
        var stopping = StopAsync(ch);
        await HostWait.UntilAsync(() => source.Get(Id)?.Status == SessionStatus.Ending, "the session to show as ending", Patience);
        var during = await ch.RequestAsync(Ops.SessionReply, new { id = Id, request = Guid.NewGuid().ToString(), text = "wait" });
        Assert.Equal("busy", during.GetProperty("result").GetProperty("outcome").GetString());
        Assert.Equal("busy", (await StopAsync(ch)).Outcome_);
        Assert.Equal(("ended", true), ((await stopping).Outcome_, (await stopping).Forced));
    }

    [Fact]
    public async Task A_repeated_request_returns_the_first_outcome_and_never_acts_again_even_on_a_new_channel()
    {
        await WorkingAsync();
        var ch = await OpenAsync();
        var request = Guid.NewGuid().ToString();

        var first = await StopAsync(ch, request: request);
        var again = await StopAsync(await OpenAsync(), request: request);
        Assert.Equal(first, again);

        var confirm = Guid.NewGuid().ToString();
        Assert.Equal("ended", (await StopAsync(ch, first.Confirm, confirm)).Outcome_);
        Assert.Equal("ended", (await StopAsync(await OpenAsync(), first.Confirm, confirm)).Outcome_);
        Assert.Single(injector.Plans);
    }

    [Fact]
    public async Task A_session_or_process_that_has_already_gone_is_stale()
    {
        var ch = await OpenAsync();

        Assert.Equal(("stale", "the session has ended"), Pair(await StopAsync(ch, id: Other)));
        f.Processes.Exit(AgentKind.Copilot, Pid);
        Assert.Equal(("stale", "the session's process has ended"), Pair(await StopAsync(ch)));
        Assert.Empty(injector.Plans);
        Assert.Empty(control.Terminated);
    }

    [Fact]
    public async Task A_claude_session_ends_the_same_way_with_exit_typed_into_its_own_process()
    {
        const string ClaudeId = "c1a0de00-0000-4000-8000-000000000001";
        var transcript = f.ClaudeTranscript(ClaudeId);
        Fixture.Append(transcript, Claude.User("hi", 1), Claude.Assistant(2, "end_turn", Claude.Text("Hello.")));
        f.ClaudeRegistration(ClaudeId, 300, transcript);
        control.Run(AgentKind.Claude, 300, Started);
        await source.RefreshAsync();
        Assert.Equal(SessionStatus.Idle, source.Get(ClaudeId)!.Status);
        var ch = await OpenAsync();

        Assert.Equal("ended", (await StopAsync(ch, id: ClaudeId)).Outcome_);
        Assert.Equal(["300:/exit⏎"], Typed);
        Assert.Null(source.Get(ClaudeId));
    }

    sealed class FakeProbe : IAgentHaBridgeProbe
    {
        public string? Reason;
        public Queue<string?>? Answers;

        public string? Active() => Answers is { Count: > 0 } queue ? queue.Dequeue() : Reason;
    }

    sealed class NoGuard : ITargetGuard
    {
        public string? Refuse(int processId) => null;
    }

    sealed class FakeInjector : IConsoleInjector
    {
        public readonly List<(int Pid, KeyPlan Plan)> Plans = [];
        public readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Action<int, KeyPlan>? OnInject;
        public Task Gate = Task.CompletedTask;

        public async Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            lock (Plans) { Plans.Add((processId, plan)); }
            Entered.TrySetResult();
            await Gate;
            OnInject?.Invoke(processId, plan);
            return new InjectionResult(InjectionStatus.Typed, "ok");
        }

        // Copilot CLI 1.0.105 ready for a prompt, as captured live: a reply to Copilot is typed
        // only into its empty input box, read from the screen (#825).
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ConsoleScreen(processId == 300 ? ["────────────", "> ", "────────────", "  ⏵⏵ auto mode on"] : ["\u25CF Done.", "", "\u257B\u2584\u2584\u2584\u2584\u2584\u2584\u2584\u2584", "\u2503", "\u2579\u2580\u2580\u2580\u2580\u2580\u2580\u2580\u2580", " \u2190 open sidebar \u00B7 Interactive \u00B7 Allow All \u00B7 / commands \u00B7 ? help \u00B7 tab next tab"], null));
    }

    // The agent processes the tests pretend run, and nothing else: Open finds only these.
    sealed class FakeControl(Fixture f) : IProcessControl
    {
        readonly Lock gate = new();
        readonly Dictionary<int, (AgentKind Agent, DateTimeOffset Started, TaskCompletionSource Gone)> live = [];
        public readonly List<int> Terminated = [];
        public string? Refusal;
        public bool TerminateWorks = true;
        public string TerminateError = "the host could not terminate the session's process (denied)";
        public int Opens;
        // Open's nth call throws: the first is the press's check, the second the one that ends it.
        public (int Call, Exception Error)? ThrowOnOpen;

        public void Run(AgentKind agent, int pid, DateTimeOffset started)
        {
            lock (gate) { live[pid] = (agent, started, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)); }
            f.Processes.Run(agent, pid, startedAt: started);
        }

        public void Exit(int pid)
        {
            (AgentKind Agent, DateTimeOffset Started, TaskCompletionSource Gone) p;
            lock (gate) { if (!live.Remove(pid, out p)) { return; } }
            f.Processes.Exit(p.Agent, pid);
            p.Gone.TrySetResult();
        }

        public HeldOpen Open(int processId, DateTimeOffset startedAt)
        {
            Interlocked.Increment(ref Opens);
            if (ThrowOnOpen is { } at && Opens == at.Call) { throw at.Error; }
            if (Refusal is { } refusal) { return HeldOpen.Refused(refusal); }
            lock (gate)
            {
                if (!live.TryGetValue(processId, out var p) || p.Started != startedAt) { return HeldOpen.Exited(); }
                return HeldOpen.Of(new Held(this, processId, p.Gone.Task));
            }
        }

        sealed class Held(FakeControl control, int pid, Task gone) : IHeldProcess
        {
            public int Id => pid;

            public async Task<bool> WaitForExitAsync(TimeSpan timeout) => await Task.WhenAny(gone, Task.Delay(timeout)) == gone;

            public string? Terminate()
            {
                lock (control.gate) { control.Terminated.Add(pid); }
                if (!control.TerminateWorks) { return control.TerminateError; }
                control.Exit(pid);
                return null;
            }

            public void Dispose() { }
        }
    }
}
