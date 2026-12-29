using System.Text;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #5895: the person's repair of damaged mailbox history (docs/design/doorbell-mailbox-delivery.md, section 2).
public sealed class MailboxRepairTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "ab-mbrepair-" + Guid.NewGuid().ToString("N"));
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero));
    readonly List<byte[]> lines = [];
    readonly List<string> log = [];
    readonly Dictionary<Guid, DeliveryQueueItem> blobs = [];
    public void Dispose() { if (Directory.Exists(folder)) { Directory.Delete(folder, true); } }

    DeliveryQueueItem Item(string target = "s1", bool owner = false) => new(Guid.NewGuid(), target, target,
        new("peer", Owner: owner), "private mailbox words", "account", new(42, time.GetUtcNow().AddHours(-1)), time.GetUtcNow());

    DeliveryJournal Journal(IEnumerable<byte[]>? replay = null, Action<byte[]>? append = null) => new(new byte[32], append ?? lines.Add, log.Add,
        replay?.Select(l => JsonSerializer.Deserialize<DeliveryJournalRecord>(l, ProtocolJson.Options)!).ToArray(), time: time);

    MailboxStore Store(DeliveryJournal journal) => new(folder, journal,
        i => blobs.TryAdd(i.Request, i) || blobs[i.Request] == i, blobs.ContainsKey, id => blobs.Remove(id), () => 2L << 30, log.Add, time);

    static string[] States(DeliveryJournal journal, string session) => journal.Mailbox(session).Select(e => e.State).ToArray();

    static byte[] Forge(byte[] line) => Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(line).Replace("\"agent\"", "\"owner\""));

    static void Typed(DeliveryJournal journal, DeliveryQueueItem item) => journal.Write(item.Target, new DeliveryHeader(item.Sender.From,
        item.Request.ToString("D"), null, item.At, "normal", 0), item.Body, DeliveryState.Enqueued);

    // s1's acceptance is damaged (its session and UUID are unauthenticated); s2's intact entry is held.
    byte[][] Damaged(out DeliveryQueueItem held)
    {
        held = Item("s2");
        using (var journal = Journal()) { var store = Store(journal); store.Accept(Item(), "agent", "normal"); store.Accept(held, "agent", "normal"); }
        return [Forge(lines[0]), lines[1]];
    }

    [Fact]
    public void Damaged_history_refuses_new_routes_as_mailbox_damaged_but_owner_words_are_admitted_and_survive_restart()
    {
        var history = Damaged(out _);
        var owner = Item(owner: true);
        using (var reopened = Journal(history))
        {
            var store = Store(reopened);
            Assert.Equal(MailboxAdmission.Damaged, store.Accept(Item(), "agent", "normal"));
            Assert.Equal(MailboxAdmission.Damaged, store.Accept(Item("s2"), "system", "urgent"));
            Assert.Contains(log, l => l.Contains("reason=mailbox-damaged"));
            Assert.DoesNotContain(log, l => l.Contains("storeFull"));
            Assert.Throws<MailboxDamagedException>(() => Typed(reopened, Item()));
            Assert.Equal(MailboxAdmission.Queued, store.Accept(owner, "owner", "normal"));
            Assert.Equal(MailboxAdmission.Known, store.Accept(owner, "owner", "normal"));
            Typed(reopened, Item(owner: true));
        }
        using var restarted = Journal([.. history, .. lines.Skip(2)]);
        Assert.Equal(["mailboxed"], States(restarted, "s1"));
        Assert.Equal(["held"], States(restarted, "s2"));
        Assert.True(restarted.MailboxDamagedFor("s1"));
        Assert.Equal(MailboxAdmission.Damaged, Store(restarted).Accept(Item(), "agent", "normal"));
    }

    [Fact]
    public void A_repair_keeps_the_session_quarantine_and_resumes_its_new_routes_through_restart_while_others_stay_damaged()
    {
        var history = Damaged(out var held);
        var after = Item("s2");
        using (var reopened = Journal(history))
        {
            var store = Store(reopened);
            Assert.True(store.Repair("s2"));
            Assert.False(store.Repair("s2"));
            Assert.Contains(log, l => l.Contains("mailbox repair: session=s2"));
            Assert.Equal(MailboxAdmission.Queued, store.Accept(after, "agent", "normal"));
            Assert.Equal(MailboxAdmission.Damaged, store.Accept(held, "agent", "normal"));
            Assert.Equal(MailboxAdmission.Damaged, store.Accept(Item(), "agent", "normal"));
            Typed(reopened, Item("s2"));
            Assert.Throws<MailboxDamagedException>(() => Typed(reopened, Item()));
            Assert.Equal(["held", "mailboxed"], States(reopened, "s2"));
        }
        var repaired = lines.Skip(2).ToArray();
        using (var restarted = Journal([.. history, .. repaired]))
        {
            Assert.Equal(["held", "mailboxed"], States(restarted, "s2"));
            Assert.False(restarted.MailboxDamagedFor("s2"));
            Assert.True(restarted.MailboxDamagedFor("s1"));
            Assert.Equal(MailboxAdmission.Queued, Store(restarted).Accept(Item("s2"), "agent", "normal"));
        }
        // Damage the repair never saw voids it: the entry it let in is held and the session refuses again.
        using var redamaged = Journal([.. history, .. repaired, Forge(history[1])]);
        Assert.Equal(["held", "held"], States(redamaged, "s2"));
        Assert.True(redamaged.MailboxDamagedFor("s2"));
        // A repair replayed after damage it never saw is void as well.
        using (var reordered = Journal([.. history, Forge(history[1]), .. repaired])) { Assert.True(reordered.MailboxDamagedFor("s2")); }
        // Restoring the repaired line and damaging another keeps the count, never the repair.
        using var swapped = Journal([lines[0], Forge(history[1]), .. repaired]);
        Assert.True(swapped.MailboxDamagedFor("s2"));
        Assert.Equal(["held"], States(swapped, "s2"));
    }

    [Fact]
    public void A_repair_needs_damage_a_valid_session_and_a_certain_journal_and_a_failed_write_latches_it_uncertain()
    {
        using (var intact = Journal()) { Assert.False(Store(intact).Repair("s1")); }
        Assert.Empty(lines);
        var history = Damaged(out _);
        using (var reopened = Journal(history)) { Assert.Throws<ArgumentException>(() => Store(reopened).Repair("..\\s1")); }
        using var failing = Journal(history, _ => throw new IOException("torn"));
        var store = Store(failing);
        Assert.Throws<IOException>(() => store.Repair("s1"));
        Assert.True(failing.Uncertain);
        Assert.Throws<InvalidOperationException>(() => store.Repair("s1"));
        Assert.True(failing.MailboxDamagedFor("s1"));
    }

    // Repairs `session` under `damaged` and accepts one message there; `moved` rearranges that history and the repair lines.
    void VoidedBy(byte[][] damaged, Func<byte[][], byte[][]> moved, string session)
    {
        var start = lines.Count;
        var after = Item(session);
        using (var reopened = Journal(damaged))
        {
            var store = Store(reopened);
            Assert.True(store.Repair(session));
            Assert.Equal(MailboxAdmission.Queued, store.Accept(after, "agent", "normal"));
        }
        var repaired = lines.Skip(start).ToArray();
        using (var intact = Journal([.. damaged, .. repaired])) { Assert.False(intact.MailboxDamagedFor(session)); }
        using var changed = Journal(moved(repaired));
        Assert.True(changed.MailboxDamagedFor(session));
        Assert.Equal("held", changed.Mailbox(session).Single(e => e.Id == after.Request).State);
        Assert.DoesNotContain("mailboxed", States(changed, session));
    }

    [Fact]
    public void Restoring_a_later_rejected_line_never_revives_an_older_repair_or_what_it_admitted()
    {
        var h = Damaged(out _);
        var start = lines.Count;
        using (var journal = Journal(h))
        { var s = Store(journal); s.Repair("s2"); s.Accept(Item("s2"), "agent", "normal"); s.Accept(Item("s3", owner: true), "owner", "normal"); }
        var later = lines.Skip(start).ToArray();
        var d2 = Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(later[2]).Replace("\"owner\"", "\"agent\""));
        VoidedBy([.. h, later[0], later[1], d2], r => [.. h, .. later, .. r], "s2");
    }

    [Fact]
    public async Task A_refused_durable_offer_saves_nothing_returns_mailbox_damaged_and_owner_words_still_deliver()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using var journal = Journal(Damaged(out _));
        var lane = new DeliveryLaneScheduler(journal, new DeliveryGate(time), _ => (true, true), (_, _, _) => Task.CompletedTask, _ => { }, time)
        {
            Dispatch = (r, c) => { _ = r.HandoffText!(); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); },
            QueueStore = new DeliveryQueueStore(folder),
        };
        DeliveryQueueItem agent = Item(), owner = Item(owner: true);
        var refused = lane.Offer(agent.Request, "s1", agent.Sender, agent.Body, () => true, durable: agent);
        Assert.Equal((DeliveryOfferState.Refused, "mailbox-damaged"), (refused.State, refused.Code));
        Assert.Empty(new DeliveryQueueStore(folder).ReadAll(Assert.Fail));
        Assert.False(lane.HasPending("s1"));
        lane.Offer(owner.Request, "s1", owner.Sender, owner.Body, () => true, durable: owner);
        Assert.Equal(LaneResult.HandedOff, await lane.DeliverNextAsync("s1"));
    }

    [Fact]
    public void Replacing_the_members_of_a_rejected_batch_voids_the_repair_and_what_it_admitted()
    {
        DeliveryQueueItem a = Item(), b = Item();
        using (var journal = Journal())
        {
            var store = Store(journal);
            store.Accept(a, "agent", "normal");
            store.Accept(b, "agent", "normal");
            journal.CommitMailbox("s1", [new(a.Request, "read"), new(b.Request, "read")]);
        }
        // Duplicated members fail the same two-member commit: A,A and B,B are different damaged batches.
        var h = lines.ToArray();
        VoidedBy([h[0], h[1], h[2], h[3], h[3], h[5]], r => [h[0], h[1], h[2], h[4], h[4], h[5], .. r], "s1");
    }

    [Fact]
    public void Moving_or_restoring_a_rejected_line_voids_the_repair_and_what_it_admitted()
    {
        var h = Damaged(out _);
        VoidedBy(h, r => [h[1], h[0], .. r], "s2");
        VoidedBy(h, r => [lines[0], h[1], .. r], "s2");
    }

    [Fact]
    public void A_stamped_acceptance_moved_before_the_rejection_it_follows_is_held()
    {
        var h = Damaged(out _);
        // [B, rejected, repair, C] becomes [C, rejected, repair, B]: the rejection keeps its position.
        VoidedBy([h[1], h[0]], r => [r[1], h[0], r[0], h[1]], "s3");
    }

    [Fact]
    public async Task A_damage_refusal_in_the_scheduler_is_an_admission_refusal_and_owner_words_still_deliver()
    {
        using var journal = Journal(Damaged(out _));
        var typed = new List<string>();
        var lane = new DeliveryLaneScheduler(journal, new DeliveryGate(time), _ => (true, true),
            (_, h, _) => { typed.Add(h.Id); return Task.CompletedTask; }, _ => { }, time);
        static DeliveryHeader Header(DeliveryQueueItem i) => new(i.Sender.From, i.Request.ToString("D"), null, i.At, "normal", 0);
        DeliveryQueueItem agent = Item(), owner = Item(owner: true);
        Assert.Throws<MailboxDamagedException>(() => lane.Enqueue("s1", Header(agent), agent.Body, DeliveryClass.Agent));
        Assert.True(lane.Enqueue("s1", Header(owner), owner.Body, DeliveryClass.Owner));
        Assert.Equal(LaneResult.HandedOff, await lane.DeliverNextAsync("s1"));
        Assert.Equal([owner.Request.ToString("D")], typed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_restored_message_refused_at_handoff_for_damage_latches_neither_lane_nor_gate_but_a_failed_reservation_does(bool dispatch, bool revoked)
    {
        var history = Damaged(out _);
        var agent = Item();
        using (var clean = Journal()) { Typed(clean, agent); }
        var (typedLine, start) = (lines[^1], lines.Count);
        // #5930 P2: a payload saved before the damage refusal must not come back after the repair and a restart (DPAPI is Windows-only).
        var queue = OperatingSystem.IsWindows() ? new DeliveryQueueStore(folder) : null;
        Assert.True(queue?.Save(agent) ?? true);
        var fail = false;
        using var journal = Journal([typedLine, .. history], l => { if (fail) { throw new IOException("torn"); } lines.Add(l); });
        var gate = new DeliveryGate(time);
        var typed = new List<string>();
        var lane = new DeliveryLaneScheduler(journal, gate, _ => (true, true), (_, h, _) => { typed.Add(h.Id); return Task.CompletedTask; }, _ => { }, time)
        { Dispatch = dispatch ? (r, _) => { typed.Add(r.HandoffText!()); return Task.FromResult(new ReplyResult(AnswerOutcome.Delivered)); } : null, QueueStore = queue };
        lane.Restore(queue?.ReadAll(Assert.Fail) ?? [agent], _ => (() => true, () => revoked));
        Assert.True(lane.HasPending("s1"));
        Assert.Equal(LaneResult.Waiting, await lane.DeliverNextAsync("s1"));
        Assert.False(lane.HasPending("s1"));
        Assert.False(lane.Uncertain);
        void StaysRefused() => Assert.All([lane.Query(agent.Request, "s1", agent.Sender), lane.Offer(agent.Request, "s1", agent.Sender, agent.Body, () => true)],
            s => Assert.Equal((DeliveryOfferState.Refused, "mailbox-damaged"), (s.State, s.Code)));
        StaysRefused(); Assert.True(Store(journal).Repair("s1")); StaysRefused();
        if (queue is not null)
        {
            Assert.Empty(queue.ReadAll(Assert.Fail));
            using var reopened = Journal([typedLine, .. history, .. lines.Skip(start)]);
            var again = new DeliveryLaneScheduler(reopened, new DeliveryGate(time), _ => (true, true), (_, h, _) => { typed.Add(h.Id); return Task.CompletedTask; }, _ => { }, time)
            { QueueStore = queue };
            again.Restore(queue.ReadAll(Assert.Fail), _ => (() => true, () => revoked));
            Assert.False(again.HasPending("s1"));
            Assert.Empty(typed);
        }
        using (var exclusion = gate.TryExclude(TimeSpan.FromSeconds(5), out _)) { Assert.NotNull(exclusion); }
        void Owner()
        {
            var o = Item(owner: true);
            if (dispatch) { lane.Offer(o.Request, "s1", o.Sender, o.Body, () => true); }
            else { lane.Enqueue("s1", new(o.Sender.From, o.Request.ToString("D"), null, o.At, "normal", 0), o.Body, DeliveryClass.Owner); }
        }
        Owner();
        Assert.Equal(LaneResult.HandedOff, await lane.DeliverNextAsync("s1"));
        Assert.Single(typed);
        Owner();
        fail = true;
        await Assert.ThrowsAsync<IOException>(() => lane.DeliverNextAsync("s1"));
        Assert.True(lane.Uncertain);
        Assert.Null(gate.TryExclude(TimeSpan.FromSeconds(5), out var blocker));
        Assert.Equal(DeliveryGate.Blocker.JournalUncertain, blocker);
    }

    // Copilot review on #10090: discarding a restored message that damaged history refuses is a refusal, not an escaping throw or a latch.
    [Fact]
    public void Discarding_a_restored_message_the_damage_refuses_is_refused_without_latching()
    {
        var history = Damaged(out _);
        var agent = Item();
        using (var clean = Journal()) { Typed(clean, agent); }
        using var journal = Journal([lines[^1], .. history]);
        var lane = new DeliveryLaneScheduler(journal, new DeliveryGate(time), _ => (true, true), (_, _, _) => Task.CompletedTask, _ => { }, time);
        lane.Restore([agent], _ => (() => true, () => false));

        Assert.Equal(QueueActionOutcome.Refused, lane.Discard("s1", agent.Request.ToString("D")).Outcome);
        Assert.False(lane.Uncertain);
    }
}
