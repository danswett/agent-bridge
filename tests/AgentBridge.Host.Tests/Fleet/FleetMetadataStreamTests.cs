using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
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
        JsonElement Sign(JsonObject record) => FleetRecordSigning.SignWithMetadata(JsonSerializer.SerializeToElement(record),
            bytes => P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));
        // #8996: `sig` covers the base and `msig` the whole record; the groups hold only when both do.
        bool Holds(JsonObject record) => JsonSerializer.SerializeToElement(record) is var e && FleetRecordSigning.Verify(e, point) && FleetRecordSigning.VerifyMetadata(e, point);
        JsonElement Frame(string type, long revision, JsonElement record, bool part = false) => JsonSerializer.SerializeToElement(part
            ? new { t = type, generation = Generation, revision, machine = "M", part = 1, of = 1, online = true, record }
            : (object)new { t = type, generation = Generation, revision, machine = "M", online = true, record });

        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [Frame("registry", 1, Sign(RegistryMetadataStreamTests.Full(1)), part: true),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 1, known = Array.Empty<object>() })]));
        JsonObject Retained() => JsonNode.Parse(cache.Snapshot!.Frames.Single().GetProperty("record").GetRawText())!.AsObject();
        Assert.True(Holds(Retained()));
        cache.ApplyChanged(Frame("registry-changed", 2, Sign(RegistryMetadataStreamTests.Full(2))));
        var retained = Retained();
        Assert.True(Holds(retained));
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
            Assert.False(Holds(forged));
        }
    }

    // #9117 review: the cache re-encodes each record (`+` becomes \u002B), so a value that fit its budget on the wire must
    // still read after a baseline or a delta, never refusing the machine's publication.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Escape_heavy_metadata_that_fits_on_the_wire_still_reads_after_the_cache_re_encodes_it(bool delta)
    {
        var relaxed = new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        var version = "1" + new string('+', 50);
        JsonObject Heavy(long seq)
        {
            var record = RegistryMetadataStreamTests.Full(seq);
            record["machineMetadata"]!["identity"]![1]!["hostVersion"] = version;
            return record;
        }
        var wire = Heavy(1)["machineMetadata"]!.ToJsonString(relaxed);
        Assert.True(Encoding.UTF8.GetByteCount(wire) + 1 + "\"machineMetadata\":".Length <= 512);
        RosterMachineMetadata.Read(JsonDocument.Parse(wire).RootElement);
        // One byte past the budget on the wire stays refused however it was re-encoded.
        var room = 512 - (Encoding.UTF8.GetByteCount(wire) + 1 + "\"machineMetadata\":".Length);
        var over = JsonSerializer.SerializeToElement(JsonDocument.Parse(wire.Replace(version, version + new string('+', room + 1))).RootElement);
        Assert.Throws<InvalidDataException>(() => RosterMachineMetadata.Read(over, reencoded: true));
        JsonElement Frame(string type, long revision, JsonObject record, bool part = false)
        {
            var frame = new JsonObject { ["t"] = type, ["generation"] = Generation, ["revision"] = revision, ["machine"] = "M", ["online"] = true, ["record"] = record };
            if (part) { frame["part"] = 1; frame["of"] = 1; }
            return JsonDocument.Parse(frame.ToJsonString(relaxed)).RootElement.Clone();
        }

        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [Frame("registry", 1, delta ? RegistryMetadataStreamTests.Full(1) : Heavy(1), part: true),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 1, known = Array.Empty<object>() })]));
        if (delta) { cache.ApplyChanged(Frame("registry-changed", 2, Heavy(2))); }
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(DateTimeOffset.Parse("2026-12-01T20:00:30Z")), currentAccount: () => "account");
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection { RegistrySnapshot = cache.Snapshot });
        var machine = Assert.Single(await reader.ReadAsync(default));
        Assert.Equal(version, machine.MachineMetadata!.Value.GetProperty("identity")[1].GetProperty("hostVersion").GetString());
        Assert.All(machine.Sessions, s => Assert.NotNull(s.Metadata));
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
