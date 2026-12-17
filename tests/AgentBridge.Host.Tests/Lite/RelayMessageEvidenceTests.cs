using System.Security.Cryptography;
using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Host.Lite;
using AgentBridge.Transport;
using Xunit;
using Codec = AgentBridge.Roster.Codec;

// O1: a relay capsule's plaintext carries the sender's signed lite envelope, checked against the sender host's pinned own-peer key only.
public sealed class RelayMessageEvidenceTests : IDisposable
{
    const string Account = "123", SenderSession = "agent_bridge_00000000000000c2", TargetSession = "agent_bridge_00000000000000c1";
    const long Now = 1_800_000_000;
    static readonly string SenderHost = Wire.DeviceId([.. Enumerable.Range(1, 32).Select(i => (byte)i)]), Self = Wire.DeviceId(new byte[32]);
    readonly ECDsa key = ECDsa.Create(ECCurve.NamedCurves.nistP256), other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    readonly Guid request = Guid.NewGuid();

    sealed class Peers(params LitePeer[] pinned) : ILitePeers
    {
        public bool TryFind(string deviceId, out LitePeer peer) { peer = pinned.FirstOrDefault(p => p.DeviceId == deviceId)!; return peer is not null; }
        public IReadOnlyList<LitePeer> All() => pinned;
    }

    public void Dispose() { key.Dispose(); other.Dispose(); }

    internal static byte[] Point(ECDsa k) { var q = k.ExportParameters(false).Q; return [0x04, .. q.X!, .. q.Y!]; }

    internal static byte[] Seal(ECDsa k, string account, string senderHost, string senderSession, string target, string targetSession, string request, string text, long issuedAt, string kind = "agent")
    {
        var script = kind == "script";
        var from = new LiteSender(account, senderHost, Codec.Base64Url(new byte[32]), script ? "" : senderSession, script ? "" : Codec.Base64Url(new byte[12]),
            Codec.Base64Url(new byte[16]), script ? "" : "agent", script ? "" : "agent-bridge", kind, script ? $"script:{senderHost}/s" : null);
        var data = Encoding.UTF8.GetBytes(text);
        return RelayMessageEvidence.Pack(LiteProfile.Seal(from, new LiteTarget(target, targetSession, Codec.Base64Url(new byte[12])), request, data, issuedAt, new EcdsaEnvelopeSigner(k)), data);
    }

    RelayMessageDelivery Delivery(string? principal = null, string session = TargetSession) =>
        new(request, session, SenderHost, principal ?? $"agent:{SenderHost}/{SenderSession}", [], Now);

    (string?, string?) Verify(byte[] plain, RelayMessageDelivery? d = null, ILitePeers? peers = null) =>
        RelayMessageEvidence.Verify(plain, d ?? Delivery(), Account, Self, peers ?? new Peers(new LitePeer(SenderHost, Point(key), "a")));

    byte[] Good(string text = "hello", long issuedAt = Now) => Seal(key, Account, SenderHost, SenderSession, Self, TargetSession, request.ToString("D"), text, issuedAt);

    [Fact]
    public void Evidence_signed_by_the_pinned_key_for_this_exact_routing_yields_its_text()
    {
        Assert.Equal(("hello", null), Verify(Good()));
        // A maximum-size text with its envelope still fits one capsule.
        Assert.True(Good(new string('\u4e16', LiteReceiver.MaxText)).Length <= DurableMessageCapsule.MaxPlaintextBytes);
    }

    [Fact]
    public void A_sender_host_that_is_not_pinned_or_was_cleared_fails_closed_even_when_the_signature_is_good()
    {
        Assert.Equal((null, RelayMessageEvidence.NotPinned), Verify(Good(), peers: new Peers()));
        Assert.Equal((null, RelayMessageEvidence.NotPinned), RelayMessageEvidence.Verify(Good(), Delivery(), Account, Self, null));
        Assert.Equal((null, RelayMessageEvidence.NotPinned), Verify(Good(), peers: new Peers(new LitePeer(Wire.DeviceId(new byte[32]), Point(key), "x"))));
    }

