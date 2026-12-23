using System.Text;
using System.Text.Json;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Core;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;
using Codec = AgentBridge.Roster.Codec;

// X2 (#5671): relayMessages.enabled composes the host's relay message pieces, and nothing of them while it is off.
public sealed class RelayMessageCompositionTests : IDisposable
{
    const string Account = "123", TargetSession = "agent_bridge_00000000000000c1", SenderSession = "agent_bridge_00000000000000c2";
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-relay-compose-" + Guid.NewGuid().ToString("N"));
    readonly P256KeyPair key = P256KeyPair.Generate(), sender = P256KeyPair.Generate(), target = P256KeyPair.Generate();
    readonly System.Security.Cryptography.ECDsa signer = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
    readonly Mode mode = new();
    readonly Handoff handoff = new();
    Pinned? pins;
    string Self => Wire.DeviceId(key.Public);

    sealed class Mode : ILiteMode
    {
        public bool On { get; set; } = true;
        public long KillEpoch => 0;
        public void TurnOff(string why) => On = false;
        public void RaiseEpoch(long epoch) { }
    }
    sealed class Link(string self) : ILiteLink
    {
        public string Self => self;
        public string Account => RelayMessageCompositionTests.Account;
        public IReadOnlyList<PresenceEntry> Presence => [];
        public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct) => throw new LitePeerOfflineException("none");
    }
    sealed class Handoff : IRelayLaneHandoff
    {
        public readonly List<RelayLaneMessage> Offers = [];
        public DeliveryOfferState Answer = DeliveryOfferState.Queued;
        public Action<RelayLaneMessage>? Observing;
        public DeliveryOfferStatus Offer(RelayLaneMessage message) { Observing?.Invoke(message); lock (Offers) { Offers.Add(message); } return new(Answer); }
    }
    // A signed-in relay socket that answers every message control as the relay would.
    sealed class Socket(string device) : IRelayMessageSocket
    {
        public readonly List<JsonElement> Sent = [];
        public bool Disposed;
        public Func<Guid, string, object>? PutAnswer;
        public Action<string?>? Sending;
        public string AccountId => Account;
        public string DeviceId => device;
        public Task Completion { get; } = new TaskCompletionSource().Task;
        public event Action<JsonElement>? MessageControl;
        public Task SendMessageControlAsync(object control, CancellationToken ct)
        {
            var frame = JsonSerializer.SerializeToElement(control);
            var type = frame.GetProperty("t").GetString();
            Sending?.Invoke(type);
            lock (Sent) { Sent.Add(frame); }
            object answer = type == "message-subscribe" ? new { t = "message-result", state = "subscribed" }
                : PutAnswer?.Invoke(frame.GetProperty("request").GetGuid(), frame.GetProperty("host").GetString()!)
                ?? new { t = "message-result", request = frame.GetProperty("request").GetGuid(), host = frame.GetProperty("host").GetString(), state = "queued" };
            _ = Task.Run(() => Raise(answer));
            return Task.CompletedTask;
        }
        public void Raise(object control) => MessageControl?.Invoke(JsonSerializer.SerializeToElement(control));
        public string[] Types() { lock (Sent) { return [.. Sent.Select(f => f.GetProperty("t").GetString()!)]; } }
        public ValueTask DisposeAsync() { Disposed = true; return default; }
    }

    // Lane tests pin the sender host's signing key (O1); verified: false keeps the production default when nothing is pinned.
    RelayMessageComposition.Parts Parts(bool verified = true)
    {
        var parts = new RelayMessageComposition.Parts(folder, key, () => Account, mode, _ => new SessionProcess(42, DateTimeOffset.UnixEpoch), _ => { })
        { Handoff = handoff, ResolveKey = _ => (target.Public, 7) };
        return verified ? parts with { Peers = pins = new Pinned(new LitePeer(Wire.DeviceId(sender.Public), RelayMessageEvidenceTests.Point(signer), "s")) } : parts;
    }

    sealed class Pinned(params LitePeer[] pinned) : ILitePeers
    {
        public LitePeer[] Peers = pinned;
        public bool TryFind(string deviceId, out LitePeer peer) { peer = Peers.FirstOrDefault(p => p.DeviceId == deviceId)!; return peer is not null; }
        public IReadOnlyList<LitePeer> All() => Peers;
    }

    byte[] Evidence(Guid request, string text) => RelayMessageEvidenceTests.Seal(signer, Account, Wire.DeviceId(sender.Public), SenderSession, Self,
        TargetSession, request.ToString("D"), text, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    public void Dispose()
    {
        key.Dispose(); sender.Dispose(); target.Dispose(); signer.Dispose();
        // A dispatch thread may still be admitting a record when a test returns; retry until its write settles.
        for (var attempt = 0; Directory.Exists(folder); attempt++)
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && attempt < 50) { Thread.Sleep(20); }
        }
    }

    [Fact]
    public void The_setting_is_off_unless_relayMessages_enabled_is_exactly_true()
    {
        Assert.False(HostSettings.Default.RelayMessages);
        Assert.False(HostSettings.Parse("{}", "c").Settings.RelayMessages);
        Assert.False(HostSettings.Parse("""{"relayMessages":{"enabled":"true"}}""", "c").Settings.RelayMessages);
        Assert.False(HostSettings.Parse("""{"relayMessages":true}""", "c").Settings.RelayMessages);
        Assert.True(HostSettings.Parse("""{"relayMessages":{"enabled":true}}""", "c").Settings.RelayMessages);
    }

    // relayMessages is its own section: neither value may read as a misspelt agentMessaging and turn existing messaging off.
    [Theory, InlineData(false), InlineData(true)]
    public void The_relayMessages_section_keeps_existing_messaging_and_lane_settings(bool enabled)
    {
        var (settings, _) = HostSettings.Parse(
            """{"agentMessaging":{"remote":"own-account","laneDelivery":true},"relayMessages":{"enabled":""" + (enabled ? "true" : "false") + "}}", "c");
        Assert.Equal((enabled, true, true), (settings.RelayMessages, settings.AgentMessaging.RemoteEnabled, settings.AgentMessaging.LaneDelivery));
        Assert.Empty(settings.AgentMessagingProblems);
        Assert.Contains(HostSettings.Parse("""{"relayMessage":{"enabled":true}}""", "c").Settings.AgentMessagingProblems, p => p.StartsWith("relayMessage ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Off_composes_nothing_relay_message_related()
    {
        await using var composed = RelayMessageComposition.Create(HostSettings.Default, Parts());
        Assert.Null(composed);
        var lite = RelayMessageComposition.LiteSender(composed, folder, mode, new Link(Self), null, key.Public);
        Assert.Null(lite.Relay);
        Assert.False(Directory.Exists(Path.Combine(folder, "relay-message-outbox")));
        Assert.Empty(handoff.Offers);
    }

    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task On_composes_the_sender_route_the_lane_and_the_subscribed_socket()
    {
        Directory.CreateDirectory(folder);
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true }, Parts());
        Assert.NotNull(composed);
        var raw = new Link(Self);
        var lite = RelayMessageComposition.LiteSender(composed, folder, mode, raw, null, key.Public);
        Assert.Same(composed.Sender, lite.Relay);
        // A receipt lookup goes straight over the raw link, as ForHost's does, never through custody.
        Assert.Same(raw, lite.Probes);
        Assert.True(Directory.Exists(Path.Combine(folder, "relay-message-outbox")));

        var socket = new Socket(Self);
        await composed.AttachAsync(socket, CancellationToken.None);
        Assert.Equal(["message-subscribe"], socket.Types());

        // The sender route puts over the attached socket.
        var put = Guid.NewGuid().ToString("D");
        var sent = await composed.Sender.SendAsync(Account, Self, SenderSession, new LiteSendInput(Wire.DeviceId(target.Public), TargetSession, "out", Request: put),
            put, (_, _) => [1], () => true, () => true, CancellationToken.None);
        Assert.Equal(LiteKind.Queued, sent.Kind);
        Assert.Contains("message-put", socket.Types());

        // A delivery for this host is opened, handed to the lane and acknowledged.
        var request = Guid.NewGuid();
        var senderHost = Wire.DeviceId(sender.Public);
        var principal = $"agent:{senderHost}/{SenderSession}";
        var capsule = DurableMessageCapsule.Seal(Evidence(request, "in"),
            new(Account, senderHost, principal, Self, TargetSession, RelayMessageSender.AnyInstance, request), key.Public);
        socket.Raise(new { t = "message-deliver", request, host = Self, session = TargetSession, senderHost, principal, capsule = Convert.ToBase64String(capsule), acceptedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        for (var i = 0; i < 200 && !socket.Types().Contains("message-ack"); i++) { await Task.Delay(25); }
        var offer = Assert.Single(handoff.Offers);
        Assert.Equal((request, TargetSession, "in", principal), (offer.Request, offer.Target, offer.Body, offer.Sender.Id));
        Assert.NotNull(offer.Durable);
        // Drain re-checks the pin: a cleared sender host, or one pinned again under another key, no longer types it.
        var pinnedNow = pins!.Peers;
        Assert.True(offer.Current());
        pins.Peers = [];
        Assert.False(offer.Current());
        pins.Peers = [pinnedNow[0] with { SignPoint = RelayMessageEvidenceTests.Point(System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256)) }];
        Assert.False(offer.Current());
        Assert.Contains("message-ack", socket.Types());
        Assert.False(socket.Disposed);
        Assert.Equal(0, composed.RoutingHeld);
    }

    // R2b (#6866): a role send's seat goes on the put only to a relay that offers roleSendV1, and a retry of the same request re-puts
    // the seat its first attempt held, never one resolved again; a put without a seat is today's frame exactly.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_role_put_carries_its_first_seat_only_to_a_relay_that_offers_role_sends(bool offered)
    {
        // The relay sender outbox requires Windows DPAPI.
        if (!OperatingSystem.IsWindows()) { return; }
        Directory.CreateDirectory(folder);
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true }, Parts() with { RoleSendOffered = _ => offered })!;
        var socket = new Socket(Self);
        await composed.AttachAsync(socket, CancellationToken.None);
        const string roleId = "0f3c2a1b-4d5e-4f60-8a7b-9c8d7e6f5a4b";
        var put = Guid.NewGuid().ToString("D");
        const string holder = "00000000-0000-00c1-8000-000000000001";
        LiteSendInput Input(int epoch) => new(Wire.DeviceId(target.Public), TargetSession, "out", Request: put) { Seat = new RoleSeatPut(roleId, epoch, holder) };

        Assert.Equal(LiteKind.Queued, (await composed.Sender.SendAsync(Account, Self, SenderSession, Input(3), put, (_, _) => [1], () => true, () => true, CancellationToken.None)).Kind);
        Assert.Equal(LiteKind.Queued, (await composed.Sender.SendAsync(Account, Self, SenderSession, Input(4), put, (_, _) => [1], () => true, () => true, CancellationToken.None)).Kind);
        var puts = socket.Sent.Where(f => f.GetProperty("t").GetString() == "message-put").ToArray();
        Assert.Equal(2, puts.Length);
        foreach (var frame in puts)
        {
            Assert.Equal(offered, frame.TryGetProperty("roleId", out var id) && id.GetString() == roleId);
            Assert.Equal(offered, frame.TryGetProperty("epoch", out var epoch) && epoch.GetInt32() == 3);
            Assert.Equal(offered, frame.TryGetProperty("holder", out var named) && named.GetString() == holder);
            Assert.Equal(TargetSession, frame.GetProperty("session").GetString());
        }

        var plain = Guid.NewGuid().ToString("D");
        await composed.Sender.SendAsync(Account, Self, SenderSession, new LiteSendInput(Wire.DeviceId(target.Public), TargetSession, "out", Request: plain),
            plain, (_, _) => [1], () => true, () => true, CancellationToken.None);
        var last = socket.Sent.Last(f => f.GetProperty("t").GetString() == "message-put");
        Assert.Equal(["t", "request", "host", "session", "principal", "capsule"], last.EnumerateObject().Select(p => p.Name));
        // The seat is its own file beside the unchanged v1 record, which an earlier host still reads (and puts without the seat).
        var outbox = Path.Combine(folder, "relay-message-outbox");
        Assert.True(File.Exists(Path.Combine(outbox, Guid.Parse(put).ToString("N") + ".seat")));
        Assert.False(File.Exists(Path.Combine(outbox, Guid.Parse(plain).ToString("N") + ".seat")));
        // A seat written for another capsule (an orphan beside a record made without one) is not taken: the retry puts no seat.
        File.Copy(Path.Combine(outbox, Guid.Parse(put).ToString("N") + ".seat"), Path.Combine(outbox, Guid.Parse(plain).ToString("N") + ".seat"));
        Assert.Equal(LiteKind.Queued, (await composed.Sender.SendAsync(Account, Self, SenderSession, new LiteSendInput(Wire.DeviceId(target.Public), TargetSession, "out", Request: plain),
            plain, (_, _) => [1], () => true, () => true, CancellationToken.None)).Kind);
        Assert.False(socket.Sent.Last(f => f.GetProperty("t").GetString() == "message-put").TryGetProperty("roleId", out _));

        // The same request under no role is another send, refused as a reuse; nothing more is put.
        var reused = await composed.Sender.SendAsync(Account, Self, SenderSession, new LiteSendInput(Wire.DeviceId(target.Public), TargetSession, "out", Request: put),
            put, (_, _) => [1], () => true, () => true, CancellationToken.None);
        Assert.Equal(LiteKind.Refused, reused.Kind);
        Assert.Equal(4, socket.Sent.Count(f => f.GetProperty("t").GetString() == "message-put"));
    }
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task A_refused_offer_leaves_no_routing_behind_and_is_not_acknowledged()
    {
        handoff.Answer = DeliveryOfferState.Refused;
        Directory.CreateDirectory(folder);
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true }, Parts());
        Assert.NotNull(composed);
        var socket = new Socket(Self);
        await composed.AttachAsync(socket, CancellationToken.None);

        var request = Guid.NewGuid();
        var senderHost = Wire.DeviceId(sender.Public);
        var principal = $"agent:{senderHost}/{SenderSession}";
        var capsule = DurableMessageCapsule.Seal(Evidence(request, "in"),
            new(Account, senderHost, principal, Self, TargetSession, RelayMessageSender.AnyInstance, request), key.Public);
        socket.Raise(new { t = "message-deliver", request, host = Self, session = TargetSession, senderHost, principal, capsule = Convert.ToBase64String(capsule), acceptedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        for (var i = 0; i < 200 && (handoff.Offers.Count == 0 || composed.RoutingHeld != 0); i++) { await Task.Delay(25); }
        Assert.Single(handoff.Offers);
        Assert.Equal(0, composed.RoutingHeld);
        Assert.DoesNotContain("message-ack", socket.Types());
    }

    // O1: a capsule whose sender host has no pinned own-peer key (none pinned, or cleared) is never offered or acknowledged, however well signed.
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task Without_a_pinned_sender_key_a_signed_capsule_is_neither_offered_nor_acknowledged()
    {
        Directory.CreateDirectory(folder);
        var logged = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true }, Parts(verified: false) with { Log = logged.Enqueue });
        Assert.NotNull(composed);
        var socket = new Socket(Self);
        await composed.AttachAsync(socket, CancellationToken.None);

        var request = Guid.NewGuid();
        var senderHost = Wire.DeviceId(sender.Public);
        var principal = $"agent:{senderHost}/{SenderSession}";
        var capsule = DurableMessageCapsule.Seal(Evidence(request, "in"),
            new(Account, senderHost, principal, Self, TargetSession, RelayMessageSender.AnyInstance, request), key.Public);
        socket.Raise(new { t = "message-deliver", request, host = Self, session = TargetSession, senderHost, principal, capsule = Convert.ToBase64String(capsule), acceptedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() });
        for (var i = 0; i < 200 && !logged.ToArray().Any(l => l.Contains("(O1: " + RelayMessageEvidence.NotPinned + ")", StringComparison.Ordinal)); i++) { await Task.Delay(25); }
        Assert.Contains(logged.ToArray(), l => l.Contains(request.ToString("D"), StringComparison.Ordinal) && l.Contains("(O1: " + RelayMessageEvidence.NotPinned + ")", StringComparison.Ordinal));
        Assert.Empty(handoff.Offers);
        Assert.Equal(0, composed.RoutingHeld);
        Assert.DoesNotContain("message-ack", socket.Types());
    }

    object Frame(Guid request) => new
    {
        t = "message-deliver", request, host = Self, session = TargetSession, senderHost = Wire.DeviceId(sender.Public),
        principal = $"agent:{Wire.DeviceId(sender.Public)}/{SenderSession}",
        capsule = Convert.ToBase64String(DurableMessageCapsule.Seal(Evidence(request, "in"), new(Account, Wire.DeviceId(sender.Public),
            $"agent:{Wire.DeviceId(sender.Public)}/{SenderSession}", Self, TargetSession, RelayMessageSender.AnyInstance, request), key.Public)),
        acceptedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
    };

    static async Task Until(Func<bool> done) { for (var i = 0; i < 200 && !done(); i++) { await Task.Delay(25); } }

    // O1: the sender host is offline and nothing here reads presence. Across a receiver restart a capsule whose sender key is not in the
    // pinned record stays queued at the relay (never offered or acknowledged); once pinned, the same capsule opens from the record alone.
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task An_offline_senders_capsule_stays_queued_across_a_restart_until_its_key_is_pinned()
    {
        Directory.CreateDirectory(folder);
        var request = Guid.NewGuid();
        await using (var before = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true }, Parts(verified: false)))
        {
            var socket = new Socket(Self);
            await before!.AttachAsync(socket, CancellationToken.None);
            socket.Raise(Frame(request));
            await Task.Delay(250);
            Assert.Empty(handoff.Offers);
            Assert.DoesNotContain("message-ack", socket.Types());
        }
        await using var after = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true }, Parts());
        var again = new Socket(Self);
        await after!.AttachAsync(again, CancellationToken.None);
        again.Raise(Frame(request));
        await Until(() => again.Types().Contains("message-ack"));
        Assert.Equal(request, Assert.Single(handoff.Offers).Request);
    }

    // S9 (O3): the relay's uncertain and late reach the sender through the real connection and adapter, never read as safe to resend.
    [Theory]
    [InlineData("delivered-to-host", null, null, true, LiteKind.Unconfirmed, RelayMessageSender.HandoffUnconfirmed)]
    [InlineData("failed", "expired", "delivered", false, LiteKind.Unconfirmed, RelayMessageSender.HandoffUnconfirmed)]
    [InlineData("delivered-to-session", null, null, true, LiteKind.Delivered, null)]
    [InlineData("failed", "expired", null, false, LiteKind.Refused, "expired")]
    public async Task The_relays_uncertain_and_late_reach_the_sender(string state, string? reason, string? late, bool uncertain, LiteKind kind, string? code)
    {
        // The relay sender outbox requires Windows DPAPI.
        if (!OperatingSystem.IsWindows()) { return; }
        Directory.CreateDirectory(folder);
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true }, Parts())!;
        var socket = new Socket(Self)
        {
            PutAnswer = (request, host) =>
            {
                var answer = new Dictionary<string, object?> { ["t"] = "message-result", ["request"] = request, ["host"] = host, ["state"] = state };
                if (reason is not null) { answer["reason"] = reason; }
                if (late is not null) { answer["late"] = late; }
                if (uncertain) { answer["uncertain"] = true; }
                return answer;
            },
        };
        await composed.AttachAsync(socket, CancellationToken.None);
        var put = Guid.NewGuid().ToString("D");
        var sent = await composed.Sender.SendAsync(Account, Self, SenderSession, new LiteSendInput(Wire.DeviceId(target.Public), TargetSession, "out", Request: put),
            put, (_, _) => [1], () => true, () => true, CancellationToken.None);
        Assert.Equal((kind, code), (sent.Kind, sent.Code));
    }

    // S9b: once the relay holds the host's ack, the host owes it the session outcome; a pass sends the lane's settled outcome.
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task An_acknowledged_delivery_reports_its_session_outcome()
    {
        Directory.CreateDirectory(folder);
        DeliveryOfferStatus? lane = new(DeliveryOfferState.Queued);
        // A clock that never moves keeps the 5 s background pass from racing the explicit ones.
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true },
            Parts() with { Status = (_, _, _) => lane, Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow) })!;
        var socket = new Socket(Self);
        await composed.AttachAsync(socket, CancellationToken.None);
        var request = Guid.NewGuid();
        socket.Raise(Frame(request));
        var owed = Path.Combine(folder, "relay-message-outcomes");
        await Until(() => Directory.Exists(owed) && Directory.EnumerateFiles(owed, "*.json").Any());
        Assert.Equal(0, await composed.ReportOutcomesAsync(CancellationToken.None));
        lane = new(DeliveryOfferState.Delivered);
        // The ack's answer is raised on another thread; a pass that lands while its waiter is pending skips the record, so retry.
        var sent = 0;
        for (var i = 0; i < 100 && sent == 0; i++) { sent = await composed.ReportOutcomesAsync(CancellationToken.None); if (sent == 0) { await Task.Delay(10); } }
        Assert.Equal(1, sent);
        var report = socket.Sent.Single(f => f.GetProperty("t").GetString() == "message-outcome");
        Assert.Equal((request, Self, TargetSession, "delivered"), (report.GetProperty("request").GetGuid(), report.GetProperty("host").GetString(),
            report.GetProperty("session").GetString(), report.GetProperty("outcome").GetString()));
        Assert.Equal(0, await composed.ReportOutcomesAsync(CancellationToken.None));
    }

    // S9b: the outcome is tracked before the ack is sent, so the relay never holds an ack this host does not owe a report for.
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task The_outcome_is_tracked_before_the_ack_is_sent()
    {
        Directory.CreateDirectory(folder);
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true },
            Parts() with { Status = (_, _, _) => null, Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow) })!;
        var socket = new Socket(Self);
        var owed = Path.Combine(folder, "relay-message-outcomes");
        int? trackedAtAck = null;
        socket.Sending = type => { if (type == "message-ack") { trackedAtAck = Directory.Exists(owed) ? Directory.EnumerateFiles(owed, "*.json").Count() : 0; } };
        await composed.AttachAsync(socket, CancellationToken.None);
        socket.Raise(Frame(Guid.NewGuid()));
        await Until(() => socket.Types().Contains("message-ack"));
        Assert.Equal(1, trackedAtAck);
    }

    // #7394 thread: the offer wakes dispatch, which may deliver before the ack; a crash then must not lose the owed outcome.
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task The_outcome_is_tracked_before_the_lane_is_offered()
    {
        Directory.CreateDirectory(folder);
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true },
            Parts() with { Status = (_, _, _) => null, Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow) })!;
        var socket = new Socket(Self);
        var owed = Path.Combine(folder, "relay-message-outcomes");
        int? trackedAtOffer = null;
        handoff.Observing = _ => trackedAtOffer = Directory.Exists(owed) ? Directory.EnumerateFiles(owed, "*.json").Count() : 0;
        await composed.AttachAsync(socket, CancellationToken.None);
        socket.Raise(Frame(Guid.NewGuid()));
        await Until(() => socket.Types().Contains("message-ack"));
        Assert.Equal(1, trackedAtOffer);
    }

    // #7394 thread: a busy refusal never admitted the request, so it owes no outcome; the relay's retry still reports its own.
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task A_refused_offer_reports_no_outcome_and_its_retry_still_does()
    {
        Directory.CreateDirectory(folder);
        DeliveryOfferStatus? lane = new(DeliveryOfferState.Refused, "no such request", "unknownRequest");
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true },
            Parts() with { Status = (_, _, _) => lane, Time = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow) })!;
        var socket = new Socket(Self);
        await composed.AttachAsync(socket, CancellationToken.None);
        var request = Guid.NewGuid();
        handoff.Answer = DeliveryOfferState.Refused;
        socket.Raise(Frame(request));
        for (var i = 0; i < 200 && (handoff.Offers.Count == 0 || composed.RoutingHeld != 0); i++) { await Task.Delay(25); }
        Assert.Single(handoff.Offers);
        Assert.Equal(0, await composed.ReportOutcomesAsync(CancellationToken.None));
        Assert.DoesNotContain("message-outcome", socket.Types());

        handoff.Answer = DeliveryOfferState.Queued;
        socket.Raise(Frame(request));
        await Until(() => socket.Types().Contains("message-ack"));
        lane = new(DeliveryOfferState.Delivered);
        var sent = 0;
        for (var i = 0; i < 100 && sent == 0; i++) { sent = await composed.ReportOutcomesAsync(CancellationToken.None); if (sent == 0) { await Task.Delay(10); } }
        Assert.Equal(1, sent);
        var report = socket.Sent.Single(f => f.GetProperty("t").GetString() == "message-outcome");
        Assert.Equal((request, "delivered"), (report.GetProperty("request").GetGuid(), report.GetProperty("outcome").GetString()));
    }

    // S9b: a pass that fails on the filesystem is logged and the next tick runs another; it never ends the reporting loop.
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task A_failed_reporting_pass_does_not_stop_the_next()
    {
        Directory.CreateDirectory(folder);
        var calls = 0;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true },
            Parts() with { Status = (_, _, _) => Interlocked.Increment(ref calls) == 1 ? throw new IOException("journal busy") : new(DeliveryOfferState.Delivered), Time = clock })!;
        var socket = new Socket(Self);
        await composed.AttachAsync(socket, CancellationToken.None);
        socket.Raise(Frame(Guid.NewGuid()));
        var owed = Path.Combine(folder, "relay-message-outcomes");
        await Until(() => Directory.Exists(owed) && Directory.EnumerateFiles(owed, "*.json").Any());
        clock.Advance(TimeSpan.FromSeconds(5));
        await Until(() => Volatile.Read(ref calls) >= 1);
        for (var i = 0; i < 200 && !socket.Types().Contains("message-outcome"); i++) { clock.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(25); }
        Assert.Contains("message-outcome", socket.Types());
    }

    // S9b: any other error in a pass (here a throwing status callback) also fails only that pass; the loop keeps reporting.
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task A_pass_that_throws_any_error_does_not_stop_the_next()
    {
        Directory.CreateDirectory(folder);
        var calls = 0;
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var composed = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true },
            Parts() with { Status = (_, _, _) => Interlocked.Increment(ref calls) == 1 ? throw new InvalidOperationException("status broke") : new(DeliveryOfferState.Delivered), Time = clock })!;
        var socket = new Socket(Self);
        await composed.AttachAsync(socket, CancellationToken.None);
        socket.Raise(Frame(Guid.NewGuid()));
        var owed = Path.Combine(folder, "relay-message-outcomes");
        await Until(() => Directory.Exists(owed) && Directory.EnumerateFiles(owed, "*.json").Any());
        clock.Advance(TimeSpan.FromSeconds(5));
        await Until(() => Volatile.Read(ref calls) >= 1);
        for (var i = 0; i < 200 && !socket.Types().Contains("message-outcome"); i++) { clock.Advance(TimeSpan.FromSeconds(5)); await Task.Delay(25); }
        Assert.Contains("message-outcome", socket.Types());
    }

    // One host's signed-in relay socket joined in process to the relay's real message handlers: what the host's connection sends goes to
    // the handlers, and what the handlers send to this peer comes back to the connection. Fake only: no network, no live session.
    sealed class Joined : IRelayMessageSocket, AgentBridge.Relay.IRelayMessagePeer
    {
        readonly string device;
        readonly CancellationTokenSource gone = new();
        public readonly AgentBridge.Relay.RelayMessageHandlers Handlers;
        public readonly List<JsonElement> Delivered = [];
        public Joined(string device, AgentBridge.Relay.RelayMessageQueue queue)
        {
            this.device = device;
            Handlers = new(queue, this, Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentBridge.Relay.RelayMessageHandlers>.Instance);
        }
        public string AccountId => RelayMessageCompositionTests.Account;
        public string DeviceId => device;
        public Task Completion { get; } = new TaskCompletionSource().Task;
        public event Action<JsonElement>? MessageControl;
        public Task SendMessageControlAsync(object control, CancellationToken ct)
        {
            var frame = JsonSerializer.SerializeToElement(control);
            _ = Task.Run(() => Handlers.HandleAsync(frame));
            return Task.CompletedTask;
        }
        string AgentBridge.Relay.IRelayMessagePeer.Account => RelayMessageCompositionTests.Account;
        string AgentBridge.Relay.IRelayMessagePeer.Device => device;
        string AgentBridge.Relay.IRelayMessagePeer.Kind => "host";
        CancellationToken AgentBridge.Relay.IRelayMessagePeer.Disconnected => gone.Token;
        Task<bool> AgentBridge.Relay.IRelayMessagePeer.ApprovedAsync(CancellationToken ct) => Task.FromResult(true);
        Task AgentBridge.Relay.IRelayMessagePeer.SendAsync(object control, CancellationToken ct)
        {
            var frame = JsonSerializer.SerializeToElement(control);
            if (frame.GetProperty("t").GetString() == "message-deliver") { lock (Delivered) { Delivered.Add(frame); } }
            MessageControl?.Invoke(frame);
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() { gone.Cancel(); return default; }
    }

    // The sender host's receipt lookup as the relay admits it: the authenticated sender device and principal, never claimed ones.
    sealed class Asking(string device, string principal) : AgentBridge.Relay.IRelayMessageReceiptPeer
    {
        public readonly List<JsonElement> Replies = [];
        public string Account => RelayMessageCompositionTests.Account;
        public string Device => device;
        public string Kind => "host";
        public string Principal => principal;
        public CancellationToken Disconnected => CancellationToken.None;
        public Task<bool> ApprovedAsync(CancellationToken ct) => Task.FromResult(true);
        public Task SendAsync(object control, CancellationToken ct) { Replies.Add(JsonSerializer.SerializeToElement(control)); return Task.CompletedTask; }
    }

    // X4 (#5689, part): one fake-only run of relay store-and-forward through the real composition on both hosts and the relay's real
    // handlers and queue. The target host is offline at the put, so the sender sees queued; the target then comes online, opens and verifies
    // the capsule, the lane holds it once and the target acknowledges; the relay's receipt and a same-request retry then show the sender
    // delivered-to-host, and a later reconciliation offers nothing again. The session outcome waits on S9/S10 (#5578, #5579).
    [WindowsFact("The relay sender outbox requires Windows DPAPI.")]
    public async Task A_message_to_an_offline_host_is_queued_then_held_at_that_host_once()
    {
        var senderFolder = Path.Combine(folder, "sender");
        var targetFolder = Path.Combine(folder, "target");
        Directory.CreateDirectory(senderFolder);
        Directory.CreateDirectory(targetFolder);
        var relay = new AgentBridge.Relay.RelayMessageQueue(new AgentBridge.Relay.MemoryRosterStore(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentBridge.Relay.RelayMessageQueue>.Instance);
        var senderHost = Wire.DeviceId(sender.Public);
        var targetHost = Wire.DeviceId(target.Public);
        var principal = $"agent:{senderHost}/{SenderSession}";
        var request = Guid.NewGuid();
        var id = request.ToString("D");
        var input = new LiteSendInput(targetHost, TargetSession, "hello across the relay", Request: id);
        var from = new LiteSender(Account, senderHost, Codec.Base64Url(new byte[32]), SenderSession, Codec.Base64Url(new byte[12]),
            Codec.Base64Url(new byte[16]), "agent", "agent-bridge", "agent", null);
        var sealedCount = 0;
        byte[] Seal(byte[] text, long issuedAt)
        {
            sealedCount++;
            return LiteProfile.Seal(from, new LiteTarget(targetHost, TargetSession, Codec.Base64Url(new byte[12])), id, text, issuedAt,
                new EcdsaEnvelopeSigner(signer));
        }

        await using var sending = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true },
            new RelayMessageComposition.Parts(senderFolder, sender, () => Account, mode, _ => null, _ => { }) { ResolveKey = _ => (target.Public, 1) })!;
        await using var senderSocket = new Joined(senderHost, relay);
        await sending.AttachAsync(senderSocket, CancellationToken.None);

        var first = await sending.Sender.SendAsync(Account, senderHost, SenderSession, input, id, Seal, () => true, () => true, CancellationToken.None);
        Assert.Equal((LiteKind.Queued, (string?)null), (first.Kind, first.Code));
        var asking = new Asking(senderHost, principal);
        var receipts = new AgentBridge.Relay.RelayMessageReceiptHandler(relay, asking,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AgentBridge.Relay.RelayMessageReceiptHandler>.Instance);
        async Task<string?> Receipt()
        {
            await receipts.HandleAsync(JsonSerializer.SerializeToElement(new { t = "message-receipt", request = id, host = targetHost }));
            return asking.Replies[^1].GetProperty("state").GetString();
        }
        Assert.Equal("queued", await Receipt());
        Assert.Empty(handoff.Offers);

        // The target host comes online: its real composition subscribes, and the relay offers what it holds.
        await using var receiving = RelayMessageComposition.Create(HostSettings.Default with { RelayMessages = true },
            new RelayMessageComposition.Parts(targetFolder, target, () => Account, mode, _ => new SessionProcess(42, DateTimeOffset.UnixEpoch), _ => { })
            {
                Handoff = handoff,
                Peers = new Pinned(new LitePeer(senderHost, RelayMessageEvidenceTests.Point(signer), "s")),
            })!;
        await using var targetSocket = new Joined(targetHost, relay);
        await receiving.AttachAsync(targetSocket, CancellationToken.None);
        for (var i = 0; i < 200 && (handoff.Offers.Count == 0 || await Pending() != 0); i++) { await Task.Delay(25); }

        var offer = Assert.Single(handoff.Offers);
        Assert.Equal((request, TargetSession, "hello across the relay", principal), (offer.Request, offer.Target, offer.Body, offer.Sender.Id));
        Assert.True(offer.Current());
        Assert.Equal("delivered-to-host", await Receipt());

        // The sender's retry of the same request puts the held capsule again, unsealed, and now sees the host leg.
        var retry = await sending.Sender.SendAsync(Account, senderHost, SenderSession, input, id, Seal, () => true, () => true, CancellationToken.None);
        Assert.Equal((LiteKind.Queued, "delivered-to-host"), (retry.Kind, retry.Code));
        Assert.Equal(1, sealedCount);

        // A later reconciliation has nothing left to offer: the lane saw the message once and the relay holds no copy.
        await targetSocket.Handlers.ReconcileAsync();
        Assert.Single(targetSocket.Delivered);
        Assert.Single(handoff.Offers);
        Assert.Equal(0, receiving.RoutingHeld);

        async Task<int> Pending() => (await relay.PendingAsync(Account, targetHost)).Count;
    }
}