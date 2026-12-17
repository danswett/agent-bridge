using System.Diagnostics;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed partial class FleetFindTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abfind-" + Guid.NewGuid().ToString("N")[..8]);
    static readonly DateTimeOffset Started = new(2026, 11, 7, 12, 0, 0, TimeSpan.Zero);
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    const string Node = "agent_bridge_1234567890abcdef";
    const string Uuid = "12345678-90ab-cdef-1111-111111111111";
    readonly AgentCredentials store;
    readonly List<string> audited = [];
    readonly Xunit.Abstractions.ITestOutputHelper output;

    public FleetFindTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        this.output = output;
        Directory.CreateDirectory(root);
        store = new AgentCredentials(root, "machine1");
    }

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    sealed class Mutable : IScopedFleetRoster
    {
        public FleetMachine[] Machines = [];
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FleetMachine>>(Machines);
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(new FleetRosterSnapshot("account-a", Machines));
    }

    sealed class Roster(params FleetMachine[] machines) : IScopedFleetRoster
    {
        public string Scope { get; init; } = "account-a";
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<FleetMachine>>(machines);
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(new FleetRosterSnapshot(Scope, machines));
    }

    sealed class RegistryRoster(SessionRegistry registry, string account) : IScopedFleetRoster
    {
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;
        public Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) => Task.FromResult(new FleetRosterSnapshot(account,
            RelayFleetRoster.Parse(registry.Read(account).Select(r => Body(new
            {
                machine = r.Machine, online = r.Fresh, record = JsonSerializer.Deserialize<JsonElement>(r.Json),
            }))).Select(m => m with { Verified = true }).ToList()));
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

    Chan Hello(string scope)
    {
        var chan = new Chan();
        var token = store.Mint("sess-1", "launch-1", 100, Started, scope);
        store.Accept(chan, store.Check(token, new ProcessAncestry([new PeerProcess(100, Started, "agent.exe")], true)).Accepted!);
        return chan;
    }

    FleetList Op(params FleetMachine[] machines) => new(store, new Roster(machines), audit: new AgentAuditLog(root))
    { AuditFleetList = audited.Add, LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = _ => { } };

    static FleetMachine M(string id, bool online, string? name, bool truncated = false, bool verified = false) =>
        new(id, online, name is null ? [] : [new FleetSession(Node, name, "working", Started, "s-" + id)], truncated, verified, HasRegistryRecord: true);

    static JsonElement Body(object o) => JsonSerializer.SerializeToElement(o);

    static async Task AttachAsync(RelayFleetRoster reader, RelayClient client)
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void Changed() { if (client.RegistrySnapshot is not null) { ready.TrySetResult(); } }
        client.RegistryChanged += Changed;
        try { client.StartRegistryStream(); Changed(); await ready.Task.WaitAsync(TimeSpan.FromSeconds(10)); reader.Attach(client); }
        finally { client.RegistryChanged -= Changed; }
    }

    async Task<JsonElement> Find(FleetList op, object data) =>
        JsonSerializer.SerializeToElement(await op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(data)), Web);

    sealed class FrameRoster(RelayFleetRoster reader, JsonElement frame, string account = "account-a") : IScopedFleetRoster
    {
        public Action? Reading;
        public Func<Task>? BeforeRead;
        public Func<Func<object>, object>? Completion;
        public Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => Task.FromResult(reader.Read([frame]));
        public async Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct)
        {
            if (BeforeRead is not null) { await BeforeRead(); }
            Reading?.Invoke();
            return new FleetRosterSnapshot(account, reader.Read([frame])) { Completion = Completion };
        }
    }

    sealed class LiteLink : ILiteLink
    {
        public string Self => "self";
        public string Account { get; set; } = "account-a";
        IReadOnlyList<PresenceEntry> presence = [new("a", "host-a", "host", Started)];
        public Action? ReadingPresence;
        public IReadOnlyList<PresenceEntry> Presence { get { ReadingPresence?.Invoke(); return presence; } set => presence = value; }
        public object Connection = new();
        public Action? CheckingConnection;
        public LiteFleetConnection Capture(FrameRoster frames)
        {
            var account = Account;
            var captured = Connection;
            return new(account, Presence.ToArray(), frames.ReadScopedAsync, () => { CheckingConnection?.Invoke(); return Account == account && ReferenceEquals(captured, Connection); });
        }
        public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct) => throw new NotSupportedException();
    }

    static LiteFleetRoster LiteRoster(FrameRoster frames, LiteKill mode, LiteLink link, Func<string?>? identityAccount = null, object? accountGate = null) =>
        new(() => link.Capture(frames), mode, identityAccount ?? (() => "account-a"), accountGate ?? new());

    static JsonElement LiteFrame() => Body(new { machine = "a", online = true,
        record = new { sessions = new[] { new { node = Node, name = "SG Quality", state = "idle", since = Started } } } });

    sealed class AfterReadRoster(IScopedFleetRoster inner, Action after) : IScopedFleetRoster
    {
        public async Task<IReadOnlyList<FleetMachine>> ReadAsync(CancellationToken ct) => (await ReadScopedAsync(ct)).Machines;
        public async Task<FleetRosterSnapshot> ReadScopedAsync(CancellationToken ct) { var result = await inner.ReadScopedAsync(ct); after(); return result; }
    }

    [Theory]
    [InlineData(Node)]
    [InlineData("1234567890abcdef")]
    [InlineData(Uuid)]
    public async Task Session_matching_uses_the_live_id_after_a_rename_never_the_reused_name(string id)
    {
        var renamed = new FleetSession(Node, "Renamed", "idle", Started, SessionId: Uuid);
        var successor = renamed with { Node = "agent_bridge_fedcba0987654321", Name = "Old name", SessionId = null };
        Assert.True(FleetSessionMatch.Matches(renamed, id));
        Assert.False(FleetSessionMatch.Matches(successor, id));
        Assert.False(FleetSessionMatch.Matches(successor, "Old name"));
        Assert.False(FleetSessionMatch.Matches(successor, "Old"));
        Assert.False(FleetSessionMatch.Matches(renamed with { State = "ended" }, id));
        Assert.False(FleetSessionMatch.Matches(renamed with { Evidence = SessionEvidence.Read(Body(new { stale = true })) }, id));
    }

    // Battery B10 (#7704): one log line per answer; the same lookup answered the same way again says nothing.
    [Fact]
    public async Task A_repeated_identical_lookup_logs_once_and_a_changed_answer_logs_again()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var lines = new List<string>();
        var session = new FleetSession(Node, "Session", "idle", Started, SessionId: Uuid);
        var machine = M("a", true, null, verified: true) with { Sessions = [session] };
        var roster = new Mutable { Machines = [machine] };
        var op = new FleetList(store, roster, audit: new AgentAuditLog(root)) { AuditFleetList = audited.Add, LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = lines.Add };
        for (var i = 0; i < 3; i++) { await Find(op, new { sessionId = Uuid }); }
        Assert.Equal(["fleet.find outcome=found"], lines);
        roster.Machines = [machine with { Sessions = [] }];
        await Find(op, new { sessionId = Uuid });
        await Find(op, new { sessionId = Uuid });
        Assert.Equal(["fleet.find outcome=found", "fleet.find outcome=notFound"], lines);
    }

    [Theory]
    [InlineData(Node)]
    [InlineData("1234567890abcdef")]
    [InlineData(Uuid)]
    public async Task Lookup_reaches_a_renamed_session_by_id_and_refuses_its_missing_or_stale_id(string id)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var renamed = new FleetSession(Node, "Renamed", "idle", Started, SessionId: Uuid);
        var successor = renamed with { Node = "agent_bridge_fedcba0987654321", Name = "Old name", SessionId = null };
        var machine = M("a", true, null, verified: true) with { Sessions = [renamed, successor] };
        var result = await Find(Op(machine), new { sessionId = id });
        Assert.Equal(Node, result.GetProperty("session").GetProperty("node").GetString());
        Assert.Equal("notFound", (await Find(Op(machine with { Sessions = [successor] }), new { sessionId = id })).GetProperty("result").GetString());
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(machine with
        { Sessions = [renamed with { Evidence = SessionEvidence.Read(Body(new { stale = true })) }, successor] }), new { sessionId = id }));
        Assert.Equal("refused: targetUnreachable", refusal.Message);
    }

    [Theory]
    [InlineData("Old name")]
    [InlineData("Old")]
    [InlineData("12345678-90ab-cdef-2222-222222222222")]
    [InlineData("\n\u202e1234567890123456789012345678901234567890123456789012345678901\uD83D\uDE80xxxxxxxxxxxxxxxxxxxx")]
    public async Task Lookup_never_resolves_a_name_fragment_or_unpublished_uuid(string id)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var machine = M("a", true, null, verified: true) with { Sessions = [new(Node, "Old name", "idle", Started, SessionId: Uuid)] };
        if (FleetSessionMatch.IsId(id)) { Assert.Equal("notFound", (await Find(Op(machine), new { sessionId = id })).GetProperty("result").GetString()); }
        else
        {
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(machine), new { sessionId = id }));
            Assert.Contains("refused:", refusal.Message);
            Assert.Contains(JsonSerializer.Serialize(id.Length > 64 ? id[..63] + "..." : id), refusal.Message);
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(machine), new { sessionId = Node, name = "Old name" }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(machine), new { sessionId = Node, machineName = "a" }));
    }

    [Fact]
    public async Task A_machine_pin_never_resolves_a_display_name_that_looks_like_a_device_id()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var device = new string('a', 32);
        var renamed = M(device, true, "SG Quality", verified: true) with { Name = "Renamed" };
        var successor = M(new string('b', 32), true, "SG Quality", verified: true) with { Name = device };
        Assert.Equal(device, (await Find(Op(renamed, successor), new { sessionId = Node, machine = device })).GetProperty("session").GetProperty("machine").GetString());
        Assert.Equal("refused: coverageUnknown", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(successor), new { sessionId = Node, machine = device }))).Message);
    }

    [Theory, InlineData(Node), InlineData("1234567890abcdef"), InlineData(Uuid)]
    public async Task Native_cli_reaches_the_renamed_session_id_not_the_successor_reusing_its_name(string id)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var live = M("a", true, null) with { MessagingTrust = LiteFleetRoster.Trust,
            Sessions = [new(Node, "Renamed", "errored", Started, SessionId: Uuid),
                new("agent_bridge_fedcba0987654321", "Old name", "idle", Started)] };
        using var output = new StringWriter();
        using var error = new StringWriter();
        var op = Op(live);
        Assert.Equal(0, await SessionsFindCommands.ExecuteAsync(["sessions", "find", "--session-id", id, "--json"],
            output, error, "fixture-token", async (verb, data) => verb == FleetList.FindOp ? await Find(op, data!) : Body(new { })));
        Assert.Equal(Node, JsonSerializer.Deserialize<JsonElement>(output.ToString()).GetProperty("matches")[0].GetProperty("node").GetString());
    }

    [Fact]
    public async Task Normalized_display_names_are_refused_before_a_roster_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var live = M("a", true, "Copilot: SG  Engineering Lead Status", verified: true) with { Name = "VM-A" };
        var successor = M("b", true, "SG Engineering Lead Successor", verified: true);
        var ended = M("c", true, "SG Engineering Lead", verified: true) with
        { Sessions = [new("n-c", "SG Engineering Lead", "ended", Started), new("n-d", "SG Engineering Lead", "dead", Started)] };
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(live, successor, ended), new { name = "SG Engineering Lead" }));
        Assert.Contains("refused:", refusal.Message);
        Assert.Empty(audited);
    }

    [Theory]
    [InlineData("Build Status Status", "Build Status")]
    [InlineData("Copilot: Copilot: Build", "Copilot: Build")]
    public async Task Native_find_rejects_display_name_queries_without_normalizing_them(string exact, string shorter)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var live = M("a", true, null) with { MessagingTrust = LiteFleetRoster.Trust,
            Sessions = [new(Node, exact, "idle", Started), new("agent_bridge_fedcba0987654321", shorter, "idle", Started)] };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(live), new { name = exact }));
    }

    [Theory]
    [InlineData("idle", false, "found")]
    [InlineData("waiting", false, "found")]
    [InlineData("working", false, "found")]
    [InlineData("agents", false, "found")]
    [InlineData("shell", false, "found")]
    [InlineData("ended", false, "notFound")]
    [InlineData("dead", false, "notFound")]
    [InlineData("idle", true, "targetUnreachable")]
    public async Task Only_active_nonstale_rows_qualify(string state, bool stale, string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var row = new FleetSession(Node, "SG Lead", state, Started, Evidence: SessionEvidence.Read(Body(new { stale })));
        if (expected == "targetUnreachable")
        { Assert.Equal("refused: targetUnreachable", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Op(M("a", true, null, verified: true) with { Sessions = [row] }), new { sessionId = Node }))).Message); return; }
        var result = await Find(Op(M("a", true, null, verified: true) with { Sessions = [row] }), new { sessionId = Node });
        Assert.Equal(expected, result.GetProperty("result").GetString());
        if (expected == "notFound") { return; }
        var ended = row with { State = "ended" };
        if (expected == "found")
        { Assert.Equal("found", (await Find(Op(M("a", true, null, verified: true) with { Sessions = [ended, row] }), new { sessionId = Node })).GetProperty("result").GetString()); }
        if (state == "waiting")
        { Assert.Equal("ambiguous", (await Find(Op(M("a", true, null, verified: true) with { Sessions = [row, row with { State = "idle" }] }), new { sessionId = Node })).GetProperty("result").GetString()); }
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("503")]
    [InlineData("since")]
    [InlineData("lastSeen")]
    public async Task Registry_errors_preserve_the_read_stage_instead_of_becoming_notFound(string failure)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var frames = new FrameRoster(new RelayFleetRoster(), Body(new { machine = "a", online = true,
            record = new { sessions = new[] { new { name = "SG Lead" } } } }));
        if (failure == "503") { frames.BeforeRead = () => throw new HttpRequestException("HTTP 503 unavailable"); }
        if (failure is "since" or "lastSeen")
        { frames = new FrameRoster(new RelayFleetRoster(), Body(new { machine = "a", online = true,
            lastSeen = failure == "lastSeen" ? "invalid" : Started.ToString("O"),
            record = new { sessions = new[] { new { node = Node, name = "SG Lead", state = "idle", since = failure == "since" ? "invalid" : Started.ToString("O") } } } })); }
        var op = new FleetList(store, frames, audit: new AgentAuditLog(root)) { LookupRetryDelay = (_, _) => Task.CompletedTask };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { sessionId = Node }));
        if (failure == "503") { Assert.Equal("refused: lookupUnavailable", error.Message); }
        else
        {
            Assert.Contains("fleet.find registry-get:", error.Message);
            Assert.Contains(failure is "since" or "lastSeen" ? "format" : "key", error.Message, StringComparison.OrdinalIgnoreCase);
        }
        Assert.DoesNotContain("notFound", error.Message);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Switching_identity_after_trust_projection_but_before_the_fleet_result_refuses_find_and_list(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        string? identityAccount = "account-a";
        var gate = new object();
        var inner = LiteRoster(new FrameRoster(new RelayFleetRoster(), LiteFrame()), new LiteKill(root), new LiteLink(), () => identityAccount, gate);
        var own = new AfterReadRoster(inner, () => { lock (gate) { identityAccount = "account-b"; } });
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own);
        var pending = find ? op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(new { sessionId = Node }))
            : op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { }));
        Assert.Contains("refused: notSameAccount", (await Assert.ThrowsAsync<InvalidOperationException>(() => pending)).Message);
        Assert.Equal("account-b", identityAccount);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task A_same_account_connection_switch_after_the_final_lease_sample_reads_again_from_the_new_connection(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var checks = 0;
        var reads = 0;
        var gate = new object();
        var link = new LiteLink();
        string? IdentityAccount()
        {
            if (++checks == 4) { Assert.True(Monitor.IsEntered(gate)); link.Connection = new(); }
            return "account-a";
        }
        var own = LiteRoster(new FrameRoster(new RelayFleetRoster(), LiteFrame()) { Reading = () => reads++ }, new LiteKill(root), link, IdentityAccount, gate);
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own);
        var result = JsonSerializer.SerializeToElement(await (find ? op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(new { sessionId = Node }))
            : op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { }))), Web);
        if (find) { Assert.Equal("found", result.GetProperty("result").GetString()); }
        Assert.Equal(2, reads);
        Assert.True(checks > 4);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_identity_switch_on_the_final_lease_check_refuses_find_and_list(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        string? identityAccount = "account-a";
        var checks = 0;
        var gate = new object();
        var link = new LiteLink { CheckingConnection = () => { if (++checks == 3) { Assert.True(Monitor.IsEntered(gate)); identityAccount = "account-b"; } } };
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame()) { BeforeRead = () => { Assert.False(Monitor.IsEntered(gate)); return Task.CompletedTask; } };
        var own = LiteRoster(frames, new LiteKill(root), link, () => identityAccount, gate);
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own);
        var pending = find ? op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(new { sessionId = Node }))
            : op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { }));
        Assert.Contains("refused: notSameAccount", (await Assert.ThrowsAsync<InvalidOperationException>(() => pending)).Message);
        Assert.Equal(3, checks);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Switching_host_identity_before_the_old_relay_detaches_refuses_find_and_list(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        string? identityAccount = "account-a";
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame()) { BeforeRead = async () => { entered.SetResult(); await release.Task; } };
        var own = LiteRoster(frames, new LiteKill(root), new LiteLink(), () => identityAccount);
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own);
        var pending = find ? op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(new { sessionId = Node }))
            : op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { }));
        try { await entered.Task.WaitAsync(TimeSpan.FromSeconds(5)); identityAccount = "account-b"; }
        finally { release.TrySetResult(); }
        Assert.Contains("refused: notSameAccount", (await Assert.ThrowsAsync<InvalidOperationException>(() => pending)).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_connection_switch_on_the_presence_read_cannot_mix_accounts_in_find_or_list(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink();
        link.ReadingPresence = () => { link.Account = "account-b"; link.Presence = [new("a", "host-b", "host", Started)]; };
        var own = LiteRoster(new FrameRoster(new RelayFleetRoster(), LiteFrame()), new LiteKill(root), link);
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own);
        var pending = find ? op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(new { sessionId = Node }))
            : op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { }));
        Assert.Contains("refused: notSameAccount", (await Assert.ThrowsAsync<InvalidOperationException>(() => pending)).Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replacing_the_same_account_connection_during_every_registry_read_refuses_find_and_list_after_one_retry(bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink();
        var reads = 0;
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame()) { Reading = () => { reads++; link.Connection = new(); } };
        var own = LiteRoster(frames, new LiteKill(root), link);
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own);
        var pending = find ? op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(new { sessionId = Node }))
            : op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { }));
        Assert.Contains("refused: notConnected", (await Assert.ThrowsAsync<InvalidOperationException>(() => pending)).Message);
        Assert.Equal(2, reads);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Own_account_find_and_list_bypass_missing_or_unreadable_roster_pins_without_claiming_verification(bool unreadable, bool find)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var pin = Path.Combine(root, "roster-pin.json");
        if (unreadable) { File.WriteAllText(pin, "{broken"); }
        var trust = new FleetTrust(new HostRosterReader(pin, HostRoster.Now), root, () => "account-a");
        var signed = new FrameRoster(new RelayFleetRoster(trust.Membership), LiteFrame());
        if (unreadable) { Assert.Throws<InvalidOperationException>(() => trust.Membership()); }
        var own = LiteRoster(new FrameRoster(new RelayFleetRoster(), LiteFrame()), new LiteKill(root), new LiteLink());
        var op = new FleetList(store, signed, audit: new AgentAuditLog(root), messagingRoster: own);
        if (find)
        {
            var found = await Find(op, new { sessionId = Node });
            Assert.Equal("found", found.GetProperty("result").GetString());
            Assert.Equal("own-account", found.GetProperty("session").GetProperty("trust").GetString());
        }
        else
        {
            var list = JsonSerializer.SerializeToElement(await op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { include = "content" })), Web);
            Assert.Equal("own-account", Assert.Single(list.GetProperty("sessions").EnumerateArray()).GetProperty("trust").GetString());
        }
        Assert.False(Assert.Single((await own.ReadScopedAsync(default)).Machines).Verified);
        Assert.Null(trust.VerifiedRoster());
        Assert.Equal(unreadable, File.Exists(pin));
    }

    [Fact]
    public async Task Own_account_lookup_does_not_use_signed_roster_membership_to_hide_a_present_host()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var world = new World();
        world.Genesis("P");
        var verified = new AgentBridge.Roster.RosterVerifier(world.AccountId, world.GenerationId, () => world.Now);
        world.Feed(verified, "G");
        var signed = new FrameRoster(new RelayFleetRoster(() => verified), LiteFrame());
        Assert.Empty(await signed.ReadAsync(default));
        var own = LiteRoster(new FrameRoster(new RelayFleetRoster(), LiteFrame()), new LiteKill(root), new LiteLink());
        var result = await Find(new FleetList(store, signed, audit: new AgentAuditLog(root), messagingRoster: own), new { sessionId = Node });
        Assert.Equal("found", result.GetProperty("result").GetString());
        Assert.Equal("own-account", result.GetProperty("session").GetProperty("trust").GetString());
        Assert.Empty(await signed.ReadAsync(default));
    }

    [Theory]
    [InlineData("off")]
    [InlineData("kill")]
    [InlineData("during-read")]
    public async Task Off_or_killed_own_account_find_and_list_refuse_with_off(string state)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var mode = new LiteKill(root);
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame());
        if (state == "kill") { mode.Kill(); }
        else if (state == "off") { Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.remote", "off"], root, TextWriter.Null, TextWriter.Null)); }
        else { frames.Reading = () => mode.Kill(); }
        var own = LiteRoster(frames, mode, new LiteLink());
        var op = new FleetList(store, new Roster(M("a", true, "SG Quality", verified: true)), audit: new AgentAuditLog(root), messagingRoster: own);
        Assert.Contains("refused: off:", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { sessionId = Node }))).Message);
        Assert.Contains("refused: off:", (await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { })))).Message);
    }

    [Theory]
    [InlineData("other-account")]
    [InlineData("signed-out")]
    [InlineData("changed-account")]
    [InlineData("absent-host")]
    [InlineData("non-host")]
    public async Task Own_account_routing_rejects_other_accounts_and_never_finds_an_absent_or_non_host_peer(string state)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var link = new LiteLink();
        var frames = new FrameRoster(new RelayFleetRoster(), LiteFrame(), state == "other-account" ? "account-b" : "account-a");
        if (state == "signed-out") { link.Account = ""; }
        if (state == "changed-account") { frames.Reading = () => link.Account = "account-b"; }
        if (state == "absent-host") { link.Presence = []; }
        if (state == "non-host") { link.Presence = [new("a", "host-a", "phone", Started)]; }
        var own = LiteRoster(frames, new LiteKill(root), link);
        var op = new FleetList(store, new Roster(), audit: new AgentAuditLog(root), messagingRoster: own)
        { LookupRetryDelay = (_, _) => Task.CompletedTask };
        if (state is "absent-host" or "non-host")
        {
            var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { sessionId = Node }));
            Assert.Equal("refused: targetUnreachable", refusal.Message);
            Assert.Null(Assert.Single((await own.ReadScopedAsync(default)).Machines).MessagingTrust);
        }
        else
        {
            Assert.Contains("refused: notSameAccount:", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { sessionId = Node }))).Message);
            Assert.Contains("refused: notSameAccount:", (await Assert.ThrowsAsync<InvalidOperationException>(() => op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { })))).Message);
        }
    }

    [Fact]
    public async Task Host_wiring_without_a_pin_or_switch_never_returns_a_routing_node()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var pin = Path.Combine(root, "roster-pin.json");
        var trust = new FleetTrust(new HostRosterReader(pin, HostRoster.Now), root, () => "account-a");
        var reader = new RelayFleetRoster(trust.VerifiedRoster);
        var machines = reader.Read([Body(new
        {
            machine = "a", online = true,
            record = new { sessions = new[] { new { node = Node, name = "SG Quality", state = "idle", since = Started } } },
        })]);
        var result = await Find(Op(machines.ToArray()), new { sessionId = Node });
        Assert.Equal("unverified", result.GetProperty("result").GetString());
        Assert.False(result.TryGetProperty("session", out _));
        Assert.DoesNotContain("\"node\"", result.GetRawText());
        Assert.Null(trust.VerifiedRoster());
        Assert.False(File.Exists(pin));
        Assert.False(Directory.Exists(Path.Combine(root, "host-sign")));
    }

    [Fact]
    public async Task A_unique_verified_live_id_is_found_without_a_machine_pin_and_returns_its_model()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var session = JsonSerializer.Deserialize<FleetSession>("""
            {"id":"s-a","node":"agent_bridge_1234567890abcdef","name":"SG Quality","state":"working",
             "since":"2026-11-07T12:00:00Z","model":"gpt-6.1-sol"}
            """, Web)!;
        var op = Op(M("a", true, null, verified: true) with { Sessions = [session] });
        var result = await Find(op, new { sessionId = Node, model = "caller-spoof" });
        Assert.Equal("found", result.GetProperty("result").GetString());
        var found = result.GetProperty("session");
        Assert.Equal(Node, found.GetProperty("node").GetString());
        Assert.Equal("gpt-6.1-sol", found.GetProperty("model").GetString());
        Assert.DoesNotContain("SG Quality", result.GetRawText());
        Assert.DoesNotContain("caller-spoof", result.GetRawText());
    }

    [Fact]
    public async Task A_protocol_shaped_session_returns_its_full_uuid_without_changing_id_or_node()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        const string uuid = "12345678-1234-5678-9abc-def012345678";
        const string hex = "1234567812345678";
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with { Id = uuid }] };
        var registry = new SessionRegistry(TimeProvider.System);
        Assert.True(await new FleetPublisher(source, "fixture", _ => "SG Quality").PublishAsync((record, _) =>
        {
            var row = Assert.Single(record.GetProperty("sessions").EnumerateArray());
            Assert.Equal(hex, row.GetProperty("id").GetString());
            Assert.Equal("agent_bridge_" + hex, row.GetProperty("node").GetString());
            Assert.Equal(uuid, row.GetProperty("sessionId").GetString());
            Assert.Null(registry.Put("account-a", "fixture", record));
            return Task.CompletedTask;
        }, relaySupportsSessionId: true));
        var result = await Find(new FleetList(store, new RegistryRoster(registry, "account-a"), audit: new AgentAuditLog(root)),
            new { sessionId = uuid });
        Assert.Equal("found", result.GetProperty("result").GetString());
        var found = result.GetProperty("session");
        Assert.Equal(hex, found.GetProperty("id").GetString());
        Assert.Equal("agent_bridge_" + hex, found.GetProperty("node").GetString());
        Assert.Equal(uuid, found.GetProperty("sessionId").GetString());
        Assert.DoesNotContain("caller-spoof", result.GetRawText());
    }

    // An older relay refuses the whole record for any member off its allow-list, so the host sends
    // sessionId only to a connection whose relay advertised it, and never carries that over.
    [Fact]
    public async Task Session_ids_go_only_to_a_connection_whose_relay_advertised_them_and_a_reconnect_without_it_drops_them()
    {
        const string uuid = "12345678-1234-5678-9abc-def012345678";
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with { Id = uuid }] };
        var publication = new FleetPublication(source, "fixture", share: true);
        var registry = new SessionRegistry(TimeProvider.System);
        var sent = new List<JsonElement>();
        foreach (var advertised in new[] { false, true, false })
        {
            var disconnected = new TaskCompletionSource();
            await publication.RunAsync((record, _) =>
            {
                sent.Add(record);
                Assert.Null(registry.Put("account-a", "fixture", record));
                disconnected.TrySetResult();
                return Task.CompletedTask;
            }, disconnected.Task, relaySupportsSessionId: advertised).WaitAsync(TimeSpan.FromSeconds(10));
        }
        var rows = sent.Select(r => Assert.Single(r.GetProperty("sessions").EnumerateArray())).ToList();
        Assert.Equal(new[] { false, true, false }, rows.Select(r => r.TryGetProperty("sessionId", out _)));
        Assert.Equal(uuid, rows[1].GetProperty("sessionId").GetString());
        // Without the capability the record is exactly what a publisher without sessionId sends,
        // and the relay still takes it.
        Assert.DoesNotContain("sessionId", sent[2].GetRawText());
        Assert.Null(RosterFields.Check(sent[2], "fixture", out _, out _, out _));
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(false, "builder", false)]
    [InlineData(true, "builder", true)]
    [InlineData(true, "reviewer", true)]
    [InlineData(true, "lead", true)]
    [InlineData(true, "helper", true)]
    [InlineData(true, "boss", false)]
    public async Task Display_metadata_crosses_the_native_registry_wire_without_weakening_content_or_live_row_gates(bool advertised, string role, bool shown)
    {
        await using var relay = await TestRelay.StartAsync();
        await using var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "publisher", "host");
        Assert.Contains(DisplayRoles.RelayCapability, host.Relay.Capabilities);
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1)] };
        var publication = new FleetPublication(source, host.Id, share: true, name: _ => "Build api-fix",
            displayRole: (_, _) => role);
        var disconnected = new TaskCompletionSource();
        await publication.RunAsync(async (record, ct) =>
        {
            await host.Relay.RegistryPutAsync(record, ct);
            disconnected.SetResult();
        }, disconnected.Task, relaySupportsDisplayRole: advertised).WaitAsync(TimeSpan.FromSeconds(10));
        var machine = Assert.Single(RelayFleetRoster.Parse(await host.Relay.RegistryGetAsync()));
        Assert.Equal(shown ? role : null, Assert.Single(machine.Sessions).DisplayRole);
        if (!OperatingSystem.IsWindows()) { return; }
        var op = Op(machine);
        foreach (var content in new[] { false, true })
        {
            var reply = JsonSerializer.SerializeToElement(await op.HandleAsync(Hello(AgentProtocol.ScopeRead),
                Body(new { include = content ? "content" : null, page = new { } })), Web);
            var row = Assert.Single(reply.GetProperty("sessions").EnumerateArray());
            Assert.Equal(content, row.TryGetProperty("name", out _));
            Assert.Equal(shown, row.TryGetProperty("displayRole", out _));
            Assert.False(row.TryGetProperty("sessionRole", out _));
        }
        var offline = JsonSerializer.SerializeToElement(await Op(machine with { Online = false }).HandleAsync(
            Hello(AgentProtocol.ScopeRead), Body(new { include = "content" })), Web);
        Assert.False(offline.GetProperty("sessions")[0].TryGetProperty("displayRole", out _));
    }

    [Theory]
    [InlineData("\"boss\"")]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("{}")]
    public void Invalid_display_role_wire_values_are_refused_not_trimmed(string raw)
    {
        var record = JsonDocument.Parse($$"""{"v":1,"machine":"fixture","epoch":"0123456789abcdef","seq":1,"at":"2026-12-01T00:00:00Z","truncated":false,"sessions":[{"id":"0123456789abcdef","node":"agent_bridge_0123456789abcdef","state":"idle","since":"2026-12-01T00:00:00Z","displayRole":{{raw}}}]}""").RootElement;
        Assert.Equal("bad-record", RosterFields.Check(record, "fixture", out _, out _, out _));
    }

    // #4745: as sessionId, sessionRole goes only to a relay that advertised it, and the relay takes only the known words.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_session_role_goes_only_to_a_relay_that_advertised_it_and_the_relay_takes_only_known_words(bool advertised)
    {
        var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(1) with { Id = Uuid }] };
        var publication = new FleetPublication(source, "fixture", share: true, sessionRole: (id, _) => id == Uuid ? SessionRoles.OneShot : null);
        JsonElement sent = default;
        var disconnected = new TaskCompletionSource();
        await publication.RunAsync((record, _) => { sent = record; disconnected.TrySetResult(); return Task.CompletedTask; },
            disconnected.Task, relaySupportsSessionRole: advertised).WaitAsync(TimeSpan.FromSeconds(10));
        var row = Assert.Single(sent.GetProperty("sessions").EnumerateArray());
        Assert.Equal(advertised, row.TryGetProperty("sessionRole", out var role));
        Assert.Equal(advertised ? "one-shot" : null, advertised ? role.GetString() : null);
        Assert.Null(RosterFields.Check(sent, "fixture", out _, out _, out _));
        if (!advertised) { return; }
        var forged = JsonDocument.Parse(sent.GetRawText().Replace("\"one-shot\"", "\"boss\"")).RootElement;
        Assert.NotNull(RosterFields.Check(forged, "fixture", out _, out _, out _));
    }

    [Theory]
    [InlineData(true, false, true, "one-shot", "one-shot", "verified")]
    [InlineData(false, true, true, "lead", "lead", "untrusted")]            // this account's own, still unverified
    [InlineData(false, false, true, "one-shot", "one-shot", "untrusted")]
    [InlineData(true, false, false, "one-shot", null, null)]                // offline: a cached row says no role
    [InlineData(true, false, true, "boss", null, null)]
    public async Task A_session_role_is_read_from_a_live_row_and_marked_untrusted_unless_verified(bool verified, bool own, bool online, string sent, string? shown, string? trust)
    {
        if (!OperatingSystem.IsWindows()) { return; }   // fleet.list and fleet.find refuse elsewhere
        var machine = Assert.Single(RelayFleetRoster.Parse([Body(new { machine = "a", online,
            record = new { sessions = new[] { new { node = Node, state = "idle", since = Started, sessionRole = sent } } } })]));
        var op = Op(machine with { Verified = verified, MessagingTrust = own ? LiteFleetRoster.Trust : null });
        var listed = JsonSerializer.SerializeToElement(await op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { })), Web);
        Assert.Equal((shown, trust), Role(Assert.Single(listed.GetProperty("sessions").EnumerateArray())));
        if (online && (verified || own)) { Assert.Equal((shown, trust), Role((await Find(op, new { sessionId = Node })).GetProperty("session"))); }
        static (string?, string?) Role(JsonElement row) => (Text(row, "sessionRole"), Text(row, "sessionRoleTrust"));
        static string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;
    }

    [Theory]
    [InlineData("""{"t":"ready","device":"d","account":"1","login":"x"}""", false)]
    [InlineData("""{"t":"ready","capabilities":["rosterSessionId"]}""", true)]
    [InlineData("""{"t":"ready","capabilities":["futureThing","rosterSessionId",7,null]}""", true)]
    [InlineData("""{"t":"ready","capabilities":["futureThing","rostersessionid","rosterSessionId2"]}""", false)]
    [InlineData("""{"t":"ready","capabilities":"rosterSessionId"}""", false)]
    [InlineData("""{"t":"ready","capabilities":{"rosterSessionId":true}}""", false)]
    public void Only_an_exact_advertised_capability_enables_session_ids_and_unknown_or_malformed_ones_are_ignored(string ready, bool expected) =>
        Assert.Equal(expected, RelayClient.ReadCapabilities(JsonDocument.Parse(ready).RootElement).Contains(FleetSessionId.RelayCapability));

    [Fact]
    [Trait("Category", "Network")]
    public async Task The_relay_advertises_session_id_support_in_ready()
    {
        await using var relay = await TestRelay.StartAsync();
        var host = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "host", "host");
        Assert.Contains(FleetSessionId.RelayCapability, host.Relay.Capabilities);
        Assert.Contains(SessionRoles.RelayCapability, host.Relay.Capabilities);
    }

    [Theory]
    [InlineData("87654321-1234-5678-9abc-def012345678")]
    [InlineData("12345678-1234-5678-9ABC-DEF012345678")]
    [InlineData("12345678123456789abcdef012345678")]
    [InlineData(" 12345678-1234-5678-9abc-def012345678 ")]
    [InlineData(null)]
    public async Task An_unbound_or_noncanonical_session_uuid_is_omitted_from_found(string? uuid)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var frame = Body(new
        {
            machine = "fixture", online = true,
            record = new { sessions = new[] { new
            {
                id = "1234567812345678", node = "agent_bridge_1234567812345678", sessionId = uuid,
                name = "SG Quality", state = "idle", since = Started,
            } } },
        });
        var machine = Assert.Single(RelayFleetRoster.Parse([frame])) with { Verified = true };
        var result = await Find(Op(machine), new { sessionId = "agent_bridge_1234567812345678" });
        Assert.Equal("found", result.GetProperty("result").GetString());
        Assert.False(result.GetProperty("session").TryGetProperty("sessionId", out _));
    }

    [Fact]
    public void The_relay_refuses_noncanonical_session_ids_instead_of_carrying_arbitrary_identity_text()
    {
        foreach (var uuid in new[] { "SG Quality", "12345678123456789abcdef012345678", "12345678-1234-5678-9ABC-DEF012345678" })
        {
            var record = Body(new
            {
                v = 1, machine = "fixture", epoch = "1234567812345678", seq = 1, at = Started, truncated = false,
                sessions = new[] { new
                {
                    id = "1234567812345678", node = "agent_bridge_1234567812345678", sessionId = uuid,
                    state = "idle", since = Started,
                } },
            });
            Assert.Equal("bad-record", RosterFields.Check(record, "fixture", out _, out _, out _));
        }
    }

    [Fact]
    public void The_roster_preserves_a_supplied_model_instead_of_guessing_one()
    {
        var frame = Body(new
        {
            machine = "a", online = true,
            record = new { sessions = new[] { new { id = "s-a", node = "n-a", state = "working", since = Started, model = "gpt-6.1-sol" } } }
        });
        var session = Assert.Single(Assert.Single(RelayFleetRoster.Parse([frame])).Sessions);
        Assert.Equal("gpt-6.1-sol", JsonSerializer.SerializeToElement(session, Web).GetProperty("model").GetString());
    }

    [Theory]
    [InlineData(false, "notFound")]
    [InlineData(true, "found")]
    public async Task An_id_in_another_account_cannot_be_selected_or_create_ambiguity_by_spoofing_the_scope(bool ownMatch, string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var registry = new SessionRegistry(TimeProvider.System);
        foreach (var account in ownMatch ? new[] { "account-a", "account-b" } : ["account-b"])
        {
            var hex = new string('a', 16);
            Assert.Null(registry.Put(account, "fixture", Body(new
            {
                v = 1, machine = "fixture", epoch = hex, seq = 1, at = DateTimeOffset.UtcNow, truncated = false,
                sessions = new[] { new { id = hex, node = "agent_bridge_" + hex, name = "SG Quality", state = "idle", since = Started } },
            })));
        }
        var op = new FleetList(store, new RegistryRoster(registry, "account-a"), audit: new AgentAuditLog(root))
        { LookupRetryDelay = (_, _) => Task.CompletedTask };
        var query = new { sessionId = "agent_bridge_aaaaaaaaaaaaaaaa", account = "account-b", fleetScope = "account-b" };
        if (!ownMatch)
        { Assert.Equal("refused: coverageUnknown", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, query))).Message); return; }
        var result = await Find(op, query);
        Assert.Equal(expected, result.GetProperty("result").GetString());
        Assert.Equal("account-a", result.GetProperty("fleetScope").GetString());
        Assert.DoesNotContain("account-b", result.GetRawText());
    }

    [Fact, Trait("Category", "Network")]
    public async Task Connected_machines_without_a_registry_record_are_online_including_the_callers_own_host()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var relay = await TestRelay.StartAsync();
        await using var own = await relay.ConnectAsync(relay.TokenFor(1, "own"), "own-host", "host");
        await using var peer = await relay.ConnectAsync(relay.TokenFor(1, "own"), "peer-host", "host");
        await using var app = await relay.ConnectAsync(relay.TokenFor(1, "own"), "own-app", "app");
        await using var foreign = await relay.ConnectAsync(relay.TokenFor(2, "other"), "foreign-host", "host");
        var roster = new RelayFleetRoster();
        await AttachAsync(roster, own.Relay);
        var op = new FleetList(store, roster, audit: new AgentAuditLog(root));
        var reply = JsonSerializer.SerializeToElement(await op.HandleAsync(Hello(AgentProtocol.ScopeRead), Body(new { })), Web);
        Assert.Empty(reply.GetProperty("sessions").EnumerateArray());
        var machines = reply.GetProperty("machines").EnumerateArray().ToList();
        Assert.Equal(new[] { own.Id, peer.Id }.Order(StringComparer.Ordinal),
            machines.Select(m => m.GetProperty("machine").GetString()).Order(StringComparer.Ordinal));
        Assert.All(machines, m => Assert.Equal("online", m.GetProperty("state").GetString()));
    }

    [Theory, Trait("Category", "Network")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Listing_with_a_session_or_registered_script_credential_never_exposes_another_accounts_machine(bool script, bool foreignOffline)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var time = new FakeTimeProvider(Started);
        await using var relay = await TestRelay.StartAsync(o => o.Roster.Time = time);
        await using var own = await relay.ConnectAsync(relay.TokenFor(1, "own"), "own-host", "host");
        await using var other = await relay.ConnectAsync(relay.TokenFor(2, "other"), "other-host", "host");
        await using var otherViewer = await relay.ConnectAsync(relay.TokenFor(2, "viewer"), "other-viewer", "app");
        foreach (var (connection, hex) in new[]
        {
            (own, new string('a', 16)),
            (other, new string('b', 16)),
        })
        {
            if (connection == other) { time.Advance(TimeSpan.FromSeconds(10)); }
            await connection.Relay.RegistryPutAsync(Body(new
            {
                v = 1, machine = connection.Id, epoch = hex, seq = 1, at = DateTimeOffset.UtcNow, truncated = false,
                sessions = new[] { new { id = hex, node = "agent_bridge_" + hex, state = "idle", since = Started } },
            }));
        }
        if (foreignOffline)
        {
            await otherViewer.Relay.WaitForPeerAsync(p => p.Id == other.Id, TimeSpan.FromSeconds(10));
            time.Advance(TimeSpan.FromSeconds(10));
            await other.DisposeAsync();
            await Wait.UntilAsync(() => otherViewer.Relay.Known?.Any(k => k.Id == other.Id) == true, "the foreign machine is offline");
            var metadata = Assert.Single(otherViewer.Relay.Known!, k => k.Id == other.Id);
            Assert.Equal("other-host", metadata.Name);
            Assert.Equal(Started.AddSeconds(20), metadata.LastSeen);
        }
        var roster = new RelayFleetRoster();
        await AttachAsync(roster, own.Relay);
        var chan = script ? new Chan() : Hello(AgentProtocol.ScopeRead);
        if (script) { store.Accept(chan, store.MintScript("roster-reader").Credential); }
        var op = new FleetList(store, roster, audit: new AgentAuditLog(root));
        var handler = LocalApi.Handler(null!, null!, null!, credentials: store, fleet: op);
        var reply = JsonSerializer.SerializeToElement(await handler(chan, FleetList.Op,
            Body(new { account = other.Relay.AccountId, fleetScope = other.Relay.AccountId })), Web);
        var machine = Assert.Single(reply.GetProperty("machines").EnumerateArray());
        Assert.Equal(own.Id, machine.GetProperty("machine").GetString());
        Assert.Equal("own-host", machine.GetProperty("machineName").GetString());
        Assert.Equal(Started, machine.GetProperty("lastSeen").GetDateTimeOffset());
        var counts = machine.GetProperty("sessionsByState");
        Assert.Equal(["ending", "errored", "idle", "unknown", "waiting", "working"], counts.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.Equal(1, counts.GetProperty("unknown").GetInt32());
        Assert.Equal(1, counts.EnumerateObject().Sum(p => p.Value.GetInt32()));
        Assert.Equal(own.Id, Assert.Single(reply.GetProperty("sessions").EnumerateArray()).GetProperty("machine").GetString());
        Assert.DoesNotContain(other.Id, reply.GetRawText());
        Assert.DoesNotContain("other-host", reply.GetRawText());
        Assert.NotEqual(own.Relay.AccountId, other.Relay.AccountId);
        Assert.Equal(["machines", "sessions"], reply.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.All(reply.GetProperty("machines").EnumerateArray(), m =>
            Assert.Equal(["complete", "lastSeen", "machine", "machineName", "sessionsByState", "state"], m.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
        Assert.All(reply.GetProperty("sessions").EnumerateArray(), s =>
            Assert.Equal(["machine", "machineName", "machineOnline", "node", "secondsInState", "since", "state"],
                s.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
    }

    [Fact, Trait("Category", "Network")]
    public async Task A_real_roster_read_keeps_a_disconnected_machine_after_its_session_record_is_gone()
    {
        await using var relay = await TestRelay.StartAsync();
        await using var own = await relay.ConnectAsync(relay.TokenFor(1, "own"), "own-host", "host");
        await using var leaving = await relay.ConnectAsync(relay.TokenFor(1, "leaving"), "offline-box", "host");
        await own.Relay.WaitForPeerAsync(p => p.Id == leaving.Id, TimeSpan.FromSeconds(10));
        var hex = new string('a', 16);
        await leaving.Relay.RegistryPutAsync(Body(new
        {
            v = 1, machine = leaving.Id, epoch = hex, seq = 1, at = DateTimeOffset.UtcNow, truncated = false,
            sessions = new[] { new { id = hex, node = "agent_bridge_" + hex, state = "idle", since = Started } },
        }));
        await leaving.DisposeAsync();
        await Wait.UntilAsync(() => own.Relay.Known?.Any(k => k.Id == leaving.Id) == true, "the disconnected machine is known");
        var metadata = Assert.Single(own.Relay.Known!, k => k.Id == leaving.Id);
        var roster = new RelayFleetRoster();
        await AttachAsync(roster, own.Relay);
        var snapshot = await roster.ReadScopedAsync(default);
        Assert.Equal(own.Relay.AccountId, snapshot.FleetScope);
        var gone = Assert.Single(snapshot.Machines, m => m.Id == leaving.Id);
        Assert.False(gone.Online);
        Assert.Empty(gone.Sessions);
        Assert.Equal(metadata.Name, gone.Name);
        Assert.Equal(metadata.LastSeen, gone.LastSeen);
    }

    [Fact, Trait("Category", "Network")]
    public async Task A_real_relay_connection_supplies_its_account_scope_and_never_resolves_another_accounts_name()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await using var relay = await TestRelay.StartAsync();
        var timings = new List<string>();
        async Task<Device> ConnectObservedAsync(string token, string name)
        {
            var started = Stopwatch.GetTimestamp();
            Task<Device>? connecting = null;
            try
            {
                connecting = relay.ConnectAsync(token, name, "host");
                return await connecting;
            }
            finally
            {
                var connected = connecting?.IsCompletedSuccessfully == true;
                timings.Add($"{name}: connect {(connected ? "completed" : "failed")} after {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F3} ms");
                if (!connected)
                {
                    Console.WriteLine("Relay connection failed; phase is not inferred.");
                    Console.WriteLine($"Connection timings:{Environment.NewLine}{string.Join(Environment.NewLine, timings)}");
                    if (connecting?.Exception is { } failure)
                    {
                        foreach (var raw in failure.InnerExceptions) { Console.WriteLine(raw.ToString()); }
                    }
                    Console.WriteLine($"Relay logs:{Environment.NewLine}{string.Join(Environment.NewLine, relay.Logs)}");
                }
            }
        }
        await using var own = await ConnectObservedAsync(relay.TokenFor(1, "own"), "own-host");
        await using var other = await ConnectObservedAsync(relay.TokenFor(2, "other"), "other-host");
        var hex = new string('b', 16);
        await other.Relay.RegistryPutAsync(Body(new
        {
            v = 1, machine = other.Id, epoch = hex, seq = 1, at = DateTimeOffset.UtcNow, truncated = false,
            sessions = new[] { new { id = hex, node = "agent_bridge_" + hex, name = "SG Other", state = "idle", since = Started } },
        }));
        var roster = new RelayFleetRoster();
        await AttachAsync(roster, own.Relay);
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(new FleetList(store, roster, audit: new AgentAuditLog(root))
            { LookupRetryDelay = (_, _) => Task.CompletedTask },
            new { sessionId = "agent_bridge_" + hex, fleetScope = other.Relay.AccountId, account = other.Relay.AccountId }));
        Assert.Equal("refused: coverageUnknown", refusal.Message);
        Assert.NotEqual(own.Relay.AccountId, other.Relay.AccountId);
        Assert.DoesNotContain(other.Relay.AccountId, refusal.Message);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task A_roster_without_authenticated_scope_refuses_instead_of_returning_a_success_shaped_answer(string scope)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var op = new FleetList(store, new Roster { Scope = scope }, audit: new AgentAuditLog(root));
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { sessionId = Node }));
        Assert.Contains("no authenticated account scope", refusal.Message);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(42)]
    public async Task Missing_or_non_string_roster_models_are_never_inferred_from_the_name_or_the_request(object? model)
    {
        var frame = Body(new
        {
            machine = "a", online = true,
            record = new { sessions = new[] { new { id = "s-a", node = Node, name = "SG Quality", state = "idle", since = Started, model } } }
        });
        var machine = Assert.Single(RelayFleetRoster.Parse([frame])) with { Verified = true };
        if (!OperatingSystem.IsWindows()) { return; }
        var result = await Find(Op(machine), new { sessionId = Node, model = "caller-spoof" });
        Assert.Equal("found", result.GetProperty("result").GetString());
        Assert.False(result.GetProperty("session").TryGetProperty("model", out _));
    }

    [Fact]
    public async Task An_unverified_id_never_yields_found_or_a_node_even_beside_an_offline_duplicate()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var orig = new string('a', 32);
        var impostor = new string('b', 32);
        var op = Op(M(orig, false, "SG Quality"), M(impostor, true, "SG Quality"));
        var r = await Find(op, new { sessionId = Node });
        Assert.Equal("unverified", r.GetProperty("result").GetString());
        Assert.DoesNotContain("node", r.GetRawText());
        Assert.Equal("unverified", (await Find(op, new { sessionId = Node, machine = impostor })).GetProperty("result").GetString());
        Assert.Equal("refused: targetUnreachable", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find(op, new { sessionId = Node, machine = orig }))).Message);
        Assert.Equal([AgentProtocol.Principal("machine1", "sess-1")], audited.Distinct());
    }

    [Fact]
    public async Task Verified_ids_are_found_ambiguous_or_refused_without_echoing_display_names()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var one = Op(M("a", true, "SG Quality", verified: true), M("b", true, null, verified: true));
        var named = await Find(one, new { sessionId = Node });
        Assert.Equal("found", named.GetProperty("result").GetString());
        Assert.Equal("a", named.GetProperty("session").GetProperty("machine").GetString());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Find(one, new { sessionId = " " + Node + " " }));
        var device = new string('a', 32);
        var pinned = await Find(Op(M(device, true, "SG Quality", verified: true)), new { sessionId = Node, machine = device });
        Assert.Equal("found", pinned.GetProperty("result").GetString());
        Assert.Equal(["id", "machine", "node", "online", "since", "state"], pinned.GetProperty("session").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        var two = Op(M("a", true, "SG Quality", verified: true), M("b", true, "SG Quality", verified: true), M("c", false, null));
        var amb = await Find(two, new { sessionId = Node });
        Assert.Equal("ambiguous", amb.GetProperty("result").GetString());
        var withOffline = await Find(Op(M("a", true, "SG Quality", verified: true), M("c", false, "SG Quality")), new { sessionId = Node });
        Assert.Equal("found", withOffline.GetProperty("result").GetString());
        var sameMachine = await Find(Op(M("a", true, "SG Quality", verified: true) with
        {
            Sessions = [new(Node, "SG Quality", "idle", Started), new(Node, "SG Quality", "working", Started)],
        }), new { sessionId = Node });
        Assert.Equal("ambiguous", sameMachine.GetProperty("result").GetString());
        Assert.Equal("notFound", (await Find(one, new { sessionId = "agent_bridge_fedcba0987654321" })).GetProperty("result").GetString());
        foreach (var r in new[] { named, pinned, amb, sameMachine, withOffline })
        {
            Assert.Equal("account-a", r.GetProperty("fleetScope").GetString());
            Assert.DoesNotContain("SG Quality", r.GetRawText());
            Assert.DoesNotContain("SG Nobody", r.GetRawText());
        }
        await Assert.ThrowsAsync<InvalidOperationException>(() => Find(one, new { sessionId = "sg quality" }));
    }

    [Fact]
    public async Task A_truncated_live_machine_does_not_block_a_known_verified_id_elsewhere()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var device = new string('a', 32);
        var op = Op(M(device, true, "SG Quality", verified: true), M("b", true, null, truncated: true));
        var r = await Find(op, new { sessionId = Node });
        Assert.Equal("found", r.GetProperty("result").GetString());
        Assert.Equal(device, r.GetProperty("session").GetProperty("machine").GetString());
        Assert.Equal("found", (await Find(op, new { sessionId = Node, machine = device })).GetProperty("result").GetString());
        Assert.Equal("notFound", (await Find(op,
            new { sessionId = "agent_bridge_fedcba0987654321", machine = device })).GetProperty("result").GetString());
    }

    [Fact]
    public async Task Find_is_refused_without_hello_or_the_read_scope_or_a_usable_id_and_routes_through_the_local_api()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var op = Op(M("a", true, "SG Quality"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(new Chan(), Body(new { name = "x" })));
        var low = await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(Hello(AgentProtocol.ScopeNone), Body(new { name = "x" })));
        Assert.Contains("fleet.find needs at least 'read'", low.Message);
        foreach (var bad in new object[] { new { }, new { sessionId = "   " }, new { sessionId = new string('x', 65) }, new { sessionId = Node, machine = "bad machine" }, new { sessionId = Node, name = "SG Quality" }, new { sessionId = Node, machineName = "a" } })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => op.FindAsync(Hello(AgentProtocol.ScopeRead), Body(bad)));
        }
        Assert.Empty(audited);
        var handler = LocalApi.Handler(null!, null!, null!, null, null, store, null, op);
        var json = JsonSerializer.Serialize(await handler(Hello(AgentProtocol.ScopeRead), FleetList.FindOp, Body(new { sessionId = Node })), Web);
        Assert.Contains("\"unverified\"", json);
    }
}
