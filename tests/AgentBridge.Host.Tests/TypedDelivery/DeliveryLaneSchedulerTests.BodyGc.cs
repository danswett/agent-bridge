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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Restart_collects_orphans_only_when_even_delivered_history_has_a_matching_body(bool deliveredBodyPresent)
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
            if (deliveredBodyPresent) { Assert.True(store.Save(delivered)); }
            Assert.True(store.Save(orphan));
            Assert.Equal(deliveredBodyPresent ? 3 : 2, Bins(folder).Length);
            using var restarted = new Fake(original.Records, dispatch: true, store: store);
            restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.Equal(deliveredBodyPresent ? 1 : 2, Bins(folder).Length);
            Assert.Equal(!deliveredBodyPresent, store.Exists(orphan.Request));
            Assert.Equal(DeliveryOfferState.Delivered, restarted.Scheduler.Query(delivered.Request, delivered.Target, sender).State);
            Assert.Equal(DeliveryOfferState.Queued, restarted.Scheduler.Query(pending.Request, pending.Target, sender).State);
            Assert.Equal(LaneResult.HandedOff, await restarted.Next());
            Assert.Equal(pending.Request.ToString(), Assert.Single(restarted.Sent).Id);
            Assert.Equal(deliveredBodyPresent ? Array.Empty<string>() : [orphan.Request.ToString("N")], Bins(folder));
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Theory]
    [InlineData("direct", false)]
    [InlineData("direct", true)]
    [InlineData("parked", false)]
    [InlineData("parked", true)]
    [InlineData("watched", false)]
    [InlineData("watched", true)]
    public async Task A_payload_is_collected_only_after_its_terminal_write_succeeds(string path, bool fail)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-terminal-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            var saved = Saved(Guid.NewGuid(), "terminal body", new("user"));
            using var f = new Fake(dispatch: true, store: store);
            var resumed = path == "watched" ? ReplyResult.ResumeWatching : ReplyResult.ResumeDelivered;
            if (path != "direct")
            { f.DispatchResult = new(AnswerOutcome.Unconfirmed) { ResumeHandoff = () => Task.FromResult<string?>(resumed) }; }
            Assert.Equal(DeliveryOfferState.Queued, f.Scheduler.Offer(saved.Request, saved.Target, saved.Sender,
                saved.Body, () => true, durable: saved).State);
            if (path != "direct")
            {
                Assert.Equal(LaneResult.Unconfirmed, await f.Next());
                Assert.Equal(saved, store.TryLoad(saved.Request));
                if (path == "watched")
                {
                    Assert.Equal(LaneResult.HandedOff, await f.Next());
                    Assert.Equal(saved, store.TryLoad(saved.Request));
                    resumed = ReplyResult.ResumeDelivered;
                }
            }
            f.FailWriteAt = fail ? f.Disk.Count + (path == "direct" ? 2 : 0) : -1;
            await f.Next();
            Assert.Equal(fail, f.Journal.Uncertain);
            Assert.Equal(fail ? saved : null, store.TryLoad(saved.Request));
            Assert.Equal(fail ? DeliveryOfferState.Unconfirmed : DeliveryOfferState.Delivered,
                f.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
            using var restarted = new Fake(f.Records, dispatch: true, store: store);
            restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.Equal(fail, store.Exists(saved.Request));
            Assert.Equal(LaneResult.Waiting, await restarted.Next());
            Assert.Empty(restarted.Sent);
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
                Assert.Contains(original.Logs, line => line.Contains("queued payload removal failed (IOException)"));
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

    [Theory]
    [InlineData("uuid")]
    [InlineData("target")]
    [InlineData("sender")]
    [InlineData("mac")]
    public async Task Restart_keeps_unmatched_payloads_when_pending_history_cannot_be_authenticated(string damage)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-damaged-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            var saved = Saved(Guid.NewGuid(), "undelivered body", new("user"));
            using var original = new Fake(dispatch: true, store: store);
            Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender,
                saved.Body, () => true, durable: saved).State);
            var record = Assert.Single(original.Records);
            var damaged = damage switch
            {
                "uuid" => record with { Header = record.Header with { Id = Guid.NewGuid().ToString("D") } },
                "target" => record with { Session = "changed" },
                "sender" => record with { Header = record.Header with { From = "agent:changed" } },
                _ => record with { Hmac = Convert.ToBase64String(new byte[32]) },
            };
            using var restarted = new Fake([damaged], dispatch: true, store: store);
            restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.False(restarted.Journal.Uncertain);
            Assert.False(restarted.Journal.MailboxDamaged);
            Assert.Empty(restarted.Scheduler.PendingTargets());
            Assert.Equal(LaneResult.Waiting, await restarted.Next());
            Assert.Empty(restarted.Sent);
            Assert.Equal(saved, store.TryLoad(saved.Request));
            using var repaired = new Fake(original.Records, dispatch: true, store: store);
            repaired.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            Assert.Equal(DeliveryOfferState.Queued, repaired.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
            Assert.Equal(LaneResult.HandedOff, await repaired.Next());
            Assert.Equal(saved.Request.ToString("D"), Assert.Single(repaired.Sent).Id);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

    [Fact]
    public void Overwritten_or_suppressed_damaged_UUID_history_never_makes_the_original_body_an_orphan()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-collision-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new DeliveryQueueStore(folder);
            var saved = Saved(Guid.NewGuid(), "undelivered body", new("user"));
            var other = Saved(Guid.NewGuid(), "intact body", new("user"));
            Assert.True(store.Save(saved)); Assert.True(store.Save(other));
            using var original = new Fake(dispatch: true);
            original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender, saved.Body, () => true);
            original.Scheduler.Offer(other.Request, other.Target, other.Sender, other.Body, () => true);
            var damaged = original.Records[0] with { Header = original.Records[0].Header with { Id = other.Request.ToString("D") } };
            var pending = original.Records[1];
            var h = original.Journal.ReserveHandoff(other.Target, pending.Header, other.Body, 'q');
            original.Journal.Write(other.Target, h, other.Body, DeliveryState.Delivered);
            foreach (var history in new[] { new[] { damaged, pending }, new[] { damaged }.Concat(original.Records.Skip(1)),
                original.Records.Skip(1).Append(damaged) })
            {
                using var replay = new Fake(history, dispatch: true, store: store);
                replay.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
                Assert.Equal(saved, store.TryLoad(saved.Request));
                Assert.Contains(replay.Logs, l => l.Contains("typed history cannot be reconciled", StringComparison.Ordinal));
            }
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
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
            var retained = Bins(folder);
            latest.Scans = 0;
            restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
            // Unverifiable typed history cannot prove that the unmatched blobs are orphans.
            Assert.Equal(retained.Order(), Bins(folder).Order());
            Assert.InRange(latest.Scans, 1, 2);
            Assert.Equal(DeliveryOfferState.Unconfirmed, restarted.Scheduler.Query(delivered.Request, delivered.Target, sender).State);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }

}
