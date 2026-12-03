using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using AgentBridge.Roster;
using Xunit;

public sealed partial class AccountKeyTests
{
    static readonly JsonNode V = JsonNode.Parse(File.ReadAllText(
        Path.Combine(AppContext.BaseDirectory, "fixtures", "account-key.json")))!;
    static string Text(JsonNode node, string key) => node[key]!.GetValue<string>();
    static byte[] Hex(JsonNode node, string key) => Convert.FromHexString(Text(node, key));
    static AccountKeyWrapContext Context(JsonNode? changes = null)
    {
        string Field(string name) => changes?[name]?.GetValue<string>() ?? Text(V["context"]!, name);
        return new(Field("account"), Field("generation"), Field("epoch"), Field("recipient"), Field("add"), Field("manifestHash"));
    }
    static byte[] Key => Hex(V["context"]!, "key");
    static byte[] Sealed => Hex(V["wrap"]!, "sealed");
    static byte[] Commitment => Codec.FromBase64Url(Text(JsonNode.Parse(Text(V["manifest"]!, "body"))!, "commitment"), 32, "commitment");
    static byte[] RecipientPoint => Convert.FromHexString(
        "047cf27b188d034f7e8a52380304b51ac3c08969e277f21b35a60b48fc4766997807775510db8ed040293d9ac69f7430dbba7dade63ce982299e04b79d227873d1");
    // PUBLIC TEST-ONLY scalars, as specified by the vector file.
    static ECDiffieHellman Private(int scalar, byte[] point)
    {
        var d = new byte[32]; d[^1] = (byte)scalar;
        return ECDiffieHellman.Create(new ECParameters
        {
            Curve = ECCurve.NamedCurves.nistP256, D = d,
            Q = new ECPoint { X = point[1..33], Y = point[33..65] },
        });
    }
    static byte[] Open(byte[]? input = null, AccountKeyWrapContext? context = null, byte[]? commitment = null)
    {
        using var recipient = Private(2, RecipientPoint);
        return AccountKey.UnwrapEpochKey(recipient, context ?? Context(), input ?? Sealed, commitment ?? Commitment);
    }
    static void Refuses(string code, Func<byte[]> action)
    {
        byte[]? returned = null;
        Assert.Equal(code, Assert.Throws<AccountKeyException>(() => { returned = action(); }).Code);
        Assert.Null(returned);
    }

    [Fact]
    public void Record_derivation_replays_bytes_and_separates_every_record_context()
    {
        var c = Context();
        Assert.Equal(Hex(V["record"]!, "salt"), Convert.FromHexString(c.Epoch));
        Assert.Equal(Hex(V["record"]!, "info"), AccountKey.RecordInfo(c, "order", "yours"));
        Assert.Equal(Hex(V["record"]!, "key"), AccountKey.DeriveRecordKey(Key, c, "order", "yours"));
        foreach (var other in new[] { c with { Account = "12346" }, c with { Generation = new string('5', 32) },
            c with { Epoch = new string('6', 32) } })
            Assert.NotEqual(Hex(V["record"]!, "key"), AccountKey.DeriveRecordKey(Key, other, "order", "yours"));
        Assert.NotEqual(Hex(V["record"]!, "key"), AccountKey.DeriveRecordKey(Key, c, "marker", "yours"));
        Assert.NotEqual(Hex(V["record"]!, "key"), AccountKey.DeriveRecordKey(Key, c, "order", "another"));
    }

    [Fact]
    public void Both_wrap_vectors_and_all_intermediate_bytes_replay_exactly()
    {
        foreach (var successor in new[] { false, true })
        {
            var expected = successor ? Hex(V["successor"]!, "sealed") : Sealed;
            var c = successor ? Context() with { ManifestHash = Text(V["successor"]!, "manifestHash") } : Context();
            var point = expected[38..103];
            ECDiffieHellman? ephemeral = null;
            var actual = AccountKey.WrapEpochKey(Key, c, RecipientPoint,
                () => ephemeral = Private(successor ? 4 : 1, point), nonce => expected[103..115].CopyTo(nonce, 0));
            Assert.Equal(expected, actual);
            Assert.Equal(Key, Open(actual, c));
            Assert.Throws<ObjectDisposedException>(() => ephemeral!.ExportParameters(false));
            if (successor) continue;
            Assert.Equal(Hex(V["wrap"]!, "header"), actual[..115]);
            Assert.Equal(Hex(V["wrap"]!, "salt"), AccountKey.WrapSalt(c));
            Assert.Equal(Hex(V["wrap"]!, "info"), AccountKey.WrapInfo(c, point));
            Assert.Equal(Hex(V["wrap"]!, "aad"), AccountKey.WrapAad(c, actual));
            using var sender = Private(1, point);
            using var recipient = Private(2, RecipientPoint);
            Assert.Equal(Hex(V["wrap"]!, "shared"), sender.DeriveRawSecretAgreement(recipient.PublicKey));
            Assert.Equal(Hex(V["wrap"]!, "kek"), AccountKey.Kek(sender, RecipientPoint, point, c));
        }
        Refuses("tag", () => Open(Sealed, Context() with { ManifestHash = Text(V["successor"]!, "manifestHash") }));
        Refuses("tag", () => Open(Hex(V["successor"]!, "sealed")));
    }

