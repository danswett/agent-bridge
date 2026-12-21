using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using Xunit;

public sealed class RecordSealTests
{
    static readonly JsonNode V = OrderRecordTests.ReadVectors()["sealed"]!;
    static string Text(JsonNode node, string key) => node[key]!.GetValue<string>();
    static byte[] Hex(string key) => Convert.FromHexString(Text(V, key));
    static ulong Counter(JsonNode node, string key) => ulong.Parse(Text(node, key), CultureInfo.InvariantCulture);
    static RecordSealContext Context => new(Text(V["context"]!, "account"), Text(V["context"]!, "kind"), Text(V["context"]!, "id"));
    static RecordSealFields Fields => new(Convert.FromHexString(Text(V["fields"]!, "epochId")),
        Convert.FromHexString(Text(V["fields"]!, "writer")), Counter(V["fields"]!, "counter"),
        Convert.FromHexString(Text(V["fields"]!, "predecessor")));
    static void Refuses(string code, Action action, string? name = null)
    {
        var refusal = Assert.Throws<RecordSealException>(action);
        Assert.True(refusal.Code == code, $"{name}: expected {code}, got {refusal.Code}");
    }
    static byte[] Seal(RecordSealFields fields, byte[] plaintext) =>
        RecordSeal.Seal(Hex("keyHex"), Context, fields, plaintext, nonce => Hex("nonceHex").CopyTo(nonce, 0));

    [Fact]
    public void Fixed_nonce_replays_exact_sealed_bytes_and_exposes_only_authenticated_fields()
    {
        var sealedBytes = Seal(Fields, Hex("plaintextHex"));
        Assert.Equal(Hex("sealedHex"), sealedBytes);
        Assert.Equal(Hex("headerHex"), sealedBytes[..78]);
        var prefix = Encoding.ASCII.GetBytes("abr1\0" + Context.Account + "\0" + Context.Kind + "\0" + Context.Id + "\0");
        Assert.Equal(Hex("aadHex"), prefix.Concat(sealedBytes[..78]).ToArray());
        var opened = RecordSeal.Open(Hex("keyHex"), Context, sealedBytes);
        Assert.Equal(Fields.EpochId, opened.EpochId);
        Assert.Equal(Fields.Writer, opened.Writer);
        Assert.Equal(Fields.Counter, opened.Counter);
        Assert.Equal(Fields.Predecessor, opened.Predecessor);
        Assert.Equal(Hex("nonceHex"), opened.Nonce);
        Assert.Equal(Hex("plaintextHex"), opened.PlaintextBytes);
        OrderRecord.ParseOrder(Encoding.UTF8.GetString(opened.PlaintextBytes));
    }

    public static IEnumerable<object[]> RefusedVectors() => V["refused"]!.AsArray()
        .Select(v => new object[] { Text(v!, "name"), v!.ToJsonString() });

    [Theory]
    [MemberData(nameof(RefusedVectors))]
    public void Every_moved_corrupted_or_malformed_vector_is_refused_whole(string name, string json)
    {
        var v = JsonNode.Parse(json)!;
        var sealedBytes = Hex("sealedHex");
        if (v["length"] is { } length) Array.Resize(ref sealedBytes, length.GetValue<int>());
        if (v["xorByte"] is { } xorByte) sealedBytes[xorByte.GetValue<int>()] ^= 1;
        var key = Hex("keyHex");
        if (v["xorKeyByte"] is { } xorKeyByte) key[xorKeyByte.GetValue<int>()] ^= 1;
        var context = Context with
        {
            Account = v["context"]?["account"]?.GetValue<string>() ?? Context.Account,
            Kind = v["context"]?["kind"]?.GetValue<string>() ?? Context.Kind,
            Id = v["context"]?["id"]?.GetValue<string>() ?? Context.Id,
        };
        Refuses(Text(v, "code"), () => RecordSeal.Open(key, context, sealedBytes), name);
    }

