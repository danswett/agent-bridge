using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class FleetListTests
{
    [Theory]
    [InlineData("occupied", "occupied")]
    // A code this reader does not know still marks the session.
    [InlineData("somethingLater", "unknown")]
    public async Task Fleet_list_carries_a_delivery_refusal_and_never_loses_one_it_does_not_know(string sent, string read)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var row = await EvidenceRow("""{"deliveryRefused":{"since":"2026-11-07T12:00:00Z","code":""" + JsonSerializer.Serialize(sent) + "}}");
        Assert.Equal(read, row.GetProperty("deliveryRefused").GetProperty("code").GetString());
        Assert.Equal(Started, row.GetProperty("deliveryRefused").GetProperty("since").GetDateTimeOffset());
    }

    [Theory]
    [InlineData("", false)]
    [InlineData(",\"markersComplete\":true", false)]
    [InlineData(",\"markersComplete\":false", true)]
    [InlineData(",\"markersComplete\":\"later\"", true)]
    public async Task Fleet_list_says_per_machine_when_its_markers_are_incomplete(string member, bool incomplete)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        roster.Machines = RelayFleetRoster.Parse([JsonDocument.Parse("""{"machine":"fixture","online":true,"record":{"sessions":[]""" + member + "}}").RootElement]);
        var machine = JsonSerializer.SerializeToElement(await Op().HandleAsync(Hello(AgentProtocol.ScopeRead), Body("{}")), Web).GetProperty("machines")[0];
        Assert.Equal(incomplete, machine.TryGetProperty("markersComplete", out var value) && !value.GetBoolean());
        Assert.Equal(incomplete, machine.TryGetProperty("markersComplete", out _));
    }
}
