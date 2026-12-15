using AgentBridge.Roster;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.AgentEnvelope;

// Signs a framed message with a host's hostSign key. A software key and a TPM-held key differ
// only in how they implement this; the envelope never sees the key.
public interface IEnvelopeSigner
{
    // A P-256 ECDSA/SHA-256 signature over `message` as DER.
    byte[] Sign(ReadOnlySpan<byte> message);
}

public sealed class EcdsaEnvelopeSigner(ECDsa key) : IEnvelopeSigner
{
    public byte[] Sign(ReadOnlySpan<byte> message) =>
        key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
}

// An envelope whose shape is checked but whose signature is not yet: nothing in `Body` may be
// acted on until `Verify` returns.
public sealed class UnverifiedEnvelope
{
    readonly byte[] bodyBytes, signature;

    internal UnverifiedEnvelope(byte[] bodyBytes, byte[] signature, EnvelopeBody body)
    {
        this.bodyBytes = bodyBytes;
        this.signature = signature;
        Body = body;
    }

    // Keep verification bound to the bytes from which Body was parsed.
    public byte[] BodyBytes => bodyBytes.ToArray();
    public byte[] Signature => signature.ToArray();
    public EnvelopeBody Body { get; }

    public const int MaxSkewSeconds = 120;

    // `hostSignPoint` is the uncompressed P-256 point of the hostSign key that the roster binds to
    // `Body.Principal.Add`; resolving it is the caller's job (roster v2). `nowSeconds` is the
    // verifier's clock (Unix seconds): an envelope that has expired, or was issued more than
    // MaxSkewSeconds in the future, is refused. What stays with the caller, because it needs state
    // this library does not hold: that the key really is the one bound to `principal.add` and
    // still current, that `dataSha256` matches the op's bytes (`Body.BindsData`), and replay of
    // `request`.
    public VerifiedEnvelope Verify(ReadOnlySpan<byte> hostSignPoint, long nowSeconds)
    {
        if (!P256.IsPoint(hostSignPoint)) { throw new EnvelopeException(Refusal.Point, "hostSign"); }
        if (!P256.Verify(hostSignPoint, AgentCommandFraming.AgentCommand(bodyBytes), signature)) { throw new EnvelopeException(Refusal.Signature, "sig"); }
        if (nowSeconds >= Body.ExpiresAt) { throw new EnvelopeException(Refusal.Lifetime, "expiresAt"); }
        if (Body.IssuedAt > nowSeconds + MaxSkewSeconds) { throw new EnvelopeException(Refusal.Lifetime, "issuedAt"); }
        return new VerifiedEnvelope(Body, bodyBytes);
    }
}

// SentAt: when the sender first asked to send, in Unix seconds, as the relay message carried it (never part of the
// signed body, whose lifetime is at most two minutes). Null means "use IssuedAt". The receiver sets it only after checking it;
// SentAtIgnored says one was given and failed the check. It orders and prints; nothing else may read it.
public sealed record VerifiedEnvelope(EnvelopeBody Body, byte[] BodyBytes, long? SentAt = null, bool SentAtIgnored = false)
{
    readonly byte[] bodyBytes = BodyBytes.ToArray();
    public byte[] BodyBytes
    {
        get => bodyBytes.ToArray();
        init => bodyBytes = value.ToArray();
    }

    // Authenticated-channel metadata, not signed authority. The receiver journal still grants or demotes.
    public string RequestedPriority { get; init; } = "normal";
    public string? PriorityReason { get; init; }
    public string? Topic { get; init; }
    // The note the receiver delivers in place of data it fetched and checked itself; set only by LiteReceiver.
    public string? StagedNote { get; init; }
}

public static class Envelope
{
    public const int MaxBytes = 2048;

    public static UnverifiedEnvelope Parse(ReadOnlyMemory<byte> bytes)
    {
        if (bytes.Length > MaxBytes) { throw new EnvelopeException(Refusal.TooLarge, "envelope"); }
        using var doc = StrictJson.Parse(bytes, "envelope");
        var o = StrictJson.Object(doc.RootElement, "envelope");
        StrictJson.Members(o, ["body", "sig"], ["body", "sig"], "envelope");

        var bodyText = StrictJson.String(o.GetProperty("body"), "body");
        var sigText = StrictJson.String(o.GetProperty("sig"), "sig");
        if (!Codec.TryBase64Url(bodyText, out var bodyBytes)) { throw new EnvelopeException(Refusal.Base64, "body"); }
        if (!Codec.TryBase64Url(sigText, out var sig)) { throw new EnvelopeException(Refusal.Base64, "sig"); }

        // The outer object is itself canonical, so one envelope has one spelling.
        if (!Encode(bodyBytes, sig).AsSpan().SequenceEqual(bytes.Span)) { throw new EnvelopeException(Refusal.NonCanonical, "envelope"); }

        EnvelopeChecks.CheckSignatureShape(sig, "sig");
        var body = EnvelopeBody.Parse(bodyBytes);
        return new UnverifiedEnvelope(bodyBytes, sig, body);
    }

    public static byte[] Encode(ReadOnlySpan<byte> bodyBytes, ReadOnlySpan<byte> sig) =>
        Encoding.UTF8.GetBytes($"{{\"body\":\"{Codec.Base64Url(bodyBytes)}\",\"sig\":\"{Codec.Base64Url(sig)}\"}}");

    public static byte[] Seal(EnvelopeBody body, IEnvelopeSigner signer)
    {
        var bodyBytes = body.Encode();
        // Encode does not escape (every valid field is plain ASCII), so a body that is not valid
        // would sign to bytes no verifier accepts, or to a different structure. Read it back first.
        EnvelopeBody.Parse(bodyBytes);
        var sig = P256.Normalize(signer.Sign(AgentCommandFraming.AgentCommand(bodyBytes)));
        var envelope = Encode(bodyBytes, sig);
        if (envelope.Length > MaxBytes) { throw new EnvelopeException(Refusal.TooLarge, "envelope"); }
        return envelope;
    }
}
