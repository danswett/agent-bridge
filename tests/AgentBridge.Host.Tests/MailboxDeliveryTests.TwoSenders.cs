using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    // #1323 on the mailbox route (the lane's typed-route proof is DeliveryLaneSchedulerTests' two-senders test): two senders racing to one
    // session each get their own filed entry, bound to their own id, sender and body; a retry files nothing; a reused id is refused by name.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_senders_racing_to_one_mailbox_never_swap_or_lose_a_message(bool restart)
    {
        var rig = Open();
        DeliveryQueueItem Item(string sender, string body) => new(Guid.NewGuid(), S, S, new DeliverySender(sender), body, "account",
            new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        DeliveryOfferStatus Send(Rig r, DeliveryQueueItem m, DeliverySender? who = null, string? body = null) =>
            r.Lane.Offer(m.Request, S, who ?? m.Sender, body ?? m.Body, () => current,
                durable: who is null && body is null ? m : m with { Sender = who ?? m.Sender, Body = body ?? m.Body });
        DeliveryQueueItem[] messages = [Item("sender-a", "first sender payload"), Item("sender-b", "second sender payload")];
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = messages.Select(m => Task.Run(async () => { await start.Task; return Send(rig, m); })).ToArray();
        start.SetResult();
        Assert.All(await Task.WhenAll(offers).WaitAsync(TimeSpan.FromSeconds(5)), s => Assert.Equal(DeliveryOfferState.Queued, s.State));

        var r = restart ? Open(from: rig) : rig;
        void Filed()
        {
            var entries = r.Journal.Mailbox(S).ToArray();
            Assert.Equal(2, entries.Length);
            Assert.Equal(new long[] { 1, 2 }, entries.Select(e => e.M).Order().ToArray());
            Assert.All(messages, m =>
            {
                var entry = Assert.Single(entries, e => e.Id == m.Request);
                Assert.Equal("agent", entry.Class);
                Assert.Equal(m.Sender.From, entry.Accepted.Header.From);
                Assert.True(r.Journal.MatchesOffer(entry.Accepted, m.Body));
                Assert.Equal(m.Sender, r.Blobs[m.Request].Sender);
                Assert.Equal(m.Body, r.Blobs[m.Request].Body);
            });
        }
        Filed();
        Assert.All(messages, m => Assert.Equal(DeliveryOfferState.Queued, Send(r, m).State));
        var reused = Send(r, messages[0], who: messages[1].Sender);
        Assert.Equal((DeliveryOfferState.Refused, "requestReused"), (reused.State, reused.Code));
        var swapped = Send(r, messages[0], body: messages[1].Body);
        Assert.Equal((DeliveryOfferState.Refused, "requestReused"), (swapped.State, swapped.Code));
        Filed();
        Assert.Empty(composer.Typed);
        Assert.Empty(typed);
    }
}
