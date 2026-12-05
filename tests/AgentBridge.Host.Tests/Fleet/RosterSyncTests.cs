using System.Text.Json;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using AgentBridge.Transport;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Cross-host roster sync (#2643) over fake registry frames; every machine is a roster fixture.
public sealed class RosterSyncTests
{
    static readonly DateTimeOffset Start = new(2026, 11, 19, 12, 0, 0, TimeSpan.Zero);
    static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);
    readonly FakeTimeProvider time = new(Start);
    readonly World world = new();
    readonly RosterVerifier signed;
    readonly RelayFleetRoster reader;

    public RosterSyncTests()
    {
        world.Genesis("P");
        world.Add("H", "P", "H", "G", kind: "host");
        world.Add("J", "P", "J", "H", kind: "host");
        signed = new RosterVerifier(world.AccountId, world.GenerationId, () => world.Now);
        Assert.All(world.Feed(signed, "G", "H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        reader = new RelayFleetRoster(() => signed, time);
    }

    JsonElement Frame(string device, bool online = true, long seq = 1, string epoch = "00000000000000e1", int? at = null, string[]? ids = null) =>
        JsonSerializer.SerializeToElement(new
        {
            machine = world.Id(device), online,
            record = online ? new
            {
                epoch, seq, at = Start.AddSeconds(at ?? seq),
                sessions = (ids ?? []).Select(id => new { id, node = "agent_bridge_" + id, state = "idle", since = Start }).ToArray(),
            } : null,
        });

    JsonElement Known(string device) => JsonSerializer.SerializeToElement(new { known = new[] { new { machine = world.Id(device), online = false } } });

    static string[] Ids(FleetMachine machine) => [.. machine.Sessions.Select(s => s.Id!)];

    [Fact]
    public void Rows_from_a_peer_not_in_the_signed_roster_are_ignored()
    {
        var frames = new[] { Frame("H", ids: ["a"]), Frame("J", ids: ["b"]), Frame("X", ids: ["c"]), Known("P"), Body("""{"machine":"x","online":true,"record":{"sessions":[{"bad":1}]}}""") };
        var host = Assert.Single(reader.Read(frames));
        Assert.Equal(world.Id("H"), host.Id);
        Assert.Equal(["a"], Ids(host));
        Assert.False(host.Verified);
        // Until this host holds a verified signed roster, rows pass unverified, as before.
        Assert.Equal(3, new RelayFleetRoster(() => null).Read(frames[..3]).Count);
    }

    [Fact]
    public void Silent_host_rows_are_marked_stale_then_dropped_never_silently_removed()
    {
        Assert.True(Assert.Single(reader.Read([Frame("H", ids: ["a"])])).Online);
        time.Advance(TimeSpan.FromMinutes(2));
        var silent = Assert.Single(reader.Read([Frame("H", online: false)]));
        Assert.False(silent.Online);
        Assert.Equal(["a"], Ids(silent));
        Assert.Equal(["a"], Ids(Assert.Single(reader.Read([Known("H")]))));
        var row = JsonSerializer.SerializeToElement(new FleetListSession(silent.Id, "n", "idle", Start, 0, silent.Online, null), Web);
        Assert.True(row.GetProperty("stale").GetBoolean());
        Assert.False(JsonSerializer.SerializeToElement(new FleetListSession(silent.Id, "n", "idle", Start, 0, true, null), Web).TryGetProperty("stale", out _));
        time.Advance(TimeSpan.FromHours(24));
        Assert.Empty(Assert.Single(reader.Read([Frame("H", online: false)])).Sessions);
    }

    [Fact]
    public void Joining_host_appears_and_leaving_host_drops_without_config_change()
    {
        Assert.DoesNotContain(reader.Read([Frame("H", ids: ["a"]), Frame("J", ids: ["b"])]), m => m.Id == world.Id("J"));
        Assert.Equal(Verdict.Accepted, Assert.Single(world.Feed(signed, "J")).Verdict);
        var joined = Assert.Single(reader.Read([Frame("H", ids: ["a"]), Frame("J", ids: ["b"])]), m => m.Id == world.Id("J"));
        Assert.True(joined.Online);
        Assert.Equal(["b"], Ids(joined));
        world.Remove("-J", "P", "J", "J");
        Assert.Equal(Verdict.Accepted, Assert.Single(world.Feed(signed, "-J")).Verdict);
        Assert.DoesNotContain(reader.Read([Frame("H", ids: ["a"]), Known("J")]), m => m.Id == world.Id("J"));
        // A machine the relay no longer lists at all leaves at once, cache included.
        Assert.Empty(reader.Read([]));
        Assert.Empty(Assert.Single(reader.Read([Known("H")])).Sessions);
        // A new connection (perhaps another account) starts with nothing cached.
        Assert.Equal(["a"], Ids(Assert.Single(reader.Read([Frame("H", ids: ["a"])]))));
        reader.Attach(null);
        Assert.Empty(Assert.Single(reader.Read([Known("H")])).Sessions);
    }

    [Fact]
    public void Events_apply_in_order_and_a_gap_triggers_a_fresh_snapshot()
    {
        Assert.Equal(["a"], Ids(Assert.Single(reader.Read([Frame("H", seq: 5, ids: ["a"])]))));
        var replay = Assert.Single(reader.Read([Frame("H", seq: 3, ids: ["old"])]));
        Assert.False(replay.Online);
        Assert.Equal(["a"], Ids(replay));
        Assert.True(Assert.Single(reader.Read([Frame("H", seq: 5, ids: ["a"])])).Online);
        var gap = Assert.Single(reader.Read([Frame("H", seq: 9, ids: ["b", "c"])]));
        Assert.True(gap.Online);
        Assert.Equal(["b", "c"], Ids(gap));
        Assert.False(Assert.Single(reader.Read([Frame("H", seq: 1, epoch: "00000000000000e2", at: 4, ids: ["d"])])).Online);
        var restarted = Assert.Single(reader.Read([Frame("H", seq: 1, epoch: "00000000000000e2", at: 10, ids: ["d"])]));
        Assert.True(restarted.Online);
        Assert.Equal(["d"], Ids(restarted));
    }

    [Fact]
    public async Task Peer_rows_from_a_host_in_the_signed_device_roster_appear_with_all_A1_fields()
    {
        var source = new FleetPublisherTests.Source();
        source.Binding = id => id == source.Sessions[0].Id ? new(100, Start.AddMinutes(-5).AddMilliseconds(123)) : null;
        source.Sessions[0] = source.Sessions[0] with
        {
            Owner = new() { State = SessionEvidenceState.Known, Principal = "agent:fixture/one" },
            Pr = new() { State = SessionEvidenceState.Known, Number = 42 },
            Finished = new() { State = SessionEvidenceState.Known, Value = true },
        };
        source.Sessions[1] = source.Sessions[1] with { Owner = new(), Pr = new() { State = SessionEvidenceState.None }, Finished = new(), StartedAt = Start.AddDays(-1) };
        // Malformed own evidence is left out rather than costing the whole record.
        source.Sessions[2] = source.Sessions[2] with { Owner = new() { State = SessionEvidenceState.Known }, Pr = new() { State = SessionEvidenceState.Known, Number = 0 } };
        var registry = new SessionRegistry(time);
        Assert.True(await new FleetPublisher(source, world.Id("H"), time: time).PublishAsync((record, _) =>
        {
            Assert.Null(registry.Put("account", world.Id("H"), record));
            return Task.CompletedTask;
        }));
        var record = JsonDocument.Parse(Assert.Single(registry.Read("account")).Json).RootElement.Clone();
        var host = Assert.Single(reader.Read([JsonSerializer.SerializeToElement(new { machine = world.Id("H"), online = true, record }), Frame("X", ids: ["c"])]));
        JsonElement[] Rows(FleetMachine m) => [.. FleetList.Pack("fixture", [m], false, Start)
            .SelectMany(page => page.Sessions).Select(s => JsonSerializer.SerializeToElement(s, Web))];
        // Newest state change first: sessions 3, 2, 1.
        var rows = Rows(host);
        Assert.Equal("agent:fixture/one", rows[2].GetProperty("owner").GetProperty("principal").GetString());
        Assert.Equal(42, rows[2].GetProperty("pr").GetProperty("number").GetInt32());
        Assert.True(rows[2].GetProperty("finished").GetProperty("value").GetBoolean());
        Assert.Equal("2026-11-19T11:55:00Z", rows[2].GetProperty("startedAt").GetString());
        Assert.Equal(world.Id("H"), rows[2].GetProperty("machine").GetString());
        Assert.Equal("agent_bridge_" + source.Sessions[0].Id[..16], rows[2].GetProperty("node").GetString());
        Assert.Equal("none", rows[1].GetProperty("pr").GetProperty("state").GetString());
        Assert.False(rows[1].TryGetProperty("startedAt", out _));
        Assert.False(rows[0].TryGetProperty("startedAt", out _));
        // Unknown travels as absent, as from an older host: never as none or false.
        Assert.False(rows[1].TryGetProperty("owner", out _) || rows[1].TryGetProperty("finished", out _));
        Assert.False(rows[0].TryGetProperty("owner", out _) || rows[0].TryGetProperty("pr", out _));
        time.Advance(TimeSpan.FromMinutes(2));
        var stale = Rows(Assert.Single(reader.Read([Frame("H", online: false)])));
        Assert.True(stale[2].GetProperty("stale").GetBoolean() && stale[2].GetProperty("finished").GetProperty("value").GetBoolean());
        Assert.Equal("2026-11-19T11:55:00Z", stale[2].GetProperty("startedAt").GetString());
    }

    [Fact, Trait("Category", "Network")]
    public async Task Four_hosts_read_peer_A1_fields_over_the_relay_without_HA_and_expire_silent_rows()
    {
        var membership = new World { AccountId = "1" };
        membership.Genesis("P");
        var parent = "G";
        foreach (var label in new[] { "H", "J", "K", "L" })
        {
            membership.Add(label, "P", label, parent, kind: "host");
            parent = label;
        }
        var verifier = new RosterVerifier(membership.AccountId, membership.GenerationId, () => membership.Now);
        Assert.All(membership.Feed(verifier, "G", "H", "J", "K", "L"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var relay = await TestRelay.StartAsync();
        var token = relay.TokenFor(1, "fixture");
        var readers = new List<RelayFleetRoster>();
        var devices = new List<Device>();
        var keys = new List<P256KeyPair>();
        try
        {
            foreach (var label in new[] { "H", "J", "K", "L", "X" })
            {
                var dh = World.Keys(label).Dh;
                var scalar = new byte[32];
                var d = dh.D.ToByteArray(isUnsigned: true, isBigEndian: true);
                d.CopyTo(scalar, scalar.Length - d.Length);
                var key = P256KeyPair.FromParameters(scalar, dh.Public[1..33], dh.Public[33..65]);
                keys.Add(key);
                var device = await relay.ConnectAsync(token, label, "host", key);
                devices.Add(device);
                var source = new FleetPublisherTests.Source { Sessions = [FleetPublisherTests.NewSession(devices.Count)], Binding = _ => new(100, Start) };
                source.Sessions[0] = source.Sessions[0] with
                {
                    Owner = new() { State = SessionEvidenceState.Known, Principal = "agent:fixture/one" },
                    Pr = new() { State = SessionEvidenceState.Known, Number = 42 },
                    Finished = new() { State = SessionEvidenceState.Known, Value = false },
                };
                Assert.True(await new FleetPublisher(source, device.Id, time: clock)
                    .PublishAsync((record, ct) => device.Relay.RegistryPutAsync(record, ct)));
                if (label == "X") { continue; }
                var peerReader = new RelayFleetRoster(() => verifier, clock);
                peerReader.Attach(device.Relay);
                readers.Add(peerReader);
            }
            await Wait.UntilAsync(() => devices.Take(4).All(d => d.Relay.RegistrySnapshot?.Frames.Length == 5), "peer registry snapshots");
            foreach (var peerReader in readers)
            {
                peerReader.Refresh();
                var machines = await peerReader.ReadAsync(default);
                Assert.Equal(4, machines.Count);
                Assert.All(machines, m =>
                {
                    Assert.True(m.Online);
                    var row = JsonSerializer.SerializeToElement(Assert.Single(FleetList.Pack("fixture", [m], false, Start)).Sessions.Single(), Web);
                    Assert.Equal(m.Id, row.GetProperty("machine").GetString());
                    Assert.Equal("2026-11-19T12:00:00Z", row.GetProperty("startedAt").GetString());
                    Assert.Equal("idle", row.GetProperty("state").GetString());
                    Assert.Equal("agent:fixture/one", row.GetProperty("owner").GetProperty("principal").GetString());
                    Assert.Equal(42, row.GetProperty("pr").GetProperty("number").GetInt32());
                    Assert.False(row.GetProperty("finished").GetProperty("value").GetBoolean());
                    Assert.StartsWith("agent_bridge_", row.GetProperty("node").GetString());
                });
                Assert.DoesNotContain(machines, m => m.Id == membership.Id("X"));
            }
            clock.Advance(TimeSpan.FromSeconds(61));
            Assert.All(await readers[0].ReadAsync(default), m => { Assert.False(m.Online); Assert.Single(m.Sessions); });
            clock.Advance(TimeSpan.FromHours(24));
            Assert.All(await readers[0].ReadAsync(default), m => Assert.Empty(m.Sessions));
        }
        finally
        {
            foreach (var peerReader in readers) { peerReader.Attach(null); }
            foreach (var device in devices) { await device.DisposeAsync(); }
            foreach (var key in keys) { key.Dispose(); }
        }
    }

    [Theory]
    [InlineData("null")]
    [InlineData("42")]
    [InlineData("\"2026-11-19T11:55:00+00:00\"")]
    [InlineData("\"2026-11-19T11:55:00.123Z\"")]
    [InlineData("\"2026-02-29T11:55:00Z\"")]
    public void Malformed_peer_process_starts_are_refused_instead_of_becoming_start_evidence(string raw)
    {
        var frame = Frame("H", ids: ["a"]).GetRawText();
        frame = frame.Replace("\"state\":\"idle\"", "\"state\":\"idle\",\"startedAt\":" + raw, StringComparison.Ordinal);
        Assert.Throws<InvalidDataException>(() => reader.Read([Body(frame)]));
    }

    [Fact]
    public void A_record_with_missing_or_malformed_order_never_erases_the_cached_order()
    {
        Assert.Equal(["a"], Ids(Assert.Single(reader.Read([Frame("H", seq: 5, ids: ["a"])]))));
        foreach (var order in new[] { "", "\"epoch\":\"00000000000000e1\",\"seq\":\"x\",\"at\":\"2026-11-19T12:00:09Z\",", "\"epoch\":\"00000000000000e1\",\"seq\":6,\"at\":\"soon\",",
            "\"epoch\":\"\",\"seq\":1,\"at\":\"2026-11-19T12:01:00Z\",", "\"epoch\":\"00000000000000E9\",\"seq\":1,\"at\":\"2026-11-19T12:01:00Z\",", "\"epoch\":\"00000000000000e1\",\"seq\":0,\"at\":\"2026-11-19T12:01:00Z\"," })
        {
            var unordered = Assert.Single(reader.Read([Body("{\"machine\":\"" + world.Id("H") + "\",\"online\":true,\"record\":{" + order + "\"sessions\":[{\"id\":\"evil\",\"node\":\"n\",\"state\":\"idle\",\"since\":\"2026-11-19T12:00:00Z\"}]}}")]));
            Assert.False(unordered.Online);
            Assert.Equal(["a"], Ids(unordered));
        }
        Assert.False(Assert.Single(reader.Read([Frame("H", seq: 3, ids: ["old"])])).Online);
        Assert.Equal(["b"], Ids(Assert.Single(reader.Read([Frame("H", seq: 6, ids: ["b"])]))));
    }

    [Fact]
    public void Cache_age_follows_the_monotonic_clock_not_wall_clock_corrections()
    {
        var clock = new SplitClock(Start);
        var timed = new RelayFleetRoster(() => signed, clock);
        timed.Read([Frame("H", ids: ["a"])]);
        clock.Advance(TimeSpan.FromHours(25));
        clock.Wall -= TimeSpan.FromHours(2);
        Assert.Empty(Assert.Single(timed.Read([Frame("H", online: false)])).Sessions);

        timed.Read([Frame("H", ids: ["a"])]);
        clock.Advance(TimeSpan.FromHours(1));
        clock.Wall += TimeSpan.FromHours(30);
        Assert.Equal(["a"], Ids(Assert.Single(timed.Read([Frame("H", online: false)]))));
    }

    [Fact]
    public void Wall_clock_corrections_between_records_do_not_override_sequence_order_or_cache_age()
    {
        var clock = new SplitClock(Start);
        var timed = new RelayFleetRoster(() => signed, clock);
        Assert.True(Assert.Single(timed.Read([Frame("H", at: 0, ids: ["a"])])).Online);

        clock.Advance(TimeSpan.FromHours(23));
        clock.Wall -= TimeSpan.FromHours(24);
        var backward = Assert.Single(timed.Read([Frame("H", seq: 2, at: -3600, ids: ["b"])]));
        Assert.True(backward.Online);
        Assert.Equal(["b"], Ids(backward));

        clock.Wall += TimeSpan.FromHours(48);
        var forward = Assert.Single(timed.Read([Frame("H", seq: 3, at: 169200, ids: ["c"])]));
        Assert.True(forward.Online);
        Assert.Equal(["c"], Ids(forward));

        clock.Advance(RelayFleetRoster.CacheAge - TimeSpan.FromSeconds(1));
        var cached = Assert.Single(timed.Read([Frame("H", online: false)]));
        Assert.False(cached.Online);
        Assert.Equal(["c"], Ids(cached));
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(Assert.Single(timed.Read([Frame("H", online: false)])).Sessions);
    }

    [Fact]
    public void A_future_at_is_the_new_epoch_baseline_but_sequence_still_orders_the_same_epoch()
    {
        var future = Assert.Single(reader.Read([Frame("H", seq: 5, at: 3600, ids: ["a"])]));
        Assert.True(future.Online);
        Assert.Equal(["a"], Ids(future));

        var replay = Assert.Single(reader.Read([Frame("H", seq: 4, at: 7200, ids: ["old"])]));
        Assert.False(replay.Online);
        Assert.Equal(["a"], Ids(replay));
        foreach (var at in new[] { 0, 3600 })
        {
            var earlier = Assert.Single(reader.Read([Frame("H", epoch: "00000000000000e2", at: at, ids: ["old"])]));
            Assert.False(earlier.Online);
            Assert.Equal(["a"], Ids(earlier));
        }

        var restarted = Assert.Single(reader.Read([Frame("H", epoch: "00000000000000e2", at: 3601, ids: ["b"])]));
        Assert.True(restarted.Online);
        Assert.Equal(["b"], Ids(restarted));
        var sequenced = Assert.Single(reader.Read([Frame("H", epoch: "00000000000000e2", seq: 2, at: 0, ids: ["c"])]));
        Assert.True(sequenced.Online);
        Assert.Equal(["c"], Ids(sequenced));
    }

    static JsonElement Body(string json) => JsonDocument.Parse(json).RootElement.Clone();

    // Wall time and the monotonic timestamp move independently, as when the system clock is corrected.
    sealed class SplitClock(DateTimeOffset wall) : TimeProvider
    {
        long ticks;
        public DateTimeOffset Wall { get; set; } = wall;
        public override DateTimeOffset GetUtcNow() => Wall;
        public override long GetTimestamp() => ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public void Advance(TimeSpan by) { ticks += by.Ticks; Wall += by; }
    }
}
