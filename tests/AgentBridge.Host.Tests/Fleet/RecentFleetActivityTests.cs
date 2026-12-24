using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Lite;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class RecentFleetActivityTests : IDisposable
{
    const string Account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", Other = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string Uuid = "12345678-90ab-cdef-1111-111111111111", Node = "agent_bridge_1234567890abcdef";
    const string Self = "22222222222222222222222222222222";
    static readonly byte[] PeerStatic = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    static readonly string Peer = Wire.DeviceId(PeerStatic);
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-activity-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider clock = new(DateTimeOffset.FromUnixTimeSeconds(1_800_000_000));
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly Mode mode = new();
    readonly LiteReceiver receiver;
    readonly LiteFleetRoster roster;
    readonly RecentFleetActivity activity;
    readonly AgentCredentials credentials;
    readonly List<string> logs = [];
    string? identity = Account;
    bool present = true, unavailable;
    JsonElement lastIncoming;
    IReadOnlyList<FleetMachine> machines = [new(Peer, true, [], HasRegistryRecord: true)];

    sealed class Mode : ILiteMode
    {
        public bool On { get; set; } = true;
        public long KillEpoch => 0;
        public void TurnOff(string why) => On = false;
        public void RaiseEpoch(long epoch) => On = false;
    }
    sealed class Delivery : ILiteDeliver, ILiteReplayQuery
    {
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) =>
            Task.FromResult(new LiteDelivery(true, null));
        public Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) =>
            Task.FromResult(new LiteDelivery(true, null));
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

    public RecentFleetActivityTests()
    {
        var gate = new object();
        activity = new RecentFleetActivity(() => identity, gate, clock);
        receiver = new(mode, new Delivery(), clock) { AuthenticatedActivity = activity.Observe };
        roster = new(() => new(Account, present ? [new(Peer, "peer", "host", clock.GetUtcNow())] : [],
            _ => unavailable ? throw new IOException("fixture outage") : Task.FromResult(new FleetRosterSnapshot(Account, machines)), () => true),
            mode, () => identity, gate, activity);
        Directory.CreateDirectory(root);
        credentials = new(root, Self);
    }

    public void Dispose() { key.Dispose(); Directory.Delete(root, true); }

    Task<LiteAck> Incoming(bool trusted = true, bool valid = true, bool script = false, int senderClockOffset = 0)
    {
        var sender = new LiteSender(Account, Peer, Codec.Base64Url(SHA256.HashData(PeerStatic)), script ? "" : Uuid,
            script ? "" : Codec.Base64Url(new byte[12]), Codec.Base64Url(new byte[16]), script ? "" : "copilot", script ? "" : "agent-bridge",
            script ? "script" : "agent", script ? $"script:{Peer}/fixture" : null);
        var bytes = LiteProfile.Seal(sender, new(Self, "target", Codec.Base64Url(new byte[12])), Guid.NewGuid().ToString("D"),
            Encoding.UTF8.GetBytes("message"), clock.GetUtcNow().ToUnixTimeSeconds() + senderClockOffset, new EcdsaEnvelopeSigner(key));
        var point = key.ExportParameters(false).Q;
        var data = lastIncoming = JsonSerializer.SerializeToElement(new { envelope = Codec.Base64Url(bytes), text = valid ? "message" : "tampered",
            signPoint = Codec.Base64Url([0x04, .. point.X!, .. point.Y!]) });
        return receiver.ReceiveAsync(new(Peer, "host", PeerStatic, Self, Account, trusted), data, default);
    }

    [Fact]
    public async Task A_registry_stream_gap_keeps_live_presence_for_activity_backed_lookup()
    {
        await Incoming();
        var connection = new LocalFleetRegistryTests.Connection { AccountId = Account, RegistrySnapshot = null,
            Snapshot = new([new(Peer, "peer", "host", clock.GetUtcNow())], []) };
        var reader = new RelayFleetRoster(time: clock);
        reader.AttachRegistry(connection);
        var own = new LiteFleetRoster(reader.CaptureMessagingConnection, mode, () => identity, new(), activity);
        var snapshot = await own.ReadForIdAsync(Uuid, null, default);
        var found = JsonSerializer.SerializeToElement(snapshot.CompleteRead(() => FleetList.Find(snapshot, Uuid, null)));
        Assert.Equal("found", found.GetProperty("result").GetString());
        // #7438 review (Hu2): a stuck flag's ownership check reads the registry only, so a session known only by activity is not owned.
        Assert.Equal(Peer, await FleetList.HostOfAsync(own, Uuid, Peer, default));
        await Assert.ThrowsAnyAsync<Exception>(() => FleetList.HostOfAsync(own.RegistryOnly(), Uuid, Peer, default));
    }

    [Fact]
    public async Task A_replayed_envelope_does_not_extend_the_activity_window()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming();
        clock.Advance(TimeSpan.FromSeconds(119));
        Assert.Equal("delivered", (await receiver.ReceiveAsync(new(Peer, "host", PeerStatic, Self, Account, true), lastIncoming, default)).Status);
        clock.Advance(TimeSpan.FromSeconds(781));
        Assert.Equal("notFound", (await Find()).GetProperty("result").GetString());
    }

    [Theory, InlineData(0, -1, "found"), InlineData(0, 1, "notFound"), InlineData(-4, 1, "notFound"), InlineData(4, -1, "found"), InlineData(0, 0.5, "found")]
    public async Task Terminal_precedence_uses_the_senders_clock_not_the_receivers(int senderClockOffset, double endedAfter, string expected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming(senderClockOffset: senderClockOffset);
        machines = [new(Peer, true, [new(Node, null, "ended", clock.GetUtcNow().AddSeconds(senderClockOffset + endedAfter), SessionId: Uuid)], HasRegistryRecord: true)];
        clock.Advance(TimeSpan.FromSeconds(2));
        var result = await Find();
        Assert.Equal(expected, result.GetProperty("result").GetString());
        if (expected == "notFound") { Assert.Equal("terminal", result.GetProperty("basis").GetString()); }
    }

    [Fact]
    public async Task An_older_message_arriving_later_cannot_erase_newer_activity_evidence()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming();
        await Incoming(senderClockOffset: -4);
        machines = [new(Peer, true, [new(Node, null, "ended", clock.GetUtcNow().AddSeconds(-2), SessionId: Uuid)], HasRegistryRecord: true)];
        Assert.Equal("found", (await Find()).GetProperty("result").GetString());
    }

    [Fact]
    public async Task Activity_does_not_override_an_exact_machine_pin_or_another_full_id_with_the_same_node_prefix()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming();
        Assert.Contains("coverageUnknown", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find(Uuid, Self))).Message);
        Assert.Equal("notFound", (await Find("12345678-90ab-cdef-2222-222222222222")).GetProperty("result").GetString());
    }

    async Task<JsonElement> Find(string id = Uuid, string? pin = null)
    {
        var channel = new Channel();
        var started = clock.GetUtcNow();
        var token = credentials.Mint(Uuid, "launch", 100, started, AgentProtocol.ScopeRead);
        credentials.Accept(channel, credentials.Check(token, new ProcessAncestry([new PeerProcess(100, started, "agent.exe")], true)).Accepted!);
        var op = new FleetList(credentials, roster, audit: new AgentAuditLog(root))
        { LookupRetryDelay = (_, _) => Task.CompletedTask, LogLookup = logs.Add };
        return JsonSerializer.SerializeToElement(await op.FindAsync(channel, JsonSerializer.SerializeToElement(new { sessionId = id, machine = pin })),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("offline")]
    [InlineData("ended")]
    [InlineData("outage")]
    public async Task An_authenticated_sender_is_found_without_a_usable_registry_row(string gap)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Equal("delivered", (await Incoming()).Status);
        unavailable = gap == "outage";
        if (gap is "offline" or "ended") { machines = [new(Peer, gap == "ended", [new(Node, null, gap == "ended" ? "ended" : "idle", clock.GetUtcNow(), SessionId: Uuid)], HasRegistryRecord: true)]; }
        foreach (var id in new[] { Uuid, Node, "1234567890abcdef" })
        {
            var result = await Find(id, Peer);
            Assert.Equal("found", result.GetProperty("result").GetString());
            var row = result.GetProperty("session");
            Assert.Equal((Peer, Uuid, "unknown"), (row.GetProperty("machine").GetString(), row.GetProperty("sessionId").GetString(), row.GetProperty("state").GetString()));
            var hint = row.GetProperty("activity");
            Assert.Equal(("authenticated-message", row.GetProperty("since").GetDateTimeOffset()), (hint.GetProperty("source").GetString(), hint.GetProperty("at").GetDateTimeOffset()));
        }
        Assert.All(logs, line => Assert.Equal("fleet.find outcome=found", line));
    }

    [Theory]
    [InlineData(899, "found")]
    [InlineData(900, "notFound")]
    public async Task Activity_expires_at_fifteen_minutes_and_only_then_can_complete_coverage_prove_absence(int seconds, string outcome)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming();
        clock.Advance(TimeSpan.FromSeconds(seconds));
        Assert.Equal(outcome, (await Find()).GetProperty("result").GetString());
        if (seconds == 900)
        {
            unavailable = true;
            Assert.Equal("refused: lookupUnavailable", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find())).Message);
        }
    }

    [Theory]
    [InlineData("untrusted")]
    [InlineData("tampered")]
    [InlineData("script")]
    public async Task Unauthenticated_or_script_activity_never_creates_a_session_route(string kind)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming(trusted: kind != "untrusted", valid: kind != "tampered", script: kind == "script");
        Assert.Equal("notFound", (await Find()).GetProperty("result").GetString());
    }

    [Theory]
    [InlineData("account")]
    [InlineData("kill")]
    [InlineData("presence")]
    public async Task Remembered_activity_cannot_bypass_account_kill_or_presence_checks(string fence)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming();
        if (fence == "account") { identity = Other; }
        if (fence == "kill") { mode.On = false; }
        if (fence == "presence") { present = false; }
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Find());
        Assert.Contains(fence == "account" ? "notSameAccount" : fence == "kill" ? "off:" : "coverageUnknown", error.Message);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Send_uses_recent_activity_or_the_unchanged_found_row_and_dispatches_only_once(bool published)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming();
        if (published) { machines = [new(Peer, true, [new(Node, null, "idle", clock.GetUtcNow(), SessionId: Uuid, StartedAt: "2026-12-10T18:29:00Z")], HasRegistryRecord: true)]; }
        var sends = 0;
        async Task<JsonElement> Exchange(string op, object? data)
        {
            if (op == FleetList.FindOp) { return await Find(); }
            if (op == LiteAgentSend.Op)
            {
                sends++;
                var input = JsonSerializer.SerializeToElement(data);
                Assert.Equal(Peer, input.GetProperty("machine").GetString());
                Assert.Equal(Node, input.GetProperty("session").GetString());
                return JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web));
            }
            return JsonSerializer.SerializeToElement(new { });
        }
        using var output = new StringWriter();
        using var error = new StringWriter();
        Assert.Equal(0, await SendCommands.RunAsync(["send", "--session-id", Uuid, "--text", "reply"], "unused", output, error, "fixture", Exchange));
        Assert.Equal(1, sends);
        var session = (await Find()).GetProperty("session");
        Assert.Equal(published ? "idle" : "unknown", session.GetProperty("state").GetString());
        Assert.Equal(!published, session.TryGetProperty("activity", out _));
        if (published) { Assert.Equal("2026-12-10T18:29:00Z", (await Find()).GetProperty("session").GetProperty("startedAt").GetString()); }
    }

    // Decision 4 (#6397): only the activity hint makes an unknown row routable. A published unknown row stays unreachable.
    [Fact]
    public async Task A_plain_unknown_registry_row_stays_unroutable()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        machines = [new(Peer, true, [new(Node, null, "unknown", clock.GetUtcNow(), SessionId: Uuid)], HasRegistryRecord: true)];
        Assert.Contains("targetUnreachable", (await Assert.ThrowsAsync<InvalidOperationException>(() => Find())).Message);
    }

    [Theory, InlineData(true), InlineData(false)]
    public async Task Send_routes_an_unknown_row_only_with_an_activity_hint(bool hinted)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        await Incoming();
        var found = System.Text.Json.Nodes.JsonNode.Parse((await Find()).GetRawText())!;
        Assert.Equal("unknown", (string?)found["session"]!["state"]);
        if (!hinted) { found["session"]!.AsObject().Remove("activity"); }
        var reply = JsonSerializer.SerializeToElement(found);
        var sends = 0;
        Task<JsonElement> Exchange(string op, object? data)
        {
            if (op == FleetList.FindOp) { return Task.FromResult(reply); }
            if (op == LiteAgentSend.Op)
            {
                sends++;
                return Task.FromResult(JsonSerializer.SerializeToElement(new LiteSendReply("delivered", null, Guid.NewGuid().ToString("D")),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web)));
            }
            return Task.FromResult(JsonSerializer.SerializeToElement(new { }));
        }
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await SendCommands.RunAsync(["send", "--session-id", Uuid, "--text", "reply"], "unused", output, error, "fixture", Exchange);
        Assert.Equal(hinted ? (0, 1) : (code, 0), (code, sends));
        if (!hinted) { Assert.NotEqual(0, code); }
    }
}