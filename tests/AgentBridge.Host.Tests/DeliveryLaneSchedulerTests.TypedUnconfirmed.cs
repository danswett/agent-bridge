using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

// OPUS-MESSAGING-RELIABILITY item 3: keys went and the agent did not take the send, so the lane parks typed-unconfirmed
// even with no resume of its own, and only a fresh positive empty composer unparks it.
public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(null, null)]
    [InlineData(false, true)]
    public async Task A_typed_unconfirmed_send_parks_until_a_fresh_empty_composer_and_its_receipt_says_since_when(bool? idle, bool? empty)
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed, "typed unknown") };
        var agent = new DeliverySender("agent"); var first = Guid.NewGuid(); var second = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", agent, "first", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        var recordedAt = f.Journal.Find(first)!.RecordedAt;
        f.DispatchResult = new(AnswerOutcome.Delivered);
        f.Scheduler.Offer(second, "target", agent, "second", () => true);
        Assert.True(f.Scheduler.CanResume("target"));
        var deferral = f.Scheduler.ReadDeferral("target")!;
        // The fleet wire admits only LaneErrors' closed reasons; the local reason keeps the precise cause.
        Assert.Equal(("typed-unconfirmed", "composer-unverified"), (deferral.Reason, deferral.LaneError));
        var receipt = f.Scheduler.Query(first, "target", agent);
        Assert.Equal(DeliveryOfferState.Unconfirmed, receipt.State);
        Assert.Equal($"unconfirmed: typed-unconfirmed since {recordedAt:O}; typed unknown", receipt.Reason);

        // An empty box read no later than the park may predate the agent's echo of the keys: it never unparks.
        Assert.Equal(LaneResult.Waiting, await f.Next());
        f.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Equal(LaneResult.Waiting, await f.Next());
        f.Screen = (idle, empty);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        var unparks = empty == true;
        Assert.Equal(unparks ? LaneResult.HandedOff : LaneResult.Waiting, await f.Next());
        Assert.Equal(1, f.Dispatches);
        Assert.Equal(!unparks, f.Scheduler.CanResume("target"));
        if (!unparks)
        {
            Assert.Equal(("typed-unconfirmed", "composer-unverified"), (f.Scheduler.ReadDeferral("target")!.Reason, f.Scheduler.ReadDeferral("target")!.LaneError));
            return;
        }
        f.Screen = (true, true);
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        Assert.Equal(2, f.Dispatches);
        Assert.Equal(DeliveryOfferState.Delivered, f.Scheduler.Query(second, "target", agent).State);
        Assert.Equal($"unconfirmed: typed-unconfirmed since {recordedAt:O}; typed unknown", f.Scheduler.Query(first, "target", agent).Reason);
    }

    // Owner (Dec 14): a parked send whose box has held text at an idle prompt for ten minutes is a stuck box, logged once and flagged.
    [Fact]
    public async Task A_parked_send_behind_a_box_holding_text_for_ten_minutes_flags_a_stuck_box_once()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Unconfirmed, "typed unknown") };
        f.Scheduler.Offer(Guid.NewGuid(), "target", new DeliverySender("agent"), "first", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        f.Screen = (true, false);
        Assert.Equal(LaneResult.Waiting, await f.Next());
        f.Clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Empty(f.Flags);
        f.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(LaneResult.Waiting, await f.Next());
        Assert.Equal(LaneResult.Waiting, await f.Next()); // the flag goes out at the next pass, outside the lock
        Assert.Single(f.Logs, l => l.StartsWith("typed stuck: session=target reason=typed-unconfirmed pending=1 ", StringComparison.Ordinal));
        Assert.Contains("input box stuck", Assert.Single(f.Flags).Text);
    }

    [Fact]
    public async Task An_unconfirmed_send_that_proves_no_key_went_does_not_park()
    {
        using var f = new Fake(dispatch: true)
        { DispatchResult = new(AnswerOutcome.Unconfirmed, "refused before keys") { KeyDisposition = ReplyKeyDisposition.NoKeysSent } };
        var agent = new DeliverySender("agent"); var first = Guid.NewGuid();
        f.Scheduler.Offer(first, "target", agent, "first", () => true);
        Assert.Equal(LaneResult.Unconfirmed, await f.Next());
        Assert.False(f.Scheduler.CanResume("target"));
        Assert.Equal("refused before keys", f.Scheduler.Query(first, "target", agent).Reason);
    }
}
