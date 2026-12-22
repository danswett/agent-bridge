using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class DeliveryLaneSchedulerTests
{
    // #7953 P2: mail accepted for a console would be dropped as target-ended once it exits to headless, so the conversion is refused while
    // any waits; counted empty, the session is held, and an offer meanwhile is refused busy with no record, so its retry is admitted after.
    [Fact]
    public async Task A_conversion_to_headless_is_refused_while_console_mail_waits_and_holds_new_mail_off_once_it_proceeds()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Delivered) };
        var agent = new DeliverySender("agent");
        f.Scheduler.Offer(Guid.NewGuid(), "target", agent, "first words", () => true);

        Assert.Equal(("the session still has 1 message(s) waiting for its console; try again once they are delivered", null),
            f.Scheduler.HoldForHeadless("target"));
        Assert.Equal(LaneResult.HandedOff, await f.Next());
        var (refusal, hold) = f.Scheduler.HoldForHeadless("target");
        Assert.Null(refusal);
        Assert.NotNull(hold);

        var during = Guid.NewGuid();
        var refused = f.Scheduler.Offer(during, "target", agent, "during", () => true);
        Assert.Equal((DeliveryOfferState.Refused, "busy"), (refused.State, refused.Code));
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(Guid.NewGuid(), "other", agent, "elsewhere", () => true).State);
        hold!.Dispose();
        Assert.Equal(DeliveryOfferState.Pending, f.Scheduler.Offer(during, "target", agent, "during", () => true).State);
    }

    // #8082 review: a damaged mailbox replays its entries as held, not mailboxed, so they would count zero; damaged history is unreadable.
    [Fact]
    public void A_conversion_to_headless_is_refused_while_mailbox_history_is_damaged()
    {
        var lines = new List<byte[]>();
        var item = new DeliveryQueueItem(Guid.NewGuid(), "target", "target", new("peer"), "words", "account",
            new(42, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);
        using (var first = new DeliveryJournal(new byte[32], lines.Add, _ => { })) { first.Mailboxed(item, "agent", "normal", 100); }
        var forged = System.Text.Json.JsonSerializer.Deserialize<DeliveryJournalRecord>(System.Text.Encoding.UTF8.GetString(lines[0])
            .Replace(item.Request.ToString("D"), Guid.NewGuid().ToString("D")), ProtocolJson.Options)!;
        using var f = new Fake([forged]);
        Assert.True(f.Journal.MailboxDamaged);
        Assert.Equal(("the session's waiting console mail could not be read; try again later", null), f.Scheduler.HoldForHeadless("target"));
    }

    // #8082 review: a handoff in flight has left the queue and the journal's pending set, so it counts zero; it is refused until it settles.
    [Fact]
    public async Task A_conversion_to_headless_is_refused_while_a_handoff_is_in_flight()
    {
        using var f = new Fake(dispatch: true) { DispatchResult = new(AnswerOutcome.Delivered) };
        var typing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        f.Sending = () => { entered.TrySetResult(); return typing.Task; };
        f.Scheduler.Offer(Guid.NewGuid(), "target", new DeliverySender("agent"), "words", () => true);
        var next = f.Next();
        await entered.Task;
        Assert.Equal(("the session is delivering to its console; try again once it settles", null), f.Scheduler.HoldForHeadless("target"));
        typing.SetResult();
        Assert.Equal(LaneResult.HandedOff, await next);
        var (refusal, hold) = f.Scheduler.HoldForHeadless("target");
        Assert.Null(refusal);
        hold!.Dispose();
    }
}