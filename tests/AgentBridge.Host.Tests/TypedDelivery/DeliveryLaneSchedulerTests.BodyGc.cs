using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Xunit;

// #6428: a delivered typed message's protected body is removed once the journal holds its terminal record.
public sealed partial class DeliveryLaneSchedulerTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-body-gc-" + Guid.NewGuid().ToString("N"));
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    static string[] Bins(string folder) =>
        Directory.GetFiles(Path.Combine(folder, "delivery-queue"), "*.bin").Select(Path.GetFileNameWithoutExtension).ToArray()!;

    [Theory]
    [InlineData(false, "signed"), InlineData(true, "signed")]
    [InlineData(false, "legacy"), InlineData(true, "legacy"), InlineData(true, "unsigned-terminal")]
    public async Task TypedDelivery_Restart_reconciles_possible_sends_before_recovering_marked_work_or_collecting_orphans(bool deliveredBodyPresent, string history)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var store = new DeliveryQueueStore(folder);
        var sender = new DeliverySender("user");
        var delivered = Saved(Guid.NewGuid(), "first", sender);
        var pending = Saved(Guid.NewGuid(), "second", sender);
        // Saved at UnixEpoch, so past the 7 days a never-routed body is kept for a relay re-offer (S8).
        var orphan = Saved(Guid.NewGuid(), "never journaled", sender);
        using var original = new Fake(dispatch: true, store: store);
        foreach (var item in new[] { delivered, pending })
        { Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(item.Request, item.Target, item.Sender, item.Body, () => true, durable: item).State); }
        Assert.Equal(LaneResult.HandedOff, await original.Next());
        Assert.Equal(delivered.Request.ToString(), Assert.Single(original.Sent).Id);
        Assert.False(store.Exists(delivered.Request));
        Assert.Equal(DeliveryOfferState.Delivered, original.Scheduler.Query(delivered.Request, delivered.Target, sender).State);
        original.Journal.ReserveHandoff(pending.Target, Assert.Single(original.Journal.PendingRecords()).Header, pending.Body, 'q', marked: true);
        if (deliveredBodyPresent) { Assert.True(store.Save(delivered)); }
        Assert.True(store.Save(orphan));
        Assert.Equal(deliveredBodyPresent ? 3 : 2, Bins(folder).Length);
        var unsignedTerminal = history == "unsigned-terminal";
        // A legacy handoff without replay identity keeps its body: only that body reconciles it at the next restart.
        var keepDelivered = unsignedTerminal || history == "legacy" && deliveredBodyPresent;
        var latest = new CountingLatest();
        using var restarted = new Fake(original.Records.Select(r => history switch
        {
            "legacy" => r with { ReplayHmac = null },
            "unsigned-terminal" when r.State == "delivered" => r with { TerminalHmac = null },
            _ => r,
        }), dispatch: true, store: store, latest: latest);
        latest.Scans = 0;
        restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
        Assert.InRange(latest.Scans, 1, 2);
        Assert.Equal(unsignedTerminal ? 3 : deliveredBodyPresent && !keepDelivered ? 1 : 2, Bins(folder).Length);
        Assert.Equal(unsignedTerminal || !deliveredBodyPresent, store.Exists(orphan.Request));
        Assert.Equal(unsignedTerminal ? DeliveryOfferState.Unconfirmed : DeliveryOfferState.Delivered, restarted.Scheduler.Query(delivered.Request, delivered.Target, sender).State);
        Assert.Equal(unsignedTerminal ? DeliveryOfferState.Unconfirmed : DeliveryOfferState.Delivered,
            restarted.Scheduler.Offer(delivered.Request, delivered.Target, sender, delivered.Body, () => true, durable: delivered).State);
        var recover = history != "legacy" || deliveredBodyPresent;
        Assert.Equal(recover ? DeliveryOfferState.Queued : DeliveryOfferState.Unconfirmed, restarted.Scheduler.Query(pending.Request, pending.Target, sender).State);
        Assert.Equal(recover ? LaneResult.HandedOff : LaneResult.Waiting, await restarted.Next());
        Assert.Equal(recover ? [pending.Request.ToString()] : Array.Empty<string>(), restarted.Sent.Select(h => h.Id));
        Assert.Equal(LaneResult.Waiting, await restarted.Next());
        Assert.Equal(new[] { delivered, pending, orphan }.Where(i => i == delivered && keepDelivered ||
            i == pending && !recover || i == orphan && (unsignedTerminal || !deliveredBodyPresent))
            .Select(i => i.Request.ToString("N")).Order(), Bins(folder).Order());
    }

    [Theory]
    [InlineData("direct", false)]
    [InlineData("direct", true)]
    [InlineData("parked", false)]
    [InlineData("parked", true)]
    [InlineData("watched", false)]
    [InlineData("watched", true)]
    public async Task TypedDelivery_A_payload_is_collected_only_after_its_terminal_write_succeeds(string path, bool fail)
    {
        if (!OperatingSystem.IsWindows()) { return; }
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

    [Fact]
    public async Task TypedDelivery_A_failed_orphan_delete_never_collects_the_same_UUID_readmitted_while_busy()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var store = new DeliveryQueueStore(folder);
        var saved = Saved(Guid.NewGuid(), "readmitted body", new("user"));
        Assert.True(store.Save(saved));
        using var original = new Fake([], dispatch: true, store: store) { Screen = (false, true) };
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
    [InlineData("priority-uuid")]
    public async Task TypedDelivery_Restart_keeps_unmatched_payloads_when_pending_history_cannot_be_authenticated(string damage)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var store = new DeliveryQueueStore(folder);
        var saved = Saved(Guid.NewGuid(), "undelivered body", new("user"));
        using var original = new Fake(dispatch: true, store: store);
        if (damage == "priority-uuid") { original.Grant(); }
        Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender,
            saved.Body, () => true, durable: saved).State);
        var record = original.Records.Single(r => r.State == "enqueued");
        var damaged = damage switch
        {
            "uuid" => record with { Header = record.Header with { Id = Guid.NewGuid().ToString("D") } },
            "target" => record with { Session = "changed" },
            "sender" => record with { Header = record.Header with { From = "agent:changed" } },
            "priority-uuid" => record with { Header = record.Header with { Id = Guid.NewGuid().ToString("D") }, PriorityReason = "damaged" },
            _ => record with { Hmac = Convert.ToBase64String(new byte[32]) },
        };
        using var restarted = new Fake(original.Records.Where(r => r != record).Append(damaged), dispatch: true, store: store);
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

    [Fact]
    public void TypedDelivery_Overwritten_or_suppressed_damaged_UUID_history_never_makes_the_original_body_an_orphan()
    {
        if (!OperatingSystem.IsWindows()) { return; }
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

    [Theory]
    [InlineData("dropped", false, true)]
    [InlineData("unsigned-dropped", false, false)]
    [InlineData("unsigned-dropped", true, true)]
    [InlineData("handoff", false, false)]
    [InlineData("handoff", true, true)]
    [InlineData("legacy-handoff", true, false)]
    [InlineData("forged-dropped", true, false)]
    public async Task TypedDelivery_Restart_collects_a_body_the_journal_is_done_with_but_keeps_legacy_replay_evidence(string history, bool aged, bool collected)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var store = new DeliveryQueueStore(folder);
        var saved = Saved(Guid.NewGuid(), "finished body", new("user"));
        using var original = new Fake(dispatch: true, store: store);
        Assert.Equal(DeliveryOfferState.Queued, original.Scheduler.Offer(saved.Request, saved.Target, saved.Sender,
            saved.Body, () => true, durable: saved).State);
        var header = Assert.Single(original.Journal.PendingRecords()).Header;
        if (history is "dropped" or "unsigned-dropped")
        { original.Journal.Write(saved.Target, header, saved.Body, DeliveryState.Dropped, reason: "test"); }
        else if (history != "forged-dropped") { original.Journal.ReserveHandoff(saved.Target, header, saved.Body, 'q'); }
        Assert.True(store.Exists(saved.Request));
        using var restarted = new Fake(original.Records.Select(r => history switch
        {
            "unsigned-dropped" when r.State == "dropped" => r with { TerminalHmac = null },
            "forged-dropped" => r with { State = "dropped" },
            "legacy-handoff" => r with { ReplayHmac = null },
            _ => r,
        }), dispatch: true, store: store);
        if (aged) { restarted.Clock.SetUtcNow(DateTimeOffset.UtcNow.AddDays(8)); }
        restarted.Scheduler.Restore(store.ReadAll(Assert.Fail), _ => (() => true, () => false));
        Assert.False(restarted.Journal.Uncertain);
        Assert.Equal(!collected, store.Exists(saved.Request));
        Assert.NotEqual(DeliveryOfferState.Queued, restarted.Scheduler.Query(saved.Request, saved.Target, saved.Sender).State);
        Assert.Equal(LaneResult.Waiting, await restarted.Next());
        Assert.Empty(restarted.Sent);
    }

}
