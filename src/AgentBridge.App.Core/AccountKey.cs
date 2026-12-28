using System.Security.Cryptography;
using AgentBridge.Roster;

namespace AgentBridge.App.Core;

public sealed class AccountKeyException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public record AccountKeyContext(string Account, string Generation, string Epoch);
public sealed record AccountKeyWrapContext(string Account, string Generation, string Epoch,
    string Recipient, string AddHash, string ManifestHash) : AccountKeyContext(Account, Generation, Epoch);

// Primitives only: callers MUST first authenticate the current manifest/history/presence and
// exact ACTIVE person admission. No production caller until storage and epoch cutover are ready.
public static class AccountKey
{
    static byte[] Label(string name) => Framing.Label($"agent-bridge account {name} v1");
    static byte[] Fixed(byte[]? value, int size) =>
        value is not null && value.Length == size ? value : throw new AccountKeyException("length");
    static byte[] Hex(string? value, int size)
    {
        if (value is null || value.Length != size * 2 || value.Any(c => c is not (>= '0' and <= '9' or >= 'a' and <= 'f')))
            throw new AccountKeyException("context");
        return Convert.FromHexString(value);
    }

    static void Check(AccountKeyContext c)
    {
        if (c.Account is not { Length: > 0 and <= 20 } || c.Account.Any(ch => ch is < '0' or > '9'))
            throw new AccountKeyException("context");
        Hex(c.Generation, 16);
        Hex(c.Epoch, 16);
        if (c is AccountKeyWrapContext w) { Hex(w.Recipient, 16); Hex(w.AddHash, 32); Hex(w.ManifestHash, 32); }
    }

