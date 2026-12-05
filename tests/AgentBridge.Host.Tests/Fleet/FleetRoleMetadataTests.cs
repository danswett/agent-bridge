using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Transport.Tests;
using Xunit;

public sealed class FleetRoleMetadataTests
{
    [Fact]
    public void Parsing_round_trips_role_metadata_without_publishing_it_as_legacy_facts()
    {
        var record = RegistryRoleMetadataTests.Record();
        var frame = JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record });
        var session = Assert.Single(Assert.Single(RelayFleetRoster.Parse([frame])).Sessions);
        Assert.Equal(RegistryRoleMetadataTests.Metadata, session.Metadata!.Value.GetRawText());
        Assert.Null(session.DisplayRole);
        Assert.Null(session.SessionRole);
        Assert.False(JsonSerializer.SerializeToElement(session).TryGetProperty(nameof(FleetSession.Metadata), out _));
        var bad = JsonSerializer.SerializeToElement(new { machine = "machine", online = true,
            record = RegistryRoleMetadataTests.Record(RegistryRoleMetadataTests.Metadata.Replace("untrusted", "verified")) });
        Assert.Throws<InvalidDataException>(() => RelayFleetRoster.Parse([bad]));
    }
}
