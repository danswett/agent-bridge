using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxActivationTests
{
    [Theory, InlineData(false), InlineData(true)]
    public async Task Restart_recovers_a_retired_ring_with_no_mail_or_subsequent_source_change(bool discoveryLate)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var records = new List<DeliveryJournalRecord>();
        using (var saved = new DeliveryJournal(new byte[32],
            line => records.Add(System.Text.Json.JsonSerializer.Deserialize<DeliveryJournalRecord>(line, ProtocolJson.Options)!), _ => { }, time: time))
        {
            var ring = saved.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow()));
            saved.CloseRing(S, ring, "ring-retired", "lane-clear");
        }
        source.Activity = new() { UserMessage = Doorbell.Format(new(0, 1, 1, 1, S)), TurnCount = 1 };
        var process = source.Process;
        if (discoveryLate) { source.Process = null; }
        var (lane, pump) = Open(reader: false, recovered: records.ToArray()); using var owned = lane; await using var pumping = pump;
        await pump.WhenIdleAsync();
        time.Advance(TimeSpan.FromSeconds(2)); await pump.WhenIdleAsync();
        if (discoveryLate)
        {
            Assert.Equal("ring-retired", Assert.Single(journal!.Rings(S)).State);
            source.Process = process;
            time.Advance(TimeSpan.FromSeconds(2)); await pump.WhenIdleAsync();
        }
        Assert.Equal("ring-settled", Assert.Single(journal!.Rings(S)).State);
        Assert.Empty(journal.Mailbox(S)); Assert.Empty(journal.PendingRecords(S));
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_late_sighting_settles_only_its_retired_ring_even_without_pending_delivery(bool replacement)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        // #6767: only a hint this ringer keyed waits for its reminder once settled, so the retired ring is rung here, not hand-written.
        await Send(lane, pump, "private words");
        var keyed = console.Sent.Count; Assert.NotEqual(0, keyed);
        laneBox = (false, false);
        var old = Assert.Single(journal!.Rings(S));
        journal.CloseRing(S, old, "ring-retired", "lane-clear");
        if (replacement) { journal.Ring(S, new(Guid.NewGuid().ToString("D"), old.Tag + 1, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow())); }
        source.Activity = new() { UserMessage = Doorbell.Format(new(old.Tag, old.N, old.First, old.Last, S)), TurnCount = 1 };
        source.Change(); await pump.WhenIdleAsync();
        var rings = journal.Rings(S);
        Assert.Equal("ring-settled", rings[0].State);
        if (replacement) { Assert.True(rings[1].Pending); }
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal(replacement ? 2 : 1, journal.Rings(S).Length);
        laneBox = (true, true); source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(S)).State);
        Assert.Empty(typed.Sent); Assert.Equal(keyed, console.Sent.Count);
    }

    [Theory, InlineData("old"), InlineData("unreadable"), InlineData("position"), InlineData("process"), InlineData("not-typed")]
    public async Task A_retired_ring_requires_a_fresh_bound_consumed_sighting_inside_24_hours(string why)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        var ring = journal!.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow()));
        journal.CloseRing(S, ring, "ring-retired", why == "not-typed" ? "not-typed" : "lane-clear");
        if (why == "old") { time.Advance(TimeSpan.FromHours(24)); }
        if (why == "unreadable") { source.Transcript = false; }
        if (why == "process") { source.Process = new(43, Started.AddSeconds(1)); }
        source.Activity = new() { UserMessage = Doorbell.Format(new(0, 1, 1, 1, S)), TurnCount = why == "position" ? 0 : 1 };
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("ring-retired", Assert.Single(journal.Rings(S)).State);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }

    // #6192: a change dispatched before discovery binds the incarnation must not be the retired ring's only look.
    [Fact]
    public async Task A_retired_ring_seen_before_discovery_binds_is_looked_at_again_without_another_change()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var (lane, pump) = Open(reader: true); using var owned = lane; await using var pumping = pump;
        var ring = journal!.Ring(S, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, Started.UtcTicks, time.GetUtcNow()));
        journal.CloseRing(S, ring, "ring-retired", "lane-clear");
        source.Activity = new() { UserMessage = Doorbell.Format(new(0, 1, 1, 1, S)), TurnCount = 1 };
        var process = source.Process; source.Process = null;
        source.Change(); await pump.WhenIdleAsync();
        Assert.Equal("ring-retired", Assert.Single(journal.Rings(S)).State);
        source.Process = process; time.Advance(TimeSpan.FromSeconds(2)); await pump.WhenIdleAsync();
        Assert.Equal("ring-settled", Assert.Single(journal.Rings(S)).State);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }
}
