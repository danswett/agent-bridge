using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Xunit;
using Xunit.Abstractions;

public sealed class FleetMetadataSizeTests(ITestOutputHelper output)
{
    // docs/protocol/fleet-registry-extension.md keeps the R1 size proof on the legacy frame budget.
    const int LegacyMaxFrameBytes = 24 * 1024;
    const string At = "2026-12-01T20:00:00Z";
    const string Id = "12345678-1234-4234-8234-123456789abc";
    readonly JsonObject fixture = VectorFiles.Read("fleet-metadata-size.json");
    void Check(JsonObject expected, params (string Key, int Value)[] values)
    {
        if (Environment.GetEnvironmentVariable(VectorFiles.UpdateVariable) == "1")
        {
            foreach (var (key, value) in values) { expected[key] = value; }
            Assert.Empty(VectorFiles.Stale(new Dictionary<string, JsonObject> { ["fleet-metadata-size.json"] = fixture }));
        }
        foreach (var (key, value) in values) { Assert.Equal(expected[key]!.GetValue<int>(), value); }
    }

    static JsonArray Observation(string source = "host-observed") => new(new JsonArray(1, At, source, "untrusted", "known"));
    static JsonArray Group(JsonNode value, int observation = 0) => new(observation, value);
    static JsonObject Role() => new() { ["role"] = "reviewer", ["roleId"] = Id };

    static JsonObject Metadata(bool roleOnly = false)
    {
        var m = new JsonObject { ["o"] = Observation("launcher-claim"), ["displayRole"] = Group(Role()) };
        if (roleOnly) { return m; }
        m["o"]!.AsArray().Add(Observation()[0]!.DeepClone());
        m["name"] = Group(new JsonObject { ["source"] = "launcher" });
        m["lifecycle"] = Group(new JsonObject
        {
            ["class"] = "builder-assignment", ["policyRef"] = "policy",
            ["protected"] = true, ["keepAlive"] = true, ["endWhenIdle"] = false,
        });
        m["launch"] = Group(new JsonObject
        {
            ["requestId"] = Id, ["launcherKind"] = "agent", ["launcherSessionId"] = Id, ["launcherActivationId"] = Id,
        }, 1);
        m["assignment"] = Group(new JsonObject
        {
            ["project"] = "project", ["provider"] = "github", ["repository"] = "repository",
            ["refs"] = new JsonArray(new JsonObject { ["kind"] = "pr", ["id"] = "123", ["head"] = new string('a', 40) }),
        });
        m["queue"] = Group(new JsonObject { ["depth"] = 3, ["oldestAt"] = At }, 1);
        m["usage"] = Group(new JsonObject
        {
            ["buckets"] = new JsonArray(new JsonObject
            {
                ["provider"] = "provider", ["unit"] = "tokens", ["used"] = 1234, ["scale"] = 0, ["windowId"] = "session",
            }),
            ["coverage"] = "complete",
        }, 1);
        return m;
    }

    static JsonObject Machine() => new()
    {
        ["o"] = new JsonArray(Observation("person-claim")[0]!.DeepClone(), Observation()[0]!.DeepClone()),
        ["identity"] = Group(new JsonObject { ["role"] = "agents", ["hostVersion"] = "0.1.1" }),
        ["load"] = Group(new JsonObject { ["cpuPercent"] = 50, ["cores"] = 8, ["availableMemoryMiB"] = 8192, ["totalMemoryMiB"] = 16384 }, 1),
        ["connectivity"] = Group(new JsonObject { ["hostOnline"] = true, ["relayOnline"] = true, ["lastSeen"] = At }, 1),
        ["counts"] = Group(new JsonObject { ["working"] = 64, ["waiting"] = 0, ["idle"] = 0, ["ending"] = 0, ["complete"] = true }, 1),
    };

    static int Bytes(JsonNode value) => Encoding.UTF8.GetByteCount(value.ToJsonString(ProtocolJson.Options));
    static int Added(string key, JsonNode value) => Bytes(new JsonObject { [key] = value.DeepClone() }) - 1;
    static JsonObject Record(int count, JsonObject? metadata = null, JsonObject? machine = null)
    {
        var rows = new JsonArray();
        for (var i = 0; i < count; i++)
        {
            var id = i.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
            var row = new JsonObject
            {
                ["id"] = id, ["node"] = "agent_bridge_" + id, ["name"] = new string('N', 64),
                ["state"] = "working", ["since"] = At,
            };
            if (metadata is not null) { row["metadata"] = metadata.DeepClone(); }
            rows.Add(row);
        }
        var record = new JsonObject
        {
            ["v"] = 1, ["machine"] = new string('a', 32), ["epoch"] = new string('b', 16),
            ["seq"] = 1, ["at"] = At, ["truncated"] = false, ["sessions"] = rows,
        };
        if (machine is not null)
        {
            record["machineMetadata"] = machine.DeepClone();
            record["machineMetadata"]!["counts"]![1]!["working"] = count;
        }
        return record;
    }

