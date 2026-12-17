using System.Text.Json;
using AgentBridge.HomeAssistant;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// FABLE-TURNS-REVIEW step 2: mail a headless keeper holds behind its open turn reaches the row as turnHold {since, held, urgent},
// under rosterTurnHoldV1 only, and fleet list shows it.
public sealed class FleetTurnHoldTests
{
    static readonly DateTimeOffset Since = new(2026, 12, 15, 9, 0, 0, TimeSpan.Zero);
    readonly FakeTimeProvider time = new(Since.AddMinutes(12));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, "machine", out _, out _, out _));
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    FleetPublisher Publisher(Dictionary<string, (DateTimeOffset, int, int)> holds, List<string>? log = null) =>
        new(source, "machine", time: time, log: log is null ? null : log.Add, turnHold: id => holds.TryGetValue(id, out var h) ? h : null);

    [Fact]
    public async Task Held_mail_reaches_the_row_and_none_or_no_report_carries_nothing()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1), FleetPublisherTests.NewSession(2), FleetPublisherTests.NewSession(3)];
        var holds = new Dictionary<string, (DateTimeOffset, int, int)> { [source.Sessions[0].Id] = (Since, 3, 1), [source.Sessions[1].Id] = (Since, 0, 0) };
        var logged = new List<string>();
        Assert.True(await Publisher(holds, logged).PublishAsync(Put, force: true, relaySupportsTurnHold: true));
        var rows = sent[^1].GetProperty("sessions").EnumerateArray().ToDictionary(r => r.GetProperty("node").GetString()!);
        JsonElement Row(int i) => rows[HaContract.NodeId(source.Sessions[i].Id)];
        Assert.Equal((Since, 3, 1), RosterTurnHold.Read(Row(0)));
        Assert.All(new[] { 1, 2 }, i => Assert.False(Row(i).TryGetProperty(RosterTurnHold.Member, out _)));
        Assert.DoesNotContain(logged, l => l.Contains("turnHold", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Nothing_goes_to_a_relay_without_the_capability_and_it_is_never_stamped()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var holds = new Dictionary<string, (DateTimeOffset, int, int)> { [source.Sessions[0].Id] = (Since, 2, 0) };
        Assert.True(await Publisher(holds).PublishAsync(Put, force: true));
        Assert.False(Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray()).TryGetProperty(RosterTurnHold.Member, out _));

        Assert.True(await Publisher(holds).PublishAsync(Put, force: true, relaySupportsTurnHold: true,
            relaySupportsFieldObservedAt: true, relaySupportsFieldObservedAtV2: true));
        var row = Assert.Single(sent[^1].GetProperty("sessions").EnumerateArray());
        Assert.Equal(2, row.GetProperty(RosterTurnHold.Member).GetProperty("held").GetInt32());
        Assert.False(row.GetProperty("fieldObservedAt").TryGetProperty(RosterTurnHold.Member, out _));
    }

    // A machine that stopped reporting keeps its rows for a while; its held count says nothing about now, so the list drops it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Fleet_list_carries_the_held_count_only_from_a_live_machine(bool online)
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var holds = new Dictionary<string, (DateTimeOffset, int, int)> { [source.Sessions[0].Id] = (Since, 2, 0) };
        Assert.True(await Publisher(holds).PublishAsync(Put, force: true, relaySupportsTurnHold: true));
        var cache = new RelayRegistryCache();
        Assert.True(cache.CompleteBaseline(cache.BeginBaseline(), [
            JsonSerializer.SerializeToElement(new { t = "registry", generation = "aaaaaaaaaaaaaaaa", revision = 0, part = 1, of = 1, machine = "machine", online = true, record = sent[^1] }),
            JsonSerializer.SerializeToElement(new { t = "registry", generation = "aaaaaaaaaaaaaaaa", revision = 0, known = new object[0] })]));
        var reader = new RelayFleetRoster(time: time);
        reader.Read(cache.Snapshot!.Frames);
        if (!online)
            cache.ApplyChanged(JsonSerializer.SerializeToElement(new { t = "registry-changed", generation = "aaaaaaaaaaaaaaaa", revision = 1, machine = "machine", online = false, record = (object?)null }));
        var list = JsonSerializer.SerializeToElement(Assert.Single(FleetList.Pack("t", reader.Read(cache.Snapshot!.Frames), true, time.GetUtcNow())), ProtocolJson.Options);
        var row = Assert.Single(list.GetProperty("sessions").EnumerateArray());
        Assert.Equal(online, row.TryGetProperty(RosterTurnHold.Member, out _));
    }

    [Fact]
    public void The_relay_takes_only_the_closed_shape()
    {
        static bool Valid(string hold) => RosterTurnHold.ValidRow(JsonDocument.Parse("{\"state\":\"working\"" + hold + "}").RootElement);
        const string At = "\"since\":\"2026-12-15T09:00:00Z\"";
        Assert.True(Valid(""));
        Assert.True(Valid(",\"turnHold\":{" + At + ",\"held\":2,\"urgent\":0}"));
        Assert.True(Valid(",\"turnHold\":{" + At + ",\"held\":2,\"urgent\":2}"));
        Assert.False(Valid(",\"turnHold\":{" + At + ",\"held\":0,\"urgent\":0}"));
        Assert.False(Valid(",\"turnHold\":{" + At + ",\"held\":2,\"urgent\":3}"));
        Assert.False(Valid(",\"turnHold\":{" + At + ",\"held\":2,\"urgent\":-1}"));
        Assert.False(Valid(",\"turnHold\":{" + At + ",\"held\":1.5,\"urgent\":0}"));
        Assert.False(Valid(",\"turnHold\":{\"held\":2,\"urgent\":0}"));
        Assert.False(Valid(",\"turnHold\":{" + At + ",\"held\":2,\"urgent\":0,\"from\":\"x\"}"));
        Assert.False(Valid(",\"turnHold\":2"));
    }

    [Fact]
    public void Fleet_list_shows_the_held_count_and_the_turn_start()
    {
        static string Line(string hold, int minutes = 9)
        {
            var output = new StringWriter();
            FleetListCommands.WriteSession(JsonDocument.Parse("{\"node\":\"n\",\"machine\":\"m\",\"state\":\"working\"" + hold + "}").RootElement, output, DateTimeOffset.Parse("2026-12-15T09:00:00Z").AddMinutes(minutes));
            return output.ToString().TrimEnd();
        }
        var local = Since.ToLocalTime().ToString("HH:mm");
        Assert.EndsWith("\tworking\theld: 3 behind a turn since " + local + " (1 urgent)", Line(",\"turnHold\":{\"since\":\"2026-12-15T09:00:00Z\",\"held\":3,\"urgent\":1}"));
        Assert.EndsWith("\tworking\theld: 2 behind a turn since " + local, Line(",\"turnHold\":{\"since\":\"2026-12-15T09:00:00Z\",\"held\":2,\"urgent\":0}"));
        Assert.EndsWith("\tworking", Line(""));
        // The loop report: a turn open ten minutes with mail held behind it may be looping.
        Assert.EndsWith("\tworking\theld: 2 behind a turn since " + local + ", may be looping", Line(",\"turnHold\":{\"since\":\"2026-12-15T09:00:00Z\",\"held\":2,\"urgent\":0}", 10));
    }
}
