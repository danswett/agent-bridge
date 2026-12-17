using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Roster cut 14 (#5728): the latest turn reaches the row as turn {id, startedAt, running}, under rosterTurnV1 only.
public sealed class FleetTurnTests
{
    static readonly DateTimeOffset Started = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    const string Id = "AbCdEfGhIjKlMn_-";
    readonly FakeTimeProvider time = new(Started.AddMinutes(1));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    static Session With(int i, SessionStatus status, string? id = Id, DateTimeOffset? started = null) => FleetPublisherTests.NewSession(i) with
    { Status = status, Activity = new Activity { Turn = id }, TurnStartedAt = started ?? Started };

    [Fact]
    public async Task A_working_and_an_idle_turn_reach_the_row_and_an_unknown_one_carries_none()
    {
        source.Sessions = [With(1, SessionStatus.Working), With(2, SessionStatus.Idle), With(3, SessionStatus.Working, id: null),
            FleetPublisherTests.NewSession(4) with { Activity = new Activity { Turn = Id } }, With(5, SessionStatus.Working, id: "not a turn id")];
        var logged = new List<string>();
        Assert.True(await new FleetPublisher(source, "machine", time: time, log: logged.Add).PublishAsync(Put, force: true, relaySupportsTurn: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);
        JsonElement Row(int i) => rows[HaContract.NodeId(source.Sessions[i].Id)];
        Assert.Equal((Id, Started, true), RosterTurn.Read(Row(0)));
        Assert.Equal((Id, Started, false), RosterTurn.Read(Row(1)));
        // No id, no start, or an id the host did not make: unknown, never guessed.
        Assert.All(new[] { 2, 3, 4 }, i => Assert.False(Row(i).TryGetProperty("turn", out _)));
        // Left out by the producer, not built and then refused by its own catalog.
        Assert.DoesNotContain(logged, l => l.Contains("turn", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nothing_goes_to_a_relay_without_the_capability_and_it_is_never_stamped()
    {
        source.Sessions = [With(1, SessionStatus.Working)];
        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true));
        Assert.False(Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray()).TryGetProperty("turn", out _));

        Assert.True(await new FleetPublisher(source, "machine", time: time).PublishAsync(Put, force: true, relaySupportsTurn: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var row = Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray());
        Assert.Equal(Id, row.GetProperty("turn").GetProperty("id").GetString());
        Assert.True(row.GetProperty("fieldObservedAt").TryGetProperty("state", out _));
        Assert.False(row.GetProperty("fieldObservedAt").TryGetProperty("turn", out _));
    }

    [Fact]
    public void The_relay_takes_only_the_closed_shape()
    {
        static bool Valid(string turn) => RosterTurn.ValidRow(JsonDocument.Parse("{\"state\":\"working\"" + turn + "}").RootElement);
        const string At = "\"startedAt\":\"2026-12-15T09:00:00Z\"";
        Assert.True(Valid(""));
        Assert.True(Valid(",\"turn\":{\"id\":\"" + Id + "\"," + At + ",\"running\":true}"));
        Assert.False(Valid(",\"turn\":{\"id\":\"short\"," + At + ",\"running\":true}"));
        Assert.False(Valid(",\"turn\":{\"id\":\"AbCdEfGhIjKlMn!-\"," + At + ",\"running\":true}"));
        Assert.False(Valid(",\"turn\":{\"id\":\"" + Id + "\",\"running\":true}"));
        Assert.False(Valid(",\"turn\":{\"id\":\"" + Id + "\"," + At + ",\"running\":\"yes\"}"));
        Assert.False(Valid(",\"turn\":{\"id\":\"" + Id + "\"," + At + ",\"running\":true,\"text\":\"x\"}"));
        Assert.False(Valid(",\"turn\":\"" + Id + "\""));
    }
}
