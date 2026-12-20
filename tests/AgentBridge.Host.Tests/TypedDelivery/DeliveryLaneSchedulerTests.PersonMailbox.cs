using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxActivationTests
{
    [Theory]
    [InlineData("mailbox"), InlineData("unproven"), InlineData("off"), InlineData("unwired"), InlineData("refused")]
    public async Task TypedDelivery_Mailing_runs_once_before_filing_and_never_for_a_typed_route_or_refusal(string route)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        mode = route == "off" ? MessageDeliverySettings.Off : MessageDeliverySettings.All;
        var (lane, pump) = Open(reader: route != "unproven", mailbox: route != "unwired", held: true);
        using var owned = lane; await using var pumping = pump;
        var scheduler = lane.Resolve().Scheduler!;
        var item = new DeliveryQueueItem(Guid.NewGuid(), S, S, new("peer"), "body", "account", source.Process!, time.GetUtcNow());
        var calls = 0;
        void Mailing() { calls++; Assert.Empty(journal!.Mailbox(S)); }
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var status = scheduler.Offer(item.Request, S, item.Sender, item.Body, () => route != "refused", durable: item, mailing: Mailing);
            Assert.Equal(route == "refused" ? DeliveryOfferState.Refused : DeliveryOfferState.Queued, status.State);
            Assert.Equal(route == "mailbox" ? 1 : 0, calls);
        }
        Assert.Equal(route == "mailbox" ? 1 : 0, journal!.Mailbox(S).Length);
        Assert.Empty(typed.Sent); Assert.Empty(console.Sent);
    }
}

public sealed partial class DeliveryLaneSchedulerTests
{
    [Theory]
    [InlineData(null), InlineData(true), InlineData(false)]
    public Task TypedDelivery_Typed_recovery_can_be_disabled_without_changing_the_default_durable_acceptance(bool? recover) =>
        !OperatingSystem.IsWindows() ? Task.CompletedTask : InQueueFolder("person-typed-recovery", store =>
        {
            using var f = new Fake(dispatch: true, store: store);
            var item = Saved(Guid.NewGuid(), "body", new("person", Owner: true));
            var status = recover is { } enabled
                ? f.Scheduler.Offer(item.Request, item.Target, item.Sender, item.Body, () => true, durable: item, recoverTyped: enabled)
                : f.Scheduler.Offer(item.Request, item.Target, item.Sender, item.Body, () => true, durable: item);
            Assert.Equal(recover == false ? DeliveryOfferState.Pending : DeliveryOfferState.Queued, status.State);
            Assert.Equal(status.State, f.Scheduler.Query(item.Request, item.Target, item.Sender).State);
            Assert.Equal(recover != false, store.Exists(item.Request));
            Assert.Equal(recover == false ? null : item, store.TryLoad(item.Request));
            Assert.Single(f.Journal.PendingRecords(item.Target));
            return Task.CompletedTask;
        });
}
