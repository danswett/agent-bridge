using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// OPUS-MESSAGING-RELIABILITY item 6: a durable offer is accepted, not stuck, the moment it is queued; once it has waited
// more than 30 s the receipt names the lane's reason and since when, so a real stall reads differently from an idle target.
public sealed partial class DeliveryLaneSchedulerTests
{
    static async Task InQueueFolder(string name, Func<DeliveryQueueStore, Task> run)
    {
        var folder = Path.Combine(Path.GetTempPath(), $"ab-{name}-" + Guid.NewGuid().ToString("N"));
        try { await run(new DeliveryQueueStore(folder)); }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public Task An_offer_to_an_idle_target_reads_accepted_typing_at_next_safe_point_with_no_deferral() =>
        !OperatingSystem.IsWindows() ? Task.CompletedTask : InQueueFolder("queued-idle", async store =>
        {
            using var f = new Fake(dispatch: true, store: store);
            var saved = Saved(Guid.NewGuid(), "hello", new("agent"));
            var status = f.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved);
            Assert.Equal((DeliveryOfferState.Queued, "accepted; typing at next safe point"), (status.State, status.Reason));
            Assert.False(status.Overdue);
            Assert.Null(status.Deferral);
            Assert.Equal(LaneResult.HandedOff, await f.Next());
            Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
        });

