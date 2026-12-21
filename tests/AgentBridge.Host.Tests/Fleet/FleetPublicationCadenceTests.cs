using System.Text.Json;
using System.Threading.Channels;
using AgentBridge.Host.Core;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using AgentBridge.Relay;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class FleetPublicationCadenceTests : IAsyncLifetime
{
    readonly FleetPublisherTests.Source source = new();
    readonly Clock clock = new();
    readonly Channel<JsonElement> sent = Channel.CreateUnbounded<JsonElement>();
    readonly CancellationTokenSource stop = new();
    FleetPublication publication;
    TaskCompletionSource disconnected = new();
    Task? running;

    public FleetPublicationCadenceTests() => publication = new(source, "machine", share: true, time: clock, launchOffers: () => new(1, true, [], []));
    public Task InitializeAsync() => Task.CompletedTask;
    void Start(Func<JsonElement, CancellationToken, Task>? put = null, bool roles = false, bool observations = false, bool screenProof = false, bool modelContext = false,
        bool health = false, bool devBoxKeepAwake = false, bool hostBuild = false, bool hostState = false, bool loadBand = false, bool turnHold = false, bool rosterStats = false)
    {
        disconnected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        running = publication.RunAsync(put ?? Put, disconnected.Task, stop.Token, relaySupportsSessionRole: roles, relaySupportsLaunchOffers: true,
            relaySupportsFieldObservedAt: observations, relaySupportsModelContext: modelContext, relaySupportsScreenProof: screenProof,
            relaySupportsHealth: health, relaySupportsDevBoxKeepAwake: devBoxKeepAwake, relaySupportsHostBuild: hostBuild, relaySupportsHostState: hostState, relaySupportsLoadBand: loadBand, relaySupportsTurnHold: turnHold,
            relaySupportsRosterStats: rosterStats);
    }
    Task Put(JsonElement record, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        sent.Writer.TryWrite(record.Clone());
        return Task.CompletedTask;
    }
    // A hang bound only, never a cadence: the clock is fake, so a loaded runner's thread pool sets the real wait (#8325).
    static readonly TimeSpan Hang = TimeSpan.FromSeconds(30);
    Task<JsonElement> Read() => sent.Reader.ReadAsync().AsTask().WaitAsync(Hang);

    [Fact]
    public async Task A_state_change_has_its_own_observation_at_the_fixed_publication_deadline()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var heartbeat = clock.Expect(20000);
        Start(observations: true);
        var first = await Read();
        await heartbeat;
        var coalescing = clock.Expect(75);
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        source.Notify();
        await coalescing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(74));
        Assert.False(sent.Reader.TryPeek(out _));
        clock.Time.Advance(TimeSpan.FromMilliseconds(1));
        var row = (await Read()).GetProperty("sessions")[0];
        Assert.Equal("working", row.GetProperty("state").GetString());
        Assert.Equal(clock.Time.GetUtcNow(), row.GetProperty("fieldObservedAt").GetProperty("state").GetDateTimeOffset());
        Assert.NotEqual(first.GetProperty("sessions")[0].GetProperty("fieldObservedAt").GetRawText(), row.GetProperty("fieldObservedAt").GetRawText());
    }
    [Fact]
    public async Task A_screen_read_wakes_the_row_with_its_composer_proof_and_read_time_and_stale_or_absent_proof_reads_unknown()
    {
        var reading = ((bool?)true, (bool?)true);
        var process = new SessionProcess(100, clock.GetUtcNow());
        source.Binding = _ => process;
        var screens = new AgentBridge.Host.Lite.LaneScreens((_, _) => Task.FromResult(reading), clock) { Process = source.ProcessOf };
        var observed = 0;
        screens.Observed += () => { observed++; publication.MetadataCommitted(); };
        publication = new(source, "machine", share: true, time: clock, screen: screens.Proof);
        var id = source.Sessions[0].Id;
        var registry = new SessionRegistry(clock);
        JsonElement Row(JsonElement record) => record.GetProperty("sessions").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id[..16]);
        var heartbeat = clock.Expect(20000);
        Start((record, token) =>
        {
            Assert.Null(registry.Put("account", "machine", record));
            return Put(record, token);
        }, screenProof: true);
        var absent = Row(await Read());
        Assert.False(absent.TryGetProperty("screenIdle", out _) || absent.TryGetProperty("screenObservedAt", out _));
        Assert.Null(RosterScreenProof.Read(absent));
        await heartbeat;
        var coalescing = clock.Expect(75);
        await screens.RefreshAsync(id);
        await coalescing;
        var readAt = clock.GetUtcNow();
        heartbeat = clock.Expect(20000);
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        var fresh = Row(await Read());
        await heartbeat;
        Assert.True(fresh.GetProperty("screenIdle").GetBoolean());
        Assert.True(fresh.GetProperty("mainInputReady").GetBoolean());
        Assert.Equal(readAt, fresh.GetProperty("screenObservedAt").GetDateTimeOffset());
        Assert.Equal(new RosterScreenProof(true, true, readAt), RosterScreenProof.Read(fresh)!.Fresh(clock.GetUtcNow()));
        // An unchanged reading inside a second neither wakes nor republishes.
        await screens.RefreshAsync(id);
        Assert.Equal(1, observed);
        clock.Time.Advance(TimeSpan.FromMilliseconds(3001));
        Assert.Null(RosterScreenProof.Read(fresh)!.Fresh(clock.GetUtcNow()));
        coalescing = clock.Expect(75);
        source.Notify();
        await coalescing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        var stale = Row(await Read());
        Assert.False(stale.TryGetProperty("screenIdle", out _) || stale.TryGetProperty("mainInputReady", out _) || stale.TryGetProperty("screenObservedAt", out _));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public async Task Screen_proof_model_context_and_Dev_Box_health_follow_their_own_relay_capabilities(bool screenProof, bool modelContext, bool devBoxKeepAwake)
    {
        source.Sessions = [FleetPublisherTests.NewSession(1) with { Model = "gpt-6.1-sol" }];
        var proof = new RosterScreenProof(true, false, clock.GetUtcNow());
        var reads = 0;
        publication = new(source, "machine", share: true, time: clock, screen: (_, _) => { reads++; return proof; },
            health: now => new(new("0.1.123", now), null, DevBoxKeepAwake: new("may-hibernate", now)));
        Start(screenProof: screenProof, modelContext: modelContext, health: true, devBoxKeepAwake: devBoxKeepAwake);
        var record = await Read();
        var row = Assert.Single(record.GetProperty("sessions").EnumerateArray());
        Assert.Equal(screenProof ? 1 : 0, reads);
        Assert.Equal(screenProof, row.TryGetProperty("screenIdle", out _));
        Assert.Equal(screenProof, row.TryGetProperty("mainInputReady", out _));
        Assert.Equal(screenProof, row.TryGetProperty("screenObservedAt", out _));
        Assert.Equal(screenProof ? proof : null, RosterScreenProof.Read(row));
        Assert.Equal(modelContext, row.TryGetProperty("model", out var model));
        if (modelContext) { Assert.Equal("gpt-6.1-sol", model.GetString()); }
        Assert.Equal(devBoxKeepAwake, record.GetProperty("health").TryGetProperty("devBoxKeepAwake", out _));
        Assert.Equal(devBoxKeepAwake ? new HealthObservation("may-hibernate", clock.GetUtcNow()) : null,
            MachineHealth.Read(record.GetProperty("health"))!.DevBoxKeepAwake);
    }

    // View only and a discovery hold go only to a relay offering rosterHostStateV1, and a hold's since stays put while it lasts.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task View_only_and_a_discovery_hold_go_only_to_a_relay_that_offers_them(bool hostState)
    {
        var since = clock.GetUtcNow().AddMinutes(-5);
        publication = new(source, "machine", share: true, time: clock,
            health: now => new(new("0.1.123", now), null, ViewOnly: new("agent-ha-bridge", now), DiscoveryHeld: new("held", since, now)));
        Start(health: true, hostState: hostState);
        var health = MachineHealth.Read((await Read()).GetProperty("health"))!;
        Assert.Equal("0.1.123", health.HostVersion!.Value);
        Assert.Equal((hostState ? "agent-ha-bridge" : null, hostState ? since : (DateTimeOffset?)null), (health.ViewOnly?.Value, health.DiscoveryHeld?.Since));
    }

    // The roster band goes only to a relay offering rosterStatsV1, and a band change wakes a publication before the heartbeat there.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Roster_band_goes_only_to_a_relay_that_offers_it_and_a_change_publishes(bool rosterStats)
    {
        var band = "ok";
        publication = new(source, "machine", share: true, time: clock,
            health: now => new(new("0.1.123", now), null, RosterStats: new(band, now)));
        var heartbeat = clock.Expect(20000);
        Start(health: true, rosterStats: rosterStats);
        var health = MachineHealth.Read((await Read()).GetProperty("health"))!;
        Assert.Equal("0.1.123", health.HostVersion!.Value);
        Assert.Equal(rosterStats ? "ok" : null, health.RosterStats?.Value);
        await heartbeat;
        band = "poor";
        var coalescing = clock.Expect(75);
        source.Notify();
        await coalescing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        if (rosterStats) { Assert.Equal("poor", MachineHealth.Read((await Read()).GetProperty("health"))!.RosterStats!.Value); return; }
        await Task.Delay(50);
        Assert.False(sent.Reader.TryPeek(out _));
    }

    // The health band goes only to a relay offering rosterLoadBandV1, and the record round-trips through the strict reader.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_health_band_goes_only_to_a_relay_that_offers_it(bool loadBand)
    {
        var measured = clock.GetUtcNow().AddSeconds(-2);
        publication = new(source, "machine", share: true, time: clock,
            health: now => new(new("0.1.123", now), null, Load: new(HealthBand.Tight, "fresh", measured, now)));
        Start(health: true, loadBand: loadBand);
        var health = MachineHealth.Read((await Read()).GetProperty("health"))!;
        Assert.Equal("0.1.123", health.HostVersion!.Value);
        Assert.Equal(loadBand ? (HealthBand.Tight, "fresh", measured) : null, health.Load is { } b ? (b.Value, b.State, b.MeasuredAt!.Value) : ((string, string, DateTimeOffset)?)null);
    }

    // RunAsync hands each relay flag to its own parameter: a relay offering only turnHold gets turnHold, and the dark load band (an older
    // reader drops the whole health block on it) stays out.
    [Fact]
    public async Task A_turn_hold_relay_gets_turn_hold_and_never_the_load_band()
    {
        source.Sessions = [FleetPublisherTests.NewSession(1)];
        var since = clock.GetUtcNow().AddMinutes(-3);
        publication = new(source, "machine", share: true, time: clock, turnHold: _ => (since, 2, 1),
            health: now => new(new("0.1.123", now), null, Load: new(HealthBand.Tight, "fresh", now, now)));
        Start(health: true, turnHold: true);
        var record = await Read();
        Assert.Null(MachineHealth.Read(record.GetProperty("health"))!.Load);
        Assert.Equal((since, 2, 1), RosterTurnHold.Read(Assert.Single(record.GetProperty("sessions").EnumerateArray())));
    }

    // An older relay refuses unknown health members: channel and architecture go only to one offering rosterHostBuildV1.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Host_channel_and_architecture_go_only_to_a_relay_that_offers_them(bool hostBuild)
    {
        publication = new(source, "machine", share: true, time: clock,
            health: now => new(new("0.1.123", now), null, HostChannel: new("release", now), HostArch: new("arm64", now)));
        Start(health: true, hostBuild: hostBuild);
        var health = MachineHealth.Read((await Read()).GetProperty("health"))!;
        Assert.Equal("0.1.123", health.HostVersion!.Value);
        Assert.Equal((hostBuild ? "release" : null, hostBuild ? "arm64" : null), (health.HostChannel?.Value, health.HostArch?.Value));
    }

    [Theory]
    [InlineData("""{"screenIdle":false,"screenObservedAt":"2026-12-01T01:00:00.000Z"}""", true)]
    [InlineData("""{"screenIdle":true}""", false)]
    [InlineData("""{"screenObservedAt":"2026-12-01T01:00:00.000Z"}""", false)]
    [InlineData("""{"mainInputReady":"true","screenObservedAt":"2026-12-01T01:00:00.000Z"}""", false)]
    [InlineData("""{"mainInputReady":false,"screenObservedAt":"2026-12-01T01:00:00Z"}""", false)]
    public void A_relay_takes_only_screen_proof_bound_to_an_exact_read_time(string proof, bool valid)
    {
        var row = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(proof)!;
        row["id"] = JsonSerializer.SerializeToElement("0000000000000001");
        row["node"] = JsonSerializer.SerializeToElement("agent_bridge_0000000000000001");
        row["state"] = JsonSerializer.SerializeToElement("idle");
        row["since"] = JsonSerializer.SerializeToElement("2026-12-01T01:00:00Z");
        var record = JsonSerializer.SerializeToElement(new { v = 1, machine = "machine", epoch = "0123456789abcdef", seq = 1, at = "2026-12-01T01:00:00Z", truncated = false, sessions = new[] { row } });
        Assert.Equal(valid ? null : "bad-record", RosterFields.Check(record, "machine", out _, out _, out _));
    }

    public async Task DisposeAsync()
    {
        await stop.CancelAsync();
        if (running is not null)
        {
            try { await running.WaitAsync(TimeSpan.FromSeconds(5)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
        Assert.Empty(source.Subscriptions);
        stop.Dispose();
    }

    // RosterStats: a change's publication delay runs from the change to the put that sends it; the first publish is no change's.
    [Fact]
    public async Task A_changes_publication_delay_runs_from_the_change_to_its_put()
    {
        // Published fires after the put returns, on the publisher's loop, so the test waits for it rather than racing Read().
        var delays = Channel.CreateUnbounded<TimeSpan>();
        publication.Published = d => delays.Writer.TryWrite(d);
        var heartbeat = clock.Expect(20000);
        Start();
        await Read();
        await heartbeat;
        var coalescing = clock.Expect(75);
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        source.Notify();
        await coalescing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        await Read();
        Assert.Equal(TimeSpan.FromMilliseconds(75), await delays.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(delays.Reader.TryRead(out _));
    }

    [Fact]
    public async Task Changes_coalesce_for_seventy_five_ms_without_sliding_and_removals_during_put_are_rechecked()
    {
        source.BeforeSnapshot = () => Assert.Single(source.Subscriptions);
        var heartbeat = clock.Expect(20000);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        Start(async (record, token) =>
        {
            await Put(record, token);
            if (++calls == 2) { await release.Task.WaitAsync(token); }
        });
        Assert.True((await Read()).GetProperty("launch").GetProperty("launchRequest").GetBoolean());
        await heartbeat;
        var coalescing = clock.Expect(75);
        source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
        source.Notify();
        await coalescing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(50));
        source.Sessions.Add(FleetPublisherTests.NewSession(4));
        source.Notify();
        Assert.False(sent.Reader.TryPeek(out _));
        clock.Time.Advance(TimeSpan.FromMilliseconds(25));
        var second = await Read();
        Assert.Equal(4, second.GetProperty("sessions").GetArrayLength());
        Assert.Contains(second.GetProperty("sessions").EnumerateArray(), s => s.GetProperty("id").GetString() == "0000000000000001" && s.GetProperty("state").GetString() == "working");
        Assert.Contains(second.GetProperty("sessions").EnumerateArray(), s => s.GetProperty("id").GetString() == "0000000000000004");
        source.Sessions.RemoveAt(0);
        source.Notify(Events.SessionRemove);
        release.SetResult();
        var third = await Read();
        Assert.Equal(3, third.GetProperty("sessions").GetArrayLength());
        Assert.DoesNotContain(third.GetProperty("sessions").EnumerateArray(), s => s.GetProperty("id").GetString() == "0000000000000001");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ended_sessions_leave_the_next_publication_and_reader_list_without_coalescing_while_idle_sessions_remain(bool coalescing)
    {
        var registry = new SessionRegistry(clock);
        var heartbeat = clock.Expect(20000);
        Start((record, token) =>
        {
            Assert.Null(registry.Put("account", "machine", record));
            return Put(record, token);
        });
        await Read();
        await heartbeat;
        var ended = source.Sessions[0].Id[..16];
        var idle = source.Sessions[1].Id[..16];
        var now = clock.GetUtcNow();
        if (coalescing)
        {
            var waiting = clock.Expect(75);
            source.Sessions[0] = source.Sessions[0] with { Status = SessionStatus.Working };
            source.Notify();
            await waiting;
        }
        source.Sessions.RemoveAt(0);
        source.Notify(Events.SessionRemove);
        var next = await Read();
        Assert.Equal(now, clock.GetUtcNow());
        Assert.Equal(2, next.GetProperty("seq").GetInt64());
        Assert.Equal(2, next.GetProperty("sessions").GetArrayLength());
        Assert.DoesNotContain(next.GetProperty("sessions").EnumerateArray(), s => s.GetProperty("id").GetString() == ended);
        var reader = RelayFleetRoster.Parse(registry.Read("account").Select(r => JsonSerializer.SerializeToElement(new
        {
            machine = r.Machine,
            online = r.Fresh,
            record = JsonSerializer.Deserialize<JsonElement>(r.Json),
        })));
        var rows = Assert.Single(reader).Sessions;
        Assert.Equal(2, rows.Count);
        Assert.DoesNotContain(rows, s => s.Node == "agent_bridge_" + ended);
        Assert.Equal("idle", Assert.Single(rows, s => s.Node == "agent_bridge_" + idle).State);
    }

    [Fact]
    public async Task A_hold_keeps_the_heartbeat_a_raced_clear_stays_partial_and_unchanged_content_waits_twenty_seconds()
    {
        source.Held = new DiscoveryHeld("incomplete", [AgentKind.Copilot]);
        var heartbeat = clock.Expect(20000);
        Start();
        var partial = await Read();
        await heartbeat;
        Assert.True(partial.GetProperty("truncated").GetBoolean());
        Assert.Equal(source.Sessions.Count, partial.GetProperty("sessions").GetArrayLength());
        var coalescing = clock.Expect(75);
        source.BeforeSnapshot = () => source.Held = new DiscoveryHeld("raced", [AgentKind.Copilot]);
        source.Held = null;
        source.Notify(Events.DiscoveryChanged);
        await coalescing;
        heartbeat = clock.Expect(19925);
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        await heartbeat;
        Assert.Equal(2, source.Snapshots);
        Assert.False(sent.Reader.TryPeek(out _));
        source.BeforeSnapshot = null;
        coalescing = clock.Expect(75);
        source.Held = null;
        source.Notify(Events.DiscoveryChanged);
        await coalescing;
        heartbeat = clock.Expect(20000);
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        await Read();
        await heartbeat;
        coalescing = clock.Expect(75);
        source.Notify();
        await coalescing;
        heartbeat = clock.Expect(19925);
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        await heartbeat;
        var snapshots = source.Snapshots;
        clock.Time.Advance(TimeSpan.FromMilliseconds(19924));
        Assert.False(sent.Reader.TryPeek(out _));
        Assert.Equal(snapshots, source.Snapshots);
        clock.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, (await Read()).GetProperty("seq").GetInt64());
    }

    [Fact]
    public async Task Failed_put_deadlines_survive_source_events_and_reconnect_and_a_quiet_source_retries_on_time()
    {
        var calls = 0;
        Task Flaky(JsonElement record, CancellationToken token)
        {
            if (++calls <= 2) { throw new IOException("refused"); }
            return Put(record, token);
        }
        var retry = clock.Expect(2000);
        Start(Flaky);
        await retry;
        source.Sessions.RemoveAt(0);
        source.Notify(Events.SessionRemove);
        clock.Time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, calls);
        disconnected.SetResult();
        await running!;
        Assert.Empty(source.Subscriptions);
        retry = clock.Expect(1000);
        Start(Flaky);
        await retry;
        source.Notify(Events.DiscoveryChanged);
        Assert.Equal(1, calls);
        retry = clock.Expect(4000);
        clock.Time.Advance(TimeSpan.FromSeconds(1));
        await retry;
        Assert.Equal(2, calls);
        clock.Time.Advance(TimeSpan.FromMilliseconds(3999));
        Assert.Equal(2, calls);
        var heartbeat = clock.Expect(20000);
        clock.Time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(3, (await Read()).GetProperty("seq").GetInt64());
        await heartbeat;
        Assert.Equal("published", publication.Status.Result);
    }

    [Fact]
    public async Task Cancellation_cancels_the_owned_inflight_put_and_disposes_the_source_subscription()
    {
        var calls = 0;
        Start((_, token) => { calls++; return Task.Delay(Timeout.Infinite, token); });
        Assert.Single(source.Subscriptions);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running!);
        Assert.Empty(source.Subscriptions);
        clock.Time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Quiet_rename_clear_and_post_discovery_name_commits_wake_but_failed_saves_do_not()
    {
        using var fixture = new Fixture();
        var names = new FleetNames(fixture.Root);
        var commits = 0;
        publication = new(source, "machine", share: true, name: names.Get, time: clock);
        names.Committed += () => { commits++; publication.MetadataCommitted(); };
        var heartbeat = clock.Expect(20000);
        Start();
        await Read();
        await heartbeat;
        var id = source.Sessions[0].Id;
        foreach (var name in new[] { "Renamed", "" })
        {
            var coalescing = clock.Expect(75);
            names.Rename(source, JsonSerializer.SerializeToElement(new { id, name }));
            await coalescing;
            clock.Time.Advance(TimeSpan.FromMilliseconds(75));
            var row = (await Read()).GetProperty("sessions").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id[..16]);
            Assert.Equal(name.Length > 0, row.TryGetProperty("name", out var value));
            if (name.Length > 0) { Assert.Equal(name, value.GetString()); }
        }
        Assert.False(names.TryNameNew(source, id, "Must not resurrect"));
        Assert.Null(names.Get(id));
        Assert.Equal(2, commits);
        Assert.False(sent.Reader.TryPeek(out _));
        id = source.Sessions[1].Id;
        var capturing = clock.Expect(75);
        Assert.True(names.TryNameNew(source, id, "Launch name"));
        await capturing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        var captured = (await Read()).GetProperty("sessions").EnumerateArray().Single(s => s.GetProperty("id").GetString() == id[..16]);
        Assert.Equal("Launch name", captured.GetProperty("name").GetString());
        Assert.False(names.TryNameNew(source, id, "Must not replace"));
        var path = Path.Combine(fixture.Root, FleetNames.FileName);
        File.Delete(path);
        Directory.CreateDirectory(path);
        var failure = Record.Exception(() => names.Rename(source, JsonSerializer.SerializeToElement(new { id, name = "Not saved" })));
        Assert.True(failure is IOException or UnauthorizedAccessException);
        Assert.Equal("Launch name", names.Get(id));
        Assert.Equal(3, commits);
    }

    [Fact]
    public async Task Post_discovery_role_binding_and_invalidation_wake_but_failed_provenance_saves_do_not()
    {
        using var fixture = new Fixture();
        var path = Path.Combine(fixture.Root, "launch-provenance.json");
        var commits = 0;
        var provenance = new LaunchProvenance(path, _ => { }, () => { commits++; publication.MetadataCommitted(); });
        var id = source.Sessions[0].Id;
        var process = new SessionProcess(123, Fixture.T0);
        source.Binding = _ => process;
        var request = Guid.NewGuid();
        provenance.Preparing(request, id, sessionRole: SessionRoles.OneShot);
        publication = new(source, "machine", share: true, time: clock, sessionRole: provenance.SessionRoleOf);
        var heartbeat = clock.Expect(20000);
        Start(roles: true);
        await Read();
        await heartbeat;
        var coalescing = clock.Expect(75);
        provenance.Bound(request, id, process);
        await coalescing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        Assert.Equal(SessionRoles.OneShot, (await Read()).GetProperty("sessions")[2].GetProperty("sessionRole").GetString());
        coalescing = clock.Expect(75);
        provenance.Preparing(Guid.NewGuid(), id);
        await coalescing;
        clock.Time.Advance(TimeSpan.FromMilliseconds(75));
        Assert.False((await Read()).GetProperty("sessions")[2].TryGetProperty("sessionRole", out _));
        File.Delete(path);
        Directory.CreateDirectory(path);
        Assert.Throws<InvalidOperationException>(() => provenance.Preparing(Guid.NewGuid(), id));
        Assert.Equal(3, commits);
    }

    internal sealed class Clock : TimeProvider
    {
        public readonly FakeTimeProvider Time = new(new DateTimeOffset(2026, 12, 1, 1, 0, 0, TimeSpan.Zero));
        sealed record Expectation(TimeSpan Due, TaskCompletionSource Ready);
        Expectation? expected;
        public Task Expect(int milliseconds)
        {
            var next = new Expectation(TimeSpan.FromMilliseconds(milliseconds), new(TaskCreationOptions.RunContinuationsAsynchronously));
            Volatile.Write(ref expected, next);
            return next.Ready.Task.WaitAsync(Hang);
        }
        public override DateTimeOffset GetUtcNow() => Time.GetUtcNow();
        public override long GetTimestamp() => Time.GetTimestamp();
        public override long TimestampFrequency => Time.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Time.CreateTimer(callback, state, dueTime, period);
            var waiting = Volatile.Read(ref expected);
            if (waiting?.Due == dueTime) { waiting.Ready.TrySetResult(); }
            return timer;
        }
    }
}