    internal static byte[] RecordInfo(AccountKeyContext c, string kind, string id)
    {
        Check(c);
        if (kind is not ("order" or "marker") || id is not { Length: > 0 and <= 32 }
            || id.Any(ch => ch is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new AccountKeyException("record");
        return Framing.F(Label("record key"), Framing.Utf8(c.Account), Framing.Utf8(c.Generation),
            Framing.Utf8(kind), Framing.Utf8(id));
    }

    public static byte[] DeriveRecordKey(byte[] epochKey, AccountKeyContext c, string kind, string id)
    {
        var info = RecordInfo(c, kind, id);
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, Fixed(epochKey, 32), 32, Hex(c.Epoch, 16), info);
    }

    internal static byte[] WrapSalt(AccountKeyWrapContext c) => SHA256.HashData(Framing.F(Label("key wrap salt"),
        Framing.Utf8(c.Account), Framing.Utf8(c.Generation), Hex(c.Epoch, 16)));
    internal static byte[] WrapInfo(AccountKeyWrapContext c, byte[] ephemeralPublic) =>
        Framing.F(Label("key wrap"), Hex(c.Recipient, 16), Hex(c.AddHash, 32), ephemeralPublic);
    internal static byte[] WrapAad(AccountKeyWrapContext c, byte[] header) => Framing.F(Label("key wrap aad"),
        Framing.Utf8(c.Account), Framing.Utf8(c.Generation), Hex(c.ManifestHash, 32), Hex(c.AddHash, 32), header[..103]);

    // Section 3's key commitment, for a manifest that names it (section 6's Phase 1 profile).
    public static byte[] KeyCommitment(byte[] epochKey, AccountKeyContext c)
    {
        Check(c);
        var input = Framing.F(Label("key commitment"), Framing.Utf8(c.Account), Framing.Utf8(c.Generation),
            Hex(c.Epoch, 16), Fixed(epochKey, 32));
        try { return SHA256.HashData(input); }
        finally { CryptographicOperations.ZeroMemory(input); }
    }

    internal static byte[] PublicPoint(ECDiffieHellman key)
    {
        var p = key.ExportParameters(false);
        if (p.Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value) throw new AccountKeyException("key");
        return [4, .. Fixed(p.Q.X, 32), .. Fixed(p.Q.Y, 32)];
    }

    // Raw ECDH, the shared point's X coordinate: what P256KeyPair.Dh gives for a key the TPM keeps.
    internal static byte[] Agree(ECDiffieHellman key, byte[] point)
    {
        using var peer = ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256,
            Q = new ECPoint { X = point[1..33], Y = point[33..65] },
        });
        return key.DeriveRawSecretAgreement(peer.PublicKey);
    }

    internal static byte[] Kek(ECDiffieHellman key, byte[] point, byte[] ephemeralPublic, AccountKeyWrapContext c) =>
        Kek(peer => Agree(key, peer), point, ephemeralPublic, c);

    // agree is only ever called with a point on the curve.
    internal static byte[] Kek(Func<byte[], byte[]> agree, byte[] point, byte[] ephemeralPublic, AccountKeyWrapContext c)
    {
        if (!P256.IsPoint(point)) throw new AccountKeyException("point");
        var shared = agree(point);
        try { return HKDF.DeriveKey(HashAlgorithmName.SHA256, Fixed(shared, 32), 32, WrapSalt(c), WrapInfo(c, ephemeralPublic)); }
        finally { CryptographicOperations.ZeroMemory(shared); }
    }

    static void CheckRecipient(byte[] point, AccountKeyWrapContext c)
    {
        if (!P256.IsPoint(point)) throw new AccountKeyException("point");
        if (!SHA256.HashData(point).AsSpan(0, 16).SequenceEqual(Hex(c.Recipient, 16)))
            throw new AccountKeyException("recipient");
    }

    public static byte[] WrapEpochKey(byte[] epochKey, AccountKeyWrapContext c, byte[] recipientPoint) =>
        WrapEpochKey(epochKey, c, recipientPoint, () => ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256),
            nonce => RandomNumberGenerator.Fill(nonce));

    internal static byte[] WrapEpochKey(byte[] epochKey, AccountKeyWrapContext c, byte[] recipientPoint,
        Func<ECDiffieHellman> createEphemeral, Action<byte[]> fillNonce)
    {
        Check(c);
        CheckRecipient(recipientPoint, c);
        Fixed(epochKey, 32);
        using var ephemeral = createEphemeral();
        var point = PublicPoint(ephemeral);
        var output = new byte[163];
        "ABKW\x01\x00"u8.CopyTo(output);
        Hex(c.Epoch, 16).CopyTo(output, 6);
        Hex(c.Recipient, 16).CopyTo(output, 22);
        point.CopyTo(output, 38);
        var nonce = new byte[12];
        fillNonce(nonce);
        nonce.CopyTo(output, 103);
        var kek = Kek(ephemeral, recipientPoint, point, c);
        try
        {
            using var aes = new AesGcm(kek, 16);
            aes.Encrypt(nonce, epochKey, output.AsSpan(115, 32), output.AsSpan(147, 16), WrapAad(c, output));
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(kek); }
    }

    // expectedCommitment comes from the authenticated current manifest, NEVER from the wrap.
    public static byte[] UnwrapEpochKey(ECDiffieHellman recipientKey, AccountKeyWrapContext c,
        byte[] sealedBytes, byte[] expectedCommitment) =>
        UnwrapEpochKey(PublicPoint(recipientKey), peer => Agree(recipientKey, peer), c, sealedBytes, expectedCommitment);

    // The recipient's key as its public point and raw ECDH, so a key whose private half cannot leave (a TPM's) opens it too.
    public static byte[] UnwrapEpochKey(byte[] recipientPoint, Func<byte[], byte[]> agree, AccountKeyWrapContext c,
        byte[] sealedBytes, byte[] expectedCommitment)
    {
        Check(c);
        var input = Fixed(sealedBytes, 163).ToArray();
        Fixed(expectedCommitment, 32);
        if (!input.AsSpan(0, 6).SequenceEqual("ABKW\x01\x00"u8)) throw new AccountKeyException("format");
        if (!input.AsSpan(6, 16).SequenceEqual(Hex(c.Epoch, 16))) throw new AccountKeyException("epoch");
        if (!input.AsSpan(22, 16).SequenceEqual(Hex(c.Recipient, 16))) throw new AccountKeyException("recipient");
        CheckRecipient(recipientPoint, c);
        var point = input[38..103];
        var kek = Kek(agree, point, point, c);
        var key = new byte[32];
        var accepted = false;
        try
        {
            using var aes = new AesGcm(kek, 16);
            aes.Decrypt(input.AsSpan(103, 12), input.AsSpan(115, 32), input.AsSpan(147, 16), key, WrapAad(c, input));
            if (!CryptographicOperations.FixedTimeEquals(KeyCommitment(key, c), expectedCommitment))
                throw new AccountKeyException("commitment");
            accepted = true;
            return key;
        }
        catch (AuthenticationTagMismatchException) { throw new AccountKeyException("tag"); }
        finally
        {
            CryptographicOperations.ZeroMemory(kek);
            if (!accepted) CryptographicOperations.ZeroMemory(key);
        }
    }
}
