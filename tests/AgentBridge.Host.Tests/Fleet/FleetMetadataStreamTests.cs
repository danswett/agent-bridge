using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Roster;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// R2 (#4969) slice 10: groups are signed record members, so the stream carries them byte-for-byte and a relay cannot
// alter, add or strip one undetected; an account switch publishes nothing from the previous connection.
public sealed class FleetMetadataStreamTests
{
    const string Generation = "0123456789abcdef";

    [Fact]
    public void Signed_groups_cross_the_stream_intact_and_any_tampering_fails_verification()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = key.ExportParameters(false).Q;
        byte[] point = [4, .. q.X!, .. q.Y!];
        JsonElement Sign(JsonObject record) => FleetRecordSigning.Sign(JsonSerializer.SerializeToElement(record),
            bytes => P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));
        JsonElement Frame(string type, long revision, JsonElement record, bool part = false) => JsonSerializer.SerializeToElement(part
            ? new { t = type, generation = Generation, revision, machine = "M", part = 1, of = 1, online = true, record }
            : (object)new { t = type, generation = Generation, revision, machine = "M", online = true, record });

        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [Frame("registry", 1, Sign(RegistryMetadataStreamTests.Full(1)), part: true),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 1, known = Array.Empty<object>() })]));
        JsonObject Retained() => JsonNode.Parse(cache.Snapshot!.Frames.Single().GetProperty("record").GetRawText())!.AsObject();
        Assert.True(FleetRecordSigning.Verify(JsonSerializer.SerializeToElement(Retained()), point));
        cache.ApplyChanged(Frame("registry-changed", 2, Sign(RegistryMetadataStreamTests.Full(2))));
        var retained = Retained();
        Assert.True(FleetRecordSigning.Verify(JsonSerializer.SerializeToElement(retained), point));
        Assert.NotNull(retained["machineMetadata"]);

        Action<JsonObject>[] tampering =
        [
            r => r["machineMetadata"]!["load"]![1]!["cpuPercent"] = 51,
            r => r["machineMetadata"]!["o"]![1]![3] = "verified",
            r => r.Remove("machineMetadata"),
            r => r["sessions"]![0]!["metadata"]!["displayRole"]![1]!["role"] = "chief",
            r => r["sessions"]![1]!["metadata"]!["assignment"]![1]!["branch"] = "main",
            r => r["sessions"]![2]!["metadata"]!["usage"]![1]!["buckets"]![0]!["used"] = 1,
            r => r["sessions"]![2]!.AsObject().Remove("metadata"),
            r => r["sessions"]![0]!["metadata"] = JsonNode.Parse(RegistryRoleMetadataTests.Meter),
        ];
        foreach (var change in tampering)
        {
            var forged = retained.DeepClone().AsObject();
            change(forged);
            Assert.False(FleetRecordSigning.Verify(JsonSerializer.SerializeToElement(forged), point));
        }
    }

    [Fact]
    public async Task An_account_switch_publishes_no_group_from_the_previous_connection()
    {
        static RelayRegistrySnapshot Snapshot(JsonObject record, long revision) =>
            new(Generation, revision, [JsonSerializer.SerializeToElement(new { machine = "M", online = true, record })]);
        var account = "account";
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T20:00:30Z")), currentAccount: () => account);
        var old = new LocalFleetRegistryTests.Connection { RegistrySnapshot = Snapshot(RegistryMetadataStreamTests.Full(1), 1) };
        reader.AttachRegistry(old);
        var machine = Assert.Single(await reader.ReadAsync(default));
        Assert.NotNull(machine.MachineMetadata);
        Assert.All(machine.Sessions, s => Assert.NotNull(s.Metadata));

        account = "other";
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { AccountId = account, RegistrySnapshot = Snapshot(RegistryMetadataStreamTests.Bare(1), 1) });
        old.RegistrySnapshot = Snapshot(RegistryMetadataStreamTests.Full(2), 2);
        old.Registry();
        machine = Assert.Single(await reader.ReadAsync(default));
        Assert.Null(machine.MachineMetadata);
        Assert.All(machine.Sessions, s => Assert.Null(s.Metadata));
    }
}
