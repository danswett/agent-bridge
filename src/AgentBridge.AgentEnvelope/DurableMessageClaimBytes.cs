using System.Buffers.Binary;
using System.Text;
using AgentBridge.Roster;
using AgentBridge.Transport;

namespace AgentBridge.AgentEnvelope;

// Claim-signing version 2 (docs/design/durable-message-claim-bytes.md): the one byte spelling of
// a durable message claim, independent of any serializer. Five roster-framed parts: the
// admission-v2 domain, the eight-part Binding frame, the nine-part Principal frame, DataSha256 and
// Action. Each field has one ASCII spelling and a bound; anything else is a fixed refusal, never
// bytes for a partial claim. Computed SenderId is not signed. DurableMessageAdmission signs and
// verifies exactly this frame when the sender selects SigningVersion.
public static class DurableMessageClaimBytes
{
    public const int SigningVersion = 2;
    public const string AdmissionDomain = "agent-bridge durable message admission v2";
    // The largest frame the field bounds allow once SenderPrincipal is derived from Machine/Session.
    public const int MaxFrameBytes = 1362;

    public static byte[] Encode(DurableMessageClaim claim)
    {
        Check(claim);
        var (b, p) = (claim.Binding, claim.Principal);
        var frame = Framing.F(
            A(AdmissionDomain),
            Framing.F(A(b.Account), A(b.SenderHost), A(b.SenderPrincipal), A(b.TargetHost),
                A(b.TargetSession), A(b.TargetInstance), A(b.Request.ToString("D")), A("1")),
            Framing.F(A(p.Machine), A(p.Add), A(p.Session), A(p.Instance), Optional(p.Credential),
                A(p.Agent), Optional(p.Launcher), A(p.Kind), [0]),
            A(claim.DataSha256), A(claim.Action));
        return frame.Length <= MaxFrameBytes ? frame : throw new CapsuleException("size");
    }

    public static DurableMessageClaim Decode(ReadOnlySpan<byte> frame)
    {
        if (frame.Length > MaxFrameBytes) { throw new CapsuleException("size"); }
        var top = Parts(frame, 5, "format");
        if (T(top[0]) != AdmissionDomain) { throw new CapsuleException("signing-version"); }
        var b = Parts(top[1], 8, "binding");
        var p = Parts(top[2], 9, "principal");
        // Guid parsing alone would also take uppercase; only the lowercase "D" spelling is v2.
        if (!Guid.TryParseExact(T(b[6]), "D", out var request) || request.ToString("D") != T(b[6]) || T(b[7]) != "1")
        { throw new CapsuleException("binding"); }
        if (p[8] is not [0]) { throw new CapsuleException("principal"); }
        var claim = new DurableMessageClaim(
            new(T(b[0]), T(b[1]), T(b[2]), T(b[3]), T(b[4]), T(b[5]), request, 1),
            new(T(p[0]), T(p[1]), T(p[2]), T(p[3]), Optional(p[4]), T(p[5]), Optional(p[6]), T(p[7]), Identity: null),
            T(top[3]), T(top[4]));
        Check(claim);
        return claim;
    }

    static void Check(DurableMessageClaim claim)
    {
        var b = claim?.Binding ?? throw new CapsuleException("binding");
        if (!Account(b.Account) || !Codec.IsId(b.SenderHost ?? "") || !Codec.IsId(b.TargetHost ?? "") ||
            !Text(b.TargetSession, 256) || !Text(b.TargetInstance, 256) || b.Request == Guid.Empty || b.Version != 1)
        { throw new CapsuleException("binding"); }
        var p = claim.Principal ?? throw new CapsuleException("principal");
        if (p.Machine != b.SenderHost || !Base64(p.Add, 32) || !Text(p.Session, 128) || !Base64(p.Instance, 12) ||
            (!string.IsNullOrEmpty(p.Credential) && !Base64(p.Credential, 16)) || !Text(p.Agent, 64) ||
            (!string.IsNullOrEmpty(p.Launcher) && !Text(p.Launcher, 64)) || p.Kind != "agent" ||
            p.Identity is not null || b.SenderPrincipal != $"agent:{p.Machine}/{p.Session}")
        { throw new CapsuleException("principal"); }
        if (!Base64(claim.DataSha256, 32)) { throw new CapsuleException("body-hash"); }
        if (claim.Action != "session.reply") { throw new CapsuleException("action"); }
    }

    // Exactly `count` length-prefixed parts filling the frame; a length is checked against the
    // bytes actually left before anything is copied.
    static byte[][] Parts(ReadOnlySpan<byte> frame, int count, string code)
    {
        var parts = new byte[count][];
        for (var i = 0; i < count; i++)
        {
            if (frame.Length < 4) { throw new CapsuleException(code); }
            var length = BinaryPrimitives.ReadUInt32BigEndian(frame);
            if (length > (uint)(frame.Length - 4)) { throw new CapsuleException(code); }
            parts[i] = frame.Slice(4, (int)length).ToArray();
            frame = frame[(4 + (int)length)..];
        }
        return frame.IsEmpty ? parts : throw new CapsuleException(code);
    }

    // Printable non-space ASCII (33-126) only, so ASCII encoding is exactly one byte per character.
    static bool Text(string? text, int max) =>
        text is { Length: > 0 } && text.Length <= max && text.All(c => c is >= '!' and <= '~');

    static bool Account(string? text) =>
        text is { Length: >= 1 and <= 20 } && text.All(char.IsAsciiDigit) && (text.Length == 1 || text[0] != '0');

    // The exact unpadded length is checked first, so an oversized value is refused before decoding.
    static bool Base64(string? text, int bytes) =>
        text?.Length == (bytes * 4 + 2) / 3 && Codec.TryBase64Url(text, out var decoded) && decoded.Length == bytes;

    static byte[] A(string text) => Encoding.ASCII.GetBytes(text);

    static byte[] Optional(string? text) => text is null ? [0] : [1, .. A(text)];

    static string Optional(byte[] part) => part switch
    {
        [0] => null!,
        [1, .. var value] => T(value),
        _ => throw new CapsuleException("principal"),
    };

    // Byte-for-character, so a non-ASCII byte becomes a character Text refuses rather than a
    // replacement character.
    static string T(byte[] part) => Encoding.Latin1.GetString(part);
}
