using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// #6428: a delivered typed message's protected body is removed once the journal holds its terminal record.
public sealed partial class DeliveryLaneSchedulerTests
{
    static string[] Bins(string folder) =>
        Directory.GetFiles(Path.Combine(folder, "delivery-queue"), "*.bin").Select(Path.GetFileNameWithoutExtension).ToArray()!;

    [Fact]
    public async Task A_delivered_payload_is_removed_and_its_retry_still_answers_delivered_after_restart()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            var saved = Saved(Guid.NewGuid(), "delivered body", new("user"));
            using var original = new Fake(dispatch: true, store: store);
            Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved).State);
            Assert.Single(Bins(folder));
            Assert.Equal(LaneResult.HandedOff, await original.Next());
            Assert.Empty(Bins(folder));
            Assert.Equal(DeliveryOfferState.Delivered, original.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
            using var restarted = new Fake(original.Records, dispatch: true, store: store);
            restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.Equal(DeliveryOfferState.Delivered, restarted.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved).State);
            Assert.Empty(Bins(folder));
            Assert.Equal(LaneResult.Waiting, await restarted.Next());
            Assert.Empty(restarted.Sent);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public async Task Restart_collects_orphaned_and_delivered_payloads_and_keeps_pending_ones()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-restart-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            var sender = new DeliverySender("user");
            var delivered = Saved(Guid.NewGuid(), "first", sender);
            var pending = Saved(Guid.NewGuid(), "second", sender);
            var orphan = Saved(Guid.NewGuid(), "never journaled", sender);
            using var original = new Fake(dispatch: true, store: store);
            foreach (var item in new[] { delivered, pending })
            { Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(item.Request, item.Target, item.Sender, item.Body, () => true, durable: item).State); }
            Assert.Equal(LaneResult.HandedOff, await original.Next());
            Assert.Equal(delivered.Request.ToString(), Assert.Single(original.Sent).Id);
            // A body left by an earlier build, and one saved by an offer that crashed before its journal append.
            Assert.True(store.Save(delivered));
            Assert.True(store.Save(orphan));
            Assert.Equal(3, Bins(folder).Length);
            using var restarted = new Fake(original.Records, dispatch: true, store: store);
            restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.Equal([pending.Request.ToString("N")], Bins(folder));
            Assert.Equal(DeliveryOfferState.Delivered, restarted.Scheduler.Query(delivered.Request, delivered.Target, sender).State);
            Assert.Equal(DeliveryOfferState.Queued, restarted.Scheduler.Query(pending.Request, pending.Target, sender).State);
            Assert.Equal(LaneResult.HandedOff, await restarted.Next());
            Assert.Equal(pending.Request.ToString(), Assert.Single(restarted.Sent).Id);
            Assert.Empty(Bins(folder));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public async Task A_failed_orphan_delete_never_collects_the_same_UUID_readmitted_while_busy()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-readmit-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            var saved = Saved(Guid.NewGuid(), "readmitted body", new("user"));
            Assert.True(store.Save(saved));
            using var original = new Fake(dispatch: true, store: store) { Screen = (false, true) };
            var file = Assert.Single(Directory.GetFiles(Path.Combine(folder, "delivery-queue"), "*.bin"));
            using (var held = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Throws<IOException>(() => store.Remove(saved.Request));
                original.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
                Assert.True(store.Exists(saved.Request));
                Assert.Empty(original.Scheduler.PendingTargets());
            }
            Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender,
                saved.Body, () => true, durable: saved).State);
            Assert.Equal(LaneResult.Waiting, await original.Next());
            Assert.Equal("busy", original.Scheduler.ReadDeferral(saved.Target)!.Reason);
            Assert.Empty(original.Sent);
            Assert.Equal(saved, store.TryLoad(saved.Request));
            var reopened = new DeliveryQueueStore(folder);
            using var restarted = new Fake(original.Records, dispatch: true, store: reopened);
            restarted.Scheduler.Restore(reopened.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.Equal(DeliveryOfferState.Queued, restarted.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
            Assert.Equal(LaneResult.HandedOff, await restarted.Next());
            var delivered = Assert.Single(DeliveryEnvelope.Parse(saved.Target, restarted.LastFrame!, restarted.Journal.VerifyHandoff));
            Assert.Equal(saved.Request.ToString(), delivered.Header!.Id);
            Assert.Equal(saved.Body, delivered.Text);
            Assert.Empty(Bins(folder));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    sealed class CountingLatest : Dictionary<(string, string), DeliveryJournalRecord>, IDictionary<(string, string), DeliveryJournalRecord>
    {
        public int Scans;
        ICollection<DeliveryJournalRecord> IDictionary<(string, string), DeliveryJournalRecord>.Values { get { Scans++; return base.Values; } }
    }

    [Fact]
    public async Task Restart_sweep_scans_the_journal_once_however_many_payloads_it_checks()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-scan-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            var sender = new DeliverySender("user");
            var delivered = Saved(Guid.NewGuid(), "first", sender);
            var pending = Saved(Guid.NewGuid(), "second", sender);
            using var original = new Fake(dispatch: true, store: store);
            foreach (var item in new[] { delivered, pending })
            { Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(item.Request, item.Target, item.Sender, item.Body, () => true, durable: item).State); }
            Assert.Equal(LaneResult.HandedOff, await original.Next());
            var legacy = original.Records.Where(r => r.Header.Id == delivered.Request.ToString("D") && r.State == "delivered")
                .Select(r => r with { TerminalHmac = null });
            Assert.True(store.Save(delivered));
            foreach (var n in Enumerable.Range(0, 5)) { Assert.True(store.Save(Saved(Guid.NewGuid(), "orphan " + n, sender))); }
            var latest = new CountingLatest();
            // Without TerminalHmac the delivered UUID is routed only through latest, the path that used to scan per payload.
            using var restarted = new Fake(original.Records.Where(r => r.State != "delivered").Concat(legacy), dispatch: true, store: store, latest: latest);
            latest.Scans = 0;
            restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.Equal(new[] { delivered.Request.ToString("N"), pending.Request.ToString("N") }.Order(), Bins(folder).Order());
            Assert.InRange(latest.Scans, 1, 2);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public async Task Restart_keeps_the_payload_of_a_legacy_delivered_record_without_terminal_proof()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-legacy-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            var saved = Saved(Guid.NewGuid(), "legacy body", new("user"));
            using var original = new Fake(dispatch: true, store: store);
            Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true, durable: saved).State);
            Assert.Equal(LaneResult.HandedOff, await original.Next());
            // An earlier build wrote Delivered without TerminalHmac and kept the body; replay cannot authenticate that outcome.
            Assert.True(store.Save(saved));
            using var restarted = new Fake(original.Records.Select(r => r with { TerminalHmac = null }), dispatch: true, store: store);
            restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.Equal(DeliveryOfferState.Unconfirmed, restarted.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
            Assert.Equal([saved.Request.ToString("N")], Bins(folder));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }
}
