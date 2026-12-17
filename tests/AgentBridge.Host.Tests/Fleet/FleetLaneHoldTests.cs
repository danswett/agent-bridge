using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Chief m11 (messaging): a lane a draft has held for 2 minutes is visible in fleet list, under rosterLaneHoldV1 only.
public sealed class FleetLaneHoldTests
{
    static readonly DateTimeOffset Since = new(2026, 12, 14, 9, 0, 0, TimeSpan.Zero);
    readonly FakeTimeProvider time = new(Since.AddMinutes(3));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    Task<bool> Publish(bool on) => new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsLaneHold: on);

    static Session Held(int i, string reason, bool blocked) => FleetPublisherTests.NewSession(i) with
    { QueueDeferral = new(reason, Since, Since, 180, blocked) { LaneError = "composer-unverified" } };

    [Fact]
    public async Task Only_a_draft_held_lane_carries_laneHold_and_only_to_a_relay_that_takes_it()
    {
        source.Sessions = [Held(1, "composerNotEmpty", blocked: true), Held(2, "composerNotEmpty", blocked: false), Held(3, "busy", blocked: false)];
        Assert.True(await Publish(on: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("id").GetString()!);
        var hold = rows.Single(r => r.Value.TryGetProperty("laneHold", out _)).Value;
        Assert.Equal(HaContract.NodeId(source.Sessions[0].Id), hold.GetProperty("node").GetString());
        Assert.Equal((RosterLaneHold.Draft, Since), RosterLaneHold.Read(hold));

        Assert.True(await Publish(on: false));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("laneHold", out _)));

        // Never stamped: a reader before laneHold throws on a stamp outside its catalog.
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsLaneHold: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var stamped = sent[^1].GetProperty("sessions").EnumerateArray().Single(r => r.TryGetProperty("laneHold", out _));
        Assert.True(stamped.GetProperty("fieldObservedAt").TryGetProperty("state", out _));
        Assert.False(stamped.GetProperty("fieldObservedAt").TryGetProperty("laneHold", out _));
    }

    [Fact]
    public void Fleet_list_text_adds_the_held_column_only_for_a_draft_hold()
    {
        static string Line(string extra)
        {
            using var output = new StringWriter();
            FleetListCommands.WriteSession(JsonDocument.Parse("{\"node\":\"agent_bridge_0123456789abcdef\",\"machine\":\"m\",\"state\":\"working\"" + extra + "}").RootElement, output);
            return output.ToString().TrimEnd();
        }
        Assert.EndsWith("\tworking\theld: input box not empty", Line(",\"laneHold\":{\"kind\":\"draft\",\"since\":\"2026-12-14T09:00:00Z\"}"));
        Assert.EndsWith("\tworking", Line(""));
        Assert.EndsWith("\tworking", Line(",\"laneHold\":{\"kind\":\"other\"}"));
    }

    [Fact]
    public void The_relay_takes_only_the_closed_draft_hold()
    {
        static bool Valid(string hold) => RosterLaneHold.ValidRow(JsonDocument.Parse("{\"state\":\"working\"" + hold + "}").RootElement);
        Assert.True(Valid(""));
        Assert.True(Valid(",\"laneHold\":{\"kind\":\"draft\",\"since\":\"2026-12-14T09:00:00Z\"}"));
        Assert.False(Valid(",\"laneHold\":{\"kind\":\"busy\",\"since\":\"2026-12-14T09:00:00Z\"}"));
        Assert.False(Valid(",\"laneHold\":{\"kind\":\"draft\"}"));
        Assert.False(Valid(",\"laneHold\":{\"kind\":\"draft\",\"since\":\"2026-12-14T09:00:00Z\",\"text\":\"x\"}"));
        Assert.False(Valid(",\"laneHold\":\"draft\""));
    }
}
