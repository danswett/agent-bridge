using AgentBridge.Host.Core;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class FleetPublisherTests
{
    [Fact]
    public async Task An_invalid_screen_proof_omits_only_that_group()
    {
        var logs = new List<string>();
        source.Sessions = [NewSession(1) with { Model = "gpt-6.1-sol" }, NewSession(2) with { Model = "gpt-6.1-sol" }];
        var bad = source.Sessions[0].Id;
        var publisher = new FleetPublisher(source, "machine", time: time, log: logs.Add,
            screen: (id, _) => new RosterScreenProof(id == bad ? null : true, id == bad ? null : false, time.GetUtcNow()));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsScreenProof: true, relaySupportsModelContext: true));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsScreenProof: true, relaySupportsModelContext: true));
        var rows = Published(sent[^1]);
        Assert.Equal(2, rows.Length);
        var broken = Assert.Single(rows, r => !r.TryGetProperty("screenObservedAt", out _));
        Assert.Equal("gpt-6.1-sol", broken.GetProperty("model").GetString());
        Assert.False(broken.TryGetProperty("screenIdle", out _));
        Assert.True(Assert.Single(rows, r => r.TryGetProperty("screenObservedAt", out _)).GetProperty("screenIdle").GetBoolean());
        Assert.Equal(["fleet screen proof: invalid proof omitted"], logs);
    }

    [Fact]
    public async Task A_catalog_invalid_group_is_omitted_alone()
    {
        var logs = new List<string>();
        var parked = new QueueDeferral("composerNotEmpty", time.GetUtcNow(), time.GetUtcNow(), 0, false);
        source.Sessions = [NewSession(1) with { Status = SessionStatus.Errored, Model = "gpt-6.1-sol", QueueDeferral = parked with { LaneError = "prompt text" } },
            NewSession(2) with { Status = SessionStatus.Errored, Model = "gpt-6.1-sol", QueueDeferral = parked with { LaneError = "foreign-draft" } }];
        var publisher = new FleetPublisher(source, "machine", time: time, log: logs.Add);
        Assert.True(await publisher.PublishAsync(Put, relaySupportsLaneErrors: true, relaySupportsEvidence: true, relaySupportsModelContext: true));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsLaneErrors: true, relaySupportsEvidence: true, relaySupportsModelContext: true));
        var rows = Published(sent[^1]);
        Assert.Equal(2, rows.Length);
        var broken = Assert.Single(rows, r => !r.TryGetProperty("error", out _));
        Assert.Equal("gpt-6.1-sol", broken.GetProperty("model").GetString());
        Assert.Equal("errored", broken.GetProperty("state").GetString());
        Assert.True(broken.TryGetProperty("attention", out _));
        Assert.True(LaneErrors.Valid(Assert.Single(rows, r => r.TryGetProperty("error", out _)).GetProperty("error")));
        Assert.Equal(["fleet laneErrors: invalid group omitted"], logs);
        source.Sessions[0] = source.Sessions[0] with { QueueDeferral = null };
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsLaneErrors: true, relaySupportsEvidence: true, relaySupportsModelContext: true));
        source.Sessions[0] = source.Sessions[0] with { QueueDeferral = parked with { LaneError = "prompt text" } };
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsLaneErrors: true, relaySupportsEvidence: true, relaySupportsModelContext: true));
        Assert.Equal(["fleet laneErrors: invalid group omitted", "fleet laneErrors: invalid group omitted"], logs);
    }

    [Fact]
    public async Task Valid_rows_publish_the_same_bytes_as_before_the_catalog_check()
    {
        var fixedTime = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(Fixture.T0.AddMinutes(5));
        var at = Fixture.T0.AddMinutes(1);
        source.Sessions = [NewSession(1) with { Status = SessionStatus.Errored, Model = "gpt-6.1-sol", Context = "long", Effort = "gpt-6.1-sol",
                ContextUse = new(200000, 50000, 25, "complete"), TranscriptBytes = 4096, Activity = new() { Compactions = 2 },
                QueueDeferral = new("composerNotEmpty", at, at, 0, false) { LaneError = "foreign-draft" },
                Owner = new() { State = SessionEvidenceState.Known, Principal = "Some \"One\" <x>" }, Pr = new() { State = SessionEvidenceState.None },
                Finished = new() { State = SessionEvidenceState.Known, Value = false } },
            NewSession(2) with { Model = "private model", WaitingOn = "helper", TranscriptBytesUnavailable = "not-found" }];
        source.Binding = id => new SessionProcess(7, at);
        var publisher = new FleetPublisher(source, "machine", name: id => id == source.Sessions[0].Id ? "Builder \u00e9 1" : "Lead", time: fixedTime,
            sessionRole: (_, _) => SessionRoles.Lead, displayRole: (_, _) => "builder",
            screen: (id, _) => new RosterScreenProof(true, false, at));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsSessionId: true, relaySupportsEvidence: true, relaySupportsSessionRole: true,
            relaySupportsDisplayRole: true, relaySupportsLaneErrors: true, relaySupportsFieldObservedAt: true, relaySupportsModelContext: true,
            relaySupportsScreenProof: true, relaySupportsSessionHealth: true));
        // Captured from main before the catalog check, so valid data publishes unchanged.
        Assert.Equal(""""
            [{"id":"0000000000000002","node":"agent_bridge_0000000000000002","name":"Lead","sessionRole":"lead","displayRole":"builder","transcriptBytesUnavailable":"not-found","fieldObservedAt":{"state":"2026-10-28T04:05:00.000Z","name":"2026-10-28T04:05:00.000Z","sessionRole":"2026-10-28T04:05:00.000Z","displayRole":"2026-10-28T04:05:00.000Z"},"state":"idle","since":"2026-10-28T04:00:02.000Z","startedAt":"2026-10-28T04:01:00Z","attention":{"kind":"question"},"openAsks":1,"observedAt":"2026-10-28T04:05:00Z","screenIdle":true,"mainInputReady":false,"screenObservedAt":"2026-10-28T04:01:00.000Z"},{"id":"0000000000000001","node":"agent_bridge_0000000000000001","sessionRole":"lead","displayRole":"builder","model":"gpt-6.1-sol","compactions":2,"transcriptBytes":4096,"effort":"gpt-6.1-sol","contextTier":"long","contextUse":{"windowTokens":200000,"usedTokens":50000,"percent":25,"coverage":"complete"},"fieldObservedAt":{"state":"2026-10-28T04:05:00.000Z","sessionRole":"2026-10-28T04:05:00.000Z","displayRole":"2026-10-28T04:05:00.000Z"},"state":"errored","since":"2026-10-28T04:00:01.000Z","error":{"kind":"not-responding","code":"lane-parked","reason":"foreign-draft"},"startedAt":"2026-10-28T04:01:00Z","owner":{"state":"known","principal":"Some \"One\" <x>"},"pr":{"state":"none"},"finished":{"state":"known","value":false},"attention":{"kind":"none"},"openAsks":0,"observedAt":"2026-10-28T04:05:00Z","screenIdle":true,"mainInputReady":false,"screenObservedAt":"2026-10-28T04:01:00.000Z"}]
            """", sent[^1].GetProperty("sessions").GetRawText());
    }

    [Fact]
    public async Task An_invalid_machine_health_omits_only_that_group()
    {
        var logs = new List<string>();
        var publisher = new FleetPublisher(source, "machine", time: time, log: logs.Add,
            health: at => new MachineHealth(new HealthObservation("not a version", at), new HealthObservation("current", at)));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsHealth: true));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsHealth: true));
        Assert.False(sent[^1].TryGetProperty("health", out _));
        Assert.Equal(source.Sessions.Count, Published(sent[^1]).Length);
        Assert.Equal(["fleet machine health: invalid health omitted"], logs);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task An_expired_invalid_health_observation_does_not_hide_fresh_valid_health_or_stop_the_publish(bool allExpired)
    {
        var logs = new List<string>();
        var publisher = new FleetPublisher(source, "machine", time: time, log: logs.Add,
            health: at => new MachineHealth(new HealthObservation("not a version", at.AddSeconds(-120)), new HealthObservation("current", allExpired ? at.AddSeconds(-120) : at)));
        Assert.True(await publisher.PublishAsync(Put, relaySupportsHealth: true));
        Assert.Equal(!allExpired, sent[^1].TryGetProperty("health", out _));
        Assert.Equal(source.Sessions.Count, Published(sent[^1]).Length);
        Assert.Empty(logs);
    }
}
