using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Inbox.Store;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Microsoft.Extensions.Time.Testing;
using Xunit;
using S = AgentBridge.Inbox.Contract.ReceiptState;

// Adoption hand-over, slice 1 (Chief S53, Dec 13 20:47): unread legacy mailbox mail moves into the inbox, each exactly once, in order.
public sealed class InboxAdoptionTests : IDisposable
{
    const string Session = "0f8e2c1a-3b4d-4e5f-8a9b-1c2d3e4f5a6b";
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-adoption-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 13, 21, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];

    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, true); } }

    bool crash, stopOnRemove;
    void Append(byte[] line) { if (crash) { throw new IOException("the host stopped"); } lines.Add(line); }

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null) => new(new byte[32], Append, _ => { },
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    MailboxStore Mailbox(DeliveryJournal journal) => new(Path.Combine(root, "mail"), journal, i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i,
        blobs.ContainsKey, id => { if (stopOnRemove) { throw new InvalidOperationException("the host stopped"); } blobs.Remove(id); }, () => 2L << 30, _ => { }, time, null);

    InboxStore Inbox() => InboxStore.Open(Path.Combine(root, "inbox"), "account", () => time.GetUtcNow());

    DeliveryQueueItem Item(string words, bool owner = false) => new(Guid.NewGuid(), Session, Session, new(owner ? "me" : "peer", Owner: owner), words,
        "account", new(42, time.GetUtcNow().AddHours(-1)), time.GetUtcNow());

    InboxAdoption.Result HandOver(InboxStore inbox, MailboxStore mailbox, DeliveryJournal journal) =>
        InboxAdoption.HandOver(Session, "account", inbox, mailbox, journal, id => blobs.GetValueOrDefault(id), time.GetUtcNow());

    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void Unread_mail_moves_to_the_inbox_in_mailbox_order_each_once_and_its_sender_sees_it_queued()
    {
        using var journal = Journal();
        var mailbox = Mailbox(journal);
        var (a, b, owner) = (Item("first words"), Item("second words"), Item("owner words", owner: true));
        foreach (var (item, sender) in new[] { (a, "agent"), (b, "agent"), (owner, "owner") })
        { Assert.Equal(MailboxAdmission.Queued, mailbox.Accept(item, sender, "normal")); }
        using var inbox = Inbox();

        Assert.Equal((3, 0), HandOver(inbox, mailbox, journal) is var r ? (r.Moved, r.Left.Count) : default);
        Assert.Equal([a.Request, b.Request, owner.Request], inbox.Outbox(0).Select(o => o.Op).Distinct());
        Assert.All(new[] { a, b, owner }, i => Assert.Equal((S.Queued, 1L), (inbox.Outcome(i.Request)!.Value.Receipt.State, inbox.Outcome(i.Request)!.Value.Revision)));
        Assert.Contains("[ab:from=peer|id=" + a.Request.ToString("D") + "]\nfirst words", System.Text.Encoding.UTF8.GetString(inbox.Load(a.Request)!.Fields.Payload.Span));
        Assert.Equal("owner words", System.Text.Encoding.UTF8.GetString(inbox.Load(owner.Request)!.Fields.Payload.Span));
        Assert.All(journal.Mailbox(Session), e => Assert.Equal(("dropped", "inbox"), (e.State, e.Reason)));
        Assert.Equal("queued", journal.MailboxOutcome(a.Request, Session, a.Sender)!.Outcome);

        Assert.Equal(0, HandOver(inbox, mailbox, journal).Moved); // nothing left: a rerun appends nothing
        Assert.Empty(blobs); // #6697: the inbox holds them, so no mailbox blob stays behind
        Assert.Equal(3, inbox.Outbox(0).Count);
        using var replayed = Journal(lines.ToArray()); // the hand-over's records replay as valid history, not damage
        Assert.False(replayed.MailboxDamaged);
        Assert.All(replayed.Mailbox(Session), e => Assert.Equal(("dropped", "inbox"), (e.State, e.Reason)));
    }

    // A crash after the inbox took a message but before its mailbox entry closed: the rerun closes it, with no second append.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_rerun_after_a_crash_between_admission_and_close_closes_the_entry_without_a_second_append()
    {
        var a = Item("first words");
        using var inbox = Inbox();
        using (var journal = Journal())
        {
            var mailbox = Mailbox(journal);
            Assert.Equal(MailboxAdmission.Queued, mailbox.Accept(a, "agent", "normal"));
            crash = true; // the inbox admits it, then the mailbox close never reaches the journal
            Assert.ThrowsAny<Exception>(() => HandOver(inbox, mailbox, journal));
            crash = false;
        }
        Assert.Equal(S.Queued, inbox.Outcome(a.Request)!.Value.Receipt.State);
        Assert.True(blobs.ContainsKey(a.Request)); // #6697: the close is not durable, so the payload stays
        var rows = inbox.Outbox(0).Count;
        time.Advance(TimeSpan.FromMinutes(5)); // the rerun's envelope is not byte-identical: only the inbox's own record of the id stops a second append
        using var restarted = Journal(lines.ToArray());
        Assert.Equal("mailboxed", Assert.Single(restarted.Mailbox(Session)).State);
        Assert.Equal((1, 0), HandOver(inbox, Mailbox(restarted), restarted) is var r ? (r.Moved, r.Left.Count) : default);
        Assert.Equal(rows, inbox.Outbox(0).Count);
        Assert.Equal(("dropped", "inbox"), Assert.Single(restarted.Mailbox(Session)) is var e ? (e.State, e.Reason) : default);
        Assert.Empty(blobs);
    }

    // #6697 review: a crash after the close was durable but before the blob went: the rerun removes the blob, with nothing appended.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_rerun_after_a_crash_between_close_and_blob_removal_removes_the_blob()
    {
        var a = Item("first words");
        using var inbox = Inbox();
        using (var journal = Journal())
        {
            var mailbox = Mailbox(journal);
            Assert.Equal(MailboxAdmission.Queued, mailbox.Accept(a, "agent", "normal"));
            stopOnRemove = true;
            Assert.ThrowsAny<Exception>(() => HandOver(inbox, mailbox, journal));
            stopOnRemove = false;
        }
        Assert.True(blobs.ContainsKey(a.Request));
        var rows = inbox.Outbox(0).Count;
        using var restarted = Journal(lines.ToArray());
        Assert.Equal(("dropped", "inbox"), Assert.Single(restarted.Mailbox(Session)) is var e ? (e.State, e.Reason) : default);
        Assert.Equal((0, 0), HandOver(inbox, Mailbox(restarted), restarted) is var r ? (r.Moved, r.Left.Count) : default);
        Assert.Empty(blobs);
        Assert.Equal(rows, inbox.Outbox(0).Count);
    }

    // Never twice, never another's: a message a legacy read already served, mail of another account, and an id the inbox holds for a
    // different message all stay in the mailbox, reported, with nothing appended.
    [Theory]
    [InlineData("on-a-served-page"), InlineData("account-changed"), InlineData("identity-conflict")]
    public void Mail_that_could_arrive_twice_or_is_not_this_accounts_stays_in_the_mailbox(string why)
    {
        if (!OperatingSystem.IsWindows()) { return; } // the inbox store is DPAPI-sealed
        using var journal = Journal();
        var mailbox = Mailbox(journal);
        var a = Item("first words");
        Assert.Equal(MailboxAdmission.Queued, mailbox.Accept(a, "agent", "normal"));
        using var inbox = Inbox();
        var account = why == "account-changed" ? "another" : "account";
        if (why == "on-a-served-page") { mailbox.Served = _ => new HashSet<Guid> { a.Request }; }
        if (why == "identity-conflict")
        {
            var bytes = System.Text.Encoding.UTF8.GetBytes("someone else's words");
            Assert.Equal(S.Queued, inbox.Admit(AgentBridge.Inbox.Contract.Envelope.Create(new(1, a.Request, "account",
                new(Session, AgentBridge.Inbox.Contract.AddressMode.SuccessorAllowed, null), a.Request, 1, 1, AgentBridge.Inbox.Contract.Verb.Append,
                AgentBridge.Inbox.Contract.MessageClass.Normal, AgentBridge.Inbox.Contract.Schedule.NextTurn, null, null, null, "text/plain", bytes.Length,
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes, time.GetUtcNow(), null, "c", null, null),
                new(AgentBridge.Inbox.Contract.OriginKind.Agent, "local", "peer"))).Receipt!.State);
        }
        var rows = inbox.Outbox(0).Count;
        var result = InboxAdoption.HandOver(Session, account, inbox, mailbox, journal, id => blobs.GetValueOrDefault(id), time.GetUtcNow());
        Assert.Equal((0, (a.Request, why)), (result.Moved, Assert.Single(result.Left)));
        Assert.Equal(rows, inbox.Outbox(0).Count);
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(Session)).State);
    }

    // Slice 2: the lane's queued items, owner words included, move too, in dispatch order, each once; their senders see them queued. A
    // handoff still in flight (here a pending doorbell ring) is the one refusal: nothing moves and the caller retries.
    [WindowsFact("the inbox store and the delivery queue are DPAPI-sealed")]
    public void Lane_queued_items_including_owner_words_move_once_in_dispatch_order_and_a_handoff_in_flight_is_pending()
    {
        using var journal = Journal();
        var mailbox = Mailbox(journal);
        var queue = new DeliveryQueueStore(Path.Combine(root, "queue"));
        var lane = new DeliveryLaneScheduler(journal, new AgentBridge.Host.Delivery.DeliveryGate(time), _ => (true, true),
            (_, _, _) => throw new InvalidOperationException("never typed"), _ => { }, time)
        { QueueStore = queue, Dispatch = (_, _) => Task.FromResult(new AgentBridge.Protocol.ReplyResult(AgentBridge.Protocol.AnswerOutcome.Refused, "never typed")) };
        var (agent, owner) = (Item("agent words"), Item("owner words", owner: true));
        foreach (var item in new[] { agent, owner }) { var st = lane.Offer(item.Request, Session, item.Sender, item.Body, () => true, durable: item); Assert.True(st.State is DeliveryOfferState.Pending or DeliveryOfferState.Queued, $"{st.State} {st.Code} {st.Reason}"); }
        using var inbox = Inbox();
        InboxAdoption.Result Run() => InboxAdoption.HandOverAll(Session, "account", inbox, mailbox, journal, lane, queue.TryLoad, time.GetUtcNow());

        var ring = journal.Ring(Session, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, time.GetUtcNow().AddHours(-1).UtcTicks, default));
        Assert.Equal((0, true), Run() is var held ? (held.Moved, held.Pending) : default);
        Assert.Empty(inbox.Outbox(0));
        journal.CloseRing(Session, journal.Rings(Session).Single(), "ring-retired", "not-typed");

        Assert.Equal((2, 0, false), Run() is var r ? (r.Moved, r.Left.Count, r.Pending) : default);
        Assert.Equal([owner.Request, agent.Request], inbox.Outbox(0).Select(o => o.Op).Distinct()); // owner words lead the lane
        Assert.Equal("owner words", System.Text.Encoding.UTF8.GetString(inbox.Load(owner.Request)!.Fields.Payload.Span));
        Assert.Equal(DeliveryOfferState.Queued, lane.Query(agent.Request, Session, agent.Sender).State);
        Assert.False(lane.HasPending(Session));
        Assert.Equal(0, Run().Moved);
        Assert.Equal(2, inbox.Outbox(0).Count);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "queue"), "*.bin", SearchOption.AllDirectories)); // #6697: no transport payload stays
        // After a host restart the replayed record still says queued, and nothing is restored to the lane.
        using var replayed = Journal(lines.ToArray());
        var restarted = new DeliveryLaneScheduler(replayed, new AgentBridge.Host.Delivery.DeliveryGate(time), _ => (true, true),
            (_, _, _) => throw new InvalidOperationException("never typed"), _ => { }, time) { QueueStore = queue };
        Assert.Equal(DeliveryOfferState.Queued, restarted.Query(agent.Request, Session, agent.Sender).State);
        Assert.False(restarted.HasPending(Session));
    }

    // #6697: an import a crash cut short (the inbox took the first lane item, its record never reached the journal) resumes after a restart:
    // each item is in the inbox exactly once and no transport payload stays behind.
    [WindowsFact("the inbox store and the delivery queue are DPAPI-sealed")]
    public void An_interrupted_lane_import_resumes_with_one_delivery_each_and_no_payload_left()
    {
        var queue = new DeliveryQueueStore(Path.Combine(root, "queue"));
        var (agent, other) = (Item("agent words"), Item("more words"));
        using var inbox = Inbox();
        using (var journal = Journal())
        {
            var lane = Queued(journal, queue);
            foreach (var item in new[] { agent, other }) { Assert.True(queue.Save(item)); Enqueue(lane, item); }
            crash = true;
            Assert.ThrowsAny<Exception>(() => InboxAdoption.HandOverAll(Session, "account", inbox, Mailbox(journal), journal, lane, queue.TryLoad, time.GetUtcNow()));
            crash = false;
        }
        Assert.Equal([agent.Request], inbox.Outbox(0).Select(o => o.Op).Distinct());
        Assert.NotNull(queue.TryLoad(agent.Request));
        using var replayed = Journal(lines.ToArray());
        var restarted = Queued(replayed, queue);
        restarted.Restore([agent, other], _ => (() => true, () => false));
        var r = InboxAdoption.HandOverAll(Session, "account", inbox, Mailbox(replayed), replayed, restarted, queue.TryLoad, time.GetUtcNow());
        Assert.Equal((2, 0, false), (r.Moved, r.Left.Count, r.Pending));
        Assert.Equal([agent.Request, other.Request], inbox.Outbox(0).Select(o => o.Op).Distinct());
        Assert.Equal(2, inbox.Outbox(0).Count);
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, "queue"), "*.bin", SearchOption.AllDirectories));
    }

    // #7268 review: a lane item moves only with its own payload. A stored item under the same id but with other words or another sender
    // stays in the lane, reported, never admitted; and damaged, unrepaired history refuses an agent item here as it refuses a fresh offer.
    DeliveryLaneScheduler Lane(DeliveryJournal journal) => Queued(journal, null);

    DeliveryLaneScheduler Queued(DeliveryJournal journal, DeliveryQueueStore? queue) => new(journal, new AgentBridge.Host.Delivery.DeliveryGate(time),
        _ => (true, true), (_, _, _) => throw new InvalidOperationException("never typed"), _ => { }, time) { QueueStore = queue };

    void Enqueue(DeliveryLaneScheduler lane, DeliveryQueueItem item) => Assert.True(lane.Enqueue(Session,
        new(item.Sender.From, item.Request.ToString("D"), null, time.GetUtcNow(), "normal", 0), item.Body,
        item.Sender.Owner ? DeliveryClass.Owner : DeliveryClass.Agent));

    [Theory, InlineData("words"), InlineData("sender")]
    public void A_stored_payload_that_is_not_the_queued_offer_stays_in_the_lane(string differs)
    {
        using var journal = Journal();
        var lane = Lane(journal);
        var queued = Item("agent words");
        Enqueue(lane, queued);
        var stored = differs == "words" ? queued with { Body = "other words" } : queued with { Sender = new("intruder") };
        var admitted = new List<DeliveryQueueItem>();
        var result = lane.HandOverToInbox(Session, id => id == queued.Request ? stored : null, i => { admitted.Add(i); return null; });
        Assert.Equal((0, (queued.Request, "payload-mismatch"), false), (result.Moved, Assert.Single(result.Left), result.Pending));
        Assert.Empty(admitted);
        Assert.True(lane.HasPending(Session));
    }

    [Fact]
    public void Damaged_unrepaired_history_leaves_agent_words_in_the_lane_and_moves_owner_words()
    {
        // Queued before the damage; a restart over damaged mail history restores them, as Restore does not consult the mailbox.
        var (a, b, agent, owner) = (Item("first"), Item("second"), Item("agent words"), Item("owner words", owner: true));
        using (var before = Journal())
        {
            var mailbox = Mailbox(before);
            Assert.Equal(MailboxAdmission.Queued, mailbox.Accept(a, "agent", "normal"));
            Assert.Equal(MailboxAdmission.Queued, mailbox.Accept(b, "agent", "normal"));
            var queued = Lane(before);
            Enqueue(queued, agent);
            Enqueue(queued, owner);
        }
        var forged = lines.Select(l => System.Text.Encoding.UTF8.GetString(l)).Select(l => l.Contains(b.Request.ToString("D"))
            ? l.Replace(b.Request.ToString("D"), Guid.NewGuid().ToString("D")) : l).Select(System.Text.Encoding.UTF8.GetBytes).ToArray();
        using var journal = Journal(forged);
        Assert.True(journal.MailboxDamagedFor(Session));
        var lane = Lane(journal);
        lane.Restore([agent, owner], _ => (() => true, () => false));
        Assert.True(lane.HasPending(Session));
        var admitted = new List<Guid>();
        var result = lane.HandOverToInbox(Session, id => id == agent.Request ? agent : id == owner.Request ? owner : null,
            i => { admitted.Add(i.Request); return null; });
        Assert.Equal((1, (agent.Request, "mailbox-damaged")), (result.Moved, Assert.Single(result.Left)));
        Assert.Equal([owner.Request], admitted);
    }

    // All or nothing: while a lane handoff is in flight the mailbox's mail stays put too; Pending is never returned after anything moved.
    [WindowsFact("the inbox store is DPAPI-sealed")]
    public void A_handoff_in_flight_leaves_the_mailbox_mail_where_it_is()
    {
        using var journal = Journal();
        var mailbox = Mailbox(journal);
        var a = Item("first words");
        Assert.Equal(MailboxAdmission.Queued, mailbox.Accept(a, "agent", "normal"));
        var lane = new DeliveryLaneScheduler(journal, new AgentBridge.Host.Delivery.DeliveryGate(time), _ => (true, true),
            (_, _, _) => throw new InvalidOperationException("never typed"), _ => { }, time);
        using var inbox = Inbox();
        InboxAdoption.Result Run() => InboxAdoption.HandOverAll(Session, "account", inbox, mailbox, journal, lane, id => blobs.GetValueOrDefault(id), time.GetUtcNow());
        journal.Ring(Session, new(Guid.NewGuid().ToString("D"), 0, 1, 1, 1, 0, 42, time.GetUtcNow().AddHours(-1).UtcTicks, default));

        Assert.Equal((0, true), Run() is var held ? (held.Moved, held.Pending) : default);
        Assert.Empty(inbox.Outbox(0));
        Assert.Equal("mailboxed", Assert.Single(journal.Mailbox(Session)).State);

        journal.CloseRing(Session, journal.Rings(Session).Single(), "ring-retired", "not-typed");
        Assert.Equal((1, false), Run() is var r ? (r.Moved, r.Pending) : default);
        Assert.Equal(("dropped", "inbox"), Assert.Single(journal.Mailbox(Session)) is var e ? (e.State, e.Reason) : default);
    }
}
