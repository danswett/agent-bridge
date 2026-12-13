using System.Buffers.Binary;
using System.Text;
using AgentBridge.AgentEnvelope;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// O1 (docs/design/relay-store-and-forward-slices.md): a relay capsule's plaintext carries the sender's signed lite envelope over its
// text, so the receiving host verifies who sent it by the lite rule, not by relay-visible metadata. Layout: version 1, the envelope's
// length (2 bytes, big-endian), the envelope, then the UTF-8 text. The signing key comes only from this account's pinned own-peer
// record for the sender host, never from live presence: an unpinned or cleared (revoked) host fails closed and the capsule stays
// queued unopened at the relay. Freshness is judged at the relay's acceptance (Engineering, O1 amendment b): issued no more than the
// envelope lifetime (120 s) before acceptedAt and no more than the lite skew (5 s) after it, so a stockpiled envelope cannot be put
// later; a held capsule is not re-aged at drain or restart (the relay TTL is O2), and the lane consumes a request id once acknowledged.
internal static class RelayMessageEvidence
{
    const byte Version = 1;
    public const string Malformed = "evidence-malformed", NotPinned = "sender-not-pinned", Binding = "evidence-binding";

    public static byte[] Pack(ReadOnlySpan<byte> envelope, ReadOnlySpan<byte> text)
    {
        if (envelope.Length is < 1 or > ushort.MaxValue) { throw new CapsuleException("size"); }
        var plain = new byte[3 + envelope.Length + text.Length];
        plain[0] = Version;
        BinaryPrimitives.WriteUInt16BigEndian(plain.AsSpan(1), (ushort)envelope.Length);
        envelope.CopyTo(plain.AsSpan(3));
        text.CopyTo(plain.AsSpan(3 + envelope.Length));
        return plain;
    }

    // Null and the verified text, or a fixed refusal code. `self` is this host's device id, `account` its signed-in account.
    public static (string? Text, string? Refusal) Verify(ReadOnlySpan<byte> plain, RelayMessageDelivery d, string account, string self, ILitePeers? peers)
    {
        if (plain.Length < 4 || plain[0] != Version) { return (null, Malformed); }
        var length = BinaryPrimitives.ReadUInt16BigEndian(plain[1..]);
        if (length < 1 || plain.Length - 3 - length < 1) { return (null, Malformed); }
        var data = plain[(3 + length)..];
        string text;
        try { text = new UTF8Encoding(false, true).GetString(data); }
        catch (DecoderFallbackException) { return (null, Malformed); }
        if (text.Length > LiteReceiver.MaxText) { return (null, Malformed); }
        UnverifiedEnvelope envelope;
        try { envelope = Envelope.Parse(plain.Slice(3, length).ToArray()); }
        catch (EnvelopeException e) { return (null, e.Code); }
        if (peers is null || !peers.TryFind(d.SenderHost, out var peer)) { return (null, NotPinned); }
        var b = envelope.Body;
        if (b.IssuedAt > d.AcceptedAt + LiteProfile.MaxClockSkewSeconds || b.IssuedAt < d.AcceptedAt - EnvelopeBody.MaxLifetimeSeconds) { return (null, Refusal.Lifetime); }
        try { LiteProfile.Check(envelope, peer.SignPoint, account, data, b.IssuedAt); }
        catch (EnvelopeException e) { return (null, e.Code); }
        var p = b.Principal;
        if (b.Request != d.Request.ToString("D") || p.Kind != "agent" || p.Machine != d.SenderHost || d.Principal != $"agent:{d.SenderHost}/{p.Session}"
            || b.Target.Machine != self || b.Target.Session != d.Session) { return (null, Binding); }
        return (text, null);
    }
}
