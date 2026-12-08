using System.Security.Cryptography;
using AgentBridge.AgentEnvelope;
using AgentBridge.Roster;
using Xunit;

namespace AgentBridge.Transport.Tests;

public class DurableMessageEligibilityTests
{
    sealed class Example : IDisposable
    {
        readonly P256KeyPair sender = P256KeyPair.Generate();
        readonly P256KeyPair target = P256KeyPair.Generate();
        readonly ECDsa signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        public DurableMessageBinding Opened { get; }
        public DurableMessageClaim Claim { get; set; }
        public DurableMessageEligibilityContext Current { get; set; }
        public byte[] Body = "hello"u8.ToArray(), Signature = [], Proof = [];

        public Example(string agent = "copilot", string? senderPermissions = null, string? targetPermissions = null)
        {
            var principal = new AgentPrincipal(Wire.DeviceId(sender.Public), Codec.Base64Url(SHA256.HashData(sender.Public)),
                "sender-session", Codec.Base64Url(new byte[12]), "", agent, "");
            Opened = new("7", principal.Machine, $"agent:{principal.Machine}/{principal.Session}",
                Wire.DeviceId(target.Public), "target-session", "incarnation-a", Guid.NewGuid());
            Claim = new(Opened, principal, EnvelopeBody.HashOf(Body));
            var point = signer.ExportParameters(false).Q;
            Current = new("7", Opened.TargetHost,
                new(principal.Session, principal.Instance, true, senderPermissions),
                new(Opened.TargetSession, Opened.TargetInstance, true, targetPermissions),
                sender.Public, [4, .. point.X!, .. point.Y!], target, false, true, true);
            Resign();
        }

        public void Resign()
        {
            byte[] frame;
            try { frame = DurableMessageAdmission.SigningBytes(Claim); } catch (CapsuleException) { return; }
            Signature = P256.Normalize(new EcdsaEnvelopeSigner(signer).Sign(frame));
            Proof = DurableMessageAdmission.DeviceProof(sender, target.Public, Claim);
        }
        public AdmittedDurableMessage Admit(int version = DurableMessageClaimBytes.SigningVersion) =>
            DurableMessageEligibility.Admit(version, Opened, Claim, Body, Signature, Proof, Current);
        public void Refuses(string reason) => Assert.Equal(reason, Assert.Throws<CapsuleException>(() => Admit()).Code);
        public void Dispose() { sender.Dispose(); target.Dispose(); signer.Dispose(); }
    }

