using System.Security.Cryptography;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using AgentBridge.Protocol;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Xunit;

// X2b (#5662): the agent send path hands a message to the relay sender with a stable id.
public sealed class RelayMessageSenderRouteTests : IDisposable
{
    const string WindowsOnly = "The relay sender outbox requires Windows DPAPI.";
    const string Account = "123", Session = "agent_bridge_00000000000000b2";
    static readonly byte[] OwnStatic = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    static readonly string Self = Wire.DeviceId(OwnStatic);
    static readonly AgentCredential Caller = new("cred-1", "agent-a1", "launch", 1, DateTimeOffset.UnixEpoch, "s", 0, [], DateTimeOffset.UnixEpoch, DateTimeOffset.MaxValue);
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-relay-route-" + Guid.NewGuid().ToString("N"));
    readonly P256KeyPair target = P256KeyPair.Generate();
    readonly Mode mode = new();
    readonly Link link = new();
    readonly Relay relay = new();
    readonly ECDsa signKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    (IEnvelopeSigner, byte[])? signing;
    int resolved, signed;
    string Target => Wire.DeviceId(target.Public);

    sealed class Mode : ILiteMode
    {
        public bool On { get; set; } = true;
        public long KillEpoch => 0;
        public void TurnOff(string why) => On = false;
        public void RaiseEpoch(long epoch) { }
    }
    // Nobody is present unless a receipt test advertises the target: the relay route must queue for a known target without a presence lookup or a lite channel.
    sealed class Link : ILiteLink
    {
        public int Opened, PresenceRead;
        public string Self => RelayMessageSenderRouteTests.Self;
        public string Account => RelayMessageSenderRouteTests.Account;
        public IReadOnlyList<PresenceEntry> Present = [];
        public IReadOnlyList<PresenceEntry> Presence { get { PresenceRead++; return Present; } }
        public Task<LiteAck> SendAsync(string peerId, string account, object request, CancellationToken ct)
        { Opened++; throw new LitePeerOfflineException("no lite channel in these tests"); }
    }
    sealed class Relay : IRelayMessagePut
    {
        public readonly List<RelayOutboxMessage> Puts = [];
        public Func<RelayMessageCorrelation, RelayMessageReceipt> Answer = c => new RelayMessageQueued(c);
        public Func<CancellationToken, Task>? Hold;
        public async Task<RelayMessageReceipt> PutAsync(RelayOutboxMessage message, CancellationToken ct)
        {
            Puts.Add(message);
            if (Hold is { } hold) { await hold(ct); }
            var b = message.Binding;
            return Answer(new(b.Account, b.TargetHost, b.Request, b.TargetSession));
        }
    }

    AgentLiteSender Sender(RelayMessageOutbox outbox, Func<string, (byte[], long)>? resolve = null) =>
        new(mode, link, _ => true, () => { signed++; return signing; }, OwnStatic, ackTimeout: TimeSpan.FromSeconds(5))
        {
            Relay = new RelayMessageSender(outbox, resolve ?? (host => { resolved++; Assert.Equal(Target, host); return (target.Public, 7); }), relay,
                watchEvery: TimeSpan.FromMilliseconds(20)),
        };
    RelayMessageOutbox Outbox() => new(folder, Assert.Fail);
    // #9133: a receipt asks only a present host that advertises receipt.
    void Advertise() => link.Present = [new(Target, "target", "host", DateTimeOffset.UnixEpoch, [PeerCaps.Receipt])];
    LiteSendInput Input(string text = "hello over the relay", string? request = null) => new(Target, Session, text, Request: request);

    public void Dispose()
    {
        target.Dispose(); signKey.Dispose();
        if (Directory.Exists(folder)) { Directory.Delete(folder, recursive: true); }
    }

    public RelayMessageSenderRouteTests() => signing = (new EcdsaEnvelopeSigner(signKey), RelayMessageEvidenceTests.Point(signKey));

    sealed class Pinned(params LitePeer[] peers) : ILitePeers
    {
        public bool TryFind(string deviceId, out LitePeer peer) { peer = peers.FirstOrDefault(p => p.DeviceId == deviceId)!; return peer is not null; }
        public IReadOnlyList<LitePeer> All() => peers;
    }

