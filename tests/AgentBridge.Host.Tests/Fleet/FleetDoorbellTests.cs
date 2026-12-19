using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #8544: a session the doorbell setting covers whose reader is unproven carries doorbell (with its agentKind) under rosterDoorbellV1 only.
public sealed class FleetDoorbellTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 18, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    [Fact]
    public async Task The_doorbell_reaches_only_a_relay_with_the_capability_names_its_agent_and_is_never_stamped()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1), FleetPublisherTests.NewSession(2) with { Agent = AgentKind.Codex },
            FleetPublisherTests.NewSession(3), FleetPublisherTests.NewSession(4)];
        var (proven, junk) = (source.Sessions[2].Id, source.Sessions[3].Id);
        var publisher = new FleetPublisher(source, "machine", time: time,
            doorbell: (id, _) => id == proven ? null : id == junk ? "doorbellOff:other" : RosterDoorbell.NeverReadInbox);
        Assert.True(await publisher.PublishAsync(Put, force: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r =>
        {
            Assert.False(r.TryGetProperty("doorbell", out _));
            Assert.False(r.TryGetProperty("agentKind", out _));
        });

        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsDoorbell: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);
        JsonElement Row(int i) => rows[HaContract.NodeId(source.Sessions[i].Id)];
        Assert.Equal(RosterDoorbell.NeverReadInbox, RosterDoorbell.Read(Row(0)));
        Assert.Equal("copilot", RosterExecutionIdentity.ReadKind(Row(0)));
        Assert.Equal("codex", RosterExecutionIdentity.ReadKind(Row(1)));
        Assert.False(Row(0).GetProperty("fieldObservedAt").TryGetProperty("doorbell", out _));
        foreach (var i in new[] { 2, 3 })
        {
            Assert.False(Row(i).TryGetProperty("doorbell", out _));
            Assert.False(Row(i).TryGetProperty("agentKind", out _));
        }
    }
}
