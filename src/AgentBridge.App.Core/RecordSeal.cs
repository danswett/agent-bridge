using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace AgentBridge.App.Core;

public sealed class RecordSealException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed record RecordSealContext(string Account, string Kind, string Id);
public sealed record RecordSealFields(byte[] EpochId, byte[] Writer, ulong Counter, byte[] Predecessor);
public sealed record RecordChainFields(byte[] Writer, ulong Counter, byte[] Predecessor);
public sealed record OpenedRecord(byte[] EpochId, byte[] Writer, ulong Counter, byte[] Predecessor,
    byte[] Nonce, byte[] PlaintextBytes);

// Envelope only: callers validate plaintext and roster/epoch admission and retain authenticated floors.
public static class RecordSeal
{
    public const int MaxBytes = 65536;
    public const int Overhead = 106;

    static byte[] Fixed(byte[]? bytes, int length, string code) =>
        bytes is not null && bytes.Length == length ? bytes : throw new RecordSealException(code);

    static byte[] ObjectBytes(byte[]? bytes)
    {
        if (bytes is null) throw new RecordSealException("bad-object");
        if (bytes.Length > MaxBytes) throw new RecordSealException("too-large");
        if (bytes.Length < Overhead) throw new RecordSealException("too-short");
        var copy = bytes.ToArray();
        if (!copy.AsSpan(0, 6).SequenceEqual("ABSR\x01\x00"u8)) throw new RecordSealException("bad-format");
        return copy;
    }

    static byte[] Aad(RecordSealContext context, byte[] header)
    {
        if (context.Account is not { Length: > 0 and <= 20 } || context.Account.Any(c => c is < '0' or > '9')
            || context.Kind is not ("order" or "marker" or "keywrap" or "manifest" or "fleet")
            || context.Id is not { Length: > 0 and <= 32 }
            || context.Id.Any(c => c is not (>= 'a' and <= 'z' or >= '0' and <= '9' or '-')))
            throw new RecordSealException("bad-context");
        var prefix = Encoding.ASCII.GetBytes($"abr1\0{context.Account}\0{context.Kind}\0{context.Id}\0");
        var aad = new byte[prefix.Length + 78];
        prefix.CopyTo(aad, 0);
        header.AsSpan(0, 78).CopyTo(aad.AsSpan(prefix.Length));
        return aad;
    }

    static void CheckCounter(byte[] writer, ulong counter, IReadOnlyDictionary<string, ulong>? counters)
    {
        if (counters is not null && counters.TryGetValue(Convert.ToHexStringLower(writer), out var floor) && counter < floor)
            throw new RecordSealException("backward-counter");
    }

    public static RecordChainFields ChainFields(byte[] writer, ulong counter,
        IReadOnlyDictionary<string, ulong>? counters = null, byte[]? lastSealed = null)
    {
        var copy = Fixed(writer, 16, "bad-header").ToArray();
        CheckCounter(copy, counter, counters);
        var predecessor = lastSealed is null ? new byte[32] : SHA256.HashData(ObjectBytes(lastSealed));
        return new(copy, counter, predecessor);
    }

    public static byte[] Seal(byte[] recordKey, RecordSealContext context, RecordSealFields fields, byte[]? plaintextBytes) =>
        Seal(recordKey, context, fields, plaintextBytes, nonce => RandomNumberGenerator.Fill(nonce));

    // Per-call injection is internal to keep deterministic nonces out of the public sealing API.
    internal static byte[] Seal(byte[] recordKey, RecordSealContext context, RecordSealFields fields,
        byte[]? plaintextBytes, Action<byte[]> fillNonce)
    {
        if (plaintextBytes is null) throw new RecordSealException("bad-plaintext");
        if (plaintextBytes.Length > MaxBytes - Overhead) throw new RecordSealException("too-large");
        var sealedBytes = new byte[plaintextBytes.Length + Overhead];
        "ABSR\x01\x00"u8.CopyTo(sealedBytes);
        Fixed(fields.EpochId, 16, "bad-header").CopyTo(sealedBytes, 6);
        Fixed(fields.Writer, 16, "bad-header").CopyTo(sealedBytes, 22);
        BinaryPrimitives.WriteUInt64BigEndian(sealedBytes.AsSpan(38, 8), fields.Counter);
        Fixed(fields.Predecessor, 32, "bad-header").CopyTo(sealedBytes, 46);
        var aad = Aad(context, sealedBytes);
        var nonce = new byte[12];
        fillNonce(nonce);
        nonce.CopyTo(sealedBytes, 78);
        using var aes = new AesGcm(Fixed(recordKey, 32, "bad-key"), 16);
        aes.Encrypt(nonce, plaintextBytes, sealedBytes.AsSpan(90, plaintextBytes.Length), sealedBytes.AsSpan(^16), aad);
        return sealedBytes;
    }

    public static OpenedRecord Open(byte[] recordKey, RecordSealContext context, byte[]? sealedBytes,
        IReadOnlyDictionary<string, ulong>? counters = null)
    {
        var sealedCopy = ObjectBytes(sealedBytes);
        var aad = Aad(context, sealedCopy);
        using var aes = new AesGcm(Fixed(recordKey, 32, "bad-key"), 16);
        var plaintext = new byte[sealedCopy.Length - Overhead];
        var accepted = false;
        try
        {
            aes.Decrypt(sealedCopy.AsSpan(78, 12), sealedCopy.AsSpan(90, plaintext.Length),
                sealedCopy.AsSpan(^16), plaintext, aad);
            var writer = sealedCopy[22..38];
            var counter = BinaryPrimitives.ReadUInt64BigEndian(sealedCopy.AsSpan(38, 8));
            CheckCounter(writer, counter, counters);
            var opened = new OpenedRecord(sealedCopy[6..22], writer, counter, sealedCopy[46..78],
                sealedCopy[78..90], plaintext);
            accepted = true;
            return opened;
        }
        catch (AuthenticationTagMismatchException) { throw new RecordSealException("bad-tag"); }
        finally
        {
            if (!accepted) CryptographicOperations.ZeroMemory(plaintext);
        }
    }
}