    // O1: without this host's signing key the relay route cannot carry sender evidence, so nothing is held or put.
    [WindowsFact(WindowsOnly)]
    public async Task Without_a_signing_key_the_relay_route_refuses_with_nothing_held_or_put()
    {
        signing = null;
        using var outbox = Outbox();
        var outcome = await Sender(outbox).SendAsync(Caller, Input(), default);

        Assert.Equal((LiteKind.Refused, AgentLiteSender.NoSigner, true), (outcome.Kind, outcome.Code, outcome.NothingSent));
        Assert.Empty(relay.Puts);
        Assert.Empty(outbox.Pending());
    }

    [WindowsFact(WindowsOnly)]
    public async Task One_agent_send_puts_one_relay_message_under_its_request_id_to_an_absent_target()
    {
        var request = Guid.NewGuid().ToString("D");
        using var outbox = Outbox();
        var outcome = await Sender(outbox).SendAsync(Caller, Input(request: request), default);

        Assert.Equal(new LiteOutcome(LiteKind.Queued, null, request), outcome);
        var put = Assert.Single(relay.Puts);
        Assert.Equal(new DurableMessageBinding(Account, Self, $"agent:{Self}/agent-a1", Target, Session,
            RelayMessageSender.AnyInstance, Guid.ParseExact(request, "D")), put.Binding);
        Assert.Equal(7, put.KeyVersion);
        // O1: the capsule carries this host's signed lite envelope over the text, which verifies against its pinned key.
        var peers = new Pinned(new LitePeer(Self, RelayMessageEvidenceTests.Point(signKey), "self"));
        var delivery = new RelayMessageDelivery(put.Binding.Request, Session, Self, put.Binding.SenderPrincipal, put.Capsule, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.Equal(("hello over the relay", null), RelayMessageEvidence.Verify(DurableMessageCapsule.Open(put.Capsule, put.Binding, target), delivery, Account, Target, peers));
        Assert.Equal(put.Capsule, Assert.Single(outbox.Pending()).Capsule);
        Assert.Equal((0, 0, 1), (link.Opened, link.PresenceRead, signed));
    }

    // #10507: the compaction-cap alert goes by this route as the host's own caller. The target host must open and verify it as
    // agent:<this host>/host:compaction-cap, signed with the live instance AgentCredentials keeps.
    [WindowsFact(WindowsOnly)]
    public async Task The_hosts_own_caller_is_queued_by_the_relay_and_verified_by_the_target_as_its_host_principal()
    {
        var credentials = new AgentCredentials(Path.Combine(folder, "credentials"), Self);
        var host = credentials.HostCaller("host:compaction-cap", AgentProtocol.ScopeReadReply);
        using var outbox = Outbox();
        var sender = new AgentLiteSender(mode, link, credentials.IsLive, () => { signed++; return signing; }, OwnStatic, ackTimeout: TimeSpan.FromSeconds(5))
        { Relay = new RelayMessageSender(outbox, _ => (target.Public, 7), relay, watchEvery: TimeSpan.FromMilliseconds(20)) };

        var outcome = await sender.SendAsync(host, Input("compaction cap"), default);

        Assert.Equal(LiteKind.Queued, outcome.Kind);
        var put = Assert.Single(relay.Puts);
        Assert.Equal($"agent:{Self}/host:compaction-cap", put.Binding.SenderPrincipal);
        var peers = new Pinned(new LitePeer(Self, RelayMessageEvidenceTests.Point(signKey), "self"));
        var delivery = new RelayMessageDelivery(put.Binding.Request, Session, Self, put.Binding.SenderPrincipal, put.Capsule, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        Assert.Equal(("compaction cap", null), RelayMessageEvidence.Verify(DurableMessageCapsule.Open(put.Capsule, put.Binding, target), delivery, Account, Target, peers));
    }
    [WindowsFact(WindowsOnly)]
    public async Task A_retry_after_a_lost_answer_and_a_restart_puts_the_same_id_and_ciphertext_without_a_new_key()
    {
        LiteOutcome first;
        using (var outbox = Outbox())
        {
            relay.Answer = _ => throw new IOException("socket lost after the put left");
            first = await Sender(outbox).SendAsync(Caller, Input(), default);
        }
        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ChannelLost), (first.Kind, first.Code));
        Assert.True(AgentLiteSender.ValidRequest(first.Request));

        relay.Answer = c => new RelayMessageQueued(c);
        // The held capsule already carries its evidence: a retry needs no signing key.
        signing = null;
        using var restarted = Outbox();
        var retry = await Sender(restarted, _ => throw new InvalidOperationException("a retry must not resolve or reseal"))
            .SendAsync(Caller, Input(request: first.Request), default);

        Assert.Equal(new LiteOutcome(LiteKind.Queued, null, first.Request), retry);
        Assert.Equal(2, relay.Puts.Count);
        Assert.All(relay.Puts, p => Assert.Equal(Guid.ParseExact(first.Request, "D"), p.Binding.Request));
        Assert.Equal(relay.Puts[0].Capsule, relay.Puts[1].Capsule);
        Assert.Equal(1, resolved);
    }

