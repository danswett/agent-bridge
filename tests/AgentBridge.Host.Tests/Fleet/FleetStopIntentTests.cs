using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Roster cut 16a (#5743): under rosterStopIntentV1 each row carries its stop intent from the verified stop journal; a session with
// none recorded is known none, an unverified journal leaves the member absent (unknown), and an ended session's row and intent go.
public sealed class FleetStopIntentTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 14, 9, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];
    IReadOnlyDictionary<string, RosterStopIntentValue?>? intents = new Dictionary<string, RosterStopIntentValue?>(StringComparer.OrdinalIgnoreCase);

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    DateTimeOffset verifiedAt = new(2026, 12, 14, 8, 59, 40, TimeSpan.Zero);

    Task<bool> Publish(bool on, bool stamped = false) => new FleetPublisher(source, "machine", time: time,
        stopIntents: () => intents is null ? null : (intents, verifiedAt))
        .PublishAsync(Put, force: true, relaySupportsStopIntent: on, relaySupportsFieldObservedAt: stamped, relaySupportsFieldObservedAtV2: stamped);

    [Fact]
    public async Task A_pending_intent_rides_its_row_known_none_is_explicit_and_it_clears_with_the_session()
    {
        var pending = FleetPublisherTests.NewSession(1);
        var other = FleetPublisherTests.NewSession(2);
        source.Sessions = [pending, other];
        var operation = Guid.NewGuid().ToString("D");
        intents = new Dictionary<string, RosterStopIntentValue?>(StringComparer.OrdinalIgnoreCase) { [pending.Id] = new("attempted", operation, 7) };

        Assert.True(await Publish(on: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToList();
        var withIntent = rows.Single(r => r.GetProperty("stopIntent").GetProperty("state").GetString() == "attempted");
        Assert.Equal((operation, 7L), (withIntent.GetProperty("stopIntent").GetProperty("id").GetString(), withIntent.GetProperty("stopIntent").GetProperty("revision").GetInt64()));
        var none = rows.Single(r => r.GetProperty("stopIntent").GetProperty("state").GetString() == "none");
        Assert.Equal(["state"], none.GetProperty("stopIntent").EnumerateObject().Select(p => p.Name));

        // The session ended: its row, and with it its intent, is gone.
        source.Sessions = [other];
        Assert.True(await Publish(on: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.Equal("none", r.GetProperty("stopIntent").GetProperty("state").GetString()));
    }

    [Fact]
    public async Task An_unverified_journal_or_a_relay_without_the_capability_publishes_nothing()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        intents = null;
        Assert.True(await Publish(on: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("stopIntent", out _)));

        intents = new Dictionary<string, RosterStopIntentValue?>();
        Assert.True(await Publish(on: false));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("stopIntent", out _)));

        // A session whose journal rows may or may not be its own (SessionReaperStopIntents) is unknown, never known none.
        intents = new Dictionary<string, RosterStopIntentValue?>(StringComparer.OrdinalIgnoreCase) { [source.Sessions[0].Id] = null };
        Assert.True(await Publish(on: true));
        Assert.All(sent[^1].GetProperty("sessions").EnumerateArray(), r => Assert.False(r.TryGetProperty("stopIntent", out _)));
    }

    // The intents are read from a cache up to 30 s old: stopIntent is stamped with the time the journal was verified, not this publish.
    [Fact]
    public async Task A_cached_intent_is_stamped_with_the_time_its_journal_was_verified()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        Assert.True(await Publish(on: true, stamped: true));
        var stamps = sent[^1].GetProperty("sessions")[0].GetProperty("fieldObservedAt");
        Assert.Equal(("2026-12-14T08:59:40.000Z", "2026-12-14T09:00:00.000Z"),
            (stamps.GetProperty("stopIntent").GetString(), stamps.GetProperty("state").GetString()));
    }

    [Fact]
    public void The_relay_takes_only_none_alone_or_a_closed_state_with_its_operation_and_sequence()
    {
        static bool Valid(object intent) => RosterStopIntent.ValidRow(JsonSerializer.SerializeToElement(new { stopIntent = intent }));
        var id = Guid.NewGuid().ToString("D");
        Assert.True(Valid(new { state = "none" }));
        Assert.True(Valid(new { state = "ended", id, revision = 3 }));
        Assert.True(RosterStopIntent.ValidRow(JsonSerializer.SerializeToElement(new { id = "x" })));
        Assert.False(Valid(new { state = "none", id, revision = 3 }));
        Assert.False(Valid(new { state = "stopped", id, revision = 3 }));
        Assert.False(Valid(new { state = "ended", id = id.ToUpperInvariant(), revision = 3 }));
        Assert.False(Valid(new { state = "ended", id, revision = 0 }));
        Assert.False(Valid(new { state = "ended", id }));
        Assert.False(Valid(new { state = "ended", id, revision = 3, why = "x" }));
        Assert.False(RosterStopIntent.ValidRow(JsonSerializer.SerializeToElement(new { stopIntent = "ended" })));
        Assert.Contains(RosterFieldCatalog.Fields, f => f.Name == "stopIntent" && f.Group.Capability == RosterStopIntent.RelayCapability);
    }
}
