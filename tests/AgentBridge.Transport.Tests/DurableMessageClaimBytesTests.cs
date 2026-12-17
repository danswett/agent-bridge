using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.AgentEnvelope;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Transport.Tests;

// Claim-signing v2 (#5118, docs/design/durable-message-claim-bytes.md) against the shared fixture,
// docs/protocol/vectors/durable-message-claim.json, which a separate implementation of the spec
// produced, so these bytes are not just what this codec happens to write.
public class DurableMessageClaimBytesTests
{
    internal static readonly JsonObject Fixture = JsonNode.Parse(File.ReadAllText(Path.Combine(VectorsFolder(), "durable-message-claim.json")))!.AsObject();

    static string VectorsFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "AgentBridge.slnx"))) { return Path.Combine(dir.FullName, "docs", "protocol", "vectors"); }
        }
        throw new DirectoryNotFoundException("the repository (AgentBridge.slnx) is not above " + AppContext.BaseDirectory);
    }

    static JsonObject Vector(string name) => Fixture["vectors"]!.AsArray().Single(v => (string)v!["name"]! == name)!.AsObject();

    internal static DurableMessageClaim Claim(JsonObject vector)
    {
        var c = vector["claim"]!; var b = c["binding"]!; var p = c["principal"]!;
        string S(JsonNode n, string key) => (string)n[key]!;
        Assert.Null(p["identity"]);
        Assert.True(p.AsObject().ContainsKey("identity"));
        return new(new(S(b, "account"), S(b, "senderHost"), S(b, "senderPrincipal"), S(b, "targetHost"), S(b, "targetSession"),
                S(b, "targetInstance"), Guid.Parse(S(b, "request")), (int)b["version"]!),
            new(S(p, "machine"), S(p, "add"), S(p, "session"), S(p, "instance"), S(p, "credential"), S(p, "agent"), S(p, "launcher"), S(p, "kind")),
            S(c, "dataSha256"), S(c, "action"));
    }

    static DurableMessageClaim C0 => Claim(Vector("C0"));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Absent_and_empty_launch_metadata_have_distinct_signed_presence_markers(bool credential)
    {
        var absent = C0 with { Principal = credential ? C0.Principal with { Credential = null! } : C0.Principal with { Launcher = null! } };
        var empty = C0 with { Principal = credential ? C0.Principal with { Credential = "" } : C0.Principal with { Launcher = "" } };
        var absentFrame = DurableMessageClaimBytes.Encode(absent);
        var emptyFrame = DurableMessageClaimBytes.Encode(empty);
        Assert.Equal(Frame((t, b, p) => p[credential ? 4 : 6] = [0]), absentFrame);
        Assert.Equal(Frame((t, b, p) => p[credential ? 4 : 6] = [1]), emptyFrame);
        Assert.NotEqual(absentFrame, emptyFrame);
        Assert.Equal(absent, DurableMessageClaimBytes.Decode(absentFrame));
        Assert.Equal(empty, DurableMessageClaimBytes.Decode(emptyFrame));
    }

    [Theory]
    [InlineData("C0")]
    [InlineData("C1")]
    [InlineData("max")]
    [InlineData("normal")]
    public void Every_fixture_claim_encodes_to_exactly_its_published_bytes_and_decodes_back(string name)
    {
        var vector = Vector(name);
        var claim = Claim(vector);
        var frame = DurableMessageClaimBytes.Encode(claim);
        Assert.Equal((string)vector["frame"]!, Convert.ToHexStringLower(frame));
        Assert.Equal((int)vector["frameBytes"]!, frame.Length);
        Assert.Equal((string)vector["sha256"]!, Convert.ToHexStringLower(SHA256.HashData(frame)));
        Assert.Equal(claim, DurableMessageClaimBytes.Decode(frame));
        if (vector["body"] is { } body) { Assert.Equal(claim.DataSha256, EnvelopeBody.HashOf(Encoding.ASCII.GetBytes((string)body!))); }
    }

    [Fact]
    public void The_fixture_pins_the_version_domain_ceiling_and_c0_c1_hashes_of_the_design()
    {
        Assert.Equal(DurableMessageClaimBytes.SigningVersion, (int)Fixture["signingVersion"]!);
        Assert.Equal(DurableMessageClaimBytes.AdmissionDomain, (string)Fixture["admissionDomain"]!);
        Assert.Equal(DurableMessageClaimBytes.MaxFrameBytes, (int)Fixture["maxFrameBytes"]!);
        Assert.Equal(1362, (int)Vector("max")["frameBytes"]!);
        Assert.Equal("a724eb97f40cc229d6ce645425b169fea798435c171766bf72aca73385873c8a", (string)Vector("C0")["sha256"]!);
        Assert.Equal("5346ec2f069c61b5086cb0cf83386eda5cb3aaf76da0a4464d89701fd055d5c4", (string)Vector("C1")["sha256"]!);
    }

    [Fact]
    public void Punctuation_json_would_escape_stays_literal_and_neither_json_nor_the_computed_sender_id_is_signed()
    {
        var c1 = Claim(Vector("C1"));
        var frame = DurableMessageClaimBytes.Encode(c1);
        Assert.Contains("\0\0\0\as<>&'\"\\\0\0\0", Encoding.Latin1.GetString(frame));
        Assert.DoesNotContain("SenderId", Encoding.Latin1.GetString(frame));
        Assert.DoesNotContain("{", Encoding.Latin1.GetString(frame));
        // Admission signs exactly this frame, not the serializer-default v1 JSON it replaced.
        Assert.Equal(frame, DurableMessageAdmission.SigningBytes(c1));
        Assert.EndsWith("0000000100", Convert.ToHexStringLower(frame[..^(4 + 43 + 4 + 13)]));
    }

    public static TheoryData<string, Func<DurableMessageClaim, DurableMessageClaim>> BadClaims => new()
    {
        { "binding", c => c with { Binding = c.Binding with { Account = "07" } } },
        { "binding", c => c with { Binding = c.Binding with { Account = new string('9', 21) } } },
        { "binding", c => c with { Binding = c.Binding with { Account = "" } } },
        { "binding", c => c with { Binding = c.Binding with { SenderHost = new string('A', 32) } } },
        { "binding", c => c with { Binding = c.Binding with { TargetHost = new string('b', 31) } } },
        { "binding", c => c with { Binding = c.Binding with { TargetSession = "target session" } } },
        { "binding", c => c with { Binding = c.Binding with { TargetSession = new string('t', 257) } } },
        { "binding", c => c with { Binding = c.Binding with { SenderHost = new string('a', 33) } } },
        { "binding", c => c with { Binding = c.Binding with { TargetInstance = new string('i', 257) } } },
        { "binding", c => c with { Binding = c.Binding with { TargetInstance = "incarnation-\u00e9" } } },
        { "binding", c => c with { Binding = c.Binding with { Request = Guid.Empty } } },
        { "binding", c => c with { Binding = c.Binding with { Version = 2 } } },
        { "binding", c => c with { Binding = null! } },
        { "principal", c => Session(c, new string('s', 129)) },
        { "principal", c => Session(c, "sender\tsession") },
        { "principal", c => c with { Principal = c.Principal with { Machine = new string('c', 32) } } },
        { "principal", c => c with { Binding = c.Binding with { SenderPrincipal = "agent:" + c.Binding.SenderHost + "/other" } } },
        { "principal", c => c with { Principal = c.Principal with { Add = c.Principal.Add + "=" } } },
        { "principal", c => c with { Principal = c.Principal with { Instance = Codec.Base64Url(new byte[13]) } } },
        { "principal", c => c with { Principal = c.Principal with { Credential = new string('A', 21) + "B" } } },
        { "principal", c => c with { Principal = c.Principal with { Agent = new string('a', 65) } } },
        { "principal", c => c with { Principal = c.Principal with { Launcher = " " } } },
        { "principal", c => c with { Principal = c.Principal with { Launcher = new string('l', 65) } } },
        { "principal", c => c with { Principal = c.Principal with { Add = new string('A', 4096) } } },
        { "principal", c => c with { Principal = null! } },
        { "principal", c => c with { Principal = c.Principal with { Kind = "script" } } },
        { "principal", c => c with { Principal = c.Principal with { Identity = "" } } },
        { "body-hash", c => c with { DataSha256 = c.DataSha256.Replace('-', '+') } },
        { "body-hash", c => c with { DataSha256 = Codec.Base64Url(new byte[31]) } },
        { "body-hash", c => c with { DataSha256 = null! } },
        { "action", c => c with { Action = "session.send" } },
        { "action", c => c with { Action = null! } },
    };

    static DurableMessageClaim Session(DurableMessageClaim c, string session) => c with
    {
        Binding = c.Binding with { SenderPrincipal = $"agent:{c.Principal.Machine}/{session}" },
        Principal = c.Principal with { Session = session },
    };

    [Theory]
    [MemberData(nameof(BadClaims))]
    public void A_claim_outside_the_v2_bounds_is_refused_with_its_fixed_category_instead_of_encoded(string code, Func<DurableMessageClaim, DurableMessageClaim> mutate)
    {
        Assert.Equal(code, Code(() => DurableMessageClaimBytes.Encode(mutate(C0))));
    }

    // The C0 frame's parts, for building frames no valid claim encodes to.
    static byte[] Frame(Action<List<byte[]>, List<byte[]>, List<byte[]>> edit)
    {
        var c = C0; var b = c.Binding; var p = c.Principal;
        byte[] A(string s) => Encoding.ASCII.GetBytes(s);
        var top = new List<byte[]> { A(DurableMessageClaimBytes.AdmissionDomain), A(c.DataSha256), A(c.Action) };
        var binding = new List<byte[]> { A(b.Account), A(b.SenderHost), A(b.SenderPrincipal), A(b.TargetHost), A(b.TargetSession), A(b.TargetInstance), A(b.Request.ToString("D")), A("1") };
        List<byte[]> principal = [A(p.Machine), A(p.Add), A(p.Session), A(p.Instance), [1, .. A(p.Credential)], A(p.Agent), [1, .. A(p.Launcher)], A(p.Kind), new byte[] { 0 }];
        edit(top, binding, principal);
        return Framing.F([top[0], Framing.F([.. binding]), Framing.F([.. principal]), .. top.Skip(1)]);
    }

    public static TheoryData<string, Action<List<byte[]>, List<byte[]>, List<byte[]>>> BadFrames => new()
    {
        { "signing-version", (t, b, p) => t[0] = Framing.Label("agent-bridge durable message admission v1") },
        { "format", (t, b, p) => t.Add([]) },
        { "format", (t, b, p) => t.RemoveAt(2) },
        { "body-hash", (t, b, p) => (t[1], t[2]) = (t[2], t[1]) },
        { "binding", (t, b, p) => (b[0], b[1]) = (b[1], b[0]) },
        { "binding", (t, b, p) => b.Add([]) },
        { "binding", (t, b, p) => b[6] = Encoding.ASCII.GetBytes(Vector("C0")["claim"]!["binding"]!["request"]!.ToString().ToUpperInvariant()) },
        { "binding", (t, b, p) => b[6] = Encoding.ASCII.GetBytes("{00112233-4455-6677-8899-aabbccddeeff}") },
        { "binding", (t, b, p) => b[7] = "01"u8.ToArray() },
        { "binding", (t, b, p) => b[4] = [.. "target-"u8, 0xC3, 0xA9] },
        { "binding", (t, b, p) => b[5] = [.. "incarnation-"u8, 0xFF] },
        { "principal", (t, b, p) => p[8] = "0"u8.ToArray() },
        { "principal", (t, b, p) => p[8] = [] },
        { "principal", (t, b, p) => p[8] = [0, 0, 0, 0] },
        { "principal", (t, b, p) => p.RemoveAt(8) },
        { "principal", (t, b, p) => p[4] = "AAAAAAAAAAAAAAAAAAAAAA"u8.ToArray() },
        { "principal", (t, b, p) => p[6] = "terminal"u8.ToArray() },
        { "principal", (t, b, p) => p[4] = [0, 1] },
        { "principal", (t, b, p) => p[6] = [2] },
    };

    [Theory]
    [MemberData(nameof(BadFrames))]
    public void A_frame_with_another_order_spelling_domain_or_null_marker_is_refused(string code, Action<List<byte[]>, List<byte[]>, List<byte[]>> edit)
    {
        Assert.Equal(code, Code(() => DurableMessageClaimBytes.Decode(Frame(edit))));
    }

    [Fact]
    public void Truncated_appended_or_oversized_frames_are_refused_before_any_field_is_read()
    {
        var frame = DurableMessageClaimBytes.Encode(C0);
        Assert.Equal("format", Code(() => DurableMessageClaimBytes.Decode(frame[..^1])));
        Assert.Equal("format", Code(() => DurableMessageClaimBytes.Decode([.. frame, 0])));
        Assert.Equal("format", Code(() => DurableMessageClaimBytes.Decode([0, 0, 0])));
        Assert.Equal("format", Code(() => DurableMessageClaimBytes.Decode([0xFF, 0xFF, 0xFF, 0xFF, .. frame])));
        // The binding frame's first part (Account) claims more bytes than the binding frame holds.
        var nested = frame.ToArray();
        nested.AsSpan(4 + 41 + 4, 4).Fill(0xFF);
        Assert.Equal("binding", Code(() => DurableMessageClaimBytes.Decode(nested)));
        var max = Convert.FromHexString((string)Vector("max")["frame"]!);
        Assert.Equal("size", Code(() => DurableMessageClaimBytes.Decode([.. max, 0])));
    }

    static string Code(Action act) => Assert.Throws<CapsuleException>(act).Code;
}
