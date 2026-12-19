using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Keeper-turn-never-ends (b): a session whose keeper reports a turn open over an idle runtime reads Idle with nothing asked; its fleet row
// must still raise attention, by KeeperTurnWatch's own test, and drop it again once the turn is no longer stuck.
public sealed class FleetKeeperStuckTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 18, 23, 0, 0, TimeSpan.Zero));
    readonly FleetPublisherTests.Source source = new();
    readonly List<JsonElement> sent = [];

    Task Put(JsonElement record, CancellationToken ct)
    {
        sent.Add(record.Clone());
        return Task.CompletedTask;
    }

    string Kind => sent[^1].GetProperty("sessions")[0].GetProperty("attention").GetProperty("kind").GetString()!;

    [Fact]
    public async Task A_stuck_keeper_turn_raises_the_rows_attention_until_it_ends()
    {
        var now = time.GetUtcNow();
        source.Sessions = [FleetPublisherTests.NewSession(1) with { Status = SessionStatus.Idle, StatusSince = now.AddMinutes(-30) }];
        DateTimeOffset? openSince = now.AddMinutes(-40);
        var publisher = new FleetPublisher(source, "machine", time: time,
            keeperStuck: s => KeeperTurnWatch.Stuck(s, () => openSince, time.GetUtcNow()));

        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsEvidence: true));
        Assert.Equal("unknown", Kind);

        // A turn that began after the runtime went idle (no evidence it is stuck) is an ordinary turn, and no open turn is nothing: both read "none".
        openSince = now.AddMinutes(-2);
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsEvidence: true));
        Assert.Equal("none", Kind);
        openSince = null;
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.True(await publisher.PublishAsync(Put, force: true, relaySupportsEvidence: true));
        Assert.Equal("none", Kind);
    }

    // Fable's read of #8458 (c): the row's reading runs per row per publish, so the keeper's turn is looked up only for a session already
    // idle past the bound with nothing running or asked, and a lookup that faults reads as not stuck rather than failing the publish.
    [Fact]
    public void The_rows_reading_looks_up_the_turn_only_when_the_session_could_be_stuck_and_survives_a_fault()
    {
        var now = time.GetUtcNow();
        var looked = 0;
        DateTimeOffset? Open() { looked++; return now.AddMinutes(-20); }
        var idle = FleetPublisherTests.NewSession(1) with { Status = SessionStatus.Idle, StatusSince = now.AddMinutes(-15) };

        Assert.False(KeeperTurnWatch.Stuck(idle with { Status = SessionStatus.Working }, Open, now));
        Assert.False(KeeperTurnWatch.Stuck(idle with { StatusSince = now.AddMinutes(-1) }, Open, now));
        Assert.Equal(0, looked);
        Assert.True(KeeperTurnWatch.Stuck(idle, Open, now));
        Assert.Equal(1, looked);
        Assert.False(KeeperTurnWatch.Stuck(idle, () => throw new InvalidOperationException("store"), now));
    }
}