    // #7468: agent.receipt can ask about a relay-route send left unconfirmed, as about a direct one: one probe, never a re-put.
    [WindowsFact(WindowsOnly)]
    public async Task A_relay_route_send_left_unconfirmed_can_be_asked_about_later()
    {
        using var outbox = Outbox();
        relay.Answer = _ => throw new IOException("socket lost after the put left");
        Advertise();
        var sender = Sender(outbox);
        var sent = await sender.SendAsync(Caller, Input(), default);
        Assert.Equal(LiteKind.Unconfirmed, sent.Kind);

        var reply = await sender.ReceiptAsync(Caller, sent.Request, default);

        Assert.Equal(new LiteReceiptReply("unknown", AgentLiteSender.LookupChannel, sent.Request), reply);
        Assert.Equal((1, 1), (link.Opened, relay.Puts.Count));
    }

    // #7468: each credential keeps its own relay-route record; another sending under the same request id does not take this one's away.
    [WindowsFact(WindowsOnly)]
    public async Task Two_credentials_with_one_request_id_each_keep_their_own_receipt()
    {
        using var outbox = Outbox();
        relay.Answer = _ => throw new IOException("socket lost after the put left");
        Advertise();
        var sender = Sender(outbox);
        var other = Caller with { Id = "cred-2" };
        var request = Guid.NewGuid().ToString("D");
        await sender.SendAsync(Caller, Input(request: request), default);
        await sender.SendAsync(other, Input(request: request), default);

        Assert.NotNull(await sender.ReceiptAsync(Caller, request, default));
        Assert.NotNull(await sender.ReceiptAsync(other, request, default));
    }

    // #7468: an expects-reply relay-route send the receiver refused is reported unconfirmed, so it is kept for agent.receipt as a direct
    // one is; the same refusal without expects-reply is final and is not.
    [WindowsTheory(WindowsOnly)]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_expects_reply_send_a_receiver_refused_can_be_asked_about_later(bool expects)
    {
        using var outbox = Outbox();
        relay.Answer = c => new RelayMessageRefused(c, "quota");
        Advertise();
        var sender = Sender(outbox);
        var sent = await sender.SendAsync(Caller, Input() with { ExpectsReply = expects }, default);
        Assert.Equal((LiteKind.Refused, false), (sent.Kind, sent.NothingSent));

        var reply = await sender.ReceiptAsync(Caller, sent.Request, default);

        Assert.Equal(expects ? new LiteReceiptReply("unknown", AgentLiteSender.LookupChannel, sent.Request) : null, reply);
    }

    [WindowsFact(WindowsOnly)]
    public async Task A_request_id_reused_for_other_text_is_refused_before_anything_is_put()
    {
        var request = Guid.NewGuid().ToString("D");
        using var outbox = Outbox();
        await Sender(outbox).SendAsync(Caller, Input(request: request), default);
        var reused = await Sender(outbox).SendAsync(Caller, Input("different text", request), default);

        Assert.Equal((LiteKind.Refused, LiteSenderOutbox.Reused, true), (reused.Kind, reused.Code, reused.NothingSent));
        Assert.Single(relay.Puts);
    }

    [WindowsFact(WindowsOnly)]
    public async Task An_unresolvable_target_key_is_refused_with_nothing_held_or_put()
    {
        using var outbox = Outbox();
        var outcome = await Sender(outbox, _ => throw new CryptographicException("no trusted key")).SendAsync(Caller, Input(), default);

        Assert.Equal((LiteKind.Refused, RelayMessageSender.KeyUnavailable, true), (outcome.Kind, outcome.Code, outcome.NothingSent));
        Assert.Empty(relay.Puts);
        Assert.Empty(outbox.Pending());
    }

