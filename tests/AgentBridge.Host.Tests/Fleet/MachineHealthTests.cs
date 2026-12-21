using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Core.DevBox;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using AgentBridge.Roster;
using AgentBridge.Transport;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class MachineHealthTests
{
    static readonly DateTimeOffset Start = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    readonly FakeTimeProvider time = new(Start);
    readonly World world = new();
    readonly RosterVerifier roster;
    readonly UpdateService updates;
    readonly Chan app = new();
    JsonElement sent;

    [Fact]
    public void Dev_Box_warnings_use_the_existing_health_envelope()
    {
        using var doc = JsonDocument.Parse("""{"devBoxKeepAwake":{"value":"may-hibernate","observedAt":"2026-12-01T12:00:00Z"}}""");
        var health = Assert.IsType<MachineHealth>(MachineHealth.Read(doc.RootElement));
        Assert.Null(health.Fresh(Start.AddSeconds(61)));
        Assert.Null(health.Fresh(Start.AddSeconds(-61)));
    }

    // Owner, Dec 15: the host's channel and architecture ride the roster's health beside its version, in fixed words only.
    [Theory]
    [InlineData("hostChannel", "release", true)]
    [InlineData("hostChannel", "dev", true)]
    [InlineData("hostChannel", "beta", false)]
    [InlineData("hostArch", "x64", true)]
    [InlineData("hostArch", "arm64", true)]
    [InlineData("hostArch", "x86", true)]
    [InlineData("hostArch", "ppc64", false)]
    public void Host_channel_and_architecture_ride_health_in_fixed_words(string member, string value, bool accepted)
    {
        using var doc = JsonDocument.Parse($$$"""{"{{{member}}}":{"value":"{{{value}}}","observedAt":"2026-12-01T12:00:00Z"}}""");
        var health = MachineHealth.Read(doc.RootElement);
        Assert.Equal(accepted, health is not null);
        if (!accepted) { return; }
        Assert.Equal(value, (member == "hostChannel" ? health!.HostChannel : health!.HostArch)!.Value);
        Assert.NotNull(health.Fresh(Start));
        Assert.Null(health.Fresh(Start.AddSeconds(61)));
    }

    // The Fleet page (owner, Dec 15): view only as a fixed code, and a discovery hold as "held" with since, never its reasons.
    [Theory]
    [InlineData("""{"viewOnly":{"value":"config","observedAt":"2026-12-01T12:00:00Z"}}""", true)]
    [InlineData("""{"viewOnly":{"value":"agent-ha-bridge","observedAt":"2026-12-01T12:00:00Z"}}""", true)]
    [InlineData("""{"viewOnly":{"value":"launch-off","observedAt":"2026-12-01T12:00:00Z"}}""", false)]
    [InlineData("""{"discoveryHeld":{"value":"held","since":"2026-12-01T11:50:00Z","observedAt":"2026-12-01T12:00:00Z"}}""", true)]
    [InlineData("""{"discoveryHeld":{"value":"an unrecognised copilot process (pid 4)","since":"2026-12-01T11:50:00Z","observedAt":"2026-12-01T12:00:00Z"}}""", false)]
    [InlineData("""{"discoveryHeld":{"value":"held","observedAt":"2026-12-01T12:00:00Z"}}""", false)]
    public void View_only_and_a_discovery_hold_ride_health_in_fixed_words(string json, bool accepted)
    {
        using var doc = JsonDocument.Parse(json);
        var health = MachineHealth.Read(doc.RootElement);
        Assert.Equal(accepted, health is not null);
        if (!accepted) { return; }
        Assert.True(health!.ViewOnly is not null || health.DiscoveryHeld is { Value: "held" });
        Assert.NotNull(health.Fresh(Start));
        Assert.Null(health.Fresh(Start.AddSeconds(61)));
    }

    // The roster's own performance rides health as a band word only (owner, Dec 15): never a count, percentile or cause.
    [Theory]
    [InlineData("""{"value":"ok","observedAt":"2026-12-01T12:00:00Z"}""", true)]
    [InlineData("""{"value":"degraded","observedAt":"2026-12-01T12:00:00Z"}""", true)]
    [InlineData("""{"value":"poor","observedAt":"2026-12-01T12:00:00Z"}""", true)]
    [InlineData("""{"value":"good","observedAt":"2026-12-01T12:00:00Z"}""", false)]
    [InlineData("""{"value":3,"observedAt":"2026-12-01T12:00:00Z"}""", false)]
    [InlineData("""{"value":"ok","reads":120,"observedAt":"2026-12-01T12:00:00Z"}""", false)]
    [InlineData("""{"reads":120,"readMiss":3,"refused":1,"observedAt":"2026-12-01T12:00:00Z"}""", false)]
    public void Roster_stats_ride_health_as_a_band_word_only(string stats, bool accepted)
    {
        using var doc = JsonDocument.Parse($$"""{"rosterStats":{{stats}}}""");
        var health = MachineHealth.Read(doc.RootElement);
        Assert.Equal(accepted, health is not null);
        if (!accepted) { return; }
        Assert.NotNull(health!.RosterStats);
        Assert.NotNull(health.Fresh(Start));
        Assert.Null(health.Fresh(Start.AddSeconds(61)));
        var again = MachineHealth.Read(JsonSerializer.SerializeToElement(health, ProtocolJson.Options));
        Assert.Equal(health.RosterStats, again!.RosterStats);
    }

    // The health band (ui.md §6.6.1): a fixed word and the measurement state with its time, never a figure; stale or unavailable is
    // always not-measured, and only an unavailable reading has no measuredAt.
    [Theory]
    [InlineData("""{"load":{"value":"tight","state":"fresh","measuredAt":"2026-12-01T11:59:58Z","observedAt":"2026-12-01T12:00:00Z"}}""", true)]
    [InlineData("""{"load":{"value":"not-measured","state":"stale","measuredAt":"2026-12-01T11:50:00Z","observedAt":"2026-12-01T12:00:00Z"}}""", true)]
    [InlineData("""{"load":{"value":"not-measured","state":"unavailable","observedAt":"2026-12-01T12:00:00Z"}}""", true)]
    [InlineData("""{"load":{"value":"full","state":"stale","measuredAt":"2026-12-01T11:50:00Z","observedAt":"2026-12-01T12:00:00Z"}}""", false)]
    [InlineData("""{"load":{"value":"healthy","state":"fresh","observedAt":"2026-12-01T12:00:00Z"}}""", false)]
    [InlineData("""{"load":{"value":"not-measured","state":"unavailable","measuredAt":"2026-12-01T11:50:00Z","observedAt":"2026-12-01T12:00:00Z"}}""", false)]
    [InlineData("""{"load":{"value":"busy","state":"fresh","measuredAt":"2026-12-01T11:59:58Z","observedAt":"2026-12-01T12:00:00Z"}}""", false)]
    [InlineData("""{"load":{"value":"full","state":"fresh","measuredAt":"2026-12-01T11:59:58Z","observedAt":"2026-12-01T12:00:00Z","cpu":97}}""", false)]
    public void The_health_band_rides_health_as_a_word_and_a_state_never_a_figure(string json, bool accepted)
    {
        using var doc = JsonDocument.Parse(json);
        var health = MachineHealth.Read(doc.RootElement);
        Assert.Equal(accepted, health is not null);
        if (!accepted) { return; }
        Assert.Equal(health!.Load!.State == "unavailable", health.Load.MeasuredAt is null);
        Assert.Equal(health, MachineHealth.Read(JsonSerializer.SerializeToElement(health, ProtocolJson.Options)));
        Assert.NotNull(health.Fresh(Start));
        Assert.Null(health.Fresh(Start.AddSeconds(61)));
    }

    public MachineHealthTests()
    {
        world.Genesis("P");
        world.AddHostV2("H", "P", "H", "G");
        roster = new(world.AccountId, world.GenerationId, () => world.Now) { AcceptHostSign = true };
        Assert.All(world.Feed(roster, "G", "H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        updates = new("0.1.123", time: time);
    }

    (string, DateTimeOffset)? laneStopped;
    KeepAwakeService? keepAwake;

    FleetPublication Publisher(FleetPublisherTests.Source? source = null, bool share = true, Action? signed = null) =>
        new(source ?? new(), world.Id("H"), share, name: _ => new string('n', 64), time: time,
            health: now => updates.RosterHealth(now) with
            {
                LaneDelivery = laneStopped is var (reason, since) ? new(reason, since, now) : null,
                DevBoxKeepAwake = DevBoxCommands.RosterHealth(keepAwake?.State, now),
            },
            sign: record => { signed?.Invoke(); return FleetRecordSigning.Sign(record, World.Keys("H").Sign.Sign); });

    Task Put(JsonElement record, CancellationToken ct)
    {
        Assert.Null(RosterFields.Check(record, world.Id("H"), out _, out _, out _));
        sent = record.Clone();
        return Task.CompletedTask;
    }

    JsonElement Frame(JsonElement? record = null, bool online = true) =>
        JsonSerializer.SerializeToElement(new { machine = world.Id("H"), online, record = record ?? sent });
    MachineHealth? Listed(RelayFleetRoster reader, JsonElement frame) => Machine(reader, frame).Health;
    FleetListMachine Machine(RelayFleetRoster reader, JsonElement frame) =>
        Assert.Single(FleetList.Pack("test", reader.Read([frame]), false, time.GetUtcNow())[0].Machines);

    // #6219: a machine that went offline or stopped reporting keeps its last signed version and update state as lastKnown, each with
    // when it was observed; it is never current health, and an unverified or future record says nothing.
    [Fact]
    public async Task An_offline_or_silent_machine_shows_its_last_known_version_and_update_state()
    {
        updates.Report(app, new UpdateReport(new UpdateState { CheckedAt = Start }));
        await Publisher().PollAsync(Put, relaySupportsHealth: true);
        var at = time.GetUtcNow();
        var version = sent.GetProperty("health").GetProperty("hostVersion").GetProperty("value").GetString()!;
        var reader = new RelayFleetRoster(() => roster, time);
        var live = Machine(reader, Frame());
        Assert.NotNull(live.Health);
        Assert.Null(live.LastKnown);

        var offline = Machine(reader, Frame(online: false));
        Assert.Null(offline.Health);
        Assert.Equal(new FleetLastKnown(new(version, at), new("current", at)), offline.LastKnown);
        var json = JsonSerializer.Serialize(offline, AgentBridge.Protocol.ProtocolJson.Options);
        Assert.Contains("\"lastKnown\":{\"hostVersion\":{\"value\":\"" + version + "\"", json);
        Assert.DoesNotContain("\"health\"", json);

        time.Advance(TimeSpan.FromHours(2));
        var silent = Machine(reader, Frame());
        Assert.Null(silent.Health);
        Assert.Equal(at, silent.LastKnown!.UpdateState!.ObservedAt);

        Assert.Null(Machine(new(time: time), Frame(online: false)).LastKnown);
        var tampered = JsonNode.Parse(sent.GetRawText())!.AsObject();
        tampered["health"]!["hostVersion"]!["value"] = "9.9.9";
        Assert.Null(Machine(new(() => roster, time), Frame(JsonSerializer.SerializeToElement(tampered), online: false)).LastKnown);
        var future = JsonNode.Parse(sent.GetRawText())!.AsObject();
        future["health"]!["hostVersion"]!["observedAt"] = time.GetUtcNow().AddSeconds(61).ToString("O");
        future["health"]!["updateState"]!["observedAt"] = time.GetUtcNow().AddSeconds(61).ToString("O");
        var signed = FleetRecordSigning.Sign(JsonSerializer.SerializeToElement(future), World.Keys("H").Sign.Sign);
        Assert.Null(Machine(new(() => roster, time), Frame(signed, online: false)).LastKnown);
    }

    [Fact]
    public async Task A_403_raises_signed_roster_attention_until_a_real_successful_pass()
    {
        var dc = new DevCenterFake();
        var busy = false;
        await using var service = new KeepAwakeService(new KeepAwakeOptions
        {
            Settings = new() { KeepAwake = true },
            FindIdentity = () => (new(new Uri("https://fake.devcenter.azure.com"), "project", "box", "tenant", "user"), null),
            Token = dc, Http = dc, Time = time,
            Lock = new DelegateKeepAwakeLock(() => busy ? null : new MemoryStream()),
        });
        keepAwake = service;
        Assert.Equal(KeepAwakeResult.Failed, (await service.PassAsync()).Outcome);
        Assert.True(DevBoxCommands.Status(service.State)!.Last!.Alarming);
        var publication = Publisher();
        await publication.PollAsync(Put, relaySupportsHealth: true);
        Assert.False(sent.GetProperty("health").TryGetProperty("devBoxKeepAwake", out _));
        await publication.PollAsync(Put, force: true, relaySupportsHealth: true, relaySupportsDevBoxKeepAwake: true);
        Assert.True(FleetRecordSigning.Verify(sent, World.Keys("H").Sign.Public));
        var reader = new RelayFleetRoster(() => roster, time);
        FleetListMachine Row() => Assert.Single(FleetList.Pack("test", reader.Read([Frame()]), false, time.GetUtcNow())[0].Machines);
        Assert.Equal(new("may-hibernate", Start), Row().Health!.DevBoxKeepAwake);
        Assert.Equal("Dev Box may hibernate", Row().Attention);
        busy = true;
        await service.PassAsync();
        Assert.NotNull(DevBoxCommands.RosterHealth(service.State, Start));
        busy = false;
        dc.Status = 200;
        await service.PassAsync(dryRun: true);
        Assert.NotNull(DevBoxCommands.RosterHealth(service.State, Start));
        service.Enabled = false;
        Assert.Null(DevBoxCommands.RosterHealth(service.State, Start));
        service.Enabled = true;
        Assert.NotNull(DevBoxCommands.RosterHealth(service.State, Start));
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(Row().Health);
        await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsDevBoxKeepAwake: true);
        Assert.Equal("Dev Box may hibernate", Row().Attention);
        Assert.Equal(KeepAwakeResult.NoAction, (await service.PassAsync()).Outcome);
        Assert.True(await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsDevBoxKeepAwake: true));
        Assert.Null(Row().Attention);
        Assert.Null(Row().Health!.DevBoxKeepAwake);
    }

    sealed class DevCenterFake : IDevCenterToken, IDevCenterHttp
    {
        public int Status = 403;
        public Task<string> GetAsync(DevBoxIdentity identity, CancellationToken cancellationToken = default) => Task.FromResult("fake");
        public Task<DevCenterResponse> SendAsync(HttpMethod method, Uri uri, string token, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DevCenterResponse(Status, """{"value":[]}"""));
    }

    [Theory]
    [InlineData(UpdatePhase.Idle, UpdateOutcome.Current, null, "current")]
    [InlineData(UpdatePhase.Checking, UpdateOutcome.Current, null, "current")]
    [InlineData(UpdatePhase.Idle, UpdateOutcome.Current, "0.2.0", "pending")]
    [InlineData(UpdatePhase.Downloading, UpdateOutcome.Failed, "0.2.0", "pending")]
    [InlineData(UpdatePhase.Idle, UpdateOutcome.Failed, "0.2.0", "failed")]
    public async Task Host_observations_are_signed_relay_accepted_and_projected_per_machine(
        UpdatePhase phase, UpdateOutcome outcome, string? available, string expected)
    {
        updates.Report(app, new UpdateReport(new UpdateState
        {
            Current = "0.1.123", Phase = phase, Available = available,
            Last = new() { Outcome = outcome, At = Start, Reason = "private diagnostic text" },
        }));
        await Publisher().PollAsync(Put, relaySupportsHealth: true);
        Assert.True(FleetRecordSigning.Verify(sent, World.Keys("H").Sign.Public));
        var health = Assert.IsType<MachineHealth>(Listed(new(() => roster, time), Frame()));
        Assert.Equal(new("0.1.123", Start), health.HostVersion);
        Assert.Equal(new(expected, Start), health.UpdateState);
        Assert.DoesNotContain("private", sent.GetRawText());
        time.Advance(TimeSpan.FromMinutes(5));
        await Publisher().PollAsync(Put, relaySupportsHealth: true);
        Assert.Equal(new(expected, time.GetUtcNow()), Listed(new(() => roster, time), Frame())!.UpdateState);
        app.Close();
        await Publisher().PollAsync(Put, relaySupportsHealth: true);
        Assert.Null(Listed(new(() => roster, time), Frame())!.UpdateState);
    }

    [Fact]
    public async Task Older_relays_sharing_off_and_unknown_update_state_do_not_publish_invented_health()
    {
        var publication = Publisher();
        await publication.PollAsync(Put);
        Assert.False(sent.TryGetProperty("health", out _));
        await publication.PollAsync(Put, force: true, relaySupportsHealth: true);
        Assert.False(sent.GetProperty("health").TryGetProperty("updateState", out _));
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.False(await publication.PollAsync(Put, relaySupportsHealth: true));
        time.Advance(TimeSpan.FromSeconds(19));
        Assert.True(await publication.PollAsync(Put, relaySupportsHealth: true));
        Assert.Equal(time.GetUtcNow(), sent.GetProperty("health").GetProperty("hostVersion").GetProperty("observedAt").GetDateTimeOffset());
        await Publisher(share: false).PollAsync(Put, relaySupportsHealth: true);
        Assert.False(sent.TryGetProperty("health", out _));
    }

    [Fact]
    public async Task Unsigned_tampered_cross_machine_unpinned_and_offline_health_is_ignored()
    {
        await Publisher().PollAsync(Put, relaySupportsHealth: true);
        Assert.Null(Listed(new(time: time), Frame()));
        Assert.Null(Listed(new(() => roster, time), Frame(online: false)));
        foreach (var mutation in new[] { "unsigned", "tampered", "cross-machine" })
        {
            var changed = JsonNode.Parse(sent.GetRawText())!.AsObject();
            if (mutation == "unsigned") { changed.Remove("sig"); }
            if (mutation == "tampered") { changed["health"]!["hostVersion"]!["value"] = "9.9.9"; }
            if (mutation == "cross-machine")
            {
                changed["machine"] = new string('a', 32);
                changed = JsonNode.Parse(FleetRecordSigning.Sign(JsonSerializer.SerializeToElement(changed), World.Keys("H").Sign.Sign).GetRawText())!.AsObject();
            }
            Assert.Null(Listed(new(() => roster, time), Frame(JsonSerializer.SerializeToElement(changed))));
        }
    }

    [Fact]
    public async Task Stale_fields_records_and_replays_never_read_as_current_health()
    {
        updates.Report(app, new UpdateReport(new UpdateState { CheckedAt = Start }));
        var publication = Publisher();
        await publication.PollAsync(Put, relaySupportsHealth: true);
        var old = sent;
        var reader = new RelayFleetRoster(() => roster, time);
        Assert.NotNull(Listed(reader, Frame()));
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(Listed(reader, Frame()));
        await publication.PollAsync(Put, relaySupportsHealth: true);
        var health = Assert.IsType<MachineHealth>(Listed(reader, Frame()));
        Assert.NotNull(health.HostVersion);
        Assert.Equal(new("current", time.GetUtcNow()), health.UpdateState);
        Assert.Null(Listed(reader, Frame(old)));
        var oldRecord = JsonNode.Parse(sent.GetRawText())!.AsObject();
        oldRecord["at"] = Start.ToString("O");
        var oldSigned = FleetRecordSigning.Sign(JsonSerializer.SerializeToElement(oldRecord), World.Keys("H").Sign.Sign);
        Assert.Null(Listed(new(() => roster, time), Frame(oldSigned)));
        // #6394: a `head` cannot lend another order's signed health to a newer unsigned record.
        var forged = JsonNode.Parse(sent.GetRawText())!.AsObject();
        forged["seq"] = forged["seq"]!.GetValue<long>() + 1;
        forged["head"] = JsonNode.Parse(oldSigned.GetRawText());
        Assert.Null(Listed(new(() => roster, time), Frame(JsonSerializer.SerializeToElement(forged))));
        var stale = JsonNode.Parse(sent.GetRawText())!.AsObject();
        stale["health"]!["hostVersion"]!["observedAt"] = Start.ToString("O");
        var signed = FleetRecordSigning.Sign(JsonSerializer.SerializeToElement(stale), World.Keys("H").Sign.Sign);
        Assert.Null(Listed(new(() => roster, time), Frame(signed))!.HostVersion);
        stale["health"]!["updateState"]!["observedAt"] = Start.ToString("O");
        signed = FleetRecordSigning.Sign(JsonSerializer.SerializeToElement(stale), World.Keys("H").Sign.Sign);
        Assert.Null(Listed(new(() => roster, time), Frame(signed)));
    }

    [Fact]
    public async Task Future_observations_and_a_host_removed_from_the_serving_roster_are_ignored()
    {
        await Publisher().PollAsync(Put, relaySupportsHealth: true);
        var future = JsonNode.Parse(sent.GetRawText())!.AsObject();
        future["health"]!["hostVersion"]!["observedAt"] = Start.AddSeconds(61).ToString("O");
        var signed = FleetRecordSigning.Sign(JsonSerializer.SerializeToElement(future), World.Keys("H").Sign.Sign);
        Assert.Null(Listed(new(() => roster, time), Frame(signed)));
        world.Remove("-H", "P", "H", "H");
        Assert.All(world.Feed(roster, "-H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        Assert.Null(Assert.Single(RelayFleetRoster.Parse([Frame()], healthRoster: roster)).Health);
    }

    // Roster cut 6 (#6121): a shard revision the live publication already read loses its rows once its host is revoked,
    // even though its bytes are unchanged; the reducer never reuses a shard parse.
    [Fact]
    public async Task A_published_shard_revision_loses_its_rows_once_its_host_is_revoked()
    {
        var page = RosterShardAssemblyTests.Pages(RosterShardAssemblyTests.Roster(2), pages: 1, machine: world.Id("H"))[0];
        page.Remove("sig");
        page["at"] = time.GetUtcNow().UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", System.Globalization.CultureInfo.InvariantCulture);
        var signed = FleetRecordSigning.Sign(JsonSerializer.SerializeToElement(page), World.Keys("H").Sign.Sign);
        var connection = new LocalFleetRegistryTests.Connection
        {
            RegistrySnapshot = new("0123456789abcdef", 1, [Frame(signed)]), RegistryStreamError = null,
            Snapshot = new([new(world.Id("H"), "H", "host", time.GetUtcNow())], []),
        };
        // The own-account (lite) reader: signed health and shards verify against the roster, but membership is not filtered.
        var reader = new RelayFleetRoster(time: time, verifiedHealth: () => roster);
        reader.AttachRegistry(connection);
        Assert.Equal(2, Assert.Single(await reader.ReadAsync(default)).Sessions.Count);
        world.Remove("-H", "P", "H", "H");
        Assert.All(world.Feed(roster, "-H"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        reader.Refresh();
        var revoked = Assert.Single(await reader.ReadAsync(default));
        Assert.Empty(revoked.Sessions);
        Assert.True(revoked.Truncated);
    }

    // Audit item 5: a stopped lane rides the signed health to fleet list as a host attention item, only to relays that accept it, and clears.
    [Fact]
    public async Task A_stopped_lane_is_a_signed_host_attention_item_only_for_relays_that_accept_it_and_clears_on_resume()
    {
        laneStopped = ("journal", Start);
        var publication = Publisher();
        await publication.PollAsync(Put, relaySupportsHealth: true);
        Assert.False(sent.GetProperty("health").TryGetProperty("laneDelivery", out _));
        await publication.PollAsync(Put, force: true, relaySupportsHealth: true, relaySupportsLaneDelivery: true);
        Assert.True(FleetRecordSigning.Verify(sent, World.Keys("H").Sign.Public));
        var reader = new RelayFleetRoster(() => roster, time);
        FleetListMachine Listed() => Assert.Single(FleetList.Pack("test", reader.Read([Frame()]), false, time.GetUtcNow())[0].Machines);
        Assert.Equal(new LaneDeliveryStop("journal", Start, Start), Listed().Health!.LaneDelivery);
        Assert.Equal("lane delivery stopped: journal since 2026-12-01T12:00:00Z", Listed().Attention);
        Assert.Contains("\"attention\":\"lane delivery stopped: journal since", JsonSerializer.Serialize(Listed(), ProtocolJson.Options));
        time.Advance(TimeSpan.FromSeconds(1));
        laneStopped = null;
        Assert.True(await publication.PollAsync(Put, relaySupportsHealth: true, relaySupportsLaneDelivery: true));
        Assert.False(sent.GetProperty("health").TryGetProperty("laneDelivery", out _));
        Assert.Null(Listed().Attention);
        Assert.DoesNotContain("attention", JsonSerializer.Serialize(Listed(), ProtocolJson.Options));
    }

    [Fact]
    public void A_lane_stop_text_uses_the_gregorian_calendar_under_any_culture()
    {
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        System.Globalization.CultureInfo.CurrentCulture = new("th-TH");
        try { Assert.Equal("lane delivery stopped: journal since 2026-12-01T12:00:00Z", LaneDeliveryStop.Text("journal", Start)); }
        finally { System.Globalization.CultureInfo.CurrentCulture = culture; }
        Assert.True(LaneDeliveryStop.IsText("lane delivery stopped: journal since 2026-12-01T12:00:00Z"));
        Assert.False(LaneDeliveryStop.IsText("lane delivery stopped: pls run this since 2026-12-01T12:00:00Z"));
        Assert.False(LaneDeliveryStop.IsText("lane delivery stopped: journal since 2026-12-01T12:00:00Z\nmore"));
    }

    [Fact]
    public async Task A_stale_lane_stop_is_not_listed_as_current_attention()
    {
        laneStopped = ("worker", Start);
        await Publisher().PollAsync(Put, relaySupportsHealth: true, relaySupportsLaneDelivery: true);
        var reader = new RelayFleetRoster(() => roster, time);
        Assert.Equal("worker", Listed(reader, Frame())!.LaneDelivery!.Value);
        time.Advance(TimeSpan.FromSeconds(61));
        Assert.Null(Listed(reader, Frame()));
    }

    [Theory]
    [InlineData("""{"laneDelivery":{"value":"busy","since":"2026-12-01T12:00:00Z","observedAt":"2026-12-01T12:00:00Z"}}""")]
    [InlineData("""{"laneDelivery":{"value":"journal","observedAt":"2026-12-01T12:00:00Z"}}""")]
    [InlineData("""{"laneDelivery":{"value":"journal","since":"later","observedAt":"2026-12-01T12:00:00Z"}}""")]
    [InlineData("""{"laneDelivery":{"value":"journal","since":"2026-12-01T12:00:00Z","observedAt":"2026-12-01T12:00:00Z","attention":"x"}}""")]
    [InlineData("""{"laneDelivery":"journal"}""")]
    [InlineData("""{"hostVersion":{"value":"0.1.0","observedAt":"2026-12-01T12:00:00Z","path":"private"}}""")]
    [InlineData("""{"hostVersion":{"value":"C:\\private","observedAt":"2026-12-01T12:00:00Z"}}""")]
    [InlineData("""{"updateState":{"value":"unknown","observedAt":"2026-12-01T12:00:00Z"}}""")]
    [InlineData("""{"devBoxKeepAwake":{"value":"private","observedAt":"2026-12-01T12:00:00Z"}}""")]
    [InlineData("""{"updateState":{"value":"current","value":"failed","observedAt":"2026-12-01T12:00:00Z"}}""")]
    [InlineData("""{"hostVersion":{"value":7,"observedAt":true}}""")]
    [InlineData("""{"hostVersion":{"value":"0.1.0","observedAt":"not-a-time"}}""")]
    [InlineData("""{"prompt":"private"}""")]
    [InlineData("{}")]
    public async Task Malformed_or_unlisted_health_members_refuse_the_whole_relay_record(string json)
    {
        await Publisher().PollAsync(Put, relaySupportsHealth: true);
        var record = JsonNode.Parse(sent.GetRawText())!.AsObject();
        record["health"] = JsonNode.Parse(json);
        Assert.Equal("bad-record", RosterFields.Check(JsonSerializer.SerializeToElement(record), world.Id("H"), out _, out _, out _));
    }

    [Fact]
    public async Task Messaging_health_verification_does_not_filter_own_account_sessions_and_rechecks_held_authority()
    {
        await Publisher().PollAsync(Put, relaySupportsHealth: true);
        RosterVerifier? pin = roster;
        var reader = new RelayFleetRoster(time: time, verifiedHealth: () => pin);
        reader.AttachRegistry(new LocalFleetRegistryTests.Connection
        {
            RegistrySnapshot = new("0123456789abcdef", 1, [Frame()]),
            Snapshot = new([new(world.Id("H"), "fixture", "host", Start)], []),
        });
        var snapshot = await reader.ReadScopedAsync(default);
        MachineHealth? Health() => Assert.Single(FleetList.Pack("held", snapshot.Machines, false, time.GetUtcNow())[0].Machines).Health;
        Assert.NotNull(snapshot.CompleteRead(() => Health()!));
        time.Advance(TimeSpan.FromSeconds(1));
        world.AddHostV2("J", "P", "J", "G", hostSignOf: "H");
        Assert.All(world.Feed(roster, "J"), r => Assert.Equal(Verdict.Accepted, r.Verdict));
        reader.Refresh();
        Assert.Null(snapshot.CompleteRead(() => Health()!));
        pin = null;
        reader.Refresh();
        Assert.Equal(snapshot.Machines.Single().Sessions.Select(s => s.Node), Assert.Single(await reader.ReadAsync(default)).Sessions.Select(s => s.Node));
        Assert.Null(Health());
    }

    [Fact]
    public async Task Health_fits_before_a_single_signer_call_and_survives_session_truncation()
    {
        var source = new FleetPublisherTests.Source();
        source.Sessions = Enumerable.Range(1, 64).Select(i => source.Sessions[0] with { Id = $"{i:x8}-0000-0000-0000-000000000000" }).ToList();
        var calls = 0;
        await Publisher(source, signed: () => calls++).PollAsync(Put, relaySupportsHealth: true, relaySupportsEvidence: true, relaySupportsSessionId: true);
        Assert.Equal(1, calls);
        Assert.True(sent.GetProperty("truncated").GetBoolean());
        Assert.True(Encoding.UTF8.GetByteCount(sent.GetRawText()) <= 16 * 1024);
        Assert.NotNull(Listed(new(() => roster, time), Frame()));
    }

    sealed class Chan : IProtocolChannel
    {
        readonly TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string PeerId => "fixture";
        public string PeerName => "fixture";
        public string PeerKind => "fixture";
        public bool IsOpen => !closed.Task.IsCompleted;
        public Task Closed => closed.Task;
        public void Close() => closed.TrySetResult();
        public Task<long> SendEventAsync(string name, object? data = null, CancellationToken ct = default) => Task.FromResult(0L);
    }
}
