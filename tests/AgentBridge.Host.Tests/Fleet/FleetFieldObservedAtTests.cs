using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetFieldObservedAtTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    JsonElement Row => sent[^1].GetProperty("sessions")[0];

    // Owner P0 (Dec 13 19:05): with no fleet name, a session is published under the title a person gave it, following a rename;
    // a fleet name wins, and a title that is not a valid name is never published.
    [Fact]
    public async Task A_session_without_a_fleet_name_is_published_under_the_title_a_person_gave_it()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1) with { Title = "SG Builder Opus LANE-CI", NamedTitle = "SG Builder Opus LANE-CI" }];
        string? fleetName = null;
        var publisher = new FleetPublisher(source, "machine", _ => fleetName, time);
        Assert.True(await publisher.PublishAsync(Put));
        Assert.Equal("SG Builder Opus LANE-CI", Row.GetProperty("name").GetString());

        source.Sessions[0] = source.Sessions[0] with { NamedTitle = "SG Builder Opus LANE-ROSTER" };
        Assert.True(await publisher.PublishAsync(Put));
        Assert.Equal("SG Builder Opus LANE-ROSTER", Row.GetProperty("name").GetString());
        fleetName = "SG Builder 7";
        Assert.True(await publisher.PublishAsync(Put));
        Assert.Equal("SG Builder 7", Row.GetProperty("name").GetString());

        fleetName = null;
        foreach (var title in new[] { "Fix: the flaky test", "bad/name", new string('n', 65) })
        {
            source.Sessions[0] = source.Sessions[0] with { NamedTitle = title };
            await publisher.PublishAsync(Put); // nothing new to send after the first: the row stays nameless
            Assert.False(Row.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String, title);
        }
        source.Sessions[0] = source.Sessions[0] with { Title = "Made from the prompt", NamedTitle = null };
        await publisher.PublishAsync(Put);
        Assert.False(Row.TryGetProperty("name", out var none) && none.ValueKind == JsonValueKind.String);
    }

    [Fact]
    public async Task Each_field_keeps_its_own_observation_across_heartbeat_and_unrelated_changes()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var name = "Builder";
        var role = "builder";
        var publisher = new FleetPublisher(source, "machine", _ => name, time, displayRole: (_, _) => role);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsDisplayRole: true, relaySupportsFieldObservedAt: true));
        var first = Row.GetProperty("fieldObservedAt").Clone();
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsDisplayRole: true, relaySupportsFieldObservedAt: true));
        Assert.Equal(first.GetRawText(), Row.GetProperty("fieldObservedAt").GetRawText());
        time.Advance(TimeSpan.FromMilliseconds(75));
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working, StatusSince = time.GetUtcNow() };
        Assert.True(await publisher.PublishAsync(Put, relaySupportsDisplayRole: true, relaySupportsFieldObservedAt: true));
        var state = Row.GetProperty("fieldObservedAt").Clone();
        Assert.Equal(time.GetUtcNow(), state.GetProperty("state").GetDateTimeOffset());
        Assert.Equal(first.GetProperty("name").GetString(), state.GetProperty("name").GetString());
        Assert.Equal(first.GetProperty("displayRole").GetString(), state.GetProperty("displayRole").GetString());
        time.Advance(TimeSpan.FromMilliseconds(75));
        name = "Lead";
        role = "lead";
        Assert.True(await publisher.PublishAsync(Put, relaySupportsDisplayRole: true, relaySupportsFieldObservedAt: true));
        Assert.Equal(state.GetProperty("state").GetString(), Row.GetProperty("fieldObservedAt").GetProperty("state").GetString());
        Assert.Equal(time.GetUtcNow(), Row.GetProperty("fieldObservedAt").GetProperty("name").GetDateTimeOffset());
        Assert.Equal(time.GetUtcNow(), Row.GetProperty("fieldObservedAt").GetProperty("displayRole").GetDateTimeOffset());
    }

    [Fact]
    public async Task Legacy_connections_and_missing_fields_have_no_observation_and_resume_resets_it()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        source.Binding = _ => new SessionProcess(10, time.GetUtcNow());
        var publication = new FleetPublication(source, "machine", share: true, time: time);
        Assert.True(await publication.PollAsync(Put));
        Assert.False(Row.TryGetProperty("fieldObservedAt", out _));
        Assert.Null(Assert.Single(RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record = sent[^1] })])).Sessions[0].FieldObservedAt);
        Assert.True(await publication.PollAsync(Put, force: true, relaySupportsFieldObservedAt: true));
        Assert.Equal(["state"], Row.GetProperty("fieldObservedAt").EnumerateObject().Select(p => p.Name));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await publication.PollAsync(Put, force: true, relaySupportsFieldObservedAt: true));
        Assert.Equal(time.GetUtcNow(), Row.GetProperty("fieldObservedAt").GetProperty("state").GetDateTimeOffset());
    }

    // #6397 Decision 1: rosterFieldObservedAtV2 stamps every member this publish re-read with the publish time, on what is sent only.
    [Fact]
    public async Task Widened_observations_restamp_every_sent_member_each_publish_without_an_extra_republish()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var publisher = new FleetPublisher(source, "machine", _ => "Builder", time);
        Task<bool> Publish() => publisher.PublishAsync(Put, relaySupportsEvidence: true, relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true);
        void AllStamped()
        {
            var stamps = Row.GetProperty("fieldObservedAt");
            Assert.Equal(Row.EnumerateObject().Select(p => p.Name).Where(n => n is not ("id" or "node" or "fieldObservedAt")).Order(),
                stamps.EnumerateObject().Select(p => p.Name).Order());
            Assert.All(stamps.EnumerateObject(), p => Assert.Equal(time.GetUtcNow(), p.Value.GetDateTimeOffset()));
        }
        Assert.True(await Publish());
        AllStamped();
        Assert.True(Row.GetProperty("fieldObservedAt").TryGetProperty("attention", out _));
        var since = Row.GetProperty("since").GetString();
        time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(await Publish());
        time.Advance(TimeSpan.FromSeconds(15));
        Assert.True(await Publish());
        AllStamped();
        Assert.Equal(since, Row.GetProperty("since").GetString());
        var parsed = Assert.Single(RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record = sent[^1] })])).Sessions[0];
        Assert.Equal(time.GetUtcNow(), parsed.FieldObservedAt!.State);
        Assert.Equal(time.GetUtcNow(), parsed.FieldObservedAt.Others!["since"]);
    }

    // Eng flip (#6397): a relay without rosterFieldObservedAtV2 keeps the V1 change-based stamps, and a V1-shaped row (from an
    // older host) still parses in this reader, alongside a widened one.
    [Fact]
    public async Task Without_V2_the_V1_stamps_stay_and_a_V1_row_still_parses()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var publisher = new FleetPublisher(source, "machine", _ => "Builder", time);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsFieldObservedAt: true));
        Assert.Equal(["name", "state"], Row.GetProperty("fieldObservedAt").EnumerateObject().Select(p => p.Name).Order());
        var v1 = sent[^1];
        time.Advance(TimeSpan.FromSeconds(20));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var machines = RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record = v1 }),
            JsonSerializer.SerializeToElement(new { machine = "other", online = true, record = JsonSerializer.Deserialize<JsonElement>(sent[^1].GetRawText().Replace("\"machine\":\"machine\"", "\"machine\":\"other\"")) })]);
        Assert.All(machines, m => Assert.NotNull(Assert.Single(m.Sessions).FieldObservedAt));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{\"state\":null}")]
    [InlineData("{\"state\":\"2026-12-05T20:00:00+00:00\"}")]
    [InlineData("{\"state\":\"2026-02-30T20:00:00.000Z\"}")]
    [InlineData("{\"state\":\"2026-12-05T20:00:00.000Z\",\"state\":\"2026-12-05T20:00:01.000Z\"}")]
    [InlineData("{\"state\":\"2026-12-05T20:00:00.000Z\",\"prompt\":\"private\"}")]
    [InlineData("{\"state\":\"2026-12-05T20:00:00.000Z\",\"name\":\"2026-12-05T20:00:00.000Z\"}")]
    [InlineData("null,\"fieldObservedAt\":{\"state\":\"2026-12-05T20:00:00.000Z\"}")]
    [InlineData("{\"state\":\"2026-12-05T20:00:00.000Z\"},\"fieldObser\\u0076edAt\":{\"state\":\"2026-12-05T20:00:00.000Z\"}")]
    public async Task Malformed_or_unbound_observations_refuse_the_whole_record(string observation)
    {
        await new FleetPublisher(source, "machine", time: time).PublishAsync(Put);
        var raw = sent[^1].GetRawText().Replace("\"state\":", $"\"fieldObservedAt\":{observation},\"state\":", StringComparison.Ordinal);
        var record = JsonSerializer.Deserialize<JsonElement>(raw);
        Assert.Equal("bad-record", RosterFields.Check(record, "machine", out _, out _, out _));
        Assert.Throws<InvalidDataException>(() => RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record })]));
    }

    [Fact]
    public async Task Clearing_a_name_drops_its_stamp_and_a_failed_put_does_not_refresh_the_other_fields()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        string? name = "Builder";
        var publisher = new FleetPublisher(source, "machine", _ => name, time);
        await publisher.PublishAsync(Put, relaySupportsFieldObservedAt: true);
        var state = Row.GetProperty("fieldObservedAt").GetProperty("state").GetString();
        time.Advance(TimeSpan.FromSeconds(1));
        name = null;
        await publisher.PublishAsync(Put, relaySupportsFieldObservedAt: true);
        Assert.False(Row.GetProperty("fieldObservedAt").TryGetProperty("name", out _));
        time.Advance(TimeSpan.FromSeconds(1));
        name = "Builder";
        var observed = time.GetUtcNow();
        await Assert.ThrowsAsync<IOException>(() => publisher.PublishAsync((_, _) => throw new IOException("failed"), relaySupportsFieldObservedAt: true));
        time.Advance(TimeSpan.FromSeconds(2));
        await publisher.PublishAsync(Put, relaySupportsFieldObservedAt: true);
        Assert.Equal(observed, Row.GetProperty("fieldObservedAt").GetProperty("name").GetDateTimeOffset());
        Assert.Equal(state, Row.GetProperty("fieldObservedAt").GetProperty("state").GetString());
        var parsed = Assert.Single(RelayFleetRoster.Parse([JsonSerializer.SerializeToElement(new { machine = "machine", online = true, record = sent[^1] })])).Sessions[0];
        Assert.Equal(observed, parsed.FieldObservedAt!.Name);
    }
}
