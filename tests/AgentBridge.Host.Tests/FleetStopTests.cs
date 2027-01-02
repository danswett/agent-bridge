using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed partial class FleetStopTests : IDisposable
{
    readonly Fixture f = new();
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly DateTimeOffset started = DateTimeOffset.UtcNow;
    readonly string id = Guid.NewGuid().ToString();
    readonly Source source = new();
    readonly AgentCredentials credentials;
    readonly AgentCredential caller;
    readonly Control control;
    readonly Injector injector;
    readonly StopService stops;
    readonly DeliveryGate deliveryGate = new();
    readonly Probe probe = new();
    readonly GrantStore store;
    GrantDocument grant;
    readonly GrantCounters counters;
    readonly SessionService sessions;
    readonly Guid launch = Guid.NewGuid();
    const string Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    string Folder => Path.Combine(f.Root, "default");
    StopTarget Target => new(id, new(700, started));
    FleetStopCommands Open() => new(Folder, key, () => "123", Device, credentials, sessions, source, stops,
        pid => new(control.Exited ? GrantProcessStatus.Exited : GrantProcessStatus.Live, new(pid, started)), new(Folder) { LockTiming = FixtureLockTiming() });

    public FleetStopTests()
    {
        Directory.CreateDirectory(Folder);
        Settings();
        var events = f.CopilotSession(id, 700);
        Fixture.Append(events, Copilot.User("go", 1), Copilot.TurnStart(2), Copilot.Assistant("Done.", 3), Copilot.TurnEnd(4));
        source.Sessions = [FleetPublisherTests.NewSession(1) with { Id = id, Cwd = f.Root }];
        source.Binding = _ => new(700, started);
        f.Processes.Run(AgentKind.Copilot, 700, startedAt: started);
        credentials = new(Folder, Device);
        var token = credentials.Mint(Guid.NewGuid().ToString(), "person-launch", 100, started, AgentProtocol.ScopeReadReplyLaunch, depth: 0);
        caller = credentials.Check(token, new([new PeerProcess(100, started, "agent.exe")], true)).Accepted!;
        control = new(); injector = new(control);
        stops = new(deliveryGate, source, f.Processes, probe, injector, control,
            new() { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = TimeSpan.FromMilliseconds(10) });
        sessions = new(source, new(Device, "fixture", "windows", "1"), stops: stops);
        var scope = new GrantScope([Device], ["repo"], ["copilot"], ["small"], ["default"], ["medium"], ["default"], ["ask"]);
        store = new(Folder, key, new(Folder) { LockTiming = FixtureLockTiming() }, scope);
        grant = new(1, Guid.NewGuid(), "123", new("123", Device, "AQ", started, new('a', 64)), new(Device, "default"),
            [new("123", Device, caller.Session, caller.Id, new(100, started))], ["launch", "stop"], scope,
            new(3, 3, 2), started, 1, started.AddHours(8), StopTargets: []);
        Assert.True(store.Issue(grant).Usable);
        counters = new(store);
    }
    public void Dispose() { key.Dispose(); peerSign.Dispose(); f.Dispose(); }
    void Settings(string label = "repo", bool excluded = false, object? sessions = null) => File.WriteAllText(Path.Combine(Folder, HostSettings.FileName),
        JsonSerializer.Serialize(new { agents = new { enabled = true, inbound = new { exclude = new { workspaces = excluded ? new[] { label } : [], sessions = sessions ?? Array.Empty<string>() } } },
            launch = new { workspaces = new[] { new { label, path = f.Root, isolate = true } } } }));
    void Own()
    {
        Assert.True(counters.Reserve(grant.Id, 1, launch, grant.Subjects[0], new('b', 64)).Accepted);
        Assert.True(counters.Commit(launch, Target, "ask").Accepted);
    }
    Task<FleetStopReceipt> End(FleetStopCommands? handler = null, Guid? request = null, string? session = null, string? target = null) =>
        (handler ?? Open()).HandleAsync(caller, JsonSerializer.SerializeToElement(
            new FleetStopInput(1, request ?? Guid.NewGuid(), grant.Id, session ?? id, target), ProtocolJson.Options));

    // G10: a stop from another host of this account. The receiving host's own grant is the authority; the signed envelope only
    // carries the request. Same grant gate, counters, audit and stopper as a local stop, with no local credential to check.
    readonly byte[] peerStatic = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
    readonly System.Security.Cryptography.ECDsa peerSign = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    string Peer => Wire.DeviceId(peerStatic);
    GrantSubject RemoteSubject => new("123", Peer, Guid.NewGuid().ToString(), "AQEBAQEBAQEBAQEBAQEBAQ", new(900, started));
    GrantSubject GrantRemote()
    {
        var subject = RemoteSubject;
        grant = grant with { Id = Guid.NewGuid(), Subjects = [subject], StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        return subject;
    }
    JsonElement EndData(Guid? request = null, string? session = null) => JsonSerializer.SerializeToElement(
        new FleetStopInput(1, request ?? Guid.NewGuid(), grant.Id, session ?? id, Device), ProtocolJson.Options);
    sealed class LiteGate(bool on) : ILiteMode
    { public bool On { get; set; } = on; public long KillEpoch => 0; public void TurnOff(string why) { On = false; } public void RaiseEpoch(long epoch) { } }
    FleetRemoteEnd Receiver(DateTimeOffset? up = null, LiteGate? gate = null) => new(Open(), new GrantStore(Folder, key, new(Folder), new([], [], [], [], [], [], [], [])),
        gate ?? new LiteGate(true), startedAt: up ?? DateTimeOffset.UtcNow.AddMinutes(-10));
    // Refused stop rows in the audit, as raw lines (a refusal row carries no gate metadata).
    string[] RefusedRows() => Directory.Exists(Path.Combine(Folder, AgentAuditLog.FolderName))
        ? [.. Directory.GetFiles(Path.Combine(Folder, AgentAuditLog.FolderName), "*.jsonl").SelectMany(File.ReadAllLines)
            .Where(l => l.Contains("\"session.stop\"") && l.Contains("\"refused\""))] : [];
    LiteChannel PeerChannel(bool trusted = true) => new(Peer, "host", peerStatic, Device, "123", trusted);
    JsonElement Sealed(GrantSubject subject, JsonElement end, string action = FleetActionEnvelope.EndAction, string audience = Device, JsonElement? payloadOf = null)
    {
        var input = (payloadOf ?? end).Deserialize<FleetStopInput>(ProtocolJson.Options)!;
        var q = peerSign.ExportParameters(false).Q;
        var body = new FleetActionBody("123", Peer, FleetActionEnvelope.SubjectDigest(subject.Account, subject.SourceHost, subject.Session,
            subject.Credential, subject.ProcessInstance.Pid, subject.ProcessInstance.StartedAt.UtcTicks), audience, action, grant.Id.ToString("D"), 0,
            end.Deserialize<FleetStopInput>(ProtocolJson.Options)!.Request, FleetActionEnvelope.NewNonce(), DateTimeOffset.UtcNow.AddSeconds(60),
            FleetActionEnvelope.PayloadSha256(JsonSerializer.SerializeToUtf8Bytes(input, ProtocolJson.Options)));
        return JsonSerializer.SerializeToElement(new { envelope = FleetActionEnvelope.Seal(body, new EcdsaEnvelopeSigner(peerSign)), end,
            signPoint = AgentBridge.Roster.Codec.Base64Url([4, .. q.X!, .. q.Y!]) }, ProtocolJson.Options);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("child")]
    [InlineData("orphan")]
    [InlineData("unknown")]
    [InlineData("mixed-unrelated")]
    public async Task Tree_exit_checks_held_children_and_rescans_after_termination_for_late_children(string late)
    {
        var root = new TreeMember(700, started);
        var child = new TreeMember(701, started.AddTicks(1));
        var newborn = new TreeMember(702, started.AddTicks(2));
        var parents = new Dictionary<int, int> { [701] = 700, [800] = 799 };
        using var tree = new ProcessTree(root, () => new(parents),
            pid => HeldOpen.Of(pid == 701 ? child : newborn), pid => parents.GetValueOrDefault(pid),
            pid => pid == 800 ? started.AddTicks(-1)
                : late == "unknown" || pid == 703 ? null : started.AddTicks(2));
        Assert.True(tree.CaptureTree().Complete);
        root.Exited = true;
        Assert.False(await tree.WaitForExitAsync(TimeSpan.Zero));
        root.AfterTerminate = () =>
        {
            if (late != "none") { parents[702] = late == "child" ? 701 : 799; }
            if (late == "mixed-unrelated") { parents[703] = 799; }
        };
        Assert.True(tree.TerminateTree(() => true).Complete);
        Assert.Equal(late == "none", await tree.WaitForExitAsync(TimeSpan.Zero));
        Assert.False(newborn.Exited);
    }
    sealed class TreeMember(int id, DateTimeOffset startedAt) : IHeldProcess
    {
        public int Id => id;
        public DateTimeOffset StartedAt => startedAt;
        public bool Exited;
        public Action? AfterTerminate;
        public Task<bool> WaitForExitAsync(TimeSpan timeout) => Task.FromResult(Exited);
        public string? Terminate() { Exited = true; AfterTerminate?.Invoke(); return null; }
        public void Dispose() { }
    }

    [Fact]
    public async Task An_uncaptured_tree_keeps_ordinary_stop_root_only()
    {
        var root = new TreeMember(700, started);
        using var tree = new ProcessTree(root, () => throw new Exception("must not enumerate"),
            _ => throw new Exception("must not open children"), _ => null, _ => null);
        Assert.False(await tree.WaitForExitAsync(TimeSpan.Zero));
        Assert.False(((IHeldProcess)root).CaptureTree().Complete);
        Assert.False(((IHeldProcess)root).TerminateTree(() => true).Complete);
        Assert.Null(tree.Terminate());
        Assert.True(await tree.WaitForExitAsync(TimeSpan.Zero));
    }

    [Theory]
    [InlineData("unreadable")]
    [InlineData("unknown-start")]
    [InlineData("unknown-root")]
    [InlineData("denied")]
    public async Task An_incomplete_or_unauthorized_tree_never_terminates(string problem)
    {
        var root = new TreeMember(700, problem == "unknown-root" ? default : started);
        var child = new TreeMember(701, problem == "unknown-start" ? default : started.AddTicks(1));
        using var tree = new ProcessTree(root, () => new() { [701] = 700 },
            _ => problem == "unreadable" ? HeldOpen.Refused("fixture") : HeldOpen.Of(child), _ => 700, _ => null);
        Assert.False(tree.TerminateTree(() => problem != "denied").Complete);
        Assert.False(root.Exited);
        Assert.False(child.Exited);
        root.Exited = child.Exited = true;
        if (problem != "denied") { Assert.False(await tree.WaitForExitAsync(TimeSpan.Zero)); }
    }

    // Phase 1 is grantless: another host of this account ends by this host's record too, under the same rule as a local agent.
    [Fact]
    public async Task A_remote_end_without_a_grant_ends_any_idle_session_here()
    {
        // Owner (Dec 15): another host's agent ends any idle session here by the record, as a local agent does; no launcher row is needed.
        var handler = Provenance((_, _) => false);
        var receipt = await handler.HandleRemoteAsync(GrantRemote(), JsonSerializer.SerializeToElement(
            new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, Device), ProtocolJson.Options));
        Assert.Equal(("ended", null, 1), (receipt.Outcome, receipt.Reason, injector.Calls));
    }

    [Fact]
    public async Task An_end_naming_another_host_is_sent_there_and_carries_no_chief_attestation()
    {
        FleetStopInput? sent = null;
        var handler = Provenance((_, _) => true, remote: (_, input) => { sent = input; return Task.FromResult(new FleetStopReceipt(input.Request, input.Grant, 0, "ended", null)); });
        var receipt = await handler.HandleAsync(caller, JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, Peer, null, true), ProtocolJson.Options));
        Assert.Equal(("ended", Peer, true, 0), (receipt.Outcome, sent!.Target, sent.Force, injector.Calls));
        Assert.DoesNotContain(GateAuditProjection.Load(Folder).Rows, r => r.Action == "fleet.end.chief-override");
    }

    sealed class EndLink(string self, string target, Func<JsonElement, CancellationToken, Task<JsonElement>> serve) : IFleetLaunchLink
    {
        public string Self => self;
        public string Account => "123";
        public IReadOnlyList<PresenceEntry> Presence => [new(target, "target", "host", DateTimeOffset.UnixEpoch)];
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        { Assert.Equal((target, FleetRemoteEnd.Op), (peerId, op)); return serve(request, ct); }
    }

    FleetRemoteLaunchSender EndSender(Func<JsonElement, CancellationToken, Task<JsonElement>> serve, LiteGate gate, Action? signing = null, AgentAuditLog? audit = null)
    {
        var q = peerSign.ExportParameters(false).Q;
        return new(new EndLink(Peer, Device, serve), credentials, gate, () => { signing?.Invoke(); return (new EcdsaEnvelopeSigner(peerSign), [4, .. q.X!, .. q.Y!]); },
            audit: audit, watchEvery: TimeSpan.FromMilliseconds(10));
    }
    static Task<JsonElement> Ended(FleetStopInput input, string? session = "") =>
        Task.FromResult(JsonSerializer.SerializeToElement(new FleetStopReceipt(input.Request, input.Grant, 0, "ended", null, session == "" ? input.Session : session), ProtocolJson.Options));

    // Gpt on #7718: an ended receipt counts only for the very session asked for; a missing or other session is unconfirmed.
    [Theory]
    [InlineData(null)]
    [InlineData("other")]
    public async Task A_remote_ended_receipt_for_no_session_or_another_one_is_unconfirmed(string? which)
    {
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var receipt = await EndSender((_, _) => Ended(input, which is null ? null : Guid.NewGuid().ToString()), new LiteGate(true)).SendEndAsync(caller, input, null, default);
        Assert.Equal(("unconfirmed", "unavailable"), (receipt.Outcome, receipt.Reason));
    }

    // Gpt on #7718: a remote end keeps the local end's agents.restrictions, so a nested caller is refused while they are on and nothing is sent.
    [Theory]
    [InlineData(false, "policy")]
    [InlineData(true, "ended")]
    public async Task A_remote_end_from_a_nested_caller_keeps_this_hosts_restrictions(bool off, string expected)
    {
        var token = credentials.Mint(Guid.NewGuid().ToString(), "agent-launch", 101, started, AgentProtocol.ScopeReadReplyLaunch, depth: 1, ["ancestor"]);
        var nested = credentials.Check(token, new([new PeerProcess(101, started, "agent.exe")], true)).Accepted!;
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var sent = 0;
        var receipt = await EndSender((_, _) => { sent++; return Ended(input); }, new LiteGate(true)).SendEndAsync(nested, input, null, default, () => off);
        Assert.Equal((expected, off ? 1 : 0), (receipt.Reason ?? receipt.Outcome, sent));
    }

    // #10240: ending by record (an empty grant, as MCP sends) needs read+reply+launch, with restrictions off or on, here, forwarded or sent.
    [Theory]
    [InlineData(AgentProtocol.ScopeRead, false)]
    [InlineData(AgentProtocol.ScopeRead, true)]
    [InlineData(AgentProtocol.ScopeReadReply, false)]
    [InlineData(AgentProtocol.ScopeReadReply, true)]
    public async Task A_lower_scope_caller_cannot_end_another_session_by_record(string scope, bool on)
    {
        if (on) { File.WriteAllText(Path.Combine(Folder, HostSettings.FileName), File.ReadAllText(Path.Combine(Folder, HostSettings.FileName)).Replace("\"agents\":{", "\"agents\":{\"restrictions\":\"on\",")); }
        var low = credentials.Check(credentials.Mint(Guid.NewGuid().ToString(), "person-launch", 101, started, scope, depth: 0, []), new([new PeerProcess(101, started, "agent.exe")], true)).Accepted!;
        FleetStopInput? forwarded = null;
        var handler = Provenance((_, _) => false, remote: (_, input) => { forwarded = input; return Task.FromResult(new FleetStopReceipt(input.Request, input.Grant, 0, "ended", null)); });
        var here = await handler.HandleAsync(low, JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, Device), ProtocolJson.Options));
        var there = await handler.HandleAsync(low, JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, Peer), ProtocolJson.Options));
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var sent = 0;
        var direct = await EndSender((_, _) => { sent++; return Ended(input); }, new LiteGate(true)).SendEndAsync(low, input, null, default, () => !on);
        Assert.Equal(("policy", "policy", "policy", 0, 0), (here.Reason, there.Reason, direct.Reason, injector.Calls, sent));
        Assert.Null(forwarded);
    }

    // Gpt reader on c7aa4de9: a lite kill while the relay opens or the answer is awaited cancels the end, which is then unconfirmed, never ended;
    // gpt self-review: so is one the link completes anyway after the kill.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_lite_kill_while_a_remote_end_is_in_flight_cancels_it_and_never_reports_it_ended(bool waits)
    {
        var gate = new LiteGate(true);
        var input = new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]);
        var cancelled = false;
        var receipt = await EndSender(async (_, ct) =>
        {
            gate.On = false;
            if (!waits) { return await Ended(input); }
            try { await Task.Delay(TimeSpan.FromSeconds(5), ct); }
            catch (OperationCanceledException) { cancelled = true; throw; }
            return await Ended(input);
        }, gate).SendEndAsync(caller, input, null, default);
        Assert.Equal(("unconfirmed", "unavailable", waits), (receipt.Outcome, receipt.Reason, cancelled));
    }

    // Gpt and sonnet readers on c7aa4de9: a refusal before anything is sent is this host's own refused use, audited here like a launch's.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_remote_end_refused_before_it_is_sent_is_audited_on_the_source_or_refused_as_audit_unavailable(bool writable)
    {
        var before = RefusedRows().Length;
        var receipt = await EndSender((_, _) => throw new InvalidOperationException("nothing is sent"), new LiteGate(false),
            audit: writable ? new AgentAuditLog(Folder) : new AgentAuditLog(Folder, maxBytes: 0))
            .SendEndAsync(caller, new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]), null, default);
        Assert.Equal(writable ? ("kill-switch", before + 1) : ("audit-unavailable", before), (receipt.Reason, RefusedRows().Length));
    }

    // The whole route: the source host seals a grantless end with the caller's stated subject; the target believes only that signed subject.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_grantless_end_sent_to_another_host_is_believed_there_only_for_the_subject_its_envelope_signed(bool honest)
    {
        var receiver = new FleetRemoteEnd(Provenance((_, process) => process is { Id: 700 }), new GrantStore(Folder, key, new(Folder), new([], [], [], [], [], [], [], [])),
            new LiteGate(true), startedAt: DateTimeOffset.UtcNow.AddMinutes(-10));
        var q = peerSign.ExportParameters(false).Q;
        var sender = new FleetRemoteLaunchSender(new EndLink(Peer, Device, async (request, _) =>
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(request.GetRawText())!;
            if (!honest) { node["subject"]!["session"] = Guid.NewGuid().ToString(); }
            return JsonSerializer.SerializeToElement(await receiver.ReceiveAsync(PeerChannel(), JsonSerializer.SerializeToElement(node)), ProtocolJson.Options);
        }), credentials, new LiteGate(true), () => (new EcdsaEnvelopeSigner(peerSign), [4, .. q.X!, .. q.Y!]));
        var receipt = await sender.SendEndAsync(caller, new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, "agent_bridge_" + Device[..16]), null, default);
        Assert.Equal(honest ? ("ended", null, 1) : ("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }

    // Gpt on #7718: grantless refusals from the shared stop path spend the peer's reject cap, so a flood of them is cut off as policy.
    [Fact]
    public async Task Repeated_grantless_end_refusals_from_one_peer_hit_its_reject_cap()
    {
        var receiver = new FleetRemoteEnd(Provenance((_, process) => process is { Id: 700 }), new GrantStore(Folder, key, new(Folder), new([], [], [], [], [], [], [], [])),
            new LiteGate(true), startedAt: DateTimeOffset.UtcNow.AddMinutes(-10));
        var q = peerSign.ExportParameters(false).Q;
        var sender = new FleetRemoteLaunchSender(new EndLink(Peer, Device, async (request, _) =>
            JsonSerializer.SerializeToElement(await receiver.ReceiveAsync(PeerChannel(), request), ProtocolJson.Options)),
            credentials, new LiteGate(true), () => (new EcdsaEnvelopeSigner(peerSign), [4, .. q.X!, .. q.Y!]));
        var reasons = new List<string>();
        for (var i = 0; i < 8; i++)
        {
            var r = await sender.SendEndAsync(caller, new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, Guid.NewGuid().ToString(), "agent_bridge_" + Device[..16]), null, default);
            reasons.Add(r.Outcome + "/" + r.Reason);
        }
        Assert.Equal(["refused/target-not-found", "refused/policy"], new[] { reasons[0], reasons[^1] });
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task A_remote_subject_the_grant_names_ends_its_own_session_through_the_same_gate_and_audits_the_relay_path()
    {
        var subject = GrantRemote();
        var receipt = await Open().HandleRemoteAsync(subject, EndData());
        Assert.Equal(("ended", null), (receipt.Outcome, receipt.Reason));
        Assert.Equal(1, injector.Calls);
        Assert.Contains(Directory.GetFiles(Path.Combine(Folder, AgentAuditLog.FolderName), "*.jsonl").SelectMany(File.ReadAllLines),
            line => line.Contains("relay") && line.Contains(grant.Id.ToString()));
    }

    [Fact]
    public async Task A_remote_subject_from_this_host_or_another_account_or_outside_the_grant_is_refused_without_typing()
    {
        var subject = GrantRemote();
        Assert.Equal("policy", (await Open().HandleRemoteAsync(subject with { SourceHost = Device }, EndData())).Reason);
        Assert.Equal("policy", (await Open().HandleRemoteAsync(subject with { Account = "other" }, EndData())).Reason);
        Assert.Equal("scope", (await Open().HandleRemoteAsync(subject with { Session = Guid.NewGuid().ToString() }, EndData())).Reason);
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task A_signed_end_from_a_trusted_peer_stops_once_and_its_replay_is_refused()
    {
        var subject = GrantRemote();
        var receiver = Receiver();
        var data = Sealed(subject, EndData());
        Assert.Equal("ended", (await receiver.ReceiveAsync(PeerChannel(), data)).Outcome);
        Assert.Equal("policy", (await receiver.ReceiveAsync(PeerChannel(), data)).Reason);
        Assert.Equal(1, injector.Calls);
    }

    [Fact]
    public void The_end_receiver_requires_a_lite_mode()
    {
        Assert.Throws<ArgumentNullException>(() => new FleetRemoteEnd(Open(), new GrantStore(Folder, key, new(Folder), new([], [], [], [], [], [], [], [])), null!));
    }

    [Fact]
    public async Task The_lite_kill_refuses_a_remote_end_before_any_parse_and_writes_nothing()
    {
        var subject = GrantRemote();
        var gate = new LiteGate(false);
        var before = RefusedRows().Length;
        Assert.Equal("kill-switch", (await Receiver(gate: gate).ReceiveAsync(PeerChannel(), JsonSerializer.SerializeToElement(new { }))).Reason);
        Assert.Equal("kill-switch", (await Receiver(gate: gate).ReceiveAsync(PeerChannel(), Sealed(subject, EndData()))).Reason);
        Assert.Equal((0, before), (injector.Calls, RefusedRows().Length));
        var flags = new FleetFlags(Folder, new string('a', 32));
        flags.Set(false, true, DateTimeOffset.UtcNow, new string('a', 32));
        Assert.Equal("kill-switch", (await new FleetRemoteEnd(Open(), new GrantStore(Folder, key, new(Folder), new([], [], [], [], [], [], [], [])), new FleetMode(new LiteGate(true), flags))
            .ReceiveAsync(PeerChannel(), Sealed(subject, EndData()))).Reason);
        gate.On = true;
        Assert.Equal("ended", (await Receiver(gate: gate).ReceiveAsync(PeerChannel(), Sealed(subject, EndData()))).Outcome);
    }

    [Fact]
    public async Task A_refusal_before_the_envelope_verified_writes_no_audit_row()
    {
        var subject = GrantRemote();
        var end = EndData();
        var before = RefusedRows().Length;
        await Receiver().ReceiveAsync(PeerChannel(trusted: false), Sealed(subject, end));
        await Receiver().ReceiveAsync(PeerChannel(), Sealed(subject, end, action: FleetActionEnvelope.LaunchAction));
        await Receiver().ReceiveAsync(PeerChannel(), Sealed(subject, end, audience: new string('c', 32)));
        await Receiver().ReceiveAsync(PeerChannel(), JsonSerializer.SerializeToElement(new { }));
        Assert.Equal(before, RefusedRows().Length);
    }

    [Theory]
    [InlineData("replay", "policy")]
    [InlineData("payload", "policy")]
    [InlineData("subject", "scope")]
    [InlineData("revoked", "grant-revoked")]
    public async Task Every_refusal_after_the_envelope_verified_writes_one_refused_audit_row_for_the_peer(string kind, string reason)
    {
        var subject = GrantRemote();
        var receiver = Receiver();
        var end = EndData();
        var data = Sealed(subject, end);
        if (kind == "replay") { Assert.Equal("ended", (await receiver.ReceiveAsync(PeerChannel(), data)).Outcome); }
        if (kind == "revoked") { Assert.True(store.Revoke(grant.Id, 1).Usable); }
        if (kind == "subject") { data = Sealed(RemoteSubject, end); }
        if (kind == "payload") { data = Sealed(subject, end, payloadOf: EndData(session: Guid.NewGuid().ToString())); }
        var before = RefusedRows().Length;
        Assert.Equal(reason, (await receiver.ReceiveAsync(PeerChannel(), data)).Reason);
        var rows = RefusedRows();
        Assert.Equal(before + 1, rows.Length);
        Assert.Contains(reason, rows[^1]);
        Assert.Contains(AgentProtocol.Principal(Peer, "unmatched"), rows[^1]);
        Assert.True(injector.Calls <= 1);
    }

    [Theory]
    [InlineData("excluded", "scope")]
    [InlineData("agents-off", "kill-switch")]
    public async Task The_remote_path_keeps_the_exclusion_lists_and_the_kill_the_local_path_has(string setting, string reason)
    {
        var subject = GrantRemote();
        if (setting == "excluded") { Settings("repo", true); }   // the grant allows "repo": only the exclusion list can refuse it
        else { File.WriteAllText(Path.Combine(Folder, HostSettings.FileName), """{"agents":{"enabled":false}}"""); }
        Assert.Equal(reason, (await Open().HandleRemoteAsync(subject, EndData())).Reason);
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task An_untrusted_peer_a_launch_envelope_another_audience_a_tampered_payload_or_a_warm_up_refuse_before_any_stop()
    {
        var subject = GrantRemote();
        var end = EndData();
        Assert.Equal("policy", (await Receiver().ReceiveAsync(PeerChannel(trusted: false), Sealed(subject, end))).Reason);
        Assert.Equal("policy", (await Receiver().ReceiveAsync(PeerChannel(), Sealed(subject, end, action: FleetActionEnvelope.LaunchAction))).Reason);
        Assert.Equal("policy", (await Receiver().ReceiveAsync(PeerChannel(), Sealed(subject, end, audience: new string('c', 32)))).Reason);
        Assert.Equal("policy", (await Receiver().ReceiveAsync(PeerChannel(), Sealed(subject, end, payloadOf: EndData(session: Guid.NewGuid().ToString())))).Reason);
        Assert.Equal("policy", (await Receiver(up: DateTimeOffset.UtcNow).ReceiveAsync(PeerChannel(), Sealed(subject, end))).Reason);
        Assert.Equal("scope", (await Receiver().ReceiveAsync(PeerChannel(), Sealed(RemoteSubject, end))).Reason);
        Assert.Equal(0, injector.Calls);
    }

    [Fact]
    public async Task A_not_own_session_is_refused_but_an_exact_persisted_exception_ends()
    {
        var other = Guid.NewGuid().ToString();
        source.Sessions.Add(source.Sessions[0] with { Id = other });
        Assert.Equal("scope", (await End(session: other)).Reason);
        Assert.Equal("scope", (await End()).Reason);
        Assert.Equal(0, injector.Calls);
        var otherSubject = grant.Subjects[0] with { Session = Guid.NewGuid().ToString() };
        grant = grant with { Id = Guid.NewGuid(), Subjects = [grant.Subjects[0], otherSubject] };
        Assert.True(store.Issue(grant).Usable);
        var otherLaunch = Guid.NewGuid();
        Assert.True(counters.Reserve(grant.Id, 1, otherLaunch, otherSubject, new('c', 64)).Accepted);
        Assert.True(counters.Commit(otherLaunch, Target, "ask").Accepted);
        Assert.Equal("scope", (await End()).Reason);
        grant = grant with { Id = Guid.NewGuid(), StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        Assert.Equal("ended", (await End(session: id.Replace("-", "")[..16])).Outcome);
        Assert.Equal(0, control.Terminations);
    }
    [Fact]
    public async Task An_agent_End_is_refused_while_a_shell_that_only_aged_out_of_the_shown_background_may_still_run()
    {
        Own();
        // Shown as idle with nothing in the background, but the host still holds an aged-out shell: its command may still run.
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Idle, BackgroundUnaged = new Background { Shells = 1 } };
        var refused = await End();
        Assert.Equal(("refused", "person-required", 0), (refused.Outcome, refused.Reason, injector.Calls));
        // The same session with nothing held at all ends on the agent's one press, as before.
        source.Sessions[0] = source.Sessions[0] with { BackgroundUnaged = null };
        Assert.Equal("ended", (await End()).Outcome);
    }
    [Fact]
    public async Task Recycled_processes_and_revoked_grants_are_refused_without_typing()
    {
        Own();
        source.Binding = _ => new(700, started.AddSeconds(1));
        Assert.Equal("scope", (await End()).Reason);
        source.Binding = _ => new(700, started);
        Assert.True(store.Revoke(grant.Id, 1).Usable);
        Assert.Equal("grant-revoked", (await End()).Reason);
        Assert.Equal(0, injector.Calls);
    }
    [Fact]
    public async Task Held_stops_and_agent_confirmation_tokens_are_refused_without_typing()
    {
        Own();
        stops.LaunchHeld = _ => "startup question";
        Assert.Equal("person-required", (await End()).Reason);
        Assert.Equal(0, injector.Calls);
        stops.LaunchHeld = null;
        control.Opens = 0;
        control.Before = () => { if (control.Opens == 2) { source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working }; } };
        Assert.Equal("person-required", (await End()).Reason);
        Assert.Equal(0, injector.Calls);
        control.Before = null;
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Idle };
        var confirmed = await stops.StopAuditedAsync(new() { Id = id, Request = Guid.NewGuid().ToString(), Confirm = "fake" }, null, personConfirmation: false);
        Assert.Equal(StopOutcome.Refused, confirmed.Outcome);
        Assert.Equal(0, control.Terminations);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_idle_or_agent_error_session_that_ignores_exit_is_terminated_once_and_releases_capacity(bool agentError)
    {
        Own();
        if (agentError)
        {
            source.Sessions[0] = source.Sessions[0] with
            { Attention = new Attention { Kind = AttentionKind.Error, Since = started, Agent = AgentKind.Copilot } };
        }
        control.ExitOnTyping = false;
        var request = Guid.NewGuid();
        var first = await End(agentError ? Provenance((_, _) => true) : null, request);
        Assert.Equal(("ended", null), (first.Outcome, first.Reason));
        Assert.Equal("ended", (await End(request: request)).Outcome);
        Assert.Equal(1, injector.Calls);
        Assert.Equal(1, control.Terminations);
        Assert.Equal(agentError ? 1 : 0, control.Trees);
        Assert.Equal(new GrantUsage(1, 1, 0), counters.Read(grant.Id, 1).Usage);
        Assert.Single(GateAuditProjection.Load(Folder).Rows,
            row => row.Action == Ops.SessionStop && row.Gate?.Phase == "terminal" && row.Outcome == "ended");
    }
    [Theory]
    [InlineData("working")]
    [InlineData("question")]
    [InlineData("background")]
    [InlineData("prompt")]
    [InlineData("held")]
    [InlineData("pid")]
    [InlineData("revoke")]
    [InlineData("policy")]
    [InlineData("workspace")]
    public async Task A_change_during_grace_refuses_agent_termination(string change)
    {
        Own();
        control.ExitOnTyping = false;
        control.BeforeWait = () =>
        {
            switch (change)
            {
                case "working": source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working }; break;
                case "question": Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"), Copilot.ToolStart("q9", "ask_user", new { message = "Which?" }, 5)); break;
                case "background": source.Sessions[0] = source.Sessions[0] with { BackgroundUnaged = new Background { Shells = 1 } }; break;
                case "prompt": stops.LaunchHeld = _ => "startup question"; break;
                case "held": source.Held = new("unknown", [AgentKind.Copilot]); break;
                case "pid": source.Binding = _ => new(700, started.AddSeconds(1)); break;
                case "revoke": Assert.True(store.Revoke(grant.Id, 1).Usable); break;
                case "policy": File.WriteAllText(Path.Combine(Folder, HostSettings.FileName), """{"agents":{"enabled":false}}"""); break;
                case "workspace": Settings("other"); break;
            }
        };
        var result = await End();
        Assert.Equal("refused", result.Outcome);
        Assert.Equal(0, control.Terminations);
        Assert.Equal(1, injector.Calls);
        Assert.DoesNotContain(GateAuditProjection.Load(Folder).Rows, row => row.Outcome == "ended");
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Agent_termination_failure_or_unproven_exit_never_reports_ended(bool failure)
    {
        Own();
        control.ExitOnTyping = false;
        control.ExitOnTermination = false;
        control.TerminationFailure = failure ? "fixture termination refused" : null;
        Assert.Equal("unconfirmed", (await End()).Outcome);
        Assert.Equal(1, control.Terminations);
        Assert.Equal(new GrantUsage(1, 1, 1), counters.Read(grant.Id, 1).Usage);
        Assert.DoesNotContain(GateAuditProjection.Load(Folder).Rows, row => row.Outcome == "ended");
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public async Task A_legacy_bridge_or_unproven_worker_during_grace_prevents_agent_termination(bool legacyBridge, bool rootExits = false)
    {
        Own();
        control.ExitOnTyping = false;
        control.BeforeWait = () =>
        {
            control.Exited = rootExits;
            if (legacyBridge) { probe.Running = true; }
            else { deliveryGate.MarkWorkerUncertain(null); }
        };
        Assert.Equal(rootExits ? "ended" : "unconfirmed", (await End()).Outcome);
        Assert.Equal(0, control.Terminations);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_protected_state_change_in_the_last_authorization_check_prevents_agent_termination(bool question)
    {
        Own();
        control.ExitOnTyping = false;
        var changed = false;
        control.BeforeWait = () => source.BeforeGet = () =>
        {
            source.BeforeGet = null;
            changed = true;
            if (question) { stops.LaunchHeld = _ => "startup question"; }
            else { source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working }; }
        };
        Assert.Equal("refused", (await End()).Outcome);
        Assert.True(changed);
        Assert.Equal(0, control.Terminations);
    }
    [Fact]
    public async Task A_process_that_exits_before_dispatch_is_reported_ended_without_typing()
    {
        Own();
        control.GoneOnSecond = true;
        Assert.Equal("ended", (await End()).Outcome);
        Assert.Equal(0, injector.Calls);
        Assert.Equal(new GrantUsage(1, 1, 0), counters.Read(grant.Id, 1).Usage);
    }
    [Fact]
    public async Task Revocation_at_dispatch_is_refused_without_typing()
    {
        Own();
        control.Before = () => { if (control.Opens == 2) { Assert.True(store.Revoke(grant.Id, 1).Usable); } };
        Assert.Equal("grant-revoked", (await End()).Reason);
        Assert.Equal(0, injector.Calls);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_exception_in_an_excluded_workspace_is_refused_at_prepare_and_dispatch(bool dispatch)
    {
        grant = grant with { Id = Guid.NewGuid(), StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        if (dispatch) { control.Before = () => { if (control.Opens == 2) { Settings("protected", true); } }; }
        else { Settings("protected", true); }
        Assert.Equal("scope", (await End()).Reason);
        Assert.Equal(0, injector.Calls);
    }
    [Theory]
    [InlineData("target", "scope")]
    [InlineData("caller", "scope")]
    [InlineData("name", "policy")]
    public async Task An_excluded_session_is_selected_by_its_id_and_any_other_entry_refuses(string entry, string reason)
    {
        grant = grant with { Id = Guid.NewGuid(), StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        Settings(sessions: new[] { entry == "target" ? id : entry == "caller" ? caller.Session : "SG Lead" });
        Assert.Equal(reason, (await End()).Reason);
        Assert.Equal(0, injector.Calls);
    }
    [Fact]
    public async Task Settings_that_turn_bad_between_the_kill_switch_read_and_the_exclusion_read_refuse()
    {
        grant = grant with { Id = Guid.NewGuid(), StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        // The file is bad from just after the kill-switch check has read it until the session is looked up, which follows the
        // read of the exclusion lists: only that read can see it.
        source.LookedUp = () => Settings();
        var changing = new SessionService(source, new(Device, "fixture", "windows", "1"), stops: stops)
        { ReadOnly = () => { Settings(sessions: id); return null; } };
        var handler = new FleetStopCommands(Folder, key, () => "123", Device, credentials, changing, source, stops,
            pid => new(control.Exited ? GrantProcessStatus.Exited : GrantProcessStatus.Live, new(pid, started)), new(Folder) { LockTiming = FixtureLockTiming() });
        Assert.Equal("policy", (await End(handler)).Reason);
        Assert.Equal(0, injector.Calls);
    }
    [Theory]
    [InlineData("workspace", false)]
    [InlineData("agent", false)]
    [InlineData("agent", true)]
    [InlineData("unknown", false)]
    public async Task An_exact_exception_never_overrides_the_verified_target_scope(string scope, bool dispatch)
    {
        grant = grant with { Id = Guid.NewGuid(), StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        void OutsideScope()
        {
            if (scope == "workspace") { Settings("other"); }
            else
            {
                var agent = scope == "agent" ? AgentKind.Claude : AgentKind.Unknown;
                source.Sessions[0] = source.Sessions[0] with { Agent = agent };
                f.Processes.Run(agent, 700, startedAt: started);
            }
        }
        if (dispatch) { source.BeforeEnding = () => { OutsideScope(); return Task.CompletedTask; }; }
        else { OutsideScope(); }
        var result = await End();
        Assert.Equal(("refused", "scope", 0), (result.Outcome, result.Reason, injector.Calls));
    }
    [Theory]
    [InlineData("revoke")]
    [InlineData("prompt")]
    [InlineData("question")]
    [InlineData("working")]
    [InlineData("held")]
    [InlineData("pid")]
    [InlineData("policy")]
    [InlineData("workspace")]
    public async Task Changes_while_showing_ending_refuse_agent_stop_without_keys(string change)
        => await ChangedBeforeTyping(change, injectorSlot: false);
    [Theory]
    [InlineData("revoke")]
    [InlineData("prompt")]
    [InlineData("question")]
    [InlineData("working")]
    [InlineData("held")]
    [InlineData("pid")]
    [InlineData("policy")]
    [InlineData("workspace")]
    public async Task Changes_while_waiting_for_the_injector_refuse_agent_stop_without_keys(string change)
        => await ChangedBeforeTyping(change, injectorSlot: true);
    [Fact]
    public async Task An_entered_wait_timeout_releases_the_stop_gate_without_changing_the_target()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = false;

        var error = await Assert.ThrowsAsync<TimeoutException>(() =>
            ChangeAndRelease(entered.Task, release, () => changed = true, TimeSpan.Zero));

        Assert.True(release.Task.IsCompletedSuccessfully);
        Assert.False(changed);
        Assert.False(entered.Task.IsCompleted);
        Assert.IsType<TimeoutException>(error.InnerException);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_stop_that_finishes_while_its_wait_is_pending_fails_with_its_outcome_not_a_timeout(bool faults)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stop = new TaskCompletionSource<FleetStopReceipt>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = false;

        var waiting = ChangeAndRelease(entered.Task, release, () => changed = true, TimeSpan.FromSeconds(30), stop.Task);
        await Task.Yield();
        Assert.False(waiting.IsCompleted);
        Assert.False(release.Task.IsCompleted);
        var cause = new InvalidOperationException("stop failed");
        if (faults) { stop.SetException(cause); }
        else { stop.SetResult(new FleetStopReceipt(Guid.NewGuid(), Guid.NewGuid(), 1, "refused", "fixture", null, null, null)); }

        if (faults) { Assert.Same(cause, await Assert.ThrowsAsync<InvalidOperationException>(() => waiting)); }
        else { Assert.Contains("refused/fixture", (await Assert.ThrowsAsync<Xunit.Sdk.XunitException>(() => waiting)).Message); }
        Assert.True(release.Task.IsCompletedSuccessfully);
        Assert.False(changed);
        Assert.False(entered.Task.IsCompleted);
    }
    [Theory]
    [InlineData("working")]
    [InlineData("question")]
    public async Task Changes_during_the_last_grant_transaction_refuse_agent_stop_without_keys(string change)
    {
        Own();
        var changed = false;
        injector.BeforeSlot = () =>
        {
            // The grant transaction resolves its target with Get, not the safety read's GetForStop.
            source.BeforeGet = () =>
            {
                source.BeforeGet = null;
                changed = true;
                if (change == "working") { source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working }; }
                else { Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"), Copilot.ToolStart("q9", "ask_user", new { message = "Which?" }, 5)); }
            };
            return Task.CompletedTask;
        };
        var result = await End();
        Assert.True(changed);
        Assert.Equal(("refused", "person-required", 0, 0), (result.Outcome, result.Reason, injector.Calls, control.Terminations));
    }
    async Task ChangedBeforeTyping(string change, bool injectorSlot)
    {
        Own();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task Wait() { entered.SetResult(); await release.Task; }
        if (injectorSlot) { injector.BeforeSlot = Wait; }
        else { source.BeforeEnding = Wait; }
        // A clock that never advances, so the 10 ms typing budget cannot expire on a loaded runner before the hook (#8921).
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        var frozen = new StopService(deliveryGate, source, f.Processes, probe, injector, control,
            new() { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = TimeSpan.FromMilliseconds(10), Time = clock });
        var run = End(new(Folder, key, () => "123", Device, credentials, new(source, new(Device, "fixture", "windows", "1"), stops: frozen), source, frozen,
            pid => new(control.Exited ? GrantProcessStatus.Exited : GrantProcessStatus.Live, new(pid, started))));
        await ChangeAndRelease(entered.Task, release, () =>
        {
            switch (change)
            {
                case "revoke": Assert.True(store.Revoke(grant.Id, 1).Usable); break;
                case "prompt": frozen.LaunchHeld = _ => "startup question"; break;
                case "question": Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"), Copilot.ToolStart("q9", "ask_user", new { message = "Which?" }, 5)); break;
                case "working": source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working }; break;
                case "held": source.Held = new("unknown", [AgentKind.Copilot]); break;
                case "pid": source.Binding = _ => new(700, started.AddSeconds(1)); break;
                case "policy": File.WriteAllText(Path.Combine(Folder, HostSettings.FileName), """{"agents":{"enabled":false}}"""); break;
                case "workspace": Settings("other"); break;
            }
        }, TimeSpan.FromSeconds(30), run);
        var result = await run;
        Assert.Equal("refused", result.Outcome);
        if (change == "revoke") { Assert.Equal("grant-revoked", result.Reason); }
        Assert.Equal(0, injector.Calls);
        Assert.Equal(0, control.Terminations);
    }
    // Waits for the stop to enter its hook or to finish without it, whichever comes first: a slow runner
    // gets the whole budget (#7500), and a stop that never reaches the hook fails with its receipt.
    static async Task ChangeAndRelease(Task entered, TaskCompletionSource release, Action change, TimeSpan timeout, Task<FleetStopReceipt>? run = null)
    {
        try
        {
            await TestTimeoutDiagnostics.WaitAsync(run is null ? entered : Task.WhenAny(entered, run), timeout);
            if (!entered.IsCompleted && run is not null)
            {
                var done = await run;
                throw new Xunit.Sdk.XunitException($"The stop finished before its wait was entered: {done.Outcome}/{done.Reason}");
            }
            change();
        }
        finally { release.SetResult(); }
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Person_stop_keeps_its_existing_path_while_waiting(bool injectorSlot)
    {
        Task Question() { stops.LaunchHeld = _ => "startup question"; return Task.CompletedTask; }
        if (injectorSlot) { injector.BeforeSlot = Question; }
        else { source.BeforeEnding = Question; }
        Assert.Equal(StopOutcome.Ended, (await stops.StopAsync(new() { Id = id, Request = Guid.NewGuid().ToString() })).Outcome);
        Assert.Equal(1, injector.Calls);
    }
    [Fact]
    public async Task Own_launches_release_only_proven_live_capacity_not_hourly_or_daily_use()
    {
        Own();
        Assert.Equal("ended", (await End()).Outcome);
        Assert.Single(GateAuditProjection.Load(Folder).Rows, r => r.Action == Ops.SessionStop && r.Gate?.Phase == "intent");
        Assert.Equal(new GrantUsage(1, 1, 0), counters.Read(grant.Id, 1).Usage);
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        var result = await stops.StopAuditedAsync(new() { Id = id, Request = Guid.NewGuid().ToString() }, null, personConfirmation: false);
        Assert.Equal(StopOutcome.Confirm, result.Outcome);
        Assert.Null(result.Confirm);
        Assert.Equal(0, control.Terminations);
    }
    [Fact]
    public async Task Fleet_end_from_the_cli_ends_an_own_session_through_the_pipe_route()
    {
        Own();
        var (exit, json) = await Cli(Pipe());
        Assert.Equal((0, "ended", "end", true), (exit, json.GetProperty("outcome").GetString(), json.GetProperty("action").GetString(),
            json.GetProperty("session").GetString() == id.Replace("-", "")[..16]));
        Assert.Equal(1, injector.Calls);
    }
    [Fact]
    public async Task Fleet_end_batch_from_the_cli_uses_the_authenticated_pipe_and_existing_stop_gate()
    {
        Own();
        using var output = new StringWriter();
        Assert.Equal(0, await FleetEndCommands.RunAsync(["fleet", "end", "--request", Guid.NewGuid().ToString(),
            "--grant", grant.Id.ToString(), "--session-id", id, "--json"], "unused", output, new StringWriter(), "fixture", Pipe()));
        var result = Assert.Single(JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("results").EnumerateArray());
        Assert.Equal("ended", result.GetProperty("outcome").GetString());
        Assert.Equal(1, injector.Calls);
    }
    [Theory]
    [InlineData("extra")]
    [InlineData("duplicate")]
    [InlineData("missing")]
    [InlineData("alias")]
    public async Task Fleet_end_batch_rejects_malformed_envelopes_without_stopping(string fault)
    {
        Own();
        var json = JsonSerializer.Serialize(new AgentBridge.Host.FleetEndBatchRequest(Guid.NewGuid(), grant.Id, [id]), ProtocolJson.Options);
        json = fault switch
        {
            "extra" => json[..^1] + ",\"extra\":true}",
            "duplicate" => json[..^1] + ",\"grant\":\"" + grant.Id + "\"}",
            "missing" => json.Replace("\"grant\":", "\"Grant\":"),
            _ => json.Replace($"\"{id}\"", $"\"{id}\",\"{id.Replace("-", "")[..16]}\"")
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Pipe()("fleet.end.batch", JsonSerializer.Deserialize<JsonElement>(json)));
        Assert.Equal(0, injector.Calls);
    }
    [Fact]
    public async Task Fleet_end_without_a_grant_for_the_caller_is_refused_and_types_nothing()
    {
        Own();
        var (exit, json) = await Cli(Pipe(), Guid.NewGuid());
        Assert.Equal((5, "refused", "grant-missing"), (exit, json.GetProperty("outcome").GetString(), json.GetProperty("reason").GetString()));
        Assert.Equal(0, injector.Calls);
    }
    [Fact]
    public async Task Fleet_end_with_a_read_only_session_credential_is_refused_by_the_host()
    {
        Own();
        var token = credentials.Mint(Guid.NewGuid().ToString(), "person-launch", 101, started, AgentProtocol.ScopeRead);
        var reader = credentials.Check(token, new([new PeerProcess(101, started, "agent.exe")], true)).Accepted!;
        var (exit, json) = await Cli(Pipe(reader));
        Assert.Equal((5, "policy"), (exit, json.GetProperty("reason").GetString()));
        Assert.Equal(0, injector.Calls);
    }
    [Theory]
    [InlineData("script", false)]
    [InlineData("none", false)]
    [InlineData("person", false)]
    [InlineData("script", true)]
    [InlineData("none", true)]
    [InlineData("person", true)]
    public async Task Fleet_end_from_a_script_a_caller_without_a_credential_or_a_person_client_is_refused_at_the_pipe(string who, bool batch)
    {
        Own();
        var channel = new Chan();
        if (who == "script") { credentials.Accept(channel, credentials.MintScript("dispatcher").Credential); }
        var handle = LocalApi.Handler(sessions, null!, new FixedCallerGuard(new Caller(who == "person" ? CallerKind.App : CallerKind.Agent, "fixture")),
            credentials: credentials, fleetStop: Open());
        if (who == "person") { credentials.Accept(channel, caller); }
        var body = batch ? JsonSerializer.SerializeToElement(new AgentBridge.Host.FleetEndBatchRequest(Guid.NewGuid(), grant.Id, [id]), ProtocolJson.Options)
            : JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), grant.Id, id), ProtocolJson.Options);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handle(channel, batch ? "fleet.end.batch" : FleetStopCommands.Op, body));
        Assert.Equal(0, injector.Calls);
    }
    Func<string, object?, Task<JsonElement>> Pipe(AgentCredential? who = null, IScopedFleetRoster? roster = null, bool missingRoster = false,
        bool platformSupported = true)
    {
        var channel = new Chan();
        credentials.Accept(channel, who ?? caller);
        var handle = LocalApi.Handler(sessions, null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")),
            credentials: credentials, fleetStop: Open(), audit: new(Folder) { LockTiming = FixtureLockTiming() }, fleet: missingRoster ? null : new FleetList(credentials, roster ?? new EndRoster(id))
            { PlatformSupported = platformSupported, LookupRetryDelay = (_, _) => Task.CompletedTask });
        return async (op, data) => op is Ops.Hello or AgentProtocol.Hello ? JsonSerializer.SerializeToElement(new { })
            : JsonSerializer.SerializeToElement(await handle(channel, op, JsonSerializer.SerializeToElement(data, ProtocolJson.Options)), ProtocolJson.Options);
    }
    sealed class EndRoster(string id) : IScopedFleetRoster
    {
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(new FleetRosterSnapshot("123",
            [new FleetMachine(Device, true, [new("agent_bridge_" + id.Replace("-", "")[..16], null, "idle", DateTimeOffset.UtcNow, SessionId: id)])
                { MessagingTrust = LiteFleetRoster.Trust }]));
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;
    }
    async Task<(int Exit, JsonElement Json)> Cli(Func<string, object?, Task<JsonElement>> exchange, Guid? grantId = null)
    {
        using var output = new StringWriter();
        var exit = await FleetEndCommands.RunAsync(["fleet", "end", "--request", Guid.NewGuid().ToString(), "--grant", (grantId ?? grant.Id).ToString(),
            "--session", id], "unused", output, new StringWriter(), "fixture", exchange);
        using var parsed = JsonDocument.Parse(output.ToString());
        return (exit, parsed.RootElement.Clone());
    }
    // G10: a remote end can be refused by the sending host before anything is sent, with the two reasons only a remote target has.
    [Theory]
    [InlineData("target-offline")]
    [InlineData("peer-not-trusted")]
    public async Task A_remote_end_refusal_made_by_the_sender_is_an_ordinary_exit_5_refusal(string reason)
    {
        var (exit, json) = await Cli((op, data) => Task.FromResult(op is Ops.Hello or AgentProtocol.Hello ? JsonSerializer.SerializeToElement(new { })
            : JsonSerializer.SerializeToElement(new FleetStopReceipt(((FleetStopInput)data!).Request, ((FleetStopInput)data).Grant, 0, "refused", reason), ProtocolJson.Options)));
        Assert.Equal(5, exit);
        Assert.Equal(("refused", reason), (json.GetProperty("outcome").GetString(), json.GetProperty("reason").GetString()));
    }
    // A stop request id is remembered from the audit, so a host restart (a fresh StopService, an empty
    // memory) never dispatches it again (fleet-grants.md, stop replay and audit).
    // The intent and terminal rows of one operation share its Gate.Operation (the request id stands in for it).
    AgentAuditEntry Row(Guid request, string phase, string outcome, Guid? grantId = null, string? session = null,
        string? principal = null, Guid? operation = null) =>
        new("local", request.ToString(), principal ?? credentials.PrincipalOf(caller), caller.Chain, Ops.SessionStop, session ?? id, outcome,
            Gate: new(1, operation ?? request, Guid.Empty, 0, phase, "local", "agent",
                StopAudit.Identity(Guid.Parse(id), 700, started), outcome == "attempted" ? "none" : outcome == "ended" ? "none" : "refused"))
        { Grant = (grantId ?? grant.Id).ToString() };
    [Fact]
    public async Task An_ended_stop_replays_from_the_audit_after_a_restart_without_dispatching()
    {
        Own();
        var request = Guid.NewGuid();
        var audit = new AgentAuditLog(Folder);
        Assert.True(audit.Append(Row(request, "intent", "attempted")));
        Assert.True(audit.Append(Row(request, "terminal", "ended")));
        var receipt = await End(request: request);
        Assert.Equal(("ended", null, 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Terminations));
        Assert.Contains(GateAuditProjection.Load(Folder).Rows, r => r.Action == "fleet.end.replay" && r.Request == request.ToString());
    }
    [Fact]
    public async Task A_stop_whose_outcome_was_never_recorded_is_unconfirmed_and_not_dispatched_again()
    {
        Own();
        var request = Guid.NewGuid();
        Assert.True(new AgentAuditLog(Folder).Append(Row(request, "intent", "attempted")));
        var logs = new List<string>();
        var receipt = await End(Provenance((_, _) => true, logs: logs), request);
        Assert.Equal(("unconfirmed", "duplicate-id", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Terminations));
        Assert.Equal([$"fleet end {id[..8]}: unconfirmed duplicate-id"], logs);
    }
    [Fact]
    public async Task A_request_id_already_bound_to_another_grant_is_refused()
    {
        Own();
        var request = Guid.NewGuid();
        var audit = new AgentAuditLog(Folder);
        Assert.True(audit.Append(Row(request, "intent", "attempted", grantId: Guid.NewGuid())));
        Assert.True(audit.Append(Row(request, "terminal", "ended", grantId: Guid.NewGuid())));
        var receipt = await End(request: request);
        Assert.Equal(("refused", "duplicate-id", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Fact]
    public async Task A_replay_is_refused_once_the_grant_is_revoked_or_the_kill_switch_is_on()
    {
        Own();
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await End(request: request)).Outcome);
        var calls = injector.Calls;
        Assert.Equal("ended", (await End(request: request)).Outcome);
        File.WriteAllText(Path.Combine(Folder, HostSettings.FileName),
            JsonSerializer.Serialize(new { agents = new { enabled = false }, launch = new { workspaces = new[] { new { label = "repo", path = f.Root, isolate = true } } } }));
        var off = await End(request: request);
        Assert.Equal(("refused", "kill-switch", calls), (off.Outcome, off.Reason, injector.Calls));
        Settings();
        Assert.Equal("ended", (await End(request: request)).Outcome);
        Assert.True(store.Revoke(grant.Id, 1).Usable);
        var revoked = await End(request: request);
        Assert.Equal(("refused", "grant-revoked", calls), (revoked.Outcome, revoked.Reason, injector.Calls));
    }
    [Fact]
    public async Task A_replay_is_refused_once_the_grant_has_expired()
    {
        grant = grant with { Id = Guid.NewGuid() };
        Assert.True(store.Issue(grant).Usable);
        Own();
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await End(request: request)).Outcome);
        var calls = injector.Calls;
        // FleetStopCommands reads the wall clock, so the grant expires in the store rather than by a short real-time window (#10735).
        Assert.True(store.Transaction(state => (GrantStore.Next(state with { Grants = state.Grants.Select(g => g.Id == grant.Id
            ? g with { ExpiresAt = new[] { DateTimeOffset.UtcNow, g.NotBefore.AddTicks(1) }.Max() } : g).ToArray() }, grant.Id, "grant.update"), new(GrantStoreProblem.None)), allowNew: false).Usable);
        var expired = await End(request: request);
        Assert.Equal(("refused", "grant-expired", calls), (expired.Outcome, expired.Reason, injector.Calls));
    }
    [Fact]
    public async Task A_replay_is_refused_when_the_caller_is_no_longer_a_subject_of_the_grant()
    {
        Own();
        var other = grant.Subjects[0] with { Session = Guid.NewGuid().ToString() };
        var narrowed = grant with { Id = Guid.NewGuid(), Subjects = [other] };
        Assert.True(store.Issue(narrowed).Usable);
        var request = Guid.NewGuid();
        var audit = new AgentAuditLog(Folder);
        Assert.True(audit.Append(Row(request, "intent", "attempted", grantId: narrowed.Id)));
        Assert.True(audit.Append(Row(request, "terminal", "ended", grantId: narrowed.Id)));
        var receipt = await Open().HandleAsync(caller, JsonSerializer.SerializeToElement(
            new FleetStopInput(1, request, narrowed.Id, id), ProtocolJson.Options));
        Assert.Equal(("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Fact]
    public async Task A_terminal_row_of_another_grant_caller_or_session_is_not_the_outcome()
    {
        Own();
        var audit = new AgentAuditLog(Folder);
        var cases = new (Guid Request, AgentAuditEntry Terminal)[]
        {
            (Guid.NewGuid(), default!), (Guid.NewGuid(), default!), (Guid.NewGuid(), default!),
        };
        cases[0].Terminal = Row(cases[0].Request, "terminal", "ended", principal: "someone-else");
        cases[1].Terminal = Row(cases[1].Request, "terminal", "ended", grantId: Guid.NewGuid());
        cases[2].Terminal = Row(cases[2].Request, "terminal", "ended", session: Guid.NewGuid().ToString());
        foreach (var (request, terminal) in cases)
        {
            Assert.True(audit.Append(Row(request, "intent", "attempted")));
            Assert.True(audit.Append(terminal));
            var receipt = await End(request: request);
            Assert.Equal(("unconfirmed", "duplicate-id", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        }
    }
    [Fact]
    public async Task A_replay_naming_another_generation_is_refused()
    {
        Own();
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await End(request: request)).Outcome);
        var audit = new AgentAuditLog(Folder);
        var rows = GateAuditProjection.Load(Folder).Rows.Where(r => r.Request == request.ToString() && r.Gate?.Generation is not null).ToArray();
        Assert.NotEmpty(rows);
        var stale = Guid.NewGuid();
        var recorded = rows[0].Gate!;
        Assert.True(audit.Append(Row(stale, "intent", "attempted") with { Gate = recorded with { Operation = stale, Generation = 9, PayloadDigest = Digest(stale, grant.Id, id, null) } }));
        Assert.True(audit.Append(Row(stale, "terminal", "ended") with { Gate = recorded with { Operation = stale, Phase = "terminal", Generation = 9, PayloadDigest = Digest(stale, grant.Id, id, null) } }));
        var receipt = await End(request: stale);
        Assert.Equal(("refused", "duplicate-id"), (receipt.Outcome, receipt.Reason));
    }
    [Fact]
    public async Task A_request_id_bound_to_another_caller_or_session_is_refused_without_dispatching()
    {
        Own();
        var byCaller = Guid.NewGuid();
        var bySession = Guid.NewGuid();
        var audit = new AgentAuditLog(Folder);
        foreach (var phase in new[] { ("intent", "attempted"), ("terminal", "ended") })
        {
            Assert.True(audit.Append(Row(byCaller, phase.Item1, phase.Item2, principal: "someone-else")));
            Assert.True(audit.Append(Row(bySession, phase.Item1, phase.Item2, session: Guid.NewGuid().ToString())));
        }
        foreach (var request in new[] { byCaller, bySession })
        {
            var receipt = await End(request: request);
            Assert.Equal(("refused", "duplicate-id", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        }
    }
    [Fact]
    public async Task More_than_one_distinct_terminal_for_an_operation_is_unconfirmed_and_a_terminal_of_another_operation_is_not_trusted()
    {
        Own();
        var conflicting = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var audit = new AgentAuditLog(Folder);
        Assert.True(audit.Append(Row(conflicting, "intent", "attempted")));
        Assert.True(audit.Append(Row(conflicting, "terminal", "ended")));
        Assert.True(audit.Append(Row(conflicting, "terminal", "unconfirmed")));
        Assert.True(audit.Append(Row(foreign, "intent", "attempted")));
        Assert.True(audit.Append(Row(foreign, "terminal", "ended", operation: Guid.NewGuid())));
        foreach (var request in new[] { conflicting, foreign })
        {
            var receipt = await End(request: request);
            Assert.Equal(("unconfirmed", "duplicate-id", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        }
    }
    [Fact]
    public async Task A_request_refused_before_dispatch_may_be_sent_again_with_the_same_id()
    {
        Own();
        var request = Guid.NewGuid();
        Assert.True(new AgentAuditLog(Folder).Append(Row(request, "terminal", "refused")));
        Assert.Equal("ended", (await End(request: request)).Outcome);
        Assert.Equal(1, injector.Calls);
    }
    static string Digest(Guid request, Guid grantId, string session, string? target) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"fleet.end/1|{request}|{grantId}|{session}|{target}")));
    [Fact]
    public async Task Stop_audit_rows_record_the_grant_generation_payload_digest_and_caps()
    {
        Own();
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await End(request: request)).Outcome);
        var rows = GateAuditProjection.Load(Folder).Rows.Where(r => r.Action == Ops.SessionStop && r.Request == request.ToString()).ToArray();
        Assert.Equal(["intent", "terminal"], rows.Select(r => r.Gate!.Phase).ToArray());
        Assert.All(rows, r => Assert.Equal((grant.Generation, Digest(request, grant.Id, id, null), grant.Caps),
            (r.Gate!.Generation, r.Gate.PayloadDigest, r.Gate.Caps)));
    }
    [Fact]
    public async Task A_request_resent_with_a_changed_payload_is_refused_without_dispatching()
    {
        Own();
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await End(request: request)).Outcome);
        var calls = injector.Calls;
        var changed = await Open().HandleAsync(caller, JsonSerializer.SerializeToElement(
            new FleetStopInput(1, request, grant.Id, id, Device), ProtocolJson.Options));
        Assert.Equal(("refused", "duplicate-id", calls), (changed.Outcome, changed.Reason, injector.Calls));
    }
    [Fact]
    public void Generation_digest_and_caps_are_valid_only_together_on_a_stop_row()
    {
        GateAuditMetadata Gate(long? generation, string? digest, GrantCaps? caps) =>
            new(1, Guid.NewGuid(), Guid.NewGuid(), 1, "intent", "local", "agent", Guid.NewGuid(), "none",
                Generation: generation, PayloadDigest: digest, Caps: caps);
        var target = Guid.NewGuid().ToString();
        var digest = new string('a', 64);
        var caps = new GrantCaps(3, 3, 2);
        Assert.True(Gate(1, digest, caps).Valid(Ops.SessionStop, target, "attempted"));
        Assert.True(Gate(null, null, null).Valid(Ops.SessionStop, target, "attempted"));
        Assert.False(Gate(1, null, caps).Valid(Ops.SessionStop, target, "attempted"));
        Assert.False(Gate(0, digest, caps).Valid(Ops.SessionStop, target, "attempted"));
        Assert.False(Gate(1, "not-hex", caps).Valid(Ops.SessionStop, target, "attempted"));
        Assert.False(Gate(1, digest, new GrantCaps(0, 3, 2)).Valid(Ops.SessionStop, target, "attempted"));
        Assert.False(Gate(1, digest, caps).Valid("session.launch", target, "attempted"));
    }
    // The gate metadata as the previous version read it: no generation, digest or caps.
    sealed record PreviousGate(int V, Guid Operation, Guid Run, long Sequence, string Phase, string Path,
        string ActorKind, Guid Incarnation, string ReasonCode, Guid? Question = null, string? LaunchBinding = null,
        string? GrantBinding = null, ProcessInstance? LaunchProcess = null, string? ClientKind = null, string? ClientPlatform = null);
    [Fact]
    public void An_old_row_without_the_new_fields_is_unchanged_and_a_new_row_is_read_by_the_previous_shape()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var oldRow = new GateAuditMetadata(1, Guid.NewGuid(), Guid.NewGuid(), 4, "intent", "local", "agent", Guid.NewGuid(), "none");
        var text = JsonSerializer.Serialize(oldRow, web);
        Assert.DoesNotContain("generation", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("payloadDigest", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("caps", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(oldRow, JsonSerializer.Deserialize<GateAuditMetadata>(text, web));
        Assert.True(oldRow.Valid(Ops.SessionStop, Guid.NewGuid().ToString(), "attempted"));
        var current = oldRow with { Generation = 2, PayloadDigest = new string('b', 64), Caps = new GrantCaps(3, 3, 2) };
        var previous = JsonSerializer.Deserialize<PreviousGate>(JsonSerializer.Serialize(current, web), web)!;
        Assert.Equal((oldRow.Operation, oldRow.Sequence, oldRow.Phase, oldRow.ReasonCode), (previous.Operation, previous.Sequence, previous.Phase, previous.ReasonCode));
    }
    [Fact]
    public async Task A_stop_that_really_ended_replays_ended_when_retried_and_never_dispatches_twice()
    {
        Own();
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await End(request: request)).Outcome);
        var calls = injector.Calls;
        var again = await End(request: request);
        Assert.Equal(("ended", null, calls), (again.Outcome, again.Reason, injector.Calls));
        Assert.Contains(GateAuditProjection.Load(Folder).Rows, r => r.Action == "fleet.end.replay" && r.Request == request.ToString());
    }
    // #9535/#9649: the fixtures' audit-lock clock runs at 1/lockSlowdown of real time, so rows contending on a loaded runner wait
    // about 30 s rather than the production 2 s, and a lock that is never released still fails in bounded time.
    long lockSlowdown = 15;
    AuditLockTiming FixtureLockTiming() => new(() => Environment.TickCount64 / lockSlowdown, () => Thread.Sleep(20));
    FileStream HoldAuditLock() => new(Path.Combine(Folder, AgentAuditLog.FolderName) + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    // #2741: an agent ends a session an agent started, by the host's own launch record (no grant), never by guess.
    FleetStopCommands Provenance(Func<string, SessionProcess?, bool> fleetWorker, bool pending = false, ISessionLauncher? launcher = null, bool auditFailure = false,
        StopService? stopper = null, Func<string, bool>? oneShot = null, Func<AgentCredential, FleetStopInput, Task<FleetStopReceipt>>? remote = null, List<string>? logs = null, Func<int, ProcessAncestry>? ancestry = null) => new(Folder, key, () => "123", Device, credentials,
        new(source, new(Device, "fixture", "windows", "1"), stops: stopper ?? stops, launcher: launcher ?? new Worker(fleetWorker)) { Ancestry = ancestry ?? ProcessChain.Read }, source, stopper ?? stops,
        inspect: pid => new(control.Exited && !control.Running.Contains(pid) ? GrantProcessStatus.Exited : GrantProcessStatus.Live, new(pid, started)),
        // #9506: concurrent batch rows contend for the audit lock; the slowed fixture clock keeps a slow runner from refusing audit-unavailable.
        stopAudit: auditFailure ? new(Folder, maxBytes: 0) : new(Folder) { LockTiming = FixtureLockTiming() }, log: logs is null ? null : logs.Add)
        { IsRemote = remote is null ? null : target => target is not null && target != Device, RemoteEnd = remote };
    Task<FleetStopReceipt> EndByRecord(FleetStopCommands handler, string? session = null, string? target = null, bool force = false) => handler.HandleAsync(caller,
        JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, session ?? id, target, Force: force ? true : null), ProtocolJson.Options));
    // N4 (#6860): a worker is standing unless its retained launch request record says end-when-idle.
    readonly Microsoft.Extensions.Time.Testing.FakeTimeProvider requestClock = new(DateTimeOffset.UtcNow);
    Func<string, bool> Launched(bool? endWhenIdle, TimeSpan age = default)
    {
        var requests = AgentBridge.Host.Core.Launch.LaunchRequestStore.Open(Folder, requestClock).Store!;
        requests.Enqueue("n4", "launch", new LaunchRequest { Request = "n4", EndWhenIdle = endWhenIdle });
        Assert.True(requests.Begin("n4") && requests.Launched("n4", id));
        requestClock.Advance(age);
        return session => FleetStopCommands.EndsWhenIdle(requests, session);
    }
    // Owner (Dec 15, Phase 1): any agent of the account ends any session; the launch record, its end-when-idle and its age decide nothing.
    [Theory]
    [InlineData(null, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(true, 25)]
    public async Task A_record_backed_end_ends_an_idle_session_whatever_its_launch_record_says(bool? endWhenIdle, int hours)
    {
        Launched(endWhenIdle, TimeSpan.FromHours(hours));
        var receipt = await EndByRecord(Provenance((_, process) => process is { Id: 700 }));
        Assert.Equal(("ended", null, 1), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    // The only guard (owner, Dec 15): a working (mid-turn) session is refused "working" unless forced; forced, it is ended without typing into it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_working_session_is_refused_unless_forced_and_a_forced_end_types_nothing(bool force)
    {
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        var receipt = await EndByRecord(Provenance((_, _) => false), force: force);
        Assert.Equal((force ? "ended" : "refused", force ? null : "working", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Equal(force, control.Opens > 0);
    }
    // Waiting on a person, asking or holding background work is not mid-turn: an agent's end takes it without force, typing nothing.
    [Fact]
    public async Task A_waiting_session_is_ended_without_force_and_nothing_is_typed()
    {
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Waiting };
        var receipt = await EndByRecord(Provenance((_, _) => false));
        Assert.Equal(("ended", null, 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    // #6783: a finished session whose row still carries a stale error, or whose attention the end does not recognise,
    // is ended by the record and never refused on that state; a working one stays under the recovery rule above.
    // Item 4: an idle row with attention and no question is what `fleet list` shows as attention.kind=unknown (FleetPublisher
    // Evidence), the shape of the nine Dec 10 sessions; each kind is ended and nothing is refused, so no "refused: state (Agent error)".
    [Theory]
    [InlineData(SessionStatus.Idle, AttentionKind.Error)]
    [InlineData(SessionStatus.Idle, AttentionKind.SignInNeeded)]
    [InlineData(SessionStatus.Idle, AttentionKind.NotResponding)]
    [InlineData(SessionStatus.Errored, null)]
    [InlineData(SessionStatus.Errored, AttentionKind.Error)]
    public async Task A_finished_session_with_stale_or_unknown_attention_is_ended_not_refused_on_its_state(SessionStatus status, AttentionKind? kind)
    {
        source.Sessions[0] = source.Sessions[0] with
        { Status = status, Attention = kind is { } k ? new Attention { Kind = k, Since = started, Agent = AgentKind.Copilot } : null };
        control.ExitOnTyping = false;
        var logs = new List<string>();
        var receipt = await EndByRecord(Provenance((_, _) => false, logs: logs));
        Assert.Equal(("ended", null), (receipt.Outcome, receipt.Reason));
        Assert.True(control.Opens > 0);
        Assert.Empty(logs);
    }
    // Self-review (Dec 15): the rule is rechecked at every fence. A session that turns working once authorized is refused (only an
    // explicit force ends it), and one that stops being idle just before /exit is ended without a key typed.
    [Fact]
    public async Task A_session_turning_working_after_authorization_is_refused_without_force()
    {
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Waiting };
        control.Before = () => source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        var receipt = await EndByRecord(Provenance((_, _) => false));
        Assert.Equal(("refused", 0, 0), (receipt.Outcome, control.Terminations, injector.Calls));
    }
    [Fact]
    public async Task A_session_that_stops_being_idle_before_exit_is_typed_is_ended_untyped()
    {
        injector.BeforeSlot = () => { source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Waiting }; return Task.CompletedTask; };
        var receipt = await EndByRecord(Provenance((_, _) => false));
        Assert.Equal(("ended", null, 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Fact]
    public async Task Force_is_only_for_an_end_by_the_record()
    {
        Own();
        var receipt = await Open().HandleAsync(caller, JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), grant.Id, id, Force: true), ProtocolJson.Options));
        Assert.Equal(("refused", "bad-argument", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    // The stop journal reads a refusal whose target is its own request as unbound, so a request may not be its session's id (#7409).
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_request_id_equal_to_its_session_is_refused(bool shortForm)
    {
        Own();
        var session = shortForm ? id.Replace("-", "")[..16] : id;
        var receipt = await Open().HandleAsync(caller, JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.Parse(id), grant.Id, session), ProtocolJson.Options));
        Assert.Equal(("refused", "bad-argument", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    // #7512: --target names this host by its device id or its node id (agent_bridge_ + the id's first 16 hex); any other host is scope.
    [Theory]
    [InlineData(Device, null)]
    [InlineData("agent_bridge_aaaaaaaaaaaaaaaa", null)]
    [InlineData("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "scope")]
    [InlineData("agent_bridge_bbbbbbbbbbbbbbbb", "scope")]
    public async Task A_record_backed_end_takes_this_hosts_device_or_node_id_as_local(string target, string? reason)
    {
        var receipt = await EndByRecord(Provenance((_, process) => process is { Id: 700 }), target: target);
        Assert.Equal((reason is null ? "ended" : "refused", reason, reason is null ? 1 : 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Theory]
    [InlineData(Device, null)]
    [InlineData("agent_bridge_aaaaaaaaaaaaaaaa", null)]
    [InlineData("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", "scope")]
    [InlineData("agent_bridge_bbbbbbbbbbbbbbbb", "scope")]
    public async Task A_granted_end_takes_this_hosts_device_or_node_id_as_local(string target, string? reason)
    {
        Own();
        var receipt = await End(target: target);
        Assert.Equal((reason is null ? "ended" : "refused", reason, reason is null ? 1 : 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    // Reaper (Chief, Dec 15): a fleet launch that answered unconfirmed is recorded failed/unconfirmed with no session, even once its session
    // registers. Its end-when-idle still counts when the launch is proven to have started this very session (the launch binding the host's
    // own idle end uses), and never for a session the launch did not start.
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    public async Task An_unconfirmed_launchs_end_when_idle_counts_once_that_launch_is_proven_to_have_started_the_session(bool proven, string? reason)
    {
        var requests = AgentBridge.Host.Core.Launch.LaunchRequestStore.Open(Folder, requestClock).Store!;
        var key = AgentPipeLaunch.Key("agent:fixture/launcher", "r-unconfirmed");
        requests.Enqueue(key, "launch", new LaunchRequest { Request = "r-unconfirmed", EndWhenIdle = true, DisplayRole = "reviewer" });
        Assert.True(requests.Begin(key) && requests.Fail(key, "unconfirmed"));
        var launch = AgentPipeLaunch.LaunchIdOfRecord(key)!.Value;
        Func<Guid, string, bool> launchedBy = (request, session) => proven && request == launch && session == id;
        var receipt = await EndByRecord(Provenance((_, process) => process is { Id: 700 }));
        Assert.Equal(reason, receipt.Reason);
        Assert.Equal(proven, FleetStopCommands.EndsWhenIdle(requests, id, launchedBy));
        Assert.Equal(proven ? key : null, FleetStopCommands.ReviewerRequest(requests, id, launchedBy));
    }
    // Chief S55 (Dec 19): a reviewer launched with endWhenIdle stated false is kept; the reviewer idle end is only for one left unsaid (or true).
    [Theory]
    [InlineData(null, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_reviewer_launched_with_end_when_idle_false_is_no_idle_reviewer(bool? endWhenIdle, bool ends)
    {
        var requests = AgentBridge.Host.Core.Launch.LaunchRequestStore.Open(Folder, requestClock).Store!;
        var key = AgentPipeLaunch.Key("agent:fixture/launcher", "r-kept");
        requests.Enqueue(key, "launch", new LaunchRequest { Request = "r-kept", EndWhenIdle = endWhenIdle, DisplayRole = "reviewer" });
        Assert.True(requests.Begin(key) && requests.Fail(key, "unconfirmed"));
        var launch = AgentPipeLaunch.LaunchIdOfRecord(key)!.Value;
        Assert.Equal(ends ? key : null, FleetStopCommands.ReviewerRequest(requests, id, (request, session) => request == launch && session == id));
    }

    // An agent has no override: only a person ends a standing worker (#6860); an includeStanding field is an unknown one.
    [Fact]
    public async Task An_agent_cannot_override_standing_and_an_include_standing_field_is_refused()
    {
        var receipt = await Provenance((_, process) => process is { Id: 700 }).HandleAsync(caller, JsonSerializer.SerializeToElement(
            new { version = 1, request = Guid.NewGuid(), grant = Guid.Empty, session = id, includeStanding = true }, ProtocolJson.Options));
        Assert.Equal(("refused", "bad-argument", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Fact]
    public async Task A_person_ending_from_the_app_still_ends_a_session()
    {
        Assert.Equal(StopOutcome.Ended, (await stops.StopAsync(new() { Id = id, Request = Guid.NewGuid().ToString() })).Outcome);
        Assert.Equal(1, injector.Calls);
    }
    [Fact]
    public async Task A_session_without_agent_launch_provenance_is_ended_too()
    {
        Assert.Equal(("ended", null), ((await EndByRecord(Provenance((_, _) => false))).Outcome, (await Task.FromResult<string?>(null))));
        Assert.Equal(1, injector.Calls);
    }
    [Fact]
    public async Task An_agent_ends_a_session_the_launch_record_shows_an_agent_started()
    {
        var receipt = await EndByRecord(Provenance((_, process) => process is { Id: 700 }));
        Assert.Equal(("ended", null), (receipt.Outcome, receipt.Reason));
        Assert.Equal(1, injector.Calls);
    }
    // #6392: with restrictions off a nested launch-scoped agent ends a recorded fleet worker as a launch gives it one; "on" refuses it again.
    [Theory]
    [InlineData("off", "ended", null, null)]
    [InlineData("on", "refused", "policy", "caller-scope")]
    [InlineData("on at dispatch", "refused", "policy", "restrictions-caller")]
    public async Task A_nested_agent_ends_a_recorded_worker_only_while_restrictions_are_off(string restrictions, string outcome, string? reason, string? why)
    {
        void On() => File.WriteAllText(Path.Combine(Folder, HostSettings.FileName), File.ReadAllText(Path.Combine(Folder, HostSettings.FileName)).Replace("\"agents\":{", "\"agents\":{\"restrictions\":\"on\","));
        // "on at dispatch" turns restrictions on once the stop opens the process, after the record path's first check.
        if (restrictions == "on") { On(); }
        if (restrictions == "on at dispatch") { control.Before = On; }
        var token = credentials.Mint(Guid.NewGuid().ToString(), "agent-launch", 101, started, AgentProtocol.ScopeReadReplyLaunch, depth: 1, ["ancestor"]);
        var nested = credentials.Check(token, new([new PeerProcess(101, started, "agent.exe")], true)).Accepted!;
        var logs = new List<string>();
        var receipt = await Provenance((_, process) => process is { Id: 700 }, logs: logs).HandleAsync(nested,
            JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id), ProtocolJson.Options));
        Assert.Equal((outcome, reason, reason is null ? 1 : 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Equal(why is null ? Array.Empty<string>() : [$"fleet end {id[..8]}: refused policy ({why})"], logs);
    }
    // #9129: a discovery hold (an unrecognised claude process, as on one VM) refuses only a target the host cannot place, as "scope" on the
    // wire with the check in the host log; a session whose process the host knows is ended through it, as a person's end is. #10751: with no
    // hold, an id this host never knew is refused target-not-found, not scope.
    [Theory]
    [InlineData(true, "scope", "refused scope (discovery-held)")]
    [InlineData(false, "target-not-found", "refused target-not-found")]
    public async Task A_discovery_hold_refuses_only_an_unknown_target(bool held, string reason, string logged)
    {
        if (held) { source.Held = new("an unrecognised claude process (pid 1)", [AgentKind.Claude, AgentKind.Copilot]); }
        var unknown = Guid.NewGuid().ToString();
        var logs = new List<string>();
        var receipt = await EndByRecord(Provenance((_, _) => false, logs: logs), unknown);
        Assert.Equal(("refused", reason, 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Equal([$"fleet end {unknown[..8]}: {logged}"], logs);
        var known = await EndByRecord(Provenance((_, _) => false));
        Assert.Equal(("ended", null, 1), (known.Outcome, known.Reason, injector.Calls));
    }
    // #10751 (owner, Dec 31): a dead session stayed listed for days because every end of it was refused scope (no-process). Now it is ended as
    // already gone, audited as any end, and leaves this host's list (so its roster publication); a bound process must be proven exited.
    [Theory]
    [InlineData("unbound", "ended")]
    [InlineData("exited", "ended")]
    [InlineData("running", "refused")]
    public async Task An_end_of_a_listed_session_whose_process_is_gone_ends_it_as_already_gone(string process, string outcome)
    {
        source.Binding = _ => process == "unbound" ? null : new(700, null);
        control.Exited = process == "exited";
        var logs = new List<string>();
        var request = Guid.NewGuid();
        var handler = Provenance((_, _) => false, logs: logs);
        var receipt = await handler.HandleAsync(caller, JsonSerializer.SerializeToElement(new FleetStopInput(1, request, Guid.Empty, id), ProtocolJson.Options));
        Assert.Equal((outcome, outcome == "ended" ? null : "scope", outcome == "ended" ? id : null, 0), (receipt.Outcome, receipt.Reason, receipt.SessionId, injector.Calls));
        Assert.Equal(outcome == "ended" ? [] : [id], source.Snapshot().Select(s => s.Id));
        Assert.Equal([$"fleet end {id[..8]}: {(outcome == "ended" ? "ended already-gone" : "refused scope (no-process)")}"], logs);
        if (outcome != "ended") { return; }
        var rows = GateAuditProjection.Load(Folder).Rows.Where(r => r.Action == Ops.SessionStop && r.Request == request.ToString()).ToArray();
        Assert.Equal([("intent", "attempted"), ("terminal", "ended")], rows.Select(r => (r.Gate!.Phase, r.Outcome)));
        Assert.All(rows, r => Assert.Equal(id, r.Target));
        // The same request again is the recorded end, not a refusal of a session that is no longer listed.
        var again = await handler.HandleAsync(caller, JsonSerializer.SerializeToElement(new FleetStopInput(1, request, Guid.Empty, id), ProtocolJson.Options));
        Assert.Equal(("ended", null), (again.Outcome, again.Reason));
    }
    [Fact]
    public async Task A_dead_session_this_host_launched_is_ended_from_another_host_though_no_longer_listed()
    {
        var handler = Recorded("grant");
        source.Sessions = [];
        source.Binding = _ => null;
        control.Exited = true;
        var receipt = await handler.HandleRemoteAsync(GrantRemote(), JsonSerializer.SerializeToElement(
            new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, Device), ProtocolJson.Options));
        Assert.Equal(("ended", null, id, 0), (receipt.Outcome, receipt.Reason, receipt.SessionId, injector.Calls));
    }
    // Review of #10752 (P1): a running -p one-shot is bound in the launch record but never listed. Its recorded process still runs, so the end
    // is refused as before, and nothing the host keeps of it (its live launch slot) is forgotten.
    [Fact]
    public async Task An_unlisted_one_shot_whose_recorded_process_still_runs_is_still_refused()
    {
        var handler = Recorded("grant");
        source.Sessions = [];
        source.Binding = _ => null;
        Assert.True(credentials.LaunchGate.CheckLaunch("origin", "one-shot", new('a', 64)).Allowed);
        credentials.LaunchGate.LaunchStarted("origin", "one-shot", id);
        var receipt = await EndByRecord(handler);
        Assert.Equal(("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.True(credentials.LaunchGate.SessionEnded(id));
    }
    // #10752 review: a root that exited while its recovery tree is still held may leave children running, so an unlisted session in that
    // state is not gone; the end is refused as before and its live launch slot kept.
    [Fact]
    public async Task An_unlisted_session_whose_recovery_tree_is_still_held_is_not_ended_as_gone()
    {
        var handler = Recorded("grant", recoveryHeld: true);
        source.Sessions = [];
        source.Binding = _ => null;
        control.Exited = true;
        Assert.True(credentials.LaunchGate.CheckLaunch("origin", "held", new('a', 64)).Allowed);
        credentials.LaunchGate.LaunchStarted("origin", "held", id);
        var receipt = await EndByRecord(handler);
        Assert.Equal(("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.True(credentials.LaunchGate.SessionEnded(id));
    }
    // #10752 review: a resume that binds a new process between Gone()'s check and the row's removal is seen under the launch records' lock,
    // so the end is refused and the resumed session's launch slot kept.
    [Fact]
    public async Task A_resume_bound_while_the_end_waits_for_discovery_is_not_ended_as_gone()
    {
        LaunchService? launcher = null;
        _ = Recorded("grant", launched: l => launcher = l);
        source.Sessions = [];
        source.Binding = _ => null;
        control.Exited = true;
        control.Running.Add(800);
        Assert.True(credentials.LaunchGate.CheckLaunch("origin", "resume", new('a', 64)).Allowed);
        credentials.LaunchGate.LaunchStarted("origin", "resume", id);
        source.BeforeForget = () =>
        {
            var resume = Guid.NewGuid();
            launcher!.Provenance.Preparing(resume, id, "fleet");
            launcher.Provenance.Bound(resume, id, new(800, started));
        };
        var logs = new List<string>();
        var receipt = await EndByRecord(Provenance((_, _) => false, launcher: launcher, logs: logs));
        Assert.Equal(("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Equal([$"fleet end {id[..8]}: refused scope (process-changed)"], logs);
        Assert.True(credentials.LaunchGate.SessionEnded(id));
    }
    // #10752 review: an unlisted session a launch here recorded is ended as gone once; a second end with a new request id finds nothing to end,
    // so the gate audit never sees two successful stops of one incarnation (which invalidates its window).
    [Fact]
    public async Task A_second_already_gone_end_with_a_new_request_is_not_found_and_keeps_the_audit_valid()
    {
        var since = DateTimeOffset.UtcNow.AddMinutes(-1);
        var handler = Recorded("grant");
        source.Sessions = [];
        source.Binding = _ => null;
        control.Exited = true;
        var first = await EndByRecord(handler);
        var second = await EndByRecord(handler);
        Assert.Equal((("ended", (string?)null), ("refused", (string?)"target-not-found"), 0),
            ((first.Outcome, first.Reason), (second.Outcome, second.Reason), injector.Calls));
        Assert.False(GateAuditProjection.ReadWindow(Folder, since).Invalidated);
    }
    // #10752 review: the kill switch turned on while the end waits for discovery refuses it with that code; nothing reads ended, the slot is kept.
    [Fact]
    public async Task A_kill_switch_turned_on_while_the_end_waits_for_discovery_refuses_it()
    {
        var handler = Recorded("grant");
        source.Sessions = [];
        source.Binding = _ => null;
        control.Exited = true;
        Assert.True(credentials.LaunchGate.CheckLaunch("origin", "killed", new('a', 64)).Allowed);
        credentials.LaunchGate.LaunchStarted("origin", "killed", id);
        var settings = Path.Combine(Folder, HostSettings.FileName);
        source.BeforeForget = () => File.WriteAllText(settings, File.ReadAllText(settings).Replace("\"agents\":{\"enabled\":true", "\"agents\":{\"enabled\":false"));
        var receipt = await EndByRecord(handler);
        Assert.Equal(("refused", "kill-switch", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.True(credentials.LaunchGate.SessionEnded(id));
    }
    // #10752 review: a listed session whose start was never read, its bound pid reused by a live process during the discovery wait, is not gone.
    [Fact]
    public async Task A_bound_pid_reused_while_the_end_waits_for_discovery_is_not_ended_as_gone()
    {
        source.Binding = _ => new(700, null);
        control.Exited = true;
        Assert.True(credentials.LaunchGate.CheckLaunch("origin", "reused", new('a', 64)).Allowed);
        credentials.LaunchGate.LaunchStarted("origin", "reused", id);
        source.BeforeForget = () => control.Exited = false;
        var receipt = await EndByRecord(Provenance((_, _) => false));
        Assert.Equal(("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Single(source.Snapshot());
        Assert.True(credentials.LaunchGate.SessionEnded(id));
    }
    // #10752 review (Q43 P2-1): a listed row is gone only when every process a launch here recorded for it has exited too, as an unlisted one.
    [Fact]
    public async Task A_listed_session_whose_recorded_process_still_runs_is_not_ended_as_gone()
    {
        var handler = Recorded("grant");
        source.Binding = _ => new(701, started);
        control.Exited = true;
        control.Running.Add(700);
        var receipt = await EndByRecord(handler);
        Assert.Equal(("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Single(source.Snapshot());
    }
    // #10752 review: a listed session whose bound process (pid and start) has exited before discovery's next pass is ended as already gone
    // rather than sent to the stopper, which refused it as stale and kept the row.
    [Fact]
    public async Task A_listed_session_whose_bound_process_exited_before_the_next_pass_ends_as_already_gone()
    {
        control.Exited = true;
        var logs = new List<string>();
        var receipt = await EndByRecord(Provenance((_, _) => false, logs: logs));
        Assert.Equal(("ended", null, 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        Assert.Empty(source.Snapshot());
        Assert.Equal([$"fleet end {id[..8]}: ended already-gone"], logs);
    }
    [Fact]
    public async Task An_agent_still_cannot_end_its_own_session_once_its_process_is_gone()
    {
        source.Sessions = [.. source.Sessions, FleetPublisherTests.NewSession(2) with { Id = caller.Session, Cwd = f.Root }];
        source.Binding = s => s == caller.Session ? null : new(700, started);
        var logs = new List<string>();
        var receipt = await EndByRecord(Provenance((_, _) => false, logs: logs), caller.Session);
        Assert.Equal(("refused", "scope", 2), (receipt.Outcome, receipt.Reason, source.Snapshot().Count));
        Assert.Equal([$"fleet end {caller.Session[..8]}: refused scope (self)"], logs);
    }
    [Fact]
    public async Task A_session_a_person_started_or_with_an_unreadable_launch_record_is_ended_too()
    {
        Assert.Equal("ended", (await EndByRecord(Provenance((_, _) => throw new InvalidOperationException("refused: launch provenance is unavailable")))).Outcome);
        Assert.Equal(1, injector.Calls);
    }
    void Hung(AttentionKind kind = AttentionKind.NotResponding) => source.Sessions[0] = source.Sessions[0] with
    { Status = SessionStatus.Working, Attention = new Attention { Kind = kind, Since = started, Agent = AgentKind.Copilot } };
    string ProvenancePath => Path.Combine(f.Root, "recovery-provenance.json");
    FleetStopCommands Recorded(string kind = "fleet", Action? committed = null, bool auditFailure = false, StopService? stopper = null, bool recoveryHeld = false,
        Action<LaunchService>? launched = null)
    {
        var record = new LaunchProvenance(ProvenancePath, _ => { });
        var request = launch;
        if (kind != "missing")
        {
            record.Preparing(request, id, kind == "fleet" ? "fleet" : null, depth: kind == "person" ? 0 : record.DepthKept(id),
                agentOrigin: kind == "grant");
            if (kind != "unfinished") { record.Bound(request, id, new(kind == "mismatch" ? 701 : 700, started)); }
            if (recoveryHeld) { Assert.True(record.HoldRecoveryTree(id, new(700, started), true)); }
        }
        // Only provenance is exercised: no starter, locator or agent is invoked.
        var launcher = new LaunchService(deliveryGate, source, probe, injector, null!, null!, null!,
            new() { CopilotHome = f.CopilotHome, ClaudeHome = f.Root, CodexHome = f.Root, ProvenanceFile = ProvenancePath });
        launcher.RegistryMetadataCommitted += committed;
        launched?.Invoke(launcher);
        return Provenance((_, _) => false, launcher: launcher, auditFailure: auditFailure, stopper: stopper);
    }
    [Theory]
    [InlineData("grant", "ended")]
    [InlineData("person", "refused")]
    [InlineData("missing", "refused")]
    [InlineData("unfinished", "refused")]
    [InlineData("mismatch", "refused")]
    [InlineData("unknown-resume", "refused")]
    public async Task Recovery_requires_positive_agent_origin_and_exact_durable_binding(string kind, string outcome)
    {
        Own(); Hung();
        Assert.Equal(outcome, (await End(Recorded(kind))).Outcome);
        Assert.Equal(outcome == "ended" ? 1 : 0, injector.Calls);
    }
    [Theory]
    [InlineData(AttentionKind.Error)]
    [InlineData(AttentionKind.NotResponding)]
    public async Task A_person_resumed_without_a_record_is_not_agent_origin_even_with_an_exact_stop_grant(AttentionKind kind)
    {
        grant = grant with { Id = Guid.NewGuid(), StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        Hung(kind);
        var handler = Recorded("person-resumed");
        Assert.Equal(1, new LaunchProvenance(ProvenancePath, _ => { }).DepthKept(id));
        var receipt = await End(handler);
        Assert.Equal(("refused", "scope", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Terminations));
    }
    [Fact]
    public async Task Graceful_root_exit_with_a_surviving_child_is_unconfirmed()
    {
        Own(); Hung();
        control.TreeExited = false;
        var receipt = await End(Provenance((_, _) => true));
        Assert.Equal(("unconfirmed", 1), (receipt.Outcome, counters.Read(grant.Id, 1).Usage!.Live));
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Unbound_recovery_reservations_keep_admission_closed_after_restart_and_late_registration(bool abandoned, bool commit)
    {
        grant = grant with { Id = Guid.NewGuid(), Caps = new(3, 3, 1), StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        Assert.True(counters.Reserve(grant.Id, 1, launch, grant.Subjects[0], new('b', 64)).Accepted);
        if (abandoned) { Assert.True(counters.Abandon(launch, false).Accepted); }
        Hung();
        control.TreeExited = false;
        var receipt = await End(Recorded("grant"));
        Assert.Equal(("unconfirmed", "still-running", true), (receipt.Outcome, receipt.Reason, control.Exited));
        var restarted = new GrantCounters(new(Folder, key, new(Folder), grant.Scope));
        Assert.True(restarted.Reconcile(grant.Id, _ => new(null), _ => new(GrantProcessStatus.Exited)).Accepted);
        Assert.Equal(GrantCounterProblem.Live, restarted.Reserve(grant.Id, 1, Guid.NewGuid(), grant.Subjects[0], new('c', 64)).Problem);
        if (commit) { Assert.True(restarted.Commit(launch, Target, "ask").Accepted); }
        var ended = false;
        Assert.True(restarted.Reconcile(grant.Id, _ => new(Target, Permissions: "ask"), _ => new(GrantProcessStatus.Exited),
            _ => ended = true).Accepted);
        Assert.Equal(GrantCounterProblem.Live, new GrantCounters(new(Folder, key, new(Folder), grant.Scope))
            .Reserve(grant.Id, 1, Guid.NewGuid(), grant.Subjects[0], new('d', 64)).Problem);
        Assert.False(ended);
    }
    [Theory]
    [InlineData("ended")]
    [InlineData("child")]
    [InlineData("revoked")]
    [InlineData("trust")]
    [InlineData("excluded")]
    [InlineData("pid")]
    [InlineData("unproven")]
    public async Task An_exited_root_leaving_discovery_keeps_held_child_cleanup_authorized_or_unconfirmed(string change)
    {
        Own(); Hung();
        control.ProvesRootExit = change != "unproven";
        control.BeforeWait = () =>
        {
            source.Sessions.Clear(); source.Binding = _ => null;
            f.Processes.Exit(AgentKind.Copilot, 700);
            if (change == "revoked") { Assert.True(store.Revoke(grant.Id, 1).Usable); }
            if (change == "trust") { stops.LaunchHeld = _ => "folder trust"; }
            if (change == "excluded") { Settings(excluded: true); }
            if (change == "pid") { source.Binding = _ => new(700, started.AddSeconds(1)); }
        };
        // The first wait must observe the still-live child before termination can end it.
        control.TreeExited = false;
        control.BeforeTree = () => control.TreeExited = change == "ended";
        var request = Guid.NewGuid();
        var receipt = await End(Recorded(), request);
        Assert.Equal((change == "ended" ? "ended" : "unconfirmed", change == "ended" ? null : "still-running"),
            (receipt.Outcome, receipt.Reason));
        Assert.Equal((1, change is "ended" or "child" ? 1 : 0), (injector.Calls, control.Trees));
        Assert.Contains(GateAuditProjection.Load(Folder).Rows, r => r.Request == request.ToString() && r.Gate?.Phase == "terminal" && r.Outcome == receipt.Outcome);
    }
    // A grantless recovery keeps its held child's cleanup once the root has exited and left discovery, as a grant's does.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_grantless_recovery_cleans_up_a_held_child_after_its_root_leaves_discovery(bool childExits)
    {
        Own(); Hung();
        control.ProvesRootExit = true;
        control.BeforeWait = () => { source.Sessions.Clear(); source.Binding = _ => null; f.Processes.Exit(AgentKind.Copilot, 700); };
        control.TreeExited = false;
        control.BeforeTree = () => control.TreeExited = childExits;
        var receipt = await EndByRecord(Recorded());
        Assert.Equal(childExits ? ("ended", null) : ("unconfirmed", "still-running"), (receipt.Outcome, receipt.Reason));
        Assert.Equal((1, 1), (injector.Calls, control.Trees));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_unproven_root_disappearing_with_a_surviving_child_is_audited_unconfirmed_without_termination(bool duringTreeCheck)
    {
        Own(); Hung();
        control.TreeExited = false;
        control.ProvesRootExit = false;
        void Disappear()
        {
            source.Sessions.Clear();
            source.Binding = _ => null;
            f.Processes.Exit(AgentKind.Copilot, 700);
        }
        if (duringTreeCheck) { control.BeforeTree = Disappear; }
        else { control.BeforeWait = Disappear; }
        var receipt = await End(Recorded());
        Assert.Equal(("unconfirmed", "still-running", 1, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Terminations));
        Assert.Contains(GateAuditProjection.Load(Folder).Rows, r => r.Action == Ops.SessionStop
            && r.Gate?.Phase == "terminal" && r.Outcome == "unconfirmed");
        Assert.Equal(GrantCounterProblem.Live, counters.Reserve(grant.Id, 1, Guid.NewGuid(), grant.Subjects[0], new('c', 64), new(3, 3, 1)).Problem);
        Assert.Contains("1 live", new LaunchProvenance(ProvenancePath, _ => { }).ReserveFleet(Guid.NewGuid(), "next", null,
            new(60, 1), DateTimeOffset.UtcNow, _ => null));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, true)]
    public async Task Recovery_that_cannot_capture_or_audit_does_not_hold_capacity_without_dispatch(bool auditFailure, bool gone = false)
    {
        Own(); Hung();
        var handler = Recorded(auditFailure: auditFailure);
        control.GoneOnSecond = gone;
        control.TreeComplete = auditFailure;
        Assert.Equal("refused", (await End(handler)).Outcome);
        Assert.Equal((0, 0), (injector.Calls, control.Trees));
        new LaunchProvenance(ProvenancePath, _ => { }).Preparing(launch, id, "fleet");
        Assert.True(counters.Reconcile(grant.Id, _ => new(null), _ => new(GrantProcessStatus.Exited)).Accepted);
        Assert.Equal(0, counters.Read(grant.Id, 1).Usage!.Live);
    }
    [Fact]
    public async Task A_recovery_typing_queue_timeout_writes_no_intent_or_holds_and_is_safe_to_replay_after_restart()
    {
        Own(); Hung();
        var request = Guid.NewGuid();
        var handler = Recorded("grant");
        await deliveryGate.WaitToTypeAsync();
        try
        {
            var receipt = await End(handler, request).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(("refused", "policy"), (receipt.Outcome, receipt.Reason));
            var replay = await End(handler, request);
            Assert.Equal(("refused", "policy"), (replay.Outcome, replay.Reason));
            Assert.DoesNotContain(GateAuditProjection.Load(Folder).Rows, row => row.Request == request.ToString() && row.Gate?.Phase == "intent");
            Assert.Equal((0, 0, 0), (injector.Calls, control.Terminations, control.Trees));
            new LaunchProvenance(ProvenancePath, _ => { }).Preparing(launch, id, "fleet", agentOrigin: true);
            Assert.True(new GrantStore(Folder, key, new(Folder), grant.Scope).Transaction(state =>
            {
                Assert.Empty(state.Counters!.RecoveryTargets ?? []);
                Assert.DoesNotContain(state.Counters.Reservations, row => row.RecoveryPending);
                return (null, new(GrantStoreProblem.None));
            }, allowNew: false).Usable);
        }
        finally { deliveryGate.DoneTyping(); }
        var restartedStops = new StopService(deliveryGate, source, f.Processes, probe, injector, control,
            new() { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = TimeSpan.FromMilliseconds(10) });
        var restarted = Recorded("grant", stopper: restartedStops);
        Assert.Equal("ended", (await End(restarted, request)).Outcome);
        Assert.Equal("ended", (await End(restarted, request)).Outcome);
        Assert.Equal(1, injector.Calls);
    }
    [Theory, InlineData(false), InlineData(true)]
    public async Task Recovery_into_an_occupied_input_box_cancels_its_intent_and_only_its_own_hold_so_the_same_request_ends_after_restart(bool earlier)
    {
        Own(); Hung();
        var (request, store) = (Guid.NewGuid(), new GrantStore(Folder, key, new(Folder), grant.Scope));
        Assert.True(!earlier || store.Transaction(state => (GrantStore.Next(GrantCounters.HoldTree(state, Target, true, DateTimeOffset.UtcNow), grant.Id, "grant.update"), new(GrantStoreProblem.None)), allowNew: false).Usable);
        injector.Screen = [Injector.Empty[0], "\u276F person's draft", Injector.Empty[2], "@ files"];
        var receipt = await End(Recorded("grant"), request);
        Assert.Equal(("refused", "person-required", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Terminations));
        Assert.Equal(["intent", "cancelled"], GateAuditProjection.Load(Folder).Rows.Where(row => row.Request == request.ToString()).Select(row => row.Gate!.Phase == "intent" ? "intent" : row.Gate.ReasonCode));
        Assert.True(store.Transaction(state => { Assert.Equal(earlier, state.Counters!.RecoveryTargets?.Contains(Target) == true); return (null, new(GrantStoreProblem.None)); }, allowNew: false).Usable);
        if (earlier) { return; }
        new LaunchProvenance(ProvenancePath, _ => { }).Preparing(launch, id, "fleet", agentOrigin: true);
        injector.Screen = Injector.Empty;
        var restarted = Recorded("grant", stopper: new StopService(deliveryGate, source, f.Processes, probe, injector, control,
            new() { CopilotHome = f.CopilotHome, PlatformSupported = true, Grace = TimeSpan.FromMilliseconds(10) }));
        Assert.Equal(("ended", 1), ((await End(restarted, request)).Outcome, injector.Calls));
    }
    [Fact]
    public async Task A_recovery_provenance_save_failure_is_explicitly_audit_unavailable()
    {
        Own(); Hung();
        var handler = Recorded();
        File.Delete(ProvenancePath);
        Directory.CreateDirectory(ProvenancePath);
        var receipt = await End(handler);
        Assert.Equal(("unconfirmed", "audit-unavailable", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Trees));
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_release_contention_latches_the_handlers_grant_store(bool auditLock)
    {
        Own(); Hung();
        FileStream? held = null;
        var commits = 0;
        var handler = Recorded(committed: () =>
        {
            if (++commits == 2) { held = AgentAuditLog.Lock(auditLock ? Path.Combine(Folder, "audit") : Path.Combine(Folder, GrantStore.FileName)); }
        });
        FleetStopReceipt receipt;
        try { receipt = await End(handler); }
        finally { held?.Dispose(); }
        Assert.Equal(2, commits);
        Assert.Equal(("unconfirmed", "audit-unavailable"), (receipt.Outcome, receipt.Reason));
        control.Exited = false;
        Assert.Equal(("refused", "audit-unavailable"), ((receipt = await End(handler)).Outcome, receipt.Reason));
        Assert.Equal(1, injector.Calls);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [InlineData(false, 2)]
    public async Task Proven_tree_exit_never_releases_recovery_holds_with_an_unproven_injector(bool ownWorker, int exitWait = 1)
    {
        Own(); Hung();
        control.ExitOnTyping = exitWait == 1;
        var waits = 0;
        if (ownWorker) { injector.Failure = new InjectorWorkerException(new IOException("fixture"), Task.FromException(new IOException("unknown exit"))); }
        control.BeforeWait = () => { if (++waits != exitWait) { return; } control.Exited = true; if (!ownWorker) { deliveryGate.MarkWorkerUncertain(null); } };
        var receipt = await End(Recorded());
        Assert.Equal(("unconfirmed", "still-running", 1, exitWait - 1), (receipt.Outcome, receipt.Reason, injector.Calls, control.Trees));
        Assert.Throws<InvalidOperationException>(() => new LaunchProvenance(ProvenancePath, _ => { }).Preparing(launch, id, "fleet"));
        Assert.True(counters.Reconcile(grant.Id, _ => new(null), _ => new(GrantProcessStatus.Exited)).Accepted);
        Assert.Equal(1, counters.Read(grant.Id, 1).Usage!.Live);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Recovery_denied_after_its_durable_intent_is_unconfirmed_even_without_typing(bool question)
    {
        Own(); Hung();
        var held = false;
        var handler = Recorded(committed: () => held = true);
        source.LookedUp = () =>
        {
            if (!held) { return; }
            if (question) { stops.LaunchHeld = _ => "folder trust"; }
            else { source.Sessions[0] = source.Sessions[0] with { Attention = null }; }
        };
        var receipt = await End(handler);
        Assert.Equal(("unconfirmed", "still-running", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Trees));
        Assert.Throws<InvalidOperationException>(() => new LaunchProvenance(ProvenancePath, _ => { }).Preparing(launch, id, "fleet"));
        Assert.True(counters.Reconcile(grant.Id, _ => new(null), _ => new(GrantProcessStatus.Exited)).Accepted);
        Assert.Equal(1, counters.Read(grant.Id, 1).Usage!.Live);
    }
    [Theory]
    [InlineData(AttentionKind.Error, true)]
    [InlineData(AttentionKind.NotResponding, true)]
    [InlineData(AttentionKind.NotResponding, false)]
    public async Task Granted_recovery_asks_first_then_ends_only_the_agent_started_tree_when_needed(AttentionKind kind, bool ignoresExit)
    {
        Own(); Hung(kind);
        control.ExitOnTyping = !ignoresExit;
        var handler = Provenance((_, process) => process is { Id: 700 });
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await End(handler, request)).Outcome);
        Assert.Equal("ended", (await End(handler, request)).Outcome);
        Assert.Equal((1, ignoresExit ? 1 : 0, ignoresExit ? 1 : 0), (injector.Calls, control.Terminations, control.Trees));
        Assert.Equal(new GrantUsage(1, 1, 0), counters.Read(grant.Id, 1).Usage);
        Assert.Contains(GateAuditProjection.Load(Folder).Rows, row => row.Gate?.Phase == "terminal" && row.Outcome == "ended");
    }
    [Theory]
    [InlineData("person", "scope")]
    [InlineData("unreadable", "scope")]
    [InlineData("healthy", "person-required")]
    [InlineData("question", "person-required")]
    [InlineData("trust", "person-required")]
    public async Task Recovery_never_unlocks_missing_authority_healthy_work_or_questions(string state, string reason)
    {
        Own(); Hung();
        var handler = Provenance((_, _) => state == "unreadable" ? throw new InvalidOperationException("unavailable") : state != "person");
        if (state == "healthy") { source.Sessions[0] = source.Sessions[0] with { Attention = null }; }
        if (state == "question") { Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"), Copilot.ToolStart("q9", "ask_user", new { message = "Which?" }, 5)); }
        if (state == "trust") { stops.LaunchHeld = _ => "folder trust"; }
        var receipt = await End(handler);
        Assert.Equal(("refused", reason, 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Trees));
    }

    // Phase 1 (#6381, Chief S52 Dec 12): a not-responding or errored fleet worker is recovered on its launch record alone, no grant.
    [Theory]
    [InlineData(AttentionKind.NotResponding, "ended")]
    [InlineData(AttentionKind.Error, "ended")]
    [InlineData(AttentionKind.NotResponding, "person")]
    public async Task A_hung_or_errored_worker_is_recovered_on_its_launch_record_without_a_grant(AttentionKind kind, string expect)
    {
        Own(); Hung(kind);
        control.ExitOnTyping = false;
        var receipt = await EndByRecord(Provenance((_, process) => expect != "person" && process is { Id: 700 }));
        // One with no launch record (owner, Dec 15) is ended as a forced end: terminated, nothing typed, no recovery hold.
        Assert.Equal(expect == "person" ? ("ended", null, 0, 0) : ("ended", null, 1, injector.Calls), (receipt.Outcome, receipt.Reason, control.Trees, injector.Calls));
    }
    // #9141 review: a discovery hold does not stop the record recovery of a known hung or errored worker either.
    [Theory]
    [InlineData(AttentionKind.NotResponding)]
    [InlineData(AttentionKind.Error)]
    public async Task A_discovery_hold_does_not_stop_a_record_recovery_of_a_known_hung_or_errored_worker(AttentionKind kind)
    {
        Own(); Hung(kind);
        control.ExitOnTyping = false;
        source.Held = new("an unrecognised claude process (pid 1)", [AgentKind.Claude, AgentKind.Copilot]);
        var receipt = await EndByRecord(Provenance((_, process) => process is { Id: 700 }));
        Assert.Equal(("ended", null, 1), (receipt.Outcome, receipt.Reason, control.Trees));
    }
    // #9141 review: only the record's provenance (byRecord) passes a discovery hold; agentEnd alone, a direct end, stays held.
    [Fact]
    public async Task A_discovery_hold_still_holds_a_direct_agent_end_that_is_not_by_the_record()
    {
        Own();
        source.Held = new("an unrecognised claude process (pid 1)", [AgentKind.Claude, AgentKind.Copilot]);
        var result = await stops.StopAuditedAsync(new() { Id = id, Request = Guid.NewGuid().ToString() }, null, personConfirmation: false, agentEnd: true);
        Assert.Equal((StopOutcome.Confirm, "person-required"), (result.Outcome, result.Reason));
        Assert.Equal((0, 0, 0), (control.Trees, control.Terminations, injector.Calls));
    }
    [Theory]
    [InlineData("recovered")]
    [InlineData("provenance")]
    [InlineData("revoked")]
    [InlineData("pid")]
    [InlineData("trust")]
    [InlineData("background")]
    [InlineData("tree-check")]
    public async Task Recovery_rechecks_safety_after_the_graceful_wait_and_after_opening_the_tree(string change)
    {
        Own(); Hung();
        var proven = true;
        control.ExitOnTyping = false;
        var handler = Provenance((_, _) => proven);
        void Change()
        {
            if (change == "recovered") { source.Sessions[0] = source.Sessions[0] with { Attention = null }; }
            if (change == "provenance") { proven = false; }
            if (change is "revoked" or "tree-check") { Assert.True(store.Revoke(grant.Id, 1).Usable); }
            if (change == "pid") { source.Binding = _ => new(700, started.AddSeconds(1)); }
            if (change == "trust") { stops.LaunchHeld = _ => "folder trust"; }
            if (change == "background") { source.Sessions[0] = source.Sessions[0] with { BackgroundUnaged = new Background { Shells = 1 } }; }
        }
        if (change == "tree-check") { control.BeforeTree = Change; } else { control.BeforeWait = Change; }
        var receipt = await End(handler);
        Assert.Equal(("unconfirmed", "still-running"), (receipt.Outcome, receipt.Reason));
        Assert.Equal((1, 0), (injector.Calls, control.Terminations));
    }
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Unproven_tree_exit_or_tree_failure_is_audited_unconfirmed_and_keeps_capacity(bool failure, bool unbound)
    {
        if (unbound)
        {
            grant = grant with { Id = Guid.NewGuid(), StopTargets = [Target] };
            Assert.True(store.Issue(grant).Usable);
            Assert.True(counters.Reserve(grant.Id, 1, launch, grant.Subjects[0], new('b', 64)).Accepted);
            if (failure) { Assert.True(counters.Abandon(launch, false).Accepted); }
        }
        else { Own(); }
        Hung();
        control.ExitOnTyping = false;
        control.TreeExited = false;
        control.TerminationFailure = failure ? "fixture tree failure" : null;
        var handler = Recorded();
        var receipt = await End(handler);
        Assert.Equal(("unconfirmed", "still-running", 1), (receipt.Outcome, receipt.Reason, control.Trees));
        Assert.Equal(new GrantUsage(1, 1, 1), counters.Read(grant.Id, 1).Usage);
        Assert.Contains(GateAuditProjection.Load(Folder).Rows, row => row.Gate?.Phase == "terminal" && row.Outcome == "unconfirmed");
        var followed = new LaunchProvenance(ProvenancePath, _ => { });
        followed.Bound(launch, id, new(700, started));
        Assert.Throws<InvalidOperationException>(() => followed.Preparing(launch, id, "fleet"));
        var restarted = new GrantCounters(new(Folder, key, new(Folder), grant.Scope));
        Assert.True(restarted.Reconcile(grant.Id, _ => new(Target), _ => new(GrantProcessStatus.Exited)).Accepted);
        Assert.Equal(1, restarted.Read(grant.Id, 1).Usage!.Live);
        Assert.Equal(GrantCounterProblem.Live, restarted.Reserve(grant.Id, 1, Guid.NewGuid(), grant.Subjects[0], new('c', 64), new(3, 3, 1)).Problem);
        Assert.Contains("1 live", new LaunchProvenance(ProvenancePath, _ => { }).ReserveFleet(Guid.NewGuid(), "next", null,
            new(60, 1), DateTimeOffset.UtcNow, _ => null));
    }
    [Theory]
    [InlineData(true, "ended")]
    [InlineData(false, "refused")]
    public async Task Proven_tree_exit_overrides_a_termination_diagnostic_only_when_the_whole_tree_was_bound(bool complete, string outcome)
    {
        Own(); Hung();
        control.ExitOnTyping = false;
        control.TreeComplete = complete;
        control.BeforeTree = () => control.Exited = true;
        control.TerminationFailure = "a member exited before its terminate call";
        Assert.Equal(outcome, (await End(Provenance((_, _) => true))).Outcome);
        Assert.Equal(new GrantUsage(1, 1, complete ? 0 : 1), counters.Read(grant.Id, 1).Usage);
    }
    // #4745: a forgeable (same-user-writable) field never decides an end; with no record check (owner, Dec 15) neither role blocks it.
    [Theory]
    [InlineData("one-shot")]   // a forged worker role
    [InlineData("lead")]
    public async Task A_forged_session_role_in_the_launch_record_decides_nothing(string forged)
    {
        var file = Path.Combine(f.Root, "forged-provenance.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<Guid, object>
        { [Guid.NewGuid()] = new { session = id, process = new { id = 700, startedAt = started }, sessionRole = forged } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var record = new LaunchProvenance(file, _ => { });
        Assert.Equal(forged, record.SessionRoleOf(id, new(700, started)));   // the forgery is read as written
        var receipt = await EndByRecord(Provenance(record.IsFleetWorker));
        Assert.Equal(("ended", null, 1), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Fact]
    public async Task An_agent_cannot_end_its_own_session_by_the_record_path()
    {
        source.Sessions.Add(source.Sessions[0] with { Id = caller.Session });
        var receipt = await EndByRecord(Provenance((_, _) => true), caller.Session);
        Assert.Equal(("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Theory]
    [InlineData("derived")]
    [InlineData("unknown")]
    public async Task A_derived_or_unknown_node_is_refused_by_the_record_path(string kind)
    {
        var node = kind == "derived" ? id.Replace("-", "")[..16] : Guid.NewGuid().ToString();
        var receipt = await EndByRecord(Provenance((_, _) => true), node);
        Assert.Equal(("refused", kind == "derived" ? "bad-argument" : "target-not-found", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Fact]
    public async Task A_record_ended_session_is_ended_over_unpushed_work_which_only_the_hosts_idle_end_checks()
    {
        var receipt = await EndByRecord(Provenance((_, _) => true, pending: true));
        Assert.Equal(("ended", null, 1), (receipt.Outcome, receipt.Reason, injector.Calls));
        // The host's idle end still names the check behind its "policy" veto (Chief, Dec 15).
        var observed = FleetPublisherTests.NewSession(1) with { Id = id, Cwd = f.Root };
        Assert.Equal(("policy: stash", null), (FleetStopCommands.IdleEndVeto(Folder, observed, _ => "stash"), FleetStopCommands.IdleEndVeto(Folder, observed, _ => null)));
        // git decides by default: a folder it cannot read is pending; one it says is in no repository is not (Chief ruling, Dec 15).
        var folder = Path.Combine(f.Root, "work");
        Assert.True(UnpushedWork.Pending(folder));
        Directory.CreateDirectory(folder);
        Assert.False(UnpushedWork.Pending(folder));
    }
    sealed class Worker(Func<string, SessionProcess?, bool> fleetWorker) : ISessionLauncher
    {
        public Func<string, string?> Role { get; init; } = _ => null;
        public Func<string, string?> SessionRole { get; init; } = _ => null;
        public string? LaunchRole(string session) => Role(session);
        public string? SessionRoleOf(string session, SessionProcess? process) => process is { Id: 100 } ? SessionRole(session) : null;
        public bool Available => false;
        public bool IsFleetWorker(string session, SessionProcess? process) => fleetWorker(session, process);
        public bool HoldRecoveryTree(string session, SessionProcess? process, bool pending) => fleetWorker(session, process);
        public Task<LaunchOptions> OptionsAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<LaunchResult> LaunchAsync(LaunchRequest request, string peer, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
    sealed class Chan : IProtocolChannel
    {
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => true;
        public Task Closed => Task.Delay(Timeout.Infinite);
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
    sealed class Probe : IAgentHaBridgeProbe
    {
        public bool Running;
        public string? Active() => Running ? "fixture legacy bridge active" : null;
    }
    sealed class Source : ISessionSource
    {
        public List<Session> Sessions = [];
        public Func<string, SessionProcess?> Binding = _ => null;
        public Func<Task>? BeforeEnding;
        public Action? BeforeGet;
        readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> ending = new();
        public DiscoveryHeld? Held { get; set; }
        public SessionProcess? ProcessOf(string id) => Binding(id);
        public Action? BeforeForget;
        public Task<bool> ForgetGoneAsync(string id, SessionProcess? gone, Func<Action, bool> commit)
        {
            BeforeForget?.Invoke();
            if (Binding(id) != gone) { return Task.FromResult(false); }
            return Task.FromResult(commit(() => Sessions.RemoveAll(s => s.Id == id)));
        }
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => Sessions;
        public SessionList List(string? cursor = null) => new(Snapshot(), 0);
        public Action? LookedUp;
        public Session? GetForStop(string id) { LookedUp?.Invoke(); return Sessions.Find(s => s.Id == id); }
        public Session? Get(string id)
        {
            BeforeGet?.Invoke();
            return GetForStop(id) is { } s && ending.ContainsKey(id) ? s with { Status = SessionStatus.Ending } : GetForStop(id);
        }
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public async Task SetEndingAsync(string id, bool value)
        {
            if (value && BeforeEnding is not null) { await BeforeEnding(); }
            if (value) { ending.TryAdd(id, 0); } else { ending.TryRemove(id, out _); }
        }
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    sealed class Control : IProcessControl
    {
        public bool Exited, GoneOnSecond, ExitOnTyping = true, ExitOnTermination = true;
        // Processes still running whatever Exited says: the one shared flag stands for the first target's exit only.
        public HashSet<int> Running = [];
        public int Terminations, Trees, Opens, Captures;
        public bool TreeExited = true, TreeComplete = true, ProvesRootExit = true;
        public Action? Before, BeforeWait, BeforeTree;
        public Func<int, Task>? BeforeExit;
        public string? TerminationFailure;
        public HeldOpen Open(int pid, DateTimeOffset at)
        {
            Opens++; Before?.Invoke();
            if (GoneOnSecond && Opens == 2) { Exited = true; return HeldOpen.Exited(); }
            return HeldOpen.Of(new Held(this, pid));
        }
        sealed class Held(Control owner, int pid) : IHeldProcess
        {
            public int Id => pid;
            public bool RootExited => owner.ProvesRootExit && owner.Exited;
            public async Task<bool> WaitForExitAsync(TimeSpan timeout)
            {
                owner.BeforeWait?.Invoke();
                if (owner.BeforeExit is not null) { await owner.BeforeExit(pid); }
                return owner.Exited && (owner.Trees == 0 && owner.Captures == 0 || owner.TreeExited);
            }
            public ProcessTreeTermination CaptureTree() { owner.Captures++; return new(owner.TreeComplete, null); }
            public ProcessTreeTermination TerminateTree(Func<bool> authorized)
            {
                owner.BeforeTree?.Invoke();
                if (!authorized()) { return new(false, "fixture authorization refused"); }
                owner.Trees++;
                return new(owner.TreeComplete, Terminate());
            }
            public string? Terminate()
            {
                owner.Terminations++;
                if (owner.TerminationFailure is null && owner.ExitOnTermination) { owner.Exited = true; }
                return owner.TerminationFailure;
            }
            public void Dispose() { }
        }
    }
    sealed class Injector(Control control) : IConsoleInjector
    {
        public static readonly string[] Empty = [new('\u2500', 80), "\u276F ", new('\u2500', 80), "/ commands"];
        public string[] Screen = Empty;
        public Task<ConsoleScreen> ReadScreenAsync(int pid, CancellationToken cancellationToken = default) => Task.FromResult(new ConsoleScreen(Screen, null));
        public int Calls;
        public Exception? Failure;
        public Func<Task>? BeforeSlot;
        public async Task<InjectionResult> InjectAsync(int pid, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            if (BeforeSlot is not null) { await BeforeSlot(); }
            if (plan.Proceed?.Invoke() is { } stop) { return new(InjectionStatus.NothingTyped, stop); }
            Calls++; control.Exited = control.ExitOnTyping;
            if (Failure is not null) { throw Failure; }
            return new(InjectionStatus.Typed, "fixture");
        }
    }
}
