using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using Xunit;

public sealed class FleetStopTests : IDisposable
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
        pid => new(control.Exited ? GrantProcessStatus.Exited : GrantProcessStatus.Live, new(pid, started)));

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
        store = new(Folder, key, new(Folder), scope);
        grant = new(1, Guid.NewGuid(), "123", new("123", Device, "AQ", started, new('a', 64)), new(Device, "default"),
            [new("123", Device, caller.Session, caller.Id, new(100, started))], ["launch", "stop"], scope,
            new(3, 3, 2), started, 1, started.AddHours(8), StopTargets: []);
        Assert.True(store.Issue(grant).Usable);
        counters = new(store);
    }
    public void Dispose() { key.Dispose(); peerSign.Dispose(); f.Dispose(); }
    void Settings(string label = "repo", bool excluded = false) => File.WriteAllText(Path.Combine(Folder, HostSettings.FileName),
        JsonSerializer.Serialize(new { agents = new { enabled = true, inbound = new { exclude = new { workspaces = excluded ? new[] { label } : [] } } },
            launch = new { workspaces = new[] { new { label, path = f.Root, isolate = true } } } }));
    void Own()
    {
        Assert.True(counters.Reserve(grant.Id, 1, launch, grant.Subjects[0], new('b', 64)).Accepted);
        Assert.True(counters.Commit(launch, Target, "ask").Accepted);
    }
    Task<FleetStopReceipt> End(FleetStopCommands? handler = null, Guid? request = null, string? session = null) =>
        (handler ?? Open()).HandleAsync(caller, JsonSerializer.SerializeToElement(
            new FleetStopInput(1, request ?? Guid.NewGuid(), grant.Id, session ?? id), ProtocolJson.Options));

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

    // G10 PR2: the sending host. DORMANT: off unless the host turns it on, and then reachable only for a remote target.
    sealed class EndLink(string self, IReadOnlyList<PresenceEntry> presence, Func<JsonElement, Task<JsonElement>> serve) : IFleetLaunchLink
    {
        public int Calls;
        public string Self => self;
        public string Account => "123";
        public IReadOnlyList<PresenceEntry> Presence => presence;
        public Task<JsonElement> RequestAsync(string peerId, string account, string op, JsonElement request, CancellationToken ct)
        { Calls++; Assert.Equal(FleetRemoteEnd.Op, op); return serve(request).WaitAsync(ct); }
    }

    (FleetRemoteEndSender Sender, EndLink Link, GrantSubject Subject) OpenSender(bool on = true, bool present = true,
        Func<JsonElement, Task<JsonElement>>? serve = null, LiteGate? mode = null, bool audited = false, Action? whileSigning = null, string? auditRoot = null)
    {
        var subject = new GrantSubject("123", Peer, caller.Session, caller.Id, new(caller.RootPid, caller.RootStartUtc));
        grant = grant with { Id = Guid.NewGuid(), Subjects = [subject], StopTargets = [Target] };
        Assert.True(store.Issue(grant).Usable);
        var receiver = Receiver();
        var q = peerSign.ExportParameters(false).Q;
        var link = new EndLink(Peer, present ? [new(Device, "Target", "host", DateTimeOffset.UtcNow)] : [], serve
            ?? (async data => JsonSerializer.SerializeToElement(await receiver.ReceiveAsync(PeerChannel(), data), ProtocolJson.Options)));
        return (new FleetRemoteEndSender(link, credentials, mode ?? new LiteGate(on), () => { whileSigning?.Invoke(); return (new EcdsaEnvelopeSigner(peerSign), [4, .. q.X!, .. q.Y!]); },
            audit: audited ? new AgentAuditLog(auditRoot ?? Folder) : null), link, subject);
    }
    FleetStopInput SenderInput() => new(1, Guid.NewGuid(), grant.Id, id, Device);

    [Fact]
    public async Task A_sender_host_seals_an_end_the_receiving_host_verifies_and_stops_once()
    {
        var s = OpenSender();
        var receipt = await s.Sender.SendAsync(caller, SenderInput(), CancellationToken.None);
        Assert.Equal(("ended", 1, 1), (receipt.Outcome, injector.Calls, s.Link.Calls));
    }

    [Fact]
    public async Task A_sender_that_is_off_refuses_before_anything_is_sent_or_stopped()
    {
        var keys = 0;
        var s = OpenSender(on: false, whileSigning: () => keys++);
        var receipt = await s.Sender.SendAsync(caller, SenderInput(), CancellationToken.None);
        Assert.Equal(("refused", "kill-switch", 0, 0, 0), (receipt.Outcome, receipt.Reason, s.Link.Calls, injector.Calls, keys));   // no key is made either
    }

    [Fact]
    public async Task A_lite_kill_that_lands_while_the_key_is_made_signs_and_sends_nothing()
    {
        var mode = new LiteGate(true);
        var s = OpenSender(mode: mode, whileSigning: () => mode.TurnOff("kill"));
        var receipt = await s.Sender.SendAsync(caller, SenderInput(), CancellationToken.None);
        Assert.Equal(("refused", "kill-switch", 0, 0), (receipt.Outcome, receipt.Reason, s.Link.Calls, injector.Calls));
    }

    [Fact]
    public async Task A_kill_while_waiting_for_the_reply_is_unconfirmed_never_a_resend()
    {
        var mode = new LiteGate(true);
        var s = OpenSender(mode: mode, serve: _ => { mode.TurnOff("kill"); return new TaskCompletionSource<JsonElement>().Task; });   // no reply ever
        var receipt = await s.Sender.SendAsync(caller, SenderInput(), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(("unconfirmed", 1), (receipt.Outcome, s.Link.Calls));
    }

    [Fact]
    public async Task A_refused_remote_end_is_audited_on_the_source_host()
    {
        var s = OpenSender(on: false, audited: true);
        var input = SenderInput();
        Assert.Equal("kill-switch", (await s.Sender.SendAsync(caller, input, CancellationToken.None)).Reason);
        Assert.Contains(Directory.GetFiles(Path.Combine(Folder, AgentAuditLog.FolderName), "*.jsonl").SelectMany(File.ReadAllLines),
            line => line.Contains("\"session.stop\"") && line.Contains("\"refused\"") && line.Contains("kill-switch"));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("own-host")]
    [InlineData("revoked")]
    public async Task An_offline_or_own_host_target_or_stale_credential_sends_nothing(string case_)
    {
        var s = OpenSender(present: case_ != "absent");
        if (case_ == "revoked") { credentials.Revoke(caller.Session, "test"); }
        var input = case_ == "own-host" ? SenderInput() with { Target = Peer } : SenderInput();
        var receipt = await s.Sender.SendAsync(caller, input, CancellationToken.None);
        Assert.Equal(("refused", case_ == "absent" ? "target-offline" : "policy", 0, 0), (receipt.Outcome, receipt.Reason, s.Link.Calls, injector.Calls));
    }

    [Fact]
    public async Task A_peer_that_is_not_a_trusted_own_host_is_peer_not_trusted_and_a_lost_reply_is_unconfirmed_never_resent()
    {
        var untrusted = OpenSender(serve: _ => Task.FromException<JsonElement>(new LitePeerNotTrustedException("not the same account")));
        var refused = await untrusted.Sender.SendAsync(caller, SenderInput(), CancellationToken.None);
        Assert.Equal(("refused", "peer-not-trusted", 1), (refused.Outcome, refused.Reason, untrusted.Link.Calls));
        var offline = OpenSender(serve: _ => Task.FromException<JsonElement>(new LitePeerOfflineException("gone")));
        Assert.Equal("target-offline", (await offline.Sender.SendAsync(caller, SenderInput(), CancellationToken.None)).Reason);
        var lost = OpenSender(serve: _ => Task.FromException<JsonElement>(new IOException("channel dropped")));
        var unconfirmed = await lost.Sender.SendAsync(caller, SenderInput(), CancellationToken.None);
        Assert.Equal(("unconfirmed", 1), (unconfirmed.Outcome, lost.Link.Calls));
        var other = OpenSender(serve: _ => Task.FromResult(JsonSerializer.SerializeToElement(
            new FleetStopReceipt(Guid.NewGuid(), grant.Id, 0, "ended", null), ProtocolJson.Options)));   // a receipt for another request
        Assert.Equal("unconfirmed", (await other.Sender.SendAsync(caller, SenderInput(), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task A_refusal_the_source_host_cannot_audit_is_audit_unavailable()
    {
        var blocked = Path.Combine(Folder, "blocked");
        File.WriteAllText(blocked, "a file where the audit folder's parent should be");
        var s = OpenSender(on: false, audited: true, auditRoot: blocked);
        Assert.Equal("audit-unavailable", (await s.Sender.SendAsync(caller, SenderInput(), CancellationToken.None)).Reason);
    }

    // G6b3 (#4027): the relay stop row carries generation, payloadDigest and caps like the local one.
    [Fact]
    public async Task The_remote_stop_row_carries_generation_payload_digest_and_caps_like_the_local_one()
    {
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await Open().HandleRemoteAsync(GrantRemote(), EndData(request))).Outcome);
        var rows = GateAuditProjection.Load(Folder).Rows.Where(r => r.Action == Ops.SessionStop && r.Request == request.ToString()).ToArray();
        Assert.Equal(["intent", "terminal"], rows.Select(r => r.Gate!.Phase).ToArray());
        Assert.All(rows, r => Assert.Equal((grant.Generation, Digest(request, grant.Id, id, Device), grant.Caps),
            (r.Gate!.Generation, r.Gate.PayloadDigest, r.Gate.Caps)));
    }

    [Fact]
    public async Task The_local_pipe_sends_only_a_remote_target_to_the_sender_and_only_when_the_sender_exists()
    {
        var q = peerSign.ExportParameters(false).Q;
        var link = new EndLink(Device, [new(Peer, "Target", "host", DateTimeOffset.UtcNow)], data =>
        {
            var sent = data.GetProperty("end").Deserialize<FleetStopInput>(ProtocolJson.Options)!;
            return Task.FromResult(JsonSerializer.SerializeToElement(new FleetStopReceipt(sent.Request, sent.Grant, 0, "refused", "grant-revoked"), ProtocolJson.Options));
        });
        var sender = new FleetRemoteEndSender(link, credentials, new LiteGate(true), () => (new EcdsaEnvelopeSigner(peerSign), [4, .. q.X!, .. q.Y!]));
        var channel = new Chan();
        credentials.Accept(channel, caller);
        JsonElement Call(string target) => JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), grant.Id, id, target), ProtocolJson.Options);
        async Task<FleetStopReceipt> Run(FleetRemoteEndSender? remote, string target) => Assert.IsType<FleetStopReceipt>(await LocalApi.Handler(sessions, null!,
            new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")), credentials: credentials, fleetStop: Open(), remoteEnd: remote)(channel, FleetStopCommands.Op, Call(target)));
        Own();
        Assert.False(sender.IsRemote("agent_bridge_" + Device[..16]));   // this host by node id is not remote either
        Assert.Equal("ended", (await Run(sender, Device)).Outcome);   // this host: the local gate, nothing sent
        Assert.Equal(0, link.Calls);
        Assert.Equal("scope", (await Run(null, Peer)).Reason);        // no sender: a remote target is refused by the local gate
        Assert.Equal(0, link.Calls);
        Assert.Equal("grant-revoked", (await Run(sender, Peer)).Reason);   // a sender: the remote target goes to it, once
        Assert.Equal(1, link.Calls);
    }

    [Fact]
    public async Task A_remote_end_without_a_grant_is_refused_even_when_the_launch_record_would_let_a_local_agent_end_it()
    {
        // The same provenance that lets the local agent end this session by record (see An_agent_ends_a_session_the_launch_record_shows...).
        var handler = Provenance((_, process) => process is { Id: 700 });
        var receipt = await handler.HandleRemoteAsync(GrantRemote(), JsonSerializer.SerializeToElement(
            new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, id, Device), ProtocolJson.Options));
        Assert.Equal(("refused", "scope", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, pendingReads));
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
        var first = await End(request: request);
        Assert.Equal(("ended", null), (first.Outcome, first.Reason));
        Assert.Equal("ended", (await End(request: request)).Outcome);
        Assert.Equal(1, injector.Calls);
        Assert.Equal(1, control.Terminations);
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
    public async Task A_legacy_bridge_or_unproven_worker_during_grace_prevents_agent_termination(bool legacyBridge)
    {
        Own();
        control.ExitOnTyping = false;
        control.BeforeWait = () =>
        {
            if (legacyBridge) { probe.Running = true; }
            else { deliveryGate.MarkWorkerUncertain(null); }
        };
        Assert.Equal("unconfirmed", (await End()).Outcome);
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
        var run = End();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            switch (change)
            {
                case "revoke": Assert.True(store.Revoke(grant.Id, 1).Usable); break;
                case "prompt": stops.LaunchHeld = _ => "startup question"; break;
                case "question": Fixture.Append(Path.Combine(f.CopilotHome, "session-state", id, "events.jsonl"), Copilot.ToolStart("q9", "ask_user", new { message = "Which?" }, 5)); break;
                case "working": source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working }; break;
                case "held": source.Held = new("unknown", [AgentKind.Copilot]); break;
                case "pid": source.Binding = _ => new(700, started.AddSeconds(1)); break;
                case "policy": File.WriteAllText(Path.Combine(Folder, HostSettings.FileName), """{"agents":{"enabled":false}}"""); break;
                case "workspace": Settings("other"); break;
            }
        }
        finally { release.SetResult(); }
        var result = await run;
        Assert.Equal("refused", result.Outcome);
        if (change == "revoke") { Assert.Equal("grant-revoked", result.Reason); }
        Assert.Equal(0, injector.Calls);
        Assert.Equal(0, control.Terminations);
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
    [InlineData("script")]
    [InlineData("none")]
    [InlineData("person")]
    public async Task Fleet_end_from_a_script_a_caller_without_a_credential_or_a_person_client_is_refused_at_the_pipe(string who)
    {
        Own();
        var channel = new Chan();
        if (who == "script") { credentials.Accept(channel, credentials.MintScript("dispatcher").Credential); }
        var handle = LocalApi.Handler(sessions, null!, new FixedCallerGuard(new Caller(who == "person" ? CallerKind.App : CallerKind.Agent, "fixture")),
            credentials: credentials, fleetStop: Open());
        if (who == "person") { credentials.Accept(channel, caller); }
        var body = JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), grant.Id, id), ProtocolJson.Options);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handle(channel, FleetStopCommands.Op, body));
        Assert.Equal(0, injector.Calls);
    }
    Func<string, object?, Task<JsonElement>> Pipe(AgentCredential? who = null)
    {
        var channel = new Chan();
        credentials.Accept(channel, who ?? caller);
        var handle = LocalApi.Handler(sessions, null!, new FixedCallerGuard(new Caller(CallerKind.Agent, "fixture")),
            credentials: credentials, fleetStop: Open());
        return async (op, data) => op is Ops.Hello or AgentProtocol.Hello ? JsonSerializer.SerializeToElement(new { })
            : JsonSerializer.SerializeToElement(await handle(channel, op, JsonSerializer.SerializeToElement(data, ProtocolJson.Options)), ProtocolJson.Options);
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
        var receipt = await End(request: request);
        Assert.Equal(("unconfirmed", "duplicate-id", 0, 0), (receipt.Outcome, receipt.Reason, injector.Calls, control.Terminations));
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
        grant = grant with { Id = Guid.NewGuid(), ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(4) };
        Assert.True(store.Issue(grant).Usable);
        Own();
        var request = Guid.NewGuid();
        Assert.Equal("ended", (await End(request: request)).Outcome);
        var calls = injector.Calls;
        await Task.Delay(TimeSpan.FromSeconds(5));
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
    // #2741: an agent ends a session an agent started, by the host's own launch record (no grant), never by guess.
    int pendingReads;
    FleetStopCommands Provenance(Func<string, SessionProcess?, bool> fleetWorker, bool pending = false) => new(Folder, key, () => "123", Device, credentials,
        new(source, new(Device, "fixture", "windows", "1"), stops: stops, launcher: new Worker(fleetWorker)), source, stops, unpushed: _ => { pendingReads++; return pending; });
    Task<FleetStopReceipt> EndByRecord(FleetStopCommands handler, string? session = null) => handler.HandleAsync(caller,
        JsonSerializer.SerializeToElement(new FleetStopInput(1, Guid.NewGuid(), Guid.Empty, session ?? id), ProtocolJson.Options));
    [Fact]
    public async Task An_agent_ends_a_session_the_launch_record_shows_an_agent_started()
    {
        var receipt = await EndByRecord(Provenance((_, process) => process is { Id: 700 }));
        Assert.Equal(("ended", null), (receipt.Outcome, receipt.Reason));
        Assert.Equal(1, injector.Calls);
        Assert.Equal(1, pendingReads); // one git result per request, not one for prepare and another at dispatch
    }
    [Fact]
    public async Task A_session_a_person_started_or_with_no_launch_record_is_refused_without_typing()
    {
        Assert.Equal("scope", (await EndByRecord(Provenance((_, _) => false))).Reason);
        Assert.Equal("scope", (await EndByRecord(Provenance((_, _) => throw new InvalidOperationException("refused: launch provenance is unavailable")))).Reason);
        Assert.Equal(0, injector.Calls);
    }
    // #4745: A forgeable (same-user-writable) field can only BLOCK, never UNLOCK.
    [Theory]
    [InlineData("one-shot")]   // a forged worker role
    [InlineData("lead")]
    public async Task A_forged_session_role_in_the_launch_record_never_unlocks_an_end_the_record_refuses(string forged)
    {
        var file = Path.Combine(f.Root, "forged-provenance.json");
        File.WriteAllText(file, JsonSerializer.Serialize(new Dictionary<Guid, object>
        { [Guid.NewGuid()] = new { session = id, process = new { id = 700, startedAt = started }, sessionRole = forged } }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        var record = new LaunchProvenance(file, _ => { });
        Assert.Equal(forged, record.SessionRoleOf(id, new(700, started)));   // the forgery is read as written
        var receipt = await EndByRecord(Provenance(record.IsFleetWorker));
        Assert.Equal(("refused", "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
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
        Assert.Equal(("refused", kind == "derived" ? "bad-argument" : "scope", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
    }
    [Fact]
    public async Task A_record_ended_session_with_unpushed_or_unreadable_work_is_refused_and_git_decides_by_default()
    {
        var receipt = await EndByRecord(Provenance((_, _) => true, pending: true));
        Assert.Equal(("refused", "policy", 0), (receipt.Outcome, receipt.Reason, injector.Calls));
        var folder = Path.Combine(f.Root, "work");
        Directory.CreateDirectory(folder);
        Assert.True(UnpushedWork.Pending(folder));
    }
    sealed class Worker(Func<string, SessionProcess?, bool> fleetWorker) : ISessionLauncher
    {
        public bool Available => false;
        public bool IsFleetWorker(string session, SessionProcess? process) => fleetWorker(session, process);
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
        bool ending;
        public DiscoveryHeld? Held { get; set; }
        public SessionProcess? ProcessOf(string id) => Binding(id);
        public long Revision => 0;
        public event EventHandler<SessionChange>? Changed { add { } remove { } }
        public IReadOnlyList<Session> Snapshot() => Sessions;
        public SessionList List(string? cursor = null) => new(Snapshot(), 0);
        public Session? GetForStop(string id) => Sessions.Find(s => s.Id == id);
        public Session? Get(string id)
        {
            BeforeGet?.Invoke();
            return GetForStop(id) is { } s && ending ? s with { Status = SessionStatus.Ending } : GetForStop(id);
        }
        public SessionSubscription Subscribe() => throw new NotSupportedException();
        public async Task SetEndingAsync(string id, bool value) { if (value && BeforeEnding is not null) { await BeforeEnding(); } ending = value; }
        public Task RefreshAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
    sealed class Control : IProcessControl
    {
        public bool Exited, GoneOnSecond, ExitOnTyping = true, ExitOnTermination = true;
        public int Terminations, Opens;
        public Action? Before, BeforeWait;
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
            public Task<bool> WaitForExitAsync(TimeSpan timeout)
            { owner.BeforeWait?.Invoke(); return Task.FromResult(owner.Exited); }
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
        public int Calls;
        public Func<Task>? BeforeSlot;
        public async Task<InjectionResult> InjectAsync(int pid, KeyPlan plan, CancellationToken cancellationToken = default)
        {
            if (BeforeSlot is not null) { await BeforeSlot(); }
            if (plan.Proceed?.Invoke() is { } stop) { return new(InjectionStatus.NothingTyped, stop); }
            Calls++; control.Exited = control.ExitOnTyping; return new(InjectionStatus.Typed, "fixture");
        }
    }
}
