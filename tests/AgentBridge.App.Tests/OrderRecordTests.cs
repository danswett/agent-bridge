using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using Xunit;

public sealed class OrderRecordTests
{
    public static IEnumerable<object[]> Vectors()
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "order-records.json")))!;
        // Sealed vectors are a separate top-level section, owned by the later sealing port.
        foreach (var (kind, cases) in root["order"]!.AsObject())
            foreach (var vector in cases!.AsArray())
                yield return [kind, vector!["name"]!.GetValue<string>(), vector.ToJsonString()];
    }

    [Theory]
    [MemberData(nameof(Vectors))]
    public void Protocol_vectors_accept_refuse_and_round_trip_exact_bytes(string kind, string name, string json)
    {
        var v = JsonNode.Parse(json)!;
        var text = kind == "limits" ? Build(v) : v["text"]!.GetValue<string>();
        if (v["code"] is { } code)
        {
            Assert.Equal(code.GetValue<string>(), Assert.Throws<OrderRecordException>(() => OrderRecord.ParseOrder(text)).Code);
            return;
        }
        var rec = OrderRecord.ParseOrder(text);
        Assert.Equal(Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(OrderRecord.Canonical(rec)));
        var merge = OrderRecord.ToMergeForm(rec);
        Assert.Equal(text, OrderRecord.Canonical(OrderRecord.FromMergeForm(merge, 0)));
        if (kind == "merge")
        {
            Assert.True(JsonNode.DeepEquals(v["mergeForm"], merge), name);
            Assert.Equal(text, OrderRecord.Canonical(OrderRecord.FromMergeForm(v["mergeForm"]!.AsObject(), 0)));
            Assert.True(JsonNode.DeepEquals(OrderMerge.MergeOrder(merge, merge),
                OrderMerge.MergeOrder(v["mergeForm"], v["mergeForm"])), name);
        }
    }

    static string Build(JsonNode v)
    {
        int Count(string key) => v[key]!.GetValue<int>();
        string Id(int n, int series = 8) => $"00000000-0000-4000-{series}000-{n:D12}";
        string Base36(int n) => n < 36 ? "0123456789abcdefghijklmnopqrstuvwxyz"[n].ToString() : Base36(n / 36) + Base36(n % 36);
        var rec = OrderRecord.ParseOrder("{\"d\":[],\"g\":{},\"h\":[],\"m\":{},\"r\":{},\"v\":1,\"x\":{\"g\":{},\"m\":{},\"r\":{}}}");
        rec["d"]!.AsArray().Add(new string('0', 31) + "1");
        for (var i = 0; i < Math.Min(3, Math.Max(Count("rows"), Count("memberships") > 0 ? 3 : 1)); i++) rec["h"]!.AsArray().Add($"h{i}");
        for (var i = 0; i < Count("groups"); i++) rec["g"]![Id(i)] = new JsonArray(900 + i, 0, $"Group {i}");
        for (var i = 0; i < Count("rows"); i++) rec["r"]![$"{i % 3}\n{Id(i)}"] = new JsonArray(i + 1, 0, "k" + Base36(i).PadLeft(3, '0'), i % 20 == 0 ? 1 : 0);
        for (var i = 0; i < Count("memberships"); i++) rec["m"]![$"{4 * i % 3}\n{Id(4 * i)}"] = new JsonArray(300 + i, 0, Id(i % Count("groups")));
        for (var i = 0; i < Count("tombstones"); i++) rec["x"]!["r"]![$"0\n{Id(i, 9)}"] = new JsonArray(2000 + i, 0, 20400);
        return OrderRecord.Canonical(rec);
    }

    [Fact]
    public void Aging_is_explicit_keeps_the_boundary_and_future_days_and_prunes_unused_tables()
    {
        var merge = OrderMerge.EmptyOrder();
        foreach (var day in new[] { 69, 70, 101 })
            merge["rows"]![$"h{day}\ns"] = new JsonObject { ["counter"] = day, ["deviceTag"] = day.ToString("x32"), ["tombstone"] = true, ["day"] = day };
        var before = merge.ToJsonString();
        var rec = OrderRecord.FromMergeForm(merge, 100, ageTombstones: true);
        Assert.Equal(2, rec["h"]!.AsArray().Count);
        var back = OrderRecord.ToMergeForm(OrderRecord.ParseOrder(OrderRecord.Canonical(rec)));
        Assert.Null(back["rows"]!["h69\ns"]);
        Assert.Equal(101d, back["rows"]!["h101\ns"]!["day"]!.GetValue<double>());
        Assert.Equal(before, merge.ToJsonString());
    }

    [Theory]
    [InlineData("{\"a\":1,\"a\":1}", "not-canonical")]
    [InlineData("1e400", "not-canonical")]
    [InlineData("{\"a\":\"\\u0061\"}", "not-canonical")]
    public void JSON_spelling_matches_JS(string text, string code) =>
        Assert.Equal(code, Assert.Throws<OrderRecordException>(() => OrderRecord.ParseOrder(text)).Code);

    [Theory]
    [InlineData("-5")]
    [InlineData("01")]
    [InlineData("a1")]
    [InlineData("0x")]
    public void Host_indices_require_unsigned_canonical_decimal(string host)
    {
        var rec = OrderRecord.FromMergeForm(OrderMerge.EmptyOrder(), 0);
        rec["d"]!.AsArray().Add(new string('0', 32));
        rec["h"]!.AsArray().Add("h");
        rec["r"]![host + "\ns"] = new JsonArray(1, 0, "a", 0);
        Assert.Equal("bad-key", Assert.Throws<OrderRecordException>(() => OrderRecord.ParseOrder(OrderRecord.Canonical(rec))).Code);
    }

    [Fact]
    public void Deep_and_oversized_inputs_are_typed_refusals()
    {
        Assert.Equal("not-canonical", Assert.Throws<OrderRecordException>(() => OrderRecord.ParseOrder(new string('[', 30000) + new string(']', 30000))).Code);
        Assert.Equal("too-large", Assert.Throws<OrderRecordException>(() => OrderRecord.ParseOrder(new string(' ', OrderRecord.MaxPlaintextBytes + 1))).Code);
    }

    [Fact]
    public void Unicode_uses_scalar_limits_ordinal_keys_and_JS_escaping()
    {
        var merge = OrderMerge.EmptyOrder();
        var scalar = char.ConvertFromUtf32(0x1f600);
        merge["rows"]![scalar + "\ns"] = new JsonObject { ["counter"] = 9007199254740991d, ["deviceTag"] = new string('0', 32),
            ["value"] = new JsonObject { ["key"] = "a", ["pinned"] = true } };
        var rec = OrderRecord.FromMergeForm(merge, 0);
        var text = OrderRecord.Canonical(rec);
        Assert.Contains(scalar, text);
        Assert.Equal(text, OrderRecord.Canonical(OrderRecord.ParseOrder(text)));
    }

    [Theory]
    [InlineData(40, null)]
    [InlineData(41, "range")]
    public void Group_name_length_counts_Unicode_scalars(int count, string? code)
    {
        var merge = OrderMerge.EmptyOrder();
        merge["groups"]!["11111111-1111-4111-8111-111111111111"] = new JsonObject
        {
            ["counter"] = 1, ["deviceTag"] = new string('0', 32),
            ["value"] = string.Concat(Enumerable.Repeat(char.ConvertFromUtf32(0x1f600), count)),
        };
        var text = OrderRecord.Canonical(OrderRecord.FromMergeForm(merge, 0));
        if (code is null) Assert.Equal(text, OrderRecord.Canonical(OrderRecord.ParseOrder(text)));
        else Assert.Equal(code, Assert.Throws<OrderRecordException>(() => OrderRecord.ParseOrder(text)).Code);
    }
}
