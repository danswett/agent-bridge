using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class DeliveryBacklogTests
{
    const string Session = "target";
    static readonly DeliverySender Sender = new("user");

    sealed class Rig : IDisposable
    {
        public readonly FakeTimeProvider Clock = new();
        public readonly List<byte[]> Disk = [];
        public bool FailWrite;
        public readonly DeliveryJournal Journal;
        public readonly DeliveryLaneScheduler Scheduler;
        public Rig(IEnumerable<DeliveryJournalRecord>? records = null, DeliveryJournal? priorities = null, DeliveryQueueStore? store = null)
        {
            Journal = new(new byte[32], b => { if (FailWrite) { throw new IOException("full"); } Disk.Add(b); }, _ => { }, records);
            Scheduler = new(Journal, new DeliveryGate(Clock), _ => (false, true), (_, _, _) => throw new InvalidOperationException("read sent"),
                _ => Assert.Fail("read notified"), Clock, priorityJournal: priorities)
            { Dispatch = (_, _) => throw new InvalidOperationException("read dispatched"), QueueStore = store };
        }
        public DeliveryJournalRecord[] Records => Disk.Select(b => JsonSerializer.Deserialize<DeliveryJournalRecord>(b, ProtocolJson.Options)!).ToArray();
        public DeliveryHeader Header(string priority = "normal") => new("agent:sender", Guid.NewGuid().ToString("D"), null, Clock.GetUtcNow(), priority, 0);
        public void Dispose() => Journal.Dispose();
    }

    static DeliveryQueueItem Saved(Guid id, string body) =>
        new(id, Session, Session, Sender, body, "account", new(42, DateTimeOffset.UnixEpoch), DateTimeOffset.UnixEpoch);

    [Fact]
    public void Depth_and_oldest_age_cover_every_pending_item_in_mixed_lanes_beyond_the_first_page()
    {
        using var r = new Rig();
        var first = r.Clock.GetUtcNow();
        string? firstId = null;
        for (var i = 0; i < 27; i++)
        {
            var priority = i % 3 == 2 ? "fyi" : "normal";
            var header = r.Header(priority);
            firstId ??= header.Id;
            r.Scheduler.Enqueue(Session, header, "queued", i % 3 == 0 ? DeliveryClass.Owner : DeliveryClass.Agent);
            r.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        r.Scheduler.Enqueue("other", r.Header(), "elsewhere", DeliveryClass.Agent);
        r.Clock.Advance(TimeSpan.FromMinutes(5));

        var backlog = r.Scheduler.ReadBacklog(Session);

        Assert.Equal(20, r.Scheduler.ReadQueue(Session).Messages.Count);
        Assert.True(backlog.Available);
        Assert.Equal((27, 9, 9, 9), (backlog.Depth, backlog.Urgent, backlog.Normal, backlog.Fyi));
        Assert.Equal(first, backlog.OldestAt);
        Assert.Equal(TimeSpan.FromHours(-8), backlog.OldestAt!.Value.Offset);
        Assert.Equal(TimeSpan.FromMinutes(32), backlog.OldestAge);
        Assert.Equal(firstId, backlog.OldestId);
        Assert.Equal(r.Clock.GetUtcNow(), backlog.ObservedAt);
    }

    static DeliveryQueueItem Mail(Rig r, string body) =>
        new(Guid.NewGuid(), Session, Session, Sender, body, "account", new(42, DateTimeOffset.UnixEpoch), r.Clock.GetUtcNow());

    // #9831: unread mailbox messages are backlog too; the host's own notices are not, so a notice never feeds itself.
    [Fact]
    public void Unread_mailbox_messages_count_toward_depth_and_the_oldest_but_host_notices_do_not()
    {
        using var r = new Rig();
        var oldest = Mail(r, "first");
        Assert.True(r.Journal.Mailboxed(oldest, "agent", "urgent", 5));
        r.Clock.Advance(TimeSpan.FromMinutes(1));
        r.Scheduler.Enqueue(Session, r.Header("fyi"), "typed", DeliveryClass.Agent);
        for (var i = 0; i < 14; i++)
        {
            Assert.True(r.Journal.Mailboxed(Mail(r, "m" + i), "agent", "normal", 2));
            r.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        Assert.True(r.Journal.Mailboxed(Mail(r, "notice"), "system", "normal", 6));
        r.Clock.Advance(TimeSpan.FromMinutes(10));

        var backlog = r.Scheduler.ReadBacklog(Session);

        Assert.True(backlog.Available);
        Assert.Equal((16, 1, 14, 1), (backlog.Depth, backlog.Urgent, backlog.Normal, backlog.Fyi));
        Assert.Equal(oldest.At, backlog.OldestAt);
        Assert.Equal(TimeSpan.FromMinutes(25), backlog.OldestAge);
        Assert.Equal(oldest.Request.ToString("D"), backlog.OldestId);
    }

    // #9831: a session the backlog notice cannot reach (no mailbox here) is not measured for one.
    [Fact]
    public void A_recipient_a_backlog_notice_cannot_reach_is_not_measured()
    {
        using var r = new Rig();
        r.Scheduler.Enqueue(Session, r.Header(), "typed", DeliveryClass.Agent);

        var backlog = r.Scheduler.ReadBacklog(Session, new(42, DateTimeOffset.UnixEpoch));

        Assert.False(backlog.Available);
        Assert.Equal(DeliveryBacklogReason.NotMailbox, backlog.Reason);
        Assert.Equal(0, backlog.Depth);
    }

    [Fact]
    public void A_healthy_empty_queue_is_a_known_zero_with_no_oldest_item()
    {
        using var r = new Rig();

        var backlog = r.Scheduler.ReadBacklog(Session);

        Assert.True(backlog.Available);
        Assert.Equal(0, backlog.Depth);
        Assert.Null(backlog.OldestAt);
        Assert.Null(backlog.OldestAge);
        Assert.Null(backlog.OldestId);
        Assert.Null(backlog.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Journal_or_priority_uncertainty_is_unknown_not_zero(bool priority)
    {
        using var separate = new DeliveryJournal(new byte[32], _ => throw new IOException("full"), _ => { });
        using var r = new Rig(priorities: priority ? separate : null);
        r.Scheduler.Enqueue(Session, r.Header(), "queued", DeliveryClass.Agent);
        if (priority) { Assert.Throws<IOException>(() => separate.Write(Session, r.Header(), "x", DeliveryState.Enqueued)); }
        else { r.FailWrite = true; Assert.Throws<IOException>(() => r.Scheduler.Enqueue(Session, r.Header(), "lost", DeliveryClass.Agent)); }

        var backlog = r.Scheduler.ReadBacklog(Session);

        Assert.False(backlog.Available);
        Assert.Equal(DeliveryBacklogReason.JournalUncertain, backlog.Reason);
        Assert.Equal(0, backlog.Depth);
        Assert.Null(backlog.OldestAt);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void Staged_recovery_is_unavailable_until_every_pending_record_has_its_restored_payload(int restored, bool available)
    {
        using var original = new Rig();
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var id in ids)
        {
            Assert.NotEqual(DeliveryOfferState.Refused, original.Scheduler.Offer(id, Session, Sender, "saved " + id, () => true).State);
            original.Clock.Advance(TimeSpan.FromMinutes(1));
        }
        var at = original.Records.First(x => x.State == "enqueued").Header.At;
        using var restarted = new Rig(original.Records);
        restarted.Clock.Advance(TimeSpan.FromHours(1));

        restarted.Scheduler.Restore(ids.Take(restored).Select(id => Saved(id, "saved " + id)), _ => (() => true, () => false));
        var backlog = restarted.Scheduler.ReadBacklog(Session);

        Assert.Equal(available, backlog.Available);
        Assert.Equal(available ? null : DeliveryBacklogReason.RecoveryIncomplete, backlog.Reason);
        Assert.Equal(available ? 3 : 0, backlog.Depth);
        Assert.Equal(available ? at : null, backlog.OldestAt);
    }

    [Fact]
    public void A_future_header_time_makes_the_whole_aggregate_unavailable_including_depth()
    {
        using var original = new Rig();
        original.Clock.Advance(TimeSpan.FromMinutes(10));
        var ids = new[] { Guid.NewGuid(), Guid.NewGuid() };
        foreach (var id in ids) { original.Scheduler.Offer(id, Session, Sender, "saved " + id, () => true); }
        using var restarted = new Rig(original.Records);

        restarted.Scheduler.Restore(ids.Select(id => Saved(id, "saved " + id)), _ => (() => true, () => false));
        var backlog = restarted.Scheduler.ReadBacklog(Session);

        Assert.False(backlog.Available);
        Assert.Equal(DeliveryBacklogReason.InvalidTime, backlog.Reason);
        Assert.Equal(0, backlog.Depth);
        Assert.Null(backlog.OldestAge);
    }

    [Fact]
    public void A_lane_item_the_journal_no_longer_holds_pending_is_a_mismatch_not_extra_depth()
    {
        using var r = new Rig();
        var header = r.Header();
        r.Scheduler.Enqueue(Session, header, "queued", DeliveryClass.Agent);
        r.Journal.Write(Session, r.Records.Single().Header, "queued", DeliveryState.Dropped, reason: "test");

        var backlog = r.Scheduler.ReadBacklog(Session);

        Assert.False(backlog.Available);
        Assert.Equal(DeliveryBacklogReason.IdentityMismatch, backlog.Reason);
    }

    [Fact]
    public void A_pending_item_without_a_recoverable_payload_binding_is_unavailable_when_payloads_are_durable()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var folder = Path.Combine(Path.GetTempPath(), "ab-backlog-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var r = new Rig(store: new DeliveryQueueStore(folder));
            var bound = Saved(Guid.NewGuid(), "bound");
            Assert.Equal(DeliveryOfferState.Queued, r.Scheduler.Offer(bound.Request, Session, Sender, bound.Body, () => true, durable: bound).State);
            Assert.True(r.Scheduler.ReadBacklog(Session).Available);

            r.Scheduler.Enqueue(Session, r.Header(), "memory only", DeliveryClass.Agent);

            Assert.Equal(DeliveryBacklogReason.PayloadUnbound, r.Scheduler.ReadBacklog(Session).Reason);
        }
        finally { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }
    }
}
