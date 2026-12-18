using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Roster performance and reliability (owner, Dec 15): every read and call counted with its outcome, so a miss is a rate.
public sealed class RosterStatsTests
{
    static readonly DateTimeOffset Now = new(2026, 12, 15, 22, 0, 0, TimeSpan.Zero);
    static JsonElement Frame(string machine = "0123456789abcdef0123456789abcdef", DateTimeOffset? at = null) => JsonSerializer.SerializeToElement(new
    {
        machine, online = true,
        record = new { epoch = "0123456789abcdef", seq = 1, at = at ?? Now, sessions = new[] { new { node = "agent_bridge_aaaaaaaaaaaaaaaa", name = "private name", state = "idle", since = Now } } },
    });

    [Fact]
    public async Task Every_read_and_call_is_counted_with_its_outcome_and_the_line_names_no_machine_or_session()
    {
        var clock = new FakeTimeProvider(Now);
        var connection = new LocalFleetRegistryTests.Connection
        {
            RegistrySnapshot = new("0123456789abcdef", 1, [Frame(at: Now.AddSeconds(-30))]),
            Snapshot = new([new("0123456789abcdef0123456789abcdef", "private machine", "host", Now)], []),
        };
        var reader = new RelayFleetRoster(time: clock, log: _ => { });
        // A read before the host has a relay connection is a miss, by its cause.
        await Assert.ThrowsAsync<InvalidOperationException>(() => reader.ReadScopedAsync(default));
        reader.AttachRegistry(connection);
        await reader.ReadScopedAsync(default);
        await reader.ReadScopedAsync(default);

        var stats = new RosterStats(clock);
        stats.FleetList(ok: true, TimeSpan.FromMilliseconds(40));
        stats.FleetList(ok: false, TimeSpan.FromMilliseconds(400));
        stats.FleetFind("found", TimeSpan.FromMilliseconds(10));
        stats.FleetFind("found", TimeSpan.FromMilliseconds(30));
        stats.FleetFind("notFound", TimeSpan.FromMilliseconds(20));
        stats.RosterRefused("roster-publicationPending");
        stats.Published(TimeSpan.FromMilliseconds(120));
        var view = stats.Read(reader.ReadMetrics, reader.PublishedMachines);

        Assert.Equal((3L, 2L), (view.Reads.Total, view.Reads.Ok));
        Assert.Equal(1, view.Reads.Misses["disconnected"]);
        Assert.NotNull(view.Reads.P50Ms);
        Assert.Equal((2L, 1L, 1L, 400L), (view.FleetList.Total, view.FleetList.Ok, view.FleetList.Slow, view.FleetList.P95Ms!.Value));
        Assert.Equal((3L, 2L, 1L, 20L), (view.FleetFind.Total, view.FleetFind.Outcomes["found"], view.FleetFind.Outcomes["notFound"], view.FleetFind.P50Ms!.Value));
        Assert.Equal(1, view.Refusals["roster-publicationPending"]);
        Assert.Equal((1L, 120L), (view.Publication.Published, view.Publication.DelayP50Ms!.Value));
        Assert.Equal((1, 1, 1, 30L, 30L), (view.Records!.Machines, view.Records.Online, view.Records.WithRecord, view.Records.StaleP50S!.Value, view.Records.StaleMaxS!.Value));

        var line = RosterStats.Line(view);
        Assert.StartsWith("roster stats: reads=3 read_ok=2 read_miss=1 miss_disconnected=1 ", line);
        Assert.Contains(" list=2 list_ok=1 list_slow=1 ", line);
        Assert.Contains(" find=3 find_found=2 find_notFound=1 ", line);
        Assert.Contains(" refused=1 refused_roster-publicationPending=1 published=1 publish_p50_ms=120 ", line);
        Assert.EndsWith(" machines=1 online=1 records=1 stale_p50_s=30 stale_max_s=30", line);
        var json = JsonSerializer.Serialize(view, ProtocolJson.Options);
        foreach (var leak in new[] { "0123456789abcdef0123456789abcdef", "private", "agent_bridge_" }) { Assert.DoesNotContain(leak, line + json); }
        Assert.Equal(line, RosterStats.Line(JsonSerializer.Deserialize<RosterStats.View>(json, ProtocolJson.Options)!));
        // The end-to-end figures: sums of the keyed counts, so no cause or outcome key travels either.
        var figures = RosterStats.Diagnostics(view);
        Assert.Equal((3L, 1L, 2L, 1L, 1L, 3L, 1L, 1L, 1, 1, 30L), (figures.Reads, figures.ReadMisses, figures.ListCalls, figures.ListFailed, figures.ListSlow,
            figures.FindCalls, figures.Refused, figures.Published, figures.Machines!.Value, figures.Online!.Value, figures.StaleMaxS!.Value));
        var wire = JsonSerializer.Serialize(figures, ProtocolJson.Options);
        foreach (var leak in new[] { "0123456789abcdef0123456789abcdef", "private", "agent_bridge_", "disconnected", "notFound", "roster-" }) { Assert.DoesNotContain(leak, wire); }    }

    // The roster carries only the band word (owner, Dec 15): ok until a limit is crossed, and a miss rate only after MinReads reads.
    [Theory]
    [InlineData(0, 0, null, null, "ok")]
    [InlineData(3, 0, null, null, "ok")]
    [InlineData(100, 96, 40L, 10L, "ok")]
    [InlineData(100, 94, 40L, 10L, "degraded")]
    [InlineData(100, 100, 250L, 10L, "degraded")]
    [InlineData(100, 100, 40L, 60L, "degraded")]
    [InlineData(100, 75, 40L, 10L, "poor")]
    [InlineData(100, 100, 2000L, 10L, "poor")]
    [InlineData(100, 100, 40L, 300L, "poor")]
    public void The_band_word_follows_the_miss_rate_latency_and_staleness(long reads, long ok, long? listP95, long? staleMax, string band)
    {
        var view = new RosterStats.View(Now, Now, new(reads, ok, new Dictionary<string, long>(), null, null), new(1, 1, 0, null, listP95),
            new(0, new Dictionary<string, long>(), null, null), new Dictionary<string, long> { ["roster-publicationPending"] = 9 }, new(0, null, null),
            staleMax is null ? null : new(1, 1, 1, staleMax, staleMax));
        Assert.Equal(band, RosterStats.Band(view));
    }

    // A listing during a reconnect is served from retained history: that is a read too, counted once.
    [Fact]
    public async Task A_read_from_retained_history_counts_once()
    {
        var connection = new LocalFleetRegistryTests.Connection
        {
            RegistrySnapshot = new("0123456789abcdef", 1, [Frame()]),
            Snapshot = new([new("0123456789abcdef0123456789abcdef", "machine", "host", Now)], []),
        };
        var reader = new RelayFleetRoster(time: new FakeTimeProvider(Now), log: _ => { });
        reader.AttachRegistry(connection);
        await reader.ReadAsync(default);
        connection.RegistrySnapshot = null;
        connection.Registry();
        var retained = await reader.ReadDisplayAsync(default);
        Assert.Single(retained.Machines);
        Assert.Equal((2L, 0L), (reader.ReadMetrics.Detail.Reads, reader.ReadMetrics.Detail.Misses));
    }
}