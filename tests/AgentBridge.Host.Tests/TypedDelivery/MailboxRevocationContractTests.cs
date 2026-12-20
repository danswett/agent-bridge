using AgentBridge.Host;
using AgentBridge.Protocol;
using Xunit;

public sealed partial class MailboxDeliveryTests
{
    [Theory, InlineData(false, false), InlineData(true, false), InlineData(true, true)]
    public void TypedDelivery_A_mailbox_read_racing_dispatch_cannot_clear_revocation_of_direct_or_migrated_typed_work(bool migrate, bool restore)
    {
        mode = migrate ? MessageDeliverySettings.Off : MessageDeliverySettings.All;
        var rig = Open(); var (id, revoked, stalled) = (Guid.NewGuid(), false, -1);
        using var entered = new ManualResetEventSlim(); using var release = new ManualResetEventSlim();
        bool Probe()
        {
            var seen = Volatile.Read(ref revoked);
            if (Environment.CurrentManagedThreadId == stalled) { entered.Set(); if (!release.Wait(TimeSpan.FromSeconds(10))) { throw new TimeoutException(); } }
            return seen;
        }
        var sender = new DeliverySender("peer", Owner: false);
        var item = new DeliveryQueueItem(id, S, S, sender, "private words", "account", new(42, new DateTimeOffset(target.StartedAt, TimeSpan.Zero)), time.GetUtcNow());
        Assert.Equal(migrate ? DeliveryOfferState.Pending : DeliveryOfferState.Queued,
            rig.Lane.Offer(id, S, sender, item.Body, () => true, Probe, durable: item).State);
        if (restore)
        {
            rig = Open(from: rig, sub: "restored");
            rig.Lane.Restore([item], _ => (() => true, Probe));
        }
        if (migrate)
        {
            Assert.Equal(1, rig.Lane.MigrateToMailbox(S, rig.Store, _ => item));
            Assert.Empty(rig.Journal.PendingRecords(S));
        }
        Assert.True(rig.Mail!.Readable(id, () => false));
        Exception? failed = null; var readable = true;
        var reader = new Thread(() => { try { readable = rig.Mail.Readable(id, () => true); } catch (Exception e) { failed = e; } });
        stalled = reader.ManagedThreadId; reader.Start();
        try
        {
            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Volatile.Write(ref revoked, true);
            Assert.False(rig.Mail.Authorized(S));
            Volatile.Write(ref revoked, false);
        }
        finally { release.Set(); Assert.True(reader.Join(TimeSpan.FromSeconds(10))); }
        Assert.Null(failed); Assert.False(readable);
        Assert.False(rig.Mail.Readable(id, () => true));
        Assert.Equal("revoked", Assert.Single(rig.Journal.Mailbox(S)).Reason);
        Assert.Empty(typed); Assert.Empty(composer.Typed);
    }
}
