using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Fleet;
using AgentBridge.Roster;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// R2 (#4969): every validated metadata group is retained internally, untrusted, and never reaches a legacy reply.
public sealed class FleetMetadataMaterializationTests
{
    const string Generation = "0123456789abcdef";
    static readonly DateTimeOffset Now = DateTimeOffset.Parse("2026-11-30T00:00:00Z");
    // JsonNode re-escapes "+", so these fixtures keep to characters the default encoder writes verbatim.
    static readonly string Machine = RegistryMachineMetadataTests.Machine.Replace("0.1.1+abc", "0.1.1-abc", StringComparison.Ordinal);

    static JsonNode Rec(long seq, string? machineMetadata = null)
    {
        var record = JsonSerializer.SerializeToNode(new { epoch = Generation, seq, at = Now,
            sessions = new[] { new { node = "agent_bridge_aaaaaaaaaaaaaaaa", name = "session", state = "idle", since = Now } } })!;
        if (machineMetadata is not null) { record["machineMetadata"] = JsonNode.Parse(machineMetadata); }
        return record;
    }

    static JsonElement Frame(JsonNode record) => JsonSerializer.SerializeToElement(new { machine = "M", online = true, record });

    [Theory]
    [InlineData(RegistryRoleMetadataTests.Shared, "builder-7")]
    [InlineData(RegistryRoleMetadataTests.Provenance, null)]
    [InlineData(RegistryRoleMetadataTests.Meter, null)]
    public void Every_session_group_round_trips_without_reaching_the_legacy_reply(string metadata, string? name)
    {
        var frame = JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record = RegistryRoleMetadataTests.Record(metadata, name) });
        var session = Assert.Single(Assert.Single(RelayFleetRoster.Parse([frame])).Sessions);
        Assert.Equal(metadata, session.Metadata!.Value.GetRawText());
        Assert.DoesNotContain("\"o\"", JsonSerializer.Serialize(session), StringComparison.Ordinal);
    }

    [Fact]
    public void Machine_metadata_round_trips_without_changing_the_legacy_reply()
    {
        var machine = Assert.Single(RelayFleetRoster.Parse([Frame(Rec(1, Machine))]));
        Assert.Equal(Machine, machine.MachineMetadata!.Value.GetRawText());
        var legacy = Assert.Single(RelayFleetRoster.Parse([Frame(Rec(1))]));
        Assert.Null(legacy.MachineMetadata);
        Assert.Equal(JsonSerializer.Serialize(legacy), JsonSerializer.Serialize(machine));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Malformed_machine_metadata_refuses_publication_and_a_valid_replacement_recovers_without_resurrection(bool delta)
    {
        var connection = new LocalFleetRegistryTests.Connection { RegistrySnapshot = new(Generation, 1, [Frame(Rec(1, Machine))]) };
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now));
        reader.AttachRegistry(connection);
        Assert.Equal(Machine, Assert.Single(await reader.ReadAsync(default)).MachineMetadata!.Value.GetRawText());

        var cache = new RelayRegistryCache();
        void Baseline(JsonNode record) => Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 0, part = 1, of = 1, machine = "M", online = true, record }),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = Generation, revision = 0, known = new object[0] })]));
        var bad = Rec(2, Machine.Replace("\"host-observed\",\"untrusted\"", "\"host-observed\",\"verified\""));
        if (delta)
        {
            Baseline(Rec(1, Machine));
            cache.ApplyChanged(JsonSerializer.SerializeToElement(new { t = "registry-changed", generation = Generation, revision = 1, machine = "M", online = true, record = bad }));
        }
        else { Baseline(bad); }
        connection.RegistrySnapshot = cache.Snapshot;
        Assert.Null(Record.Exception(connection.Registry));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadAsync(default));
        Assert.StartsWith("refused: local fleet registry unavailable: invalid metadata", error.Message);

        // A replacement record that omits machineMetadata clears it: nothing merges back from an earlier revision.
        connection.RegistrySnapshot = new(Generation, 2, [Frame(Rec(3))]);
        connection.Registry();
        Assert.Null(Assert.Single(await reader.ReadAsync(default)).MachineMetadata);
    }

    // R2h (Refs #8996): a newer relay may pass a group this host never advertised. The host keeps the whole publication,
    // with every group it knows, and holds nothing it does not, so no output of it can show one.
    static FleetMachine WithFuture()
    {
        var record = Rec(1, Machine.Insert(Machine.Length - 1, RegistryRoleMetadataTests.Future));
        record["sessions"]![0]!["metadata"] = JsonNode.Parse(RegistryRoleMetadataTests.Shared.Insert(RegistryRoleMetadataTests.Shared.Length - 1, RegistryRoleMetadataTests.Future));
        return Assert.Single(RelayFleetRoster.Parse([Frame(record)]));
    }

    [Fact]
    public void A_group_the_host_never_advertised_keeps_the_whole_publication()
    {
        var machine = WithFuture();
        Assert.Equal("session", Assert.Single(machine.Sessions).Name);
        Assert.Equal(RegistryRoleMetadataTests.Shared, machine.Sessions[0].Metadata!.Value.GetRawText());
        Assert.Equal(Machine, machine.MachineMetadata!.Value.GetRawText());
    }

    [Fact]
    public void Host_output_hides_a_group_it_never_advertised()
    {
        var machine = WithFuture();
        Assert.False(machine.Sessions[0].Metadata!.Value.TryGetProperty("future", out _));
        Assert.False(machine.MachineMetadata!.Value.TryGetProperty("future", out _));
        Assert.DoesNotContain("future", JsonSerializer.Serialize(machine), StringComparison.Ordinal);
    }

    // #9118 review: a dropped group takes any observation only it used, so what the host holds reads again; with no
    // known group left the metadata is absent and the publication still stands.
    [Fact]
    public void A_dropped_group_takes_its_own_observation_and_what_remains_reads_again()
    {
        var at = JsonDocument.Parse(RegistryRoleMetadataTests.Shared).RootElement.GetProperty("o")[0][1].GetString();
        var own = $"[1,\"{at}\",\"host-observed\",\"untrusted\",\"known\"]";
        const string Future = ",\"future\":[0,{\"x\":1}]";
        var session = RegistryRoleMetadataTests.Shared.Replace("\"o\":[", "\"o\":[" + own + ",").Replace("\"displayRole\":[0", "\"displayRole\":[1")
            .Replace("\"lifecycle\":[0", "\"lifecycle\":[1").Replace("\"name\":[1", "\"name\":[2");
        var small = Machine[..Machine.IndexOf(",\"counts\"", StringComparison.Ordinal)] + "}";
        var machine = small.Replace("\"o\":[", "\"o\":[" + own + ",").Replace("\"identity\":[0", "\"identity\":[1")
            .Replace("\"load\":[1", "\"load\":[2").Replace("\"connectivity\":[1", "\"connectivity\":[2");
        var record = Rec(1, machine.Insert(machine.Length - 1, Future));
        record["sessions"]![0]!["metadata"] = JsonNode.Parse(session.Insert(session.Length - 1, Future));
        var read = Assert.Single(RelayFleetRoster.Parse([Frame(record)]));
        Assert.Equal(RegistryRoleMetadataTests.Shared, read.Sessions[0].Metadata!.Value.GetRawText());
        Assert.Equal(small, read.MachineMetadata!.Value.GetRawText());
        Assert.NotNull(RosterRoleMetadata.Read(read.Sessions[0].Metadata!.Value, named: true, RosterRoleMetadata.Groups));
        Assert.NotNull(RosterMachineMetadata.Read(read.MachineMetadata!.Value));

        var foreignOnly = "{\"o\":[" + own + "]" + Future + "}";
        record = Rec(1, foreignOnly);
        record["sessions"]![0]!["metadata"] = JsonNode.Parse(foreignOnly);
        read = Assert.Single(RelayFleetRoster.Parse([Frame(record)]));
        Assert.Equal("session", Assert.Single(read.Sessions).Name);
        Assert.Null(read.Sessions[0].Metadata);
        Assert.Null(read.MachineMetadata);
    }
}
