using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.AgentEnvelope;
using AgentBridge.Roster;
using Xunit;
using Refusal = AgentBridge.AgentEnvelope.Refusal;
using S = AgentBridge.AgentEnvelope.LaunchSlotRevalidation;

// docs/design/native-launcher-remote-slot.md, S3 row 1. Signatures are not deterministic, so the committed vector file is the
// source of truth: regenerated only with UPDATE_PROTOCOL_VECTORS=1, and every other run replays it.
public sealed class LaunchSlotRevalidationTests
{
    const string VectorName = "launch-slot.json";
    static readonly DateTimeOffset Issued = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_123);
    static readonly DateTimeOffset Now = Issued.AddSeconds(3);
    static readonly LaunchSlotBinding Binding = new(new string('a', 32), new string('1', 32), new string('2', 32),
        Guid.Parse("3f2b8c1e-5a4d-4e6f-9b7a-1c2d3e4f5a6b"), Codec.Base64Url(SHA256.HashData("binding"u8)),
        Guid.Parse("6c1d2e3f-4a5b-4c6d-8e7f-0a1b2c3d4e5f"), new(new string('a', 32), new string('1', 32), "agent-a1",
            Codec.Base64Url(Enumerable.Repeat((byte)4, 16).ToArray()), 4242, new DateTimeOffset(2026, 11, 22, 11, 59, 0, TimeSpan.Zero).AddTicks(1234567)));
    static readonly LaunchSlotChallenge Challenge = new(Binding, 7, Guid.Parse("9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d"),
        Codec.Base64Url(Enumerable.Repeat((byte)9, 32).ToArray()), Issued, Issued.AddSeconds(10));
    static readonly LaunchSlotAnswer Answer = new(Challenge, Issued.AddMilliseconds(2500), "live");
    static readonly ECDsa Target = Key("target"), Source = Key("source"), Wrong = Key("wrong");

    static ECDsa Key(string name)
    {
        var key = ECDsa.Create();
        key.ImportParameters(new ECParameters { Curve = ECCurve.NamedCurves.nistP256, D = SHA256.HashData(Encoding.ASCII.GetBytes("launch slot test key " + name)) });
        return key;
    }
    static byte[] Point(ECDsa key) => [4, .. key.ExportParameters(false).Q.X!, .. key.ExportParameters(false).Q.Y!];
    static string Text(byte[] bytes) => Encoding.UTF8.GetString(bytes);
    static LaunchSlotSigned Sign(string json, ECDsa key, string domain) =>
        S.SealRaw(Encoding.UTF8.GetBytes(json), domain, new EcdsaEnvelopeSigner(key));

    static JsonObject Generate()
    {
        var cj = Text(S.Encode(Challenge));
        var aj = Text(S.Encode(Answer));
        var c = S.SealChallenge(Challenge, new EcdsaEnvelopeSigner(Target));
        var a = S.SealAnswer(Answer, new EcdsaEnvelopeSigner(Source));
        var cs = Codec.TryBase64Url(c.Signature, out var sig) ? P256.ReadDer(sig)!.Value : default;
        var n = BigInteger.Parse("0ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551", System.Globalization.NumberStyles.HexNumber);
        var flipped = Codec.TryBase64Url(c.Body, out var raw) ? raw : [];
        flipped[^5] ^= 1;
        LaunchSlotSigned Ch(string from, string to) => Sign(cj.Replace(from, to), Target, S.ChallengeDomain);
        LaunchSlotSigned An(string from, string to) => Sign(aj.Replace(from, to), Source, S.AnswerDomain);
        JsonObject Case(string name, LaunchSlotSigned s, string refusedBy, string verify = "challenge", string? key = null, DateTimeOffset? now = null)
        {
            var o = new JsonObject { ["name"] = name, ["verify"] = verify, ["body"] = s.Body, ["signature"] = s.Signature, ["refusedBy"] = refusedBy };
            if (key is not null) { o["key"] = key; }
            if (now is { } at) { o["now"] = at.ToUnixTimeMilliseconds(); }
            return o;
        }
        var expires = $"\"expiresAt\":{Challenge.ExpiresAt.ToUnixTimeMilliseconds()}";
        return new JsonObject
        {
            ["description"] = "Remote launch slot challenge/answer (docs/design/native-launcher-remote-slot.md, S3 row 1). Fixed fields and test-only keys; signatures are committed, not regenerated. Each refused case is signed by the named verifier's peer key unless it says otherwise.",
            ["generator"] = "tests/AgentBridge.AgentEnvelope.Tests/LaunchSlotRevalidationTests.cs",
            ["records"] = new JsonObject(),
            ["knownDifferences"] = new JsonArray(),
            ["targetHostSign"] = Codec.Base64Url(Point(Target)),
            ["sourceHostSign"] = Codec.Base64Url(Point(Source)),
            ["wrongHostSign"] = Codec.Base64Url(Point(Wrong)),
            ["now"] = Now.ToUnixTimeMilliseconds(),
            ["challenge"] = new JsonObject { ["json"] = cj, ["body"] = c.Body, ["signature"] = c.Signature },
            ["answer"] = new JsonObject { ["json"] = aj, ["body"] = a.Body, ["signature"] = a.Signature },
            ["refused"] = new JsonArray(
                Case("tampered body", c with { Body = Codec.Base64Url(flipped) }, Refusal.Signature),
                Case("high-s signature", c with { Signature = Codec.Base64Url(P256.Der(cs.R, n - cs.S)) }, Refusal.HighS),
                Case("not a DER signature", c with { Signature = "MAA" }, Refusal.Der),
                Case("wrong key", c, Refusal.Signature, key: "wrong"),
                Case("wrong domain", Sign(cj, Target, S.AnswerDomain), Refusal.Signature),
                Case("wrong account", Ch(new string('a', 32), new string('b', 32)), Refusal.Target),
                Case("wrong target host", Ch(new string('2', 32), new string('3', 32)), Refusal.Target),
                Case("wrong source host", Ch(new string('1', 32), new string('4', 32)), Refusal.Target),
                Case("wrong subject", Ch("\"pid\":4242", "\"pid\":4243"), Refusal.Target),
                Case("unsupported version", Ch("{\"v\":1,", "{\"v\":2,"), Refusal.Version),
                Case("answer kind", Ch(S.ChallengeKind, S.AnswerKind), Refusal.Action),
                Case("duplicate member", Ch("{\"v\":1,", "{\"v\":1,\"v\":1,"), Refusal.Duplicate),
                Case("unknown member", Ch(expires, expires + ",\"x\":1"), Refusal.Unknown),
                Case("missing member", Ch(",\"generation\":7", ""), Refusal.Missing),
                Case("whitespace", Ch("{\"v\":1,", "{ \"v\":1,"), Refusal.NonCanonical),
                Case("uppercase request id", Ch("3f2b8c1e", "3F2B8C1E"), Refusal.NonCanonical),
                Case("fractional generation", Ch("\"generation\":7", "\"generation\":7.0"), Refusal.Value),
                Case("uppercase device id", Ch(new string('2', 32), new string('A', 32)), Refusal.Value),
                Case("padded digest", Ch(Binding.BindingSha256, Binding.BindingSha256 + "="), Refusal.Value),
                Case("offset start time", Ch("1234567Z", "1234567+00:00"), Refusal.Value),
                Case("over 2 KiB", Ch("{\"v\":1,", "{" + new string(' ', 2048) + "\"v\":1,"), Refusal.TooLarge),
                Case("window over 10 s", Ch(expires, $"\"expiresAt\":{Challenge.ExpiresAt.ToUnixTimeMilliseconds() + 1}"), Refusal.Lifetime),
                Case("before issuedAt", c, Refusal.Lifetime, now: Issued.AddMilliseconds(-1)),
                Case("at expiresAt", c, Refusal.Lifetime, now: Challenge.ExpiresAt),
                Case("answer under the challenge domain", Sign(aj, Source, S.ChallengeDomain), Refusal.Signature, "answer"),
                Case("answer signed by the target", Sign(aj, Target, S.AnswerDomain), Refusal.Signature, "answer"),
                Case("challenge presented as answer", Sign(cj, Source, S.AnswerDomain), Refusal.Missing, "answer"),
                Case("unknown result", An("\"live\"", "\"maybe\""), Refusal.Value, "answer"),
                Case("answer for another attempt", An(Challenge.Nonce, Codec.Base64Url(new byte[32])), Refusal.Target, "answer"),
                Case("checkedAt in the future", a, Refusal.Lifetime, "answer", now: Answer.CheckedAt.AddMilliseconds(-1)),
                Case("checkedAt before issuedAt", An($"\"checkedAt\":{Answer.CheckedAt.ToUnixTimeMilliseconds()}", $"\"checkedAt\":{Issued.ToUnixTimeMilliseconds() - 1}"), Refusal.Lifetime, "answer")),
        };
    }

    static LaunchSlotSigned Signed(JsonNode n) => new((string)n["body"]!, (string)n["signature"]!);
    // One member, and one refused case, per line.
    static string Format(JsonObject file)
    {
        var compact = new System.Text.Json.JsonSerializerOptions(VectorFiles.Format) { WriteIndented = false };
        return "{\n" + string.Join(",\n", file.Select(p => $"  \"{p.Key}\": " + (p.Key == "refused"
            ? "[\n" + string.Join(",\n", p.Value!.AsArray().Select(c => "    " + c!.ToJsonString(compact))) + "\n  ]"
            : p.Value!.ToJsonString(compact)))) + "\n}\n";
    }

    [Fact]
    public void Shared_vectors_reproduce_and_every_refused_case_has_its_code()
    {
        if (Environment.GetEnvironmentVariable(VectorFiles.UpdateVariable) == "1")
        {
            System.IO.File.WriteAllText(Path.Combine(VectorFiles.Folder, VectorName), Format(Generate()));
        }
        var v = VectorFiles.Read(VectorName);
        Assert.Equal(Codec.Base64Url(Point(Target)), (string)v["targetHostSign"]!);
        Assert.Equal(Codec.Base64Url(Point(Source)), (string)v["sourceHostSign"]!);
        Assert.Equal((string)v["challenge"]!["json"]!, Text(S.Encode(Challenge)));
        Assert.Equal((string)v["answer"]!["json"]!, Text(S.Encode(Answer)));
        Assert.Equal(Codec.Base64Url(S.Encode(Challenge)), (string)v["challenge"]!["body"]!);
        Assert.Equal(Codec.Base64Url(S.Encode(Answer)), (string)v["answer"]!["body"]!);
        Assert.Equal(Challenge, S.VerifyChallenge(Signed(v["challenge"]!), Point(Target), Binding, Now));
        Assert.Equal(Answer, S.VerifyAnswer(Signed(v["answer"]!), Point(Source), Challenge, Now));
        var names = new HashSet<string>();
        foreach (var c in v["refused"]!.AsArray())
        {
            Assert.True(names.Add((string)c!["name"]!));
            var now = c["now"] is { } at ? DateTimeOffset.FromUnixTimeMilliseconds((long)at) : Now;
            var answer = (string)c["verify"]! == "answer";
            var key = c["key"] is not null ? Point(Wrong) : Point(answer ? Source : Target);
            var ex = Assert.Throws<EnvelopeException>(() =>
            {
                if (answer) { S.VerifyAnswer(Signed(c), key, Challenge, now); }
                else { S.VerifyChallenge(Signed(c), key, Binding, now); }
            });
            Assert.True((string)c["refusedBy"]! == ex.Code, $"{c["name"]}: expected {c["refusedBy"]}, got {ex.Code}");
        }
        Assert.Equal(31, names.Count);
    }

    [Theory]
    [InlineData("live")]
    [InlineData("caller-ended")]
    [InlineData("policy")]
    [InlineData("kill-switch")]
    [InlineData("unavailable")]
    public void Each_closed_result_round_trips_and_repeats_the_challenge_fields_byte_for_byte(string result)
    {
        var answer = Answer with { Result = result };
        Assert.Equal(answer, S.VerifyAnswer(S.SealAnswer(answer, new EcdsaEnvelopeSigner(Source)), Point(Source), Challenge, Now));
        var challenge = Text(S.Encode(Challenge));
        var tail = $",\"checkedAt\":{Answer.CheckedAt.ToUnixTimeMilliseconds()},\"result\":\"{result}\"}}";
        Assert.Equal(challenge[..^1].Replace(S.ChallengeKind, S.AnswerKind) + tail, Text(S.Encode(answer)));
    }

    [Fact]
    public void The_window_has_no_skew_grace_and_is_at_most_ten_seconds()
    {
        Assert.True(S.InWindow(Challenge, Issued));
        Assert.True(S.InWindow(Challenge, Challenge.ExpiresAt.AddTicks(-1)));
        Assert.False(S.InWindow(Challenge, Challenge.ExpiresAt));
        Assert.False(S.InWindow(Challenge, Issued.AddTicks(-1)));
        Assert.False(S.InWindow(Challenge with { ExpiresAt = Issued }, Issued));
        Assert.False(S.InWindow(Challenge with { ExpiresAt = Issued.AddMilliseconds(10_001) }, Issued));
        Assert.True(S.InWindow(Answer, Answer.CheckedAt));
        Assert.False(S.InWindow(Answer, Answer.CheckedAt.AddTicks(-1)));
        Assert.False(S.InWindow(Answer with { CheckedAt = Issued.AddTicks(-10_000) }, Now));
    }

    [Fact]
    public void Sealing_refuses_fields_the_codec_cannot_carry_canonically()
    {
        var signer = new EcdsaEnvelopeSigner(Target);
        foreach (var bad in new[] { Challenge with { ExpiresAt = Issued.AddSeconds(11) }, Challenge with { IssuedAt = Issued.AddTicks(1) },
            Challenge with { Nonce = Codec.Base64Url(new byte[16]) }, Challenge with { Generation = 0 }, Challenge with { AttemptId = Binding.RequestId },
            Challenge with { Binding = Binding with { TargetHost = Binding.SourceHost } },
            Challenge with { Binding = Binding with { Subject = Binding.Subject with { Session = "a+b" } } },
            Challenge with { Binding = Binding with { Subject = Binding.Subject with { Account = new string('c', 32) } } } })
        { Assert.Throws<ArgumentException>(() => S.SealChallenge(bad, signer)); }
        Assert.Throws<ArgumentException>(() => S.SealAnswer(Answer with { Result = "ok" }, signer));
        Assert.Equal(43, S.NewNonce().Length);
    }

    // Phase 1 launches are grantless: the all-zero grant pairs with generation 0, and only with it.
    [Fact]
    public void A_grantless_launch_carries_the_zero_grant_with_generation_0_and_no_other_pairing()
    {
        var grantless = Challenge with { Binding = Binding with { GrantId = Guid.Empty }, Generation = 0 };
        Assert.Equal(grantless, S.VerifyChallenge(S.SealChallenge(grantless, new EcdsaEnvelopeSigner(Target)), Point(Target), grantless.Binding, Now));
        Assert.Throws<ArgumentException>(() => S.SealChallenge(grantless with { Generation = 7 }, new EcdsaEnvelopeSigner(Target)));
    }
}