    [Fact]
    public void Every_refused_context_corrupted_field_and_size_returns_no_key()
    {
        foreach (var change in V["refusedContexts"]!.AsArray())
            Refuses(change!["epoch"] is not null ? "epoch" : change["recipient"] is not null ? "recipient" : "tag",
                () => Open(context: Context(change)));
        foreach (var (at, code) in new[] { (0, "format"), (4, "format"), (5, "format"), (6, "epoch"),
            (22, "recipient"), (38, "point"), (70, "point"), (103, "tag"), (115, "tag"), (162, "tag") })
        {
            var input = Sealed; input[at] ^= 1;
            Refuses(code, () => Open(input));
        }
        foreach (var size in new[] { 0, 162, 164 })
            Refuses("length", () => Open(new byte[size]));
        var wrongKey = Sealed;
        using var aes = new AesGcm(Hex(V["wrap"]!, "kek"), 16);
        aes.Encrypt(wrongKey.AsSpan(103, 12), new byte[32], wrongKey.AsSpan(115, 32),
            wrongKey.AsSpan(147, 16), Hex(V["wrap"]!, "aad"));
        Refuses("commitment", () => Open(wrongKey));
        Refuses("commitment", () => Open(commitment: new byte[32]));
        var commandKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, Hex(V["wrap"]!, "shared"), 32,
            Hex(V["wrap"]!, "salt"), Framing.F(Framing.Label("agent-bridge command v1")));
        using var commandAes = new AesGcm(commandKey, 16);
        commandAes.Encrypt(wrongKey.AsSpan(103, 12), Key, wrongKey.AsSpan(115, 32),
            wrongKey.AsSpan(147, 16), Hex(V["wrap"]!, "aad"));
        Refuses("tag", () => Open(wrongKey));
    }

    [Fact]
    public void Invalid_contexts_keys_points_and_wrong_recipient_private_keys_refuse()
    {
        foreach (var c in new[] { Context() with { Account = "" }, Context() with { Account = "1\n" },
            Context() with { Generation = new string('A', 32) }, Context() with { Epoch = "00" },
            Context() with { Recipient = new string('A', 32) }, Context() with { AddHash = "00" },
            Context() with { ManifestHash = new string('A', 64) } })
        {
            Refuses("context", () => Open(context: c));
            Refuses("context", () => AccountKey.WrapEpochKey(Key, c, RecipientPoint));
        }
        foreach (var kind in new[] { "keywrap", "manifest", "fleet", "command" })
            Refuses("record", () => AccountKey.DeriveRecordKey(Key, Context(), kind, "yours"));
        foreach (var id in new[] { "", "../yours", "a\n", new string('a', 33) })
            Refuses("record", () => AccountKey.DeriveRecordKey(Key, Context(), "order", id));
        foreach (var size in new[] { 0, 16, 24, 31, 33 })
        {
            Refuses("length", () => AccountKey.DeriveRecordKey(new byte[size], Context(), "order", "yours"));
            Refuses("length", () => AccountKey.WrapEpochKey(new byte[size], Context(), RecipientPoint));
            Refuses("length", () => Open(commitment: new byte[size]));
        }
        Refuses("point", () => AccountKey.WrapEpochKey(Key, Context(), new byte[65]));
        Refuses("recipient", () => AccountKey.WrapEpochKey(Key, Context() with { Recipient = new string('0', 32) }, RecipientPoint));
        using var wrong = Private(1, Sealed[38..103]);
        Refuses("recipient", () => AccountKey.UnwrapEpochKey(wrong, Context(), Sealed, Commitment));
        using var otherCurve = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP384);
        Refuses("key", () => AccountKey.UnwrapEpochKey(otherCurve, Context(), Sealed, Commitment));
    }

    [Fact]
    public void Production_wraps_have_fresh_ephemerals_and_nonces_without_changing_caller_bytes()
    {
        var key = Key; var point = RecipientPoint;
        var first = AccountKey.WrapEpochKey(key, Context(), point);
        var second = AccountKey.WrapEpochKey(key, Context(), point);
        Assert.NotEqual(first[38..103], second[38..103]);
        Assert.NotEqual(first[103..115], second[103..115]);
        Assert.Equal(key, Open(first)); Assert.Equal(key, Open(second));
        Assert.Equal(Key, key); Assert.Equal(RecipientPoint, point);
    }

    [Fact]
    public void ECDH_uses_the_zero_padded_X_coordinate_and_disposes_ephemeral_keys_on_failure()
    {
        var point = Convert.FromHexString(
            "040000000000000000000000000000000000000000000000000000000000000005459243b9aa581806fe913bce99817ade11ca503c64d9a3c533415c083248fbcc");
        using var sender = Private(1, Sealed[38..103]);
        var padded = new byte[32]; padded[^1] = 5;
        var expected = HKDF.DeriveKey(HashAlgorithmName.SHA256, padded, 32,
            AccountKey.WrapSalt(Context()), AccountKey.WrapInfo(Context(), Sealed[38..103]));
        Assert.Equal(expected, AccountKey.Kek(sender, point, Sealed[38..103], Context()));
        ECDiffieHellman? ephemeral = null;
        Assert.Throws<InvalidOperationException>(() => AccountKey.WrapEpochKey(Key, Context(), RecipientPoint,
            () => ephemeral = Private(1, Sealed[38..103]), _ => throw new InvalidOperationException("test entropy failure")));
        Assert.Throws<ObjectDisposedException>(() => ephemeral!.ExportParameters(false));
    }
}