    public static IEnumerable<object[]> CounterVectors() => V["counters"]!.AsArray()
        .Select(v => new object[] { Text(v!, "name"), v!.ToJsonString() });

    [Theory]
    [MemberData(nameof(CounterVectors))]
    public void Counter_floors_are_per_writer_allow_rereads_and_predecessors_hash_the_whole_object(string name, string json)
    {
        var v = JsonNode.Parse(json)!;
        var writer = Fields.Writer;
        var writerHex = v["seenWriter"]?.GetValue<string>() ?? Convert.ToHexStringLower(writer);
        var counters = new Dictionary<string, ulong> { [writerHex] = Counter(v, "seen") };
        var lastSealed = Hex("sealedHex");
        var counter = Counter(v, "counter");
        if (v["code"] is { } code)
        {
            Refuses(code.GetValue<string>(), () => RecordSeal.ChainFields(writer, counter, counters, lastSealed), name);
            Refuses(code.GetValue<string>(), () => RecordSeal.Open(Hex("keyHex"), Context,
                Seal(Fields with { Counter = counter }, Hex("plaintextHex")), counters));
        }
        else
        {
            var chain = RecordSeal.ChainFields(writer, counter, counters, lastSealed);
            Assert.Equal(Hex("sha256Hex"), chain.Predecessor);
            Assert.Equal(writer, chain.Writer);
            Assert.NotSame(writer, chain.Writer);
            Assert.Equal(counter, chain.Counter);
            Assert.Equal(counter, RecordSeal.Open(Hex("keyHex"), Context,
                Seal(Fields with { Counter = counter }, Hex("plaintextHex")), counters).Counter);
        }
        Assert.Single(counters);
        Assert.Equal(Counter(v, "seen"), counters[writerHex]);
        Assert.Equal(Hex("sealedHex"), lastSealed);
    }

    [Fact]
    public void Authentication_precedes_counter_refusal_and_neither_failure_returns_plaintext()
    {
        var counters = new Dictionary<string, ulong> { [Convert.ToHexStringLower(Fields.Writer)] = Fields.Counter + 1 };
        var sealedBytes = Hex("sealedHex");
        Refuses("backward-counter", () => RecordSeal.Open(Hex("keyHex"), Context, sealedBytes, counters));
        sealedBytes[90] ^= 1;
        Refuses("bad-tag", () => RecordSeal.Open(Hex("keyHex"), Context, sealedBytes, counters));
        Refuses("bad-context", () => RecordSeal.Open([], Context with { Id = "../yours" }, sealedBytes));
        sealedBytes[5] = 1;
        Refuses("bad-format", () => RecordSeal.Open([], Context with { Id = "" }, sealedBytes));
        Array.Resize(ref sealedBytes, 65537);
        Refuses("too-large", () => RecordSeal.Open([], Context with { Id = "" }, sealedBytes));
        Array.Resize(ref sealedBytes, 105);
        Refuses("too-short", () => RecordSeal.Open([], Context with { Id = "" }, sealedBytes));
    }

