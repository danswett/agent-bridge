using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using Xunit;

public sealed class FleetRolePolicyRecordTests
{
    const string Body = """
        {"version":1,"account":"account-a","generation":1,"enabled":true,
         "caps":{"livePerMachine":6,"launchesPerCallerPerHour":3},
         "classes":["Chief","Quality"],"by":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}
        """;
    static readonly byte[] Placeholder = P256.Der(1, 1);
    static JsonObject Record() => JsonNode.Parse(Body)!.AsObject();
    static byte[] Wire(JsonObject body, byte[]? sig = null)
    {
        body["sig"] = Codec.Base64Url(sig ?? Placeholder);
        return Encoding.UTF8.GetBytes(body.ToJsonString());
    }
    static FleetRolePolicyRecord Read(JsonObject body) => FleetRolePolicyRecord.Parse(Wire(body));
    static byte[] Point(ECDsa key)
    {
        var q = key.ExportParameters(false).Q;
        return [4, .. q.X!, .. q.Y!];
    }

    [Fact]
    public void Signed_vectors_bind_every_policy_field_and_only_the_expected_key_verifies()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var record = Read(Record());
        var canonical = """{"version":1,"account":"account-a","generation":1,"enabled":true,"caps":{"livePerMachine":6,"launchesPerCallerPerHour":3},"classes":["Chief","Quality"],"by":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}""";
        Assert.Equal(Framing.F("agent-bridge fleet role policy record v1"u8.ToArray(),
            Encoding.UTF8.GetBytes(canonical)), record.Signed());
        var signature = P256.Normalize(key.SignData(record.Signed(), HashAlgorithmName.SHA256,
            DSASignatureFormat.Rfc3279DerSequence));
        record = FleetRolePolicyRecord.Parse(Wire(Record(), signature));
        Assert.True(record.CheckSignature(Point(key)));
        Assert.False(record.CheckSignature(Point(stranger)));
        Assert.False(record.CheckSignature([]));
        Assert.Equal(("account-a", 1L, true, 6, 3),
            (record.Account, record.Generation, record.Enabled, record.LivePerMachine, record.LaunchesPerCallerPerHour));
        Assert.Equal(new[] { "Chief", "Quality" }, record.Classes);
        foreach (var (field, value) in new[]
        {
            ("account", "\"account-b\""), ("generation", "2"), ("enabled", "false"),
            ("by", "\"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb\""), ("classes", "[\"Engineering\"]"),
            ("caps", """{"livePerMachine":7,"launchesPerCallerPerHour":3}"""),
            ("caps", """{"livePerMachine":6,"launchesPerCallerPerHour":4}""")
        })
        {
            var changed = Record();
            changed[field] = JsonNode.Parse(value);
            Assert.False(FleetRolePolicyRecord.Parse(Wire(changed, signature)).CheckSignature(Point(key)));
        }
        var reordered = JsonNode.Parse(Body)!.AsObject().Reverse().ToArray();
        var equivalent = new JsonObject(reordered.Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));
        Assert.True(FleetRolePolicyRecord.Parse(Wire(equivalent, signature)).CheckSignature(Point(key)));
    }

    [Theory]
    [InlineData("version", "2")]
    [InlineData("version", "1.0")]
    [InlineData("generation", "0")]
    [InlineData("generation", "-1")]
    [InlineData("generation", "1e0")]
    [InlineData("generation", "9223372036854775808")]
    [InlineData("account", "\"\"")]
    [InlineData("account", "\"bad\\naccount\"")]
    [InlineData("account", "\"\\ud800\"")]
    [InlineData("enabled", "\"true\"")]
    [InlineData("by", "\"AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"")]
    [InlineData("by", "\"host\"")]
    [InlineData("classes", "[]")]
    [InlineData("classes", "[\"Chief\",\"Chief\"]")]
    [InlineData("classes", "[\"not a role\"]")]
    [InlineData("classes", "[\"Chief\\n\"]")]
    [InlineData("classes", "[null]")]
    [InlineData("classes", "[1]")]
    [InlineData("caps", """{"livePerMachine":0,"launchesPerCallerPerHour":3}""")]
    [InlineData("caps", """{"livePerMachine":61,"launchesPerCallerPerHour":3}""")]
    [InlineData("caps", """{"livePerMachine":6,"launchesPerCallerPerHour":0}""")]
    [InlineData("caps", """{"livePerMachine":6,"launchesPerCallerPerHour":61}""")]
    [InlineData("caps", """{"livePerMachine":6.0,"launchesPerCallerPerHour":3}""")]
    [InlineData("caps", """{"livePerMachine":6}""")]
    [InlineData("caps", """{"livePerMachine":6,"launchesPerCallerPerHour":3,"extra":1}""")]
    [InlineData("caps", """{"livePerMachine":6,"launchesPerCallerPerHour":3,"\ud800":1}""")]
    public void Invalid_policy_vectors_are_refused_instead_of_defaulting(string field, string json)
    {
        var wire = Encoding.UTF8.GetString(Wire(Record()));
        wire = wire.Replace($"\"{field}\":{Record()[field]!.ToJsonString()}", $"\"{field}\":{json}", StringComparison.Ordinal);
        Assert.ThrowsAny<JsonException>(() => FleetRolePolicyRecord.Parse(Encoding.UTF8.GetBytes(wire)));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("account")]
    [InlineData("generation")]
    [InlineData("enabled")]
    [InlineData("caps")]
    [InlineData("classes")]
    [InlineData("by")]
    [InlineData("sig")]
    public void Every_field_is_required_and_null_is_not_a_default(string field)
    {
        var body = JsonNode.Parse(Wire(Record()))!.AsObject();
        body.Remove(field);
        Assert.Throws<JsonException>(() => FleetRolePolicyRecord.Parse(Encoding.UTF8.GetBytes(body.ToJsonString())));
        body[field] = null;
        Assert.Throws<JsonException>(() => FleetRolePolicyRecord.Parse(Encoding.UTF8.GetBytes(body.ToJsonString())));
    }

    [Theory]
    [InlineData("\"extra\":true")]
    [InlineData("\"Version\":1")]
    [InlineData("\"version\":1")]
    [InlineData("\"\\u0076ersion\":1")]
    [InlineData("\"\\ud800\":1")]
    [InlineData("\"x\\udc00y\":1")]
    public void Unknown_wrong_case_and_duplicate_fields_are_refused(string field)
    {
        var wire = Encoding.UTF8.GetString(Wire(Record()));
        Assert.Throws<JsonException>(() => FleetRolePolicyRecord.Parse(Encoding.UTF8.GetBytes(wire[..^1] + "," + field + "}")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{")]
    public void Absent_or_malformed_records_are_refused(string wire) =>
        Assert.ThrowsAny<JsonException>(() => FleetRolePolicyRecord.Parse(Encoding.UTF8.GetBytes(wire)));

    [Fact]
    public void Bounds_accept_the_edge_and_refuse_over_bound_lists_bytes_and_caps()
    {
        var body = Record();
        body["classes"] = new JsonArray(Enumerable.Range(0, 16).Select(i => JsonValue.Create("Lead-" + i)).ToArray());
        body["caps"] = JsonNode.Parse("""{"livePerMachine":60,"launchesPerCallerPerHour":60}""");
        body["account"] = new string('\u00e9', 64);
        body["generation"] = long.MaxValue;
        Assert.Equal(16, Read(body).Classes.Count);
        body["classes"]!.AsArray().Add("Lead-16");
        Assert.Throws<JsonException>(() => Read(body));
        body = Record();
        body["account"] = new string('\u00e9', 65);
        Assert.Throws<JsonException>(() => Read(body));
        Assert.Throws<JsonException>(() => FleetRolePolicyRecord.Parse(new byte[FleetRolePolicyRecord.MaxBytes + 1]));
        var wire = Encoding.UTF8.GetString(Wire(Record())).Replace("\"livePerMachine\":6",
            "\"livePerMachine\":6,\"livePerMachine\":6", StringComparison.Ordinal);
        Assert.Throws<JsonException>(() => FleetRolePolicyRecord.Parse(Encoding.UTF8.GetBytes(wire)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("AAAA")]
    [InlineData("MAA")]
    [InlineData("MAYCAQECAQE=")]
    public void Empty_malformed_and_noncanonical_signatures_are_refused(string signature)
    {
        var body = JsonNode.Parse(Wire(Record()))!.AsObject();
        body["sig"] = signature;
        Assert.Throws<JsonException>(() => FleetRolePolicyRecord.Parse(Encoding.UTF8.GetBytes(body.ToJsonString())));
    }

    [Fact]
    public void Roster_signature_rules_reject_zero_integers_and_high_s()
    {
        foreach (var signature in new[] { P256.Der(0, 1), P256.Der(1, System.Numerics.BigInteger.One << 255) })
        { Assert.Throws<JsonException>(() => FleetRolePolicyRecord.Parse(Wire(Record(), signature))); }
    }
}
