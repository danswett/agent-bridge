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
