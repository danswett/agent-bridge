using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Roster cut 14 (#5728): the session's own activity and its agent's progress reach the row as times, under rosterActivityTimesV1 only.
public sealed class FleetActivityTimesTests
{
    static readonly DateTimeOffset Worked = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    readonly FakeTimeProvider time = new(Worked.AddMinutes(5));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Each_time_reaches_the_row_and_an_unknown_one_is_left_out()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1) with { LastActivityAt = Worked, AnsweredAt = Worked.AddSeconds(-30) },
            FleetPublisherTests.NewSession(2) with { LastActivityAt = Worked }, FleetPublisherTests.NewSession(3)];
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsActivityTimes: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);
        JsonElement Row(int i) => rows[HaContract.NodeId(source.Sessions[i].Id)];
        Assert.Equal((Worked, Worked.AddSeconds(-30)), RosterActivityTimes.Read(Row(0)));
        Assert.Equal((Worked, null), RosterActivityTimes.Read(Row(1)));
        Assert.False(Row(1).TryGetProperty("lastProgressAt", out _));
        Assert.False(Row(2).TryGetProperty("lastActivityAt", out _));
        Assert.False(Row(2).TryGetProperty("lastProgressAt", out _));
    }

    [Fact]
    public async Task Nothing_goes_to_a_relay_without_the_capability_and_neither_is_stamped()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1) with { LastActivityAt = Worked, AnsweredAt = Worked }];
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true));
        var plain = Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray());
        Assert.False(plain.TryGetProperty("lastActivityAt", out _) || plain.TryGetProperty("lastProgressAt", out _));

        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsActivityTimes: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var row = Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray());
        Assert.True(row.TryGetProperty("lastActivityAt", out _));
        var stamps = row.GetProperty("fieldObservedAt");
        Assert.True(stamps.TryGetProperty("state", out _));
        Assert.False(stamps.TryGetProperty("lastActivityAt", out _) || stamps.TryGetProperty("lastProgressAt", out _));
    }

    [Fact]
    public void The_relay_takes_only_times()
    {
        static bool Valid(string times) => RosterActivityTimes.ValidRow(JsonDocument.Parse("{\"state\":\"working\"" + times + "}").RootElement);
        Assert.True(Valid(""));
        Assert.True(Valid(",\"lastActivityAt\":\"2026-12-15T09:00:00Z\",\"lastProgressAt\":\"2026-12-15T08:59:30Z\""));
        Assert.False(Valid(",\"lastActivityAt\":\"yesterday\""));
        Assert.False(Valid(",\"lastProgressAt\":12"));
        Assert.False(Valid(",\"lastActivityAt\":null"));
    }
}
