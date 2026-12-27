using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    // TypedDelivery contract, Chief S54: the agent took a ring at once, but with nothing else pending no pass ran until the proof window closed, so the
    // lane parked. A change of the session inside the window now reads the transcript, keyless and with no console read: the
    // ring's own words settle it; anything else leaves it to park at the window's close as before.
    [Theory, InlineData(true), InlineData(false)]
    public async Task A_session_change_inside_the_proof_window_settles_a_taken_ring_without_a_console_read(bool taken)
    {
        var (reads, gate, blobs) = (0, new DeliveryGate(time), new Dictionary<Guid, DeliveryQueueItem>());
        DeliveryJournal? ledger = null;
        (string? Text, long Position)? said = null;
        using var lane = new AgentBridge.Host.Lite.LaneComposition(() => new() { LaneDelivery = true }, () => true, gate, new NoReplies(),
            new((_, _) => { Interlocked.Increment(ref reads); return Task.FromResult(composer.Holding ? (true, false) : box); }, time),
            folder, _ => { }, time, () => new DeliveryJournal(new byte[32], _ => { }, _ => { }, time: time), () => new DeliveryJournal(new byte[32], _ => { }, _ => { }),
            recovery: _ => (() => current, () => revoked))
        {
            OpenMailbox = (journal, _) =>
            {
                ledger = journal;
                var store = new MailboxStore(Path.Combine(folder, "pump"), journal, i => blobs.TryAdd(i.Request, i), blobs.ContainsKey,
                    id => blobs.Remove(id), () => 2L << 30, _ => { }, time, null);
                var ringer = new DoorbellRinger(store, journal, composer, time, _ => { }, gate, readers.Version);
                return new MailboxDelivery(() => mode, _ => agent, _ => false, readers, store, ringer, journal, _ => ++position,
                    _ => (() => current, () => revoked), _ => new HashSet<Guid>()) { Seen = _ => said };
            },
        };
        var sessions = new NoSessions();
        var pump = new DeliveryDispatchPump(lane, sessions, _ => { });
        try
        {
            var (request, sender) = (Guid.NewGuid(), new DeliverySender("peer"));
            var item = new DeliveryQueueItem(request, S, S, sender, "private words", "account",
                new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
            Assert.Equal(DeliveryOfferState.Queued, lane.Offer(request, S, sender, "private words", () => current, durable: item).State);
            await pump.WhenIdleAsync();
            var rang = Assert.Single(composer.Typed);
            Assert.True(lane.Sighting(S));
            Assert.False(lane.HasPending(S));
            var looked = reads;
            time.Advance(TimeSpan.FromSeconds(2));
            said = (taken ? rang : "someone else's prompt", ++position);
            sessions.Raise(); await pump.WhenIdleAsync();
            Assert.Equal(looked, reads);
            Assert.Equal(taken ? "ring-settled" : "ring", Assert.Single(ledger!.Rings(S)).State);
            Assert.Equal(!taken, lane.Sighting(S));
            time.Advance(TimeSpan.FromSeconds(8)); await pump.WhenIdleAsync();
            Assert.Equal(taken ? null : "doorbell-parked", lane.ReadDeferral(S)?.Reason);
            Assert.Single(composer.Typed);
        }
        finally { await pump.DisposeAsync(); }
    }
}
