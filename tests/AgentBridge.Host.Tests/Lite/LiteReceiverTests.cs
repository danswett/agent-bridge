using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using Codec = AgentBridge.Roster.Codec;
using AgentBridge.Host.Lite;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.HomeAssistant;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public class LiteReceiverTests
{
    const string Account = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string Self = "22222222222222222222222222222222";
    static readonly byte[] PeerStatic = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    static readonly string Peer = Wire.DeviceId(PeerStatic);
    static readonly DateTimeOffset Start = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    sealed class Mode : ILiteMode
    {
        public bool On { get; set; } = true;
        public long KillEpoch => 7;
        public long Raised;
        public void TurnOff(string why) { }
        public void RaiseEpoch(long epoch) { Raised = epoch; On = false; }
    }
    sealed class Deliver(LiteDelivery result) : ILiteDeliver
    {
        public int Calls;
        public string? Text;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) { Calls++; Text = text; return Task.FromResult(result); }
    }
    sealed class Rig : IDisposable
    {
        public readonly ECDsa Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public readonly Mode Mode = new();
        public readonly FakeTimeProvider Time;
        public readonly Deliver Deliver;
        public readonly LiteReceiver Receiver;
        public readonly List<string> Log = [];
        public LiteChannel Channel = new(Peer, "host", PeerStatic, Self, Account, true);
        public Rig(LiteDelivery? delivery = null, ILiteDeliver? custom = null, Func<VerifiedEnvelope, Guid, bool, string?>? claimReply = null, AgentBridge.Host.Delivery.Staging.IBlobSource? blobs = null, string? longMessages = null, DateTimeOffset? start = null)
        {
            Time = new(start ?? Start);
            Deliver = new(delivery ?? new LiteDelivery(true, null));
            Receiver = new(Mode, custom ?? Deliver, Time, l => { lock (Log) { Log.Add(l); } }) { ClaimReply = claimReply, Blobs = blobs, LongMessagesFolder = longMessages };
        }

        public byte[] Point { get { var q = Key.ExportParameters(false).Q; return [0x04, .. q.X!, .. q.Y!]; } }
        public void Dispose() => Key.Dispose();
        public JsonElement Request(string text = "hello", string? id = null, string? machine = null, string? add = null, string? target = null, string? signedText = null, byte[]? point = null, long killEpoch = 0, string? session = null, string account = Account, string targetSession = "agent-b2")
        {
            var sender = new LiteSender(account, machine ?? Peer, add ?? Codec.Base64Url(SHA256.HashData(PeerStatic)), session ?? "agent-a1",
                Codec.Base64Url(new byte[12]), Codec.Base64Url(new byte[16]), "copilot", "agent-bridge");
            var sealedBytes = LiteProfile.Seal(sender, new LiteTarget(target ?? Self, targetSession, Codec.Base64Url(new byte[12])), id ?? Id("1"),
                Encoding.UTF8.GetBytes(signedText ?? text), Time.GetUtcNow().ToUnixTimeSeconds(), new EcdsaEnvelopeSigner(Key));
            return JsonSerializer.SerializeToElement(new { envelope = Codec.Base64Url(sealedBytes), text, killEpoch, signPoint = Codec.Base64Url(point ?? Point) });
        }

        // u69 PR2b: a long send, sealed over the hash of signed and carrying a blob that claims blobSha (default: the same hash).
        public JsonElement LongRequest(byte[] signed, string? id = null, string? blobSha = null, object? blob = null)
        {
            var sender = new LiteSender(Account, Peer, Codec.Base64Url(SHA256.HashData(PeerStatic)), "agent-a1",
                Codec.Base64Url(new byte[12]), Codec.Base64Url(new byte[16]), "copilot", "agent-bridge");
            var sha = Codec.Base64Url(SHA256.HashData(signed));
            var sealedBytes = LiteProfile.SealHashed(sender, new LiteTarget(Self, "agent-b2", Codec.Base64Url(new byte[12])), id ?? Id("1"),
                sha, Time.GetUtcNow().ToUnixTimeSeconds(), new EcdsaEnvelopeSigner(Key));
            return JsonSerializer.SerializeToElement(new { envelope = Codec.Base64Url(sealedBytes), killEpoch = 0, signPoint = Codec.Base64Url(Point),
                blob = blob ?? new { id = "ticket-1", key = Codec.Base64Url(new byte[32]), size = signed.Length, sha256 = blobSha ?? sha } });
        }

        public Task<LiteAck> Send(JsonElement data) => Receiver.ReceiveAsync(Channel, data, default);

        // A receipt lookup (#3875): a signed lite session.read envelope for an earlier request id, empty data.
        public JsonElement Probe(string? id = null, byte[]? peerStatic = null, string text = "", string? session = null, string account = Account, string targetSession = "agent-b2")
        {
            var stat = peerStatic ?? PeerStatic;
            var sender = new LiteSender(account, Wire.DeviceId(stat), Codec.Base64Url(SHA256.HashData(stat)), session ?? "agent-a1",
                Codec.Base64Url(new byte[12]), Codec.Base64Url(new byte[16]), "copilot", "agent-bridge");
            var sealedBytes = LiteProfile.SealReceipt(sender, new LiteTarget(Self, targetSession, Codec.Base64Url(new byte[12])), id ?? Id("1"),
                Time.GetUtcNow().ToUnixTimeSeconds(), new EcdsaEnvelopeSigner(Key));
            return JsonSerializer.SerializeToElement(new { envelope = Codec.Base64Url(sealedBytes), text, killEpoch = 0, signPoint = Codec.Base64Url(Point) });
        }
    }

    static string Id(string n) => new Guid(int.Parse(n), 0, 0, new byte[8]).ToString("D");

    [Fact]
    public async Task A_new_account_cannot_read_or_replay_the_previous_accounts_receipt()
    {
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
        r.Channel = r.Channel with { Account = Self };
        Assert.Equal("unknown", (await r.Send(r.Probe(account: Self))).Status);
        Assert.Equal("delivered", (await r.Send(r.Request(account: Self))).Status);
        Receipt(await r.Send(r.Probe(account: Self)), "delivered", Id("1"));
        r.Channel = r.Channel with { Account = Account };
        Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
        Assert.Equal(2, r.Deliver.Calls);
    }

    const string Asker = "11111111-2222-4333-8444-555555555555", Answerer = "01234567-89ab-cdef-0123-456789abcdef";
    static readonly SessionProcess AskerProcess = new(42, Start);
    static readonly AgentCredential AskerCredential = new("fixture", Asker, "launch", 42, Start, "s", 0, [], Start, DateTimeOffset.MaxValue);
    // A headless launch's credential: its launch id is the provisional "h" + 32 hex digits (LaunchService.Provisional).
    static readonly AgentCredential HeadlessAsker = AskerCredential with { LaunchId = "h" + new string('a', 32) };

    // #7424 (#7509 P2): only a headless credential (rooted at its keeper) binds a descendant runtime. A console credential is rooted at the
    // session's own process, so its marker binds that root even when discovery shows a descendant (a CLI self-relaunch's child, say).
    [Fact]
    public void A_console_credentials_marker_binds_its_root_even_with_a_proven_descendant()
    {
        var runtime = new SessionProcess(77, Start.AddSeconds(3));
        AgentBridge.Local.ProcessAncestry Tree(int _) => new([new(77, Start.AddSeconds(3), "copilot.exe"), new(42, Start, "copilot.exe")], true);
        Assert.Equal(new SessionProcess(42, Start), ReplyMarkers.ProvenIncarnation(AskerCredential, _ => runtime, Tree));
        Assert.Equal(runtime, ReplyMarkers.ProvenIncarnation(HeadlessAsker, _ => runtime, Tree));
    }
    static JsonElement ReplyTo(JsonElement request, Guid marker)
    {
        var data = request.Deserialize<Dictionary<string, JsonElement>>()!;
        data["replyTo"] = JsonSerializer.SerializeToElement(marker);
        return JsonSerializer.SerializeToElement(data);
    }

    // #7509 gpt P1: a headless session's credential is rooted at its keeper (pid 42), but its replies are claimed against the discovered
    // Copilot runtime under it (pid 77). The marker binds the proven runtime incarnation (a descendant of the credential's root, exact start),
    // so a correlated reply is admitted; a restarted runtime (another incarnation) and a process outside the keeper's tree are still refused.
    [Theory]
    [InlineData("runtime", null)]
    [InlineData("restarted", "replyMarkerBinding")]
    [InlineData("stranger", "replyMarkerBinding")]
    public async Task A_headless_askers_reply_is_bound_to_its_proven_runtime_not_its_keeper(string claimed, string? code)
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-replyto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var runtime = new SessionProcess(77, Start.AddSeconds(3));
            var tree = new Dictionary<int, AgentBridge.Local.ProcessAncestry>
            {
                [77] = new([new(77, Start.AddSeconds(3), "copilot.exe"), new(42, Start, "agent-bridge-host.exe")], true),
                [88] = new([new(88, Start.AddSeconds(9), "copilot.exe"), new(55, Start, "other.exe")], true),
            };
            using var markers = new ReplyMarkers(root, () => Account)
            {
                Incarnation = caller => ReplyMarkers.ProvenIncarnation(caller, claimed == "stranger" ? _ => new SessionProcess(88, Start.AddSeconds(9)) : _ => runtime,
                    pid => tree.TryGetValue(pid, out var chain) ? chain : new([], false)),
            };
            var marker = markers.Expect(HeadlessAsker, Peer, Answerer);
            var now = claimed == "restarted" ? runtime with { Id = 79 } : claimed == "stranger" ? new SessionProcess(88, Start.AddSeconds(9)) : runtime;
            using var r = new Rig(claimReply: (reply, correlation, replay) => markers.Claim(correlation, reply, _ => now, replay));
            var ack = await r.Send(ReplyTo(r.Request(id: Id("2"), session: Answerer, targetSession: HaContract.NodeId(Asker)), marker));
            Assert.Equal((code is null ? "delivered" : "refused", code), (ack.Status, ack.Code));
            Assert.Equal(code is null ? 1 : 0, r.Deliver.Calls);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Theory]
    [InlineData("first", null)]
    [InlineData("full", null)]           // #7151: the asker's full id, as a session-id send now targets, binds like its node
    [InlineData("second", "replyMarkerUsed")]
    [InlineData("busy", "replyMarkerUsed")]
    [InlineData("unknown", "replyMarkerUnknown")]
    [InlineData("expired", "replyMarkerExpired")]
    [InlineData("session", "replyMarkerBinding")]
    [InlineData("machine", "replyMarkerBinding")]
    [InlineData("target", "replyMarkerBinding")]
    [InlineData("process", "replyMarkerBinding")]
    public async Task Reply_marker_admission_consumes_once_and_refuses_unknown_expired_or_wrong_bindings(string use, string? code)
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-replyto-" + Guid.NewGuid().ToString("N"));
        try
        {
            var time = new FakeTimeProvider(Start);
            using var markers = new ReplyMarkers(root, () => Account, time);
            var marker = markers.Expect(AskerCredential, use == "machine" ? Self : Peer, Answerer);
            using var r = new Rig(delivery: use == "busy" ? new LiteDelivery(false, "busy") : null, claimReply: (reply, correlation, replay) =>
                markers.Claim(correlation, reply, _ => use == "process" ? AskerProcess with { Id = 43 } : AskerProcess, replay));
            if (use is "second" or "busy")
            {
                var first = await r.Send(ReplyTo(r.Request(session: Answerer, targetSession: HaContract.NodeId(Asker)), marker));
                if (use == "busy") { Refused(first, "busy"); } else { Assert.Equal("delivered", first.Status); }
            }
            if (use == "expired") { time.Advance(TimeSpan.FromDays(1)); }
            var ack = await r.Send(ReplyTo(r.Request(id: Id("2"), session: use == "session" ? Asker : Answerer,
                targetSession: use == "full" ? Asker : HaContract.NodeId(use == "target" ? Answerer : Asker)), use == "unknown" ? Guid.NewGuid() : marker));
            Assert.Equal(code is null ? "delivered" : "refused", ack.Status);
            Assert.Equal(code, ack.Code);
            Assert.Equal(use is "first" or "full" or "second" or "busy" ? 1 : 0, r.Deliver.Calls);
            if (code is null) { Assert.Equal(marker, ack.ReplyTo); Assert.False(markers.NotSent(marker)); }
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    // A2 (#6809): only a lane queued (protected payload and journal record flushed) says durable, so the sender may release its custody.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Only_a_durable_queued_delivery_marks_its_acknowledgement_durable(bool durable)
    {
        using var r = new Rig(new LiteDelivery(false, null) { Outcome = LiteKind.Queued, Durable = durable });
        var ack = await r.Send(r.Request());
        Assert.Equal(("queued", durable ? true : (bool?)null), (ack.Status, ack.Durable));
        Assert.Equal(durable, JsonSerializer.Serialize(ack).Contains("\"durable\":true", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(LiteKind.Delivered, true)]
    [InlineData(LiteKind.Queued, false)]
    [InlineData(LiteKind.Unconfirmed, true)]
    public async Task A_reply_claim_survives_restart_without_clearing_the_outstanding_marker(LiteKind outcome, bool sameRequest)
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-replyto-" + Guid.NewGuid().ToString("N"));
        try
        {
            Guid marker;
            using (var markers = new ReplyMarkers(root, () => Account))
            {
                marker = markers.Expect(AskerCredential, Peer, Answerer);
                using var r = new Rig(new LiteDelivery(outcome == LiteKind.Delivered, null) { Outcome = outcome },
                    claimReply: (reply, correlation, replay) => markers.Claim(correlation, reply, _ => AskerProcess, replay));
                Assert.Equal(outcome.ToString().ToLowerInvariant(), (await r.Send(ReplyTo(r.Request(session: Answerer, targetSession: HaContract.NodeId(Asker)), marker))).Status);
            }
            using var restarted = new ReplyMarkers(root, () => Account);
            using var again = new Rig(claimReply: (reply, correlation, replay) => restarted.Claim(correlation, reply, _ => AskerProcess, replay));
            Refused(await again.Send(ReplyTo(again.Request(id: Id(sameRequest ? "1" : "2"), session: Answerer, targetSession: HaContract.NodeId(Asker)), marker)), "replyMarkerUsed");
            Assert.Equal(0, again.Deliver.Calls);
            var evidence = new AgentBridge.Host.Delivery.ReplyEvidence(Guid.Parse(Id("1")), Account, Peer, Answerer, Asker, AskerProcess);
            Assert.True(restarted.Delivered(marker, evidence));
            Assert.False(restarted.Observe(marker, evidence, AgentBridge.Protocol.SessionStatus.Idle));
            Assert.True(restarted.Observe(marker, evidence, AgentBridge.Protocol.SessionStatus.Working));
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact]
    public async Task A_failed_claim_write_refuses_delivery_and_does_not_consume_the_marker()
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-replyto-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var markers = new ReplyMarkers(root, () => Account);
            var marker = markers.Expect(AskerCredential, Peer, Answerer);
            using var r = new Rig(claimReply: (reply, correlation, replay) => markers.Claim(correlation, reply, _ => AskerProcess, replay));
            var path = Path.Combine(root, "reply-expectations", "markers.json");
            File.Move(path, path + ".saved");
            Directory.CreateDirectory(path);
            try
            {
                Refused(await r.Send(ReplyTo(r.Request(session: Answerer, targetSession: HaContract.NodeId(Asker)), marker)), "replyMarkerUnwritable");
                Assert.Equal(0, r.Deliver.Calls);
            }
            finally { Directory.Delete(path); File.Move(path + ".saved", path); }
            Assert.Equal("delivered", (await r.Send(ReplyTo(r.Request(id: Id("2"), session: Answerer, targetSession: HaContract.NodeId(Asker)), marker))).Status);
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Theory]
    [InlineData(false, "replyUnavailable")]
    [InlineData(true, LiteReceiver.NotSameAccount)]
    public async Task Reply_metadata_never_delivers_without_a_verified_channel_and_claim_handler(bool untrusted, string code)
    {
        using var r = new Rig();
        if (untrusted) { r.Channel = r.Channel with { InPresence = false }; }
        Refused(await r.Send(ReplyTo(r.Request(), Guid.NewGuid())), code);
        if (!untrusted) { Receipt(await r.Send(r.Probe()), "unconfirmed", Id("1")); } // a marker refusal precedes lane history, like rate
        Assert.Equal(0, r.Deliver.Calls);
    }

    sealed class Querying(LiteKind first = LiteKind.Pending) : ILiteDeliver, ILiteReplayQuery
    {
        public int Offers, Queries;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        { Offers++; return Task.FromResult(new LiteDelivery(false, null) { Outcome = first }); }
        public Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        { Queries++; return Task.FromResult(new LiteDelivery(false, null) { Outcome = LiteKind.Unconfirmed }); }
    }

    [Theory]
    [InlineData(LiteKind.Queued)]
    [InlineData(LiteKind.Unconfirmed)]
    public async Task A_replay_claim_refusal_preserves_the_original_delivery_receipt(LiteKind outcome)
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-replyto-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var markers = new ReplyMarkers(root, () => Account);
            var marker = markers.Expect(AskerCredential, Peer, Answerer);
            var delivery = new Querying(outcome);
            using var r = new Rig(custom: delivery, claimReply: (reply, correlation, replay) => markers.Claim(correlation, reply, _ => AskerProcess, replay));
            var request = r.Request(session: Answerer, targetSession: HaContract.NodeId(Asker));
            Assert.Equal(outcome.ToString().ToLowerInvariant(), (await r.Send(ReplyTo(request, marker))).Status);
            Refused(await r.Send(ReplyTo(request, Guid.NewGuid())), "replyMarkerUnknown");
            Receipt(await r.Send(r.Probe(session: Answerer, targetSession: HaContract.NodeId(Asker))), outcome.ToString().ToLowerInvariant(), Id("1"));
            Assert.Equal((1, 0), (delivery.Offers, delivery.Queries));
        }
        finally { if (Directory.Exists(root)) { Directory.Delete(root, true); } }
    }

    [Fact]
    public async Task A_verified_reoffer_queries_prior_lane_state_without_another_offer_or_bypassing_trust()
    {
        var delivery = new Querying();
        using var r = new Rig(custom: delivery);
        var request = r.Request();
        Assert.Equal("pending", (await r.Send(request)).Status);
        Receipt(await r.Send(r.Probe()), "pending", Id("1"));
        Assert.Equal("unconfirmed", (await r.Send(request)).Status);
        Receipt(await r.Send(r.Probe()), "unconfirmed", Id("1"));
        Assert.Equal((1, 1), (delivery.Offers, delivery.Queries));
        r.Channel = r.Channel with { InPresence = false };
        Refused(await r.Send(request), LiteReceiver.NotSameAccount);
        Assert.Equal((1, 1), (delivery.Offers, delivery.Queries));
    }

    static void Refused(LiteAck ack, string code)
    {
        Assert.Equal("refused", ack.Status);
        Assert.Equal(code, ack.Code);
        Assert.Equal(7, ack.KillEpoch);
    }

    [Fact]
    public async Task A_good_request_is_delivered_and_acknowledged_with_its_id()
    {
        using var r = new Rig();
        var ack = await r.Send(r.Request());
        Assert.Equal("delivered", ack.Status);
        Assert.Null(ack.Code);
        Assert.Equal(Id("1"), ack.Request);
        Assert.Equal("hello", r.Deliver.Text);
        Assert.Contains("\"code\":null", JsonSerializer.Serialize(ack));
        Assert.DoesNotContain("\"at\":", JsonSerializer.Serialize(ack));
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(true, LiteKind.Delivered)]
    [InlineData(false, LiteKind.Refused)]
    [InlineData(false, LiteKind.Pending)]
    [InlineData(false, LiteKind.Queued)]
    [InlineData(false, LiteKind.Unconfirmed)]
    public async Task A_receiver_ack_for_a_delivered_request_serialises_At_and_omits_it_otherwise(bool typed, LiteKind? outcome)
    {
        var delivery = JsonSerializer.SerializeToElement(new { Typed = typed, Code = (string?)null, Outcome = outcome, At = Start })
            .Deserialize<LiteDelivery>()!;
        using var r = new Rig(delivery);
        var json = JsonSerializer.SerializeToElement(await r.Send(r.Request()));
        Assert.Equal(typed, json.TryGetProperty("at", out var at));
        if (typed) { Assert.Equal(Start, at.GetDateTimeOffset()); }
    }

    sealed class Stopped(LiteDelivery? result) : ILiteDeliver, ILiteAttention
    {
        public string? Attention { get; set; } = "lane delivery stopped: journal since 2026-12-01T12:00:00Z";
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) =>
            result is null ? Task.FromException<LiteDelivery>(new IOException("journal append failed")) : Task.FromResult(result);
    }

    // A journal write that fails during admission throws; its deliveryFailed receipt still says delivery stopped.
    [Fact]
    public async Task A_delivery_that_throws_on_a_stopped_host_is_refused_deliveryFailed_with_attention()
    {
        var delivery = new Stopped(null);
        using var r = new Rig(custom: delivery);
        var ack = await r.Send(r.Request());
        Assert.Equal(("refused", LiteReceiver.DeliveryFailed, delivery.Attention), (ack.Status, ack.Code, ack.Attention));
    }

    // Pending sends can spend the rate budget before the pump stops; the rate refusal must not hide the stop.
    [Fact]
    public async Task A_rate_refusal_from_a_stopped_host_still_carries_attention()
    {
        var delivery = new Stopped(new LiteDelivery(false, null) { Outcome = LiteKind.Pending });
        using var r = new Rig(custom: delivery);
        for (var i = 1; i <= RateCap.PerMinute; i++) { await r.Send(r.Request(id: Id(i.ToString()))); }
        var ack = await r.Send(r.Request(id: Id("7")));
        Assert.Equal(("refused", LiteReceiver.Rate, delivery.Attention), (ack.Status, ack.Code, ack.Attention));
    }

    // Audit item 5: the receipt says the receiving host stopped lane delivery, without changing the outcome or its code.
    [Theory]
    [InlineData("delivered", null)]
    [InlineData("pending", "laneQueued")]
    [InlineData("refused", "laneStopped")]
    public async Task A_receipt_from_a_host_that_stopped_lane_delivery_carries_attention_and_its_unchanged_outcome(string status, string? code)
    {
        var result = status switch
        {
            "delivered" => new LiteDelivery(true, null),
            "pending" => new LiteDelivery(false, code) { Outcome = LiteKind.Pending },
            _ => new LiteDelivery(false, code),
        };
        var delivery = new Stopped(result);
        using var r = new Rig(custom: delivery);
        var ack = await r.Send(r.Request());
        Assert.Equal((status, code, delivery.Attention), (ack.Status, ack.Code, ack.Attention));
        Assert.Contains("\"attention\":\"lane delivery stopped: journal since 2026-12-01T12:00:00Z\"", JsonSerializer.Serialize(ack));
        delivery.Attention = null;
        ack = await r.Send(r.Request(id: Id("2")));
        Assert.Equal((status, code, null), (ack.Status, ack.Code, ack.Attention));
        Assert.DoesNotContain("attention", JsonSerializer.Serialize(ack));
    }

    [Fact]
    public async Task A_signed_envelope_from_another_account_is_refused_even_with_a_matching_present_host_channel_key()
    {
        using var r = new Rig();
        r.Channel = r.Channel with { Account = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb" };
        Assert.Null(r.Channel.Untrusted);
        Refused(await r.Send(r.Request()), LiteRefusal.Account);
        Assert.Equal(0, r.Deliver.Calls + r.Receiver.Replays.Count);
    }

    [Fact]
    public async Task Mode_off_answers_off_and_does_no_work()
    {
        using var r = new Rig();
        r.Mode.On = false;
        Refused(await r.Send(r.Request()), LiteReceiver.Off);
        Assert.Contains(r.Log, l => l.EndsWith("cause=Off", StringComparison.Ordinal));
        Assert.Equal(0, r.Deliver.Calls + r.Receiver.Replays.Count);
        Assert.Equal("", (await r.Send(JsonSerializer.SerializeToElement(new[] { 1 }))).Request);
    }

    sealed class Cancelling(CancellationToken? caller = null) : ILiteDeliver
    {
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => throw new OperationCanceledException(caller ?? default);
    }

    [Fact]
    public async Task A_higher_kill_epoch_from_a_present_same_account_host_turns_the_mode_off_before_any_delivery()
    {
        using var stranger = new Rig();
        stranger.Channel = stranger.Channel with { PeerStatic = [.. PeerStatic.Reverse()] };
        Refused(await stranger.Send(stranger.Request(killEpoch: 9)), LiteReceiver.NotPeer);
        stranger.Channel = stranger.Channel with { PeerStatic = PeerStatic, InPresence = false };
        Refused(await stranger.Send(stranger.Request(killEpoch: 9)), LiteReceiver.NotSameAccount);
        Assert.Equal(0, stranger.Mode.Raised);
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request(killEpoch: 7))).Status);
        Assert.Equal(0, r.Mode.Raised);
        Refused(await r.Send(r.Request(id: Id("2"), killEpoch: 9)), LiteReceiver.Off);
        Assert.Equal(9, r.Mode.Raised);
        Assert.Equal(1, r.Deliver.Calls);
    }

    [Fact]
    public async Task An_internal_cancellation_in_delivery_is_a_refusal_not_an_exception()
    {
        using var r = new Rig(custom: new Cancelling());
        Refused(await r.Send(r.Request()), LiteReceiver.DeliveryFailed);
        using var cts = new CancellationTokenSource(); cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => r.Receiver.ReceiveAsync(r.Channel, r.Request(id: Id("2")), cts.Token));
    }

    [Fact]
    public async Task A_peer_that_is_not_a_host_or_not_present_is_not_the_same_account()
    {
        using var r = new Rig();
        r.Channel = r.Channel with { PeerKind = "person" };
        Refused(await r.Send(r.Request()), LiteReceiver.NotSameAccount);
        r.Channel = r.Channel with { PeerKind = "host", InPresence = false };
        Refused(await r.Send(r.Request()), LiteReceiver.NotSameAccount);
        r.Channel = r.Channel with { InPresence = true, Account = "" };
        Refused(await r.Send(r.Request()), LiteReceiver.NotSameAccount);
        Assert.Equal(0, r.Deliver.Calls);
    }

    [Fact]
    public async Task A_static_key_that_does_not_hash_to_the_id_is_not_a_peer_and_no_pin_is_needed()
    {
        using var r = new Rig();
        r.Channel = r.Channel with { PeerStatic = [.. PeerStatic.Reverse()] };
        Refused(await r.Send(r.Request()), LiteReceiver.NotPeer);
        r.Channel = r.Channel with { PeerStatic = null };
        Refused(await r.Send(r.Request()), LiteReceiver.NotPeer);
        Assert.Equal(0, r.Deliver.Calls);
    }

    [Fact]
    public async Task Each_check_failure_has_its_own_code()
    {
        using var r = new Rig();
        Refused(await r.Send(r.Request(point: [1, 2, 3])), Refusal.Point);
        Refused(await r.Send(JsonSerializer.SerializeToElement(new { envelope = "AAAA", text = "x" })), LiteReceiver.Malformed);
        Refused(await r.Send(r.Request(text: "tampered", signedText: "hello")), Refusal.Data);
        Refused(await r.Send(r.Request(machine: new string('9', 32))), LiteReceiver.Sender);
        Refused(await r.Send(r.Request(add: Codec.Base64Url(new byte[32]))), LiteReceiver.AddMismatch);
        Refused(await r.Send(r.Request(target: new string('9', 32))), LiteReceiver.Target);
        Refused(await r.Send(JsonSerializer.SerializeToElement(new { envelope = "AAAA", text = "x", signPoint = "AAAA" })), Refusal.Json);
        Refused(await r.Send(JsonSerializer.SerializeToElement(new { text = "x" })), LiteReceiver.Malformed);
        Refused(await r.Send(JsonSerializer.SerializeToElement(new[] { 1 })), LiteReceiver.Malformed);
        Refused(await r.Send(r.Request(text: new string('a', LiteReceiver.MaxText + 1))), LiteReceiver.Malformed);

        using var other = new Rig();
        Refused(await r.Send(r.Request(id: Id("3"), point: other.Point)), Refusal.Signature);
        var good = r.Request(id: Id("2"));
        r.Time.Advance(TimeSpan.FromSeconds(121));
        Refused(await r.Send(good), Refusal.Lifetime);
        Assert.Equal(0, r.Deliver.Calls + r.Receiver.Replays.Count);
    }

    [Fact]
    public async Task A_repeated_request_id_is_a_replay_until_its_lifetime_passes()
    {
        using var r = new Rig();
        var first = r.Request();
        Assert.Equal("delivered", (await r.Send(first)).Status);
        r.Time.Advance(TimeSpan.FromSeconds(60));
        Refused(await r.Send(first), LiteReceiver.Replay);
        r.Time.Advance(TimeSpan.FromSeconds(91));
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
    }

    [Fact]
    public async Task The_replay_table_is_bounded_and_a_full_one_refuses_as_busy()
    {
        using var r = new Rig();
        for (var i = 0; i < ReplayStore.Max; i++) { Assert.Equal(ReplayStore.Result.Added, r.Receiver.Replays.Add("x/" + i, out _)); }
        Refused(await r.Send(r.Request()), LiteReceiver.Busy);
        Assert.Contains(r.Log, l => l.EndsWith("cause=ReplayFull", StringComparison.Ordinal) && l.Contains(Id("1")));
        r.Time.Advance(TimeSpan.FromSeconds(151));
        Assert.Equal("delivered", (await r.Send(r.Request(id: Id("9")))).Status);
    }

    [Theory]
    [InlineData("notReplyTarget")]
    [InlineData("laneStopped")]
    public async Task Delivery_that_does_not_type_is_refused_with_its_code(string code)
    {
        using var r = new Rig(new LiteDelivery(false, code));
        Refused(await r.Send(r.Request()), code);
        Assert.Equal(new LiteDelivery(false, "notReplyTarget"), await new NoLiteDelivery().DeliverAsync(null!, "x", default));
    }

    [Fact]
    public async Task Refusal_logs_never_copy_message_text_or_an_arbitrary_callback_reason()
    {
        using var r = new Rig(new LiteDelivery(false, "private reason\r\ncause=Off"));
        Refused(await r.Send(r.Request("private message")), "private reason\r\ncause=Off");
        var line = Assert.Single(r.Log);
        Assert.EndsWith("cause=Delivery", line);
        Assert.DoesNotContain("private", line);
        LiteRefusals.Log(r.Log.Add, "bad\r\ntarget", new string('x', 81), LiteRefusalCause.Rate);
        Assert.Equal("lite refused: target=- request=- cause=Rate", r.Log[^1]);
    }

    [Fact]
    public async Task A_pair_is_capped_at_6_a_minute_and_60_an_hour_()
    {
        using var r = new Rig();
        for (var i = 1; i <= 6; i++) { Assert.Equal("delivered", (await r.Send(r.Request(id: Id(i.ToString())))).Status); }
        Refused(await r.Send(r.Request(id: Id("7"))), LiteReceiver.Rate);
        Assert.Contains(r.Log, l => l.EndsWith("cause=Rate", StringComparison.Ordinal) && l.Contains(Id("7")));
        r.Time.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("delivered", (await r.Send(r.Request(id: Id("8")))).Status);
    }
    // #1117: the budget counts deliveries that may have typed. A refusal that typed nothing (busy, notReplyTarget, composerNotEmpty, ...) gives it back,
    // so busy retries cannot lock a pair out with `rate`.
    sealed class Scripted(Func<int, LiteDelivery> next) : ILiteDeliver
    {
        public int Calls;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => Task.FromResult(next(Calls++));
    }
    sealed class Throwing : ILiteDeliver
    {
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => throw new InvalidOperationException("boom");
    }
    [Theory]
    [InlineData("busy")]
    [InlineData("notReplyTarget")]
    [InlineData("composerNotEmpty")]
    public async Task Refusals_that_typed_nothing_never_spend_the_pairs_rate_budget(string code)
    {
        using var r = new Rig(new LiteDelivery(false, code));
        for (var i = 1; i <= RateCap.PerMinute * 3; i++) { Refused(await r.Send(r.Request(id: Id(i.ToString()))), code); }
    }
    [Fact]
    public async Task Busy_refusals_between_deliveries_leave_the_full_budget_for_the_deliveries()
    {
        var deliver = new Scripted(n => n % 2 == 0 ? new LiteDelivery(false, "busy") : new LiteDelivery(true, null));
        using var r = new Rig(custom: deliver);
        var delivered = 0;
        for (var i = 1; i <= RateCap.PerMinute * 2; i++) { var ack = await r.Send(r.Request(id: Id(i.ToString()))); if (ack.Status == "delivered") { delivered++; } else { Refused(ack, "busy"); } }
        Assert.Equal(RateCap.PerMinute, delivered);
        Refused(await r.Send(r.Request(id: Id("99"))), LiteReceiver.Rate); // six deliveries really did fill the minute
        r.Time.Advance(TimeSpan.FromSeconds(61));
        Refused(await r.Send(r.Request(id: Id("100"))), "busy"); // reached and refused by delivery, then refunded
        Assert.Equal("delivered", (await r.Send(r.Request(id: Id("101")))).Status);
    }
    [Theory]
    [InlineData(LiteKind.Unconfirmed)]
    [InlineData(LiteKind.Queued)]
    [InlineData(LiteKind.Pending)]
    public async Task A_delivery_that_may_have_typed_or_was_accepted_keeps_the_budget_spent(LiteKind kind)
    {
        using var r = new Rig(new LiteDelivery(false, null) { Outcome = kind });
        for (var i = 1; i <= RateCap.PerMinute; i++) { Assert.Equal(kind.ToString().ToLowerInvariant(), (await r.Send(r.Request(id: Id(i.ToString())))).Status); }
        Refused(await r.Send(r.Request(id: Id("7"))), LiteReceiver.Rate);
    }
    [Fact]
    public async Task A_delivery_that_throws_may_have_typed_so_it_keeps_the_budget_spent()
    {
        using var r = new Rig(custom: new Throwing());
        for (var i = 1; i <= RateCap.PerMinute; i++) { Refused(await r.Send(r.Request(id: Id(i.ToString()))), LiteReceiver.DeliveryFailed); }
        Refused(await r.Send(r.Request(id: Id("7"))), LiteReceiver.Rate);
    }
    sealed class RefusingQuery(string code = "busy", Task<LiteDelivery>? first = null, Exception? error = null) : ILiteDeliver, ILiteReplayQuery
    {
        public int Offers, Queries;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        { Offers++; return first ?? Task.FromResult(new LiteDelivery(true, null)); }
        public Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        { Queries++; if (error is not null) { throw error; } return Task.FromResult(new LiteDelivery(false, code)); }
    }
    [Fact]
    public async Task A_replay_query_never_spends_and_never_refunds_even_when_it_is_refused()
    {
        using var r = new Rig(custom: new RefusingQuery());
        var first = r.Request(id: Id("1"));
        Assert.Equal("delivered", (await r.Send(first)).Status);             // one hit spent
        for (var i = 0; i < RateCap.PerMinute; i++) { Refused(await r.Send(first), "busy"); }   // replays: refused, and they must not refund that hit
        for (var i = 2; i <= RateCap.PerMinute; i++) { Assert.Equal("delivered", (await r.Send(r.Request(id: Id(i.ToString())))).Status); }
        Refused(await r.Send(r.Request(id: Id("7"))), LiteReceiver.Rate);    // six deliveries in the minute: the seventh is limited
    }
    [Fact]
    public async Task A_result_that_did_not_type_and_carries_no_code_stays_spent()
    {
        using var r = new Rig(new LiteDelivery(false, null));
        for (var i = 1; i <= RateCap.PerMinute; i++) { Refused(await r.Send(r.Request(id: Id(i.ToString()))), LiteReceiver.DeliveryFailed); }
        Refused(await r.Send(r.Request(id: Id("7"))), LiteReceiver.Rate);
    }    [Fact]
    public void A_refund_gives_back_exactly_the_hit_it_was_issued_for_and_a_second_or_stale_refund_is_a_no_op()
    {
        var time = new FakeTimeProvider(Start); var cap = new RateCap(time);
        Assert.True(cap.TryAllow("peer", "a", out var first));
        for (var i = 1; i < RateCap.PerMinute; i++) { Assert.True(cap.TryAllow("peer", "a", out _)); }
        Assert.False(cap.TryAllow("peer", "a", out _));
        cap.Refund("peer", "a", first);
        Assert.True(cap.TryAllow("peer", "a", out _)); Assert.False(cap.TryAllow("peer", "a", out _));
        cap.Refund("peer", "a", first); // already given back: nothing more
        Assert.False(cap.TryAllow("peer", "a", out _));
        cap.Refund("peer", "never-seen", 12345); // an unknown pair or token is ignored
        Assert.True(cap.TryAllow("peer", "never-seen", out _));
    }
    [Fact]
    public void A_refund_removes_the_refused_requests_own_old_hit_not_a_newer_typed_ones_so_the_window_still_holds()
    {
        // R1 starts and is still in flight; five others are accepted and typed 30 s later; R1 is then refused busy and refunded.
        // Its own hit (t=0) must go. Dropping the newest hit instead leaves t=0 behind, it expires first, and a 7th typed send gets in.
        var time = new FakeTimeProvider(Start); var cap = new RateCap(time);
        Assert.True(cap.TryAllow("peer", "a", out var r1));
        time.Advance(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 5; i++) { Assert.True(cap.TryAllow("peer", "a", out _)); }
        time.Advance(TimeSpan.FromSeconds(1));
        cap.Refund("peer", "a", r1);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(cap.TryAllow("peer", "a", out _));   // the sixth typed send in the minute
        time.Advance(TimeSpan.FromSeconds(29));          // t=61: R1's own old hit would have expired by now
        Assert.False(cap.TryAllow("peer", "a", out _));  // six typed sends in the last minute: the seventh is refused
    }
    [Fact]
    public void A_refund_after_its_hit_was_pruned_is_a_no_op_and_takes_nothing_else()
    {
        var time = new FakeTimeProvider(Start); var cap = new RateCap(time);
        Assert.True(cap.TryAllow("peer", "a", out var old));
        time.Advance(TimeSpan.FromHours(2));
        for (var i = 0; i < RateCap.PerMinute; i++) { Assert.True(cap.TryAllow("peer", "a", out _)); }
        cap.Refund("peer", "a", old);
        Assert.False(cap.TryAllow("peer", "a", out _));
    }
    sealed class Gated(Func<int, Task<LiteDelivery>> next) : ILiteDeliver
    {
        public int Calls;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => next(Calls++);
    }
    [Fact]
    public async Task An_in_flight_refusal_gives_back_its_own_old_hit_so_the_seventh_typed_send_in_a_minute_is_still_rate_limited()
    {
        var gate = new TaskCompletionSource<LiteDelivery>();
        using var r = new Rig(custom: new Gated(n => n == 0 ? gate.Task : Task.FromResult(new LiteDelivery(true, null))));
        var first = r.Send(r.Request(id: Id("1")));                 // in flight, holding the t=0 hit
        r.Time.Advance(TimeSpan.FromSeconds(30));
        for (var i = 2; i <= 6; i++) { Assert.Equal("delivered", (await r.Send(r.Request(id: Id(i.ToString())))).Status); }
        r.Time.Advance(TimeSpan.FromSeconds(1));
        gate.SetResult(new LiteDelivery(false, "busy"));
        Refused(await first, "busy");
        r.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal("delivered", (await r.Send(r.Request(id: Id("7")))).Status);   // sixth typed in the minute
        r.Time.Advance(TimeSpan.FromSeconds(29));                                    // t=61
        Refused(await r.Send(r.Request(id: Id("8"))), LiteReceiver.Rate);            // the seventh is refused
    }    [Fact]
    public void The_hourly_cap_holds_and_one_peer_cannot_fill_the_table_or_reset_an_active_pair()
    {
        var time = new FakeTimeProvider(Start); var cap = new RateCap(time);
        for (var i = 0; i < RateCap.PerHour; i++) { Assert.True(cap.Allow("peer", "a")); time.Advance(TimeSpan.FromSeconds(20)); }
        Assert.False(cap.Allow("peer", "a"));
        for (var i = 0; i < RateCap.MaxPerPeer * 2; i++) { cap.Allow("greedy", "g" + i); }
        Assert.False(cap.Allow("greedy", "more")); Assert.True(cap.Allow("other", "o")); Assert.False(cap.Allow("peer", "a"));
    }

    [Fact]
    public void An_active_pair_with_an_old_first_hit_is_not_evicted_and_reset()
    {
        var time = new FakeTimeProvider(Start); var cap = new RateCap(time);
        Assert.True(cap.Allow("peer", "a")); time.Advance(TimeSpan.FromMinutes(50));
        for (var i = 0; i < RateCap.PerHour - 1; i++) { Assert.True(cap.Allow("peer", "a")); time.Advance(TimeSpan.FromSeconds(10)); }
        time.Advance(TimeSpan.FromMinutes(1));
        for (var i = 0; i < RateCap.MaxPerPeer; i++) { cap.Allow("peer", "f" + i); }
        Assert.True(cap.Allow("peer", "a")); Assert.False(cap.Allow("peer", "a"));
    }
    [Fact]
    public async Task Refusals_before_verification_echo_no_request_id_and_later_ones_do()
    {
        using var r = new Rig(); Assert.Equal("", (await r.Send(r.Request(text: "tampered", signedText: "hello"))).Request);
        Assert.Equal(Id("1"), (await r.Send(r.Request(target: new string('9', 32)))).Request);
    }

    sealed class ReceiptGated : ILiteDeliver
    {
        public readonly TaskCompletionSource<LiteDelivery> Gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Calls;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) { Calls++; return Gate.Task; }
    }

    // A refusal answers its own status (#3891), so a sender never reads an older receiver's may-have-typed refusal as refused.
    static void Receipt(LiteAck ack, string outcome, string request)
    {
        var refused = outcome.StartsWith("refused:", StringComparison.Ordinal);
        Assert.Equal(refused ? "receipt-refused" : "receipt", ack.Status);
        Assert.Equal(refused ? outcome["refused:".Length..] : outcome, ack.Code);
        Assert.Equal(request, ack.Request);
        Assert.Equal(7, ack.KillEpoch);
    }

    [Fact]
    public async Task A_probe_of_a_delivered_request_answers_its_outcome_and_types_nothing()
    {
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
        Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
        Assert.Equal(1, r.Deliver.Calls);
    }

    // A restart forgets receiver history; a refusal before reading lane history refunds rate, but cannot certify the first attempt.
    [Theory, InlineData("laneStopped"), InlineData("busy")]
    public async Task A_restart_reoffer_refused_before_lane_history_was_read_leaves_the_receipt_unconfirmed(string code)
    {
        using var r = new Rig(custom: new RefusingQuery(first: Task.FromResult(new LiteDelivery(false, code))));
        for (var i = 1; i <= RateCap.PerMinute + 1; i++) { Refused(await r.Send(r.Request(id: Id(i.ToString()))), code); }
        Receipt(await r.Send(r.Probe(id: Id("1"))), "unconfirmed", Id("1"));
    }

    sealed class OverlappingReceipt(Task<LiteDelivery> older, bool replay) : ILiteDeliver, ILiteReplayQuery
    {
        int queries;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) =>
            replay ? Task.FromResult(new LiteDelivery(false, null) { Outcome = LiteKind.Pending }) : older;
        public Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) =>
            replay && ++queries == 1 ? older : Task.FromResult(new LiteDelivery(true, null));
    }

    [Theory]
    [InlineData(false, LiteKind.Pending)]
    [InlineData(false, LiteKind.Queued)]
    [InlineData(false, LiteKind.Unconfirmed)]
    [InlineData(true, LiteKind.Pending)]
    [InlineData(true, LiteKind.Queued)]
    [InlineData(true, LiteKind.Unconfirmed)]
    public async Task An_older_delivery_or_replay_result_cannot_overwrite_a_delivered_receipt(bool replay, LiteKind stale)
    {
        var older = new TaskCompletionSource<LiteDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var r = new Rig(custom: new OverlappingReceipt(older.Task, replay));
        var request = r.Request();
        if (replay) { Assert.Equal("pending", (await r.Send(request)).Status); }
        var pending = r.Send(request);
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.Equal("delivered", (await r.Send(request)).Status);
            Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
        }
        finally { older.SetResult(new LiteDelivery(false, null) { Outcome = stale }); await pending; }
        Assert.Equal(stale.ToString().ToLowerInvariant(), (await pending).Status);
        Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
    }

    sealed class ReusedReceipt(Task<LiteDelivery> older, Task<LiteDelivery> replacement, bool replay) : ILiteDeliver, ILiteReplayQuery
    {
        int offers;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) =>
            ++offers == 1 ? replay ? Task.FromResult(new LiteDelivery(false, null) { Outcome = LiteKind.Pending }) : older : replacement;
        public Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => older;
    }

    [Theory]
    [InlineData(false, "delivered", "agent-a1")]
    [InlineData(true, "delivered", "agent-a1")]
    [InlineData(false, "delivered", "agent-c3")]
    [InlineData(true, "pending", "agent-a1")]
    [InlineData(false, "failed", "agent-a1")]
    [InlineData(false, "cancelled", "agent-a1")]
    public async Task An_expired_delivery_or_replay_cannot_record_an_outcome_for_a_reused_request_id(bool replay, string outcome, string session)
    {
        var older = new TaskCompletionSource<LiteDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacement = new TaskCompletionSource<LiteDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var r = new Rig(custom: new ReusedReceipt(older.Task, replacement.Task, replay));
        using var cancel = new CancellationTokenSource();
        var request = r.Request();
        if (replay) { Assert.Equal("pending", (await r.Send(request)).Status); }
        var pending = r.Receiver.ReceiveAsync(r.Channel, request, cancel.Token);
        r.Time.Advance(ReplayStore.Lifetime + TimeSpan.FromSeconds(1));
        var current = r.Send(r.Request(text: "replacement", session: session));
        try
        {
            Assert.False(pending.IsCompleted);
            Assert.False(current.IsCompleted);
            Receipt(await r.Send(r.Probe(session: session)), "in-flight", Id("1"));
            if (outcome == "cancelled") { cancel.Cancel(); older.SetCanceled(cancel.Token); }
            else if (outcome == "failed") { older.SetException(new InvalidOperationException("boom")); }
            else { older.SetResult(outcome == "delivered" ? new LiteDelivery(true, null) : new LiteDelivery(false, null) { Outcome = LiteKind.Pending }); }
            if (outcome == "cancelled") { await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending); }
            else { await pending; }
            Receipt(await r.Send(r.Probe(session: session)), "in-flight", Id("1"));
            if (session != "agent-a1") { Assert.Equal("unknown", (await r.Send(r.Probe())).Status); }
        }
        finally
        {
            older.TrySetResult(new LiteDelivery(true, null));
            replacement.SetResult(new LiteDelivery(false, "busy") { Outcome = LiteKind.Refused });
            await current;
        }
        Refused(await current, "busy");
        Receipt(await r.Send(r.Probe(session: session)), "refused:busy", Id("1"));
    }

    [Theory]
    [InlineData(LiteReceiver.Replay)]
    [InlineData(LiteReceiver.Busy)]
    public async Task A_refused_reoffer_preserves_the_first_delivered_receipt(string code)
    {
        var delivery = new RefusingQuery(code);
        using var r = new Rig(custom: delivery);
        var request = r.Request();
        Assert.Equal("delivered", (await r.Send(request)).Status);
        Refused(await r.Send(request), code);
        Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
        Assert.Equal((1, 1), (delivery.Offers, delivery.Queries));
    }

    [Fact]
    public async Task A_refused_reoffer_preserves_the_in_flight_receipt_until_the_first_attempt_finishes()
    {
        var gate = new TaskCompletionSource<LiteDelivery>(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivery = new RefusingQuery(LiteReceiver.Replay, gate.Task);
        using var r = new Rig(custom: delivery);
        var request = r.Request();
        var first = r.Send(request);
        try
        {
            Receipt(await r.Send(r.Probe()), "in-flight", Id("1"));
            Refused(await r.Send(request), LiteReceiver.Replay);
            Receipt(await r.Send(r.Probe()), "in-flight", Id("1"));
        }
        finally { gate.SetResult(new LiteDelivery(true, null)); await first; }
        Assert.Equal("delivered", (await first).Status);
        Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
        Assert.Equal((1, 1), (delivery.Offers, delivery.Queries));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_replay_query_preserves_the_first_delivered_receipt(bool cancelled)
    {
        var delivery = new RefusingQuery(error: cancelled ? new OperationCanceledException() : new InvalidOperationException("boom"));
        using var r = new Rig(custom: delivery);
        var request = r.Request();
        Assert.Equal("delivered", (await r.Send(request)).Status);
        using var cancel = new CancellationTokenSource();
        if (cancelled)
        {
            cancel.Cancel();
            await Assert.ThrowsAsync<OperationCanceledException>(() => r.Receiver.ReceiveAsync(r.Channel, request, cancel.Token));
        }
        else { Refused(await r.Send(request), LiteReceiver.DeliveryFailed); }
        Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
        Assert.Equal((1, 1), (delivery.Offers, delivery.Queries));
    }

    // A durable lane that answers delivered for any id it is asked about.
    sealed class DeliveredHistory : ILiteDeliver, ILiteReplayQuery
    {
        public int Offers, Queries;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        { Offers++; return Task.FromResult(new LiteDelivery(false, null) { Outcome = LiteKind.Pending }); }
        public Task<LiteDelivery> QueryAsync(VerifiedEnvelope envelope, string text, CancellationToken ct)
        { Queries++; return Task.FromResult(new LiteDelivery(true, null)); }
    }

    [Theory]
    [InlineData("agent-c3", "hello")]
    [InlineData("agent-a1", "changed")]
    public async Task A_reused_id_from_another_sender_or_with_other_text_is_refused_and_leaves_the_first_receipt(string session, string text)
    {
        var delivery = new DeliveredHistory();
        using var r = new Rig(custom: delivery);
        Assert.Equal("pending", (await r.Send(r.Request())).Status);
        var before = await r.Send(r.Probe());
        Refused(await r.Send(r.Request(text: text, session: session)), LiteReceiver.Replay);
        var after = await r.Send(r.Probe());
        Receipt(after, "pending", Id("1"));
        Assert.NotNull(after.DataSha256);
        Assert.Equal(before.DataSha256, after.DataSha256);
        if (session != "agent-a1") { Assert.Equal("unknown", (await r.Send(r.Probe(session: session))).Status); }
        Assert.Equal((1, 0), (delivery.Offers, delivery.Queries));
    }

    [Theory]
    [InlineData("busy")]
    [InlineData("composerNotEmpty")]
    [InlineData("noSuchSession")]
    public async Task A_probe_of_a_refused_request_answers_the_refusal_code(string code)
    {
        using var r = new Rig(new LiteDelivery(false, code));
        Assert.Equal("refused", (await r.Send(r.Request())).Status);
        Receipt(await r.Send(r.Probe()), "refused:" + code, Id("1"));
        Assert.Equal(1, r.Deliver.Calls);
    }

    [Fact]
    public async Task A_probe_of_a_request_still_being_delivered_answers_in_flight_then_the_outcome()
    {
        var gated = new ReceiptGated();
        using var r = new Rig(custom: gated);
        var first = r.Send(r.Request());
        Receipt(await r.Send(r.Probe()), "in-flight", Id("1"));
        gated.Gate.SetResult(new LiteDelivery(true, null));
        Assert.Equal("delivered", (await first).Status);
        Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
        Assert.Equal(1, gated.Calls);
    }

    [Theory]
    [InlineData(LiteKind.Pending)]
    [InlineData(LiteKind.Queued)]
    [InlineData(LiteKind.Unconfirmed)]
    public async Task A_probe_of_a_lane_request_answers_its_state_without_a_delivery_detail_suffix(LiteKind kind)
    {
        using var r = new Rig(new LiteDelivery(false, "detail") { Outcome = kind });
        var state = kind.ToString().ToLowerInvariant();
        Assert.Equal(state, (await r.Send(r.Request())).Status);
        Receipt(await r.Send(r.Probe()), state, Id("1"));
    }

    [Fact]
    public async Task A_probe_of_an_id_never_seen_answers_unknown_types_nothing_and_does_not_use_the_id_up()
    {
        using var r = new Rig();
        var ack = await r.Send(r.Probe(Id("9")));
        Assert.Equal("unknown", ack.Status);
        Assert.Null(ack.Code);
        Assert.Equal(Id("9"), ack.Request);
        Assert.Equal(0, r.Deliver.Calls);
        Assert.Equal("delivered", (await r.Send(r.Request(id: Id("9")))).Status);
    }

    [Fact]
    public async Task Only_the_peer_that_made_a_request_can_read_its_outcome()
    {
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
        byte[] other = [.. Enumerable.Range(40, 32).Select(i => (byte)i)];
        r.Channel = new LiteChannel(Wire.DeviceId(other), "host", other, Self, Account, true);
        Assert.Equal("unknown", (await r.Send(r.Probe(peerStatic: other))).Status);
    }

    [Fact]
    public async Task A_probe_after_the_replay_memory_expired_answers_unknown()
    {
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
        r.Time.Advance(ReplayStore.Lifetime + TimeSpan.FromSeconds(1));
        Assert.Equal("unknown", (await r.Send(r.Probe())).Status);
    }

    [Fact]
    public async Task A_probe_keeps_every_gate_off_an_untrusted_channel_and_data_that_is_not_empty()
    {
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
        Refused(await r.Send(r.Probe(text: "x")), LiteReceiver.Malformed);
        r.Channel = r.Channel with { InPresence = false };
        Refused(await r.Send(r.Probe()), LiteReceiver.NotSameAccount);
        r.Channel = r.Channel with { InPresence = true };
        r.Mode.On = false;
        Refused(await r.Send(r.Probe()), LiteReceiver.Off);
    }

    [Fact]
    public async Task Probes_of_one_request_are_rate_limited_without_spending_the_pairs_delivery_budget()
    {
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
        for (var i = 0; i < RateCap.PerMinute; i++) { Assert.Equal("receipt", (await r.Send(r.Probe())).Status); }
        Refused(await r.Send(r.Probe()), LiteReceiver.Rate);
        Assert.Equal("delivered", (await r.Send(r.Request(id: Id("2")))).Status);
    }

    [Fact]
    public async Task Filling_the_probe_budget_cannot_exhaust_delivery_pair_capacity()
    {
        using var r = new Rig();
        for (var i = 1; i <= RateCap.MaxPerPeer; i++) { Assert.Equal("unknown", (await r.Send(r.Probe(Id(i.ToString())))).Status); }
        Refused(await r.Send(r.Probe(Id("99"))), LiteReceiver.Rate);
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
    }

    sealed class ReceiptThrowing(Exception error) : ILiteDeliver
    {
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => throw error;
    }

    sealed class Waiting : ILiteDeliver
    {
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) => Task.Delay(Timeout.Infinite, ct).ContinueWith<LiteDelivery>(_ => throw new InvalidOperationException(), ct);
    }

    [Fact]
    public async Task Another_session_on_the_same_host_cannot_read_a_requests_outcome()
    {
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
        Assert.Equal("unknown", (await r.Send(r.Probe(session: "agent-c3"))).Status);
        Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
    }

    [Fact]
    public async Task A_delivery_that_throws_is_journaled_unconfirmed_never_refused()
    {
        using var r = new Rig(custom: new ReceiptThrowing(new InvalidOperationException("boom")));
        Refused(await r.Send(r.Request()), LiteReceiver.DeliveryFailed);
        Receipt(await r.Send(r.Probe()), "unconfirmed", Id("1"));
    }

    [Fact]
    public async Task A_delivery_cancelled_part_way_is_journaled_unconfirmed()
    {
        using var r = new Rig(custom: new Waiting());
        using var cancel = new CancellationTokenSource();
        var pending = r.Receiver.ReceiveAsync(r.Channel, r.Request(), cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Receipt(await r.Send(r.Probe()), "unconfirmed", Id("1"));
    }

    [Fact]
    public async Task A_tampered_probe_action_fails_its_signature_and_a_reply_is_never_taken_for_a_probe()
    {
        using var r = new Rig();
        Assert.Equal("delivered", (await r.Send(r.Request())).Status);
        var probe = r.Probe();
        Assert.True(Codec.TryBase64Url(probe.GetProperty("envelope").GetString()!, out var raw));
        var envelope = System.Text.Json.Nodes.JsonNode.Parse(raw)!.AsObject();
        Assert.True(Codec.TryBase64Url((string)envelope["body"]!, out var body));
        envelope["body"] = Codec.Base64Url(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(body).Replace("session.read", "session.reply", StringComparison.Ordinal)));
        var tampered = JsonSerializer.SerializeToElement(new { envelope = Codec.Base64Url(Encoding.UTF8.GetBytes(envelope.ToJsonString())), text = "", killEpoch = 0, signPoint = probe.GetProperty("signPoint").GetString() });
        Refused(await r.Send(tampered), Refusal.Signature);
        Assert.Equal(1, r.Deliver.Calls);
    }

    // u69 PR2b: a long send's blob, fetched by the receiver.
    sealed class Blobs(byte[] bytes) : AgentBridge.Host.Delivery.Staging.IBlobSource
    {
        public long MaxBytes => LongMessages.MaxBytes;
        public readonly List<string> Fetched = [], Forgotten = [];
        public async Task FetchAsync(AgentBridge.Protocol.BlobRef blob, long size, Stream output, Action<long> progress, CancellationToken ct)
        { Fetched.Add(blob.Id); await output.WriteAsync(bytes, ct); }
        public Task ForgetAsync(AgentBridge.Protocol.BlobRef blob) { Forgotten.Add(blob.Id); return Task.CompletedTask; }
    }

    static string LongFolder() => Path.Combine(Path.GetTempPath(), "ab-long-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task A_long_send_is_queued_then_fetched_saved_with_its_header_and_delivered_as_a_note_and_its_blob_forgotten()
    {
        var folder = LongFolder();
        try
        {
            var text = new string('x', 5000) + " é";
            var blobs = new Blobs(Encoding.UTF8.GetBytes(text));
            using var r = new Rig(blobs: blobs, longMessages: folder);
            var ack = await r.Send(r.LongRequest(Encoding.UTF8.GetBytes(text)));
            Assert.Equal(("queued", LiteReceiver.BlobFetching, Id("1")), (ack.Status, ack.Code, ack.Request));
            await r.Receiver.LastBlobWork;
            Assert.Equal(["ticket-1"], blobs.Forgotten);
            Assert.Equal(1, r.Deliver.Calls);
            var saved = Assert.Single(Directory.GetFiles(folder, "*.md"));
            Assert.Equal(LongMessages.Note(saved, text.Length), r.Deliver.Text);
            Assert.Equal(LongMessages.Header(Self + "/agent-b2") + text, File.ReadAllText(saved));
            Assert.Empty(Directory.GetFiles(folder, "*.part"));
            Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
            // A repeat is never fetched again.
            Refused(await r.Send(r.LongRequest(Encoding.UTF8.GetBytes(text))), LiteReceiver.Replay);
            Assert.Single(blobs.Fetched);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public async Task A_long_send_whose_blob_is_not_the_signed_text_delivers_nothing_and_still_forgets_the_blob()
    {
        var folder = LongFolder();
        try
        {
            var signed = Encoding.UTF8.GetBytes(new string('x', 5000));
            var blobs = new Blobs(Encoding.UTF8.GetBytes(new string('y', 5000)));
            using var r = new Rig(blobs: blobs, longMessages: folder);
            Assert.Equal("queued", (await r.Send(r.LongRequest(signed))).Status);
            await r.Receiver.LastBlobWork;
            Assert.Equal(0, r.Deliver.Calls);
            Assert.Equal(["ticket-1"], blobs.Forgotten);
            Assert.Empty(Directory.GetFiles(folder));
            Receipt(await r.Send(r.Probe()), "refused:" + LiteReceiver.BlobFailed, Id("1"));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public async Task A_long_send_is_refused_with_its_own_codes_never_plain_malformed()
    {
        var signed = Encoding.UTF8.GetBytes(new string('x', 5000));
        using (var r = new Rig())
        {
            var ack = await r.Send(r.LongRequest(signed));
            Refused(ack, LiteReceiver.BlobUnavailable);
            Assert.Equal(Id("1"), ack.Request);
        }
        var folder = LongFolder();
        try
        {
            using var r = new Rig(blobs: new Blobs(signed), longMessages: folder);
            var bad = await r.Send(r.LongRequest(signed, blob: new { id = "ticket-1", key = "short", size = signed.Length, sha256 = Codec.Base64Url(SHA256.HashData(signed)) }));
            Refused(bad, LiteReceiver.BlobMalformed);
            Assert.Equal(Id("1"), bad.Request);
            // The blob claims other text than the envelope signed.
            Refused(await r.Send(r.LongRequest(signed, id: Id("2"), blobSha: Codec.Base64Url(new byte[32]))), Refusal.Data);
            Assert.Equal(0, r.Deliver.Calls);
            // Text still goes as text.
            Assert.Equal("delivered", (await r.Send(r.Request(id: Id("3")))).Status);
            Assert.Equal("hello", r.Deliver.Text);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    sealed class HeldBlobs(byte[] bytes) : AgentBridge.Host.Delivery.Staging.IBlobSource
    {
        public long MaxBytes => LongMessages.MaxBytes;
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Forgotten, Starts;
        public async Task FetchAsync(AgentBridge.Protocol.BlobRef blob, long size, Stream output, Action<long> progress, CancellationToken ct)
        { Interlocked.Increment(ref Starts); Started.TrySetResult(); await Release.Task.WaitAsync(ct); await output.WriteAsync(bytes, ct); }
        public Task ForgetAsync(AgentBridge.Protocol.BlobRef blob) { Interlocked.Increment(ref Forgotten); return Task.CompletedTask; }
    }

    [Fact]
    public async Task A_long_send_over_the_fetch_cap_is_refused_blob_unavailable_before_it_is_queued()
    {
        var folder = LongFolder();
        try
        {
            var signed = Encoding.UTF8.GetBytes(new string('x', 5000));
            var blobs = new HeldBlobs(signed);
            var claims = 0;
            // On the real clock: staging sweeps by the host's clock, and a fixed future one would sweep a concurrent fetch's part file.
            using var r = new Rig(blobs: blobs, longMessages: folder, claimReply: (_, _, _) => { claims++; return null; }, start: DateTimeOffset.UtcNow);
            for (var i = 1; i <= LiteReceiver.MaxBlobFetches; i++)
            { Assert.Equal("queued", (await r.Send(r.LongRequest(signed, id: Id(i.ToString())))).Status); }
            // Over the cap, a reply's marker is not spent.
            var over = await r.Send(ReplyTo(r.LongRequest(signed, id: Id("9")), Guid.NewGuid()));
            Refused(over, LiteReceiver.BlobUnavailable);
            Assert.Equal(Id("9"), over.Request);
            Assert.Equal(0, claims);
            blobs.Release.SetResult();
            var until = DateTime.UtcNow.AddSeconds(10);
            while (r.Receiver.BlobFetchesInFlight > 0 && DateTime.UtcNow < until) { await Task.Delay(20); }
            Assert.Equal(0, r.Receiver.BlobFetchesInFlight);
            Assert.Equal(LiteReceiver.MaxBlobFetches, blobs.Forgotten);
            // A slot is free again once a fetch ends.
            Assert.Equal("queued", (await r.Send(r.LongRequest(signed, id: Id("8")))).Status);
            await r.Receiver.LastBlobWork;
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    // #7568: an accepted long send is saved before it is answered queued, so a host restarted mid-fetch resumes it, checked again.
    static string[] Jobs(string folder) { var d = Path.Combine(folder, LiteReceiver.JobsFolderName); return Directory.Exists(d) ? Directory.GetFiles(d, "*.json") : []; }

    [Fact]
    public async Task A_long_send_is_saved_before_it_is_queued_and_a_restarted_host_resumes_and_delivers_it_once()
    {
        var folder = LongFolder();
        HeldBlobs? held = null;
        try
        {
            var text = new string('x', 5000);
            var signed = Encoding.UTF8.GetBytes(text);
            held = new HeldBlobs(signed);
            using var before = new Rig(blobs: held, longMessages: folder);
            Assert.Equal("queued", (await before.Send(before.LongRequest(signed))).Status);
            await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Single(Jobs(folder));
            // The host stops mid-fetch; a new one, long after the envelope's own lifetime, resumes the saved send.
            var blobs = new Blobs(signed);
            using var after = new Rig(blobs: blobs, longMessages: folder);
            after.Time.Advance(TimeSpan.FromHours(1));
            Assert.Equal(1, after.Receiver.ResumeLongSends());
            await after.Receiver.LastBlobWork;
            Assert.Equal(1, after.Deliver.Calls);
            Assert.Equal(LongMessages.Note(Assert.Single(Directory.GetFiles(folder, "*.md")), text.Length), after.Deliver.Text);
            Assert.Equal(["ticket-1"], blobs.Forgotten);
            Assert.Empty(Jobs(folder));
            Assert.Equal(0, after.Receiver.ResumeLongSends());
            held.Release.SetException(new IOException("the old host is gone"));
            await before.Receiver.LastBlobWork;
            Assert.Equal(0, before.Deliver.Calls);
        }
        finally
        {
            held?.Release.TrySetException(new IOException("the old host is gone"));
            await Task.Delay(200);
            if (Directory.Exists(folder)) { Directory.Delete(folder, true); }
        }
    }

    [Fact]
    public async Task A_long_send_whose_job_can_be_neither_marked_delivering_nor_removed_is_not_typed()
    {
        var folder = LongFolder();
        HeldBlobs? held = null;
        try
        {
            var signed = Encoding.UTF8.GetBytes(new string('x', 5000));
            held = new HeldBlobs(signed);
            using var r = new Rig(blobs: held, longMessages: folder, start: DateTimeOffset.UtcNow);
            Assert.Equal("queued", (await r.Send(r.LongRequest(signed))).Status);
            await held.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using (new FileStream(Assert.Single(Jobs(folder)), FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                held.Release.SetResult();
                await r.Receiver.LastBlobWork;
            }
            Assert.Equal(0, r.Deliver.Calls);
            Assert.Equal(1, held.Forgotten);
            lock (r.Log) { Assert.Contains(r.Log, l => l.Contains("could not be marked delivering", StringComparison.Ordinal)); }
            // Finished, it is never resumed; once let go its file is removed.
            Assert.Equal(0, r.Receiver.ResumeLongSends());
            Assert.Empty(Jobs(folder));
            Assert.Equal(1, held.Starts);
        }
        finally
        {
            held?.Release.TrySetResult();
            if (Directory.Exists(folder)) { Directory.Delete(folder, true); }
        }
    }

    sealed class FlakyBlobs(byte[] bytes, int failures, Func<Exception>? failure = null) : AgentBridge.Host.Delivery.Staging.IBlobSource
    {
        public long MaxBytes => LongMessages.MaxBytes;
        public int Fetches, Forgotten;
        public async Task FetchAsync(AgentBridge.Protocol.BlobRef blob, long size, Stream output, Action<long> progress, CancellationToken ct)
        { if (++Fetches <= failures) { throw failure?.Invoke() ?? new IOException("the host is not connected to the relay"); } await output.WriteAsync(bytes, ct); }
        public Task ForgetAsync(AgentBridge.Protocol.BlobRef blob) { Forgotten++; return Task.CompletedTask; }
    }

    static async Task Until(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) { await Task.Delay(20); }
        Assert.True(done());
    }

    // #7568 review: an interrupted fetch is tried again on a timer, not only on a new relay connection; the relay's "unavailable" is
    // worth trying again, its other refusals are not.
    [Fact]
    public async Task An_interrupted_fetch_is_tried_again_after_its_delay_and_a_relay_unavailable_is_worth_trying_again()
    {
        var folder = LongFolder();
        try
        {
            var signed = Encoding.UTF8.GetBytes(new string('x', 5000));
            var flaky = new FlakyBlobs(signed, 1, () => new BlobRefusedException("unavailable"));
            using var r = new Rig(blobs: flaky, longMessages: folder);
            Assert.Equal("queued", (await r.Send(r.LongRequest(signed))).Status);
            await r.Receiver.LastBlobWork;
            Assert.Equal((1, 0, 0), (flaky.Fetches, flaky.Forgotten, r.Deliver.Calls));
            r.Time.Advance(LiteReceiver.RetryDelay(1));
            await Until(() => Volatile.Read(ref r.Deliver.Calls) == 1);
            await r.Receiver.LastBlobWork;
            Assert.Equal((2, 1), (flaky.Fetches, flaky.Forgotten));
            Assert.Empty(Jobs(folder));

            var gone = new FlakyBlobs(signed, 1, () => new BlobRefusedException("not-found"));
            using var g = new Rig(blobs: gone, longMessages: folder);
            Assert.Equal("queued", (await g.Send(g.LongRequest(signed))).Status);
            await g.Receiver.LastBlobWork;
            Assert.Equal((1, 1, 0), (gone.Fetches, gone.Forgotten, g.Deliver.Calls));
            Assert.Empty(Jobs(folder));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    sealed class CountingDeliver : ILiteDeliver
    {
        public int Calls;
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) { Interlocked.Increment(ref Calls); return Task.FromResult(new LiteDelivery(true, null)); }
    }

    [Fact]
    public async Task Resumed_long_sends_share_the_fetch_slots_and_the_rest_wait_saved_for_one()
    {
        var folder = LongFolder();
        HeldBlobs? first = null, second = null;
        try
        {
            var signed = Encoding.UTF8.GetBytes(new string('x', 5000));
            first = new HeldBlobs(signed);
            second = new HeldBlobs(signed);
            // On the real clock, as in the cap test above.
            var now = DateTimeOffset.UtcNow;
            using var a = new Rig(blobs: first, longMessages: folder, start: now);
            using var b = new Rig(blobs: second, longMessages: folder, start: now);
            foreach (var (rig, id) in new[] { (a, "1"), (a, "2"), (b, "3"), (b, "4") }) { Assert.Equal("queued", (await rig.Send(rig.LongRequest(signed, id: Id(id)))).Status); }
            await Until(() => Volatile.Read(ref first.Starts) == 2 && Volatile.Read(ref second.Starts) == 2);
            Assert.Equal(4, Jobs(folder).Length);
            var held = new HeldBlobs(signed);
            var typed = new CountingDeliver();
            using var after = new Rig(custom: typed, blobs: held, longMessages: folder, start: now);
            Assert.Equal(LiteReceiver.MaxBlobFetches, after.Receiver.ResumeLongSends());
            held.Release.SetResult();
            await Until(() => Volatile.Read(ref typed.Calls) == 4 && Jobs(folder).Length == 0);
        }
        finally
        {
            first?.Release.TrySetException(new IOException("the old host is gone"));
            second?.Release.TrySetException(new IOException("the old host is gone"));
            await Task.Delay(200);
            if (Directory.Exists(folder)) { Directory.Delete(folder, true); }
        }
    }

    [Fact]
    public async Task A_long_send_whose_fetch_is_interrupted_keeps_its_blob_for_the_next_connection_and_gives_up_after_its_attempts()
    {
        var folder = LongFolder();
        try
        {
            var signed = Encoding.UTF8.GetBytes(new string('x', 5000));
            var flaky = new FlakyBlobs(signed, 1);
            using (var r = new Rig(blobs: flaky, longMessages: folder))
            {
                Assert.Equal("queued", (await r.Send(r.LongRequest(signed))).Status);
                await r.Receiver.LastBlobWork;
                Assert.Equal((0, 0), (r.Deliver.Calls, flaky.Forgotten));
                Assert.Single(Jobs(folder));
                Assert.Equal(1, r.Receiver.ResumeLongSends());
                await r.Receiver.LastBlobWork;
                Assert.Equal((1, 1), (r.Deliver.Calls, flaky.Forgotten));
                Assert.Empty(Jobs(folder));
                Receipt(await r.Send(r.Probe()), "delivered", Id("1"));
            }
            var down = new FlakyBlobs(signed, int.MaxValue);
            using (var r = new Rig(blobs: down, longMessages: folder))
            {
                Assert.Equal("queued", (await r.Send(r.LongRequest(signed, id: Id("2")))).Status);
                for (var i = 1; i < LiteReceiver.MaxJobAttempts; i++) { await r.Receiver.LastBlobWork; Assert.Equal(1, r.Receiver.ResumeLongSends()); }
                await r.Receiver.LastBlobWork;
                Assert.Equal((LiteReceiver.MaxJobAttempts, 1, 0), (down.Fetches, down.Forgotten, r.Deliver.Calls));
                Assert.Empty(Jobs(folder));
                Receipt(await r.Send(r.Probe(id: Id("2"))), "refused:" + LiteReceiver.BlobFailed, Id("2"));
            }
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    sealed class HeldDeliver : ILiteDeliver
    {
        public readonly TaskCompletionSource<LiteDelivery> Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LiteDelivery> DeliverAsync(VerifiedEnvelope envelope, string text, CancellationToken ct) { Started.TrySetResult(); return Release.Task; }
    }

    [Fact]
    public async Task A_long_send_saved_while_it_was_delivering_is_never_delivered_again_and_one_refused_its_reply_is_not_kept()
    {
        var folder = LongFolder();
        try
        {
            var signed = Encoding.UTF8.GetBytes(new string('x', 5000));
            var typing = new HeldDeliver();
            using var before = new Rig(custom: typing, blobs: new Blobs(signed), longMessages: folder);
            Assert.Equal("queued", (await before.Send(before.LongRequest(signed))).Status);
            await typing.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var blobs = new Blobs(signed);
            using var after = new Rig(blobs: blobs, longMessages: folder);
            Assert.Equal(0, after.Receiver.ResumeLongSends());
            Assert.Equal(0, after.Deliver.Calls);
            Assert.Empty(blobs.Fetched);
            Assert.Empty(Jobs(folder));
            Assert.Contains(after.Log, l => l.Contains("may have typed", StringComparison.Ordinal));
            typing.Release.SetResult(new LiteDelivery(true, null));
            await before.Receiver.LastBlobWork;

            using var refusing = new Rig(blobs: new Blobs(signed), longMessages: folder, claimReply: (_, _, _) => "notReplyTarget");
            Refused(await refusing.Send(ReplyTo(refusing.LongRequest(signed, id: Id("3")), Guid.NewGuid())), "notReplyTarget");
            Assert.Empty(Jobs(folder));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }}