    [Fact]
    public void A_signature_by_any_key_but_the_pinned_one_is_refused()
    {
        var forged = Seal(other, Account, SenderHost, SenderSession, Self, TargetSession, request.ToString("D"), "hello", Now);
        Assert.Null(Verify(forged).Item1);
        Assert.Equal((null, RelayMessageEvidence.NotPinned), Verify(Good(), peers: new Peers(new LitePeer("x", Point(key), "x"))));
    }

    [Fact]
    public void Text_changed_after_signing_is_refused()
    {
        var plain = Good("hello");
        plain[^1] ^= 1;
        Assert.Null(Verify(plain).Item1);
    }

    // Amendment b: judged against the relay's acceptance, issued within 120 s before it and 5 s after; never re-aged after that.
    [Theory]
    [InlineData(-EnvelopeBody.MaxLifetimeSeconds, true)]
    [InlineData(-EnvelopeBody.MaxLifetimeSeconds - 1, false)]
    [InlineData(LiteProfile.MaxClockSkewSeconds, true)]
    [InlineData(LiteProfile.MaxClockSkewSeconds + 1, false)]
    public void An_envelope_is_fresh_only_within_its_window_around_the_relay_acceptance(int issuedFromAcceptance, bool fresh) =>
        Assert.Equal(fresh ? ("hello", null) : (null, Refusal.Lifetime), Verify(Good(issuedAt: Now + issuedFromAcceptance)));

    public static TheoryData<string> Mismatches => ["request", "senderHost", "principal", "target", "targetSession", "script", "account"];

    [Theory, MemberData(nameof(Mismatches))]
    public void Evidence_for_any_other_routing_than_the_relay_delivered_is_refused(string field)
    {
        var id = request.ToString("D");
        var plain = field switch
        {
            "request" => Seal(key, Account, SenderHost, SenderSession, Self, TargetSession, Guid.NewGuid().ToString("D"), "hello", Now),
            "senderHost" => Seal(key, Account, Wire.DeviceId(new byte[32]), SenderSession, Self, TargetSession, id, "hello", Now),
            "target" => Seal(key, Account, SenderHost, SenderSession, SenderHost, TargetSession, id, "hello", Now),
            "targetSession" => Seal(key, Account, SenderHost, SenderSession, Self, SenderSession, id, "hello", Now),
            "script" => Seal(key, Account, SenderHost, SenderSession, Self, TargetSession, id, "hello", Now, kind: "script"),
            "account" => Seal(key, "456", SenderHost, SenderSession, Self, TargetSession, id, "hello", Now),
            _ => Good(),
        };
        // A script envelope has no session, so its delivery claims the bare host principal: only the kind tells them apart.
        var delivery = field switch { "principal" => Delivery(principal: $"agent:{SenderHost}/{TargetSession}"), "script" => Delivery(principal: $"agent:{SenderHost}/"), _ => Delivery() };
        Assert.Null(Verify(plain, delivery).Item1);
    }

    [Fact]
    public void A_held_item_stays_typeable_only_while_its_sender_host_is_pinned_with_the_verified_key()
    {
        var principal = $"agent:{SenderHost}/{SenderSession}";
        var pinned = new Peers(new LitePeer(SenderHost, Point(key), "a"));
        Assert.True(RelayMessageEvidence.SenderPinned(pinned, principal));
        Assert.True(RelayMessageEvidence.SenderPinned(pinned, principal, Point(key)));
        Assert.False(RelayMessageEvidence.SenderPinned(pinned, principal, Point(other)));
        Assert.False(RelayMessageEvidence.SenderPinned(new Peers(), principal));
        Assert.False(RelayMessageEvidence.SenderPinned(null, principal));
        Assert.False(RelayMessageEvidence.SenderPinned(pinned, $"script:{SenderHost}/s"));
        Assert.False(RelayMessageEvidence.SenderPinned(pinned, "agent:/x"));
    }

    [Theory]
    [InlineData(new byte[0])]
    [InlineData(new byte[] { 2, 0, 1, 0, 0x41 })]
    [InlineData(new byte[] { 1, 0, 0, 0x41 })]
    [InlineData(new byte[] { 1, 0, 9, 0, 0x41 })]
    public void Plaintext_that_is_not_version_one_evidence_is_refused(byte[] plain) =>
        Assert.Equal((null, RelayMessageEvidence.Malformed), Verify(plain));
}