    [Fact]
    public void Fresh_production_nonces_and_exact_size_boundaries_round_trip_with_full_uint64_counters()
    {
        var fields = Fields with { Counter = ulong.MaxValue };
        var first = RecordSeal.Seal(Hex("keyHex"), Context, fields, []);
        var second = RecordSeal.Seal(Hex("keyHex"), Context, fields, new byte[65430]);
        Assert.Equal(106, first.Length);
        Assert.Equal(65536, second.Length);
        Assert.False(first.AsSpan(78, 12).SequenceEqual(second.AsSpan(78, 12)));
        Assert.Empty(RecordSeal.Open(Hex("keyHex"), Context, first).PlaintextBytes);
        var opened = RecordSeal.Open(Hex("keyHex"), Context, second);
        Assert.Equal(65430, opened.PlaintextBytes.Length);
        Assert.Equal(ulong.MaxValue, opened.Counter);
        Refuses("too-large", () => RecordSeal.Seal([], Context, fields, new byte[65431]));
        Refuses("bad-plaintext", () => RecordSeal.Seal([], Context, fields, null));
        Refuses("bad-object", () => RecordSeal.Open([], Context, null));
        Assert.Equal(new byte[32], RecordSeal.ChainFields(fields.Writer, 0).Predecessor);
        var invalid = Hex("sealedHex");
        invalid[0] ^= 1;
        Refuses("bad-format", () => RecordSeal.ChainFields(fields.Writer, 0, lastSealed: invalid));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(16)]
    [InlineData(24)]
    [InlineData(31)]
    [InlineData(33)]
    public void Keys_cannot_silently_select_a_weaker_AES_variant(int size)
    {
        Refuses("bad-key", () => RecordSeal.Seal(new byte[size], Context, Fields, []));
        Refuses("bad-key", () => RecordSeal.Open(new byte[size], Context, Hex("sealedHex")));
    }

    [Theory]
    [InlineData("12\0order", "order", "yours")]
    [InlineData("caf\u00e9", "order", "yours")]
    [InlineData("", "order", "yours")]
    [InlineData("123456789012345678901", "order", "yours")]
    [InlineData("12345", "order\0", "yours")]
    [InlineData("12345", "order", "../yours")]
    [InlineData("12345", "order", "")]
    [InlineData("12345", "order", "abcdefghijklmnopqrstuvwxyz0123456")]
    public void Contexts_cannot_collide_across_AAD_separators(string account, string kind, string id)
    {
        var context = new RecordSealContext(account, kind, id);
        Refuses("bad-context", () => RecordSeal.Seal(Hex("keyHex"), context, Fields, []));
        Refuses("bad-context", () => RecordSeal.Open(Hex("keyHex"), context, Hex("sealedHex")));
    }

    [Fact]
    public void Malformed_header_fields_are_never_truncated()
    {
        foreach (var fields in new[] { Fields with { EpochId = new byte[15] }, Fields with { Writer = new byte[17] },
            Fields with { Predecessor = new byte[31] } })
            Refuses("bad-header", () => Seal(fields, []));
        Refuses("bad-header", () => RecordSeal.ChainFields(new byte[15], 0));
    }

    // #9081: the PWA-sealed roamed order record (P1, id p1) opens here and re-seals to the same bytes.
    [Fact]
    public void Opens_and_reseals_the_pwa_p1_order_vector()
    {
        var p1 = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "order-p1.json")))!;
        var c = p1["context"]!;
        var key = AccountKey.DeriveRecordKey(Convert.FromHexString(Text(p1, "epochKeyHex")),
            new AccountKeyContext(Text(c, "account"), Text(c, "generation"), Text(c, "epoch")), "order", "p1");
        Assert.Equal(Text(p1, "recordKeyHex"), Convert.ToHexStringLower(key));
        var name = new RecordSealContext(Text(c, "account"), "order", "p1");
        var sealedBytes = Convert.FromHexString(Text(p1, "sealedHex"));
        var opened = RecordSeal.Open(key, name, sealedBytes);
        Assert.Equal(Text(p1, "plaintextHex"), Convert.ToHexStringLower(opened.PlaintextBytes));
        var f = p1["fields"]!;
        Assert.Equal(Text(f, "writer"), Convert.ToHexStringLower(opened.Writer));
        Assert.Equal(Counter(f, "counter"), opened.Counter);
        var fields = new RecordSealFields(opened.EpochId, opened.Writer, opened.Counter, opened.Predecessor);
        var resealed = RecordSeal.Seal(key, name, fields, opened.PlaintextBytes,
            nonce => Convert.FromHexString(Text(p1, "nonceHex")).CopyTo(nonce, 0));
        Assert.Equal(sealedBytes, resealed);
        Refuses("bad-tag", () => RecordSeal.Open(key, name with { Id = "yours" }, sealedBytes));
    }
}
