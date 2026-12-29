using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Roster;
using AgentBridge.Transport.Tests;
using Xunit;

// #8996 N1: `sig` covers the base record (no session metadata, machineMetadata or msig) and `msig` the whole record under
// its own context, so a relay can serve the base to an old reader unchanged and neither signature passes as the other.
public sealed class FleetMetadataSignatureTests
{
    static JsonElement E(JsonNode node) => JsonSerializer.SerializeToElement(node);

    static JsonObject Reversed(JsonObject o) => new(o.Reverse().Select(p => KeyValuePair.Create(p.Key, p.Value?.DeepClone())));

    [Fact]
    public void Base_and_metadata_bytes_ignore_member_order_and_their_own_signatures()
    {
        var full = RegistryMetadataStreamTests.Full(1);
        var bare = full.DeepClone().AsObject();
        bare.Remove(RosterMachineMetadata.Member);
        foreach (var s in bare["sessions"]!.AsArray()) { s!.AsObject().Remove("metadata"); }
        Assert.Equal(FleetRecordSigning.SignedBytes(E(bare)), FleetRecordSigning.BaseBytes(E(full)));
        Assert.Equal(FleetRecordSigning.BaseBytes(E(full)), FleetRecordSigning.BaseBytes(E(Reversed(full))));
        Assert.Equal(FleetRecordSigning.MetadataBytes(E(full)), FleetRecordSigning.MetadataBytes(E(Reversed(full))));
        var signed = full.DeepClone().AsObject();
        signed["sig"] = "AAAA";
        signed[RosterMetadataSignature.Member] = "BBBB";
        Assert.Equal(FleetRecordSigning.BaseBytes(E(full)), FleetRecordSigning.BaseBytes(E(signed)));
        Assert.Equal(FleetRecordSigning.MetadataBytes(E(full)), FleetRecordSigning.MetadataBytes(E(signed)));
        Assert.Equal(FleetRecordSigning.BaseBytes(E(full)), FleetRecordSigning.BaseBytes(E(bare)));
        Assert.NotEqual(FleetRecordSigning.MetadataBytes(E(full)), FleetRecordSigning.MetadataBytes(E(bare)));
        var moved = full.DeepClone().AsObject();
        moved["sessions"]![0]!["state"] = "working";
        Assert.NotEqual(FleetRecordSigning.BaseBytes(E(full)), FleetRecordSigning.BaseBytes(E(moved)));
        Assert.NotEqual(FleetRecordSigning.MetadataBytes(E(full)), FleetRecordSigning.MetadataBytes(E(moved)));
    }

    [Fact]
    public void Base_and_metadata_signatures_never_cross_verify()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = key.ExportParameters(false).Q;
        byte[] point = [4, .. q.X!, .. q.Y!];
        var signed = JsonNode.Parse(FleetRecordSigning.SignWithMetadata(E(RegistryMetadataStreamTests.Full(1)),
            bytes => P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))).GetRawText())!.AsObject();
        Assert.True(FleetRecordSigning.Verify(RosterMetadataSignature.Base(E(signed)), point));
        Assert.True(FleetRecordSigning.VerifyMetadata(E(signed), point));
        // A reader that checks `sig` over the whole record fails: it must check the base (N3).
        Assert.False(FleetRecordSigning.Verify(E(signed), point));

        var swapped = signed.DeepClone().AsObject();
        (swapped["sig"], swapped[RosterMetadataSignature.Member]) = (signed[RosterMetadataSignature.Member]!.DeepClone(), signed["sig"]!.DeepClone());
        Assert.False(FleetRecordSigning.Verify(RosterMetadataSignature.Base(E(swapped)), point));
        Assert.False(FleetRecordSigning.VerifyMetadata(E(swapped), point));

        var tampered = signed.DeepClone().AsObject();
        tampered.Remove(RosterMachineMetadata.Member);
        Assert.False(FleetRecordSigning.VerifyMetadata(E(tampered), point));
        Assert.True(FleetRecordSigning.Verify(RosterMetadataSignature.Base(E(tampered)), point));

        var stripped = signed.DeepClone().AsObject();
        stripped.Remove(RosterMetadataSignature.Member);
        Assert.False(FleetRecordSigning.VerifyMetadata(E(stripped), point));

        // The metadata context keeps a whole-record `sig` from passing as `msig`.
        var plain = JsonNode.Parse(FleetRecordSigning.Sign(E(RegistryMetadataStreamTests.Full(1)),
            bytes => P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))).GetRawText())!.AsObject();
        plain[RosterMetadataSignature.Member] = plain["sig"]!.DeepClone();
        Assert.False(FleetRecordSigning.VerifyMetadata(E(plain), point));
    }
}