    [Theory]
    [InlineData(false, true, "busy")]
    [InlineData(true, false, "composerNotEmpty")]
    [InlineData(null, null, "screenUnreadable")]
    public Task A_queued_item_older_than_30_seconds_names_the_lane_deferral_and_since_when(bool? idle, bool? empty, string reason) =>
        !OperatingSystem.IsWindows() ? Task.CompletedTask : InQueueFolder("queued-deferred", async store =>
        {
            using var f = new Fake(dispatch: true, store: store) { Screen = (idle, empty) };
            var saved = Saved(Guid.NewGuid(), "hello", new("agent"));
            f.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved);
            Assert.Equal(LaneResult.Waiting, await f.Next());
            var since = f.Clock.GetUtcNow();
            await f.ObservingFor(TimeSpan.FromSeconds(30));
            var young = f.Scheduler.Query(saved.Request, saved.Target, saved.Sender);
            Assert.Equal((DeliveryOfferState.Queued, false, null), (young.State, young.Overdue, young.Deferral));
            await f.ObservingFor(TimeSpan.FromSeconds(1));
            var old = f.Scheduler.Query(saved.Request, saved.Target, saved.Sender);
            Assert.Equal((DeliveryOfferState.Queued, "accepted; typing at next safe point", true), (old.State, old.Reason, old.Overdue));
            Assert.Equal(new DeliveryDeferral(reason, since), old.Deferral);
            Assert.Empty(f.Sent);
        });

    [Fact]
    public Task A_queued_item_behind_a_parked_lane_names_lane_parked_since_the_park() =>
        !OperatingSystem.IsWindows() ? Task.CompletedTask : InQueueFolder("queued-parked", async store =>
        {
            using var f = new Fake(dispatch: true, store: store) { DispatchResult = new(AnswerOutcome.Unconfirmed, "typed unknown") };
            var agent = new DeliverySender("agent");
            f.Scheduler.Offer(Guid.NewGuid(), "target", agent, "first", () => true);
            Assert.Equal(LaneResult.Unconfirmed, await f.Next());
            var parkedAt = f.Clock.GetUtcNow();
            var saved = Saved(Guid.NewGuid(), "second", agent);
            f.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved);
            f.Screen = (true, false);
            await f.ObservingFor(TimeSpan.FromSeconds(31));
            Assert.True(f.Scheduler.CanResume("target"));
            Assert.Equal(new DeliveryDeferral("lane-parked", parkedAt), f.Scheduler.Query(saved.Request, saved.Target, saved.Sender).Deferral);
        });

    // R7: a draft holding the lane two minutes reads held, for the waiting send and a new one, not "accepted"; an empty box clears it.
    [Fact]
    public Task A_lane_held_two_minutes_by_a_draft_reads_held_input_box_not_empty_to_its_senders() =>
        !OperatingSystem.IsWindows() ? Task.CompletedTask : InQueueFolder("queued-held", async store =>
        {
            using var f = new Fake(dispatch: true, store: store) { Screen = (true, false) };
            var first = Saved(Guid.NewGuid(), "hello", new("agent"));
            f.Scheduler.Offer(first.Request, first.Target, first.Sender, first.Body, () => true, durable: first);
            Assert.Equal(LaneResult.Waiting, await f.Next());
            await f.ObservingFor(TimeSpan.FromSeconds(110));
            Assert.Equal("accepted; typing at next safe point", f.Scheduler.Query(first.Request, first.Target, first.Sender).Reason);
            await f.ObservingFor(TimeSpan.FromSeconds(15));
            Assert.Equal((DeliveryOfferState.Queued, "held: input box not empty"), (f.Scheduler.Query(first.Request, first.Target, first.Sender) is var held ? (held.State, held.Reason) : default));
            var next = Saved(Guid.NewGuid(), "again", new("agent"));
            Assert.Equal("held: input box not empty", f.Scheduler.Offer(next.Request, next.Target, next.Sender, next.Body, () => true, durable: next).Reason);
            f.Screen = (true, true);
            Assert.Equal(LaneResult.HandedOff, await f.Next());
            Assert.NotEqual("held: input box not empty", f.Scheduler.Query(next.Request, next.Target, next.Sender).Reason);
        });

    // #9085: a target the host cannot type into (an elevated helper) never reads "accepted"; its senders see why, and since when.
    [Fact]
    public Task A_target_that_refuses_input_reads_held_with_the_reason_and_takes_its_queue_once_it_accepts() =>
        !OperatingSystem.IsWindows() ? Task.CompletedTask : InQueueFolder("queued-refusing", async store =>
        {
            const string why = "the session runs as administrator, and the host does not type into elevated sessions";
            using var f = new Fake(dispatch: true, store: store) { Refusal = why };
            var since = f.Clock.GetUtcNow();
            var saved = Saved(Guid.NewGuid(), "hello", new("agent"));
            var status = f.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved);
            Assert.Equal((DeliveryOfferState.Queued, $"held: {why}"), (status.State, status.Reason));
            Assert.Equal(LaneResult.Waiting, await f.Next());
            Assert.Equal(0, f.Dispatches);
            await f.ObservingFor(TimeSpan.FromSeconds(31));
            var old = f.Scheduler.Query(saved.Request, saved.Target, saved.Sender);
            Assert.Equal((DeliveryOfferState.Queued, $"held: {why}", true), (old.State, old.Reason, old.Overdue));
            Assert.Equal(new DeliveryDeferral("targetRefusesInput", since), old.Deferral);
            f.Refusal = null;
            Assert.Equal(LaneResult.HandedOff, await f.Next());
            Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
        });

    // A refusal that begins after enqueueing dates from when status first saw it, not the enqueue time, and a later dispatch pass does not
    // move it; once a query sees the target accept again, the next refusal starts afresh.
    [Fact]
    public Task A_refusal_first_seen_by_a_query_dates_from_that_query() =>
        !OperatingSystem.IsWindows() ? Task.CompletedTask : InQueueFolder("queued-refusal-start", async store =>
        {
            using var f = new Fake(dispatch: true, store: store);
            var saved = Saved(Guid.NewGuid(), "hello", new("agent"));
            Assert.Equal(DeliveryOfferState.Queued, f.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved).State);
            f.Clock.Advance(TimeSpan.FromSeconds(10));
            f.Refusal = "elevated";
            var seen = f.Clock.GetUtcNow();
            Assert.Equal("held: elevated", f.Scheduler.Query(saved.Request, saved.Target, saved.Sender).Reason);
            f.Clock.Advance(TimeSpan.FromSeconds(25));
            Assert.Equal(LaneResult.Waiting, await f.Next());
            Assert.Equal(new DeliveryDeferral("targetRefusesInput", seen), f.Scheduler.Query(saved.Request, saved.Target, saved.Sender).Deferral);
            f.Refusal = null;
            Assert.Equal(DeliveryLaneScheduler.QueuedText, f.Scheduler.Query(saved.Request, saved.Target, saved.Sender).Reason);
            f.Clock.Advance(TimeSpan.FromSeconds(5));
            f.Refusal = "elevated";
            var again = f.Clock.GetUtcNow();
            Assert.Equal(new DeliveryDeferral("targetRefusesInput", again), f.Scheduler.Query(saved.Request, saved.Target, saved.Sender).Deferral);
        });

    [Fact]
    public void An_overdue_memory_only_item_with_no_observed_cause_carries_no_deferral()
    {
        using var f = new Fake(dispatch: true);
        var id = Guid.NewGuid();
        f.Scheduler.Offer(id, "target", new("agent"), "hello", () => true);
        f.Clock.Advance(TimeSpan.FromSeconds(31));
        var status = f.Scheduler.Query(id, "target", new("agent"));
        Assert.Equal((DeliveryOfferState.Pending, "Memory only; not durable acceptance.", true), (status.State, status.Reason, status.Overdue));
        Assert.Null(status.Deferral);
    }
}
