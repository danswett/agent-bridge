using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Roster;
using Xunit;
using Xunit.Abstractions;

public sealed class FleetRosterDensityTests(ITestOutputHelper output)
{
    const string At = "2026-12-01T20:00:00Z";
    const string Id = "12345678-1234-4234-8234-123456789abc";

    [Fact]
    public void R1_representative_full_enrichment_fits_all_64_rows_under_the_negotiated_cap()
    {
        // Same complete synthetic groups as PR 5212 at 17c46a088ee9a901dcb50c65e3efa384b0166592.
        var metadata = JsonNode.Parse($$"""
        {
          "o":[[1,"{{At}}","launcher-claim","untrusted","known"],[1,"{{At}}","host-observed","untrusted","known"]],
          "displayRole":[0,{"role":"reviewer","roleId":"{{Id}}"}],"name":[0,{"source":"launcher"}],
          "lifecycle":[0,{"class":"builder-assignment","policyRef":"policy","protected":true,"keepAlive":true,"endWhenIdle":false}],
          "launch":[1,{"requestId":"{{Id}}","launcherKind":"agent","launcherSessionId":"{{Id}}","leadSessionId":"{{Id}}"}],
          "assignment":[0,{"project":"project","provider":"github","repository":"repository","refs":[{"kind":"pr","id":"123","head":"{{new string('a', 40)}}"}]}],
          "queue":[1,{"depth":3,"oldestAt":"{{At}}"}],
          "usage":[1,{"buckets":[{"provider":"provider","unit":"tokens","used":1234,"scale":0,"windowId":"session"}],"coverage":"complete"}]
        }
        """)!;
        var machine = JsonNode.Parse($$"""
        {
          "o":[[1,"{{At}}","person-claim","untrusted","known"],[1,"{{At}}","host-observed","untrusted","known"]],
          "identity":[0,{"role":"agents","hostVersion":"0.1.1"}],
          "load":[1,{"cpuPercent":50,"cores":8,"availableMemoryMiB":8192,"totalMemoryMiB":16384}],
          "connectivity":[1,{"hostOnline":true,"relayOnline":true,"lastSeen":"{{At}}"}],
          "counts":[1,{"working":64,"waiting":0,"idle":0,"ending":0,"complete":true}]
        }
        """)!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = key.ExportParameters(false).Q;
        foreach (var (count, expected) in new[] { (13, 15587), (32, 37171), (57, 65571), (58, 66707), (64, 73523) })
        {
            var rows = new JsonArray();
            for (var i = 0; i < count; i++)
            {
                var id = i.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
                rows.Add(new JsonObject { ["id"] = id, ["node"] = "agent_bridge_" + id, ["name"] = new string('N', 64),
                    ["state"] = "working", ["since"] = At, ["metadata"] = metadata.DeepClone() });
            }
            var record = new JsonObject { ["v"] = 1, ["machine"] = new string('a', 32), ["epoch"] = new string('b', 16),
                ["seq"] = 1, ["at"] = At, ["truncated"] = false, ["sessions"] = rows, ["machineMetadata"] = machine.DeepClone() };
            record["machineMetadata"]!["counts"]![1]!["working"] = count;
            var signed = FleetRecordSigning.SignWithMetadata(JsonSerializer.SerializeToElement(record), bytes =>
                P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));
            Assert.True(FleetRecordSigning.Verify(signed, [4, .. q.X!, .. q.Y!]));
            var bytes = Encoding.UTF8.GetByteCount(signed.GetRawText());
            // #8996: both `sig` and `msig` at maximum width.
            var reserved = bytes + 192 - signed.GetProperty("sig").GetString()!.Length - signed.GetProperty(RosterMetadataSignature.Member).GetString()!.Length;
            Assert.Equal(expected, reserved);
            Assert.True(reserved <= RegistryStreamProtocol.MaxRecordBytes);
            output.WriteLine($"rows={count}; signed={bytes}; signed with maximum signature width={reserved}");
        }
    }
}
