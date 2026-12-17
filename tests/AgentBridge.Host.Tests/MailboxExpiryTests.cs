using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Leaf 2 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, section 4): TTL expiry and dedupe.
public sealed class MailboxExpiryTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-mailbox-ttl-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
    // When set, the next batch-commit record lands and then its append throws, as a torn flush would.
    bool tear;
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    DeliveryQueueItem Item(string sender = "peer", bool owner = false, string body = "words") => new(Guid.NewGuid(), "s1", "s1",
        new(sender, Owner: owner), body, "account", new(42, time.GetUtcNow().AddHours(-1)), time.GetUtcNow());

    void Append(byte[] line)
    {
        lines.Add(line);
        if (tear && System.Text.Encoding.UTF8.GetString(line).Contains("\"batch-commit\"")) { tear = false; throw new IOException("landed"); }
    }

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null) => new(new byte[32], Append, _ => { },
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    MailboxStore Store(DeliveryJournal journal) => new(folder, journal, i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i,
        blobs.ContainsKey, id => blobs.Remove(id), () => 2L << 30, _ => { }, time, new MailboxCaps(Store: 1L << 40));

    static string[] States(DeliveryJournal journal) => journal.Mailbox("s1").Select(e => e.State + "/" + e.Reason).ToArray();

    [Fact]
    public void The_periodic_sweep_trims_terminal_payloads_after_retention_without_another_offer()
    {
        using var journal = Journal(); var store = Store(journal); var a = Item(); var b = Item();
        store.Accept(a, "agent", "normal"); store.Accept(b, "agent", "normal");
        store.Commit("s1", [new(a.Request, "read"), new(b.Request, "dropped", "ttl")]);
        time.Advance(TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1));
        using var sweep = store.StartSweep(); Assert.Equal(2, blobs.Count);
        time.Advance(TimeSpan.FromMinutes(1)); Assert.Empty(blobs);
    }

    [Fact]
    public void A_305_message_backlog_expires_in_one_committed_batch_with_one_summary_line_per_sender()
    {
        using var journal = Journal(); var store = Store(journal);
        var owner = Item(owner: true);
        store.Accept(owner, "owner", "normal");
        // 20 senders: agent-0 sends 1 fyi notice, agent-k sends k + 6 (7..25): 305 in all.
        for (var k = 0; k < 20; k++)
        {
            for (var i = 0; i < (k == 0 ? 1 : k + 6); i++) { store.Accept(Item("agent-" + k), "agent", "fyi"); }
        }
        time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1));
        Assert.Equal(0, store.Sweep());
        var before = lines.Count;
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(305, store.Sweep());
        Assert.Equal(before + 307, lines.Count);
        Assert.Equal("mailboxed/", States(journal)[0]);
        Assert.Equal(305, States(journal).Count(s => s == "dropped/ttl"));
        var summary = store.ExpiredSummary("s1");
        Assert.Equal(Enumerable.Range(4, 16).Reverse().Select(k => ("agent-" + k, k + 6)), summary.Senders);
        Assert.Equal((4, time.GetUtcNow()), (summary.MoreSenders, summary.Through));
        Assert.Empty(store.ExpiredSummary("s1", summary.Through).Senders);
        Assert.Equal(0, store.Sweep());
    }

    [Fact]
    public void The_host_ttl_setting_expires_fyi_notices_at_that_age_and_reliable_words_never()
    {
        var setting = HostSettings.Parse("""{"messageDelivery":{"mailbox":"all","ttlMinutes":5}}""", "config.json").Settings.MessageDelivery;
        using var journal = Journal();
        var store = new MailboxStore(folder, journal, i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i,
            blobs.ContainsKey, id => blobs.Remove(id), () => 2L << 30, _ => { }, time, MailboxCaps.For(setting) with { Store = 1L << 40 });
        store.Accept(Item(owner: true), "owner", "normal");
        store.Accept(Item(), "agent", "fyi"); store.Accept(Item(), "agent", "urgent"); store.Accept(Item(), "system", "normal");
        time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));
        Assert.Equal(0, store.Sweep());
        time.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, store.Sweep());
        time.Advance(TimeSpan.FromDays(7));
        Assert.Equal(0, store.Sweep());
        Assert.Equal(["mailboxed/", "dropped/ttl", "mailboxed/", "mailboxed/"], States(journal));
    }

    // #6415: accepted reliable words wait for a busy recipient past the old 60-minute TTL; only an fyi notice expires, with an outcome.
    [Fact]
    public void Reliable_mail_to_a_busy_recipient_outlives_60_minutes_while_an_fyi_notice_expires_at_30_with_an_outcome()
    {
        using var journal = Journal(); var store = Store(journal);
        var reliable = new[] { (Item(), "agent", "normal"), (Item(), "agent", "urgent"), (Item("host"), "system", "normal"), (Item(owner: true), "owner", "urgent") };
        foreach (var (item, cls, priority) in reliable) { Assert.Equal(MailboxAdmission.Queued, store.Accept(item, cls, priority)); }
        var notice = Item("notifier"); store.Accept(notice, "agent", "fyi");
        time.Advance(TimeSpan.FromMinutes(30) - TimeSpan.FromSeconds(1)); Assert.Equal(0, store.Sweep());
        time.Advance(TimeSpan.FromSeconds(1)); Assert.Equal(1, store.Sweep());
        Assert.Equal(("expired", time.GetUtcNow()), (journal.MailboxOutcome(notice.Request, "s1", notice.Sender)!.Outcome, journal.MailboxOutcome(notice.Request, "s1", notice.Sender)!.At));
        Assert.Equal([("notifier", 1)], store.ExpiredSummary("s1").Senders);
        foreach (var wait in new[] { TimeSpan.FromMinutes(31), TimeSpan.FromHours(4), TimeSpan.FromDays(7) }) { time.Advance(wait); Assert.Equal(0, store.Sweep()); }
        Assert.All(reliable, r => Assert.Equal("queued", journal.MailboxOutcome(r.Item1.Request, "s1", r.Item1.Sender)!.Outcome));
        Assert.Equal(["mailboxed/", "mailboxed/", "mailboxed/", "mailboxed/", "dropped/ttl"], States(journal));
    }

    [Fact]
    public void A_crash_inside_an_expiry_batch_applies_none_and_the_expired_outcome_survives_restart()
    {
        var items = new[] { Item(), Item(), Item("other") };
        using (var journal = Journal())
        {
            var store = Store(journal);
            foreach (var item in items) { store.Accept(item, "agent", "fyi"); }
            time.Advance(TimeSpan.FromHours(2));
            Assert.Equal(3, store.Expire("s1"));
        }
        Assert.Equal(8, lines.Count);
        for (var cut = 3; cut < lines.Count; cut++)
        {
            using var torn = Journal(lines.Take(cut).ToArray());
            Assert.All(States(torn), s => Assert.Equal("mailboxed/", s));
        }
        using var reopened = Journal(lines.ToArray());
        var outcome = reopened.MailboxOutcome(items[0].Request, "s1", items[0].Sender);
        Assert.Equal(("expired", "deliveryDropped", time.GetUtcNow()), (outcome!.Outcome, outcome.Older, outcome.At));
        Assert.Null(reopened.MailboxOutcome(items[0].Request, "s1", new("other")));
        Assert.Null(reopened.MailboxOutcome(items[0].Request, "s2", items[0].Sender));
        Assert.Equal(new[] { ("peer", 2), ("other", 1) }, Store(reopened).ExpiredSummary("s1").Senders);
    }

    [Fact]
    public void A_damaged_expiry_record_holds_the_uuid_and_its_outcome_is_never_shown_as_queued()
    {
        var item = Item();
        using (var journal = Journal())
        {
            Store(journal).Accept(item, "agent", "fyi");
            time.Advance(TimeSpan.FromHours(2));
            Assert.Equal(1, Store(journal).Expire("s1"));
        }
        var drop = Assert.Single(lines, l => System.Text.Encoding.UTF8.GetString(l).Contains("\"ttl\""));
        var forged = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(drop).Replace("\"ttl\"", "\"purge\""));
        using var reopened = Journal(lines.Select(l => l == drop ? forged : l).ToArray());
        Assert.Equal(["held/"], States(reopened));
        Assert.Null(reopened.MailboxOutcome(item.Request, "s1", item.Sender));
    }

    [Fact]
    public void Damage_after_a_committed_terminal_quarantines_it_and_its_outcome_is_never_shown()
    {
        var read = Item(); var stale = Item("other");
        using (var journal = Journal())
        {
            var store = Store(journal);
            store.Accept(read, "agent", "normal"); store.Accept(stale, "agent", "fyi");
            store.Commit("s1", [new(read.Request, "read")]);
            time.Advance(TimeSpan.FromHours(2));
            Assert.Equal(1, store.Expire("s1"));
        }
        var drop = Assert.Single(lines, l => System.Text.Encoding.UTF8.GetString(l).Contains("\"ttl\""));
        var forged = System.Text.Encoding.UTF8.GetBytes(System.Text.Encoding.UTF8.GetString(drop).Replace("\"ttl\"", "\"purge\""));
        using var reopened = Journal(lines.Select(l => l == drop ? forged : l).ToArray());
        // Damaged history may hide a later record for any UUID, so the read one is held too, though its state stays read.
        Assert.Equal(["read/", "held/"], States(reopened));
        Assert.Null(reopened.MailboxOutcome(read.Request, "s1", read.Sender));
    }

    [Fact]
    public void A_commit_that_lands_then_throws_refuses_holds_and_queued_outcomes_until_recovery()
    {
        var a = Item(); var b = Item("other");
        using (var journal = Journal())
        {
            var store = Store(journal);
            store.Accept(a, "agent", "normal"); store.Accept(b, "agent", "normal");
            Assert.Equal([a.Request], store.Hold("s1", "p1", [a.Request]));
            tear = true;
            Assert.Throws<IOException>(() => store.Commit("s1", [new(a.Request, "read")]));
            store.Release("s1", "p1");
            // The read landed durably but memory still says mailboxed: serving a again would re-send a read body.
            Assert.Throws<InvalidOperationException>(() => store.Hold("s1", "p2", [a.Request, b.Request]));
            Assert.Null(journal.MailboxOutcome(a.Request, "s1", a.Sender));
            Assert.Null(journal.MailboxOutcome(b.Request, "s1", b.Sender));
        }
        using var recovered = Journal(lines.ToArray());
        Assert.Equal([b.Request], Store(recovered).Hold("s1", "p3", [a.Request, b.Request]));
        Assert.Equal("read", recovered.MailboxOutcome(a.Request, "s1", a.Sender)!.Outcome);
        Assert.Equal("queued", recovered.MailboxOutcome(b.Request, "s1", b.Sender)!.Outcome);
    }

    [Fact]
    public void Owner_read_and_in_flight_messages_survive_the_sweep_and_the_served_page_stays_replayable()
    {
        using var journal = Journal(); var store = Store(journal);
        var owner = Item(owner: true); var notice = Item("host", body: new string('n', 60_000)); var read = Item();
        store.Accept(owner, "owner", "urgent"); store.Accept(notice, "system", "urgent"); store.Accept(read, "agent", "normal");
        store.Commit("s1", [new(read.Request, "read")]);
        // The long system notice is mid-parts on a served but uncommitted page (#5217).
        store.Hold("s1", "p1", [notice.Request]);
        time.Advance(TimeSpan.FromHours(3));
        Assert.Equal(0, store.Sweep());
        Assert.Equal(["mailboxed/", "mailboxed/", "read/"], States(journal));
        var count = lines.Count;
        Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(notice.Request, "dropped", "purged")]));
        Assert.Equal(count, lines.Count);
        store.Commit("s1", [new(notice.Request, "read")]);
        store.Release("s1", "p1");
        Assert.Equal(0, store.Sweep());
        Assert.Equal(["mailboxed/", "read/", "read/"], States(journal));
        Assert.True(blobs.ContainsKey(notice.Request));
        Assert.Equal("read", journal.MailboxOutcome(notice.Request, "s1", notice.Sender)!.Outcome);
        Assert.Equal(("queued", "queued"), (journal.MailboxOutcome(owner.Request, "s1", owner.Sender)!.Outcome,
            journal.MailboxOutcome(owner.Request, "s1", owner.Sender)!.Older));
    }

    [Fact]
    public void A_released_page_expires_and_a_re_offer_of_its_known_uuid_changes_nothing()
    {
        using var journal = Journal(); var store = Store(journal);
        var a = Item();
        store.Accept(a, "agent", "fyi");
        store.Hold("s1", "p1", [a.Request]);
        using var sweep = store.StartSweep();
        time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal("mailboxed/", Assert.Single(States(journal)));
        // A reader that died before commit releases its page; the next once-a-minute sweep expires it.
        store.Release("s1", "p1");
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("dropped/ttl", Assert.Single(States(journal)));
        var count = lines.Count;
        Assert.Equal(MailboxAdmission.Known, store.Accept(a, "agent", "normal"));
        Assert.Equal(count, lines.Count);
        Assert.Equal("dropped/ttl", Assert.Single(States(journal)));
    }

    [Fact]
    public void Overlapping_pages_each_own_their_hold_so_one_release_never_exposes_the_other()
    {
        using var journal = Journal(); var store = Store(journal);
        var a = Item();
        store.Accept(a, "agent", "fyi");
        Assert.Equal([a.Request], store.Hold("s1", "p1", [a.Request]));
        Assert.Equal([a.Request], store.Hold("s1", "p2", [a.Request]));
        // A replay of the same page holds it once: its single release frees it.
        Assert.Equal([a.Request], store.Hold("s1", "p2", [a.Request]));
        time.Advance(TimeSpan.FromMinutes(61));
        store.Release("s1", "p1");
        Assert.Equal(0, store.Expire("s1"));
        Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(a.Request, "dropped", "purged")]));
        store.Release("s1", "p2");
        Assert.Equal(1, store.Expire("s1"));
        Assert.Equal("dropped/ttl", Assert.Single(States(journal)));
    }

    [Fact]
    public void Each_ttl_batch_takes_its_own_millisecond_so_a_summary_cursor_counts_every_expiry_once()
    {
        using var journal = Journal(); var store = Store(journal);
        var a = Item(); var b = Item("other");
        store.Accept(a, "agent", "fyi"); store.Accept(b, "agent", "fyi");
        Assert.Equal([b.Request], store.Hold("s1", "p1", [b.Request]));
        time.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(1, store.Expire("s1"));
        var first = store.ExpiredSummary("s1");
        // Selection and hold are one step: an id that expired first is never held or served.
        Assert.Empty(store.Hold("s1", "p2", [a.Request]));
        // A replay of the page that already serves overdue b still returns it (#5217); no new page may take it.
        Assert.Equal([b.Request], store.Hold("s1", "p1", [b.Request]));
        Assert.Empty(store.Hold("s1", "p2", [b.Request]));
        store.Release("s1", "p1");
        var count = lines.Count;
        Assert.Equal(0, store.Expire("s1"));
        // Expiry is deferred to the next millisecond, so b is never re-held and served as live meanwhile.
        Assert.Empty(store.Hold("s1", "p1", [b.Request]));
        Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(b.Request, "dropped", "ttl")]));
        Assert.Equal(count, lines.Count);
        time.Advance(TimeSpan.FromMilliseconds(1));
        Assert.Equal(1, store.Expire("s1"));
        Assert.Equal(new[] { ("other", 1) }, store.ExpiredSummary("s1", first.Through).Senders);
    }

    [Fact]
    public void An_overdue_message_mid_parts_resumes_on_a_new_page_and_after_restart_but_a_fresh_overdue_read_stays_blocked()
    {
        var notice = Item("host", body: new string('n', 60_000)); var fresh = Item();
        using (var journal = Journal())
        {
            var store = Store(journal);
            store.Accept(notice, "agent", "fyi"); store.Accept(fresh, "agent", "fyi");
            Assert.Equal([notice.Request], store.Hold("s1", "p1", [notice.Request]));
            // The split is fixed durably before the first part is served (design section 3, Parts).
            Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(notice.Request, "parts", Ends: [30_000, 30_000])]));
            store.Commit("s1", [new(notice.Request, "parts", Ends: [30_000, 60_000])]);
            store.Release("s1", "p1");
            // A non-final part commits read-part with its own end; read waits for the last part, and no part is read twice.
            Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(notice.Request, "read")]));
            Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(notice.Request, "read-part", Part: 1, End: 29_999)]));
            store.Commit("s1", [new(notice.Request, "read-part", Part: 1, End: 30_000)]);
            Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(notice.Request, "read-part", Part: 1, End: 30_000)]));
            time.Advance(TimeSpan.FromMinutes(61));
            foreach (var why in new[] { "ttl", "purged" })
            { Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(notice.Request, "dropped", why)])); }
            Assert.Equal([notice.Request], store.Hold("s1", "p2", [notice.Request, fresh.Request]));
            Assert.Throws<InvalidOperationException>(() => store.Commit("s1", [new(fresh.Request, "parts", Ends: [1])]));
        }
        // A restart drops every hold; the durable parts record still protects and resumes the unfinished message.
        using var reopened = Journal(lines.ToArray()); var again = Store(reopened);
        Assert.Equal(1, again.Sweep());
        Assert.Equal([notice.Request], again.Hold("s1", "p3", [notice.Request, fresh.Request]));
        Assert.Equal(1, reopened.Mailbox("s1")[0].ReadParts);
        again.Commit("s1", [new(notice.Request, "read")]);
        Assert.Equal(["read/", "dropped/ttl"], States(reopened));
    }

    [Fact]
    public void An_out_of_range_ttl_refuses_expiry_and_a_failed_sweep_is_logged_without_throwing()
    {
        using var journal = Journal(); var logs = new List<string>();
        var store = new MailboxStore(folder, journal, i => blobs.TryAdd(i.Request, i), blobs.ContainsKey, id => blobs.Remove(id),
            () => 2L << 30, logs.Add, time, new MailboxCaps(TtlMinutes: 0));
        store.Accept(Item(), "agent", "normal");
        Assert.Throws<InvalidOperationException>(() => store.Expire("s1"));
        using var sweep = store.StartSweep();
        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Contains("mailbox expiry sweep failed (InvalidOperationException); it runs again next minute", logs);
        Assert.Equal("mailboxed/", Assert.Single(States(journal)));
    }
}
