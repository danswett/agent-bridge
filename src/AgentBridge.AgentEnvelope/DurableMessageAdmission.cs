using System.Security.Cryptography;
using AgentBridge.Roster;
using AgentBridge.Transport;

namespace AgentBridge.AgentEnvelope;

public sealed record DurableMessageClaim(DurableMessageBinding Binding, AgentPrincipal Principal,
    string DataSha256, string Action = "session.reply");

public sealed record DurableMessageGrant(string Account, AgentPrincipal Principal,
    string TargetHost, string TargetSession, string TargetInstance,
    DateTimeOffset ExpiresAt, bool Revoked = false);

// Trusted, current caller snapshot, never fields taken from the capsule. SigningKey must be
// the approved hostSign associated with SenderKey on this account, not a payload-supplied key.
public sealed record DurableMessageContext(string Account, string TargetHost, string TargetSession,
    string TargetInstance, byte[] SenderKey, byte[] SigningKey, P256KeyPair? TargetKey,
    bool Killed, bool SenderApproved, bool TargetApproved, DurableMessageGrant? Grant, DateTimeOffset Now);

public sealed class AdmittedDurableMessage
{
    readonly byte[] body;
    internal AdmittedDurableMessage(DurableMessageClaim claim, byte[] body)
    { Binding = claim.Binding; Principal = claim.Principal; this.body = body; }
    public DurableMessageBinding Binding { get; }
    public AgentPrincipal Principal { get; }
    public byte[] Body => body.ToArray();
}

public static class DurableMessageAdmission
{
    public const string DeviceProofDomain = "agent-bridge durable message device proof v2";

    // The canonical v2 frame (docs/design/durable-message-claim-bytes.md); its CapsuleException codes pass through.
    public static byte[] SigningBytes(DurableMessageClaim claim) => DurableMessageClaimBytes.Encode(claim);

    public static byte[] DeviceProof(P256KeyPair local, byte[] peer, DurableMessageClaim claim)
    {
        var nonce = SHA256.HashData(SigningBytes(claim)); var b = claim.Binding;
        var info = Framing.F(Framing.Label(DeviceProofDomain),
            Framing.Utf8(b.Account), Framing.Utf8(b.SenderHost), Framing.Utf8(b.TargetHost));
        byte[] shared;
        try { shared = local.Dh(peer); }
        catch (CryptographicException) { throw new CapsuleException("device-proof"); }
        try
        {
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, nonce, info);
            try { return Wire.ProofMac(key, nonce, b.Account); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(shared); }
    }

    // signingVersion is the sender's explicit selector; only v2 admits, so nothing downgrades to v1.
    public static AdmittedDurableMessage Admit(int signingVersion, DurableMessageBinding openedBinding, DurableMessageClaim claim,
        ReadOnlySpan<byte> body, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> deviceProof,
        DurableMessageContext current)
    {
        var admitted = Authenticate(signingVersion, openedBinding, claim, body, signature, deviceProof, current, requireLaunchEvidence: true);
        var b = admitted.Binding; var p = admitted.Principal;
        if (current.Grant is not { Revoked: false } g || current.Now >= g.ExpiresAt ||
            g.Account != b.Account || g.Principal != p || g.TargetHost != b.TargetHost ||
            g.TargetSession != b.TargetSession || g.TargetInstance != b.TargetInstance)
        { throw new CapsuleException("grant"); }
        return admitted;
    }

    internal static AdmittedDurableMessage Authenticate(int signingVersion, DurableMessageBinding openedBinding, DurableMessageClaim claim,
        ReadOnlySpan<byte> body, ReadOnlySpan<byte> signature, ReadOnlySpan<byte> deviceProof,
        DurableMessageContext current, bool requireLaunchEvidence)
    {
        if (signingVersion != DurableMessageClaimBytes.SigningVersion) { throw new CapsuleException("signing-version"); }
        var b = claim?.Binding;
        if (b is null || b != openedBinding || b.Version != 1 || b.Request == Guid.Empty ||
            b.Account is not { Length: > 0 and <= 20 } || b.Account.Any(c => c is < '0' or > '9') ||
            (b.Account.Length > 1 && b.Account[0] == '0') ||
            !Text(b.SenderPrincipal) || !Text(b.TargetSession) || !Text(b.TargetInstance))
        { throw new CapsuleException("binding"); }
        if (current is null) { throw new CapsuleException("account"); }
        var senderKey = current.SenderKey?.ToArray();
        var signingKey = current.SigningKey?.ToArray();
        if (!P256.IsPoint(senderKey) || Wire.DeviceId(senderKey!) != b.SenderHost ||
            current.TargetKey is not { } target || Wire.DeviceId(target.Public) != b.TargetHost)
        { throw new CapsuleException("device-proof"); }
        var p = claim!.Principal;
        if (p is null || p.Kind != "agent" || p.Identity is not null || p.Machine != b.SenderHost ||
            p.Add != Codec.Base64Url(SHA256.HashData(senderKey!)) ||
            b.SenderPrincipal != $"agent:{p.Machine}/{p.Session}" || !Text(p.Session, 128) ||
            !Bytes(p.Instance, 12) || !Text(p.Agent, 64) ||
            ((requireLaunchEvidence || !string.IsNullOrEmpty(p.Credential)) && !Bytes(p.Credential, 16)) ||
            ((requireLaunchEvidence || !string.IsNullOrEmpty(p.Launcher)) && !Text(p.Launcher, 64)))
        { throw new CapsuleException("principal"); }
        if (claim.Action != "session.reply") { throw new CapsuleException("action"); }
        if (claim.DataSha256 is not { Length: 43 } || body.Length is < 1 or > 4096)
        { throw new CapsuleException("body-hash"); }
        var frame = SigningBytes(claim);
        var der = P256.ReadDer(signature);
        if (!P256.IsPoint(signingKey) || der is null || !P256.IsLowS(der.Value.S) ||
            !P256.Verify(signingKey!, frame, signature))
        { throw new CapsuleException("signature"); }
        if (deviceProof.Length != SHA256.HashSizeInBytes) { throw new CapsuleException("device-proof"); }
        var expected = DeviceProof(target, senderKey!, claim);
        if (!CryptographicOperations.FixedTimeEquals(expected, deviceProof))
        { throw new CapsuleException("device-proof"); }
        var data = body.ToArray();
        if (!Codec.TryBase64Url(claim.DataSha256, out var hash) ||
            !CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(data)))
        { throw new CapsuleException("body-hash"); }
        if (current.Account != b.Account) { throw new CapsuleException("account"); }
        if (current.Killed) { throw new CapsuleException("killed"); }
        if (!current.SenderApproved || !current.TargetApproved) { throw new CapsuleException("device-approval"); }
        if (current.TargetHost != b.TargetHost || current.TargetSession != b.TargetSession ||
            current.TargetInstance != b.TargetInstance) { throw new CapsuleException("target-incarnation"); }
        return new(claim, data);
    }

    static bool Text(string? value, int max = 256) => value is { Length: > 0 } && value.Length <= max
        && value.All(c => c is >= '!' and <= '~');
    static bool Bytes(string? value, int count) =>
        value is not null && value.Length == (count * 4 + 2) / 3 &&
        Codec.TryBase64Url(value, out var bytes) && bytes.Length == count;
}
