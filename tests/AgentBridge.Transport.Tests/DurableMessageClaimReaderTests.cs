using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.AgentEnvelope;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class DurableMessageClaimReaderTests
{
    static readonly JsonObject Fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(
        FindVectors(), "durable-message-claim-reader.json")))!.AsObject();
    static JsonArray Vectors => DurableMessageClaimBytesTests.Fixture["vectors"]!.AsArray();

    static string FindVectors()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgentBridge.slnx")))
            { return Path.Combine(dir.FullName, "docs", "protocol", "vectors"); }
        }
        throw new DirectoryNotFoundException("protocol vectors");
    }

    static JsonObject Wrapper(JsonNode? vector = null) => new()
    {
        ["claimSigningVersion"] = 2,
        ["claim"] = (vector ?? Vectors[0])!["claim"]!.DeepClone(),
    };

    static JsonObject ObjectAt(JsonObject root, string path)
    {
        JsonNode node = root;
        if (path.Length > 0) { foreach (var part in path.Split('.')) { node = node[part]!; } }
        return node.AsObject();
    }

    static (JsonObject Parent, string Member) MemberAt(JsonObject root, string path)
    {
        var dot = path.LastIndexOf('.');
        return dot < 0 ? (root, path) : (ObjectAt(root, path[..dot]), path[(dot + 1)..]);
    }

    static byte[] Bytes(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString());

    static string Code(byte[] bytes)
    {
        var error = Record.Exception(() => DurableMessageClaimReader.Parse(bytes));
        return error switch
        {
            CapsuleException c => c.Code,
            EnvelopeException e => e.Code,
            _ => throw new Xunit.Sdk.XunitException($"Expected a fixed refusal, got {error}"),
        };
    }

    static JsonNode Reverse(JsonNode node) => node is JsonObject obj
        ? new JsonObject(obj.Reverse().Select(p => KeyValuePair.Create(p.Key, p.Value is null ? null : Reverse(p.Value))))
        : node.DeepClone();

    [Fact]
    public void Reordered_and_differently_escaped_wrappers_reproduce_every_golden_frame_and_hash()
    {
        foreach (var vector in Vectors)
        {
            foreach (var encoder in new[] { JavaScriptEncoder.Default, JavaScriptEncoder.UnsafeRelaxedJsonEscaping })
            {
                var json = Reverse(Wrapper(vector)).ToJsonString(new JsonSerializerOptions { Encoder = encoder })
                    .Replace("\"claim\":", "\"cl\\u0061im\":").Replace("\"session\":", "\"sess\\u0069on\":");
                var claim = DurableMessageClaimReader.Parse(Encoding.UTF8.GetBytes(json));
                var frame = DurableMessageClaimBytes.Encode(claim);
                Assert.Equal((string)vector!["frame"]!, Convert.ToHexStringLower(frame));
                Assert.Equal((string)vector["sha256"]!, Convert.ToHexStringLower(SHA256.HashData(frame)));
            }
        }
    }

    public static IEnumerable<object[]> RequiredMembers()
    {
        foreach (var schema in Fixture["requiredMembers"]!.AsArray())
        {
            foreach (var member in schema!["members"]!.AsArray())
            { yield return [(string)schema["path"]!, (string)member!]; }
        }
    }

    [Theory]
    [MemberData(nameof(RequiredMembers))]
    public void Every_member_is_required_before_record_defaults_can_hide_its_absence(string path, string member)
    {
        var root = Wrapper();
        ObjectAt(root, path).Remove(member);
        Assert.Equal(member == "claimSigningVersion" ? "signing-version" : "missing-member", Code(Bytes(root)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("claim")]
    [InlineData("claim.binding")]
    [InlineData("claim.principal")]
    public void Unknown_computed_and_duplicate_members_including_escaped_aliases_are_refused(string path)
    {
        var root = Wrapper();
        ObjectAt(root, path)["senderId"] = "override";
        Assert.Equal("unknown-member", Code(Bytes(root)));
        root = Wrapper();
        var obj = ObjectAt(root, path);
        var first = obj.First();
        var original = obj.ToJsonString();
        foreach (var name in new[] { first.Key, $"\\u{(int)first.Key[0]:x4}{first.Key[1..]}" })
        {
            var duplicate = original[..^1] + ",\"" + name + "\":" + first.Value!.ToJsonString() + "}";
            Assert.Equal("duplicate-member", Code(Encoding.UTF8.GetBytes(root.ToJsonString().Replace(original, duplicate))));
        }
    }

    public static IEnumerable<object[]> InvalidValues() => Fixture["invalidValues"]!.AsArray()
        .Select(v => new object[] { v!.ToJsonString() });

    static byte[] InvalidWrapper(JsonNode vector)
    {
        var root = Wrapper();
        var (parent, member) = MemberAt(root, (string)vector["path"]!);
        parent[member] = vector["rawValue"] is { } raw
            ? JsonNode.Parse((string)raw!)
            : vector["value"]?.DeepClone();
        return Bytes(root);
    }

    [Theory]
    [MemberData(nameof(InvalidValues))]
    public void Shared_negative_vectors_refuse_types_versions_spellings_and_unsupported_claim_values(string test)
    {
        var vector = JsonNode.Parse(test)!;
        Assert.Equal((string)vector["refusedBy"]!, Code(InvalidWrapper(vector)));
    }

    [Theory]
    [InlineData("claimSigningVersion", "2.0")]
    [InlineData("claimSigningVersion", "2e0")]
    [InlineData("claim.binding.version", "1.0")]
    public void Raw_number_vectors_replay_the_exact_noncanonical_token(string path, string token)
    {
        var vector = Fixture["invalidValues"]!.AsArray().Single(v =>
            (string)v!["path"]! == path && (string?)v["rawValue"] == token)!;
        var bytes = InvalidWrapper(vector);
        using var doc = JsonDocument.Parse(bytes);
        var value = doc.RootElement;
        foreach (var member in path.Split('.')) { value = value.GetProperty(member); }
        Assert.Equal(JsonValueKind.Number, value.ValueKind);
        Assert.Equal(token, value.GetRawText());
        Assert.Equal((string)vector["refusedBy"]!, Code(bytes));
    }

    [Theory]
    [InlineData("2.0")]
    [InlineData("2e0")]
    public void Signing_version_rejects_noncanonical_raw_number_tokens(string token)
    {
        var json = Wrapper().ToJsonString().Replace("\"claimSigningVersion\":2", $"\"claimSigningVersion\":{token}");
        Assert.Equal("signing-version", Code(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void Explicit_null_and_empty_launch_fields_stay_distinct_and_all_other_null_strings_refuse()
    {
        foreach (var member in new[] { "credential", "launcher" })
        {
            var root = Wrapper();
            var p = ObjectAt(root, "claim.principal");
            p[member] = null;
            var absent = DurableMessageClaimReader.Parse(Bytes(root));
            p[member] = "";
            var empty = DurableMessageClaimReader.Parse(Bytes(root));
            Assert.NotEqual(DurableMessageClaimBytes.Encode(absent), DurableMessageClaimBytes.Encode(empty));
            Assert.Equal(absent, DurableMessageClaimBytes.Decode(DurableMessageClaimBytes.Encode(absent)));
        }
        foreach (var schema in Fixture["requiredMembers"]!.AsArray().Skip(1))
        {
            foreach (var member in schema!["members"]!.AsArray().Select(m => (string)m!))
            {
                if (member is "identity" or "credential" or "launcher") { continue; }
                var root = Wrapper();
                ObjectAt(root, (string)schema["path"]!)[member] = null;
                Assert.NotEmpty(Code(Bytes(root)));
            }
        }
    }

    [Fact]
    public void Bounded_input_rejects_malformed_utf8_surrogates_bom_comments_trailing_data_and_excess_depth()
    {
        var bytes = Bytes(Wrapper());
        foreach (var (invalid, refusal) in new (byte[], string)[] {
            ([], "json"), ([0xFF], "json"), ([0xEF, 0xBB, 0xBF, .. bytes], "json"), ([.. bytes, 0], "json"),
            (Encoding.UTF8.GetBytes("{}{}"), "json"), (Encoding.UTF8.GetBytes("/*comment*/{}"), "json"),
            (Encoding.UTF8.GetBytes(new string('[', 17) + new string(']', 17)), "json"),
            (Encoding.UTF8.GetBytes(Wrapper().ToJsonString().Replace("sender-session", "\\uD800")), "json"),
            (Encoding.UTF8.GetBytes(Wrapper().ToJsonString().Replace("sender-session", "\uFFFD")), "principal"),
            (Encoding.UTF8.GetBytes(Wrapper().ToJsonString().Replace("sender-session", "\u00FF")), "principal") })
        { Assert.Equal(refusal, Code(invalid)); }
        Assert.Equal("json", Code([.. bytes[..^1], (byte)',', (byte)'}']));
        var max = (int)Fixture["maxJsonBytes"]!;
        var padded = Encoding.UTF8.GetBytes(Wrapper(Vectors.Single(v => (string)v!["name"]! == "max")).ToJsonString());
        padded = [.. padded, .. Enumerable.Repeat((byte)' ', max - padded.Length)];
        Assert.NotNull(DurableMessageClaimReader.Parse(padded));
        Assert.Equal("too-large", Code([.. padded, (byte)' ']));
    }
}
