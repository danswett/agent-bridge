using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Host.Fleet.Grants;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// A launch that replaces a session records the exact old id, which reaches the row as replaces under rosterReplacesV1 only.
public sealed class FleetReplacesTests
{
    const string Old = "0b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0";
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    [Fact]
    public async Task The_replaced_id_reaches_only_a_relay_with_the_capability_and_is_never_stamped()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1), FleetPublisherTests.NewSession(2)];
        var first = source.Sessions[0].Id;
        var publisher = new FleetPublisher(source, "machine", time: time, replaces: (id, _) => id == first ? Old : null);
        Assert.True(await publisher.PublishAsync(Put, force: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("replaces", out _)));

        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsReplaces: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);
        var row = rows[HaContract.NodeId(first)];
        Assert.Equal(Old, RosterReplaces.Read(row));
        Assert.False(row.GetProperty("fieldObservedAt").TryGetProperty("replaces", out _));
        Assert.False(rows[HaContract.NodeId(source.Sessions[1].Id)].TryGetProperty("replaces", out _));
    }

    // One read of the hook per row, so replaces and the chain it starts with can never come from two different answers.
    [Fact]
    public async Task The_replaces_hook_is_read_once_per_row_for_both_members()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var calls = 0;
        var chainCalls = 0;
        var publisher = new FleetPublisher(source, "machine", time: time, replaces: (_, _) => { calls++; return Old; },
            replacesChain: (_, _) => { chainCalls++; return [Old, "1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0"]; });
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsReplaces: true, relaySupportsReplacesChain: true));
        Assert.Equal(1, calls);
        Assert.Equal(1, chainCalls);
        Assert.Equal([Old, "1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0"], RosterReplaces.ReadChain(sent[^1].GetProperty("sessions")[0]));
    }

    [Theory]
    [InlineData(Old, null, true)]
    [InlineData("0b1c2d3e4f506172", null, false)]
    [InlineData("builder", null, false)]
    [InlineData(" " + Old, null, false)]
    [InlineData("0B1C2D3E-4F50-6172-8394-A5B6C7D8E9F0", null, false)]
    [InlineData(Old, "1b1c2d3e-4f50-6172-8394-a5b6c7d8e9f0", false)]
    public void A_launch_takes_only_an_exact_session_id_and_never_with_a_resume(string replaces, string? resume, bool valid)
    {
        var input = new FleetLaunchInput(1, Guid.NewGuid(), Guid.Empty, "next", resume is null ? "App" : "", "claude",
            Permissions: "ask", Resume: resume, Replaces: replaces);
        var json = JsonSerializer.SerializeToElement(input, ProtocolJson.Options);
        if (valid) { Assert.Equal(Old, FleetGrantLaunch.Parse(json).Replaces); }
        else { Assert.Throws<FleetLaunchDenied>(() => FleetGrantLaunch.Parse(json)); }
    }
}