    public static IEnumerable<object?[]> PermissionModes()
    {
        foreach (var agent in new[] { "copilot", "claude", "codex" })
        foreach (var sender in new string?[] { "ask", "allowAll", null })
        foreach (var target in new string?[] { "ask", "allowAll", null })
        { yield return [agent, sender, target]; }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Normal_messages_admit_absence_and_bind_it_in_both_signature_and_proof(bool credential)
    {
        using var e = new Example();
        e.Claim = e.Claim with { Principal = e.Claim.Principal with { Credential = null!, Launcher = null! } };
        e.Resign();
        Assert.NotNull(e.Admit());
        var absentProof = e.Proof;
        e.Claim = e.Claim with { Principal = credential ? e.Claim.Principal with { Credential = "" } : e.Claim.Principal with { Launcher = "" } };
        e.Refuses("signature");
        e.Resign(); e.Proof = absentProof;
        e.Refuses("device-proof");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    public void Normal_eligibility_also_requires_the_explicit_v2_selector(int version)
    {
        using var e = new Example();
        Assert.Equal("signing-version", Assert.Throws<CapsuleException>(() => e.Admit(version)).Code);
    }

    [Theory]
    [MemberData(nameof(PermissionModes))]
    public void Live_and_restored_sessions_accept_normal_messages_without_launch_records_or_grants(
        string agent, string? senderPermissions, string? targetPermissions)
    {
        using var e = new Example(agent, senderPermissions, targetPermissions);
        var admitted = e.Admit();
        Assert.Equal(e.Opened, admitted.Binding);
        Assert.Equal(e.Claim.Principal, admitted.Principal);
        Assert.Equal("hello"u8.ToArray(), admitted.Body);
        e.Body[0] ^= 1; var copy = admitted.Body; copy[0] ^= 1;
        Assert.Equal("hello"u8.ToArray(), admitted.Body);
    }

    [Theory]
    [InlineData("account", "account")]
    [InlineData("sender-key", "device-proof")]
    [InlineData("target-key", "device-proof")]
    [InlineData("signing-key", "signature")]
    [InlineData("sender-approval", "device-approval")]
    [InlineData("target-approval", "device-approval")]
    [InlineData("kill", "killed")]
    [InlineData("sender-ended", "session-unavailable")]
    [InlineData("target-ended", "session-unavailable")]
    [InlineData("sender-session", "sender-incarnation")]
    [InlineData("sender-instance", "sender-incarnation")]
    [InlineData("target-host", "target-incarnation")]
    [InlineData("target-session", "target-incarnation")]
    [InlineData("target-instance", "target-incarnation")]
    [InlineData("signature", "signature")]
    [InlineData("proof", "device-proof")]
    [InlineData("body", "body-hash")]
    public void Normal_eligibility_keeps_current_authentication_trust_and_incarnation_fences(string field, string reason)
    {
        using var e = new Example(); using var other = new Example();
        var c = e.Current;
        e.Current = field switch
        {
            "account" => c with { Account = "8" },
            "sender-key" => c with { SenderKey = other.Current.SenderKey },
            "target-key" => c with { TargetKey = other.Current.TargetKey },
            "signing-key" => c with { SigningKey = other.Current.SigningKey },
            "sender-approval" => c with { SenderApproved = false },
            "target-approval" => c with { TargetApproved = false },
            "kill" => c with { Killed = true },
            "sender-ended" => c with { Sender = c.Sender with { Live = false } },
            "target-ended" => c with { Target = c.Target with { Live = false } },
            "sender-session" => c with { Sender = c.Sender with { Session = "other" } },
            "sender-instance" => c with { Sender = c.Sender with { Instance = Codec.Base64Url(Enumerable.Repeat((byte)1, 12).ToArray()) } },
            "target-host" => c with { TargetHost = "other" },
            "target-session" => c with { Target = c.Target with { Session = "other" } },
            "target-instance" => c with { Target = c.Target with { Instance = "other" } },
            _ => c,
        };
        if (field == "signature") { e.Signature[^1] ^= 1; }
        if (field == "proof") { e.Proof[0] ^= 1; }
        if (field == "body") { e.Body[0] ^= 1; }
        e.Refuses(reason);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Signed_claims_cannot_relabel_the_authenticated_sender_or_target_device(bool relabelSender)
    {
        using var e = new Example();
        var host = new string('b', 32);
        var p = relabelSender ? e.Claim.Principal with { Machine = host } : e.Claim.Principal;
        var binding = relabelSender
            ? e.Opened with { SenderHost = host, SenderPrincipal = $"agent:{host}/{p.Session}" }
            : e.Opened with { TargetHost = host };
        e.Claim = e.Claim with { Binding = binding, Principal = p };
        if (!relabelSender) { e.Current = e.Current with { TargetHost = host }; }
        e.Resign();
        Assert.Equal("device-proof", Assert.Throws<CapsuleException>(() => DurableMessageEligibility.Admit(
            DurableMessageClaimBytes.SigningVersion, binding, e.Claim, e.Body, e.Signature, e.Proof, e.Current)).Code);
    }

    [Theory]
    [InlineData("priority")]
    [InlineData("session.answer")]
    [InlineData("grant.renew")]
    [InlineData("session.launch")]
    public void Even_authenticated_live_sessions_cannot_mint_priority_answer_or_launch_authority(string action)
    {
        using var e = new Example();
        e.Claim = e.Claim with { Action = action }; e.Resign();
        e.Refuses("action");
    }

    [Theory]
    [InlineData("kind")]
    [InlineData("identity")]
    [InlineData("add")]
    [InlineData("instance")]
    [InlineData("agent")]
    public void Signed_but_malformed_or_nonagent_identity_is_not_normal_message_authority(string field)
    {
        using var e = new Example(); var p = e.Claim.Principal;
        e.Claim = e.Claim with { Principal = field switch
        {
            "kind" => p with { Kind = "person" }, "identity" => p with { Identity = "script:other" },
            "add" => p with { Add = Codec.Base64Url(new byte[32]) },
            "instance" => p with { Instance = "" }, _ => p with { Agent = "" },
        } };
        e.Resign(); e.Refuses("principal");
    }

    public static IEnumerable<object?[]> OptionalLaunchEvidence()
    {
        foreach (var credential in new[] { null, "", Codec.Base64Url(new byte[16]) })
        foreach (var launcher in new[] { null, "", new string('x', 64) })
        { yield return [credential, launcher]; }
    }

    [Theory]
    [MemberData(nameof(OptionalLaunchEvidence))]
    public void Missing_or_well_formed_launch_metadata_remains_optional_for_normal_messages(
        string? credential, string? launcher)
    {
        using var e = new Example();
        e.Claim = e.Claim with { Principal = e.Claim.Principal with
            { Credential = credential!, Launcher = launcher! } };
        e.Resign();
        Assert.NotNull(e.Admit());
    }

    [Theory]
    [InlineData("credential", 21, 'A')]
    [InlineData("credential", 23, 'A')]
    [InlineData("credential", 22, '!')]
    [InlineData("launcher", 65, 'x')]
    [InlineData("launcher", 1, ' ')]
    [InlineData("launcher", 1, '\n')]
    [InlineData("launcher", 1, '\u007f')]
    public void Supplied_launch_metadata_must_be_bounded_and_well_formed_before_signature_verification(
        string field, int length, char character)
    {
        using var e = new Example(); var value = new string(character, length);
        e.Claim = e.Claim with { Principal = field == "credential"
            ? e.Claim.Principal with { Credential = value }
            : e.Claim.Principal with { Launcher = value } };
        e.Resign(); e.Refuses("principal");
        e.Signature = [];
        e.Refuses("principal");
    }

    [Theory]
    [InlineData("context", "account")]
    [InlineData("sender", "session-unavailable")]
    [InlineData("target", "session-unavailable")]
    [InlineData("claim", "binding")]
    public void Missing_current_evidence_or_claim_is_an_explicit_refusal(string field, string reason)
    {
        using var e = new Example();
        if (field == "context") { e.Current = null!; }
        if (field == "sender") { e.Current = e.Current with { Sender = null! }; }
        if (field == "target") { e.Current = e.Current with { Target = null! }; }
        if (field == "claim") { e.Claim = null!; }
        e.Refuses(reason);
    }

    [Fact]
    public void Normal_eligibility_does_not_relax_the_legacy_launch_or_grant_profile()
    {
        using var e = new Example();
        var legacy = new DurableMessageContext(e.Current.Account, e.Current.TargetHost,
            e.Current.Target.Session, e.Current.Target.Instance, e.Current.SenderKey, e.Current.SigningKey,
            e.Current.TargetKey, false, true, true, null, DateTimeOffset.FromUnixTimeSeconds(1000));
        Assert.NotNull(e.Admit());
        Assert.Equal("principal", Assert.Throws<CapsuleException>(() => DurableMessageAdmission.Admit(
            DurableMessageClaimBytes.SigningVersion, e.Opened, e.Claim, e.Body, e.Signature, e.Proof, legacy)).Code);
        e.Claim = e.Claim with { Principal = e.Claim.Principal with
            { Credential = Codec.Base64Url(new byte[16]), Launcher = "terminal" } };
        e.Resign();
        Assert.NotNull(e.Admit());
        Assert.Equal("grant", Assert.Throws<CapsuleException>(() => DurableMessageAdmission.Admit(
            DurableMessageClaimBytes.SigningVersion, e.Opened, e.Claim, e.Body, e.Signature, e.Proof, legacy)).Code);
    }
}
