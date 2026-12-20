using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// Leaf 1 of the doorbell + mailbox design (docs/design/doorbell-mailbox-delivery.md, section 2): journal records.
public sealed class DeliveryJournalMailboxTests
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = [];

    DeliveryQueueItem Item(bool owner = false, string body = "private mailbox words") => new(Guid.NewGuid(), "s1", "s1",
        new("peer", Owner: owner), body, "account", new(42, time.GetUtcNow().AddHours(-1).AddTicks(1234567)), time.GetUtcNow());

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null, Action<byte[]>? append = null) => new(new byte[32], append ?? lines.Add, _ => { },
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    static void Accept(DeliveryJournal journal, DeliveryQueueItem item, string senderClass = "agent", string priority = "normal") =>
        journal.Mailboxed(item, senderClass, priority, 100);

    static string[] States(DeliveryJournal journal) => journal.Mailbox("s1").Select(e => e.State).ToArray();

    static void Typed(DeliveryJournal journal, DeliveryQueueItem item) => journal.Write("s1", new DeliveryHeader(item.Sender.From,
        item.Request.ToString("D"), null, item.At, "normal", 0), item.Body, DeliveryState.Enqueued);

    [Fact]
    public void Acceptance_writes_an_authenticated_mailboxed_record_that_binds_the_offer_without_its_body()
    {
        using var journal = Journal();
        var agent = Item(); var owner = Item(owner: true);
        Accept(journal, agent, priority: "urgent"); Accept(journal, owner, "owner");
        Assert.True(journal.SameOffer(agent, "agent"));
        Assert.False(journal.SameOffer(agent with { Body = "other words" }, "agent"));
        Assert.False(journal.SameOffer(agent with { Account = "other" }, "agent"));
        Assert.False(journal.SameOffer(agent, "owner"));
        Assert.False(journal.SameOffer(agent with { Process = agent.Process with { Id = 43 } }, "agent"));
        Assert.False(journal.SameOffer(agent with { Process = agent.Process with { StartedAt = agent.Process.StartedAt!.Value.AddTicks(1) } }, "agent"));
        Assert.Null(journal.SameOffer(Item(), "agent"));
        Assert.Throws<InvalidOperationException>(() => Accept(journal, agent));
        Assert.Equal(2, lines.Count);
        var first = JsonDocument.Parse(lines[0]).RootElement;
        Assert.Equal(("mailboxed", "m1", "agent", "mailbox"), (first.GetProperty("state").GetString(),
            first.GetProperty("header").GetProperty("seq").GetString(), first.GetProperty("mailbox").GetProperty("class").GetString(),
            first.GetProperty("mailbox").GetProperty("route").GetString()));
        Assert.Equal(agent.Process.StartedAt!.Value.UtcTicks, first.GetProperty("mailbox").GetProperty("startedAt").GetInt64());
        Assert.All(lines, line => Assert.DoesNotContain("private mailbox words", Encoding.UTF8.GetString(line)));
        Assert.Equal([1L, 2L], journal.Mailbox("s1").Select(e => e.M));
        Assert.Throws<InvalidOperationException>(() => Typed(journal, agent));
    }

    // #8018: a receipt proves a text only by a keyed digest the record carries, typed or mailboxed, across a restart; the file never
    // holds the signed hash in plain, another text under the id proves nothing, and an old record without the digest proves nothing.
    [Fact]
    public void A_record_proves_only_the_signed_text_it_was_written_for_by_a_keyed_digest()
    {
        const string signed = "c2lnbmVkLXRleHQtaGFzaC1vZi10aGlydHktdHdvLWJ5dGU";
        var typed = Item(); var mailed = Item(); var old = Item();
        using (var journal = Journal())
        {
            journal.Write("s1", new DeliveryHeader(typed.Sender.From, typed.Request.ToString("D"), null, typed.At, "normal", 0), typed.Body,
                DeliveryState.Enqueued, null, null, null, null, signed);
            journal.Mailboxed(mailed, "agent", "normal", 100, dataSha256: signed);
            Typed(journal, old);
        }
        using var reopened = Journal(lines.ToArray());
        Assert.True(reopened.Proves(typed.Request, signed));
        Assert.True(reopened.Proves(mailed.Request, signed));
        Assert.False(reopened.Proves(typed.Request, signed[..^1] + "A"));
        Assert.False(reopened.Proves(old.Request, signed));
        Assert.False(reopened.Proves(Guid.NewGuid(), signed));
        Assert.All(lines, line => Assert.DoesNotContain(signed, Encoding.UTF8.GetString(line)));
    }

    // #8780 Q16: proving a record's digest shares the journal's one HMAC with every write, so it must hold the journal's gate. Run against
    // mailbox commits, an ungated proof corrupted the MACs being written (held out at restart) or its own answer.
    [Fact]
    public void Proving_a_record_while_mailbox_commits_run_corrupts_neither_the_proof_nor_the_persisted_records()
    {
        const string signed = "c2lnbmVkLXRleHQtaGFzaC1vZi10aGlydHktdHdvLWJ5dGU";
        var proven = Item();
        var items = Enumerable.Range(0, 400).Select(_ => Item()).ToArray();
        using (var journal = Journal())
        {
            journal.Mailboxed(proven, "agent", "normal", 1000, dataSha256: signed);
            var record = journal.Mailbox("s1").Single().Accepted;
            var done = false; var wrong = 0;
            var prover = new Thread(() =>
            {
                while (!Volatile.Read(ref done))
                {
                    try { if (!journal.Proves(record, signed)) { Interlocked.Increment(ref wrong); } }
                    catch (CryptographicException) { Interlocked.Increment(ref wrong); }
                }
            }) { IsBackground = true };
            prover.Start();
            try
            {
                foreach (var item in items)
                {
                    Accept(journal, item);
                    journal.CommitMailbox("s1", [new(item.Request, "read")]);
                }
            }
            finally { Volatile.Write(ref done, true); prover.Join(); }
            Assert.Equal(0, wrong);
        }
        using var reopened = Journal(lines.ToArray());
        Assert.Equal(items.Length + 1, reopened.Mailbox("s1").Count());
        Assert.All(items, item => Assert.Equal("read", reopened.Mailbox("s1").Single(e => e.Id == item.Request).State));
        Assert.True(reopened.Proves(proven.Request, signed));
    }

    [Fact]
    public void A_crash_inside_a_batch_applies_none_of_it_and_the_m_sequence_survives_restart()
    {
        var items = new[] { Item(), Item(), Item() };
        using (var journal = Journal())
        {
            foreach (var item in items) { Accept(journal, item); }
            journal.CommitMailbox("s1", [new(items[0].Request, "read"), new(items[1].Request, "dropped", "ttl")]);
        }
        Assert.Equal(7, lines.Count);
        for (var cut = 3; cut < lines.Count; cut++)
        {
            using var torn = Journal(lines.Take(cut).ToArray());
            Assert.Equal(["mailboxed", "mailboxed", "mailboxed"], States(torn));
        }
        using var reopened = Journal(lines.ToArray());
        Assert.Equal(["read", "dropped", "mailboxed"], States(reopened));
        Accept(reopened, Item());
        Assert.Equal(4, reopened.Mailbox("s1").Max(e => e.M));
    }

    [Fact]
    public void A_changed_record_is_held_out_and_a_failed_write_latches_the_journal_uncertain()
    {
        var a = Item();
        using (var journal = Journal()) { Accept(journal, a); journal.CommitMailbox("s1", [new(a.Request, "read")]); }
        byte[] Forge(int i, string from, string to) => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(lines[i]).Replace(from, to));
        using (var reopened = Journal([Forge(0, "\"agent\"", "\"owner\""), .. lines.Skip(1)]))
        {
            Assert.Empty(reopened.Mailbox("s1"));
            Assert.False(reopened.SameOffer(a, "agent"));
            Assert.Throws<InvalidOperationException>(() => Accept(reopened, a));
            Assert.Throws<MailboxDamagedException>(() => Typed(reopened, a));
        }
        using (var reopened = Journal([lines[0], lines[1], Forge(2, "\"read\"", "\"reed\""), lines[3]]))
        {
            Assert.Equal(["held"], States(reopened));
            Assert.Throws<InvalidOperationException>(() => reopened.CommitMailbox("s1", [new(a.Request, "read")]));
        }
        var id = a.Request.ToString("D");
        using (var reopened = Journal([lines[0], lines[1], Forge(2, id, id.ToUpperInvariant()), lines[3]]))
        { Assert.Equal(["held"], States(reopened)); }
        using var failing = Journal(append: b => { lines.Add(b); throw new IOException("torn"); });
        Assert.Throws<IOException>(() => Accept(failing, Item()));
        Assert.True(failing.Uncertain);
        Assert.Throws<InvalidOperationException>(() => Accept(failing, Item()));
    }

    [Fact]
    public void A_damaged_uuid_cannot_hide_the_original_so_damaged_history_refuses_all_new_routes()
    {
        var a = Item(); var b = Item();
        using (var journal = Journal()) { Accept(journal, a); Accept(journal, b); }
        var forged = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(lines[0]).Replace(a.Request.ToString("D"), Guid.NewGuid().ToString("D")));
        using var reopened = Journal([forged, lines[1]]);
        Assert.False(reopened.SameOffer(a, "agent"));
        Assert.Throws<InvalidOperationException>(() => Accept(reopened, a));
        Assert.Throws<MailboxDamagedException>(() => Typed(reopened, a));
        Assert.Throws<InvalidOperationException>(() => Accept(reopened, Item()));
        Assert.Equal(["held"], States(reopened));
        Assert.Throws<InvalidOperationException>(() => reopened.CommitMailbox("s1", [new(b.Request, "read")]));
    }

    [Fact]
    public void A_damaged_uuid_on_a_committed_read_cannot_revive_the_message_for_a_second_read()
    {
        var a = Item(); var b = Item();
        using (var journal = Journal()) { Accept(journal, a); Accept(journal, b); journal.CommitMailbox("s1", [new(a.Request, "read")]); }
        var forged = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(lines[3]).Replace(a.Request.ToString("D"), Guid.NewGuid().ToString("D")));
        using var reopened = Journal([.. lines.Take(3), forged, lines[4]]);
        Assert.Equal(["held", "held"], States(reopened));
        Assert.Throws<InvalidOperationException>(() => reopened.CommitMailbox("s1", [new(a.Request, "read")]));
        Assert.Throws<InvalidOperationException>(() => reopened.CommitMailbox("s1", [new(b.Request, "dropped", "purged")]));
    }

    [Fact]
    public void Owner_messages_never_expire_and_a_read_message_is_never_dropped_afterward()
    {
        using var journal = Journal();
        var owner = Item(owner: true); var notice = Item();
        Accept(journal, owner, "owner"); Accept(journal, notice, "system", "urgent");
        var before = lines.Count;
        Assert.Throws<InvalidOperationException>(() => journal.CommitMailbox("s1", [new(owner.Request, "dropped", "ttl")]));
        Assert.Equal(before, lines.Count);
        journal.CommitMailbox("s1", [new(notice.Request, "read")]);
        Assert.Throws<InvalidOperationException>(() => journal.CommitMailbox("s1", [new(notice.Request, "dropped", "ttl")]));
        Assert.Equal(["mailboxed", "read"], States(journal));
    }

    // #737 S3: each live transition leaves one content-free record: lane * 100 + reason as the code, the stage, the wait.
    static (JournalKind, JournalOutcome, int?, JournalStageName?, long?)[] Diagnosed(DiagnosticsJournal sink, out byte[][] bytes)
    {
        var entries = sink.Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries.Reverse().ToArray();
        bytes = entries.Select(JournalCodec.Write).ToArray();
        return entries.Select(e => (e.Kind, e.Outcome, e.Code, e.Stages is [var s] ? s.Name : (JournalStageName?)null, e.DurationMs)).ToArray();
    }

    [Fact]
    public void Typed_mailbox_and_doorbell_transitions_are_journaled_by_lane_and_closed_reason_without_content()
    {
        var sink = new DiagnosticsJournal(time);
        var fail = false;
        using var journal = Journal(append: l => { if (fail) { throw new IOException("disk full"); } lines.Add(l); });
        journal.Diagnostics = sink;
        var sent = Item(body: "private typed words");
        var header = new DeliveryHeader(sent.Sender.From, sent.Request.ToString("D"), null, sent.At, "normal", 0);
        journal.Write("s1", header, sent.Body, DeliveryState.Enqueued);
        time.Advance(TimeSpan.FromSeconds(2));
        var handed = journal.ReserveHandoff("s1", header, sent.Body, 'q');
        journal.Write("s1", handed, sent.Body, DeliveryState.Typed);
        time.Advance(TimeSpan.FromSeconds(3));
        journal.Write("s1", handed, sent.Body, DeliveryState.Delivered);
        journal.Write("s1", handed, sent.Body, DeliveryState.Acked);
        var big = Item(body: "private large words");
        var bigHeader = header with { Id = big.Request.ToString("D") };
        journal.Write("s1", bigHeader, big.Body, DeliveryState.Enqueued);
        journal.Write("s1", bigHeader, big.Body, DeliveryState.Refused, reason: "tooLargeToVerify");
        var old = Item();
        var oldHeader = header with { Id = old.Request.ToString("D") };
        journal.Write("s1", oldHeader, old.Body, DeliveryState.Enqueued);
        journal.Write("s1", oldHeader, old.Body, DeliveryState.Dropped, reason: "some new wording, never kept");
        var full = Item();
        journal.Write("s1", header with { Id = full.Request.ToString("D") }, full.Body, DeliveryState.Refused, null, null, "storeFull", DeliveryLaneCode.Mailbox);
        fail = true;
        Assert.Throws<IOException>(() => journal.Write("s1", header with { Id = Guid.NewGuid().ToString("D") }, "x", DeliveryState.Enqueued));
        Assert.Equal<(JournalKind, JournalOutcome, int?, JournalStageName?, long?)>([
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 100, JournalStageName.Queued, 0),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 100, JournalStageName.Typed, 2000),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 100, JournalStageName.Confirmed, 5000),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 100, JournalStageName.Queued, 5000),
            (JournalKind.DeliveryRefused, JournalOutcome.Refused, 115, null, 5000),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 100, JournalStageName.Queued, 5000),
            (JournalKind.DeliveryRefused, JournalOutcome.Cancelled, 199, null, 5000),
            (JournalKind.DeliveryRefused, JournalOutcome.Refused, 222, null, 5000),
            (JournalKind.DeliveryRefused, JournalOutcome.Failed, 102, null, 5000),
        ], Diagnosed(sink, out _));

        var mailFail = false;
        using var mail = Journal(append: l => { if (mailFail) { throw new IOException("disk full"); } lines.Add(l); });
        var box = new DiagnosticsJournal(time);
        mail.Diagnostics = box;
        var (a, b) = (Item(), Item());
        Accept(mail, a); Accept(mail, b);
        time.Advance(TimeSpan.FromSeconds(1));
        mail.CommitMailbox("s1", [new(a.Request, "read"), new(b.Request, "dropped", "ttl")]);
        var first = mail.Ring("s1", new(Guid.NewGuid().ToString("D"), 1, 1, 1, 2, 0, 42, 1, default));
        mail.CloseRing("s1", first, "ring-settled");
        var c = Item(); Accept(mail, c);
        var fresh = mail.Ring("s1", new(Guid.NewGuid().ToString("D"), 2, 1, 3, 3, 0, 42, 1, default));
        mail.CloseRing("s1", fresh, "ring-settled");
        var again = mail.Ring("s1", new(Guid.NewGuid().ToString("D"), 3, 1, 3, 3, 0, 42, 1, default));
        mail.CloseRing("s1", again, "ring-retired", "not-typed");
        var d = Item(); Accept(mail, d);
        var unsent = mail.Ring("s1", new(Guid.NewGuid().ToString("D"), 4, 1, 4, 4, 0, 42, 1, default));
        mail.CloseRing("s1", unsent, "ring-retired", "not-typed");
        mail.Ring("s1", new(Guid.NewGuid().ToString("D"), 5, 1, 4, 4, 0, 42, 1, default));
        mailFail = true;
        Assert.Throws<IOException>(() => Accept(mail, Item()));
        Assert.Equal<(JournalKind, JournalOutcome, int?, JournalStageName?, long?)>([
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 200, JournalStageName.Queued, 0),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 200, JournalStageName.Queued, 0),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 200, JournalStageName.Confirmed, 1000),
            (JournalKind.DeliveryRefused, JournalOutcome.Cancelled, 203, null, 1000),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 300, JournalStageName.Typed, null),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 300, JournalStageName.Confirmed, null),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 200, JournalStageName.Queued, 0),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 300, JournalStageName.Typed, null),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 300, JournalStageName.Confirmed, null),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 318, JournalStageName.Typed, null),
            (JournalKind.DeliveryRefused, JournalOutcome.Cancelled, 320, null, null),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 200, JournalStageName.Queued, 0),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 300, JournalStageName.Typed, null),
            (JournalKind.DeliveryRefused, JournalOutcome.Cancelled, 320, null, null),
            (JournalKind.DeliveryStage, JournalOutcome.Ok, 300, JournalStageName.Typed, null),
            (JournalKind.DeliveryRefused, JournalOutcome.Failed, 202, null, 0),
        ], Diagnosed(box, out var written));

        var canaries = new[] { "private", "s1", "peer", "never kept", "disk full", "storeFull", "not-typed", sent.Request.ToString("D"), a.Request.ToString("D"), first.Id };
        Diagnosed(sink, out var typed);
        foreach (var bytes in typed.Concat(written))
        {
            var text = Encoding.UTF8.GetString(bytes);
            Assert.All(canaries, canary => Assert.DoesNotContain(canary, text, StringComparison.OrdinalIgnoreCase));
        }
    }
}