    [WindowsTheory(WindowsOnly)]
    [InlineData("queued", LiteKind.Queued, null)]
    [InlineData("host", LiteKind.Queued, "delivered-to-host")]
    [InlineData("session", LiteKind.Delivered, null)]
    [InlineData("failed", LiteKind.Refused, "targetEnded")]
    [InlineData("refused", LiteKind.Refused, "quota")]
    [InlineData("unavailable", LiteKind.Unconfirmed, "unavailable")]
    [InlineData("unknown", LiteKind.Unconfirmed, "unknown")]
    [InlineData("other-request", LiteKind.Unconfirmed, AgentLiteSender.BadAck)]
    // O3: possibly typed, or a late outcome after expiry, is never offered as safe to resend; a confirmed delivery still wins.
    [InlineData("host-uncertain", LiteKind.Unconfirmed, RelayMessageSender.HandoffUnconfirmed)]
    [InlineData("session-uncertain", LiteKind.Delivered, null)]
    [InlineData("expired-late", LiteKind.Unconfirmed, RelayMessageSender.HandoffUnconfirmed)]
    public async Task The_outcome_never_claims_more_than_the_relay_answered(string answer, LiteKind kind, string? code)
    {
        relay.Answer = c => answer switch
        {
            "queued" => new RelayMessageQueued(c),
            "host" => new RelayMessageAtHost(c),
            "session" => new RelayMessageAtSession(c),
            "failed" => new RelayMessageFailed(c, "targetEnded"),
            "refused" => new RelayMessageRefused(c, "quota"),
            "unavailable" => new RelayMessageUnavailable(c),
            "unknown" => new RelayMessageUnknown(c, "later-state"),
            "host-uncertain" => new RelayMessageAtHost(c) { Uncertain = true },
            "session-uncertain" => new RelayMessageAtSession(c) { Uncertain = true },
            "expired-late" => new RelayMessageFailed(c, "expired") { Late = "delivered" },
            _ => new RelayMessageQueued(c with { Request = Guid.NewGuid() }),
        };
        using var outbox = Outbox();
        var outcome = await Sender(outbox).SendAsync(Caller, Input(), default);

        Assert.Equal((kind, code, false), (outcome.Kind, outcome.Code, outcome.NothingSent));
        Assert.Single(outbox.Pending());
    }

    [WindowsFact(WindowsOnly)]
    public async Task Messaging_turned_off_while_the_key_resolves_puts_nothing()
    {
        using var outbox = Outbox();
        var outcome = await Sender(outbox, _ => { mode.On = false; return (target.Public, 7); }).SendAsync(Caller, Input(), default);

        Assert.Equal((LiteKind.Off, true), (outcome.Kind, outcome.NothingSent));
        Assert.Empty(relay.Puts);
    }

    [WindowsFact(WindowsOnly)]
    public async Task Messaging_turned_off_during_the_put_cancels_it_as_unconfirmed()
    {
        relay.Hold = async ct => { mode.On = false; await Task.Delay(Timeout.Infinite, ct); };
        using var outbox = Outbox();
        var outcome = await Sender(outbox).SendAsync(Caller, Input(), default);

        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff, false), (outcome.Kind, outcome.Code, outcome.NothingSent));
    }

    [WindowsFact(WindowsOnly)]
    public async Task An_answer_that_arrives_after_messaging_turned_off_is_unconfirmed()
    {
        relay.Hold = _ => { mode.On = false; return Task.CompletedTask; };
        using var outbox = Outbox();
        var outcome = await Sender(outbox).SendAsync(Caller, Input(), default);

        Assert.Equal((LiteKind.Unconfirmed, AgentLiteSender.ModeSwitchedOff), (outcome.Kind, outcome.Code));
    }

    [WindowsFact(WindowsOnly)]
    public async Task A_send_to_this_machine_keeps_the_local_path()
    {
        signing = null;
        using var outbox = Outbox();
        var outcome = await Sender(outbox).SendAsync(Caller, new LiteSendInput(Self, Session, "hello"), default);

        // The local path asks for its signing key (none here) and never reaches the relay.
        Assert.Equal((LiteKind.Refused, AgentLiteSender.NoSigner, 1), (outcome.Kind, outcome.Code, signed));
        Assert.Empty(relay.Puts);
    }

    sealed class WindowsTheoryAttribute : TheoryAttribute
    {
        public WindowsTheoryAttribute(string why) { if (!OperatingSystem.IsWindows()) { Skip = why; } }
    }
}