    int SignedSize(JsonObject record, string? vector = null)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var q = key.ExportParameters(false).Q;
        var signed = FleetRecordSigning.SignWithMetadata(JsonSerializer.SerializeToElement(record), bytes =>
            P256.FromRaw(key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)));
        Assert.True(FleetRecordSigning.Verify(signed, [4, .. q.X!, .. q.Y!]));
        // #8996: a record carrying metadata also carries `msig`; reserve both at maximum width.
        var reserve = 96 - signed.GetProperty("sig").GetString()!.Length
            + (signed.TryGetProperty(RosterMetadataSignature.Member, out var msig) ? 96 - msig.GetString()!.Length : 0);
        var size = Encoding.UTF8.GetByteCount(signed.GetRawText()) + reserve;
        var frame = JsonSerializer.SerializeToElement(new
        {
            t = "registry", id = long.MinValue, machine = new string('a', 32), name = new string('M', 64),
            online = true, lastSeen = At, record = signed, part = 64, of = 64,
            generation = new string('c', 16), revision = long.MaxValue,
        }, ProtocolJson.Options);
        var rows = record["sessions"]!.AsArray().Select(row =>
        {
            var projected = row!.DeepClone().AsObject();
            projected["machine"] = new string('a', 32);
            projected["machineName"] = new string('M', 64);
            projected["ageSeconds"] = long.MaxValue;
            projected["online"] = true;
            projected["messagingTrust"] = "verified";
            return projected;
        }).ToArray();
        var page = JsonSerializer.SerializeToElement(new
        {
            re = long.MinValue, ok = true, result = new
            {
                sessions = rows, machines = new[] { frame },
                page = new { snapshot = new string('c', 32), index = int.MaxValue, count = int.MaxValue, rows = int.MaxValue, next = new string('c', 32) + ".2147483647" },
            },
        }, ProtocolJson.Options);
        var frameSize = Encoding.UTF8.GetByteCount(frame.GetRawText()) + reserve;
        // Deliberately duplicate the signed record in machines: an upper bound, not a future DTO.
        var pageSize = Encoding.UTF8.GetByteCount(page.GetRawText()) + reserve;
        if (vector is not null)
        {
            Check(fixture["cases"]![vector]!.AsObject(), ("rows", rows.Length),
                ("signed", size), ("frame", frameSize), ("page", pageSize));
        }
        if (size <= RegistryStreamProtocol.LegacyMaxRecordBytes)
        {
            Assert.InRange(frameSize, 1, LegacyMaxFrameBytes);
            Assert.InRange(pageSize, 1, 60_000);
        }
        output.WriteLine($"rows={rows.Length}; signed={size}; frame={frameSize}; conservative page={pageSize}");
        return size;
    }

    [Fact]
    public void Full_enrichment_preserves_the_density_shortfall_instead_of_dropping_groups()
    {
        var metadata = Metadata();
        var sessionAdded = Added("metadata", metadata);
        var machineAdded = Added("machineMetadata", Machine());
        var typicalAdded = Added("metadata", Metadata(roleOnly: true));
        Check(fixture, ("sessionAdded", sessionAdded), ("machineAdded", machineAdded), ("typicalRoleOnlyAdded", typicalAdded));
        Assert.InRange(sessionAdded, 1, 1024);
        Assert.InRange(machineAdded, 1, 512);
        Assert.InRange(typicalAdded, 1, 256);
        Assert.True(SignedSize(Record(32, metadata, Machine()), "enriched32") > RegistryStreamProtocol.LegacyMaxRecordBytes);
        var rowBytes = Bytes(Record(1, metadata)["sessions"]![0]!);
        var empty = SignedSize(Record(0, machine: Machine()));
        var supported = (RegistryStreamProtocol.LegacyMaxRecordBytes - empty + 1) / (rowBytes + 1);
        output.WriteLine($"session addition={Added("metadata", metadata)}; machine addition={Added("machineMetadata", Machine())}; supported={supported}");
        Assert.InRange(supported, 1, 31);
        Assert.True(SignedSize(Record(supported, metadata, Machine()), "enrichedSupported") <= RegistryStreamProtocol.LegacyMaxRecordBytes);
        Assert.True(SignedSize(Record(supported + 1, metadata, Machine()), "enrichedNext") > RegistryStreamProtocol.LegacyMaxRecordBytes);
        Assert.Null(RosterFields.Check(JsonSerializer.SerializeToElement(Record(1, metadata)), new string('a', 32), out _, out _, out _));
    }

    [Fact]
    public void Legacy_density_fits_but_adding_maximum_role_metadata_to_every_row_does_not()
    {
        Assert.True(SignedSize(Record(64), "legacy64") <= RegistryStreamProtocol.LegacyMaxRecordBytes);
        Assert.True(SignedSize(Record(64, Metadata(roleOnly: true)), "legacyRole64") > RegistryStreamProtocol.LegacyMaxRecordBytes);
    }

    [Fact]
    public void Even_minimal_role_ID_rows_exceed_the_legacy_64_session_record_budget()
    {
        var metadata = Metadata(roleOnly: true);
        metadata["o"]![0]![0] = 0;
        metadata["o"]![0]![2] = "person-claim";
        metadata["displayRole"]![1]!["role"] = "lead";
        var record = Record(64, metadata);
        foreach (var row in record["sessions"]!.AsArray())
        {
            row!.AsObject().Remove("name");
            row["state"] = "idle";
        }
        var size = SignedSize(record);
        Assert.Equal(17_893, size);
        Assert.True(size > RegistryStreamProtocol.LegacyMaxRecordBytes);
    }

    [Fact]
    public void A_maximum_budget_enriched_row_still_fits_as_a_whole_signed_record()
    {
        var metadata = Metadata();
        var assignment = metadata["assignment"]![1]!.AsObject();
        foreach (var field in new[] { "branch", "worktreeId", "statusRef" })
        {
            var remaining = 1024 - Added("metadata", metadata) - field.Length - 6;
            if (remaining > 0) { assignment[field] = new string('x', Math.Min(128, remaining)); }
        }
        Assert.Equal(1024, Added("metadata", metadata));
        var record = Record(1, metadata, Machine());
        var machine = record["machineMetadata"]!;
        machine["identity"]![1]!["hostVersion"] = new string('v', 5 + 512 - Added("machineMetadata", machine));
        Assert.Equal(512, Added("machineMetadata", machine));
        Assert.True(SignedSize(record, "maximumNewBudgets") <= RegistryStreamProtocol.LegacyMaxRecordBytes);
    }
}
