using System.Security.Cryptography;
using System.Text.Json;

namespace AgentBridge.Transport;

public sealed record DurableMessageBinding(string Account, string SenderHost, string SenderPrincipal,
    string TargetHost, string TargetSession, string TargetInstance, Guid Request, int Version = 1);

public sealed class CapsuleException(string code) : Exception("Durable message capsule: " + code)
{
    public string Code => code;
}

public static class DurableMessageCapsule
{
    public const int MaxBytes = 16 * 1024;
    // ABMC | version byte | ephemeral SEC1 point (65) | salt (32) | nonce (12),
    // then ciphertext and GCM tag. AAD is domain | header | default UTF-8 JSON
    // of DurableMessageBinding in declaration order; HKDF info binds both public keys.
    const int Header = 114, Tag = 16;
    public const int MaxPlaintextBytes = MaxBytes - Header - Tag;
    static readonly byte[] Domain = "agent-bridge durable message capsule v1\0"u8.ToArray();

    // Encryption only: the plaintext must retain sender evidence for a separate admission
    // profile. Successful decryption never authenticates the claimed sender or authorizes keys.
    public static byte[] Seal(ReadOnlySpan<byte> plaintext, DurableMessageBinding binding, byte[]? targetPublic)
    {
        Validate(binding);
        if (plaintext.Length is < 1 or > MaxPlaintextBytes) { throw new CapsuleException("size"); }
        var recipient = targetPublic?.ToArray();
        CheckKey(recipient, binding.TargetHost);
        using var ephemeral = P256KeyPair.Generate();
        var output = new byte[Header + plaintext.Length + Tag];
        "ABMC"u8.CopyTo(output); output[4] = 1;
        ephemeral.Public.CopyTo(output, 5);
        RandomNumberGenerator.Fill(output.AsSpan(70, 32));
        RandomNumberGenerator.Fill(output.AsSpan(102, 12));
        var key = Derive(ephemeral, recipient!, output.AsSpan(70, 32),
            [.. Domain, .. ephemeral.Public, .. recipient!]);
        try
        {
            using var aes = new AesGcm(key, Tag);
            aes.Encrypt(output.AsSpan(102, 12), plaintext, output.AsSpan(Header, plaintext.Length),
                output.AsSpan(Header + plaintext.Length, Tag), Aad(binding, output.AsSpan(0, Header)));
            return output;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    // Expected routing comes from the receiver's exact context, not capsule metadata.
    // No disk access, key creation, discovery, resealing, retargeting or channel state.
    public static byte[] Open(ReadOnlySpan<byte> capsule, DurableMessageBinding expected, P256KeyPair? targetKey)
    {
        Validate(expected);
        if (capsule.Length is <= Header + Tag or > MaxBytes) { throw new CapsuleException("size"); }
        // A delegated key provider may run while the caller reuses its input buffer.
        capsule = capsule.ToArray();
        if (!capsule[..4].SequenceEqual("ABMC"u8)) { throw new CapsuleException("format"); }
        if (capsule[4] != 1) { throw new CapsuleException("version"); }
        CheckKey(targetKey?.Public, expected.TargetHost);
        var peer = capsule.Slice(5, 65).ToArray();
        try { P256KeyPair.AssertOnCurve(peer); }
        catch (CryptographicException) { throw new CapsuleException("authentication"); }
        var key = Derive(targetKey!, peer, capsule.Slice(70, 32), [.. Domain, .. peer, .. targetKey!.Public]);
        var plain = new byte[capsule.Length - Header - Tag];
        try
        {
            using var aes = new AesGcm(key, Tag);
            aes.Decrypt(capsule.Slice(102, 12), capsule.Slice(Header, plain.Length), capsule[^Tag..],
                plain, Aad(expected, capsule[..Header]));
            return plain;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plain);
            throw new CapsuleException("authentication");
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    static byte[] Derive(P256KeyPair local, byte[] peer, ReadOnlySpan<byte> salt, byte[] info)
    {
        byte[] shared;
        try { shared = local.Dh(peer); }
        catch (CryptographicException) { throw new CapsuleException("key-unavailable"); }
        try { return HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, salt.ToArray(), info); }
        finally { CryptographicOperations.ZeroMemory(shared); }
    }

    static byte[] Aad(DurableMessageBinding binding, ReadOnlySpan<byte> header) =>
        [.. Domain, .. header, .. JsonSerializer.SerializeToUtf8Bytes(binding)];

    static void CheckKey(byte[]? point, string host)
    {
        if (point is null) { throw new CapsuleException("key-unavailable"); }
        try { P256KeyPair.AssertOnCurve(point); }
        catch (CryptographicException) { throw new CapsuleException("key-unavailable"); }
        if (Wire.DeviceId(point) != host) { throw new CapsuleException("key-changed"); }
    }

    static void Validate(DurableMessageBinding binding)
    {
        if (binding is null) { throw new CapsuleException("binding"); }
        if (binding.Version != 1) { throw new CapsuleException("version"); }
        if (binding.Account is not { Length: > 0 and <= 20 } || binding.Account.Any(c => c is < '0' or > '9') ||
            (binding.Account.Length > 1 && binding.Account[0] == '0') ||
            !Device(binding.SenderHost) || !Device(binding.TargetHost) ||
            !Text(binding.SenderPrincipal) || !Text(binding.TargetSession) || !Text(binding.TargetInstance) ||
            binding.Request == Guid.Empty)
        { throw new CapsuleException("binding"); }
    }

    static bool Device(string? value) => Wire.IsDeviceId(value) && value == value!.ToLowerInvariant();
    static bool Text(string? value) => value is { Length: > 0 and <= 256 } && value.All(c => c is >= '!' and <= '~');
}
