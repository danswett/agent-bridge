using System.Security.Cryptography;
using System.Numerics;
using AgentBridge.AgentEnvelope;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class DurableMessageAdmissionTests
{
    sealed class Example : IDisposable
    {
        readonly P256KeyPair sender = P256KeyPair.Generate();
        readonly P256KeyPair target = P256KeyPair.Generate();
        readonly ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public DurableMessageBinding Opened { get; }
        public DurableMessageClaim Claim { get; set; }
        public DurableMessageContext Current { get; set; }
        public byte[] Body = "hello"u8.ToArray(), Signature = [], Proof = [];

        public Example()
        {
            var principal = new AgentPrincipal(Wire.DeviceId(sender.Public), Codec.Base64Url(SHA256.HashData(sender.Public)),
                "sender-session", Codec.Base64Url(new byte[12]), Codec.Base64Url(new byte[16]), "copilot", "terminal");
            Opened = new("7", principal.Machine, $"agent:{principal.Machine}/{principal.Session}",
                Wire.DeviceId(target.Public), "target-session", "incarnation-a", Guid.NewGuid());
            Claim = new(Opened, principal, EnvelopeBody.HashOf(Body));
            var now = DateTimeOffset.FromUnixTimeSeconds(1000);
            var point = signer.ExportParameters(false).Q;
            Current = new("7", Opened.TargetHost, Opened.TargetSession, Opened.TargetInstance,
                sender.Public, [4, .. point.X!, .. point.Y!], target, false, true, true,
                new("7", principal,
                    Opened.TargetHost, Opened.TargetSession, Opened.TargetInstance, now.AddHours(1)), now);
            Resign();
        }

        public void Resign()
        {
            // v2 has no bytes for a malformed claim, so no sender can sign one; the last
            // signature and proof stand in and admission must still refuse with its fixed code.
            byte[] bytes;
            try { bytes = DurableMessageAdmission.SigningBytes(Claim); } catch (CapsuleException) { return; }
            Signature = SignOver(bytes);
            Proof = DurableMessageAdmission.DeviceProof(sender, target.Public, Claim);
        }
        public byte[] SignOver(byte[] bytes) => P256.Normalize(new EcdsaEnvelopeSigner(signer).Sign(bytes));
        // The device proof recomputed from the design: HKDF over the full 32-byte agreement.
        public byte[] ProofUnder(string domain, byte[] signed)
        {
            var nonce = SHA256.HashData(signed); var b = Claim.Binding;
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, sender.Dh(target.Public), 32, nonce,
                Framing.F(Framing.Label(domain), Framing.Utf8(b.Account), Framing.Utf8(b.SenderHost), Framing.Utf8(b.TargetHost)));
            return Wire.ProofMac(key, nonce, b.Account);
        }
        public byte[] RelayProof()
        {
            var bytes = DurableMessageAdmission.SigningBytes(Claim);
            var shared = sender.Dh(target.Public);
            try { return Wire.ProofMac(shared, SHA256.HashData(bytes), Claim.Binding.Account); }
            finally { CryptographicOperations.ZeroMemory(shared); }
        }
        public AdmittedDurableMessage Admit(int version = DurableMessageClaimBytes.SigningVersion) =>
            DurableMessageAdmission.Admit(version, Opened, Claim, Body, Signature, Proof, Current);
        public byte[] OpenCapsule() => DurableMessageCapsule.Open(
            DurableMessageCapsule.Seal(Body, Opened, target.Public), Opened, target);
        public void Refuses(string reason) => Assert.Equal(reason, Assert.Throws<CapsuleException>(() => Admit()).Code);
        public void Dispose() { sender.Dispose(); target.Dispose(); signer.Dispose(); }
    }

    [Theory]
    [InlineData("binding")]
    [InlineData("principal")]
    [InlineData("action")]
    [InlineData("signature")]
    [InlineData("device-proof")]
    [InlineData("body-hash")]
    [InlineData("account")]
    [InlineData("killed")]
    [InlineData("device-approval")]
    [InlineData("target-incarnation")]
    [InlineData("grant")]
    public void Every_refusal_has_a_fixed_reason_and_never_admits(string reason)
    {
        using var e = new Example();
        switch (reason)
        {
            case "binding": e.Claim = e.Claim with { Binding = e.Opened with { Request = Guid.NewGuid() } }; e.Resign(); break;
            case "principal": e.Claim = e.Claim with { Principal = e.Claim.Principal with { Session = "impostor" } }; e.Resign(); break;
            case "action": e.Claim = e.Claim with { Action = "session.answer" }; e.Resign(); break;
            case "signature": e.Signature[^1] ^= 1; break;
            case "device-proof": e.Proof[0] ^= 1; break;
            case "body-hash": e.Body[0] ^= 1; break;
            case "account": e.Current = e.Current with { Account = "8" }; break;
            case "killed": e.Current = e.Current with { Killed = true }; break;
            case "device-approval": e.Current = e.Current with { SenderApproved = false }; break;
            case "target-incarnation": e.Current = e.Current with { TargetInstance = "incarnation-b" }; break;
            case "grant": e.Current = e.Current with { Now = e.Current.Grant!.ExpiresAt }; break;
        }
        e.Refuses(reason);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(33)]
    public void Impossible_proof_lengths_refuse_without_target_agreement(int length)
    {
        using var e = new Example();
        var target = e.Current.TargetKey!; var calls = 0;
        using var external = P256KeyPair.FromAgreement(target.Public.ToArray(), peer =>
        {
            calls++;
            return target.Dh(peer);
        });
        e.Current = e.Current with { TargetKey = external };
        e.Proof = new byte[length];
        e.Refuses("device-proof");
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Target_agreement_failures_refuse_without_admitting(bool providerThrows)
    {
        using var e = new Example();
        using var unavailable = P256KeyPair.FromAgreement(e.Current.TargetKey!.Public.ToArray(),
            _ => providerThrows ? throw new CryptographicException() : new byte[31]);
        e.Current = e.Current with { TargetKey = unavailable };
        e.Refuses("device-proof");
    }

    [Theory]
    [InlineData("claim", "binding")]
    [InlineData("current", "account")]
    [InlineData("opened-binding", "binding")]
    public void Missing_admission_inputs_refuse_without_admitting(string field, string reason)
    {
        using var e = new Example();
        Assert.Equal(reason, Assert.Throws<CapsuleException>(() => DurableMessageAdmission.Admit(DurableMessageClaimBytes.SigningVersion,
            field == "opened-binding" ? null! : e.Opened, field == "claim" ? null! : e.Claim,
            e.Body, e.Signature, e.Proof, field == "current" ? null! : e.Current)).Code);
    }

    [Fact]
    public void All_pass_admits_only_a_message_and_retains_no_mutable_body_alias()
    {
        using var e = new Example();
        e.Current = e.Current with { Now = e.Current.Now.AddMinutes(10) };
        e.Body = e.OpenCapsule();
        var admitted = e.Admit();
        Assert.Equal(e.Opened, admitted.Binding);
        Assert.Equal(e.Claim.Principal, admitted.Principal);
        Assert.Equal("hello"u8.ToArray(), admitted.Body);
        e.Body[0] ^= 1; var copy = admitted.Body; copy[0] ^= 1;
        Assert.Equal("hello"u8.ToArray(), admitted.Body);
    }

    [Theory]
    [InlineData("priority")]
    [InlineData("session.answer")]
    [InlineData("grant.renew")]
    public void A_valid_signature_and_proof_cannot_issue_priority_approve_or_renew(string action)
    {
        using var e = new Example(); var grant = e.Current.Grant;
        e.Claim = e.Claim with { Action = action }; e.Resign();
        e.Refuses("action");
        Assert.Same(grant, e.Current.Grant);
    }

    [Theory]
    [InlineData("account")]
    [InlineData("sender")]
    [InlineData("principal")]
    [InlineData("host")]
    [InlineData("session")]
    [InlineData("instance")]
    [InlineData("version")]
    public void Signed_claim_must_match_every_opened_capsule_binding(string field)
    {
        using var e = new Example(); var b = e.Opened;
        e.Claim = e.Claim with { Binding = field switch
        {
            "account" => b with { Account = "8" }, "sender" => b with { SenderHost = new string('b', 32) },
            "principal" => b with { SenderPrincipal = "agent:other" }, "host" => b with { TargetHost = new string('c', 32) },
            "session" => b with { TargetSession = "other" }, "instance" => b with { TargetInstance = "other" },
            _ => b with { Version = 2 },
        } };
        e.Resign(); e.Refuses("binding");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("revoked")]
    [InlineData("account")]
    [InlineData("sender")]
    [InlineData("principal")]
    [InlineData("credential")]
    [InlineData("host")]
    [InlineData("session")]
    [InlineData("instance")]
    public void Current_grant_must_still_cover_this_exact_principal_and_target(string field)
    {
        using var e = new Example(); var g = e.Current.Grant!;
        e.Current = e.Current with { Grant = field switch
        {
            "missing" => null, "revoked" => g with { Revoked = true }, "account" => g with { Account = "8" },
            "sender" => g with { Principal = g.Principal with { Machine = "other" } },
            "principal" => g with { Principal = g.Principal with { Session = "other" } },
            "credential" => g with { Principal = g.Principal with { Credential = "other" } },
            "host" => g with { TargetHost = "other" },
            "session" => g with { TargetSession = "other" }, _ => g with { TargetInstance = "other" },
        } };
        e.Refuses("grant");
    }

    [Theory]
    [InlineData("sender-key", "device-proof")]
    [InlineData("target-key", "device-proof")]
    [InlineData("signing-key", "signature")]
    [InlineData("target-approval", "device-approval")]
    [InlineData("target-host", "target-incarnation")]
    [InlineData("target-session", "target-incarnation")]
    [InlineData("sender-substitution", "device-proof")]
    [InlineData("target-substitution", "device-proof")]
    [InlineData("signing-substitution", "signature")]
    [InlineData("proof-pair", "device-proof")]
    public void Changed_or_unapproved_keys_and_targets_cannot_inherit_admission(string field, string reason)
    {
        using var e = new Example(); using var other = new Example();
        if (field == "proof-pair")
        { e.Proof = DurableMessageAdmission.DeviceProof(other.Current.TargetKey!, e.Current.SenderKey, e.Claim); e.Refuses(reason); return; }
        e.Current = field switch
        {
            "sender-key" => e.Current with { SenderKey = new byte[65] },
            "target-key" => e.Current with { TargetKey = null },
            "signing-key" => e.Current with { SigningKey = new byte[65] },
            "target-approval" => e.Current with { TargetApproved = false },
            "target-host" => e.Current with { TargetHost = "other" },
            "sender-substitution" => e.Current with { SenderKey = other.Current.SenderKey },
            "target-substitution" => e.Current with { TargetKey = other.Current.TargetKey },
            "signing-substitution" => e.Current with { SigningKey = other.Current.SigningKey },
            _ => e.Current with { TargetSession = "other" },
        };
        e.Refuses(reason);
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("add")]
    [InlineData("credential")]
    [InlineData("instance")]
    public void Even_signed_malformed_or_nonagent_principals_refuse(string field)
    {
        using var e = new Example(); var p = e.Claim.Principal;
        e.Claim = e.Claim with { Principal = field switch
        {
            "kind" => p with { Kind = "person" }, "add" => p with { Add = Codec.Base64Url(new byte[32]) },
            "credential" => p with { Credential = "" }, _ => p with { Instance = "" },
        } };
        e.Resign(); e.Refuses("principal");
    }

    [Fact]
    public void Sender_proof_for_another_signed_body_cannot_be_reused()
    {
        using var e = new Example(); var proof = e.Proof;
        e.Body = "different"u8.ToArray();
        e.Claim = e.Claim with { DataSha256 = EnvelopeBody.HashOf(e.Body) };
        e.Resign(); e.Proof = proof; e.Refuses("device-proof");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void The_launch_grant_profile_refuses_either_missing_launch_field(bool credential)
    {
        using var e = new Example();
        e.Claim = e.Claim with { Principal = credential ? e.Claim.Principal with { Credential = null! } : e.Claim.Principal with { Launcher = null! } };
        e.Resign(); e.Refuses("principal");
    }

    [Fact]
    public void Relay_connect_challenge_cannot_supply_a_durable_sender_proof()
    {
        using var e = new Example(); e.Proof = e.RelayProof(); e.Refuses("device-proof");
    }

    [Fact]
    public void A_valid_but_high_s_signature_is_not_admitted()
    {
        using var e = new Example(); var rs = P256.ReadDer(e.Signature)!.Value;
        var order = BigInteger.Parse("0ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551",
            System.Globalization.NumberStyles.HexNumber);
        e.Signature = P256.Der(rs.R, order - rs.S); e.Refuses("signature");
    }

    [Theory]
    [InlineData("empty")]
    [InlineData("oversize")]
    [InlineData("hash-length")]
    [InlineData("hash-format")]
    [InlineData("hash-unused-bits")]
    public void Body_bounds_and_hash_shape_fail_closed(string field)
    {
        using var e = new Example();
        if (field == "empty") { e.Body = []; }
        if (field == "oversize") { e.Body = new byte[4097]; }
        e.Claim = e.Claim with { DataSha256 = field == "hash-length" ? "" :
            field == "hash-format" ? new string('!', 43) :
            field == "hash-unused-bits" ? e.Claim.DataSha256[..^1] + "B" : EnvelopeBody.HashOf(e.Body) };
        if (field == "hash-unused-bits")
        { Assert.Equal("body-hash", Assert.Throws<CapsuleException>(() => DurableMessageClaimBytes.Encode(e.Claim)).Code); }
        e.Resign(); e.Refuses("body-hash");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Only_the_explicitly_selected_signing_version_admits(int version)
    {
        using var e = new Example();
        Assert.Equal("signing-version", Assert.Throws<CapsuleException>(() => e.Admit(version)).Code);
        Assert.Equal("hello"u8.ToArray(), e.Admit().Body);
    }

    [Theory]
    [InlineData("v1-signature", "signature")]
    [InlineData("v1-proof", "device-proof")]
    [InlineData("v1-proof-domain", "device-proof")]
    [InlineData("v2-proof-over-v1-frame", "device-proof")]
    public void A_v1_signature_or_device_proof_is_never_a_v2_admission(string field, string reason)
    {
        using var e = new Example();
        const string v1Proof = "agent-bridge durable message device proof v1";
        var v1 = Framing.F(Framing.Label("agent-bridge durable message admission v1"), System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(e.Claim));
        var v2 = DurableMessageClaimBytes.Encode(e.Claim);
        Assert.Equal(e.Proof, e.ProofUnder(DurableMessageAdmission.DeviceProofDomain, v2));
        switch (field)
        {
            case "v1-signature": e.Signature = e.SignOver(v1); break;
            case "v1-proof": e.Proof = e.ProofUnder(v1Proof, v1); break;
            case "v1-proof-domain": e.Proof = e.ProofUnder(v1Proof, v2); break;
            default: e.Proof = e.ProofUnder(DurableMessageAdmission.DeviceProofDomain, v1); break;
        }
        e.Refuses(reason);
    }

    [Theory]
    [InlineData("raw")]
    [InlineData("trailing")]
    [InlineData("padded")]
    [InlineData("long-form")]
    public void Only_strict_minimal_der_signatures_are_admitted(string form)
    {
        using var e = new Example(); var rs = P256.ReadDer(e.Signature)!.Value;
        byte[] Fixed(BigInteger v) { var b = v.ToByteArray(isUnsigned: true, isBigEndian: true); return [.. new byte[32 - b.Length], .. b]; }
        var rl = e.Signature[3];
        // BER aliases of the same (r, s): every one verifies under a lenient decoder.
        e.Signature = form switch
        {
            "raw" => [.. Fixed(rs.R), .. Fixed(rs.S)],
            "trailing" => [.. e.Signature, 0],
            "padded" => [0x30, (byte)(e.Signature[1] + 1), 2, (byte)(rl + 1), 0, .. e.Signature[4..(4 + rl)], .. e.Signature[(4 + rl)..]],
            _ => [0x30, 0x81, .. e.Signature[1..]],
        };
        e.Refuses("signature");
    }

    [Fact]
    public void Every_published_producer_artifact_verifies_and_admits_with_the_leading_zero_agreement()
    {
        var a = DurableMessageClaimBytesTests.Fixture["authenticated"]!.AsObject();
        string Hex(string key) => (string)a[key]!;
        byte[] Key(string who, string field) => Convert.FromHexString((string)a["keys"]![who]![field]!);
        P256KeyPair Pair(string who) { var q = Key(who, "public"); return P256KeyPair.FromParameters(Key(who, "d"), q[1..33], q[33..]); }
        var claim = DurableMessageClaimBytesTests.Claim(a); var b = claim.Binding;
        var frame = DurableMessageAdmission.SigningBytes(claim);
        Assert.Equal(Hex("frame"), Convert.ToHexStringLower(frame));
        Assert.Equal(Hex("frameSha256"), Convert.ToHexStringLower(SHA256.HashData(frame)));
        using var sender = Pair("sender"); using var target = Pair("target");
        Assert.Equal(Key("sender", "public"), sender.Public.ToArray()); Assert.Equal(Key("target", "public"), target.Public.ToArray());
        var shared = sender.Dh(target.Public);
        Assert.Equal(Hex("sharedSecret"), Convert.ToHexStringLower(shared)); Assert.Equal(0, shared[0]);
        Assert.Equal(DurableMessageAdmission.DeviceProofDomain, Hex("deviceProofDomain"));
        var info = Framing.F(Framing.Label(Hex("deviceProofDomain")), Framing.Utf8(b.Account), Framing.Utf8(b.SenderHost), Framing.Utf8(b.TargetHost));
        Assert.Equal(Hex("hkdfInfo"), Convert.ToHexStringLower(info));
        Assert.Equal(Hex("hkdfKey"), Convert.ToHexStringLower(HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, SHA256.HashData(frame), info)));
        var proof = DurableMessageAdmission.DeviceProof(sender, target.Public, claim);
        Assert.Equal(Hex("proof"), Convert.ToHexStringLower(proof));
        Assert.Equal(proof, DurableMessageAdmission.DeviceProof(target, sender.Public, claim));
        var body = System.Text.Encoding.ASCII.GetBytes(Hex("body")); var signer = Key("signer", "public");
        var current = new DurableMessageContext(b.Account, b.TargetHost, b.TargetSession, b.TargetInstance, sender.Public.ToArray(), signer,
            target, false, true, true, new(b.Account, claim.Principal, b.TargetHost, b.TargetSession, b.TargetInstance, DateTimeOffset.MaxValue),
            DateTimeOffset.UnixEpoch);
        var artifacts = a["artifacts"]!.AsArray(); Assert.NotEmpty(artifacts);
        foreach (var artifact in artifacts)
        {
            Assert.Equal(DurableMessageClaimBytes.SigningVersion, (int)artifact!["signingVersion"]!);
            var der = Convert.FromHexString((string)artifact["signature"]!);
            Assert.True(P256.ReadDer(der) is { } rs && P256.IsLowS(rs.S) && P256.Verify(signer, frame, der), (string)artifact["producer"]!);
            Assert.Equal(body, DurableMessageAdmission.Admit(DurableMessageClaimBytes.SigningVersion, b, claim, body, der, proof, current).Body);
        }
    }
}
